using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace ViceViewerVI.Core;

// Models: drawables (#dr), drawable dictionaries (#dd) and fragments (#ft). Read from the decoded resources (a 16-byte
// header, the virtual block with pointers 0x5..., the physical block with pointers 0x6...):
//   drawable: +0x20 bounding sphere, +0x30 box min, +0x40 box max, +0x50..+0x68 one LOD each (high to very low),
//             +0xa8 its name
//   LOD: +0 the model pointers, +8 u16 their count; model: +8 the geometry pointers, +0x10 u16 their count
//   geometry: +8 its vertex buffer, +0x40 a link to its meshlet buffer
//   vertex buffer: +8 u32 the data's size in dwords, +0x10 0x1601, +0x18 the data (physical)
//   vertex data: 16 descriptors, each (byte offset << 7) | format; slot 0 the positions, slot 3 the first UVs. Format 66
//             is 8 bytes (24-bit x from bytes 1-3, 24-bit y from bytes 0, 4, 5, 16-bit z from bytes 6-7) scaled by the
//             floats at +0x70 from the origin at +0x60, axis order at +0x6c; 99 is three floats. UVs: 66 two floats, 40
//             two s16 / 8192.
//   meshlet buffer: u32 meshlets (low 16 bits), u32 triangles, u32 vertex references; 16 bytes a meshlet (+4 u16 its
//             first reference, +6 u16 its first triangle); a u32 a triangle (three 7-bit references); a u16 vertex
//             index a reference.
//   dictionary: +0x20 the u32 name hashes, +0x30 the drawable pointers, +0x38 u16 their count; fragment: +0x18 its
//             drawable.
//   shader group (drawable +0x10): +0x10 the shader pointers, +0x18 u16 their count; model +0x20: a u16 shader index per
//             geometry. Shader: +0 a hash, +0x10 the texture slots (8 bytes each), +0x20 the parameter table (byte 1:
//             the texture parameters, then 8-byte entries: u32 joaat of the parameter's name, u32 offset (slot * 4)).
//             A texture slot's +0x30 points to a name record whose +8 is the texture's 64-bit name hash, the hash the
//             .ttpf packs list.
public sealed class ModelGeometry
{
    public float[] Positions = Array.Empty<float>();   // xyz
    public float[]? Uvs;                                 // uv, or null
    public float[]? Normals;                             // xyz unit vectors, or null (slot 2 absent or another format)
    public float[]? Uvs1;                                // the second uv set (slot 4), or null
    public int[] Triangles = Array.Empty<int>();         // three vertex indices a triangle
    public int VertexCount => Positions.Length / 3;
    public ModelGeometry Clone() => (ModelGeometry)MemberwiseClone();   // shares the arrays
    public int PositionFormat;
    public uint Axis;                                    // the packed positions' axis order (2: x y z)
    public int Shader = -1;                              // index into Drawable.Shaders
    public byte RenderMask = 0xff;                       // its model's render mask: bit 0 the main pass (clear: a shadow proxy)
    public uint[] Channels = Array.Empty<uint>();        // the 16 vertex channel descriptors, (byte offset << 7) | format
    public byte[] VertexData = Array.Empty<byte>();      // the vertex data the descriptors address

    // Byte 3 of vertex channel 1 (four bytes a vertex), or null when the geometry has none: the tint palette row on
    // vehicle shaders, the dirt weight on "_dirt" shaders.
    public byte[]? Channel1Byte3() => ChannelByte(1, 3);

    // Skinning: up to four bone numbers a vertex (channel 8, format 37: a byte each, into the drawable's bones) and
    // their weights (channel 6, format 38: bytes summing to 255); null when the geometry has neither
    public (byte[] Bones, byte[] Weights)? Skin()
    {
        if (Channels.Length <= 8 || (Channels[8] & 127) != 37 || (Channels[6] & 127) != 38) return null;
        int bo = (int)(Channels[8] >> 7), wo = (int)(Channels[6] >> 7), n = 4 * VertexCount;
        if (bo + n > VertexData.Length || wo + n > VertexData.Length) return null;
        return (VertexData[bo..(bo + n)], VertexData[wo..(wo + n)]);
    }

    // Byte b of a four-byte vertex channel (format 38), or null when the geometry has none
    public byte[]? ChannelByte(int channel, int b)
    {
        if (Channels.Length <= channel || (Channels[channel] & 127) != 38) return null;
        int off = (int)(Channels[channel] >> 7), n = VertexCount;
        if (off + 4L * n > VertexData.Length) return null;
        var rows = new byte[n];
        for (int i = 0; i < n; i++) rows[i] = VertexData[off + 4 * i + b];
        return rows;
    }
}

public sealed class Drawable
{
    public string Name = "";
    public float[] BoxMin = new float[3], BoxMax = new float[3];
    public List<ModelGeometry>[] Lods = { new(), new(), new(), new() };
    public List<string> Problems = new();
    public List<ModelShader> Shaders = new();
    public Dictionary<long, TextureInfo> Embedded = new();   // the model's own texture dictionary, by texture object
    public byte[] Data = Array.Empty<byte>();                // the decoded resource the embedded textures live in
    // the skeleton; At: the bone's place in the model; InvBind: model to bone space, 16 floats, the translation in 12-14
    public List<(string Name, uint Hash, int Parent, float[] At, float[] InvBind)> Bones = new();
    public Dictionary<uint, (float Radius, float HalfWidth)> WheelBounds = new();   // fragments: a wheel bone's (joaat) bound
    public static readonly string[] LodNames = { "high", "medium", "low", "very low" };
    public int FirstLod => Array.FindIndex(Lods, l => l.Count > 0);
}

public sealed class ModelShader
{
    // joaat of the colour maps' parameter names, in order of preference: "diffusetex" (standard shaders),
    // "lyr0diffusetex" (2-layer shaders), "tinttexture" (the multi-layer terrain shaders: a colour overview of the
    // region that their UV0 spans, 0.62-0.88 on one tile; their layer maps tile by other coordinates), "emissivetex"
    // (lit signs and screens) last
    static readonly uint[] ColourParams = { 0xc8e8c282, 0x346394ea, 0x3fb7964f, 0x8e0d63ee };
    // never a colour map: "dirtdiffusetex" (the vehicles' dirt), the vehicle tint palette, "diffusetex2" (the dirt layer)
    static readonly uint[] NotColour = { 0x7485dafb, 0x19df25d7, 0x2c8d7182, 0x0df47048 };
    public uint Hash;                                        // joaat of the effect's name ("standard_2lyr")
    public string Part = "";                                 // joined characters: the part (entry name) the shader came from
    public ulong PartColour;                                 // joined characters: the colour map of the kit state worn, 0 if none
    public List<(uint Param, ulong Texture)> Textures = new();   // in slot order: parameter name (joaat), texture name hash
    public List<(uint Param, long Object)> Slots = new();          // every texture parameter's texture object, in slot order
    public Dictionary<uint, (int Offset, int Bytes)> Values = new();   // value parameters: name (joaat) -> place in Constants
    public float[] Constants = Array.Empty<float>();

    // A value parameter's float k, or the fallback when the shader has no such parameter
    public float Value(uint name, int k, float fallback) =>
        Values.TryGetValue(name, out var v) && v.Offset / 4 + k < Constants.Length && 4 * k < v.Bytes ? Constants[v.Offset / 4 + k] : fallback;

    // The dirt layer of the "_dirt" effects: "diffusetex2" (an sRGB map whose alpha is the dirt's coverage), drawn on the
    // second UV set times "dirtuvscale" plus "dirtuvbias", mixed over the colour map by: the dirt amount (parameter
    // 0x3eecfe54) times the map's alpha times byte 3 of vertex channel 1. 0 if the shader has none.
    // The 2-layer effects mix "dirtdiffusetex" the same way, with the amount in parameter 0x7e2ad953; the vehicles'
    // "dirtdiffusetex" has no amount (their dirt level is set at run time) and is not drawn.
    public ulong DirtMap(PackIndex packs) => HasDirtAmount ? Map(DirtParam, packs, null).Texture : 0;
    public TextureInfo? DirtMapEmbedded(IReadOnlyDictionary<long, TextureInfo> embedded) => HasDirtAmount ? Map(DirtParam, null, embedded).Embedded : null;
    uint DirtParam => Slots.Any(sl => sl.Param == 0x0df47048) ? 0x0df47048u : 0x7485dafbu;
    bool HasDirtAmount => Values.ContainsKey(0x3eecfe54) || Values.ContainsKey(0x7e2ad953);
    public float DirtAmount => Value(0x3eecfe54, 0, Value(0x7e2ad953, 0, 1));

    // A parameter's texture when it can be drawn as colour: an sRGB pack texture, or a colour-format embedded one
    (ulong Texture, TextureInfo? Embedded) Map(uint param, PackIndex? packs, IReadOnlyDictionary<long, TextureInfo>? embedded)
    {
        if (embedded != null) foreach (var sl in Slots) if (sl.Param == param && embedded.TryGetValue(sl.Object, out var e) && IsColour(e)) return (0, e);
        if (packs != null) foreach (var t in Textures) if (t.Param == param && packs.IsSrgb(t.Texture)) return (t.Texture, null);
        return (0, null);
    }

    // Layer 1 of the 2-layer effects: "lyr1diffusetex" mixed over the colour map. Its uv set is the first when
    // parameter 0x7346b832 is 1, else the second, times 0xa88f9b63 (v flipped about 1 like the dirt layer's). The weight
    // starts from byte 0 of vertex channel 12, raised by a mask texel (parameter 0x38ebcdb3, on the first uv set when
    // 0xf50070cc is 1): v = vertex (1 + m), m = the mask's channels dotted with 0x59eb15c5, or 1 minus that when
    // 0xf208e5ee is set. Then a contrast curve v / (k + v - k v), k = 1 / 0xcbc6c5b3^2, plus 0x29265d05, times the
    // map's alpha unless 0xd6de9e14 is set.
    // shortcut: the per-object override of the mask weight (a run-time byte) is left out; it is 255 (off) unless the
    // game sets it.
    public (ulong Texture, TextureInfo? Embedded) Layer1Map(PackIndex packs, IReadOnlyDictionary<long, TextureInfo>? embedded) => Map(0x7d4f12e2, packs, embedded);
    public bool Layer1OnUv1 => Value(0x7346b832, 0, 1) != 1;
    public (float U, float V) Layer1UvScale => (Value(0xa88f9b63, 0, 1), Value(0xa88f9b63, 1, 1));
    public bool Layer1UsesAlpha => Value(0xd6de9e14, 0, 0) == 0;
    // the mask's texture (a linear map): its name hash, or the model's own; usable only where it lines up with the layer
    // texel for texel (same uv set, layer scale 1)
    public (ulong Texture, TextureInfo? Embedded) Layer1Mask(IReadOnlyDictionary<long, TextureInfo>? embedded)
    {
        if ((Value(0xf50070cc, 0, 1) != 1) != Layer1OnUv1 || Layer1UvScale != (1, 1)) return (0, null);
        if (embedded != null) foreach (var sl in Slots) if (sl.Param == 0x38ebcdb3 && embedded.TryGetValue(sl.Object, out var e) && e.Format != null) return (0, e);
        foreach (var t in Textures) if (t.Param == 0x38ebcdb3) return (t.Texture, null);
        return (0, null);
    }
    public float Layer1MaskValue(byte r, byte g, byte b, byte a)
    {
        float m = (Value(0x59eb15c5, 0, 0) * r + Value(0x59eb15c5, 1, 0) * g + Value(0x59eb15c5, 2, 0) * b + Value(0x59eb15c5, 3, 0) * a) / 255;
        return Value(0xf208e5ee, 0, 0) != 0 ? 1 - m : m;
    }
    public float Layer1Weight(float vertex, float mask)
    {
        float c = Value(0xcbc6c5b3, 0, 1), k = 1 / Math.Max(1e-3f, c * c), v = Math.Clamp(vertex * (1 + mask), 0, 1);
        return Math.Clamp(Math.Clamp(v / Math.Max(0.01f, k + v - k * v), 0, 1) + Value(0x29265d05, 0, 0), 0, 1);
    }

    // How much dirt a vertex weight (byte 3 of channel 1, 0-1) gets, before the map's alpha: the amount times the
    // weight, or, when parameter 0x3ba282d1 is set, the weight shifted by the amount and sharpened by 0x2a814c6c.
    public float DirtWeight(float vertex) => Value(0x3ba282d1, 0, 0) == 0
        ? DirtAmount * vertex
        : Math.Clamp((vertex + DirtAmount - 1) * Value(0x2a814c6c, 0, 1), 0, 1);
    public (float U, float V) DirtUvScale => (Value(0xdc50e20b, 0, 1), Value(0xdc50e20b, 1, 1));
    public (float U, float V) DirtUvBias => (Value(0x90f20d1d, 0, 0), Value(0x90f20d1d, 1, 0));

    // The colour map: the first named colour parameter whose texture is an sRGB texture in the packs, else the first
    // block-compressed sRGB texture of 64 px or more (most parameter names of the multi-layer shaders are not known).
    // Linear maps are not colour (the vehicle shaders' "diffuse" slots hold a detail map: normal x/y and a cavity mask),
    // nor are the uncompressed sRGB palettes that tint shaders index (128x256 on vehicles) or 4x4 stand-ins.
    public ulong ColourMap(PackIndex packs) => ColourMapFrom(packs).Texture;

    // The colour map with the model's own textures too: for each colour parameter in turn, its texture if the model
    // embeds it, else the pack's; then the packs' fallback, then an embedded one by the same rule. Embedded is null
    // when the map is a pack texture.
    public (ulong Texture, TextureInfo? Embedded, uint Param, bool Named) ColourMapFrom(PackIndex packs, IReadOnlyDictionary<long, TextureInfo>? embedded = null)
    {
        foreach (uint p in ColourParams)
        {
            if (embedded != null) foreach (var sl in Slots) if (sl.Param == p && embedded.TryGetValue(sl.Object, out var e) && IsColour(e)) return (0, e, p, true);
            foreach (var t in Textures) if (t.Param == p && packs.IsSrgb(t.Texture)) return (t.Texture, null, p, true);
        }
        foreach (var t in Textures)
            if (!NotColour.Contains(t.Param) && packs.TryGet(t.Texture, out _, out var pt) && pt.Info.Format is { Srgb: true, Block: true } && pt.Info.Width >= 64 && pt.Info.Height >= 64)
                return (t.Texture, null, t.Param, false);
        if (embedded != null)
            foreach (var sl in Slots)
                if (!NotColour.Contains(sl.Param) && embedded.TryGetValue(sl.Object, out var e) && e.Format is { Srgb: true, Block: true } && e.Width >= 64 && e.Height >= 64)
                    return (0, e, sl.Param, false);
        return (0, null, 0, false);
    }

    // Ped parts: a clothes shader names no colour map, but names its set's textures "<set>_c0_000_<kind>" (nm, muv_id,
    // muv_nm), the set being the part's name without +hi/+lo, its extension and its last word (two when the last is a
    // number: _cull_00). The set's "_ab" base colour stands in, 0 if none: the game composes the clothes' colours at run
    // time from the material maps and tint palettes, and does not draw this texture.
    public ulong SetColourMap(string part, PackIndex packs)
    {
        var w = part.Split('.')[0].Replace("+hi", "").Replace("+lo", "").Split('_');
        int cut = w.Length > 2 && w[^1].All(char.IsAsciiDigit) ? 2 : 1;
        if (w.Length <= cut) return 0;
        string set = string.Join('_', w[..^cut]) + "_c0_000_";
        var named = new[] { "nm", "muv_id", "muv_nm" }.Select(k => Hashes.Name(set + k)).ToHashSet();
        ulong ab = Hashes.Name(set + "ab");
        return Textures.Any(t => named.Contains(t.Texture)) && packs.IsSrgb(ab) ? ab : 0;
    }

    // an embedded texture that can be a colour map: a colour format, not one- or two-channel (BC4, BC5, A8) data
    static bool IsColour(TextureInfo e) => e.Format != null && e.Dxgi is not (65 or 80 or 81 or 83 or 84) && e.Width >= 4 && e.Height >= 4;

    // The tint palette (vehicle shaders): the 128x256 texture of parameter 0x19df25d7 or "tintpalettetex", 0 if none.
    // Each row is a colour ramp; a vertex picks its row (ModelGeometry.Channel1Byte3).
    public ulong Palette(PackIndex packs)
    {
        foreach (var t in Textures)
            if ((t.Param == 0x19df25d7 || t.Param == 0x2c8d7182) && packs.TryGet(t.Texture, out _, out var pt) && pt.Info.Height == 256)
                return t.Texture;
        return 0;
    }

    public (ulong Texture, uint Param, bool Named) ColourMapFrom(PackIndex packs)
    {
        foreach (uint p in ColourParams) foreach (var t in Textures) if (t.Param == p && packs.IsSrgb(t.Texture)) return (t.Texture, p, true);
        foreach (var t in Textures)
            if (packs.TryGet(t.Texture, out _, out var pt) && pt.Info.Format is { Srgb: true, Block: true } && pt.Info.Width >= 64 && pt.Info.Height >= 64)
                return (t.Texture, t.Param, false);
        return (0, 0, false);
    }
}

public static class ModelReader
{
    public static bool IsModel(Entry e) => e.ResType is 2 or 3 or 4;
    const ulong VirtBase = 0x50000000, PhysBase = 0x60000000;

    // Every drawable in the resource: one for #dr and #ft, one per entry for #dd. Names: the drawable's own, else the
    // dictionary's hash resolved through names (joaat), else the hash.
    public static List<Drawable> Read(byte[] d, long virtSize, int resType, Func<uint, string?>? joaat = null)
    {
        var r = new Res(d, virtSize);
        var list = new List<Drawable>();
        switch (resType)
        {
            case 2: list.Add(ReadDrawable(r, 0)); break;
            case 3:
            {
                var dr = ReadDrawable(r, r.V(r.Q(0x18)) ?? throw new InvalidDataException("ft: no drawable at +0x18"));
                try { ReadWheelBounds(r, dr); } catch (Exception ex) { dr.Problems.Add("wheel bounds: " + ex.Message); }
                list.Add(dr);
                break;
            }
            case 4:
            {
                int n = r.U16(0x38);
                long hashes = r.V(r.Q(0x20)) ?? -1, ptrs = r.V(r.Q(0x30)) ?? throw new InvalidDataException("dd: no drawable list");
                for (int i = 0; i < n; i++)
                {
                    var dr = ReadDrawable(r, r.V(r.Q(ptrs + 8 * i)) ?? throw new InvalidDataException($"dd: drawable {i} is not in the virtual block"));
                    if (dr.Name == "" && hashes >= 0) { uint h = r.U32(hashes + 4 * i); dr.Name = joaat?.Invoke(h) ?? $"0x{h:x8}"; }
                    list.Add(dr);
                }
                break;
            }
            default: throw new NotSupportedException($"resource type {resType} is not a model");
        }
        return list;
    }

    // Offsets below are in the virtual block (0 = the root object); Res maps them into the decoded bytes.
    sealed class Res
    {
        readonly byte[] _d; readonly long _virt;
        public long VirtSize => _virt;
        public Res(byte[] d, long virt) { _d = d; _virt = virt; }
        public ulong Q(long o) => o >= 0 && 16 + o + 8 <= 16 + _virt ? BinaryPrimitives.ReadUInt64LittleEndian(_d.AsSpan((int)(16 + o))) : 0;
        public uint U32(long o) => BinaryPrimitives.ReadUInt32LittleEndian(_d.AsSpan((int)(16 + o)));
        public ushort U16(long o) => BinaryPrimitives.ReadUInt16LittleEndian(_d.AsSpan((int)(16 + o)));
        public float F(long o) => BinaryPrimitives.ReadSingleLittleEndian(_d.AsSpan((int)(16 + o)));
        public long? V(ulong p) => p >= VirtBase && p < VirtBase + (ulong)_virt ? (long)(p - VirtBase) : null;
        // a physical pointer as an offset into the decoded bytes
        public long? P(ulong p) => p >= PhysBase && p < PhysBase + (ulong)(_d.Length - 16 - _virt) ? 16 + _virt + (long)(p - PhysBase) : null;
        public byte[] Data => _d;
        public string? CString(long o)
        {
            if (o < 0 || 16 + o >= _d.Length) return null;
            int s = (int)(16 + o), e = Array.IndexOf(_d, (byte)0, s, Math.Min(256, _d.Length - s));
            return e > s ? Encoding.ASCII.GetString(_d, s, e - s) : null;
        }
    }

    static Drawable ReadDrawable(Res r, long at)
    {
        var dr = new Drawable();
        for (int i = 0; i < 3; i++) { dr.BoxMin[i] = r.F(at + 0x30 + 4 * i); dr.BoxMax[i] = r.F(at + 0x40 + 4 * i); }
        if (r.V(r.Q(at + 0x10)) is long sg && r.V(r.Q(sg + 0x10)) is long sp)
            for (int i = 0, n = r.U16(sg + 0x18); i < n; i++)
            {
                try { dr.Shaders.Add(r.V(r.Q(sp + 8 * i)) is long sh ? ReadShader(r, sh) : new ModelShader()); }
                catch (Exception ex) { dr.Shaders.Add(new ModelShader()); dr.Problems.Add($"shader {i}: {ex.Message}"); }
            }
        if (r.V(r.Q(at + 0x10)) is long sg2 && r.V(r.Q(sg2 + 8)) is long txd)
        {
            try { foreach (var t in TextureDict.Parse(r.Data, r.VirtSize, txd)) dr.Embedded[t.Object] = t; dr.Data = r.Data; }
            catch (Exception ex) { dr.Problems.Add("embedded textures: " + ex.Message); }
        }
        if (r.V(r.Q(at + 0xa8)) is long np && r.CString(np) is string name && name.Length > 1) dr.Name = name;
        try { ReadBones(r, dr, at); } catch (Exception ex) { dr.Bones.Clear(); dr.Problems.Add("skeleton: " + ex.Message); }
        for (int lod = 0; lod < 4; lod++)
        {
            if (r.V(r.Q(at + 0x50 + 8 * lod)) is not long l || r.V(r.Q(l)) is not long models) continue;
            int nm = r.U16(l + 8);
            for (int m = 0; m < nm; m++)
            {
                if (r.V(r.Q(models + 8 * m)) is not long model || r.V(r.Q(model + 8)) is not long geoms) continue;
                int ng = r.U16(model + 0x10);
                byte mask = r.Data[16 + model + 0x34];
                long map = r.V(r.Q(model + 0x20)) ?? -1;
                for (int g = 0; g < ng; g++)
                {
                    if (r.V(r.Q(geoms + 8 * g)) is not long geo) continue;
                    try { var mg = ReadGeometry(r, geo); if (map >= 0) mg.Shader = r.U16(map + 2 * g); mg.RenderMask = mask; dr.Lods[lod].Add(mg); }
                    catch (Exception ex) { dr.Problems.Add($"{Drawable.LodNames[lod]} model {m} geometry {g}: {ex.Message}"); }
                }
            }
        }
        return dr;
    }

    // Skeleton (drawable +0x18): bones at +0x28, 0x50 bytes each, u16 count at +0x6C: +0x1C the joaat of the name, +0x30
    // the name, +0x46 s16 the parent; the inverse bind matrices at +0x30, 16 floats each, the translation in 12-14.
    static void ReadBones(Res r, Drawable dr, long at)
    {
        if (r.V(r.Q(at + 0x18)) is not long sk || r.V(r.Q(sk + 0x28)) is not long bones || r.V(r.Q(sk + 0x30)) is not long inv) return;
        for (int i = 0, n = r.U16(sk + 0x6c); i < n; i++)
        {
            long b = bones + 0x50 * i, m = inv + 64 * i;
            var pos = new float[3];
            for (int k = 0; k < 3; k++)   // the bone's origin: -R^T t of the inverse bind matrix
                pos[k] = -(r.F(m + 16 * k) * r.F(m + 48) + r.F(m + 16 * k + 4) * r.F(m + 52) + r.F(m + 16 * k + 8) * r.F(m + 56));
            string name = r.V(r.Q(b + 0x30)) is long np ? r.CString(np) ?? "" : "";
            var ib = new float[16];
            for (int k = 0; k < 16; k++) ib[k] = r.F(m + 4 * k);
            dr.Bones.Add((name, r.U32(b + 0x1c), (short)r.U16(b + 0x46), pos, ib));
        }
    }

    // Fragment wheels: groups at +0x20 (0x70 bytes each, u16 count +0x34; +0x08 the joaat of the group's bone, +0x1A
    // u16 its child), children at +0x28 (0x50 bytes each, u16 count +0x36; +0x4A u16 its bound); the bounds are the
    // pointers at +0x70 of [[+0x10] + 0x20]. A wheel's bound: +0x20 its half width, +0x28 its radius.
    static void ReadWheelBounds(Res r, Drawable dr)
    {
        if (r.V(r.Q(0x20)) is not long groups || r.V(r.Q(0x28)) is not long children || r.V(r.Q(0x10)) is not long phys
            || r.V(r.Q(phys + 0x20)) is not long comp || r.V(r.Q(comp + 0x70)) is not long bounds) return;
        int nc = r.U16(0x36);
        for (int i = 0, n = r.U16(0x34); i < n; i++)
        {
            long g = groups + 0x70 * i;
            uint bone = r.U32(g + 8);
            int child = r.U16(g + 0x1a);
            if (!Wheels.Bones.ContainsKey(bone) || child >= nc || r.V(r.Q(bounds + 8 * r.U16(children + 0x50 * child + 0x4a))) is not long bd) continue;
            dr.WheelBounds[bone] = (r.F(bd + 0x28), r.F(bd + 0x20));
        }
    }

    static ModelShader ReadShader(Res r, long sh)
    {
        var s = new ModelShader { Hash = r.U32(sh) };
        if (r.V(r.Q(sh + 0x10)) is not long slots || r.V(r.Q(sh + 0x20)) is not long table) return s;
        int texParams = r.Data[16 + table + 1];
        var found = new List<(uint slot, uint param, ulong tex)>();
        for (int i = 0; i < texParams; i++)
        {
            uint name = r.U32(table + 8 + 8 * i), off = r.U32(table + 12 + 8 * i);
            if ((off & 3) != 0 || off / 4 >= texParams) continue;
            if (r.V(r.Q(slots + 2 * off)) is not long tex) continue;
            s.Slots.Add((name, tex));
            if (r.V(r.Q(tex + 0x30)) is long rec && r.Q(rec + 8) is ulong h and not 0) found.Add((off / 4, name, h));
        }
        s.Textures = found.OrderBy(f => f.slot).Select(f => (f.param, f.tex)).ToList();
        // value parameters follow the texture entries (the table's u16 at +4 counts both): u32 name, u32 (low byte 3,
        // bits 8-19 the byte offset into the constants, bits 20-31 the size in bytes); the constants start 8 bytes into
        // the block at +0x08
        int allParams = r.Data[16 + table + 4] | r.Data[16 + table + 5] << 8;
        for (int i = texParams; i < allParams; i++)
        {
            long e = table + 8 + 8 * i;
            if (e + 8 > r.VirtSize) break;
            uint name = r.U32(e), w = r.U32(e + 4);
            if ((w & 0xff) != 3) break;
            s.Values[name] = ((int)((w >> 8) & 0xfff), (int)(w >> 20));
        }
        if (s.Values.Count > 0 && r.V(r.Q(sh + 8)) is long pd)
        {
            int n = s.Values.Values.Max(v => v.Offset + v.Bytes) / 4;
            if (pd + 8 + 4L * n <= r.VirtSize) s.Constants = Enumerable.Range(0, n).Select(k => r.F(pd + 8 + 4 * k)).ToArray();
        }
        return s;
    }

    static ModelGeometry ReadGeometry(Res r, long geo)
    {
        var d = r.Data;
        long vb = r.V(r.Q(geo + 8)) ?? throw new InvalidDataException("no vertex buffer");
        if (r.Q(vb + 0x10) != 0x1601) throw new InvalidDataException($"vertex buffer kind 0x{r.Q(vb + 0x10):x}");
        long vd = r.P(r.Q(vb + 0x18)) ?? throw new InvalidDataException("vertex data not in the physical block");
        long vbytes = r.U32(vb + 8) * 4L;
        if (vd + vbytes > d.Length || vbytes < 64) throw new InvalidDataException("vertex data runs past the end");
        uint Desc(int slot) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)(vd + 4 * slot)));
        float Fv(long o) => BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan((int)o));

        // triangles first: the highest vertex index they use bounds the position stream
        long link = r.V(r.Q(geo + 0x40)) ?? throw new InvalidDataException("no meshlet link");
        long mbs = r.V(r.Q(link)) ?? throw new InvalidDataException("no meshlet buffer");
        long mb = r.P(r.Q(mbs + 0x18)) ?? throw new InvalidDataException("meshlet data not in the physical block");
        long mbEnd = mb + r.U32(mbs + 8) * 4L;
        if (mbEnd > d.Length || mb + 12 > mbEnd) throw new InvalidDataException("meshlet data runs past the end");
        uint U(long o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)o));
        ushort H(long o) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan((int)o));
        int meshlets = (int)(U(mb) & 0xffff), tris = (int)U(mb + 4), refs = (int)U(mb + 8);
        long triAt = mb + 12 + 16L * meshlets, refAt = triAt + 4L * tris;
        if (refAt + 2L * refs > mbEnd) throw new InvalidDataException($"meshlets: {meshlets} meshlets, {tris} triangles, {refs} references overrun their buffer");
        // a meshlet's first reference and first triangle are u16s that wrap at 65,536 (large vehicle parts): they never go
        // back, so a smaller value than the last one counted 65,536 more
        var firstRef = new int[meshlets];
        var firstTri = new int[meshlets + 1];
        for (int m = 0, lv = 0, lt = 0; m < meshlets; m++)
        {
            long ml = mb + 12 + 16L * m;
            int v = H(ml + 4), t = H(ml + 6);
            while (v < lv) v += 65536;
            while (t < lt) t += 65536;
            firstRef[m] = lv = v; firstTri[m] = lt = t;
        }
        firstTri[meshlets] = tris;
        var tri = new List<int>(tris * 3);
        int maxIndex = -1;
        for (int m = 0; m < meshlets; m++)
        {
            int first = firstRef[m];
            for (int t = firstTri[m]; t < Math.Min(firstTri[m + 1], tris); t++)
            {
                uint w = U(triAt + 4L * t);
                int a = first + (int)(w & 127), b = first + (int)((w >> 7) & 127), c = first + (int)((w >> 14) & 127);
                if (a >= refs || b >= refs || c >= refs) throw new InvalidDataException($"triangle {t} references past {refs}");
                int ia = H(refAt + 2L * a), ib = H(refAt + 2L * b), ic = H(refAt + 2L * c);
                tri.Add(ia); tri.Add(ib); tri.Add(ic);
                maxIndex = Math.Max(maxIndex, Math.Max(ia, Math.Max(ib, ic)));
            }
        }
        if (tri.Count != 3L * tris) throw new InvalidDataException($"meshlets give {tri.Count / 3} of {tris} triangles");

        uint pd = Desc(0);
        int fmt = (int)(pd & 127), start = (int)(pd >> 7), stride = fmt switch { 66 => 8, 99 => 12, _ => 0 };
        if (stride == 0) throw new NotSupportedException($"position format {fmt}");
        int count = maxIndex + 1;
        if (start + (long)count * stride > vbytes) throw new InvalidDataException($"{count} positions run past the vertex data");
        var pos = new float[count * 3];
        float ox = Fv(vd + 0x60), oy = Fv(vd + 0x64), oz = Fv(vd + 0x68), sx = Fv(vd + 0x70), sy = Fv(vd + 0x74), sz = Fv(vd + 0x78);
        uint axis = U(vd + 0x6c);
        for (int i = 0; i < count; i++)
        {
            long p = vd + start + (long)i * stride;
            float x, y, z;
            if (fmt == 66)
            {
                x = ox + (d[p + 1] | d[p + 2] << 8 | d[p + 3] << 16) * sx;
                y = oy + (d[p] | d[p + 4] << 8 | d[p + 5] << 16) * sy;
                z = oz + (d[p + 6] | d[p + 7] << 8) * sz;
                if (axis == 0) (x, z) = (z, x);
                else if (axis == 1) (x, y, z) = (y, z, x);
            }
            else { x = Fv(p); y = Fv(p + 4); z = Fv(p + 8); }
            pos[3 * i] = x; pos[3 * i + 1] = y; pos[3 * i + 2] = z;
        }

        // a uv set: 66 two floats, 40 two s16 / 8192
        float[]? ReadUv(int slot)
        {
            uint ud = Desc(slot);
            int ufmt = (int)(ud & 127), ustart = (int)(ud >> 7), ustride = ufmt switch { 66 => 8, 40 => 4, _ => 0 };
            if (ud == 0 || ustride == 0 || ustart + (long)count * ustride > vbytes) return null;
            var uv = new float[count * 2];
            for (int i = 0; i < count; i++)
            {
                long p = vd + ustart + (long)i * ustride;
                if (ufmt == 66) { uv[2 * i] = Fv(p); uv[2 * i + 1] = Fv(p + 4); }
                else { uv[2 * i] = (short)H(p) / 8192f; uv[2 * i + 1] = (short)H(p + 2) / 8192f; }
            }
            return uv;
        }
        // normals, slot 2: format 33 an octahedral map in a u32 (bit 31 set: 10-bit fields at bits 0 and 10, clear: 8-bit at
        // bits 0 and 8; z = 1 - |x| - |y|, folded over the diagonals where negative), 99 three floats. In the model's axes:
        // the packed positions' axis order does not turn them (92 % of 128 million vertices lie within 26 degrees of their
        // faces' normal read this way).
        float[]? normals = null;
        uint nd = Desc(2);
        int nfmt = (int)(nd & 127), nstart = (int)(nd >> 7);
        if (nstart != 0 && (nfmt == 33 || nfmt == 99) && nstart + (long)count * (nfmt == 33 ? 4 : 12) <= vbytes)
        {
            normals = new float[count * 3];
            for (int i = 0; i < count; i++)
            {
                float x, y, z;
                if (nfmt == 33)
                {
                    uint w = U(vd + nstart + 4L * i);
                    int bits = w >> 31 == 1 ? 10 : 8;
                    float max = (1 << bits) - 1;
                    x = (w & (uint)max) / max * 2 - 1; y = ((w >> bits) & (uint)max) / max * 2 - 1; z = 1 - Math.Abs(x) - Math.Abs(y);
                    if (z < 0) { x -= MathF.CopySign(-z, x); y -= MathF.CopySign(-z, y); }
                }
                else { long p = vd + nstart + 12L * i; x = Fv(p); y = Fv(p + 4); z = Fv(p + 8); }
                float l = MathF.Sqrt(x * x + y * y + z * z);
                if (l < 1e-6f) (x, y, z, l) = (0, 0, 1, 1);
                normals[3 * i] = x / l; normals[3 * i + 1] = y / l; normals[3 * i + 2] = z / l;
            }
        }
        float[]? uv = ReadUv(3);
        float[]? uv1 = ReadUv(4);
        var channels = new uint[16];
        for (int i = 0; i < 16; i++) channels[i] = Desc(i);
        return new ModelGeometry { Positions = pos, Normals = normals, Uvs = uv, Uvs1 = uv1, Triangles = tri.ToArray(), PositionFormat = fmt, Axis = fmt == 66 ? axis : 2,
                                   Channels = channels, VertexData = d.AsSpan((int)vd, (int)vbytes).ToArray() };
    }

    // Wavefront OBJ: one group per geometry, positions, UVs (v flipped) where the geometry has them.
    public static string Obj(Drawable dr, int lod)
    {
        var sb = new StringBuilder();
        var ci = CultureInfo.InvariantCulture;
        sb.Append("# ").Append(dr.Name).Append(", ").Append(Drawable.LodNames[lod]).Append(" detail\n");
        int vbase = 1, tbase = 1, gi = 0;
        foreach (var g in dr.Lods[lod])
        {
            sb.Append("g geometry_").Append(gi++).Append('\n');
            for (int i = 0; i < g.VertexCount; i++)
                sb.Append(ci, $"v {g.Positions[3 * i]:R} {g.Positions[3 * i + 1]:R} {g.Positions[3 * i + 2]:R}\n");
            if (g.Uvs != null)
                for (int i = 0; i < g.VertexCount; i++) sb.Append(ci, $"vt {g.Uvs[2 * i]:R} {1 - g.Uvs[2 * i + 1]:R}\n");
            for (int t = 0; t < g.Triangles.Length; t += 3)
            {
                int a = g.Triangles[t] + vbase, b = g.Triangles[t + 1] + vbase, c = g.Triangles[t + 2] + vbase;
                if (g.Uvs == null) sb.Append(ci, $"f {a} {b} {c}\n");
                else
                {
                    int ta = g.Triangles[t] + tbase, tb = g.Triangles[t + 1] + tbase, tc = g.Triangles[t + 2] + tbase;
                    sb.Append(ci, $"f {a}/{ta} {b}/{tb} {c}/{tc}\n");
                }
            }
            vbase += g.VertexCount;
            if (g.Uvs != null) tbase += g.VertexCount;
        }
        return sb.ToString();
    }
}
