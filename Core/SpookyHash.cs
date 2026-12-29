using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace AzurPromiliaJP2SC.Core;

/// <summary>
/// SpookyHash V2（种子为 0）。游戏字符串池用它的前 64 位作为 UTF-8 文本的哈希值，
/// 手工补充的词条不在官方字符串池里，需要自己算出同样的哈希。
/// </summary>
public static class SpookyHash
{
    private const ulong Const = 0xDEADBEEFDEADBEEFUL;

    private static readonly int[] MixRot = { 11, 32, 43, 31, 17, 28, 39, 57, 55, 54, 22, 46 };
    private static readonly int[] EndRot = { 44, 15, 34, 21, 38, 33, 10, 13, 38, 53, 42, 54 };
    private static readonly int[] ShortEndRot = { 15, 52, 26, 51, 28, 9, 47, 54, 32, 25, 63 };

    public static ulong HashString(string text) => Hash64(Encoding.UTF8.GetBytes(text));

    public static ulong Hash64(ReadOnlySpan<byte> data) => data.Length < 192 ? HashShort(data) : HashLong(data);

    private static ulong U64(ReadOnlySpan<byte> d, int p) => BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(p, 8));

    private static ulong HashShort(ReadOnlySpan<byte> d)
    {
        int n = d.Length, rem = n % 32, p = 0;
        ulong a = 0, b = 0, c = Const, e = Const;
        if (n > 15)
        {
            for (int i = n / 32; i > 0; i--)
            {
                c += U64(d, p);
                e += U64(d, p + 8);
                ShortMix(ref a, ref b, ref c, ref e);
                a += U64(d, p + 16);
                b += U64(d, p + 24);
                p += 32;
            }
            if (rem >= 16)
            {
                c += U64(d, p);
                e += U64(d, p + 8);
                ShortMix(ref a, ref b, ref c, ref e);
                p += 16;
                rem -= 16;
            }
        }

        e += (ulong)n << 56;
        if (rem == 0)
        {
            c += Const;
            e += Const;
        }
        else
        {
            Span<byte> tail = stackalloc byte[16];
            tail.Clear();
            d.Slice(p, rem).CopyTo(tail);
            c += U64(tail, 0);
            e += U64(tail, 8);
        }

        Span<ulong> h = stackalloc ulong[4] { a, b, c, e };
        for (int i = 0; i < ShortEndRot.Length; i++)
        {
            int x = (3 + i) % 4, y = (2 + i) % 4;
            h[x] ^= h[y];
            h[y] = BitOperations.RotateLeft(h[y], ShortEndRot[i]);
            h[x] += h[y];
        }
        return h[0];
    }

    private static void ShortMix(ref ulong h0, ref ulong h1, ref ulong h2, ref ulong h3)
    {
        h2 = BitOperations.RotateLeft(h2, 50); h2 += h3; h0 ^= h2;
        h3 = BitOperations.RotateLeft(h3, 52); h3 += h0; h1 ^= h3;
        h0 = BitOperations.RotateLeft(h0, 30); h0 += h1; h2 ^= h0;
        h1 = BitOperations.RotateLeft(h1, 41); h1 += h2; h3 ^= h1;
        h2 = BitOperations.RotateLeft(h2, 54); h2 += h3; h0 ^= h2;
        h3 = BitOperations.RotateLeft(h3, 48); h3 += h0; h1 ^= h3;
        h0 = BitOperations.RotateLeft(h0, 38); h0 += h1; h2 ^= h0;
        h1 = BitOperations.RotateLeft(h1, 37); h1 += h2; h3 ^= h1;
        h2 = BitOperations.RotateLeft(h2, 62); h2 += h3; h0 ^= h2;
        h3 = BitOperations.RotateLeft(h3, 34); h3 += h0; h1 ^= h3;
        h0 = BitOperations.RotateLeft(h0, 5); h0 += h1; h2 ^= h0;
        h1 = BitOperations.RotateLeft(h1, 36); h1 += h2; h3 ^= h1;
    }

    private static ulong HashLong(ReadOnlySpan<byte> d)
    {
        Span<ulong> s = stackalloc ulong[12];
        for (int i = 0; i < 12; i++) s[i] = i % 3 == 2 ? Const : 0UL;

        int p = 0;
        for (int blocks = d.Length / 96; blocks > 0; blocks--, p += 96)
        {
            for (int i = 0; i < 12; i++)
            {
                s[i] += U64(d, p + 8 * i);
                s[(i + 2) % 12] ^= s[(i + 10) % 12];
                s[(i + 11) % 12] ^= s[i];
                s[i] = BitOperations.RotateLeft(s[i], MixRot[i]);
                s[(i + 11) % 12] += s[(i + 1) % 12];
            }
        }

        Span<byte> buf = stackalloc byte[96];
        buf.Clear();
        int rem = d.Length - p;
        d.Slice(p, rem).CopyTo(buf);
        buf[95] = (byte)rem;
        for (int i = 0; i < 12; i++) s[i] += U64(buf, 8 * i);
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 12; i++)
            {
                int j = (i + 11) % 12, k = (i + 1) % 12, l = (i + 2) % 12;
                s[j] += s[k];
                s[l] ^= s[j];
                s[k] = BitOperations.RotateLeft(s[k], EndRot[i]);
            }
        }
        return s[0];
    }
}
