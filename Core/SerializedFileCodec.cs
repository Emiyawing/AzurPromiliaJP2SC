using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AzurPromiliaJP2SC.Core;

public sealed class SerializedObjectEntry
{
    public int Index { get; init; }
    public int TableEntryOffset { get; init; }
    public long PathId { get; init; }
    public long ByteStart { get; init; }
    public uint ByteSize { get; init; }
    public int TypeIndex { get; init; }
    public int ClassId { get; init; }
    public string Name { get; init; } = "";
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Unity SerializedFile v22 解析与重建工具，以及 Font / TextAsset / TMP_FontAsset / StaticText 领域对象编辑器。
/// </summary>
public sealed class SerializedFileDoc
{
    public byte[] RawBytes { get; }
    public uint Version { get; }
    public uint MetadataSize { get; }
    public long OriginalFileSize { get; }
    public long DataOffset { get; }
    public List<SerializedObjectEntry> Objects { get; }

    private SerializedFileDoc(byte[] raw, uint ver, uint metaSz, long origFileSz, long dataOff, List<SerializedObjectEntry> objs)
    {
        RawBytes = raw;
        Version = ver;
        MetadataSize = metaSz;
        OriginalFileSize = origFileSz;
        DataOffset = dataOff;
        Objects = objs;
    }

    public static SerializedFileDoc Parse(byte[] raw)
    {
        uint ver = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(8, 4));
        if (ver < 22)
            throw new NotSupportedException($"不支持的 Unity SerializedFile 版本：{ver}");

        uint metaSz = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(20, 4));
        long fileSz = BinaryPrimitives.ReadInt64BigEndian(raw.AsSpan(24, 8));
        long dataOff = BinaryPrimitives.ReadInt64BigEndian(raw.AsSpan(32, 8));

        int p = 48;
        while (raw[p++] != 0) { } // unityVersion
        p += 4; // targetPlatform
        bool enableTypeTree = raw[p++] != 0;
        int typeCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
        var classIds = new int[typeCount];
        for (int i = 0; i < typeCount; i++)
        {
            int cls = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
            classIds[i] = cls;
            p += 3; // isStripped (1) + scriptTypeIndex (2)
            if (cls == 114) p += 16; // scriptID
            p += 16; // oldTypeHash
            if (enableTypeTree)
            {
                int nodeCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
                int strBufLen = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
                p += nodeCount * 32 + strBufLen;
                int depCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
                p += depCount * 4;
            }
        }

        int objCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
        var objs = new List<SerializedObjectEntry>(objCount);
        for (int i = 0; i < objCount; i++)
        {
            p = (p + 3) & ~3;
            int entryOff = p;
            long pathId = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(p, 8)); p += 8;
            long byteStart = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(p, 8)); p += 8;
            uint byteSize = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
            int typeId = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(p, 4)); p += 4;
            int cls = classIds[typeId];

            long abs = dataOff + byteStart;
            byte[] objData = raw.AsSpan((int)abs, (int)byteSize).ToArray();
            string name = TryReadObjectName(cls, objData);

            objs.Add(new SerializedObjectEntry
            {
                Index = i,
                TableEntryOffset = entryOff,
                PathId = pathId,
                ByteStart = byteStart,
                ByteSize = byteSize,
                TypeIndex = typeId,
                ClassId = cls,
                Name = name,
                Data = objData
            });
        }

        return new SerializedFileDoc(raw, ver, metaSz, fileSz, dataOff, objs);
    }

    private static string TryReadObjectName(int cls, byte[] data)
    {
        if ((cls == 49 || cls == 128) && data.Length >= 4)
        {
            int nl = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4));
            if (nl > 0 && nl < 256 && 4 + nl <= data.Length)
                return Encoding.UTF8.GetString(data, 4, nl);
        }
        else if (cls == 114 && data.Length >= 32)
        {
            int nl = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(28, 4));
            if (nl > 0 && nl < 256 && 32 + nl <= data.Length)
                return Encoding.UTF8.GetString(data, 32, nl);
        }
        return "";
    }

    /// <summary>
    /// 每个对象都留在原来的位置、文件长度不变，没改动的部分和原版逐字节相同（对应的压缩块也就能原样沿用）。
    /// 有对象变大、原位置放不下时返回 null。
    /// </summary>
    public byte[]? TrySaveInPlace()
    {
        var ordered = Objects.OrderBy(o => o.ByteStart).ThenBy(o => o.Index).ToList();
        byte[] outBuf = (byte[])RawBytes.Clone();
        for (int i = 0; i < ordered.Count; i++)
        {
            var o = ordered[i];
            int start = (int)(DataOffset + o.ByteStart);
            int end = i + 1 < ordered.Count ? (int)(DataOffset + ordered[i + 1].ByteStart) : RawBytes.Length;
            if (start + o.Data.Length > end) return null;
            uint oldSize = BinaryPrimitives.ReadUInt32LittleEndian(RawBytes.AsSpan(o.TableEntryOffset + 16, 4));
            if (oldSize == o.Data.Length && RawBytes.AsSpan(start, o.Data.Length).SequenceEqual(o.Data)) continue;
            Array.Clear(outBuf, start, end - start);
            Buffer.BlockCopy(o.Data, 0, outBuf, start, o.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(o.TableEntryOffset + 16, 4), (uint)o.Data.Length);
        }

        var verify = Parse(outBuf);
        for (int i = 0; i < Objects.Count; i++)
        {
            if (verify.Objects[i].PathId != Objects[i].PathId || !verify.Objects[i].Data.AsSpan().SequenceEqual(Objects[i].Data))
                throw new InvalidOperationException($"SerializedFile 回读验证失败：对象 PathId={Objects[i].PathId}。");
        }
        return outBuf;
    }

    /// <summary>
    /// 重建 SerializedFile v22：完整保留原始中继数据结构，仅重算对象偏移与大小。
    /// 若指定 padToExactSize，则在文件末尾补零并将 m_FileSize 设为该大小（用于 resources.assets）。
    /// </summary>
    public byte[] Save(long? padToExactSize = null)
    {
        // Preserve original object data order by ascending original ByteStart
        var ordered = Objects.OrderBy(o => o.ByteStart).ThenBy(o => o.Index).ToList();

        long curRelOffset = 0;
        var newOffsets = new long[Objects.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            var o = ordered[i];
            if (i > 0) curRelOffset = (curRelOffset + 7L) & ~7L; // 8-byte alignment between objects
            newOffsets[o.Index] = curRelOffset;
            curRelOffset += o.Data.Length;
        }

        long unpaddedTotal = DataOffset + curRelOffset;
        long finalTotal = padToExactSize ?? unpaddedTotal;
        if (finalTotal < unpaddedTotal)
            throw new InvalidOperationException($"重建 SerializedFile 超出目标长度：{unpaddedTotal:N0} > {finalTotal:N0}");

        byte[] outBuf = new byte[finalTotal];
        // Copy exact original header + metadata up to DataOffset
        Buffer.BlockCopy(RawBytes, 0, outBuf, 0, (int)DataOffset);

        // Update m_FileSize in 48-byte big-endian header
        BinaryPrimitives.WriteInt64BigEndian(outBuf.AsSpan(24, 8), finalTotal);

        // Update object table entries & copy object payloads
        foreach (var o in ordered)
        {
            long relOff = newOffsets[o.Index];
            BinaryPrimitives.WriteInt64LittleEndian(outBuf.AsSpan(o.TableEntryOffset + 8, 8), relOff);
            BinaryPrimitives.WriteUInt32LittleEndian(outBuf.AsSpan(o.TableEntryOffset + 16, 4), (uint)o.Data.Length);
            Buffer.BlockCopy(o.Data, 0, outBuf, (int)(DataOffset + relOff), o.Data.Length);
        }

        // Roundtrip sanity verification
        var verify = Parse(outBuf);
        if (verify.Objects.Count != Objects.Count)
            throw new InvalidOperationException("SerializedFile 重建回读验证失败：对象数不符。");
        for (int i = 0; i < Objects.Count; i++)
        {
            if (verify.Objects[i].PathId != Objects[i].PathId ||
                verify.Objects[i].Data.Length != Objects[i].Data.Length)
                throw new InvalidOperationException($"SerializedFile 回读验证失败：对象 PathId={Objects[i].PathId}。");
        }

        return outBuf;
    }

    // ==================== Domain Asset Helpers ====================

    private static string ReadAlignedString(byte[] data, ref int p)
    {
        int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4));
        p += 4;
        string s = len > 0 ? Encoding.UTF8.GetString(data, p, len) : "";
        p += (len + 3) & ~3;
        return s;
    }

    private static void WriteAlignedString(MemoryStream ms, string s)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(s);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf8.Length);
        ms.Write(lenBuf);
        ms.Write(utf8);
        int pad = (-utf8.Length) & 3;
        for (int i = 0; i < pad; i++) ms.WriteByte(0);
    }

    public static string ReadTextAssetScript(byte[] objData)
    {
        int p = 0;
        _ = ReadAlignedString(objData, ref p); // m_Name
        return ReadAlignedString(objData, ref p); // m_Script
    }

    public static byte[] BuildTextAsset(string name, string newScript)
    {
        using var ms = new MemoryStream(name.Length + newScript.Length + 32);
        WriteAlignedString(ms, name);
        WriteAlignedString(ms, newScript);
        return ms.ToArray();
    }

    /// <summary>
    /// 从 Unity Font (classId=128) 提取原始 OTF/TTF m_FontData 字节。
    /// </summary>
    public static byte[] ExtractFontData(byte[] fontObjData)
    {
        int p = 0;
        _ = ReadAlignedString(fontObjData, ref p); // m_Name
        p += 52; // m_LineSpacing..m_ConvertCase
        int rectCount = BinaryPrimitives.ReadInt32LittleEndian(fontObjData.AsSpan(p, 4));
        p += 4 + rectCount * 44;
        int kernCount = BinaryPrimitives.ReadInt32LittleEndian(fontObjData.AsSpan(p, 4));
        p += 4 + kernCount * 8;
        p += 4; // m_PixelScale
        int fdLen = BinaryPrimitives.ReadInt32LittleEndian(fontObjData.AsSpan(p, 4));
        p += 4;
        return fontObjData.AsSpan(p, fdLen).ToArray();
    }

    /// <summary>
    /// 仅替换 Unity Font (classId=128) 中的 m_FontData，完整保留所有日服字体中继属性。
    /// </summary>
    public static byte[] ReplaceFontData(byte[] jpFontObjData, byte[] newFontBytes)
    {
        int p = 0;
        _ = ReadAlignedString(jpFontObjData, ref p); // m_Name
        p += 52;
        int rectCount = BinaryPrimitives.ReadInt32LittleEndian(jpFontObjData.AsSpan(p, 4));
        p += 4 + rectCount * 44;
        int kernCount = BinaryPrimitives.ReadInt32LittleEndian(jpFontObjData.AsSpan(p, 4));
        p += 4 + kernCount * 8;
        p += 4; // m_PixelScale

        int fdLenPos = p;
        int oldFdLen = BinaryPrimitives.ReadInt32LittleEndian(jpFontObjData.AsSpan(p, 4));
        int afterOldFd = p + 4 + ((oldFdLen + 3) & ~3);

        using var ms = new MemoryStream(fdLenPos + 4 + newFontBytes.Length + (jpFontObjData.Length - afterOldFd) + 8);
        ms.Write(jpFontObjData, 0, fdLenPos);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, newFontBytes.Length);
        ms.Write(lenBuf);
        ms.Write(newFontBytes);
        int pad = (-newFontBytes.Length) & 3;
        for (int i = 0; i < pad; i++) ms.WriteByte(0);
        ms.Write(jpFontObjData, afterOldFd, jpFontObjData.Length - afterOldFd);
        return ms.ToArray();
    }

    /// <summary>
    /// 清空 TMP_FontAsset (sdf_a00 / sdf_b00 / sdf_c00) 中的预烘焙 m_CharacterTable，
    /// 强制 TextMeshPro 改以动态 SDF 方式按替换后的简体字体实时生成字形。
    /// </summary>
    public static byte[] ClearTmpCharacterTable(byte[] sdfObjData)
    {
        int p = 28; // m_GameObject(12) + m_Enabled(4) + m_Script(12)
        _ = ReadAlignedString(sdfObjData, ref p); // m_Name
        p += 4;  // hashCode
        p += 12; // material
        p += 4;  // materialHashCode
        _ = ReadAlignedString(sdfObjData, ref p); // m_Version
        _ = ReadAlignedString(sdfObjData, ref p); // m_SourceFontFileGUID
        p += 12; // m_SourceFontFile
        p += 4;  // m_AtlasPopulationMode

        // m_FaceInfo: m_FaceIndex(4) + m_FamilyName(str) + m_StyleName(str) + 18 x 4B fields (72B)
        p += 4;
        _ = ReadAlignedString(sdfObjData, ref p); // m_FamilyName
        _ = ReadAlignedString(sdfObjData, ref p); // m_StyleName
        p += 18 * 4;

        // m_GlyphTable: int count + count x 52B (Glyph: index(4), metrics(20), rect(16), scale(4), atlasIndex(4), classDefType(4) = 52B)
        int glyphCount = BinaryPrimitives.ReadInt32LittleEndian(sdfObjData.AsSpan(p, 4));
        p += 4 + glyphCount * 52;

        // m_CharacterTable: int count + count x 16B (elementType(4), unicode(4), glyphIndex(4), scale(4))
        int charTablePos = p;
        int charCount = BinaryPrimitives.ReadInt32LittleEndian(sdfObjData.AsSpan(charTablePos, 4));
        if (charCount == 0) return sdfObjData;

        // Sanity-check first entry looks like TMP_Character (elementType==1, scale==1.0f=0x3F800000)
        int firstElemType = BinaryPrimitives.ReadInt32LittleEndian(sdfObjData.AsSpan(charTablePos + 4, 4));
        uint firstScale = BinaryPrimitives.ReadUInt32LittleEndian(sdfObjData.AsSpan(charTablePos + 16, 4));
        if (firstElemType != 1 || firstScale != 0x3F800000u)
            throw new InvalidDataException($"TMP_FontAsset m_CharacterTable 偏移校验失败（pos={charTablePos}, elem={firstElemType}, scale=0x{firstScale:X8}）。");

        int afterCharTable = charTablePos + 4 + charCount * 16;
        byte[] result = new byte[sdfObjData.Length - charCount * 16];
        Buffer.BlockCopy(sdfObjData, 0, result, 0, charTablePos);
        // count = 0 (already zeroed)
        Buffer.BlockCopy(sdfObjData, afterCharTable, result, charTablePos + 4, sdfObjData.Length - afterCharTable);
        return result;
    }

    /// <summary>
    /// 读取 ast_staticTextKeyConfig MonoBehaviour 中的静态文字键值对。
    /// </summary>
    public static Dictionary<string, string> ReadStaticTextPairs(byte[] objData)
    {
        int p = 28;
        _ = ReadAlignedString(objData, ref p); // m_Name
        _ = ReadAlignedString(objData, ref p); // version ("jp"/"cht"/"chs")
        int count = BinaryPrimitives.ReadInt32LittleEndian(objData.AsSpan(p, 4)); p += 4;
        var dict = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string k = ReadAlignedString(objData, ref p);
            string v = ReadAlignedString(objData, ref p);
            dict[k] = v;
        }
        return dict;
    }

    /// <summary>
    /// 把日服 ast_staticTextKeyConfig 中 key 相同的条目换成简体中文；日服留空的条目保持留空。
    /// </summary>
    public static (byte[] NewData, int TotalCount, int ReplacedCount) PatchStaticTextPairs(
        byte[] jpObjData, Dictionary<string, string> scPairs)
    {
        int p = 28;
        _ = ReadAlignedString(jpObjData, ref p); // m_Name
        _ = ReadAlignedString(jpObjData, ref p); // version
        int countPos = p;
        int count = BinaryPrimitives.ReadInt32LittleEndian(jpObjData.AsSpan(p, 4)); p += 4;

        using var ms = new MemoryStream(jpObjData.Length);
        ms.Write(jpObjData, 0, countPos + 4); // 文件头、m_Name、version、count 原样保留

        int replaced = 0;
        for (int i = 0; i < count; i++)
        {
            string k = ReadAlignedString(jpObjData, ref p);
            string v = ReadAlignedString(jpObjData, ref p);
            if (!string.IsNullOrWhiteSpace(v) && scPairs.TryGetValue(k, out string? sc) && sc != v)
            {
                v = sc;
                replaced++;
            }
            WriteAlignedString(ms, k);
            WriteAlignedString(ms, v);
        }

        if (p < jpObjData.Length)
            ms.Write(jpObjData, p, jpObjData.Length - p);

        return (ms.ToArray(), count, replaced);
    }

    /// <summary>
    /// 启动阶段文案（builtInLangString / updatableBuiltInLangString）：日服文件里自带官方简体 chs 列，直接复制到 jp 列。
    /// </summary>
    public static (string PatchedCsv, int TotalRows, int ReplacedRows) PatchBuiltInLangCsv(string jpCsv)
    {
        bool hasBom = jpCsv.StartsWith('\uFEFF');
        string clean = hasBom ? jpCsv[1..] : jpCsv;
        var rows = ParseCsv(clean);
        if (rows.Count == 0) return (jpCsv, 0, 0);

        int Column(string name) => rows[0].FindIndex(h => h.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        int keyCol = Column("key"), scCol = Column("chs"), jpCol = Column("jp");
        if (keyCol < 0 || scCol < 0 || jpCol < 0)
            throw new InvalidDataException("启动文案的栏位结构和预期不符，找不到 key、chs 或 jp 列。");

        int total = 0, replaced = 0;
        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Count <= Math.Max(keyCol, Math.Max(scCol, jpCol)) || r[keyCol].Length == 0) continue;
            total++;
            if (!string.IsNullOrWhiteSpace(r[scCol]) && !string.IsNullOrWhiteSpace(r[jpCol]) && r[scCol] != r[jpCol])
            {
                r[jpCol] = r[scCol];
                replaced++;
            }
        }

        string lineEnding = clean.Contains("\r\n") ? "\r\n" : "\n";
        var sb = new StringBuilder(jpCsv.Length);
        if (hasBom) sb.Append('\uFEFF');
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0) sb.Append(lineEnding);
            sb.AppendJoin(',', rows[i].Select(EscapeCsvField));
        }
        if (clean.EndsWith('\n')) sb.Append(lineEnding);
        return (sb.ToString(), total, replaced);
    }

    /// <summary>读取启动文案里简体列用到的全部文字（用来决定字体要保留哪些字）。</summary>
    public static IEnumerable<string> ReadBuiltInSimplifiedTexts(string jpCsv)
    {
        var rows = ParseCsv(jpCsv.TrimStart('\uFEFF'));
        if (rows.Count == 0) yield break;
        int scCol = rows[0].FindIndex(h => h.Trim().Equals("chs", StringComparison.OrdinalIgnoreCase));
        if (scCol < 0) yield break;
        foreach (var r in rows.Skip(1))
            if (r.Count > scCol) yield return r[scCol];
    }

    /// <summary>启动文案的日文列里，含假名的行占多少。原版大约八成，汉化过的接近零。</summary>
    public static double JapaneseShare(string jpCsv)
    {
        var rows = ParseCsv(jpCsv.TrimStart('\uFEFF'));
        int jpCol = rows.Count == 0 ? -1 : rows[0].FindIndex(h => h.Trim().Equals("jp", StringComparison.OrdinalIgnoreCase));
        if (jpCol < 0) return 1;
        var texts = rows.Skip(1).Where(r => r.Count > jpCol && !string.IsNullOrWhiteSpace(r[jpCol])).Select(r => r[jpCol]).ToList();
        return texts.Count == 0 ? 1 : (double)texts.Count(t => t.Any(c => c is >= '\u3041' and <= '\u30FA')) / texts.Count;
    }

    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i += 2; }
                    else { inQuotes = false; i++; }
                }
                else { field.Append(c); i++; }
            }
            else
            {
                if (c == '"' && field.Length == 0) { inQuotes = true; i++; }
                else if (c == ',') { row.Add(field.ToString()); field.Clear(); i++; }
                else if (c == '\r' || c == '\n')
                {
                    row.Add(field.ToString()); field.Clear();
                    if (!(row.Count == 1 && row[0].Length == 0)) rows.Add(row);
                    row = new List<string>();
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i += 2;
                    else i++;
                }
                else { field.Append(c); i++; }
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            if (!(row.Count == 1 && row[0].Length == 0)) rows.Add(row);
        }
        return rows;
    }

    private static string EscapeCsvField(string s)
    {
        if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }
}
