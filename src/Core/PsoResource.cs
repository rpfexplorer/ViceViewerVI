using System.Buffers.Binary;

namespace ViceViewerVI.Core;

// PSO resources ("0DRP" at +0x10 of the virtual block: vehicle metadata, map and type files), read far enough to find
// objects by their structure and members by their name hash (the decoded bytes, with the 16-byte resource header):
//   +0x28 the structure schemas, u16 count at +0x48: 32 bytes each { u64 name (its low 32 bits the structure's hash),
//         8 bytes, u64 pointer to the members, u32 size, u16, u16 member count }; a member is 16 bytes { u32 name hash,
//         u32 offset, u8 type, ... }
//   +0x38 the regions, u16 count at +0x4c: 16 bytes each { u32 kind, u32 bytes, u64 pointer }; a region whose kind is a
//         structure's hash holds objects of that structure one after the other
//   a reference is a u64: the region's number from 1 in its low 20 bits, the byte offset in it from bit 20
public sealed class PsoResource
{
    readonly byte[] _d;
    public readonly Dictionary<uint, (int Size, Dictionary<uint, int> Members)> Structs = new();
    public readonly List<(uint Kind, int At, int Bytes)> Regions = new();

    public static bool Is(byte[] d) => d.Length >= 0x60 && d[0x20] == '0' && d[0x21] == 'D' && d[0x22] == 'R' && d[0x23] == 'P';

    // A PSIN file (little-endian LSCH form) read the same way: its blocks are the regions, LSCH the schemas.
    public static PsoResource FromPsin(byte[] d) => new(d, true);

    PsoResource(byte[] d, bool psin)
    {
        _d = d;
        var secs = Pso.Sections(d);
        (int off, int size) Sec(string t) => secs.FirstOrDefault(x => x.tag == t) is { tag: not null } x ? (x.off, x.size) : throw new InvalidDataException($"PSIN: no {t}");
        var (po, ps) = Sec("PSIN"); var (lo, ls) = Sec("LSCH"); var (ro, _) = Sec("LRSC");
        int nStruct = U16(ro + 8 + 0x38), nBlock = (int)U32(ro + 8 + 0x3c);
        // the block list {hash, length, 8 bytes}, 8 bytes, then the blocks, each 16-aligned
        int data = po + 8 + 16 * nBlock + 8;
        for (int i = 0; i < nBlock; i++)
        {
            int len = (int)U32(po + 8 + 16 * i + 4);
            Regions.Add((U32(po + 8 + 16 * i), data, len));
            data = (data + len + 15) & ~15;
        }
        if (data > po + ps) throw new InvalidDataException("PSIN: blocks run past PSIN");
        // all structure headers (32 bytes: hash, ..., size +0x18, member count +0x1E), then all their members (16 bytes)
        int m = lo + 8 + 32 * nStruct;
        for (int i = 0; i < nStruct; i++)
        {
            int h = lo + 8 + 32 * i, n = U16(h + 0x1e);
            var mem = new Dictionary<uint, int>();
            for (int k = 0; k < n; k++, m += 16) mem.TryAdd(U32(m), (int)U32(m + 4));
            Structs.TryAdd(U32(h), ((int)U32(h + 0x18), mem));
        }
        if (m != lo + ls) throw new InvalidDataException("PSIN: LSCH size does not match its counts");
    }

    public PsoResource(byte[] d)
    {
        if (!Is(d)) throw new InvalidDataException("not a PSO resource (no 0DRP)");
        _d = d;
        int schemas = Ptr(16 + 0x28), regions = Ptr(16 + 0x38);
        for (int i = 0, n = U16(16 + 0x48); i < n; i++)
        {
            int s = schemas + 32 * i, members = Ptr(s + 16);
            var m = new Dictionary<uint, int>();
            for (int k = 0, c = U16(s + 30); k < c; k++) m.TryAdd(U32(members + 16 * k), (int)U32(members + 16 * k + 4));
            Structs.TryAdd(U32(s), ((int)U32(s + 24), m));
        }
        for (int i = 0, n = U16(16 + 0x4c); i < n; i++)
        {
            int r = regions + 16 * i, bytes = (int)U32(r + 4), at = bytes > 0 ? Ptr(r + 8) : 0;
            if (at + (long)bytes > _d.Length) throw new InvalidDataException($"PSO region {i} runs past the end");
            Regions.Add((U32(r), at, bytes));
        }
    }

    public uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(_d.AsSpan(o));
    public ushort U16(int o) => BinaryPrimitives.ReadUInt16LittleEndian(_d.AsSpan(o));
    public ulong U64(int o) => BinaryPrimitives.ReadUInt64LittleEndian(_d.AsSpan(o));
    public float F32(int o) => BinaryPrimitives.ReadSingleLittleEndian(_d.AsSpan(o));
    public byte U8(int o) => _d[o];

    int Ptr(int o)
    {
        ulong p = U64(o);
        if (p < 0x50000000 || p - 0x50000000 + 16 > (ulong)_d.Length) throw new InvalidDataException($"PSO pointer 0x{p:x} out of the resource");
        return (int)(p - 0x50000000) + 16;
    }

    // Where the objects of a structure start
    public IEnumerable<int> Objects(uint kind)
    {
        if (!Structs.TryGetValue(kind, out var s) || s.Size <= 0) yield break;
        foreach (var r in Regions)
            if (r.Kind == kind)
                for (int j = 0; j + s.Size <= r.Bytes; j += s.Size) yield return r.At + j;
    }

    // The byte place of a member of the object at o, or -1 when the structure has no such member
    public int At(uint kind, int o, uint member) => Structs.TryGetValue(kind, out var s) && s.Members.TryGetValue(member, out int off) ? o + off : -1;

    // Every structure that has all these members
    public IEnumerable<uint> KindsWith(params uint[] members) => Structs.Where(s => members.All(s.Value.Members.ContainsKey)).Select(s => s.Key);

    // An array member { u32 count, u32, u64 reference }: where its elements start and how many there are
    public (int At, int Count) Array(int at)
    {
        int n = (int)U32(at);
        if (n == 0) return (0, 0);
        ulong r = U64(at + 8);
        int region = (int)(r & 0xfffff) - 1;
        if (region < 0 || region >= Regions.Count) throw new InvalidDataException("PSO reference to no region");
        int start = Regions[region].At + (int)(r >> 20);
        if (start > Regions[region].At + Regions[region].Bytes) throw new InvalidDataException("PSO reference past its region");
        return (start, n);
    }

    public List<uint> HashArray(int at)
    {
        var (s, n) = Array(at);
        if (s + 4L * n > _d.Length) throw new InvalidDataException("PSO array runs past the end");
        return Enumerable.Range(0, n).Select(i => U32(s + 4 * i)).ToList();
    }
}
