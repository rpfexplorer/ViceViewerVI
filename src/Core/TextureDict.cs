using System.Buffers.Binary;
using System.Text;

namespace ViceViewerVI.Core;

// A texture dictionary (`#td`, resource type 5) as the engine notes 5.8 describes it: a pgDictionary of grcTexture
// headers in the virtual block (pointers 0x50000000 + offset, after the 16-byte resource prefix) whose pixels sit in
// the physical block (0x60000000 + offset), tiled in the PS5's 4 KB standard swizzle (tile mode 5).
public sealed class TextureInfo
{
    public string Name = "";
    public uint Hash;
    public int Width, Height, Depth, Levels, Dimension, Dxgi, TileMode;
    public bool SrgbFlag;
    public long DataOffset;      // file offset of the pixels
    public long DataSize;        // bytes the header gives for them
    public long Object;          // the texture object's offset in the virtual block (what shader slots point at)
    public Bcn.Format? Format => Bcn.Get(Dxgi);
    public bool Volume => Dimension == 3;
    public string DimensionText => Dimension switch { 1 => Depth > 1 ? $"2D array of {Depth}" : "2D", 3 => $"3D, {Depth} slices", _ => $"type {Dimension}, depth {Depth}" };
}

public static class TextureDict
{
    public const uint VirtBase = 0x50000000, PhysBase = 0x60000000;

    public static bool IsTd(Entry e) => e.ResType == 5;

    // d: the decoded resource (16-byte prefix, virtual block, physical block); virtSize: from the resource record;
    // at: where the dictionary sits in the virtual block (0 in a #td, the shader group's +0x08 in a model).
    public static List<TextureInfo> Parse(byte[] d, long virtSize, long at = 0)
    {
        long V(ulong p) => p >= VirtBase && p < VirtBase + (ulong)virtSize ? (long)(p - VirtBase) + 16 : throw new InvalidDataException($"td: pointer 0x{p:x} is not in the virtual block");
        ulong U64(long o) => BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan((int)o));
        ushort U16(long o) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan((int)o));
        long phys = 16 + virtSize;
        long root = 16 + at;
        int n = U16(root + 0x38);
        if (n == 0) return new List<TextureInfo>();   // an empty dictionary (96 bytes, null arrays): ui_hud, ui_startup_textures
        long hashes = V(U64(root + 0x20)), texs = V(U64(root + 0x30));
        if (U16(root + 0x28) != n) throw new InvalidDataException("td: hash and texture counts differ");
        var list = new List<TextureInfo>(n);
        for (int i = 0; i < n; i++)
        {
            long t = V(U64(texs + 8 * i));
            var x = new TextureInfo
            {
                Hash = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)hashes + 4 * i)),
                Width = U16(t + 0x38), Height = U16(t + 0x3a), Depth = Math.Max(1, (int)U16(t + 0x3c)),
                Dimension = d[t + 0x3e], Dxgi = d[t + 0x3f], TileMode = d[t + 0x40], Levels = Math.Max(1, d[t + 0x42] & 0x1f),
                SrgbFlag = (d[t + 0x43] & 0x80) != 0,
                DataSize = (long)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)t + 8)) << 4,
                Object = t - 16,
            };
            ulong data = U64(t + 0x18);
            x.DataOffset = data >= PhysBase ? phys + (long)(data - PhysBase) : -1;
            ulong np = U64(t + 0x30);
            if (np != 0)
            {
                long o = V(np) + 8, e = Array.IndexOf(d, (byte)0, (int)o);
                x.Name = Encoding.Latin1.GetString(d, (int)o, (int)((e < 0 ? d.Length : e) - o));
            }
            if (x.Name.Length == 0) x.Name = $"0x{x.Hash:x8}";
            list.Add(x);
        }
        return list;
    }

    // ---------------------------------------------------------------- PS5 standard swizzles: 4 KB (tile mode 5), 64 KB (9)
    // Ported from KytyPS5 src/graphics/guest_gpu/tile.cpp (TileGetTiledTextureLayout, Gen5Standard4KB*OffsetInBlock):
    // the mip tail block comes first, then the larger levels from the smallest up; each level is a grid of 4 KB blocks.

    sealed record Mip(long Offset, int Pitch, int Height, bool Tail, int TailX, int TailY);

    static readonly (int w, int h)[] Thin4K = { (6, 6), (6, 5), (5, 5), (5, 4), (4, 4) };
    static readonly (int w, int h)[] Thin64K = { (8, 8), (8, 7), (7, 7), (7, 6), (6, 6) };
    static readonly (int x, int y)[][] TailThin64K =
    {
        new[] { (128, 0), (0, 128), (64, 0), (0, 64), (32, 0), (16, 32), (0, 48), (0, 32), (16, 16), (16, 0), (0, 16), (0, 0) },
        new[] { (128, 0), (0, 64), (64, 0), (0, 32), (32, 0), (16, 16), (0, 24), (0, 16), (16, 8), (16, 0), (0, 8), (0, 0) },
        new[] { (64, 0), (0, 64), (32, 0), (0, 32), (16, 0), (8, 16), (0, 24), (0, 16), (8, 8), (8, 0), (0, 8), (0, 0) },
        new[] { (64, 0), (0, 32), (32, 0), (0, 16), (16, 0), (8, 8), (0, 12), (0, 8), (8, 4), (8, 0), (0, 4), (0, 0) },
        new[] { (32, 0), (0, 32), (16, 0), (0, 16), (8, 0), (4, 8), (0, 12), (0, 8), (4, 4), (4, 0), (0, 4), (0, 0) },
    };
    static readonly (int w, int h, int d)[] Thick4K = { (4, 4, 4), (3, 4, 4), (3, 4, 3), (3, 3, 3), (2, 3, 3) };
    static readonly (int x, int y)[][] TailThin4K =
    {
        new[] { (32, 0), (16, 32), (0, 48), (0, 32), (16, 16), (16, 0), (0, 16), (0, 0) },
        new[] { (32, 0), (16, 16), (0, 24), (0, 16), (16, 8), (16, 0), (0, 8), (0, 0) },
        new[] { (16, 0), (8, 16), (0, 24), (0, 16), (8, 8), (8, 0), (0, 8), (0, 0) },
        new[] { (16, 0), (8, 8), (0, 12), (0, 8), (8, 4), (8, 0), (0, 4), (0, 0) },
        new[] { (8, 0), (4, 8), (0, 12), (0, 8), (4, 4), (4, 0), (0, 4), (0, 0) },
    };
    static readonly (int x, int y)[][] TailThick4K =
    {
        new[] { (0, 8), (8, 4), (8, 0), (0, 4), (0, 0) }, new[] { (0, 8), (4, 4), (4, 0), (0, 4), (0, 0) },
        new[] { (0, 8), (4, 4), (4, 0), (0, 4), (0, 0) }, new[] { (0, 4), (4, 2), (4, 0), (0, 2), (0, 0) },
        new[] { (0, 4), (2, 2), (2, 0), (0, 2), (0, 0) },
    };

    static int Ceil(int v, int shift) => (int)(((long)v + (1L << shift) - 1) >> shift);
    static int Align(int v, int a) => (v + a - 1) / a * a;

    public const int Tile4K = 5, Tile64K = 9;
    public static bool Tiled(TextureInfo t) => t.TileMode == Tile4K || (t.TileMode == Tile64K && !t.Volume);
    static int BlockBytes(int tile) => tile == Tile64K ? 65536 : 4096;

    static (Mip[] mips, long sliceSize, int bw, int bh, int bd) Layout(int bpe, int width0, int height0, int levels, bool volume, int tile)
    {
        int log = System.Numerics.BitOperations.TrailingZeroCount(bpe);
        int bw, bh, bd = 1; (int x, int y)[] tail; int wl, hl;
        bool k64 = tile == Tile64K;
        if (volume) { var t = Thick4K[log]; bw = 1 << t.w; bh = 1 << t.h; bd = 1 << t.d; tail = TailThick4K[log]; wl = bw; hl = bh >> 1; }
        else { var t = k64 ? Thin64K[log] : Thin4K[log]; bw = 1 << t.w; bh = 1 << t.h; tail = k64 ? TailThin64K[log] : TailThin4K[log]; wl = bw >> 1; hl = bh; }
        int first = levels;
        for (int l = 0; levels > 1 && l < levels; l++)
            if (Ceil(width0, l) <= wl && Ceil(height0, l) <= hl && levels - l <= tail.Length) { first = l; break; }
        var mips = new Mip[levels];
        long off = first < levels ? BlockBytes(tile) : 0;
        for (int l = levels - 1; l >= 0; l--)
        {
            if (l >= first) { var (x, y) = tail[l - first]; mips[l] = new Mip(0, bw, bh, true, x, y); continue; }
            int pitch = Align(Math.Max(Ceil(width0, l), 1), bw), height = Align(Math.Max(Ceil(height0, l), 1), bh);
            mips[l] = new Mip(off, pitch, height, false, 0, 0);
            off += (long)bd * pitch * height * bpe;
        }
        return (mips, off, bw, bh, bd);
    }

    static uint Offset4K(int x, int y, int bpe)
    {
        uint X = (uint)x, Y = (uint)y;
        return bpe switch
        {
            1 => ((Y << 4) & 0x1f0) ^ ((Y << 5) & 0x400) ^ (X & 0x00f) ^ ((X << 5) & 0x200) ^ ((X << 6) & 0x800),
            2 => ((Y << 4) & 0x070) ^ ((Y << 5) & 0x100) ^ ((Y << 6) & 0x400) ^ ((X << 1) & 0x00e) ^ ((X << 4) & 0x080) ^ ((X << 5) & 0x200) ^ ((X << 6) & 0x800),
            4 => ((Y << 4) & 0x070) ^ ((Y << 5) & 0x100) ^ ((Y << 6) & 0x400) ^ ((X << 2) & 0x00c) ^ ((X << 5) & 0x080) ^ ((X << 6) & 0x200) ^ ((X << 7) & 0x800),
            8 => ((Y << 4) & 0x030) ^ ((Y << 6) & 0x100) ^ ((Y << 7) & 0x400) ^ ((X << 3) & 0x008) ^ ((X << 5) & 0x0c0) ^ ((X << 6) & 0x200) ^ ((X << 7) & 0x800),
            _ => ((Y << 4) & 0x030) ^ ((Y << 6) & 0x100) ^ ((Y << 7) & 0x400) ^ ((X << 6) & 0x0c0) ^ ((X << 7) & 0x200) ^ ((X << 8) & 0x800),
        };
    }

    // 64 KB: the 4 KB swizzle inside, block-address bits 12-15 from Y, X, Y, X (which bit depends on the element size)
    static readonly int[][] Bits64K = { new[] { 6, 6, 7, 7 }, new[] { 5, 6, 6, 7 }, new[] { 5, 5, 6, 6 }, new[] { 4, 5, 5, 6 }, new[] { 4, 4, 5, 5 } };
    static uint Offset64K(int x, int y, int bpe)
    {
        var s = Bits64K[System.Numerics.BitOperations.TrailingZeroCount(bpe)];
        uint B(int v, int src, int dst) => (uint)((v >> src) & 1) << dst;
        return Offset4K(x, y, bpe) ^ B(y, s[0], 12) ^ B(x, s[1], 13) ^ B(y, s[2], 14) ^ B(x, s[3], 15);
    }

    static uint Offset4KVolume(int x, int y, int z, int bpe)
    {
        uint X = (uint)x, Y = (uint)y, Z = (uint)z;
        uint yz = ((Y << 3) & 0x8) ^ ((Y << 4) & 0x20) ^ ((Y << 6) & 0x100) ^ ((Y << 8) & 0x800);
        return bpe switch
        {
            1 => (X & 0x3) ^ ((X << 4) & 0x40) ^ ((X << 6) & 0x200) ^ yz ^ ((Z << 2) & 0x4) ^ ((Z << 3) & 0x10) ^ ((Z << 5) & 0x80) ^ ((Z << 7) & 0x400),
            2 => ((X << 1) & 0x2) ^ ((X << 5) & 0x40) ^ ((X << 7) & 0x200) ^ yz ^ ((Z << 2) & 0x4) ^ ((Z << 3) & 0x10) ^ ((Z << 5) & 0x80) ^ ((Z << 7) & 0x400),
            4 => ((X << 2) & 0x4) ^ ((X << 5) & 0x40) ^ ((X << 7) & 0x200) ^ yz ^ ((Z << 4) & 0x10) ^ ((Z << 6) & 0x80) ^ ((Z << 8) & 0x400),
            8 => ((X << 3) & 0x8) ^ ((X << 5) & 0x40) ^ ((X << 7) & 0x200) ^ ((Y << 5) & 0x20) ^ ((Y << 7) & 0x100) ^ ((Y << 9) & 0x800) ^ ((Z << 4) & 0x10) ^ ((Z << 6) & 0x80) ^ ((Z << 8) & 0x400),
            _ => ((X << 6) & 0x40) ^ ((X << 8) & 0x200) ^ ((Y << 5) & 0x20) ^ ((Y << 7) & 0x100) ^ ((Y << 9) & 0x800) ^ ((Z << 4) & 0x10) ^ ((Z << 6) & 0x80) ^ ((Z << 8) & 0x400),
        };
    }

    // Bytes the tiled texture takes: every level of every layer (or block slice of a volume).
    public static long StorageSize(TextureInfo t)
    {
        var f = t.Format;
        if (f == null || !Tiled(t)) return t.DataSize;
        int tw = f.Block ? 4 : 1;
        var (_, slice, _, _, bd) = Layout(f.BytesPerElement, (t.Width + tw - 1) / tw, (t.Height + tw - 1) / tw, t.Levels, t.Volume, t.TileMode);
        return slice * (t.Volume ? (t.Depth + bd - 1) / bd : t.Depth);
    }

    public static (int w, int h) MipSize(TextureInfo t, int level) => (Math.Max(1, t.Width >> level), Math.Max(1, t.Height >> level));
    public static int Layers(TextureInfo t) => t.Volume ? 1 : t.Depth;
    public static int Slices(TextureInfo t, int level) => t.Volume ? Math.Max(1, t.Depth >> level) : 1;

    // Detiles one level of one layer (or one slice of a volume) into linear elements and decodes it to RGBA8.
    public static byte[] Decode(byte[] d, TextureInfo t, int level, int layer, out int w, out int h, bool srgbHdr = true)
    {
        var f = t.Format ?? throw new NotSupportedException($"{Bcn.Name(t.Dxgi)} is not decoded");
        if (!Tiled(t)) throw new NotSupportedException($"tile mode {t.TileMode}{(t.Volume ? " (volume)" : "")} is not decoded");
        if (t.DataOffset < 0) throw new InvalidDataException("the texture has no pixels in this file");
        (w, h) = MipSize(t, level);
        int tw = f.Block ? 4 : 1, bpe = f.BytesPerElement;
        int ew = (w + tw - 1) / tw, eh = (h + tw - 1) / tw;
        var (mips, sliceSize, bw, bh, bd) = Layout(bpe, (t.Width + tw - 1) / tw, (t.Height + tw - 1) / tw, t.Levels, t.Volume, t.TileMode);
        int blockBytes = BlockBytes(t.TileMode);
        var m = mips[level];
        int z = t.Volume ? layer : 0;
        long baseOff = t.DataOffset + (t.Volume ? (long)(z / bd) * sliceSize : (long)layer * sliceSize) + m.Offset;
        int zz = z % bd;
        var lin = new byte[ew * eh * bpe];
        int blocksPerRow = m.Pitch / bw;
        for (int y = 0; y < eh; y++)
            for (int x = 0; x < ew; x++)
            {
                int X = m.Tail ? x + m.TailX : x, Y = m.Tail ? y + m.TailY : y;
                long block = m.Tail ? 0 : (long)(Y / bh) * blocksPerRow + X / bw;
                uint inBlock = t.Volume ? Offset4KVolume(X % bw, Y % bh, zz, bpe) : t.TileMode == Tile64K ? Offset64K(X % bw, Y % bh, bpe) : Offset4K(X % bw, Y % bh, bpe);
                long src = baseOff + block * blockBytes + inBlock;
                if (src + bpe <= d.Length) Buffer.BlockCopy(d, (int)src, lin, (y * ew + x) * bpe, bpe);
            }
        return Bcn.Decode(f, lin, w, h, srgbHdr);
    }
}
