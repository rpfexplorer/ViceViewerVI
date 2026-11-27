using System.Text;

namespace ViceViewerVI.Core;

// What an entry is: the resource type byte (the engine notes 5.2.7) or the magic of its decoded data.
public static class Formats
{
    static readonly string[] ResExt = {
        "rpf", "mf", "dr", "ft", "dd", "td", "bn", "bd", "pd", "bs", "sd", "mt", "sc", "cs", "datb", "bdr", "bdd", "bft", "vert" };
    static readonly string[] ResExt64 = {
        "mrf", "cut", "gfx", "cd", "ld", "pmd", "pm", "ed", "pt", "map", "typ", "ch", "ldb", "jd", "ad", "nv", "nvs", "pl",
        "nd", "vr", "wr", "nh", "fd", "as", "sm", "script", "ascript", "sma", "iasf", "fc", "lfc", "cg", "asd", "rdb", "fbs",
        "cps", "sp", "tsl", "mmd", "fid", "msk", "hdat", "nmd", "smm", "ascd", "rd", "smam", "ldbmt", "nmd", "kit", "cgc", "cov" };

    static readonly Dictionary<string, string> ResLong = new()
    {
        ["rpf"] = "archive", ["mf"] = "manifest", ["dr"] = "drawable", ["ft"] = "fragment", ["dd"] = "drawable dictionary",
        ["td"] = "texture dictionary", ["bn"] = "bounds", ["bd"] = "bounds dictionary", ["pd"] = "particle dictionary",
        ["cd"] = "clip dictionary", ["ad"] = "animation dictionary", ["nv"] = "navmesh", ["script"] = "script",
        ["map"] = "map data", ["typ"] = "archetypes", ["kit"] = "MetaPed kit", ["cov"] = "cover points",
        ["bdr"] = "BVH bounds", ["bdd"] = "BVH bounds dictionary", ["bft"] = "BVH fragment bounds", ["sm"] = "shared mesh",
        ["ldbmt"] = "lod database", ["sp"] = "spawn points", ["cut"] = "cutscene", ["gfx"] = "Scaleform movie",
    };

    public static string ResourceExt(int type) =>
        type >= 0 && type < ResExt.Length ? ResExt[type] : type >= 64 && type - 64 < ResExt64.Length ? ResExt64[type - 64] : $"res{type}";

    // The extension a resource has in the game's file names: "#dr", "#typ" (the names in the archives use these).
    public static string ResourceFileExt(int type) => type == 0 ? "rpf" : "#" + ResourceExt(type);

    // Magic of the first bytes of decoded data, as a short key.
    public static string Magic(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 4)
        {
            if (Archive.LooksLikeRpf9(b)) return "RPF9";
            string m = Encoding.ASCII.GetString(b[..4]);
            if (m is "PSIN" or "RBF0" or "SGD5" or "EDUP" or "ETPF" or "ADAT" or "OggS" or "RIFF") return m;
            if (m.StartsWith("KB2") || m.StartsWith("BIK")) return "BINK";
            if (b.Length >= 8 && Encoding.ASCII.GetString(b.Slice(4, 4)) == "ftyp") return "MP4";
        }
        var t = b;
        if (t.Length >= 3 && t[0] == 0xEF && t[1] == 0xBB && t[2] == 0xBF) t = t[3..];
        if (t.Length >= 5 && Encoding.ASCII.GetString(t[..5]) == "<?xml") return "XML";
        if (t.Length > 0 && t[0] == '<') return "XML";
        int printable = 0;
        foreach (var c in t) if (c is >= 0x20 and < 0x7F or 9 or 10 or 13) printable++;
        if (t.Length >= 8 && printable == t.Length) return "TEXT";
        return "BIN";
    }

    public static string MagicExt(string? m) => m switch
    {
        "RPF9" => "rpf", "PSIN" => "pso", "RBF0" => "rbf", "SGD5" => "fxdb", "EDUP" => "edup", "ETPF" => "ttpf",
        "ADAT" => "adat", "BINK" => "bk2", "MP4" => "mp4", "OggS" => "ogg", "RIFF" => "wav", "XML" => "xml", "TEXT" => "txt",
        _ => "bin",
    };

    static string MagicType(string? m) => m switch
    {
        "RPF9" => "RPF9 archive", "PSIN" => "PSO data", "RBF0" => "RBF0 data", "SGD5" => "Shader library (fxdb)",
        "EDUP" => "EDUP resource", "ETPF" => "Texture pack (ttpf)", "ADAT" => "Audio data", "BINK" => "Bink 2 video",
        "MP4" => "MP4 video", "OggS" => "Ogg audio", "RIFF" => "RIFF/WAV", "XML" => "XML document", "TEXT" => "Text",
        "BIN" => "Binary data", _ => "File",
    };

    static readonly Dictionary<string, string> ExtType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["meta"] = "Metadata", ["xml"] = "XML document", ["txt"] = "Text", ["dat"] = "Data", ["ymt"] = "Metadata",
        ["bk2"] = "Bink 2 video", ["bik"] = "Bink video", ["fxdb"] = "Shader library (fxdb)", ["rpf"] = "RPF9 archive",
        ["json"] = "JSON", ["csv"] = "CSV", ["ttpf"] = "Texture pack (ttpf)", ["clip"] = "Animation clip",
    };

    public static string TypeText(Entry e, string? nameExt)
    {
        if (e.ResType == 0) return "RPF9 archive";
        if (e.ResType > 0)
        {
            string x = ResourceExt(e.ResType);
            return ResLong.TryGetValue(x, out var l) ? $"Resource: {l} ({x})" : $"Resource ({x})";
        }
        if (e.Magic != null && e.Magic != "BIN") return MagicType(e.Magic);
        if (nameExt != null && ExtType.TryGetValue(nameExt, out var t)) return t;
        if (e.Magic != null) return MagicType(e.Magic);
        return nameExt != null ? nameExt.ToUpperInvariant() + " file" : "File";
    }

    // Search categories: by resource type, else by magic or extension.
    public static readonly string[] Categories = {
        "All", "Archives", "Models", "Textures", "Animation clips", "Animation (other)", "Bounds and collision",
        "Navmeshes and cover", "Scripts", "Map data", "Audio", "Videos", "Shaders", "Data (PSO, RBF0, meta, XML)", "Other" };

    public static string Category(Entry e, string? nameExt)
    {
        string r = e.ResType >= 0 ? ResourceExt(e.ResType) : "";
        switch (r)
        {
            case "rpf": return "Archives";
            case "dr": case "dd": case "ft": case "kit": case "sm": case "vert": case "mf": return "Models";
            case "td": return "Textures";
            case "cd": return "Animation clips";
            case "ad": case "as": case "cps": case "fd": case "ascd": case "asd": case "cs": case "mrf": case "cut": return "Animation (other)";
            case "bn": case "bd": case "bs": case "bdr": case "bdd": case "bft": return "Bounds and collision";
            case "nv": case "nvs": case "cov": case "sp": case "nh": case "nd": return "Navmeshes and cover";
            case "script": case "ascript": case "sc": return "Scripts";
            case "map": case "typ": case "ldb": case "ldbmt": case "mt": return "Map data";
        }
        if (r != "") return "Other";
        string ext = (nameExt ?? "").ToLowerInvariant();
        if (ext == "clip") return "Animation clips";
        return e.Magic switch
        {
            "RPF9" => "Archives",
            "ADAT" or "OggS" or "RIFF" => "Audio",
            "BINK" or "MP4" => "Videos",
            "SGD5" => "Shaders",
            "PSIN" or "RBF0" or "XML" or "TEXT" => "Data (PSO, RBF0, meta, XML)",
            _ => ext is "meta" or "xml" or "txt" or "dat" ? "Data (PSO, RBF0, meta, XML)" : ext is "bk2" or "bik" ? "Videos" : "Other",
        };
    }

    // Reads the first bytes of a plain file entry and records its magic (resources have their type byte).
    public static void Probe(Entry e)
    {
        if (e.Magic != null || e.ResType >= 0 || e.IsDirectoryLike || e.Size == 0) return;
        try
        {
            using var s = e.Archive.OpenDecoded(e);
            var b = new byte[(int)Math.Min(64, e.Size)];
            int n = 0, r;
            while (n < b.Length && (r = s.Read(b, n, b.Length - n)) > 0) n += r;
            e.Magic = Magic(b.AsSpan(0, n));
        }
        catch (Exception ex) { e.Magic = "BIN"; e.ProbeError = ex.Message; }
    }
}
