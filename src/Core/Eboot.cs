using System.Buffers.Binary;

namespace ViceViewerVI.Core;

// The dump's decrypted eboot.bin (an ELF): segment reads by virtual address, R_X86_64_RELATIVE relocations, and
// the pieces of the game's RPF9 crypto that live in it (key table, static white-box tables, root descriptor IV).
// Nothing is copied out of it into files; everything is read at start (RPF9.md, the engine notes 5.2). Each piece is found
// by its shape or by the code that uses it, so every version of the eboot works (checked on 01.002.001, 01.002.002 and
// 01.003.000, where they sit at different addresses).
public sealed class Eboot
{
    public const uint RootKeyId = 0x10000005;
    ulong KeyTable;                          // {u64 id, u64 ptr, u64 len 0x10f4}, ids key << 32 | 0x02000000

    readonly byte[] _file;
    readonly List<(ulong va, long off, long size)> _segs = new();
    readonly Dictionary<ulong, ulong> _relative = new();

    public string Path { get; }
    public Dictionary<ulong, byte[]> Keys { get; } = new();       // key-table id -> blob (0x10f4: magic + tables)
    public WhiteBoxTables Decrypt { get; }
    public WhiteBoxTables Encrypt { get; }
    public byte[] RootIv { get; }

    public Eboot(string path)
    {
        Path = path;
        _file = GameFs.ReadAll(path);
        if (_file.Length < 0x40 || BinaryPrimitives.ReadUInt32LittleEndian(_file) != 0x464C457F)
            throw new InvalidDataException("eboot.bin is not a decrypted ELF (a signed eboot cannot be read)");
        ulong phoff = U64(0x20); int phnum = BinaryPrimitives.ReadUInt16LittleEndian(_file.AsSpan(0x38));
        ulong dynOff = 0, dynSize = 0;
        for (int i = 0; i < phnum; i++)
        {
            int p = (int)phoff + i * 56;
            uint type = U32(p);
            long off = (long)U64(p + 8); ulong va = U64(p + 16); long fs = (long)U64(p + 32);
            if (type == 1 && fs > 0) _segs.Add((va, off, fs));
            if (type == 2) { dynOff = (ulong)off; dynSize = (ulong)fs; }
        }
        KeyTable = FindKeyTable();
        LoadRelocations(dynOff, dynSize);
        LoadKeys();
        // the white-box tables: 4 KB of 16 byte permutations, then 16 KB of round words; decrypt is the first such table,
        // the CTR keystream's the third, 0xA000 on
        ulong dec = FindWhiteBox();
        Decrypt = new WhiteBoxTables(Read(dec, 4096), Read(dec + 0x1000, 16384));
        Encrypt = new WhiteBoxTables(Read(dec + 0xA000, 4096), Read(dec + 0xB000, 16384));
        RootIv = Read(FindRootIv(), 16);
    }

    IEnumerable<(long off, long size, ulong va)> Data() => _segs.Skip(1).Select(s => (s.off, s.size, s.va));

    ulong FindKeyTable()
    {
        bool Entry(long o) => o + 24 <= _file.Length && U64(o + 16) == 0x10F4 && U32(o) == 0x02000000;
        foreach (var (off, size, va) in Data())
            for (long o = off + 8; o + 48 <= off + size; o += 8)
                if (Entry(o) && Entry(o + 24) && !Entry(o - 24) && U64(o - 8) != 0x10F4 && U64(o - 8) != 0x20)
                    return va + (ulong)(o - off);
        throw new InvalidDataException("eboot: no key table found (not this game's eboot?)");
    }

    ulong FindWhiteBox()
    {
        var seen = new bool[256];
        bool Perm(long o)
        {
            Array.Clear(seen);
            for (int i = 0; i < 256; i++) { if (seen[_file[o + i]]) return false; seen[_file[o + i]] = true; }
            return true;
        }
        foreach (var (off, size, va) in Data())
            for (long o = off; o + 0xA000 + 0x5000 <= off + size; o += 16)
                if (Perm(o) && Enumerable.Range(1, 15).All(r => Perm(o + 256 * r)) && Perm(o + 0xA000))
                    return va + (ulong)(o - off);
        throw new InvalidDataException("eboot: no white-box tables found (not this game's eboot?)");
    }

    // The root IV: the code that sets up the root key loads it just before it stores the key id,
    //   vmovups xmm0, [rip + iv] ... mov dword [rip + x], 0x10000005
    ulong FindRootIv()
    {
        var (off, size, va) = (_segs[0].off, _segs[0].size, _segs[0].va);
        ReadOnlySpan<byte> store = [0xC7, 0x05], id = [0x05, 0x00, 0x00, 0x10], load = [0xC5, 0xF8, 0x10, 0x05];
        for (long o = off + 40; o + 10 <= off + size; o++)
        {
            if (_file[o] != 0xC7 || !_file.AsSpan((int)o, 2).SequenceEqual(store) || !_file.AsSpan((int)o + 6, 4).SequenceEqual(id)) continue;
            int k = _file.AsSpan((int)o - 40, 40).LastIndexOf(load);
            if (k < 0) continue;
            long at = o - 40 + k;
            return va + (ulong)(at - off) + 8 + (ulong)(long)BinaryPrimitives.ReadInt32LittleEndian(_file.AsSpan((int)at + 4));
        }
        throw new InvalidDataException("eboot: the root key's IV was not found (not this game's eboot?)");
    }

    ulong U64(long o) => BinaryPrimitives.ReadUInt64LittleEndian(_file.AsSpan((int)o));
    uint U32(long o) => BinaryPrimitives.ReadUInt32LittleEndian(_file.AsSpan((int)o));

    public byte[] Read(ulong va, int n)
    {
        foreach (var s in _segs)
            if (va >= s.va && va + (ulong)n <= s.va + (ulong)s.size)
                return _file.AsSpan((int)(s.off + (long)(va - s.va)), n).ToArray();
        throw new InvalidDataException($"eboot: VA 0x{va:x} not in a loaded segment (another eboot version?)");
    }

    ulong ReadPtr(ulong va) =>
        _relative.TryGetValue(va, out var a) ? a : BinaryPrimitives.ReadUInt64LittleEndian(Read(va, 8));

    void LoadRelocations(ulong dynOff, ulong dynSize)
    {
        ulong rela = 0, relaSz = 0;
        for (ulong o = 0; o + 16 <= dynSize; o += 16)
        {
            long tag = (long)U64((long)(dynOff + o)); ulong val = U64((long)(dynOff + o + 8));
            if (tag == 7) rela = val; else if (tag == 8) relaSz = val; else if (tag == 0) break;
        }
        if (rela == 0) return;
        // Only the key table's pointers are needed: keep RELATIVE relocations in its range.
        byte[] r = Read(rela, (int)relaSz);
        for (int i = 0; i + 24 <= r.Length; i += 24)
        {
            ulong off = BinaryPrimitives.ReadUInt64LittleEndian(r.AsSpan(i));
            uint type = (uint)BinaryPrimitives.ReadUInt64LittleEndian(r.AsSpan(i + 8));
            if (type == 8 && off >= KeyTable && off < KeyTable + 24 * 64)
                _relative[off] = BinaryPrimitives.ReadUInt64LittleEndian(r.AsSpan(i + 16));
        }
    }

    void LoadKeys()
    {
        for (int i = 0; i < 64; i++)
        {
            ulong e = KeyTable + (ulong)(24 * i);
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(Read(e, 8));
            ulong ptr = ReadPtr(e + 8);
            ulong len = BinaryPrimitives.ReadUInt64LittleEndian(Read(e + 16, 8));
            if (ptr == 0 && len == 0) break;
            if (len == 0x10F4 && ptr != 0) Keys[id] = Read(ptr, (int)len);
        }
        if (Keys.Count == 0) throw new InvalidDataException("eboot: key table is empty (wrong eboot?)");
    }

    // RPF9 calls the factory with direction 1: table id = key_id << 32 | 0x02000000 (the engine notes 5.2.2).
    public WhiteBoxKey? Key(uint keyId) =>
        Keys.TryGetValue(((ulong)keyId << 32) | 0x02000000, out var b) ? new WhiteBoxKey(b) : null;
}
