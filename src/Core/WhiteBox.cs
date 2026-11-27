using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace ViceViewerVI.Core;

// Static tables of one direction of the game's white-box AES: 16 x 256 input bytes and 16 x 256 u32 round tables.
public sealed class WhiteBoxTables
{
    public readonly byte[] In;
    public readonly uint[] T = new uint[4096];
    public WhiteBoxTables(byte[] inBytes, byte[] words)
    {
        In = inBytes;
        for (int i = 0; i < 4096; i++) T[i] = BinaryPrimitives.ReadUInt32LittleEndian(words.AsSpan(i * 4));
    }
}

// One key: 60 round-key words and 16 x 256 final-round bytes (blob minus its u32 magic, the engine notes 5.2.3).
public sealed class WhiteBoxKey
{
    public readonly uint[] K = new uint[60];
    public readonly byte[] F = new byte[4096];
    public WhiteBoxKey(byte[] blob)
    {
        for (int i = 0; i < 60; i++) K[i] = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(4 + i * 4));
        Buffer.BlockCopy(blob, 4 + 240, F, 0, 4096);
    }
}

// Port of the block functions 0x4369B00 (decrypt) and the keystream block of 0x2AE0A70 (encrypt): the same
// structure with mirrored row shifts. Word c of the state takes byte r (r = 0 is the high byte) of word
// (c - r) & 3 when decrypting, (c + r) & 3 when encrypting; 13 table rounds; the last round is a key table.
public static class WhiteBox
{
    static int Byte(uint w, int r) => (int)(w >> (24 - 8 * r)) & 0xFF;

    public static void Block(WhiteBoxTables t, WhiteBoxKey k, bool decrypt, ReadOnlySpan<byte> input, Span<byte> output)
    {
        int sh = decrypt ? 3 : 1;   // (c - r) & 3 == (c + 3r) & 3
        uint[] K = k.K, T = t.T; byte[] B = t.In;
        uint s0 = K[0], s1 = K[1], s2 = K[2], s3 = K[3];
        for (int r = 0; r < 4; r++)
        {
            int shift = 24 - 8 * r;
            s0 ^= (uint)B[(0 + r) * 256 + input[0 + r]] << shift;
            s1 ^= (uint)B[(4 + r) * 256 + input[4 + r]] << shift;
            s2 ^= (uint)B[(8 + r) * 256 + input[8 + r]] << shift;
            s3 ^= (uint)B[(12 + r) * 256 + input[12 + r]] << shift;
        }
        Span<uint> s = stackalloc uint[4]; s[0] = s0; s[1] = s1; s[2] = s2; s[3] = s3;
        Span<uint> o = stackalloc uint[4];
        for (int round = 0; round < 13; round++)
        {
            int rk = 4 + 4 * round;
            for (int c = 0; c < 4; c++)
            {
                uint v = K[rk + c];
                for (int r = 0; r < 4; r++)
                {
                    int j = (c + sh * r) & 3;
                    v ^= T[(4 * j + r) * 256 + Byte(s[j], r)];
                }
                o[c] = v;
            }
            o.CopyTo(s);
        }
        byte[] F = k.F;
        for (int c = 0; c < 4; c++)
            for (int r = 0; r < 4; r++)
                output[4 * c + r] = F[(4 * c + r) * 256 + Byte(s[(c + sh * r) & 3], r)];
    }

    // TOC nodes (0x2AE0890): CBC decryption with a 16-byte IV (the 0x4000-byte segmenting there does not change it).
    public static byte[] CbcDecrypt(WhiteBoxTables t, WhiteBoxKey k, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> ct)
    {
        int n = ct.Length & ~15;
        var pt = new byte[n];
        Span<byte> prev = stackalloc byte[16]; iv.CopyTo(prev);
        for (int i = 0; i < n; i += 16)
        {
            Block(t, k, true, ct.Slice(i, 16), pt.AsSpan(i, 16));
            for (int b = 0; b < 16; b++) pt[i + b] ^= prev[b];
            ct.Slice(i, 16).CopyTo(prev);
        }
        return pt;
    }
}

// Entry data (class 17, outer 0x84782D0 mode 3): keystream block i = E(IV + i), IV a big-endian 128-bit counter.
public sealed class CtrCipher
{
    readonly WhiteBoxTables _t; readonly WhiteBoxKey _k; readonly UInt128 _iv;
    public CtrCipher(WhiteBoxTables t, WhiteBoxKey k, ReadOnlySpan<byte> iv)
    {
        _t = t; _k = k; _iv = BinaryPrimitives.ReadUInt128BigEndian(iv);
    }

    // data ^= keystream, data starting at byte offset pos (any alignment) of the entry's stream.
    public void Xor(long pos, Span<byte> data)
    {
        Span<byte> ctr = stackalloc byte[16], ks = stackalloc byte[16];
        int done = 0;
        while (done < data.Length)
        {
            long p = pos + done;
            BinaryPrimitives.WriteUInt128BigEndian(ctr, _iv + (UInt128)(ulong)(p >> 4));
            WhiteBox.Block(_t, _k, false, ctr, ks);
            int b = (int)(p & 15), n = Math.Min(16 - b, data.Length - done);
            for (int i = 0; i < n; i++) data[done + i] ^= ks[b + i];
            done += n;
        }
    }
}

public sealed class CryptoContext
{
    public Eboot Eboot { get; }
    readonly ConcurrentDictionary<uint, WhiteBoxKey?> _keys = new();
    public CryptoContext(Eboot e) { Eboot = e; }
    public WhiteBoxKey? Key(uint id) => _keys.GetOrAdd(id, Eboot.Key);
}
