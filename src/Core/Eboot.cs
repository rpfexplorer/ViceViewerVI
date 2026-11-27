using System.Buffers.Binary;

namespace ViceViewerVI.Core;

// The dump's decrypted eboot.bin (an ELF): segment reads by virtual address, R_X86_64_RELATIVE relocations, and
// the pieces of the game's RPF9 crypto that live in it (key table, static white-box tables, root descriptor IV).
// Nothing is copied out of it into files; everything is read at start (RPF9.md, the engine notes 5.2).
public sealed class Eboot
{
    // Addresses are eboot VAs (ELF p_vaddr, base 0) of the 01.002.001 eboot; Validate() checks them.
    const ulong KeyTable = 0x9ED4620;        // {u64 id, u64 ptr, u64 len}, read by 0x396D390
    const ulong DecBytes = 0x9B33D80;        // 16 x 256 input bytes, block decrypt 0x4369B00
    const ulong DecWords = 0x9B34D80;        // 16 x 256 u32 round tables, 0x4369B00
    const ulong EncBytes = 0x9B3DD80;        // same for the CTR keystream 0x2AE0A70
    const ulong EncWords = 0x9B3ED80;
    const ulong RootIvVa = 0x9AC0A80;        // root TOC node IV, set up in 0x8E1100 (key id 0x10000005, algo 16)
    public const uint RootKeyId = 0x10000005;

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
        _file = File.ReadAllBytes(path);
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
        LoadRelocations(dynOff, dynSize);
        LoadKeys();
        Decrypt = new WhiteBoxTables(Read(DecBytes, 4096), Read(DecWords, 16384));
        Encrypt = new WhiteBoxTables(Read(EncBytes, 4096), Read(EncWords, 16384));
        RootIv = Read(RootIvVa, 16);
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
