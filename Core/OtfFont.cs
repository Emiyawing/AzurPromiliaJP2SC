using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AzurPromiliaJP2SC.Core;

/// <summary>
/// CFF 轮廓 OpenType 字体的最小编辑器：按字符裁掉用不到的字形，让字体变小，其余表原样保留。
/// 字形编号不变；被裁掉的字形只留一个空轮廓，并从 cmap 中移除，游戏会按「字体里没有这个字」处理。
/// </summary>
public sealed class OtfFont
{
    private sealed record TableEntry(string Tag, int Offset, int Length);

    private readonly record struct DictOffset(int Pos, int Length, int Value);

    private readonly byte[] _raw;
    private readonly List<TableEntry> _tables = new();
    private readonly SortedDictionary<int, int> _cmap = new();

    // CharStrings INDEX（位置都相对 CFF 表起点）
    private int _cffStart;
    private int _cffLength;
    private int _csStart;
    private int _csEnd;
    private int _csDataBase;
    private int[] _csOffsets = Array.Empty<int>();
    private readonly List<DictOffset> _dictOffsets = new();

    /// <summary>字符 → 字形编号。</summary>
    public IReadOnlyDictionary<int, int> CharToGlyph => _cmap;

    public int GlyphCount => _csOffsets.Length - 1;

    public int RawLength => _raw.Length;

    private OtfFont(byte[] raw) => _raw = raw;

    public int GetGlyphDataLength(int glyph) => _csOffsets[glyph + 1] - _csOffsets[glyph];

    public static OtfFont Parse(byte[] raw)
    {
        var f = new OtfFont(raw);
        if (raw.Length < 12 || Encoding.ASCII.GetString(raw, 0, 4) != "OTTO")
            throw new InvalidDataException("不是 CFF 轮廓的 OpenType 字体。");

        int count = f.U16(4);
        for (int i = 0; i < count; i++)
        {
            int e = 12 + i * 16;
            f._tables.Add(new TableEntry(Encoding.ASCII.GetString(raw, e, 4), (int)f.U32(e + 8), (int)f.U32(e + 12)));
        }
        f.ParseCmap();
        f.ParseCff();
        return f;
    }

    /// <summary>只保留 keep 返回 true 的字符，生成新的字体文件。</summary>
    public byte[] Build(Func<int, bool> keep)
    {
        var usedGlyphs = new HashSet<int>();
        var droppedGlyphs = new HashSet<int>();
        var newMap = new SortedDictionary<int, int>();
        foreach (var (cp, gid) in _cmap)
        {
            if (keep(cp))
            {
                newMap[cp] = gid;
                usedGlyphs.Add(gid);
            }
            else
            {
                droppedGlyphs.Add(gid);
            }
        }
        droppedGlyphs.ExceptWith(usedGlyphs);
        droppedGlyphs.Remove(0);

        byte[] cff = BuildCff(droppedGlyphs);
        byte[] cmap = BuildCmap(newMap);
        return BuildSfnt(new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["CFF "] = cff, ["cmap"] = cmap });
    }

    // ==================== 读取 ====================

    private int U16(int p) => BinaryPrimitives.ReadUInt16BigEndian(_raw.AsSpan(p, 2));
    private uint U32(int p) => BinaryPrimitives.ReadUInt32BigEndian(_raw.AsSpan(p, 4));

    private TableEntry Table(string tag) =>
        _tables.FirstOrDefault(t => t.Tag == tag) ?? throw new InvalidDataException($"字体缺少 {tag.Trim()} 表。");

    private void ParseCmap()
    {
        int start = Table("cmap").Offset;
        int n = U16(start + 2);
        var seen = new HashSet<int>();
        for (int i = 0; i < n; i++)
        {
            int e = start + 4 + i * 8;
            int platform = U16(e), encoding = U16(e + 2);
            bool unicode = platform == 0 || (platform == 3 && encoding is 1 or 10);
            int sub = start + (int)U32(e + 4);
            if (!unicode || !seen.Add(sub)) continue;

            int format = U16(sub);
            if (format == 12) ReadFormat12(sub);
            else if (format == 4) ReadFormat4(sub);
        }
        if (_cmap.Count == 0) throw new InvalidDataException("字体没有可用的 Unicode 字符映射。");
    }

    private void ReadFormat12(int sub)
    {
        uint groups = U32(sub + 12);
        for (uint g = 0; g < groups; g++)
        {
            int e = sub + 16 + (int)g * 12;
            int first = (int)U32(e), last = (int)U32(e + 4), gid = (int)U32(e + 8);
            for (int cp = first; cp <= last; cp++)
                if (gid + cp - first != 0) _cmap[cp] = gid + cp - first;
        }
    }

    private void ReadFormat4(int sub)
    {
        int segCount = U16(sub + 6) / 2;
        int ends = sub + 14, starts = ends + segCount * 2 + 2, deltas = starts + segCount * 2, ranges = deltas + segCount * 2;
        for (int s = 0; s < segCount; s++)
        {
            int first = U16(starts + s * 2), last = U16(ends + s * 2), delta = U16(deltas + s * 2);
            int rangePos = ranges + s * 2, range = U16(rangePos);
            for (int cp = first; cp <= last && cp != 0xFFFF; cp++)
            {
                int gid;
                if (range == 0) gid = (cp + delta) & 0xFFFF;
                else
                {
                    gid = U16(rangePos + range + (cp - first) * 2);
                    if (gid != 0) gid = (gid + delta) & 0xFFFF;
                }
                if (gid != 0) _cmap[cp] = gid;
            }
        }
    }

    private int CffByte(int p) => _raw[_cffStart + p];

    /// <summary>读取 INDEX，返回 (各项起点偏移数组, 数据基准, INDEX 结尾)。</summary>
    private (int[] Offsets, int DataBase, int End) ReadIndex(int p)
    {
        int count = (CffByte(p) << 8) | CffByte(p + 1);
        if (count == 0) return (new[] { 1 }, p + 1, p + 2);
        int offSize = CffByte(p + 2);
        var offsets = new int[count + 1];
        for (int i = 0; i <= count; i++)
        {
            int v = 0;
            for (int b = 0; b < offSize; b++) v = (v << 8) | CffByte(p + 3 + i * offSize + b);
            offsets[i] = v;
        }
        int dataBase = p + 3 + (count + 1) * offSize - 1;
        return (offsets, dataBase, dataBase + offsets[count]);
    }

    private readonly record struct DictOperand(int Pos, int Length, int Value);

    private List<(int Op, List<DictOperand> Args)> ReadDict(int start, int end)
    {
        var result = new List<(int, List<DictOperand>)>();
        var args = new List<DictOperand>();
        int p = start;
        while (p < end)
        {
            int b0 = CffByte(p);
            if (b0 <= 21)
            {
                int op = b0;
                p++;
                if (b0 == 12) op = 1200 + CffByte(p++);
                result.Add((op, args));
                args = new List<DictOperand>();
            }
            else if (b0 == 28)
            {
                args.Add(new DictOperand(p, 3, (short)((CffByte(p + 1) << 8) | CffByte(p + 2))));
                p += 3;
            }
            else if (b0 == 29)
            {
                args.Add(new DictOperand(p, 5, (CffByte(p + 1) << 24) | (CffByte(p + 2) << 16) | (CffByte(p + 3) << 8) | CffByte(p + 4)));
                p += 5;
            }
            else if (b0 == 30)
            {
                int s = p++;
                while ((CffByte(p) & 0x0F) != 0x0F && (CffByte(p) >> 4) != 0x0F) p++;
                p++;
                args.Add(new DictOperand(s, p - s, 0));
            }
            else if (b0 is >= 32 and <= 246)
            {
                args.Add(new DictOperand(p, 1, b0 - 139));
                p++;
            }
            else if (b0 is >= 247 and <= 250)
            {
                args.Add(new DictOperand(p, 2, (b0 - 247) * 256 + CffByte(p + 1) + 108));
                p += 2;
            }
            else if (b0 is >= 251 and <= 254)
            {
                args.Add(new DictOperand(p, 2, -(b0 - 251) * 256 - CffByte(p + 1) - 108));
                p += 2;
            }
            else
            {
                throw new InvalidDataException($"CFF DICT 含有未知字节 {b0}。");
            }
        }
        return result;
    }

    private void ParseCff()
    {
        var t = Table("CFF ");
        _cffStart = t.Offset;
        _cffLength = t.Length;

        var name = ReadIndex(CffByte(2));
        var top = ReadIndex(name.End);
        if (top.Offsets.Length != 2) throw new NotSupportedException("不支持包含多个字体的 CFF 表。");

        int charStrings = 0, fdArray = 0;
        void AddOffset(DictOperand a) => _dictOffsets.Add(new DictOffset(a.Pos, a.Length, a.Value));

        foreach (var (op, args) in ReadDict(top.DataBase + top.Offsets[0], top.DataBase + top.Offsets[1]))
        {
            switch (op)
            {
                case 15 or 16 when args[0].Value > 2: AddOffset(args[0]); break;
                case 17: charStrings = args[0].Value; AddOffset(args[0]); break;
                case 18: AddOffset(args[1]); break;
                case 1236: fdArray = args[0].Value; AddOffset(args[0]); break;
                case 1237: AddOffset(args[0]); break;
            }
        }
        if (charStrings == 0) throw new InvalidDataException("CFF 表缺少 CharStrings。");

        if (fdArray != 0)
        {
            var fd = ReadIndex(fdArray);
            for (int i = 0; i + 1 < fd.Offsets.Length; i++)
                foreach (var (op, args) in ReadDict(fd.DataBase + fd.Offsets[i], fd.DataBase + fd.Offsets[i + 1]))
                    if (op == 18) AddOffset(args[1]);
        }

        var cs = ReadIndex(charStrings);
        _csStart = charStrings;
        _csOffsets = cs.Offsets;
        _csDataBase = cs.DataBase;
        _csEnd = cs.End;
    }

    // ==================== 写出 ====================

    private byte[] BuildCff(HashSet<int> blankGlyphs)
    {
        const byte EndChar = 0x0E;
        int count = GlyphCount;

        using var data = new MemoryStream(_csEnd - _csStart);
        var offsets = new int[count + 1];
        for (int g = 0; g < count; g++)
        {
            offsets[g] = (int)data.Length + 1;
            if (blankGlyphs.Contains(g)) data.WriteByte(EndChar);
            else data.Write(_raw, _cffStart + _csDataBase + _csOffsets[g], _csOffsets[g + 1] - _csOffsets[g]);
        }
        offsets[count] = (int)data.Length + 1;

        int offSize = offsets[count] <= 0xFF ? 1 : offsets[count] <= 0xFFFF ? 2 : offsets[count] <= 0xFFFFFF ? 3 : 4;
        using var index = new MemoryStream(3 + (count + 1) * offSize + (int)data.Length);
        index.WriteByte((byte)(count >> 8));
        index.WriteByte((byte)count);
        index.WriteByte((byte)offSize);
        foreach (int o in offsets)
            for (int b = offSize - 1; b >= 0; b--) index.WriteByte((byte)(o >> (8 * b)));
        data.Position = 0;
        data.CopyTo(index);
        byte[] newIndex = index.ToArray();

        int delta = newIndex.Length - (_csEnd - _csStart);
        byte[] cff = new byte[_cffLength + delta];
        Buffer.BlockCopy(_raw, _cffStart, cff, 0, _csStart);
        Buffer.BlockCopy(newIndex, 0, cff, _csStart, newIndex.Length);
        Buffer.BlockCopy(_raw, _cffStart + _csEnd, cff, _csStart + newIndex.Length, _cffLength - _csEnd);

        foreach (var d in _dictOffsets)
        {
            if (d.Value <= _csStart) continue;
            WriteDictInt(cff, d.Pos > _csStart ? d.Pos + delta : d.Pos, d.Length, d.Value + delta);
        }
        return cff;
    }

    private static void WriteDictInt(byte[] buf, int pos, int length, int value)
    {
        if (length == 5)
        {
            buf[pos] = 29;
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(pos + 1, 4), value);
        }
        else if (length == 3 && value is >= short.MinValue and <= short.MaxValue)
        {
            buf[pos] = 28;
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(pos + 1, 2), (short)value);
        }
        else
        {
            throw new NotSupportedException("字体的 CFF 偏移编码长度不够，无法改写。");
        }
    }

    private static byte[] BuildCmap(SortedDictionary<int, int> map)
    {
        byte[] f4 = BuildFormat4(map);
        byte[] f12 = BuildFormat12(map);
        var records = new (int Platform, int Encoding, bool Full)[] { (0, 3, false), (0, 4, true), (3, 1, false), (3, 10, true) };

        int headLen = 4 + records.Length * 8;
        int off4 = headLen, off12 = off4 + ((f4.Length + 3) & ~3);
        byte[] result = new byte[off12 + f12.Length];
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2, 2), (ushort)records.Length);
        for (int i = 0; i < records.Length; i++)
        {
            var e = result.AsSpan(4 + i * 8, 8);
            BinaryPrimitives.WriteUInt16BigEndian(e, (ushort)records[i].Platform);
            BinaryPrimitives.WriteUInt16BigEndian(e[2..], (ushort)records[i].Encoding);
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], (uint)(records[i].Full ? off12 : off4));
        }
        f4.CopyTo(result, off4);
        f12.CopyTo(result, off12);
        return result;
    }

    private static byte[] BuildFormat4(SortedDictionary<int, int> map)
    {
        // 间隔不超过 4 个字符就并在同一段里（空位填 0），比另开一段更省
        const int MaxGap = 4;
        var segments = new List<(int First, int Last)>();
        foreach (int cp in map.Keys)
        {
            if (cp >= 0xFFFF) break;
            if (segments.Count > 0 && cp - segments[^1].Last <= MaxGap) segments[^1] = (segments[^1].First, cp);
            else segments.Add((cp, cp));
        }

        int segCount = segments.Count + 1;
        var glyphs = new List<ushort>();
        var ends = new ushort[segCount];
        var starts = new ushort[segCount];
        var deltas = new ushort[segCount];
        var ranges = new ushort[segCount];
        for (int s = 0; s < segments.Count; s++)
        {
            var (first, last) = segments[s];
            starts[s] = (ushort)first;
            ends[s] = (ushort)last;
            int delta = map[first] - first;
            bool constant = true;
            for (int cp = first; cp <= last && constant; cp++)
                constant = map.TryGetValue(cp, out int g) && g - cp == delta;
            if (constant)
            {
                deltas[s] = (ushort)delta;
                continue;
            }
            int range = (segCount - s) * 2 + glyphs.Count * 2;
            if (range > 0xFFFF) throw new NotSupportedException("字体字符太多，写不进 format 4 映射表。");
            ranges[s] = (ushort)range;
            for (int cp = first; cp <= last; cp++)
                glyphs.Add(map.TryGetValue(cp, out int g) ? (ushort)g : (ushort)0);
        }
        starts[^1] = ends[^1] = 0xFFFF;
        deltas[^1] = 1;

        int length = 16 + segCount * 8 + glyphs.Count * 2;
        if (length > 0xFFFF) throw new NotSupportedException("字体字符太多，写不进 format 4 映射表。");

        using var ms = new MemoryStream(length);
        void W16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        int entrySelector = (int)Math.Floor(Math.Log2(segCount));
        int searchRange = 2 << entrySelector;
        W16(4); W16(length); W16(0);
        W16(segCount * 2); W16(searchRange); W16(entrySelector); W16(segCount * 2 - searchRange);
        foreach (ushort v in ends) W16(v);
        W16(0);
        foreach (ushort v in starts) W16(v);
        foreach (ushort v in deltas) W16(v);
        foreach (ushort v in ranges) W16(v);
        foreach (ushort v in glyphs) W16(v);
        return ms.ToArray();
    }

    private static byte[] BuildFormat12(SortedDictionary<int, int> map)
    {
        var groups = new List<(int First, int Last, int Glyph)>();
        foreach (var (cp, gid) in map)
        {
            if (groups.Count > 0 && cp == groups[^1].Last + 1 && gid == groups[^1].Glyph + (cp - groups[^1].First))
                groups[^1] = (groups[^1].First, cp, groups[^1].Glyph);
            else
                groups.Add((cp, cp, gid));
        }

        byte[] b = new byte[16 + groups.Count * 12];
        BinaryPrimitives.WriteUInt16BigEndian(b, 12);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), (uint)b.Length);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), (uint)groups.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            var e = b.AsSpan(16 + i * 12, 12);
            BinaryPrimitives.WriteUInt32BigEndian(e, (uint)groups[i].First);
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], (uint)groups[i].Last);
            BinaryPrimitives.WriteUInt32BigEndian(e[8..], (uint)groups[i].Glyph);
        }
        return b;
    }

    private byte[] BuildSfnt(Dictionary<string, byte[]> replaced)
    {
        int headLen = 12 + _tables.Count * 16;
        var layout = new Dictionary<string, (int Offset, int Length)>(StringComparer.Ordinal);
        int pos = headLen;
        var physical = _tables.OrderBy(t => t.Offset).ToList();
        foreach (var t in physical)
        {
            int len = replaced.TryGetValue(t.Tag, out var r) ? r.Length : t.Length;
            layout[t.Tag] = (pos, len);
            pos += (len + 3) & ~3;
        }

        byte[] output = new byte[pos];
        Buffer.BlockCopy(_raw, 0, output, 0, 12);
        foreach (var t in physical)
        {
            var (off, len) = layout[t.Tag];
            if (replaced.TryGetValue(t.Tag, out var r)) Buffer.BlockCopy(r, 0, output, off, len);
            else Buffer.BlockCopy(_raw, t.Offset, output, off, len);
        }

        int headOff = layout["head"].Offset;
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(headOff + 8, 4), 0);
        for (int i = 0; i < _tables.Count; i++)
        {
            var (off, len) = layout[_tables[i].Tag];
            var e = output.AsSpan(12 + i * 16, 16);
            Encoding.ASCII.GetBytes(_tables[i].Tag).CopyTo(e);
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], Checksum(output, off, len));
            BinaryPrimitives.WriteUInt32BigEndian(e[8..], (uint)off);
            BinaryPrimitives.WriteUInt32BigEndian(e[12..], (uint)len);
        }
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(headOff + 8, 4), 0xB1B0AFBAu - Checksum(output, 0, output.Length));
        return output;
    }

    private static uint Checksum(byte[] data, int offset, int length)
    {
        uint sum = 0;
        int end = offset + ((length + 3) & ~3);
        for (int p = offset; p < end; p += 4) sum += BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
        return sum;
    }
}
