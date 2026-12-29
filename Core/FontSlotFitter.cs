using System.Text;

namespace AzurPromiliaJP2SC.Core;

public sealed record FontFitResult(byte[] Font, int TotalChars, int DroppedChars, HashSet<int> KeptChars);

/// <summary>
/// 日服字体资源的槽位是固定大小的，游戏自带的简体字体放不下时，从最不常用的字开始裁，直到放得下为止。
/// </summary>
public static class FontSlotFitter
{
    private const int MaxRounds = 10;
    private const int Margin = 1024;       // 估算下一次裁剪时留的余量
    private const int GoodEnough = 16384;  // 剩余空间小于这个数就不再继续试

    /// <param name="font">完整字体</param>
    /// <param name="textChars">语言包里实际用到的字符，一定保留</param>
    /// <param name="capacity">槽位容量（压缩后）</param>
    /// <param name="measure">返回把某个字体放进资源包、压缩之后的总大小</param>
    /// <param name="maxFontLength">字体本身（压缩前）的长度上限</param>
    public static FontFitResult Fit(
        byte[] font, IReadOnlySet<int> textChars, long capacity, Func<byte[], long> measure, int maxFontLength = int.MaxValue)
    {
        var parsed = OtfFont.Parse(font);
        int total = parsed.CharToGlyph.Count;
        long lastSize = 0;
        long lastLength = 0;
        if (font.Length <= maxFontLength)
        {
            lastSize = measure(font);
            lastLength = font.Length;
            if (lastSize <= capacity)
                return new FontFitResult(font, total, 0, parsed.CharToGlyph.Keys.ToHashSet());
        }

        var order = BuildPriority(parsed, textChars, out int required);

        // saved[k]：只留前 k 个字符时，能省下的字形数据字节数
        var saved = new long[order.Count + 1];
        for (int i = order.Count - 1; i >= 0; i--)
            saved[i] = saved[i + 1] + parsed.GetGlyphDataLength(parsed.CharToGlyph[order[i]]);

        long minSaved = (long)font.Length - maxFontLength;
        double ratio = 0.94; // 字体数据压缩后与压缩前的比例，试过之后按实际值修正
        int next = lastSize == 0
            ? LargestKeepCount(saved, minSaved)
            : LargestKeepCount(saved, Math.Max(minSaved, (long)((lastSize - capacity + Margin) / ratio)));
        int tooMany = order.Count + 1;
        byte[]? best = null;
        int bestKeep = 0;

        for (int round = 0; round < MaxRounds; round++)
        {
            if (next < required)
                throw new InvalidOperationException("字体槽位太小，放不下语言包用到的全部文字。");

            byte[] built = parsed.Build(order.Take(next).ToHashSet().Contains);
            long size = measure(built);
            if (lastLength != 0 && Math.Abs(lastLength - built.Length) > 4096)
                ratio = Math.Clamp((double)(lastSize - size) / (lastLength - built.Length), 0.7, 1.05);
            (lastSize, lastLength) = (size, built.Length);

            if (size <= capacity && built.Length <= maxFontLength)
            {
                (best, bestKeep) = (built, next);
                if (capacity - size < GoodEnough) break;
            }
            else
            {
                tooMany = next;
            }

            long target = saved[next] + (long)((size - capacity + Margin) / ratio);
            int candidate = LargestKeepCount(saved, Math.Max(target, minSaved + Math.Max(0, built.Length - (font.Length - saved[next]))));
            candidate = Math.Min(candidate, tooMany - 1);
            if (best != null && candidate <= bestKeep) break;
            next = candidate;
        }

        if (best == null) throw new InvalidOperationException("无法把简体字体压缩到日服字体槽位的大小。");
        return new FontFitResult(best, total, order.Count - bestKeep, order.Take(bestKeep).ToHashSet());
    }

    /// <summary>saved 单调不增：找出最大的 k，使「丢掉 k 之后的所有字」至少省下 target 字节。</summary>
    private static int LargestKeepCount(long[] saved, long target)
    {
        int lo = 0, hi = saved.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (saved[mid] >= target) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    private static bool IsHan(int cp) =>
        cp is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000;

    /// <summary>
    /// 保留顺序：非汉字 → 语言包用到的字 → GB2312 → 日文 JIS 汉字 → 繁体常用字 → 繁体次常用字 → 其余基本区 → 扩展区。
    /// </summary>
    private static List<int> BuildPriority(OtfFont font, IReadOnlySet<int> textChars, out int required)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var order = new List<int>(font.CharToGlyph.Count);
        var seen = new HashSet<int>();
        void Add(IEnumerable<int> cps)
        {
            foreach (int cp in cps)
                if (font.CharToGlyph.ContainsKey(cp) && seen.Add(cp)) order.Add(cp);
        }

        Add(font.CharToGlyph.Keys.Where(cp => !IsHan(cp)));
        Add(textChars.OrderBy(cp => cp));
        required = order.Count;
        Add(DoubleByteChars(936, 0xB0, 0xF7, 0xA1, 0xFE));
        Add(DoubleByteChars(932, 0x88, 0xEA, 0x40, 0xFC));
        Add(DoubleByteChars(950, 0xA4, 0xC6, 0x40, 0xFE));
        Add(DoubleByteChars(950, 0xC9, 0xF9, 0x40, 0xFE));
        Add(font.CharToGlyph.Keys.Where(cp => cp is >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF));
        Add(font.CharToGlyph.Keys);
        return order;
    }

    private static IEnumerable<int> DoubleByteChars(int codePage, int leadFrom, int leadTo, int trailFrom, int trailTo)
    {
        var enc = Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback(""));
        var buf = new byte[2];
        for (int lead = leadFrom; lead <= leadTo; lead++)
        {
            for (int trail = trailFrom; trail <= trailTo; trail++)
            {
                buf[0] = (byte)lead;
                buf[1] = (byte)trail;
                string s = enc.GetString(buf);
                if (s.Length == 1 && IsHan(s[0])) yield return s[0];
            }
        }
    }
}
