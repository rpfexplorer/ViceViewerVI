namespace ViceViewerVI.Core;

// Characters' outfits: a character's kit (character_kits_streamed.rpf, a PSO resource) and the game's global kit file
// (packs/base/data/character_kits_streamed, PSIN), with the same structures:
//   item 0xF795E8BA (88 bytes): +0 its id, +4 the item it is a variant of, +8 its states (an array of inline states)
//   state 0x37E52277 (184 bytes): +0 its id, +8 the name hash of its model (0: the parent item's), +0x10 its colour map,
//          +0x18 its normal map (pack textures; a hand has a state per skin tone)
//   outfit 0xA9D57751 (80 bytes): +0 its id, +0x38 its links; full outfits have a scale (+0x4C) near 1, the small ones
//          are shared sets (head, body, brows) that outfits link to
//   link 0x67E54CB2 (8 bytes): +0 an item's or a set's id, +4 the state worn
// A model's name hash is its part's entry, "<part>.#dr" (hashed without the extension) in packs/base/models/metapeds_*.rpf;
// "<part>+hi.#dd" there is its high detail.
// A state whose textures are the marker below keeps its model's own textures.
// Not drawn: hair, beards, brows, lashes and body hair (strands the game grows; their models are a point) and the
// first-person arms (_fp), and accessories with a skeleton of their own (a watch), which the game puts on a body bone.
public static class Outfits
{
    const uint Item = 0xF795E8BA, State = 0x37E52277, Outfit = 0xA9D57751, Link = 0x67E54CB2;
    const ulong ModelsOwn = 0xd2288f458ac8c7e2;
    const int StateSize = 184, LinkSize = 8;

    static readonly object Lock = new();
    static string? _dump;
    static PsoResource? _global;
    static Dictionary<ulong, (Archive A, Entry E)>? _parts;

    // A kit's outfits: id, number of links, scale; full outfits first
    public static List<(uint Id, int Links, float Scale)> List(PsoResource kit)
    {
        var l = kit.Objects(Outfit).Select(o => (kit.U32(o), kit.Array(o + 0x38).Count, kit.F32(o + 0x4c))).ToList();
        return l.OrderByDescending(x => x.Item3 > 0.5f).ThenByDescending(x => x.Item2).ToList();
    }

    // The model name hashes an outfit puts on, its sets' too, with the colour map of the state worn (0: the model's own)
    public static List<(ulong Model, ulong Colour)> Models(PsoResource kit, uint outfit, ExplorerContext ctx)
    {
        var global = Global(ctx);
        var all = (global == null ? new[] { kit } : new[] { kit, global })
                  .Select(p => (P: p, Ids: new[] { Item, Outfit }.ToDictionary(k => k, k => p.Objects(k).GroupBy(p.U32).ToDictionary(g => g.Key, g => g.First())))).ToList();
        (PsoResource P, int O)? Find(uint kind, uint id)
        {
            foreach (var (p, ids) in all) if (ids[kind].TryGetValue(id, out int o)) return (p, o);
            return null;
        }
        var models = new List<(ulong, ulong)>();
        var seen = new HashSet<uint>();
        void Put(uint oid)
        {
            if (!seen.Add(oid) || Find(Outfit, oid) is not var (p, o)) return;
            var (at, n) = p.Array(o + 0x38);
            for (int i = 0; i < n; i++)
            {
                uint id = p.U32(at + LinkSize * i), st = p.U32(at + LinkSize * i + 4);
                if (Find(Outfit, id) != null) { Put(id); continue; }
                if (ModelOf(id, st, Find) is var mc && mc.Model != 0) models.Add(mc);
            }
        }
        Put(outfit);
        return models;
    }

    // the item's model in the state worn, else its parent's (up to 8 steps), and the first colour map on the way
    static (ulong Model, ulong Colour) ModelOf(uint item, uint state, Func<uint, uint, (PsoResource P, int O)?> find)
    {
        ulong colour = 0;
        for (int step = 0; step < 8 && find(Item, item) is var (p, o); step++)
        {
            var (at, n) = p.Array(o + 8);
            for (int i = 0; i < n; i++)
            {
                int s = at + StateSize * i;
                if (p.U32(s) != state && n != 1) continue;
                if (colour == 0 && p.U64(s + 0x10) is var c and not ModelsOwn) colour = c;
                if (p.U64(s + 8) is var m and not 0) return (m, colour);
            }
            uint parent = p.U32(o + 4);
            if (parent == 0 || parent == item) break;
            item = parent;
        }
        return (0, 0);
    }

    // The parts of an outfit as drawables, the high detail where the name list knows the part's name; each shader
    // remembers its part (for the part's set textures)
    public static List<Drawable> Parts(PsoResource kit, uint outfit, ExplorerContext ctx, List<string>? missing = null)
    {
        var parts = Index(ctx);
        var list = new List<Drawable>();
        foreach (var (m, colour) in Models(kit, outfit, ctx).DistinctBy(x => x.Model))
        {
            string? name = ctx.Names.PathOf(m)?.Split('.')[0];
            if (name != null && name.EndsWith("_fp")) continue;
            (Archive A, Entry E)? hit = null;
            if (name != null && parts.TryGetValue(Hashes.Name(name + "+hi.#dd"), out var hi)) hit = hi;
            else if (name != null && parts.TryGetValue(Hashes.Name(name + "+hi"), out var hi2)) hit = hi2;
            else if (parts.TryGetValue(m, out var lo)) hit = lo;
            if (hit is not var (a, e)) { missing?.Add(name ?? $"{m:x16}"); continue; }
            try
            {
                byte[] d;
                lock (Lock) d = a.ReadDecoded(e);
                var dr = ModelReader.Read(d, e.VirtSize, e.ResType, ctx.Names.Joaat)[0];
                if (Extent(dr) < 0.02f) { missing?.Add((name ?? $"{m:x16}") + " (strands)"); continue; }
                foreach (var sh in dr.Shaders) { sh.Part = name ?? dr.Name; sh.PartColour = colour; }
                list.Add(dr);
            }
            catch { missing?.Add(name ?? $"{m:x16}"); }   // a part that does not read is left out
        }
        // a part with a small skeleton of its own (a watch, 5 bones) is put on a body bone at run time: left out
        // shortcut: told apart by its few bones that no other part has, until the body skeleton and the anchor bones are read
        var lone = list.Where(d => d.Bones.Count is > 0 and <= 8 && !list.Any(o => o != d && o.Bones.Any(ob => d.Bones.Any(b => b.Hash == ob.Hash)))).ToList();
        foreach (var d in lone)
        {
            missing?.Add(d.Shaders.FirstOrDefault()?.Part + " (placed on a bone)");
            list.Remove(d);
        }
        FitHeels(list);
        return list;
    }

    // Heeled shoes (_sh_, _mh_, _hh_ in the name) are made for a foot pointed down at the ankle; the bare feet and toenails
    // are flat. They are bent to fit: the foot turns down at the ankle until its ball rests on the shoe's sole, and the toes
    // turn back up at the ball. Forward is -y, up is z.
    // shortcut: the joints are guessed from the feet's shape (ankle 7.5 cm up, ball 27% of the foot behind its tip) and the
    // sole taken as 2.5 cm, as the body skeleton that poses the feet in the game is not in the parts
    static void FitHeels(List<Drawable> parts)
    {
        string PartOf(Drawable d) => d.Shaders.FirstOrDefault()?.Part ?? d.Name;
        var shoe = parts.FirstOrDefault(d => System.Text.RegularExpressions.Regex.IsMatch(PartOf(d), "_(sh|mh|hh)_"));
        var feet = parts.Where(d => PartOf(d) is var n && (n.StartsWith("feet_") || n.StartsWith("toenails"))).ToList();
        var bare = feet.FirstOrDefault(d => PartOf(d).StartsWith("feet_"));
        if (shoe == null || bare == null) return;
        static IEnumerable<(float Y, float Z)> Points(Drawable d) => d.FirstLod < 0 ? Enumerable.Empty<(float, float)>()
            : d.Lods[d.FirstLod].SelectMany(g => Enumerable.Range(0, g.VertexCount).Select(i => (g.Positions[3 * i + 1], g.Positions[3 * i + 2])));
        var foot = Points(bare).ToList();
        float floor = foot.Min(q => q.Z), front = foot.Where(q => q.Z < floor + 0.02f).Min(q => q.Y), back = foot.Where(q => q.Z < floor + 0.02f).Max(q => q.Y);
        var leg = foot.Where(q => q.Z > floor + 0.10f && q.Z < floor + 0.14f).ToList();
        if (leg.Count == 0 || back - front < 0.1f) return;
        float py = leg.Average(q => q.Y), pz = floor + 0.075f;                 // the ankle
        float by = front + 0.27f * (back - front);                              // the ball of the foot
        float target = Points(shoe).Min(q => q.Z) + 0.025f;                     // where the ball rests
        float ry = by - py, rz = floor - pz, len = MathF.Sqrt(ry * ry + rz * rz);
        if (target >= floor || pz - target >= len) return;
        float turn = Math.Clamp(MathF.Asin((pz - target) / len) - MathF.Atan2(-rz, -ry), 0, 0.8f);
        if (turn <= 0) return;
        static float Step(float a, float b, float x) { float t = Math.Clamp((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t); }
        static (float Y, float Z) Turn(float y, float z, float cy, float cz, float a)
        {
            float c = MathF.Cos(a), s = MathF.Sin(a), dy = y - cy, dz = z - cz;
            return (cy + dy * c - dz * s, cz + dy * s + dz * c);
        }
        var ball = Turn(by, floor, py, pz, turn);
        foreach (var d in feet)
            foreach (var g in d.Lods.SelectMany(x => x).Distinct())
                {
                    var pos = (float[])g.Positions.Clone();
                    var nrm = (float[]?)g.Normals?.Clone();
                    for (int i = 0; i < g.VertexCount; i++)
                    {
                        float y = pos[3 * i + 1], z = pos[3 * i + 2];
                        float a1 = turn * Step(pz + 0.04f, pz, z);                     // the foot, not the leg above the ankle
                        float a2 = -turn * Step(by + 0.01f, by - 0.01f, y);            // the toes in front of the ball
                        if (a1 == 0) continue;
                        (y, z) = Turn(y, z, py, pz, a1);
                        if (a2 != 0) (y, z) = Turn(y, z, ball.Y, ball.Z, a2);
                        pos[3 * i + 1] = y; pos[3 * i + 2] = z;
                        if (nrm != null) { var n = Turn(nrm[3 * i + 1], nrm[3 * i + 2], 0, 0, a1 + a2); nrm[3 * i + 1] = n.Y; nrm[3 * i + 2] = n.Z; }
                    }
                    g.Positions = pos; g.Normals = nrm;
                }
    }

    // One drawable of all the parts (they share the skeleton's model space); embedded textures are the first part's
    public static Drawable Join(List<Drawable> parts, string name)
    {
        var j = new Drawable { Name = name };
        for (int k = 0; k < 3; k++) { j.BoxMin[k] = parts.Count > 0 ? parts.Min(p => p.BoxMin[k]) : 0; j.BoxMax[k] = parts.Count > 0 ? parts.Max(p => p.BoxMax[k]) : 0; }
        if (parts.Count > 0) { j.Embedded = parts[0].Embedded; j.Data = parts[0].Data; }
        foreach (var p in parts)
        {
            int baseShader = j.Shaders.Count;
            j.Shaders.AddRange(p.Shaders);
            // the part's best level of detail goes into every level, so each level shows the whole character
            if (p.FirstLod < 0) continue;
            for (int l = 0; l < 4; l++)
            {
                var src = p.Lods[l].Count > 0 ? p.Lods[l] : p.Lods[p.FirstLod];
                foreach (var g in src)
                {
                    var c = (ModelGeometry)g.Clone();
                    if (c.Shader >= 0) c.Shader += baseShader;
                    j.Lods[l].Add(c);
                }
            }
            j.Problems.AddRange(p.Problems.Select(x => $"{p.Name}: {x}"));
        }
        return j;
    }

    // the largest side of the box around the part's vertices
    static float Extent(Drawable d)
    {
        if (d.FirstLod < 0) return 0;
        float[] lo = { float.MaxValue, float.MaxValue, float.MaxValue }, hi = { float.MinValue, float.MinValue, float.MinValue };
        foreach (var g in d.Lods[d.FirstLod])
            for (int i = 0; i < g.Positions.Length; i++) { lo[i % 3] = Math.Min(lo[i % 3], g.Positions[i]); hi[i % 3] = Math.Max(hi[i % 3], g.Positions[i]); }
        return Enumerable.Range(0, 3).Max(k => hi[k] - lo[k]);
    }

    static PsoResource? Global(ExplorerContext ctx)
    {
        lock (Lock)
        {
            if (_dump != ctx.DumpFolder) { _global = null; _parts = null; _dump = ctx.DumpFolder; }
            if (_global != null) return _global;
            foreach (var root in new[] { "packs_concat.rpf", "packs.rpf" })
            {
                try
                {
                    var a = new Archive(ctx.Crypto, GameFs.Open(Path.Combine(ctx.DumpFolder, root)), root);
                    if (VehicleInfo.Find(a, "packs/base/data/character_kits_streamed.zmt") is { } e && a.ReadDecoded(e) is var d && Pso.IsPso(d))
                        return _global = PsoResource.FromPsin(d);
                }
                catch { }   // no such root, or not readable: the next
            }
            return null;
        }
    }

    // every entry of the metaped model archives, by name hash
    static Dictionary<ulong, (Archive, Entry)> Index(ExplorerContext ctx)
    {
        lock (Lock)
        {
            if (_dump != ctx.DumpFolder) { _global = null; _parts = null; _dump = ctx.DumpFolder; }
            if (_parts != null) return _parts;
            var ix = new Dictionary<ulong, (Archive, Entry)>();
            foreach (var root in new[] { "packs_concat.rpf", "packs.rpf" })
            {
                Archive r;
                try { r = new Archive(ctx.Crypto, GameFs.Open(Path.Combine(ctx.DumpFolder, root)), root); } catch { continue; }
                foreach (var e in r.Entries)
                {
                    if (ctx.Names.PathOf(e.NameHash ?? 0) is not string n || !n.StartsWith("packs/base/models/metapeds")) continue;
                    try { var a = r.OpenNested(e, Path.GetFileName(n)); foreach (var x in a.Entries) if (x.NameHash is ulong h) ix.TryAdd(h, (a, x)); }
                    catch { }   // an archive that does not open: its parts are missing
                }
            }
            return _parts = ix;
        }
    }
}
