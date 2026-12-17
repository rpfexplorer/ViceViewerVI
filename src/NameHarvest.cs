using System.Diagnostics;
using System.Text;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// --harvest: builds names.txt. Collects path-like strings from the eboot, from extra binaries (--extra <file>,
// e.g. the Xbox build's exe) and from the decoded text-like entries of the dump; keeps only strings whose hash
// matches an entry name. Each kept name records the source of the string.
public static class NameHarvest
{
    public static int Run(string dump, string ebootPath, string outFile, string[] args)
    {
        var sw = Stopwatch.StartNew();
        var crypto = new CryptoContext(new Eboot(ebootPath));
        if (args.Contains("--textures")) return Textures(dump, crypto, outFile, sw);
        // 1. every entry's name hash
        var wanted = new HashSet<ulong>();
        var textEntries = new List<Entry>();
        var archivesByRoot = new List<string>();
        foreach (var path in Walk.RootArchives(dump))
        {
            string rel = Walk.Rel(dump, path);
            foreach (var a in Walk.All(crypto, path, rel))
            {
                if (a.Problem != null) continue;
                foreach (var e in a.Entries)
                {
                    if (e.NameHash is ulong h) wanted.Add(h);
                    // plain files that are not archives: candidates for string scanning
                    if (!e.IsDirectoryLike && e.Size is > 0 and <= 8 << 20 && e.Magic != "RPF9" && (e.ResType < 0 || NamingResources.Contains(e.ResType)))
                        textEntries.Add(e);
                }
            }
        }
        Console.WriteLine($"{wanted.Count} distinct name hashes, {textEntries.Count} plain files to scan ({sw.Elapsed.TotalSeconds:F0} s)");

        var names = new NameDictionary();
        // the names already in the list stay (855,930 of them came from list files that are not rerun): --fresh starts empty
        if (File.Exists(outFile) && !args.Contains("--fresh")) names.Load(outFile);
        int Feed(IEnumerable<string> strings, string source)
        {
            int n = 0;
            foreach (var s in strings)
                foreach (var c in Candidates(s))
                {
                    ulong h = Hashes.Name(c);
                    if (wanted.Contains(h) && !names.Contains(h)) n += names.Add(c, source);
                    int dot = c.LastIndexOf('.'), slash = c.LastIndexOf('/');
                    if (dot > slash + 1)
                    {
                        ulong h2 = Hashes.Name(c[..dot]);
                        if (wanted.Contains(h2) && !names.Contains(h2)) n += names.Add(c, source);
                    }
                }
            return n;
        }

        Console.WriteLine($"eboot.bin: {Feed(Strings(GameFs.ReadAll(ebootPath)), "eboot.bin strings")} names ({sw.Elapsed.TotalSeconds:F0} s)");
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--extra")
            {
                string f = args[i + 1];
                Console.WriteLine($"{Path.GetFileName(f)}: {Feed(StringsOfFile(f), "strings of " + Path.GetFileName(f))} names ({sw.Elapsed.TotalSeconds:F0} s)");
            }
            else if (args[i] == "--list-file")
            {
                // one path per line; --list-source names where the list came from
                string f = args[i + 1];
                int si = Array.IndexOf(args, "--list-source");
                string src = si >= 0 && si + 1 < args.Length ? args[si + 1] : "list " + Path.GetFileName(f);
                var lines = File.ReadLines(f).ToList();
                int unmatched = lines.Count(l => !Candidates(l).Any(c => wanted.Contains(Hashes.Name(c)) || (c.LastIndexOf('.') is int d && d > c.LastIndexOf('/') + 1 && wanted.Contains(Hashes.Name(c[..d])))));
                Console.WriteLine($"{Path.GetFileName(f)}: {Feed(lines, src)} new names; {lines.Count - unmatched} of {lines.Count} lines match an entry, {unmatched} match none");
            }

        // 2. decoded plain files (text, XML, meta, RBF0, PSO): their strings name other entries (--no-data skips them)
        int fromData = 0, scanned = 0;
        foreach (var g in textEntries.Where(_ => !args.Contains("--no-data")).GroupBy(e => e.Archive))
            foreach (var e in g)
            {
                byte[] b;
                try { b = e.Archive.ReadDecoded(e); } catch { continue; }
                scanned++;
                fromData += Feed(Strings(b), "decoded entries");
            }
        Console.WriteLine($"decoded entries: {scanned} scanned, {fromData} names ({sw.Elapsed.TotalSeconds:F0} s)");
        names.Save(outFile);
        Console.WriteLine($"{names.Count} hashes named, written to {outFile}");
        return 0;
    }

    // --harvest --textures: names for the textures of the packs (.ttpf). A pack lists each texture by the hash of its
    // name, the same hash as entry names; the names are strings in the models, texture dictionaries and materials.
    static readonly HashSet<int> TextureResources = new() { 2, 3, 4, 5, 11 };

    static int Textures(string dump, CryptoContext crypto, string outFile, Stopwatch sw)
    {
        var wanted = new HashSet<ulong>();
        foreach (var f in GameFs.Files(dump, "*.ttpf", recursive: true))
            foreach (var t in TexturePack.Read(f)) wanted.Add(t.Hash);
        var names = new NameDictionary();
        if (File.Exists(outFile)) names.Load(outFile);
        int before = wanted.Count(names.Contains);
        Console.WriteLine($"{wanted.Count:N0} pack textures, {before:N0} named already ({sw.Elapsed.TotalSeconds:F0} s)");
        var found = new System.Collections.Concurrent.ConcurrentDictionary<ulong, string>();
        long scanned = 0, failed = 0;
        Parallel.ForEach(Walk.RootArchives(dump), new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, path =>
        {
            foreach (var a in Walk.All(crypto, path, Walk.Rel(dump, path)))
            {
                if (a.Problem != null) continue;
                foreach (var e in a.Entries.Where(e => TextureResources.Contains(e.ResType)))
                {
                    byte[] b;
                    try { b = a.ReadDecoded(e); } catch { Interlocked.Increment(ref failed); continue; }
                    Interlocked.Increment(ref scanned);
                    foreach (var str in Strings(b))
                        foreach (var c in Candidates(str))
                        {
                            int dot = c.LastIndexOf('.'), slash = c.LastIndexOf('/');
                            foreach (var n in dot > slash + 1 ? new[] { c, c[..dot] } : new[] { c })
                                if (Hashes.Name(n) is var h && wanted.Contains(h)) found.TryAdd(h, n);
                        }
                }
            }
        });
        int added = 0;
        foreach (var kv in found) if (!names.Contains(kv.Key)) added += names.Add(kv.Value, "texture names in models and dictionaries");
        names.Save(outFile);
        Console.WriteLine($"{scanned:N0} resources scanned ({failed:N0} not read), {found.Count:N0} pack textures named, {added:N0} new; " +
                          $"{wanted.Count(names.Contains):N0} of {wanted.Count:N0} named ({sw.Elapsed.TotalSeconds:F0} s); written to {outFile}");
        return 0;
    }

    // resource types whose data lists other entries by name: manifests, map data, archetypes, lod databases, kits
    static readonly HashSet<int> NamingResources = new() { 1, 73, 74, 76, 111, 113, 75, 69, 70 };

    static IEnumerable<string> StringsOfFile(string f)
    {
        using var s = GameFs.OpenRead(f);
        var buf = new byte[64 << 20];
        int n;
        var all = new List<string>();
        while ((n = s.Read(buf, 0, buf.Length)) > 0) all.AddRange(Strings(buf.AsSpan(0, n).ToArray()));
        return all;
    }

    static bool PathChar(byte c) => c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9'
        or (byte)'_' or (byte)'/' or (byte)'\\' or (byte)'.' or (byte)'-' or (byte)':' or (byte)' ' or (byte)'%' or (byte)'@' or (byte)'#' or (byte)'+' or (byte)'$';

    // ASCII runs of path characters (also the quoted values inside XML), 3..200 long; also UTF-16LE runs.
    public static List<string> Strings(byte[] b)
    {
        var res = new List<string>();
        int start = -1;
        for (int i = 0; i <= b.Length; i++)
        {
            bool ok = i < b.Length && PathChar(b[i]);
            if (ok) { if (start < 0) start = i; continue; }
            if (start >= 0 && i - start >= 3 && i - start <= 200) res.Add(Encoding.ASCII.GetString(b, start, i - start));
            start = -1;
        }
        // UTF-16LE
        start = -1;
        for (int i = 0; i + 1 <= b.Length; i += 2)
        {
            bool ok = i + 1 < b.Length && b[i + 1] == 0 && PathChar(b[i]);
            if (ok) { if (start < 0) start = i; continue; }
            if (start >= 0 && (i - start) / 2 >= 4 && (i - start) / 2 <= 200)
            {
                var sb = new StringBuilder();
                for (int k = start; k < i; k += 2) sb.Append((char)b[k]);
                res.Add(sb.ToString());
            }
            start = -1;
        }
        return res;
    }

    // Path forms tried for one string: as is, without a mount prefix, every path suffix, split at spaces.
    public static IEnumerable<string> Candidates(string s)
    {
        foreach (var part in s.Split(new[] { ' ', '"', '\'', ',', ';', '=', '<', '>' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = part.Replace('\\', '/').Trim('/', '.', ':').ToLowerInvariant();
            if (p.Length < 2) continue;
            int colon = p.IndexOf(":/");
            if (colon >= 0) { yield return p; p = p[(colon + 2)..].TrimStart('/'); }
            else if (p.IndexOf(':') >= 0) { p = p[(p.LastIndexOf(':') + 1)..]; }
            if (p.Length < 2) continue;
            yield return p;
            int sl = p.IndexOf('/');
            while (sl >= 0 && sl + 1 < p.Length) { yield return p[(sl + 1)..]; sl = p.IndexOf('/', sl + 1); }
        }
    }
}
