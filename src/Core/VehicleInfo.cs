namespace ViceViewerVI.Core;

// A vehicle's metadata: packs_concat.rpf holds vehicle_metadata.rpf, which holds <vehicle>/vehicleinfo.#mt and
// common_vehicle.#mt (what every vehicle shares), PSO resources. Objects are named by the joaat at member 0xE6E17F14.
//   recipe 0x51019114: 0xFB1F80FF the joaat of the vehicle's name, 0x5BDC13E3 the paint (R, G, B, A bytes, linear;
//          magenta 0xFFFF00FF is unset), 0xE89B8540 the parts it is built of (names)
//   part 0x0CAEF606: 0x37A6F9EF its slot (joaat: "rims", "tyres"), 0x7E5D1612 its elements, 0x61E1E572 its features
//   element 0x77F2B89E: 0x8605BF0E the name hash of a model of vehicles_wheels.rpf
//   feature: a set 0xF5E9D7DF (0xBF340AAB more names), a size 0x9A172293 (WheelSize) or an attachment 0xCFFA35BD
//            (WheelAttach: at 0xA8F2CFB7 a structure 0x73F23C6B, the bone's joaat at its 0xCA4BA271, four floats at its
//            0xAEC34EAC; 0x67D26872 flags, 0x54603423 a bool)
//   0xE59AA857: the vehicle's rim radius, front 0x933301BE, rear 0x76706238, middle 0x3D6B297A (when above 0)
// The parts are walked depth first, each part's features after it, in list order (the order decides between two size
// features for the same wheel).
public sealed record VehicleRecipe((byte R, byte G, byte B)? Paint, ulong Rim, ulong Tyre, List<WheelAttach> RimAt, List<WheelAttach> TyreAt,
                                   List<WheelSize> Sizes, float RimFront, float RimRear, float RimMiddle);

// Turn: a unit axis and an angle (radians). Left: flag bit 0. Turned: the bool 0x54603423.
public sealed record WheelAttach(uint Bone, float[] Turn, bool Left, bool Turned);

// Axle 0xA12D16C3 (0 front, 1 middle, 2 rear, 3 all), Target 0xBA434B0E (one wheel alone), Rim 0xAF61C6DA (radius),
// RimPart 0x3D37E0DF (the rim's radius as a part of the tyre's), Tyre 0x50A76E0E (radius), Width 0x96BEECA0, Add
// 0x0341FF8F (added to what is there, else replacing it); the stance: Track 0x161B797E + 0x534C819F (further out),
// Camber 0x9C11C059 (radians), RimOffset 0x44028028 (the rim along the axle)
public sealed record WheelSize(uint Axle, uint Target, float Rim, float RimPart, float Tyre, float Width, bool Add, float Track, float Camber, float RimOffset);

public static class VehicleInfo
{
    const uint Recipe = 0x51019114, RecipeVehicle = 0xFB1F80FF, RecipeColour = 0x5BDC13E3, RecipeParts = 0xE89B8540, Unset = 0xFFFF00FF;
    const uint Name = 0xE6E17F14, Part = 0x0CAEF606, Slot = 0x37A6F9EF, Elements = 0x7E5D1612, Features = 0x61E1E572;
    const uint Element = 0x77F2B89E, Model = 0x8605BF0E, Set = 0xF5E9D7DF, SetItems = 0xBF340AAB, Size = 0x9A172293, SizeRimRatio = 0x3D37E0DF;
    const uint Info = 0xE59AA857, RimFront = 0x933301BE, RimRear = 0x76706238, RimMiddle = 0x3D6B297A;
    const uint Attach = 0xCFFA35BD, AttachAt = 0xA8F2CFB7, Spot = 0x73F23C6B, SpotBone = 0xCA4BA271, SpotTurn = 0xAEC34EAC, Flags = 0x67D26872, Turned = 0x54603423;
    static readonly uint Rims = Hashes.Joaat("rims"), Tyres = Hashes.Joaat("tyres");

    static readonly object Lock = new();
    static string? _dump;
    static Archive? _metadata;
    static Dictionary<uint, (PsoResource P, uint Kind, int O)>? _common;

    // The vehicle's first recipe; null when the model is no vehicle or the game has no metadata for it.
    // vehicle: the model's name, as "picador_hi.#ft".
    public static VehicleRecipe? First(string vehicle, string dump, CryptoContext crypto)
    {
        string stem = vehicle.Split('.')[0];
        foreach (var lod in new[] { "_hi", "_mid" })
            if (stem.EndsWith(lod)) { stem = stem[..^lod.Length]; break; }
        try
        {
            byte[] d;
            Dictionary<uint, (PsoResource, uint, int)> common;
            lock (Lock)
            {
                if (_dump != dump) { _metadata = Open(dump, crypto); _common = null; _dump = dump; }
                if (_metadata == null || Find(_metadata, stem + "/vehicleinfo.#mt") is not { } e) return null;
                d = _metadata.ReadDecoded(e);
                _common ??= Find(_metadata, "common_vehicle.#mt") is { } c && _metadata.ReadDecoded(c) is var cd && PsoResource.Is(cd) ? Index(new PsoResource(cd)) : new();
                common = _common;
            }
            if (!PsoResource.Is(d)) return null;
            var p = new PsoResource(d);
            uint name = Hashes.Joaat(stem);
            int o = p.Objects(Recipe).FirstOrDefault(o => p.At(Recipe, o, RecipeVehicle) is int v && v >= 0 && p.U32(v) == name, -1);
            if (o < 0) return null;
            // the first recipe's colour, unset or not (the game takes no other recipe's)
            (byte, byte, byte)? paint = p.At(Recipe, o, RecipeColour) is int c0 && c0 >= 0 && p.U32(c0) != Unset ? (Srgb(p.U8(c0)), Srgb(p.U8(c0 + 1)), Srgb(p.U8(c0 + 2))) : null;

            var local = Index(p);
            (PsoResource P, uint Kind, int O)? Get(uint n) => local.TryGetValue(n, out var x) || common.TryGetValue(n, out x) ? x : null;
            ulong rim = 0, tyre = 0;
            List<WheelAttach> rimAt = new(), tyreAt = new();
            var sizes = new List<WheelSize>();
            var seen = new HashSet<uint>();
            var todo = new Stack<uint>(p.HashArray(p.At(Recipe, o, RecipeParts)).AsEnumerable().Reverse());
            while (todo.Count > 0)
            {
                uint n = todo.Pop();
                if (!seen.Add(n) || Get(n) is not { } f) continue;
                var (q, k, fo) = f;
                float F(uint m) => q.At(k, fo, m) is int at && at >= 0 ? q.F32(at) : 0;
                uint U(uint m) => q.At(k, fo, m) is int at && at >= 0 ? q.U32(at) : 0;
                List<uint> more = new();
                if (k == Part)
                {
                    uint slot = q.At(Part, fo, Slot) is int so && so >= 0 ? q.U32(so) : 0;
                    more = q.At(Part, fo, Features) is int fe && fe >= 0 ? q.HashArray(fe) : new();
                    if ((slot == Rims && rim == 0) || (slot == Tyres && tyre == 0))
                    {
                        var el = q.HashArray(q.At(Part, fo, Elements)).Select(Get).FirstOrDefault();
                        if (el is { Kind: Element } e && e.P.At(Element, e.O, Model) is int mo && mo >= 0 && e.P.U64(mo) is var m && m != 0)
                        {
                            var at = more.Select(Get).Where(x => x is { Kind: Attach }).Select(x => ReadAttach(x!.Value.P, x.Value.O)).ToList();
                            if (slot == Rims) (rim, rimAt) = (m, at); else (tyre, tyreAt) = (m, at);
                        }
                    }
                }
                else if (k == Set && q.At(Set, fo, SetItems) is int si && si >= 0) more = q.HashArray(si);
                else if (k == Size)
                    sizes.Add(new WheelSize(U(0xA12D16C3), U(0xBA434B0E), F(0xAF61C6DA), F(SizeRimRatio), F(0x50A76E0E), F(0x96BEECA0),
                                            q.At(Size, fo, 0x0341FF8F) is int ad && ad >= 0 && q.U8(ad) != 0, F(0x161B797E) + F(0x534C819F), F(0x9C11C059), F(0x44028028)));
                for (int i = more.Count - 1; i >= 0; i--) todo.Push(more[i]);
            }
            float Rim(uint member) => p.Objects(Info).Select(i => p.At(Info, i, member)).FirstOrDefault(a => a >= 0, -1) is int a && a >= 0 ? p.F32(a) : 0;
            return new VehicleRecipe(paint, rim, tyre, rimAt, tyreAt, sizes, Rim(RimFront), Rim(RimRear), Rim(RimMiddle));
        }
        catch { }   // unreadable metadata: no paint, no wheels
        return null;
    }

    static WheelAttach ReadAttach(PsoResource q, int o)
    {
        int spot = q.At(Attach, o, AttachAt);
        int turn = q.At(Spot, spot, SpotTurn);
        return new WheelAttach(q.U32(q.At(Spot, spot, SpotBone)), new[] { q.F32(turn), q.F32(turn + 4), q.F32(turn + 8), q.F32(turn + 12) },
                               (q.U8(q.At(Attach, o, Flags)) & 1) != 0, q.U8(q.At(Attach, o, Turned)) != 0);
    }

    // the objects of the kinds read here, by name
    static Dictionary<uint, (PsoResource, uint, int)> Index(PsoResource p)
    {
        var ix = new Dictionary<uint, (PsoResource, uint, int)>();
        foreach (uint k in new[] { Part, Element, Set, Size, Attach })
            foreach (int o in p.Objects(k))
                if (p.At(k, o, Name) is int n && n >= 0) ix.TryAdd(p.U32(n), (p, k, o));
        return ix;
    }

    // in packs_concat.rpf (the app's tree shows it under packs.rpf, which it merges with)
    static Archive? Open(string dump, CryptoContext crypto) => Nested(dump, crypto, new[] { "packs_concat.rpf", "packs.rpf" }, "packs/base/data/vehicles/vehicle_metadata.rpf");

    // An archive inside one of the game's root archives, found by its path
    public static Archive? Nested(string dump, CryptoContext crypto, string[] roots, string path)
    {
        foreach (var root in roots)
        {
            Archive a;
            try { a = new Archive(crypto, GameFs.Open(Path.Combine(dump, root)), root); } catch { continue; }   // a game without it
            if (Find(a, path) is { } e) return a.OpenNested(e, Path.GetFileName(path));
        }
        return null;
    }

    // entries are hashed with or without their extension
    public static Entry? Find(Archive a, string path)
    {
        int dot = path.LastIndexOf('.');
        ulong h1 = Hashes.Name(path), h2 = dot < 0 ? h1 : Hashes.Name(path[..dot]);
        return a.Entries.FirstOrDefault(x => x.NameHash == h1 || x.NameHash == h2);
    }

    static byte Srgb(byte linear)
    {
        double l = linear / 255.0;
        return (byte)Math.Round(255 * (l <= 0.0031308 ? 12.92 * l : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055));
    }
}
