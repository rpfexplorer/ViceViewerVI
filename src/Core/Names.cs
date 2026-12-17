using System.Numerics;
using System.Text;

namespace ViceViewerVI.Core;

public static class Hashes
{
    // First 64 bits of MurmurHash3_x64_128, seed 0, of the lowercased path with \ as / (0x8D8240); only the
    // length's low byte is mixed into the finalization (the engine notes 5.2.6).
    public static ulong Name(string path)
    {
        var s = path.Replace('\\', '/').ToLowerInvariant();
        return Murmur(Encoding.UTF8.GetBytes(s));
    }

    public static ulong Murmur(ReadOnlySpan<byte> d)
    {
        const ulong c1 = 0x87c37b91114253d5, c2 = 0x4cf5ad432745937f;
        ulong h1 = 0, h2 = 0;
        int nb = d.Length / 16;
        for (int i = 0; i < nb; i++)
        {
            ulong k1 = BitConverter.ToUInt64(d.Slice(i * 16, 8)), k2 = BitConverter.ToUInt64(d.Slice(i * 16 + 8, 8));
            k1 *= c1; k1 = BitOperations.RotateLeft(k1, 31); k1 *= c2; h1 ^= k1;
            h1 = BitOperations.RotateLeft(h1, 27); h1 += h2; h1 = h1 * 5 + 0x52dce729;
            k2 *= c2; k2 = BitOperations.RotateLeft(k2, 33); k2 *= c1; h2 ^= k2;
            h2 = BitOperations.RotateLeft(h2, 31); h2 += h1; h2 = h2 * 5 + 0x38495ab5;
        }
        var t = d[(nb * 16)..];
        ulong t1 = 0, t2 = 0;
        for (int i = t.Length - 1; i >= 8; i--) t2 = (t2 << 8) | t[i];
        for (int i = Math.Min(t.Length, 8) - 1; i >= 0; i--) t1 = (t1 << 8) | t[i];
        if (t.Length > 8) { t2 *= c2; t2 = BitOperations.RotateLeft(t2, 33); t2 *= c1; h2 ^= t2; }
        if (t.Length > 0) { t1 *= c1; t1 = BitOperations.RotateLeft(t1, 31); t1 *= c2; h1 ^= t1; }
        ulong len = (byte)d.Length;
        h1 ^= len; h2 ^= len;
        h1 += h2; h2 += h1;
        h1 = Fmix(h1); h2 = Fmix(h2);
        h1 += h2;
        return h1;
    }

    static ulong Fmix(ulong k)
    {
        k ^= k >> 33; k *= 0xff51afd7ed558ccd; k ^= k >> 33; k *= 0xc4ceb9fe1a85ec53; k ^= k >> 33;
        return k;
    }

    // Jenkins one-at-a-time, case kept: the parser's structure, member and enum names (PSO schemas).
    public static uint JoaatExact(string s)
    {
        uint h = 0;
        foreach (char ch in s) { h += (byte)ch; h += h << 10; h ^= h >> 6; }
        h += h << 3; h ^= h >> 11; h += h << 15;
        return h;
    }

    public static uint Joaat(string s)
    {
        uint h = 0;
        foreach (char ch in s.Replace('\\', '/').ToLowerInvariant())
        {
            h += (byte)ch; h += h << 10; h ^= h >> 6;
        }
        h += h << 3; h ^= h >> 11; h += h << 15;
        return h;
    }
}

// hash -> path dictionary. Each name keeps the source it was found in; a name is shown only on a 64-bit match.
public sealed class NameDictionary
{
    // concurrent: lookups take no lock (find in files reads it from every worker); writers still take _lock
    readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, (string path, string source, bool stripped)> _map = new();
    readonly object _lock = new();
    public int Count => _map.Count;

    // Adds the path with its extension and, for resources and nested archives, without it.
    public int Add(string path, string source)
    {
        path = path.Trim().Replace('\\', '/').TrimStart('/');
        if (path.Length == 0 || path.Length > 255) return 0;
        int added = 0;
        lock (_lock)
        {
            added += AddOne(path, path, source, false);
            int dot = path.LastIndexOf('.'), slash = path.LastIndexOf('/');
            if (dot > slash + 1) added += AddOne(path[..dot], path, source, true);
        }
        return added;
    }

    int AddOne(string hashed, string original, string src, bool stripped)
    {
        ulong h = Hashes.Name(hashed);
        if (_map.TryGetValue(h, out var old) && !(old.stripped && !stripped)) return 0;
        _map[h] = (stripped ? hashed.ToLowerInvariant() : original.ToLowerInvariant(), src, stripped);
        return 1;
    }

    // path = the string that hashed to h (without extension when stripped).
    public bool TryGet(ulong h, out string path, out string source, out bool stripped)
    {
        if (_map.TryGetValue(h, out var v)) { path = v.path; source = v.source; stripped = v.stripped; return true; }
        path = source = ""; stripped = false; return false;
    }

    // PSO member, structure and enum names: joaat hashes of the parser names ("parser name" lines of names.txt).
    readonly System.Collections.Concurrent.ConcurrentDictionary<uint, string> _joaat = new();
    public string? Joaat(uint h) => _joaat.TryGetValue(h, out var n) ? n : null;
    public int JoaatCount => _joaat.Count;
    public string? PathOf(ulong h) => TryGet(h, out var p, out _, out _) ? p : null;

    public bool Contains(ulong h) => _map.ContainsKey(h);

    // names.txt: "path<TAB>source" per line (no hashes or keys).
    public void Load(string file) => Load(File.ReadLines(file));

    // The list built into the exe (names.txt in the source folder, gzipped at build time).
    public void LoadBuiltIn()
    {
        using var s = typeof(NameDictionary).Assembly.GetManifestResourceStream("names.txt.gz");
        if (s == null) return;
        using var r = new StreamReader(new System.IO.Compression.GZipStream(s, System.IO.Compression.CompressionMode.Decompress));
        Load(Lines(r));
        static IEnumerable<string> Lines(StreamReader r) { string? l; while ((l = r.ReadLine()) != null) yield return l; }
    }

    void Load(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            int tab = line.IndexOf('\t');
            if (tab > 0 && line.AsSpan(tab + 1).StartsWith("parser name")) { lock (_lock) _joaat.TryAdd(Hashes.JoaatExact(line[..tab]), line[..tab]); continue; }
            if (tab < 0) Add(line, "names.txt");
            else Add(line[..tab], string.Intern(line[(tab + 1)..]));   // a few sources for a million names
        }
    }

    public void Save(string file)
    {
        lock (_lock)
        {
            var lines = _map.Values.Where(v => !v.stripped).GroupBy(v => v.path).Select(g => g.First())
                .OrderBy(v => v.path, StringComparer.Ordinal).Select(v => v.path + "\t" + v.source);
            var parser = _joaat.Values.OrderBy(v => v, StringComparer.Ordinal).Select(v => v + "\tparser name (eboot and XML strings, joaat)");
            File.WriteAllLines(file, new[] { "# Vice Viewer VI name list: path<TAB>where the path string was found",
                "# Most names: GTA6-StringsDatabase by OpenVI-CE  https://github.com/OpenVI-CE-Team/GTA6-StringsDatabase",
                "# (c) 2026 OpenVI-CE. All rights reserved. Credit OpenVI-CE when using this data. Do not remove this notice." }.Concat(lines).Concat(parser));
        }
    }
}

public static class EntryNaming
{
    // Path of an entry inside its archive, and how the name is known. Unnamed entries go into "(unnamed)".
    public static (string path, string how, bool named) Resolve(Entry e, NameDictionary names)
    {
        Formats.Probe(e);   // unnamed plain files get their magic's extension
        bool nested = e.ResType == 0 || e.Magic == "RPF9";
        string ext = e.ResType >= 0 ? Formats.ResourceFileExt(e.ResType) : nested ? "rpf" : Formats.MagicExt(e.Magic);
        if (e.NameHash is ulong h && names.TryGet(h, out var p, out var src, out bool stripped))
        {
            if (stripped || (nested && !p.EndsWith(".rpf"))) p += "." + ext;
            return (p, "64-bit hash match, string from " + src, true);
        }
        string id = e.NameHash is ulong hh ? $"0x{hh:x16}" : $"#{e.Index}";
        string how = e.NameHash != null ? "unconfirmed: no known string has this name hash" : "unconfirmed: the entry has no name hash";
        return ("(unnamed)/" + id + (e.Magic == null && e.ResType < 0 ? "" : "." + ext), how, false);
    }
}
