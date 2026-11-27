using System.Buffers.Binary;
using System.Numerics;

namespace ViceViewerVI.Core;

// XXH3-64 (seed 0, default secret): the emulator's shader key (the engine notes 7.4). Checked against
// a known program key by the self-test.
public static class Xxh3
{
    static readonly byte[] Secret = Convert.FromHexString(
        "b8fe6c3923a44bbe7c01812cf721ad1cded46de9839097db7240a4a4b7b3671fcb79e64eccc0e578825ad07dccff7221b8084674f743248ee03590e6813a264c" +
        "3c2852bb91c300cb88d0658b1b532ea371644897a20df94e3819ef46a9deacd8a8fa763fe39c343ff9dcbbc7c70b4f1d8a51e04bcdb45931c89f7ec9d9787364" +
        "eac5ac8334d3ebc3c581a0fffa1363eb170ddd51b7f0da49d316552629d4689e2b16be587d47a1fc8ff8b8d17ad031ce45cb3a8f95160428afd7fbcabb4b407e");

    const ulong P32_1 = 0x9E3779B1, P32_2 = 0x85EBCA77, P32_3 = 0xC2B2AE3D;
    const ulong P64_1 = 0x9E3779B185EBCA87, P64_2 = 0xC2B2AE3D27D4EB4F, P64_3 = 0x165667B19E3779F9, P64_4 = 0x85EBCA77C2B2AE63, P64_5 = 0x27D4EB2F165667C5;

    static ulong R64(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b[o..]);
    static uint R32(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);
    static ulong Fold(ulong a, ulong b) { ulong hi = Math.BigMul(a, b, out ulong lo); return lo ^ hi; }
    static ulong Avalanche(ulong h) { h ^= h >> 37; h *= 0x165667919E3779F9; return h ^ (h >> 32); }
    static ulong Avalanche64(ulong h) { h ^= h >> 33; h *= P64_2; h ^= h >> 29; h *= P64_3; return h ^ (h >> 32); }
    static ulong Mix16(ReadOnlySpan<byte> d, int o, int s) => Fold(R64(d, o) ^ R64(Secret, s), R64(d, o + 8) ^ R64(Secret, s + 8));

    public static ulong Hash64(ReadOnlySpan<byte> d)
    {
        int n = d.Length;
        if (n == 0) return Avalanche64(R64(Secret, 56) ^ R64(Secret, 64));
        if (n <= 3)
        {
            uint c = ((uint)d[0] << 16) | ((uint)d[n >> 1] << 24) | d[n - 1] | ((uint)n << 8);
            return Avalanche64(c ^ (ulong)(R32(Secret, 0) ^ R32(Secret, 4)));
        }
        if (n <= 8)
        {
            ulong x = (R32(d, n - 4) + ((ulong)R32(d, 0) << 32)) ^ (R64(Secret, 8) ^ R64(Secret, 16));
            x ^= BitOperations.RotateLeft(x, 49) ^ BitOperations.RotateLeft(x, 24);
            x *= 0x9FB21C651E98DF25; x ^= (x >> 35) + (ulong)n; x *= 0x9FB21C651E98DF25;
            return x ^ (x >> 28);
        }
        if (n <= 16)
        {
            ulong lo = R64(d, 0) ^ (R64(Secret, 24) ^ R64(Secret, 32)), hi = R64(d, n - 8) ^ (R64(Secret, 40) ^ R64(Secret, 48));
            return Avalanche((ulong)n + BinaryPrimitives.ReverseEndianness(lo) + hi + Fold(lo, hi));
        }
        if (n <= 128)
        {
            ulong acc = (ulong)n * P64_1;
            if (n > 32)
            {
                if (n > 64)
                {
                    if (n > 96) { acc += Mix16(d, 48, 96); acc += Mix16(d, n - 64, 112); }
                    acc += Mix16(d, 32, 64); acc += Mix16(d, n - 48, 80);
                }
                acc += Mix16(d, 16, 32); acc += Mix16(d, n - 32, 48);
            }
            acc += Mix16(d, 0, 0); acc += Mix16(d, n - 16, 16);
            return Avalanche(acc);
        }
        if (n <= 240)
        {
            ulong acc = (ulong)n * P64_1;
            for (int i = 0; i < 8; i++) acc += Mix16(d, 16 * i, 16 * i);
            acc = Avalanche(acc);
            for (int i = 8; i < n / 16; i++) acc += Mix16(d, 16 * i, 16 * (i - 8) + 3);
            acc += Mix16(d, n - 16, 136 - 17);
            return Avalanche(acc);
        }
        return Long(d);
    }

    static ulong Long(ReadOnlySpan<byte> d)
    {
        Span<ulong> acc = stackalloc ulong[] { P32_3, P64_1, P64_2, P64_3, P64_4, P32_2, P64_5, P32_1 };
        int n = d.Length, stripes = (Secret.Length - 64) / 8, block = 64 * stripes, blocks = (n - 1) / block;
        for (int b = 0; b < blocks; b++)
        {
            for (int s = 0; s < stripes; s++) Acc512(acc, d, b * block + s * 64, s * 8);
            for (int i = 0; i < 8; i++)
            {
                ulong a = acc[i];
                a ^= a >> 47; a ^= R64(Secret, Secret.Length - 64 + 8 * i); a *= P32_1;
                acc[i] = a;
            }
        }
        int last = ((n - 1) - block * blocks) / 64;
        for (int s = 0; s < last; s++) Acc512(acc, d, blocks * block + s * 64, s * 8);
        Acc512(acc, d, n - 64, Secret.Length - 64 - 7);
        ulong r = (ulong)n * P64_1;
        for (int i = 0; i < 4; i++) r += Fold(acc[2 * i] ^ R64(Secret, 11 + 16 * i), acc[2 * i + 1] ^ R64(Secret, 11 + 16 * i + 8));
        return Avalanche(r);
    }

    static void Acc512(Span<ulong> acc, ReadOnlySpan<byte> d, int o, int s)
    {
        for (int i = 0; i < 8; i++)
        {
            ulong v = R64(d, o + 8 * i), k = v ^ R64(Secret, s + 8 * i);
            acc[i ^ 1] += v;
            acc[i] += (k & 0xffffffff) * (k >> 32);
        }
    }
}
