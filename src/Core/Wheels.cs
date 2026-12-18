namespace ViceViewerVI.Core;

// A vehicle's wheels: the fragment holds neither rim nor tyre. Its first recipe names both (VehicleInfo), models of
// levels.rpf/levels/americas/vehicles/vehicles_wheels.rpf shared by every vehicle, with the axle along x, sized and
// placed as the game does it: sizes from the fragment's wheel bounds and the recipe's size features, each attachment's
// turn, the tyre's sidewall bones following the rim. Not applied: a rim's per-vehicle width, calipers and brakes.
public static class Wheels
{
    // the game's wheel bones (joaat of the name): whether a front wheel, whether a middle one
    public static readonly Dictionary<uint, (bool Front, bool Middle)> Bones = new()
    {
        [0xC5632281] = (true, false), [0x07F7A965] = (true, false), [0x6512E1D6] = (false, false), [0x638BE088] = (false, false),
        [0x65A722CD] = (false, true), [0xAD5C9421] = (false, true), [0x545B8036] = (false, true), [0xA9030B6E] = (false, true),
        [0xCA346BE2] = (false, true), [0xF73DA7E2] = (false, true), [0x88B5E8A1] = (true, false), [0xA958D516] = (true, false),
        [0x8E1FD1C6] = (false, false), [0xBB2CA178] = (false, false), [0xB4E550F6] = (false, true), [0xEE7AEA12] = (false, true),
        [0xDC019F9E] = (false, true), [0xFC09D10A] = (false, true), [0xDEED17E0] = (false, true), [0x9F170E47] = (false, true),
        [0x3A629B75] = (false, false), [0x931BA397] = (false, false),
    };

    static readonly object Lock = new();
    static string? _dump;
    static Archive? _models;

    // the two bones of a tyre model that carry its sidewalls (tyre_profile_outside, tyre_profile_inside): they follow the
    // rim's scale, so that the tyre's inner edge sits on the rim
    static readonly uint[] Sidewall = { 0xE11EB2E5, 0xEB2B8E36 };

    // The placed rim and tyre geometries (Tyre: which), or none when the vehicle has no recipe wheels or no wheel bounds.
    // A wheel goes on each bone that the rim and the tyre both attach to, the game's table has and the fragment has a
    // bound for.
    public static List<(ModelGeometry G, bool Tyre)> For(Drawable vehicle, VehicleRecipe? recipe, ExplorerContext ctx)
    {
        var placed = new List<(ModelGeometry, bool)>();
        if (recipe is not { Rim: not 0, Tyre: not 0 } r || vehicle.WheelBounds.Count == 0) return placed;
        var rim = Load(r.Rim, ctx); var tyre = Load(r.Tyre, ctx);
        if (rim == null || tyre == null) return placed;
        float rimRadius = Radius(rim), tyreRadius = Radius(tyre);
        if (rimRadius <= 0 || tyreRadius <= 0) return placed;
        foreach (var a in r.RimAt)
        {
            if (!Bones.TryGetValue(a.Bone, out var kind) || !vehicle.WheelBounds.TryGetValue(a.Bone, out var bound)) continue;
            var t = r.TyreAt.FirstOrDefault(x => x.Bone == a.Bone);
            int bi = vehicle.Bones.FindIndex(b => b.Hash == a.Bone);
            if (t == null || bi < 0) continue;
            float baseRim = kind.Middle && r.RimMiddle > 0 ? r.RimMiddle : kind.Front ? r.RimFront : r.RimRear;
            if (Size(baseRim, bound.Radius, bound.HalfWidth, r.Sizes, kind) is not { } w) continue;
            float k = w.Rim / rimRadius, tk = w.Tyre / tyreRadius;
            var bone = vehicle.Bones[bi];
            var (track, camber, along) = Stance(r.Sizes, kind);
            // a rim's face is on its left: mirrored across the wheel's plane where its flag bit 0 and the bool are clear
            var rims = Place(rim, new[] { 2 * w.RimWidth, k, k }, 1, !a.Left && !a.Turned, a.Turn, bone.InvBind).ToList();
            var tyres = Place(tyre, new[] { 2 * w.Width, tk, tk }, k / tk, false, t.Turn, bone.InvBind).ToList();
            if (track != 0 || camber != 0 || along != 0)
            {
                Stand(rims, bone.At, track, camber, along);
                Stand(tyres, bone.At, track, camber, 0);
            }
            foreach (var g in rims) placed.Add((g, false));
            foreach (var g in tyres) placed.Add((g, true));
        }
        return placed;
    }

    static bool ForAxle(WheelSize f, (bool Front, bool Middle) w) =>
        f.Axle == 3 || (f.Axle == 0 && w.Front) || (f.Axle == 1 && w.Middle) || (f.Axle == 2 && !w.Front && !w.Middle);

    // The wheel's sizes as the game works them out: the rim from the vehicle's value for the axle, the tyre's radius and
    // width from the wheel's bound; each size feature for the axle adds to them (Add) or replaces what it gives (non-zero);
    // then the rim's part of the tyre, when given, makes the rim's radius; the rim stays under 0.99 of the tyre, the tyre
    // within 0.05-5 m and the rim 0.04-4.99 m. Null when a feature is for one wheel alone (which wheel is not known).
    static (float Rim, float Tyre, float Width, float RimWidth)? Size(float rim, float tyre, float halfWidth, List<WheelSize> sizes, (bool, bool) wheel)
    {
        float width = 2 * halfWidth, rimWidth = width, part = 0, more = 0;
        foreach (var f in sizes.Where(f => ForAxle(f, wheel)))
        {
            if (f.Target != 0) return null;
            float nr = f.Add ? rim + f.Rim : f.Rim, nt = f.Add ? tyre + f.Tyre : f.Tyre, nw = f.Add ? width + f.Width : f.Width;
            if (nr != 0) rim = nr;
            if (nt != 0) tyre = nt;
            if (f.Add) more += f.RimPart; else if (f.RimPart > 0) part = f.RimPart;
            if (nw != 0) { rimWidth = width > 0 ? nw * rimWidth / width : 0; width = nw; }
        }
        if (part > 0) rim = part * tyre;
        if (more != 0) rim = Math.Max(0, more * tyre + rim);
        if (!(rim > 0 && tyre > 0 && width > 0)) return null;
        return (Math.Clamp(Math.Min(rim, 0.99f * tyre), 0.04f, 4.99f), Math.Clamp(tyre, 0.05f, 5f), width, rimWidth);
    }

    // how the axle's wheels stand, summed over its size features: further out (m), turned about the car's length (rad),
    // the rim moved along the axle (m)
    static (float Track, float Camber, float Along) Stance(List<WheelSize> sizes, (bool, bool) wheel)
    {
        float t = 0, c = 0, a = 0;
        foreach (var f in sizes.Where(f => ForAxle(f, wheel))) { t += f.Track; c += f.Camber; a += f.RimOffset; }
        return (t, c, a);
    }

    // what the game takes as a wheel model's radius: half the height (z) of its vertices
    static float Radius(Drawable m)
    {
        float lo = float.MaxValue, hi = float.MinValue;
        if (m.FirstLod >= 0)
            foreach (var g in m.Lods[m.FirstLod])
                for (int i = 2; i < g.Positions.Length; i += 3) { lo = Math.Min(lo, g.Positions[i]); hi = Math.Max(hi, g.Positions[i]); }
        return hi > lo ? (hi - lo) / 2 : 0;
    }

    // v turned about the unit axis turn[0..2] by the angle turn[3] (Rodrigues)
    static (float, float, float) Turn(float x, float y, float z, float[] turn)
    {
        float len = MathF.Sqrt(turn[0] * turn[0] + turn[1] * turn[1] + turn[2] * turn[2]);
        if (len == 0 || turn[3] == 0) return (x, y, z);
        float kx = turn[0] / len, ky = turn[1] / len, kz = turn[2] / len, s = MathF.Sin(turn[3]), c = MathF.Cos(turn[3]), dot = kx * x + ky * y + kz * z;
        return (x * c + (ky * z - kz * y) * s + kx * dot * (1 - c), y * c + (kz * x - kx * z) * s + ky * dot * (1 - c), z * c + (kx * y - ky * x) * s + kz * dot * (1 - c));
    }

    // The model's geometries as they stand on the vehicle: scaled (x the axle), the sidewall vertices of a tyre across
    // the axle by bead (by their weight on those bones), mirrored when asked (wound the other way, so the faces still
    // point out), turned by the attachment, then out of the bone's space with its inverse bind matrix.
    static IEnumerable<ModelGeometry> Place(Drawable m, float[] scale, float bead, bool mirror, float[] turn, float[] inv)
    {
        if (m.FirstLod < 0) yield break;
        var side = m.Bones.Select(b => Sidewall.Contains(b.Hash)).ToArray();
        float mx = mirror ? -1 : 1;
        (float, float, float) Out(float x, float y, float z, bool point)
        {
            float tx = point ? x - inv[12] : x, ty = point ? y - inv[13] : y, tz = point ? z - inv[14] : z;
            return (inv[0] * tx + inv[1] * ty + inv[2] * tz, inv[4] * tx + inv[5] * ty + inv[6] * tz, inv[8] * tx + inv[9] * ty + inv[10] * tz);
        }
        foreach (var g in m.Lods[m.FirstLod])
        {
            int n = g.VertexCount;
            var skin = bead != 1 ? g.Skin() : null;
            var p = new float[3 * n];
            float[]? nr = g.Normals != null ? new float[3 * n] : null;
            for (int i = 0; i < n; i++)
            {
                float f = 1;
                if (skin is var (bones, weights))
                {
                    float all = 0, on = 0;
                    for (int j = 0; j < 4; j++)
                    {
                        all += weights[4 * i + j];
                        if (weights[4 * i + j] > 0 && bones[4 * i + j] < side.Length && side[bones[4 * i + j]]) on += weights[4 * i + j];
                    }
                    if (all > 0) f = 1 + on / all * (bead - 1);
                }
                var (x, y, z) = Turn(mx * scale[0] * g.Positions[3 * i], f * scale[1] * g.Positions[3 * i + 1], f * scale[2] * g.Positions[3 * i + 2], turn);
                (p[3 * i], p[3 * i + 1], p[3 * i + 2]) = Out(x, y, z, true);
                if (nr != null)
                {
                    var (a, b, c) = Turn(g.Normals![3 * i] / (mx * scale[0]), g.Normals[3 * i + 1] / (f * scale[1]), g.Normals[3 * i + 2] / (f * scale[2]), turn);
                    var (ox, oy, oz) = Out(a, b, c, false);
                    float l = MathF.Sqrt(ox * ox + oy * oy + oz * oz);
                    if (l > 0) (nr[3 * i], nr[3 * i + 1], nr[3 * i + 2]) = (ox / l, oy / l, oz / l);
                }
            }
            var t = (int[])g.Triangles.Clone();
            if (mirror) for (int i = 0; i + 2 < t.Length; i += 3) (t[i + 1], t[i + 2]) = (t[i + 2], t[i + 1]);
            yield return new ModelGeometry { Positions = p, Normals = nr, Triangles = t, PositionFormat = g.PositionFormat };
        }
    }

    // A wheel moved out from the car along its axle and turned about the car's length at its centre: out metres
    // further, camber radians (positive: its top towards the car), the rim alone along metres along the axle first.
    static void Stand(List<ModelGeometry> gs, float[] centre, float out_, float camber, float along)
    {
        float side = centre[0] < 0 ? -1 : 1, s = MathF.Sin(-side * camber), c = MathF.Cos(-side * camber);
        foreach (var g in gs)
        {
            var p = g.Positions;
            for (int i = 0; i < p.Length; i += 3)
            {
                float x = p[i] - centre[0] + side * along, z = p[i + 2] - centre[2];
                p[i] = centre[0] + x * c + z * s + side * out_;
                p[i + 2] = centre[2] + z * c - x * s;
            }
            if (g.Normals is { } nr)
                for (int i = 0; i < nr.Length; i += 3) (nr[i], nr[i + 2]) = (nr[i] * c + nr[i + 2] * s, nr[i + 2] * c - nr[i] * s);
        }
    }

    // A wheel model by its name hash: the _hi one when the name list knows the name
    static Drawable? Load(ulong name, ExplorerContext ctx)
    {
        try
        {
            lock (Lock)
            {
                if (_dump != ctx.DumpFolder)
                {
                    _models = VehicleInfo.Nested(ctx.DumpFolder, ctx.Crypto, new[] { "levels.rpf", "levels_concat.rpf" }, "levels/americas/vehicles/vehicles_wheels.rpf");
                    _dump = ctx.DumpFolder;
                }
                if (_models == null) return null;
                string? low = ctx.Names.PathOf(name);
                var e = (low != null ? VehicleInfo.Find(_models, low.Split('.')[0] + "_hi.#dr") : null) ?? _models.Entries.FirstOrDefault(x => x.NameHash == name);
                if (e == null) return null;
                return ModelReader.Read(_models.ReadDecoded(e), e.VirtSize, e.ResType)[0];
            }
        }
        catch { return null; }   // a model that does not read: no wheels
    }
}
