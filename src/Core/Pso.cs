using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace ViceViewerVI.Core;

// PSO: RAGE parser data. Two layouts are in the dump (the engine notes 5.7):
//  - PSIN PMAP PSCH PSIG STNS CHKS (big-endian, the older layout): PMAP lists the data blocks inside PSIN, PSCH the
//    structures and enums, with the parser's member types (parMemberType).
//  - PSIN LSCH LENM LSNS LGID LRSC CHKS (little-endian): PSIN starts with the block list, LSCH holds the structures
//    (all headers, then all members), LENM the enums, LRSC the counts and the root block. Member types are the
//    resource-meta numbering (0x21 float, 0x4a hash, 0x52 array ...).
// Names are joaat hashes; a name is shown when the name list knows it, else hash_XXXXXXXX. A member whose type is not
// understood is shown as hex of its bytes, so a file always decodes.
public static class Pso
{
    sealed class Member { public uint Hash; public int Offset, Type, Sub, RefIndex; public uint RefKey; }
    sealed class Struct { public uint Hash; public int Size; public List<Member> Members = new(); }
    sealed record Block(uint Hash, int Offset, int Length);

    sealed class Doc
    {
        public byte[] B = Array.Empty<byte>();
        public bool Big, Par;   // Par: PSCH layout and parMemberType numbering
        public List<Block> Blocks = new();
        public Dictionary<uint, Struct> Structs = new();
        public Dictionary<uint, Dictionary<long, uint>> Enums = new();
        public int Root;        // 1-based block index
        public Func<uint, string?> Name = _ => null;
        public Func<ulong, string?> Name64 = _ => null;
        public int Nodes;

        public uint U32(int o) => Big ? BinaryPrimitives.ReadUInt32BigEndian(B.AsSpan(o)) : BinaryPrimitives.ReadUInt32LittleEndian(B.AsSpan(o));
        public ushort U16(int o) => Big ? BinaryPrimitives.ReadUInt16BigEndian(B.AsSpan(o)) : BinaryPrimitives.ReadUInt16LittleEndian(B.AsSpan(o));
        public ulong U64(int o) => Big ? BinaryPrimitives.ReadUInt64BigEndian(B.AsSpan(o)) : BinaryPrimitives.ReadUInt64LittleEndian(B.AsSpan(o));
        public float F32(int o) => BitConverter.Int32BitsToSingle((int)U32(o));
        public string N(uint h) => Name(h) ?? $"hash_{h:X8}";
    }

    public static bool IsPso(ReadOnlySpan<byte> b) => b.Length >= 8 && b[0] == 'P' && b[1] == 'S' && b[2] == 'I' && b[3] == 'N';

    // Sections in file order: tag, offset, size (big-endian sizes, header included).
    public static List<(string tag, int off, int size)> Sections(byte[] b)
    {
        var l = new List<(string, int, int)>();
        for (int o = 0; o + 8 <= b.Length;)
        {
            string t = Encoding.ASCII.GetString(b, o, 4);
            int n = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o + 4));
            if (n < 8 || o + n > b.Length || !t.All(char.IsLetterOrDigit)) throw new InvalidDataException($"PSO: bad section at 0x{o:x}");
            l.Add((t, o, n)); o += n;
        }
        return l;
    }

    // names: joaat name of a 32-bit hash; names64: name of a 64-bit hash (the archive path hash) when known
    public static RbfNode Parse(byte[] b, Func<uint, string?>? names = null, Func<ulong, string?>? names64 = null)
    {
        var d = new Doc { B = b, Name = names ?? (_ => null), Name64 = names64 ?? (_ => null) };
        var secs = Sections(b);
        (int off, int size)? Sec(string t) { foreach (var s in secs) if (s.tag == t) return (s.off, s.size); return null; }
        var psin = Sec("PSIN") ?? throw new InvalidDataException("PSO: no PSIN");
        if (Sec("PSCH") is { } psch) ReadPar(d, psin, Sec("PMAP") ?? throw new InvalidDataException("PSO: PSCH without PMAP"), psch);
        else if (Sec("LSCH") is { } lsch) ReadMeta(d, psin, lsch, Sec("LENM"), Sec("LRSC") ?? throw new InvalidDataException("PSO: LSCH without LRSC"));
        else throw new InvalidDataException("PSO: no schema (PSCH or LSCH)");

        if (d.Root < 1 || d.Root > d.Blocks.Count) throw new InvalidDataException($"PSO: root block {d.Root} of {d.Blocks.Count}");
        var rb = d.Blocks[d.Root - 1];
        var root = StructNode(d, d.N(rb.Hash), rb.Hash, rb.Offset, 0);
        root.Attributes.Insert(0, ("layout", d.Par ? "PSO (PMAP/PSCH)" : "PSO (LSCH)"));
        foreach (var s in secs.Where(s => s.tag is not ("PSIN" or "PMAP" or "PSCH" or "LSCH" or "LENM" or "LRSC" or "CHKS")))
            root.Attributes.Add(("section_" + s.tag, $"{s.size - 8} bytes"));
        return root;
    }

    // ---------------------------------------------------------------- LSCH layout

    static void ReadMeta(Doc d, (int off, int size) psin, (int off, int size) lsch, (int off, int size)? lenm, (int off, int size) lrsc)
    {
        d.Big = false;
        int r = lrsc.off + 8;
        d.Root = (int)d.U32(r + 0x10);
        int nStruct = d.U16(r + 0x38), nEnum = d.U16(r + 0x3a), nBlock = (int)d.U32(r + 0x3c);
        // PSIN: the block list {hash, length, pointer placeholder}, 8 pad bytes, then the blocks, each 16-aligned
        int p = psin.off + 8, data = p + 16 * nBlock + 8;
        for (int i = 0; i < nBlock; i++)
        {
            uint h = d.U32(p + 16 * i); int len = (int)d.U32(p + 16 * i + 4);
            d.Blocks.Add(new Block(h, data, len));
            data = (data + len + 15) & ~15;
        }
        if (data > psin.off + psin.size) throw new InvalidDataException("PSO: blocks run past PSIN");
        p = lsch.off + 8;
        var list = new List<Struct>();
        for (int i = 0; i < nStruct; i++, p += 0x20)
        {
            var s = new Struct { Hash = d.U32(p), Size = (int)d.U32(p + 0x18) };
            s.Members.Capacity = d.U16(p + 0x1e);
            list.Add(s);
        }
        foreach (var s in list)
            for (int i = 0, n = s.Members.Capacity; i < n; i++, p += 16)
                s.Members.Add(new Member { Hash = d.U32(p), Offset = (int)d.U32(p + 4), Type = d.B[p + 8], Sub = d.B[p + 9], RefIndex = d.U16(p + 10), RefKey = d.U32(p + 12) });
        if (p != lsch.off + lsch.size) throw new InvalidDataException("PSO: LSCH size does not match its counts");
        foreach (var s in list) d.Structs[s.Hash] = s;
        if (lenm is { } e)
        {
            p = e.off + 8;
            // all enum headers {hash, key, values pointer, count}, then all values {s64 value, u32 name hash, pad}
            var heads = new List<(uint h, int n)>();
            for (int i = 0; i < nEnum; i++, p += 0x18) heads.Add((d.U32(p), (int)d.U32(p + 0x10)));
            foreach (var (h, n) in heads)
            {
                var vals = new Dictionary<long, uint>();
                for (int k = 0; k < n; k++, p += 16) vals[(long)d.U64(p)] = d.U32(p + 8);
                d.Enums[h] = vals;
            }
            if (p != e.off + e.size) throw new InvalidDataException("PSO: LENM size does not match its counts");
        }
    }

    // ---------------------------------------------------------------- PMAP/PSCH layout

    static void ReadPar(Doc d, (int off, int size) psin, (int off, int size) pmap, (int off, int size) psch)
    {
        d.Big = true; d.Par = true;
        int p = pmap.off + 8;
        d.Root = (int)d.U32(p);
        int n = d.U16(p + 8);
        for (int i = 0; i < n; i++)
        {
            int e = p + 0x10 + 16 * i;
            int off = (int)d.U32(e + 4), len = (int)d.U32(e + 12);
            if (off + len > psin.size) throw new InvalidDataException("PSO: PMAP block past PSIN");
            d.Blocks.Add(new Block(d.U32(e), psin.off + off, len));
        }
        p = psch.off + 8;
        int count = (int)d.U32(p);
        for (int i = 0; i < count; i++)
        {
            uint h = d.U32(p + 4 + 8 * i);
            int o = psch.off + (int)d.U32(p + 8 + 8 * i);
            int kind = d.B[o], cnt = d.U16(o + 2);
            if (kind == 0)
            {
                var s = new Struct { Hash = h, Size = (int)d.U32(o + 4) };
                for (int k = 0; k < cnt; k++)
                {
                    int m = o + 12 + 12 * k;
                    uint rk = d.U32(m + 8);
                    s.Members.Add(new Member { Hash = d.U32(m), Type = d.B[m + 4], Sub = d.B[m + 5], Offset = d.U16(m + 6), RefKey = rk, RefIndex = (int)(rk & 0xffff) });
                }
                d.Structs[h] = s;
            }
            else if (kind == 1)
            {
                var vals = new Dictionary<long, uint>();
                for (int k = 0; k < cnt; k++) vals[(int)d.U32(o + 8 + 8 * k + 4)] = d.U32(o + 8 + 8 * k);
                d.Enums[h] = vals;
            }
        }
    }

    // ---------------------------------------------------------------- values

    const int MaxNodes = 2_000_000, MaxDepth = 48;

    static RbfNode StructNode(Doc d, string name, uint structHash, int at, int depth)
    {
        var node = new RbfNode { Name = name };
        if (!d.Structs.TryGetValue(structHash, out var s))
        {
            node.Kind = "unknown structure"; node.Value = $"hash_{structHash:X8} (not in the schema)";
            return node;
        }
        if (d.Name(structHash) is { } tn && tn != name) node.Attributes.Add(("type", tn));
        else if (d.Name(structHash) == null) node.Attributes.Add(("type", $"hash_{structHash:X8}"));
        if (depth > MaxDepth || ++d.Nodes > MaxNodes) { node.Value = "(not expanded: too deep or too large)"; return node; }
        var real = s.Members.Where(m => m.Hash != 0x100).OrderBy(m => m.Offset).ToList();
        foreach (var m in s.Members)
        {
            if (m.Hash == 0x100) continue;
            int idx = real.IndexOf(m);
            int next = idx + 1 < real.Count ? real[idx + 1].Offset : s.Size;
            int size = Math.Max(0, Math.Min(next, s.Size) - m.Offset);
            try { node.Children.Add(Value(d, s, m, d.N(m.Hash), at + m.Offset, size, depth + 1)); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { node.Children.Add(Raw(d, d.N(m.Hash), at + m.Offset, size, $"type 0x{m.Type:x2}/{m.Sub}, not decoded: {ex.Message}")); }
        }
        return node;
    }

    static RbfNode Leaf(string name, string kind, string value) => new() { Name = name, Kind = kind, Value = value };

    static RbfNode Raw(Doc d, string name, int at, int size, string why)
    {
        size = Math.Clamp(size, 0, Math.Max(0, Math.Min(256, d.B.Length - at)));
        return new RbfNode { Name = name, Kind = "bytes", Value = size > 0 ? Convert.ToHexString(d.B, at, size) : "", Attributes = { ("note", why) } };
    }

    static string F(float f) => f.ToString("R", CultureInfo.InvariantCulture);
    static string Fs(Doc d, int at, int n) => string.Join(", ", Enumerable.Range(0, n).Select(i => F(d.F32(at + 4 * i))));

    // (block, offset) of a pointer; null for a null pointer.
    static (Block b, int at)? Ptr(Doc d, ulong v)
    {
        // PSCH layout: 12-bit block id, offset above it (u32); LSCH layout: 20-bit block id, byte offset from bit 20 (u64)
        int id = d.Par ? (int)(v & 0xfff) : (int)(v & 0xfffff);
        long off = d.Par ? (long)((v >> 12) & 0xfffff) : (long)(v >> 20);
        if (id == 0) return null;
        if (id > d.Blocks.Count) throw new InvalidDataException($"pointer to block {id} of {d.Blocks.Count}");
        var b = d.Blocks[id - 1];
        if (off > b.Length) throw new InvalidDataException($"pointer past block {id}");
        return (b, b.Offset + (int)off);
    }

    static ulong PtrValue(Doc d, int at) => d.Par ? d.U32(at) : d.U64(at);

    static RbfNode Value(Doc d, Struct s, Member m, string name, int at, int size, int depth) =>
        d.Par ? ParValue(d, s, m, name, at, size, depth) : MetaValue(d, s, m, name, at, size, depth);

    static Member? Info(Struct s, Member m) => m.RefIndex >= 0 && m.RefIndex < s.Members.Count ? s.Members[m.RefIndex] : null;

    // element size of an array info entry; 0 when unknown
    static int MetaSize(Doc d, Member e) => e.Type switch
    {
        1 or 16 or 17 or 96 or 99 => 1, 18 or 19 or 32 or 97 or 100 => 2, 20 or 21 or 33 or 74 or 75 or 77 or 98 or 101 => 4,
        7 or 8 or 22 or 23 or 48 or 66 or 79 => 8, 113 => 24, 50 => 12, 49 or 51 or 52 or 68 or 82 or 92 => 16, 53 => 48, 54 => 64,
        5 => d.Structs.TryGetValue(e.RefKey, out var st) ? st.Size : 0, _ => 0,
    };

    static string EnumName(Doc d, uint enumHash, long v) =>
        d.Enums.TryGetValue(enumHash, out var e) && e.TryGetValue(v, out var h) ? d.N(h) : v.ToString(CultureInfo.InvariantCulture);

    static RbfNode MetaValue(Doc d, Struct s, Member m, string name, int at, int size, int depth)
    {
        switch (m.Type)
        {
            case 1: return Leaf(name, "bool", d.B[at] != 0 ? "true" : "false");
            case 16: return Leaf(name, "s8", ((sbyte)d.B[at]).ToString(CultureInfo.InvariantCulture));
            case 17: return Leaf(name, "u8", d.B[at].ToString(CultureInfo.InvariantCulture));
            case 18: return Leaf(name, "s16", ((short)d.U16(at)).ToString(CultureInfo.InvariantCulture));
            case 19: return Leaf(name, "u16", d.U16(at).ToString(CultureInfo.InvariantCulture));
            case 20: return Leaf(name, "s32", ((int)d.U32(at)).ToString(CultureInfo.InvariantCulture));
            case 21: return Leaf(name, "u32", d.U32(at).ToString(CultureInfo.InvariantCulture));
            case 22: return Leaf(name, "s64", ((long)d.U64(at)).ToString(CultureInfo.InvariantCulture));
            case 23: return Leaf(name, "u64", d.U64(at).ToString(CultureInfo.InvariantCulture));
            case 32: return Leaf(name, "half", F((float)BitConverter.UInt16BitsToHalf(d.U16(at))));
            case 33: return Leaf(name, "float", F(d.F32(at)));
            case 48: return Leaf(name, "vec2", Fs(d, at, 2));
            case 49: case 50: case 51: return Leaf(name, "vec3", Fs(d, at, 3));
            case 52: return Leaf(name, "vec4", Fs(d, at, 4));
            case 53: return Leaf(name, "mat34", Fs(d, at, 12));
            case 54: return Leaf(name, "mat44", Fs(d, at, 16));
            case 74: case 75: case 77: { uint h = d.U32(at); return Leaf(name, "hash", h == 0 ? "" : d.N(h)); }
            case 96: return Leaf(name, "enum", EnumName(d, m.RefKey, d.B[at]));
            case 97: return Leaf(name, "enum", EnumName(d, m.RefKey, d.U16(at)));
            case 98: return Leaf(name, "enum", EnumName(d, m.RefKey, (int)d.U32(at)));
            case 99: return Leaf(name, "flags", $"0x{d.B[at]:X2}");
            case 100: return Leaf(name, "flags", $"0x{d.U16(at):X4}");
            case 101: return Leaf(name, "flags", $"0x{d.U32(at):X8}");
            case 5: return StructNode(d, name, m.RefKey, at, depth);
            case 7:
            {
                var p = Ptr(d, d.U64(at));
                if (p == null) return Leaf(name, "pointer", "null");
                return StructNode(d, name, p.Value.b.Hash, p.Value.at, depth);
            }
            case 68:
            {
                // short strings are stored inline: up to 15 chars, the last byte is 0x80 | length
                if ((d.B[at + 15] & 0x80) != 0) return Leaf(name, "string", Encoding.UTF8.GetString(d.B, at, Math.Min(15, d.B[at + 15] & 0x7f)));
                var p = Ptr(d, d.U64(at));
                if (p == null) return Leaf(name, "string", "");
                int len = d.U16(at + 8), end = p.Value.at;
                while (end < d.B.Length && d.B[end] != 0 && end - p.Value.at < Math.Max(len, 4096)) end++;
                return Leaf(name, "string", Encoding.UTF8.GetString(d.B, p.Value.at, end - p.Value.at));
            }
            case 8: case 79:
            {
                // 64-bit hashes (0x4f: with a namespace number in the sub byte)
                ulong h = d.U64(at);
                return Leaf(name, "hash64", h == 0 ? "" : d.Name64(h) ?? $"0x{h:X16}");
            }
            case 113:
            {
                // map {u64, u64 pointer to the pairs, u16 count, u16 capacity}; key and value infos in the RefKey halves
                Member? key = (int)(m.RefKey & 0xffff) < s.Members.Count ? s.Members[(int)(m.RefKey & 0xffff)] : null;
                Member? val = (int)(m.RefKey >> 16) < s.Members.Count ? s.Members[(int)(m.RefKey >> 16)] : null;
                if (key == null || val == null) throw new InvalidDataException("map without its key or value info");
                int ks = MetaSize(d, key), vs = MetaSize(d, val);
                if (ks == 0 || vs == 0) throw new InvalidDataException("map key or value type not decoded");
                int vo = (ks + Math.Min(vs, 8) - 1) / Math.Min(vs, 8) * Math.Min(vs, 8), stride = (vo + vs + 7) / 8 * 8;
                int count = d.U16(at + 16);
                var p = Ptr(d, d.U64(at + 8));
                var node = new RbfNode { Name = name, Attributes = { ("count", count.ToString(CultureInfo.InvariantCulture)) } };
                if (p == null) return node;
                if (p.Value.at + (long)stride * count > d.B.Length) throw new InvalidDataException("map runs past the data");
                for (int i = 0; i < count && d.Nodes <= MaxNodes; i++)
                {
                    int e = p.Value.at + i * stride;
                    node.Children.Add(new RbfNode { Name = "Item", Children = { Value(d, s, key, "Key", e, ks, depth + 1), Value(d, s, val, "Value", e + vo, vs, depth + 1) } });
                }
                return node;
            }
            case 82: case 92:
            {
                var info = Info(s, m) ?? throw new InvalidDataException("array without its element info");
                // 0x52 {u64 pointer, u16 count, u16 capacity}; 0x5c {u32 count, u32 capacity, u64 pointer}
                int count = m.Type == 82 ? d.U16(at + 8) : (int)d.U32(at);
                var p = Ptr(d, d.U64(m.Type == 82 ? at : at + 8));
                return Elements(d, s, info, name, p?.at ?? 0, p == null ? 0 : count, depth);
            }
            case 80: case 83: case 84:
            {
                var info = Info(s, m) ?? throw new InvalidDataException("array without its element info");
                return Elements(d, s, info, name, at, (int)m.RefKey, depth);
            }
            default: return Raw(d, name, at, size, $"type 0x{m.Type:x2}/{m.Sub} not decoded");
        }
    }

    static RbfNode Elements(Doc d, Struct s, Member info, string name, int at, int count, int depth)
    {
        var node = new RbfNode { Name = name };
        node.Attributes.Add(("count", count.ToString(CultureInfo.InvariantCulture)));
        if (count == 0) return node;
        int es = d.Par ? ParSize(d, info) : MetaSize(d, info);
        if (es == 0) { node.Children.Add(Raw(d, "Item", at, 64, $"element type 0x{info.Type:x2}/{info.Sub} not decoded")); return node; }
        if (count > 1_000_000 || at + (long)es * count > d.B.Length) throw new InvalidDataException($"array of {count} x {es} bytes runs past the data");
        // primitive arrays of many elements go on one line
        bool flat = d.Par ? info.Type is >= 1 and <= 7 : info.Type is >= 16 and <= 33;
        if (flat && count > 8)
        {
            var e = new Member { Hash = 0x100, Type = info.Type, Sub = info.Sub, RefKey = info.RefKey };
            node.Kind = "list";
            node.Value = string.Join(" ", Enumerable.Range(0, count).Select(i => Value(d, s, e, "Item", at + i * es, es, depth).Value));
            return node;
        }
        for (int i = 0; i < count; i++)
        {
            if (d.Nodes > MaxNodes) { node.Children.Add(Leaf("more", "note", $"{count - i} more items not shown")); break; }
            node.Children.Add(Value(d, s, info, "Item", at + i * es, es, depth + 1));
        }
        return node;
    }

    // parMemberType numbering (PSCH layout)
    static int ParSize(Doc d, Member e) => e.Type switch
    {
        0 or 1 or 2 => 1, 3 or 4 or 0x1e => 2, 5 or 6 or 7 => 4, 8 or 0x1f or 0x20 or 0x21 => 8, 9 or 0xa or 0x14 or 0x15 => 16,
        0xb => e.Sub == 7 || e.Sub == 8 ? 4 : 0,
        0xc => e.Sub == 0 ? (d.Structs.TryGetValue(e.RefKey, out var st) ? st.Size : 0) : 8,
        0xe => e.Sub == 2 ? 1 : e.Sub == 1 ? 2 : 4,
        _ => 0,
    };

    static RbfNode ParValue(Doc d, Struct s, Member m, string name, int at, int size, int depth)
    {
        switch (m.Type)
        {
            case 0: return Leaf(name, "bool", d.B[at] != 0 ? "true" : "false");
            case 1: return Leaf(name, "s8", ((sbyte)d.B[at]).ToString(CultureInfo.InvariantCulture));
            case 2: return Leaf(name, "u8", d.B[at].ToString(CultureInfo.InvariantCulture));
            case 3: return Leaf(name, "s16", ((short)d.U16(at)).ToString(CultureInfo.InvariantCulture));
            case 4: return Leaf(name, "u16", d.U16(at).ToString(CultureInfo.InvariantCulture));
            case 5: return Leaf(name, "s32", ((int)d.U32(at)).ToString(CultureInfo.InvariantCulture));
            case 6: return Leaf(name, "u32", d.U32(at).ToString(CultureInfo.InvariantCulture));
            case 7: return Leaf(name, "float", F(d.F32(at)));
            case 8: return Leaf(name, "vec2", Fs(d, at, 2));
            case 9: case 0x14: return Leaf(name, "vec3", Fs(d, at, 3));
            case 0xa: case 0x15: return Leaf(name, "vec4", Fs(d, at, 4));
            case 0x1e: return Leaf(name, "half", F((float)BitConverter.UInt16BitsToHalf(d.U16(at))));
            case 0xb when m.Sub is 7 or 8: { uint h = d.U32(at); return Leaf(name, "hash", h == 0 ? "" : d.N(h)); }
            case 0xb when m.Sub == 0:
            {
                int n = (int)(m.RefKey >> 16) is > 0 and var c ? c : size, end = at;
                while (end < at + n && d.B[end] != 0) end++;
                return Leaf(name, "string", Encoding.UTF8.GetString(d.B, at, end - at));
            }
            case 0xc when m.Sub == 0: return StructNode(d, name, m.RefKey, at, depth);
            case 0xc:
            {
                var p = Ptr(d, d.U32(at));
                return p == null ? Leaf(name, "pointer", "null") : StructNode(d, name, p.Value.b.Hash, p.Value.at, depth);
            }
            case 0xd when m.Sub == 0:
            {
                var info = Info(s, m) ?? throw new InvalidDataException("array without its element info");
                var p = Ptr(d, PtrValue(d, at));
                return Elements(d, s, info, name, p?.at ?? 0, p == null ? 0 : d.U16(at + 8), depth);
            }
            case 0xd when m.Sub == 1:
            {
                var info = Info(s, m) ?? throw new InvalidDataException("array without its element info");
                return Elements(d, s, info, name, at, (int)(m.RefKey >> 16), depth);
            }
            case 0xe:
            {
                long v = m.Sub == 2 ? d.B[at] : m.Sub == 1 ? (short)d.U16(at) : (int)d.U32(at);
                return Leaf(name, "enum", EnumName(d, m.RefKey, v));
            }
            case 0xf: return Leaf(name, "flags", size >= 4 ? $"0x{d.U32(at):X8}" : size == 2 ? $"0x{d.U16(at):X4}" : $"0x{d.B[at]:X2}");
            default: return Raw(d, name, at, size, $"type 0x{m.Type:x2}/{m.Sub} not decoded");
        }
    }
}
