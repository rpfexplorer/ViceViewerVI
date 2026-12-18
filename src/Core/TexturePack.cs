using System.Buffers.Binary;

namespace ViceViewerVI.Core;

// A texture pack (.ttpf, magic ETPF): the streamed textures of the world, loose files under data/ttdb. Read from the
// files themselves:
//   header  "ETPF", u32 0x270, u32 count, u32 (not used here)
//   count records of 16 bytes:
//     u32 a: bits 0-13 width - 1, bits 14-27 height - 1, bits 28-31 the last level (0: one level per step)
//     u32 b: bits 0-2 the steps the texture streams in, bits 3-9 the DXGI format, bits 10-20 slices - 1 (cube: 6)
//     u32 c: bits 0-20 the 4 KB page of the file where the texture starts, bits 21-25 the pages of the small levels
//            (bits 21-31 zero: the steps are 64 KB aligned)
//     u32 d: (not used here)
//   count u64 texture hashes, sorted (how textures are looked up; the file holds no names)
// The pixels are stored as they are (no compression, no encryption), smallest first and level 0 last: the small levels,
// then one level per streamed step up to level 0 (when the last level field is 0, the small levels are the last step).
// Level 0 over 64 KB with no smaller levels, or uncompressed with 2+ bytes a texel, or streamed in steps that sit on
// 64 KB (word c bits 21-31 zero; the steps are then 64 KB swizzled too), is in the 64 KB standard swizzle, the rest in
// the 4 KB one. Arrays and cube maps: see ArrayLevel0. A texture's space runs to the next one's page; the rest is zero.
public sealed class PackTexture
{
    public int Index;
    public ulong Hash;
    public long Offset, Space;   // file offset of the texture, bytes up to the next texture (or the end of the file)
    public long Level0;          // where level 0 starts in the texture's space
    public int Levels;           // levels in the pack; Info describes level 0 alone
    public int Steps, Field; public uint C21;   // the record's step count, level field and word c bits 21-31
    public TextureInfo Info = new();
    public string Name => $"0x{Hash:x16}";
}

// Every pack's textures by name hash, built once per game folder (352,462 textures in 0.4 s).
public sealed class PackIndex
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<PackIndex>> All = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<ulong, (string pack, PackTexture t)> _map = new();
    // With crypto, the duplicates table is read too (once per game folder).
    public static PackIndex For(string dump, CryptoContext? crypto = null)
    {
        var p = All.GetOrAdd(dump, d => new Lazy<PackIndex>(() => new PackIndex(d))).Value;
        if (crypto != null) p.LoadDuplicates(dump, crypto);
        return p;
    }

    // textures.rpf's duplicates table (EDUP): u32 count n at +4, then n pairs { u64 hash a model names, u64 hash a pack
    // holds }. 17,431 pairs in 01.003.000, every second hash in a pack and no first one; models reach their map only
    // through it on thousands of geometries.
    // shortcut: textures.rpf only; other archives may hold small tables (a few dozen pairs); scan them if maps stay grey.
    volatile Dictionary<ulong, ulong>? _alias;
    readonly object _aliasLock = new();
    void LoadDuplicates(string dump, CryptoContext crypto)
    {
        if (_alias != null) return;
        lock (_aliasLock)
        {
            if (_alias != null) return;
            var alias = new Dictionary<ulong, ulong>();
            try
            {
                string path = Path.Combine(dump, "textures.rpf");
                if (GameFs.FileExists(path))
                {
                    var a = new Archive(crypto, GameFs.Open(path), "textures.rpf");
                    foreach (var e in a.Entries.Where(e => e.ResType < 0 && !e.IsDirectoryLike && e.Size >= 8))
                    {
                        Formats.Probe(e);
                        if (e.Magic != "EDUP") continue;
                        var d = a.ReadDecoded(e);
                        long n = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4));
                        for (long i = 0; i < n && 24 + 16 * i <= d.Length; i++)
                            alias.TryAdd(BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan((int)(8 + 16 * i))), BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan((int)(16 + 16 * i))));
                    }
                }
            }
            catch { }   // no table: textures are found by their own hash only
            _alias = alias;
        }
    }
    public int Duplicates => _alias?.Count ?? 0;
    ulong Stored(ulong hash) => _map.ContainsKey(hash) || _alias is not { } a || !a.TryGetValue(hash, out var s) ? hash : s;

    PackIndex(string dump)
    {
        string ttdb = Path.Combine(dump, "data", "ttdb");
        if (!GameFs.DirectoryExists(ttdb)) return;
        foreach (var pack in GameFs.Files(ttdb, "*.ttpf", recursive: true))
            foreach (var t in TexturePack.Read(pack)) _map.TryAdd(t.Hash, (pack, t));
    }

    public int Count => _map.Count;
    public bool Has(ulong hash) => _map.ContainsKey(Stored(hash));
    public bool IsSrgb(ulong hash) => _map.TryGetValue(Stored(hash), out var v) && v.t.Info.Format is { Srgb: true };
    public bool TryGet(ulong hash, out string pack, out PackTexture t)
    {
        bool ok = _map.TryGetValue(Stored(hash), out var v);
        (pack, t) = v;
        return ok;
    }
}

public static class TexturePack
{
    public static bool IsPack(ReadOnlySpan<byte> b) => b.Length >= 16 && b[0] == 'E' && b[1] == 'T' && b[2] == 'P' && b[3] == 'F';

    public static List<PackTexture> Read(string path)
    {
        using var f = GameFs.OpenRead(path);
        var head = new byte[16];
        f.ReadExactly(head);
        if (!IsPack(head)) throw new InvalidDataException("ttpf: no ETPF header");
        int n = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(8));
        if (n < 0 || 16 + 24L * n > f.Length) throw new InvalidDataException($"ttpf: {n} textures do not fit in the file");
        var tab = new byte[24 * n];
        f.ReadExactly(tab);
        var list = new List<PackTexture>(n);
        for (int i = 0; i < n; i++)
        {
            var r = tab.AsSpan(16 * i);
            uint a = BinaryPrimitives.ReadUInt32LittleEndian(r), b = BinaryPrimitives.ReadUInt32LittleEndian(r[4..]), c = BinaryPrimitives.ReadUInt32LittleEndian(r[8..]);
            int w = (int)(a & 0x3fff) + 1, h = (int)((a >> 14) & 0x3fff) + 1, field = (int)(a >> 28), steps = (int)(b & 7);
            // the field counts levels in a texture that is not streamed; otherwise it is the last level (0: one level a step)
            int levels = steps == 0 ? Math.Max(1, field) : field == 0 ? steps : field + 1;
            int depth = (int)((b >> 10) & 0x7ff) + 1;
            var info = new TextureInfo { Width = w, Height = h, Depth = 1, Dimension = 1, Dxgi = (int)((b >> 3) & 0x7f), Levels = 1, TileMode = TextureDict.Tile4K };
            var fmt = info.Format;
            if (fmt != null && TextureDict.StorageSize(info) > 65536 && (levels == 1 || (!fmt.Block && fmt.BytesPerElement >= 2)))
                info.TileMode = TextureDict.Tile64K;
            // a streamed texture whose steps sit on 64 KB has them, level 0 too, in the 64 KB swizzle (checked by eye on weapons)
            if (steps >= 2 && (c >> 21) == 0 && fmt != null && TextureDict.StorageSize(info) > 65536) info.TileMode = TextureDict.Tile64K;
            // arrays and cube maps (depth > 1) are whole slices one after another, every level each; a streamed one holds a
            // whole smaller array per step (ArrayLevel0), or with steps on 64 KB the slices' level 0 alone, last (Level0Offset)
            // with word c bits 21-31 zero and at most one step, a mipped array is whole slices in the 64 KB swizzle
            bool slices = depth > 1, steps64 = (steps >= 2 || (slices && steps == 1 && levels > 1)) && (c >> 21) == 0, whole = steps == 0 || levels == 1 || (c >> 21) == 0;
            if (slices && steps == 1 && steps64) info.TileMode = TextureDict.Tile64K;
            if (slices) { info.Depth = depth; info.Levels = whole && !steps64 ? levels : steps64 ? 1 : FullLevels(w, h); }
            if (slices && (c >> 21) == 0 && !steps64 && levels > 1) info.TileMode = TextureDict.Tile64K;
            list.Add(new PackTexture
            {
                Index = i,
                Hash = BinaryPrimitives.ReadUInt64LittleEndian(tab.AsSpan(16 * n + 8 * i)),
                Offset = (long)(c & 0x1fffff) * 4096,
                Levels = levels, Steps = steps, Field = field, C21 = c >> 21,
                Level0 = fmt == null ? 0 : slices && !steps64 ? (whole ? 0 : ArrayLevel0(info, steps)) : levels == 1 ? 0 : Level0Offset(info, levels, steps, field, c >> 21),
                Info = info,
            });
        }
        // a texture's space ends where the next one starts
        var byStart = list.OrderBy(t => t.Offset).ToList();
        for (int i = 0; i < byStart.Count; i++)
            byStart[i].Space = (i + 1 < byStart.Count ? byStart[i + 1].Offset : f.Length) - byStart[i].Offset;
        foreach (var t in list)
        {
            t.Info.Name = t.Name;
            t.Info.DataSize = Math.Max(0, t.Space - t.Level0);
        }
        return list;
    }

    // Bytes before level 0: the small levels, then the big ones (one level a step), each step on 64 KB when c says none
    // are small.
    static long Level0Offset(TextureInfo l0, int levels, int steps, int field, uint small)
    {
        TextureInfo At(int level, int count) => new() { Width = Math.Max(1, l0.Width >> level), Height = Math.Max(1, l0.Height >> level), Depth = l0.Depth, Dimension = 1, Dxgi = l0.Dxgi, TileMode = l0.TileMode, Levels = count };
        if (steps < 2 && small == 0) return TextureDict.StorageSize(At(0, levels)) - TextureDict.StorageSize(l0);   // not streamed: one chain
        long off = 0;
        if (small == 0)
        {
            // these steps are laid out in the 64 KB swizzle (seen on 2:1 textures, where it differs from the 4 KB one), each
            // for every slice of an array; the last holds every smaller level down to 1 px (one level when the field is 0)
            for (int k = 1; k < steps; k++)
            {
                var s = At(k, k < steps - 1 || field == 0 ? 1 : FullLevels(l0.Width, l0.Height) - k); s.TileMode = TextureDict.Tile64K;
                off += (TextureDict.StorageSize(s) + 65535) / 65536 * 65536;
            }
            return off;
        }
        off = (small & 31) * 4096L;
        for (int k = 1, big = field == 0 ? steps - 2 : steps - 1; k <= big; k++)
            off += TextureDict.StorageSize(At(k, 1));
        return off;
    }

    static int FullLevels(int w, int h) => 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Max(w, h));

    // A streamed array or cube map: first the whole array at level `steps` (every smaller level), then per step k = steps - 1
    // down to 1 the whole array from level k, followed by 2 empty pages a slice when level k is 128 px or wider; level 0's
    // array comes last. Seen on cube maps of 64 to 512 px.
    static long ArrayLevel0(TextureInfo l0, int steps)
    {
        TextureInfo At(int k) => new() { Width = Math.Max(1, l0.Width >> k), Height = Math.Max(1, l0.Height >> k), Depth = l0.Depth, Dimension = 1,
            Dxgi = l0.Dxgi, TileMode = l0.TileMode, Levels = Math.Max(1, l0.Levels - k) };
        long off = l0.Levels > steps ? TextureDict.StorageSize(At(steps)) : 0;
        for (int k = steps - 1; k >= 1; k--)
            off += TextureDict.StorageSize(At(k)) + (Math.Max(l0.Width, l0.Height) >> k >= 128 ? 2 * 4096L * l0.Depth : 0);
        return off;
    }

    // Where a texture's data really ends (the last page that is not zero), against where its level 0 is taken to end:
    // "exact", "zero-tail" (only zero pages after it, in its space) or "BAD". For checking the layout rules.
    public static string Check(Stream f, PackTexture t) => Check(f, t, out _, out _);
    public static string Check(Stream f, PackTexture t, out long needPages, out long endPages)
    {
        long need = t.Level0 + TextureDict.StorageSize(t.Info), end = 0;
        var page = new byte[4096];
        for (long p = (t.Space + 4095) / 4096 - 1; p >= 0 && end == 0; p--)
        {
            f.Position = t.Offset + p * 4096;
            int n = f.Read(page, 0, (int)Math.Min(4096, t.Space - p * 4096));
            if (page.AsSpan(0, n).IndexOfAnyExcept((byte)0) >= 0) end = p * 4096 + n;
        }
        needPages = (need + 4095) / 4096; endPages = (end + 4095) / 4096;
        return needPages == endPages ? "exact" : needPages > endPages && need <= t.Space ? "zero-tail" : "BAD";
    }

    // Level 0's bytes (at most its space in the file), as TextureDict.Decode reads them with Info.
    public static byte[] ReadPixels(string path, PackTexture t)
    {
        long size = Math.Min(t.Info.DataSize, Math.Max(TextureDict.StorageSize(t.Info), 0));
        var d = new byte[Math.Min(size, int.MaxValue)];
        using var f = GameFs.OpenRead(path);
        f.Position = t.Offset + t.Level0;
        f.ReadExactly(d);
        return d;
    }
}
