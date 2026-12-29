using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AzurPromiliaJP2SC.Core;

public sealed record UnityBundleNode(string Name, uint Flags, byte[] Data);

public sealed record UnityOriginalBlock(long UncompressedOffset, int UncompressedSize, ushort Flags, byte[] CompressedData, byte[] UncompressedData);

public sealed class UnityBundleData
{
    public byte[] HeaderPrefix { get; init; } = Array.Empty<byte>();
    public int HeaderSizeFieldPos { get; init; }
    public byte[] EncHeader { get; init; } = Array.Empty<byte>();
    public byte[] UncompressedDataHash { get; init; } = new byte[16];
    public uint OriginalFlags { get; init; }
    public List<UnityBundleNode> Nodes { get; init; } = new();
    public List<UnityOriginalBlock> OriginalBlocks { get; init; } = new();
}

/// <summary>
/// UnityFS + UnityCN (flags &amp; 0x400) 资产资源包解包、重打包与固定槽位 CRC32 补平器。
/// </summary>
public static class UnityBundleCodec
{
    // Verified Azur Promilia UnityCN encryption header SHA-256 (identical across all regional clients)
    private const string ExpectedEncHeaderHex =
        "0000000048EDBEAAA55CA0CBD6960C180BB50D39712E4D2A51364D2B4723607D605E3C3400" +
        "6AEA96AC429D18518FB23D4FF7AC3E4F712E4D2A51364D2B4723607D605E3C3400";

    // Verified Azur Promilia UnityCN nibble substitution table (index is identity 0..15)
    private static readonly int[] Sub = { 12, 15, 2, 11, 0, 12, 9, 6, 0, 14, 15, 15, 0, 9, 9, 12 };

    private static ReadOnlySpan<byte> UnityFsMagic => "UnityFS\0"u8;

    private static int GetShift(int idx) =>
        (Sub[idx & 3] + Sub[4 + ((idx >> 2) & 3)] + Sub[8 + ((idx >> 4) & 3)] + Sub[12 + ((idx >> 6) & 3)]) & 15;

    public static byte[] DecryptUnityCnLz4Block(ReadOnlySpan<byte> encrypted, int blockIndex, int uncompressedSize)
    {
        byte[] plain = encrypted.ToArray();
        int offset = 0;
        int bi = blockIndex;

        byte DecByte(int pos, ref int idx)
        {
            int b = GetShift(idx);
            byte c = plain[pos];
            byte v = (byte)((((c >> 4) - b) & 15) << 4 | (((c & 15) - b) & 15));
            plain[pos] = v;
            idx++;
            return v;
        }

        while (offset < plain.Length)
        {
            int idx = bi;
            byte token = DecByte(offset, ref idx);
            int pos = offset + 1;
            int high = token >> 4;
            int low = token & 15;
            if (high == 15)
            {
                byte v;
                do { v = DecByte(pos++, ref idx); high += v; } while (v == 255);
            }
            pos += high;
            if (pos < plain.Length)
            {
                DecByte(pos++, ref idx);
                DecByte(pos++, ref idx);
                if (low == 15)
                {
                    byte v;
                    do { v = DecByte(pos++, ref idx); } while (v == 255);
                }
            }
            offset = pos;
            bi++;
        }

        return Lz4Codec.DecompressBlock(plain, uncompressedSize);
    }

    public static byte[] EncryptUnityCnLz4Block(ReadOnlySpan<byte> plainLz4, int blockIndex)
    {
        byte[] outBuf = plainLz4.ToArray();
        int offset = 0;
        int bi = blockIndex;

        byte EncByte(int pos, ref int idx)
        {
            int b = GetShift(idx);
            byte v = outBuf[pos];
            outBuf[pos] = (byte)((((v >> 4) + b) & 15) << 4 | (((v & 15) + b) & 15));
            idx++;
            return v;
        }

        while (offset < plainLz4.Length)
        {
            int idx = bi;
            byte token = EncByte(offset, ref idx);
            int pos = offset + 1;
            int high = token >> 4;
            int low = token & 15;
            if (high == 15)
            {
                byte v;
                do { v = EncByte(pos++, ref idx); high += v; } while (v == 255);
            }
            pos += high;
            if (pos < plainLz4.Length)
            {
                EncByte(pos++, ref idx);
                EncByte(pos++, ref idx);
                if (low == 15)
                {
                    byte v;
                    do { v = EncByte(pos++, ref idx); } while (v == 255);
                }
            }
            offset = pos;
            bi++;
        }

        return outBuf;
    }

    public static UnityBundleData Unpack(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 48 || !raw[..8].SequenceEqual(UnityFsMagic))
            throw new InvalidDataException("文件区段不是有效的 UnityFS 资源包。");

        int p = 8;
        p += 4; // format version
        while (raw[p++] != 0) { } // unityVersion
        while (raw[p++] != 0) { } // unityRevision
        int headerSizePos = p;
        long fileSize = BinaryPrimitives.ReadInt64BigEndian(raw.Slice(p, 8)); p += 8;
        uint compInfoSize = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(p, 4)); p += 4;
        uint uncompInfoSize = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(p, 4)); p += 4;
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(raw.Slice(p, 4)); p += 4;
        int headEnd = p;

        byte[] encHeader = Array.Empty<byte>();
        if ((flags & 0x400) != 0)
        {
            encHeader = raw.Slice(p, 70).ToArray();
            if (!string.Equals(Convert.ToHexString(encHeader), ExpectedEncHeaderHex, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("UnityCN 资源包加密文件头与预期不符。");
            p += 70;
        }

        p = (p + 15) & ~15; // align 16
        int infoStart = (flags & 0x80) != 0 ? (int)(fileSize - compInfoSize) : p;
        ReadOnlySpan<byte> compInfo = raw.Slice(infoStart, (int)compInfoSize);
        byte[] info = (flags & 0x3F) switch
        {
            0 => compInfo.ToArray(),
            2 or 3 => Lz4Codec.DecompressBlock(compInfo, (int)uncompInfoSize),
            _ => throw new NotSupportedException($"不支持的 UnityFS blocksInfo 压缩类型：{flags & 0x3F}")
        };

        byte[] dataHash = info[..16];
        int blockCount = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(16, 4));
        int dataPos = (flags & 0x80) != 0 ? p : p + (int)compInfoSize;
        if ((flags & 0x200) != 0) dataPos = (dataPos + 15) & ~15;

        long totalUncomp = 0;
        for (int i = 0; i < blockCount; i++)
            totalUncomp += BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(20 + i * 10, 4));

        byte[] allData = new byte[totalUncomp];
        var origBlocks = new List<UnityOriginalBlock>(blockCount);
        int outPos = 0;
        int curPos = dataPos;
        for (int i = 0; i < blockCount; i++)
        {
            int u = (int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(20 + i * 10, 4));
            int c = (int)BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(24 + i * 10, 4));
            ushort bf = BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(28 + i * 10, 2));
            ReadOnlySpan<byte> slice = raw.Slice(curPos, c);
            byte[] dec;
            if ((bf & 0x3F) == 0)
            {
                dec = slice.ToArray();
            }
            else if ((bf & 0x100) != 0)
            {
                dec = DecryptUnityCnLz4Block(slice, i, u);
            }
            else if ((bf & 0x3F) is 2 or 3)
            {
                dec = Lz4Codec.DecompressBlock(slice, u);
            }
            else
            {
                throw new NotSupportedException($"不支持的 UnityFS 区块压缩旗标：0x{bf:X4}");
            }
            origBlocks.Add(new UnityOriginalBlock(outPos, u, bf, slice.ToArray(), dec));
            Buffer.BlockCopy(dec, 0, allData, outPos, u);
            outPos += u;
            curPos += c;
        }

        // Parse directoryInfo nodes
        int dp = 20 + blockCount * 10;
        int nodeCount = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(dp, 4)); dp += 4;
        var nodes = new List<UnityBundleNode>(nodeCount);
        for (int i = 0; i < nodeCount; i++)
        {
            long off = BinaryPrimitives.ReadInt64BigEndian(info.AsSpan(dp, 8)); dp += 8;
            long sz = BinaryPrimitives.ReadInt64BigEndian(info.AsSpan(dp, 8)); dp += 8;
            uint nFlags = BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(dp, 4)); dp += 4;
            int ns = dp;
            while (info[dp] != 0) dp++;
            string name = Encoding.UTF8.GetString(info, ns, dp - ns);
            dp++;
            nodes.Add(new UnityBundleNode(name, nFlags, allData.AsSpan((int)off, (int)sz).ToArray()));
        }

        return new UnityBundleData
        {
            HeaderPrefix = raw[..headEnd].ToArray(),
            HeaderSizeFieldPos = headerSizePos,
            EncHeader = encHeader,
            UncompressedDataHash = dataHash,
            OriginalFlags = flags,
            Nodes = nodes,
            OriginalBlocks = origBlocks
        };
    }

    private sealed record PackedBundle(byte[][] Blocks, byte[] Head, byte[] InfoComp, int InfoStart, int DataStart, long TotalLength);

    /// <summary>逐块压缩并排好各部分的位置。内容和位置都没变的块直接沿用原来的压缩数据。</summary>
    private static PackedBundle Pack(UnityBundleData bundle, byte[] plainAll, long slotSize, int blockSize, bool optimal)
    {
        int blockCount = (plainAll.Length + blockSize - 1) / blockSize;
        var compBlocks = new byte[blockCount][];
        var blockEntries = new (uint Uncomp, uint Comp, ushort Flags)[blockCount];
        bool useUnityCn = bundle.EncHeader.Length == 70;

        Parallel.For(0, blockCount, i =>
        {
            int start = i * blockSize;
            int uLen = Math.Min(blockSize, plainAll.Length - start);
            ReadOnlySpan<byte> chunk = plainAll.AsSpan(start, uLen);

            if (i < bundle.OriginalBlocks.Count)
            {
                var origBlk = bundle.OriginalBlocks[i];
                if (origBlk.UncompressedOffset == start &&
                    origBlk.UncompressedSize == uLen &&
                    origBlk.UncompressedData.AsSpan().SequenceEqual(chunk))
                {
                    compBlocks[i] = origBlk.CompressedData;
                    blockEntries[i] = ((uint)uLen, (uint)origBlk.CompressedData.Length, origBlk.Flags);
                    return;
                }
            }

            byte[] c = optimal ? Lz4Codec.CompressBlockOptimal(chunk) : Lz4Codec.CompressBlockHC(chunk);
            if (c.Length >= uLen)
            {
                compBlocks[i] = chunk.ToArray();
                blockEntries[i] = ((uint)uLen, (uint)uLen, 0);
            }
            else if (useUnityCn)
            {
                compBlocks[i] = EncryptUnityCnLz4Block(c, i);
                blockEntries[i] = ((uint)uLen, (uint)compBlocks[i].Length, 0x0103);
            }
            else
            {
                compBlocks[i] = c;
                blockEntries[i] = ((uint)uLen, (uint)c.Length, 0x0003);
            }
        });

        // blocksInfo + directoryInfo
        using var infoMs = new MemoryStream(20 + blockCount * 10 + 256);
        infoMs.Write(bundle.UncompressedDataHash);
        Span<byte> tmp = stackalloc byte[10];
        BinaryPrimitives.WriteInt32BigEndian(tmp, blockCount);
        infoMs.Write(tmp[..4]);
        for (int i = 0; i < blockCount; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(tmp[0..4], blockEntries[i].Uncomp);
            BinaryPrimitives.WriteUInt32BigEndian(tmp[4..8], blockEntries[i].Comp);
            BinaryPrimitives.WriteUInt16BigEndian(tmp[8..10], blockEntries[i].Flags);
            infoMs.Write(tmp);
        }
        BinaryPrimitives.WriteInt32BigEndian(tmp, bundle.Nodes.Count);
        infoMs.Write(tmp[..4]);
        Span<byte> nodeBuf = stackalloc byte[20];
        long nodeOffset = 0;
        foreach (var n in bundle.Nodes)
        {
            BinaryPrimitives.WriteInt64BigEndian(nodeBuf[0..8], nodeOffset);
            BinaryPrimitives.WriteInt64BigEndian(nodeBuf[8..16], n.Data.Length);
            BinaryPrimitives.WriteUInt32BigEndian(nodeBuf[16..20], n.Flags);
            infoMs.Write(nodeBuf);
            infoMs.Write(Encoding.UTF8.GetBytes(n.Name));
            infoMs.WriteByte(0);
            nodeOffset += n.Data.Length;
        }

        byte[] infoPlain = infoMs.ToArray();
        byte[] infoComp = optimal ? Lz4Codec.CompressBlockOptimal(infoPlain) : Lz4Codec.CompressBlockHC(infoPlain);

        byte[] head = (byte[])bundle.HeaderPrefix.Clone();
        uint newFlags = useUnityCn ? 0x0643u : 0x0243u;
        BinaryPrimitives.WriteInt64BigEndian(head.AsSpan(bundle.HeaderSizeFieldPos, 8), slotSize);
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(bundle.HeaderSizeFieldPos + 8, 4), (uint)infoComp.Length);
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(bundle.HeaderSizeFieldPos + 12, 4), (uint)infoPlain.Length);
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(bundle.HeaderSizeFieldPos + 16, 4), newFlags);

        int infoStart = (head.Length + bundle.EncHeader.Length + 15) & ~15;
        int dataStart = (infoStart + infoComp.Length + 15) & ~15;
        return new PackedBundle(compBlocks, head, infoComp, infoStart, dataStart, dataStart + compBlocks.Sum(b => (long)b.Length));
    }

    private static byte[] JoinNodes(UnityBundleData bundle)
    {
        byte[] all = new byte[bundle.Nodes.Sum(n => (long)n.Data.Length)];
        int cursor = 0;
        foreach (var n in bundle.Nodes)
        {
            Buffer.BlockCopy(n.Data, 0, all, cursor, n.Data.Length);
            cursor += n.Data.Length;
        }
        return all;
    }

    /// <summary>按常规压缩重打包之后的大小（和 RepackFixedSlot 用同一份代码，只是不写出文件）。</summary>
    public static long MeasurePackedSize(UnityBundleData bundle, int blockSize = 131072) =>
        Pack(bundle, JoinNodes(bundle), 0, blockSize, optimal: false).TotalLength;

    // 最优压缩很慢（128 KB 要几秒），只用来挤最后一点空间，太大的资源包不走这条路
    private const int MaxOptimalInput = 8 * 1024 * 1024;

    /// <summary>
    /// 将修改后的 UnityBundleData 重打包回固定大小 slot，采用 UnityCN LZ4HC 加密并在文件头的对齐空隙里完成 GF(2) CRC32 补平。
    /// 若激活 useOptimalLz4，或标准压缩超出原槽位容量时，会自动改用精确最优 LZ4 压缩以取得最高压缩率。
    /// </summary>
    public static byte[] RepackFixedSlot(
        UnityBundleData bundle,
        ReadOnlySpan<byte> originalSegment,
        int blockSize = 131072,
        bool useOptimalLz4 = false)
    {
        int slotSize = originalSegment.Length;
        uint targetCrc = Crc32Util.Compute(originalSegment);
        byte[] plainAll = JoinNodes(bundle);

        var packed = Pack(bundle, plainAll, slotSize, blockSize, useOptimalLz4);
        if (packed.TotalLength > slotSize && !useOptimalLz4 && plainAll.Length <= MaxOptimalInput)
            packed = Pack(bundle, plainAll, slotSize, blockSize, optimal: true);
        long actualLen = packed.TotalLength;
        if (actualLen > slotSize)
            throw new InvalidOperationException($"UnityFS 资源包重打包后超出原槽位容量：{actualLen:N0} > {slotSize:N0}（超出 {actualLen - slotSize:N0} bytes）。");

        // Determine safe 4-byte CRC fixup location:
        // Prefer alignment padding after encHeader (14 bytes for standard 44+70=114 header -> 128),
        // or trailing zero padding after last block if >= 4 bytes!
        int afterEnc = packed.Head.Length + bundle.EncHeader.Length;
        int fixupPos;
        if (packed.InfoStart - afterEnc >= 4)
            fixupPos = afterEnc;
        else if (slotSize - actualLen >= 4)
            fixupPos = (int)actualLen;
        else
            throw new InvalidOperationException("UnityFS 资源包缺少至少 4 bytes 的对齐或尾端空间供 CRC32 补平。");

        byte[] result = new byte[slotSize];
        Buffer.BlockCopy(packed.Head, 0, result, 0, packed.Head.Length);
        Buffer.BlockCopy(bundle.EncHeader, 0, result, packed.Head.Length, bundle.EncHeader.Length);
        Buffer.BlockCopy(packed.InfoComp, 0, result, packed.InfoStart, packed.InfoComp.Length);
        int wp = packed.DataStart;
        foreach (byte[] block in packed.Blocks)
        {
            Buffer.BlockCopy(block, 0, result, wp, block.Length);
            wp += block.Length;
        }
        if (!Crc32Util.PatchCrc32(result, targetCrc, fixupPos))
            throw new InvalidOperationException("UnityFS 资源包 CRC32 补平失败。");

        // Full roundtrip verification
        var verify = Unpack(result);
        if (verify.Nodes.Count != bundle.Nodes.Count)
            throw new InvalidOperationException("UnityFS 回读验证失败：节点数不符。");
        for (int i = 0; i < verify.Nodes.Count; i++)
        {
            if (!verify.Nodes[i].Data.AsSpan().SequenceEqual(bundle.Nodes[i].Data))
                throw new InvalidOperationException($"UnityFS 回读验证失败：节点 {bundle.Nodes[i].Name} 内容不一致。");
        }

        return result;
    }
}
