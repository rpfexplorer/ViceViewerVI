using System.Collections.Concurrent;
using System.Diagnostics;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// Command-line modes. --selftest is the check of record.
public static class Cli
{
    public static int Run(string[] args)
    {
        string Arg(string name, string def)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        var settings = Settings.Load();
        string dump = Arg("--dump", settings.DumpFolder ?? "");
        if (dump.Length == 0) { Console.Error.WriteLine("no game folder: open one in the app first, or pass --dump <folder>"); return 1; }
        string eboot = Arg("--eboot", settings.EbootPath(dump));
        switch (args[0])
        {
            case "--selftest": return SelfTest.Run(dump, eboot, int.Parse(Arg("--sample", "40")));
            case "--list": return List(dump, eboot, Arg("--archive", "shaders.rpf"));
            case "--td":
            {
                // --td <address of a #td> --out <folder> [--mips]: lists the textures and saves each as PNG
                var ctx = Context(eboot, dump);
                // or --td <archive chain, as --list takes it> --index <entry>, for unnamed dictionaries
                Entry ent = args.Contains("--index")
                    ? OpenChain(ctx.Crypto, dump, Arg("--td", "")).Entries[int.Parse(Arg("--index", "0"))]
                    : ((EntryNode)Resolve(ctx, Arg("--td", ""))).Entry;
                var data = ent.Archive.ReadDecoded(ent);
                string outDir = Arg("--out", "td"); Directory.CreateDirectory(outDir);
                Console.WriteLine($"virt 0x{ent.VirtSize:x}, {data.Length:N0} bytes");
                foreach (var t in TextureDict.Parse(data, ent.VirtSize))
                {
                    Console.WriteLine($"{t.Name}	{t.Width}x{t.Height} {t.DimensionText}	{Bcn.Name(t.Dxgi)}	levels {t.Levels}	tile {t.TileMode}	data 0x{t.DataOffset:x} size 0x{t.DataSize:x}");
                    for (int l = 0; l < (args.Contains("--mips") ? t.Levels : 1); l++)
                        try { TexturePng.Save(TextureDict.Decode(data, t, l, 0, out int w, out int h), w, h, Path.Combine(outDir, $"{t.Name}_{l}.png")); }
                        catch (Exception ex) { Console.WriteLine("  " + ex.Message); }
                }
                return 0;
            }
            case "--find":
            {
                // --find <text> [--scope <address>] [--case] [--word] [--regex]: find in files, prints the time and the first hits
                var ctx = Context(eboot, dump);
                var n = Resolve(ctx, Arg("--scope", ""));
                var st = new FindStats();
                var hits = new ConcurrentQueue<FindHit>();
                FindInFiles.Run(ctx, n, FindInFiles.Build(Arg("--find", ""), args.Contains("--case"), args.Contains("--word"), args.Contains("--regex")), st, hits.Enqueue, CancellationToken.None);
                Console.WriteLine($"{st.Clock.Elapsed.TotalSeconds:F1} s: {st.Done:N0} of {st.Total:N0} files searched, {st.Bytes / 1e6:N0} MB, {st.Matches:N0} matches, {st.Skipped:N0} skipped by type, {st.Failed} failed; listing {st.ListSeconds:F1} s; worker s: " + string.Join(", ", st.Ticks.Select(kv => $"{kv.Key} {kv.Value / (double)Stopwatch.Frequency:F1}")));
                foreach (var h in hits.OrderBy(h => h.Address, StringComparer.Ordinal).ThenBy(h => h.Line).Take(int.Parse(Arg("--show", "10"))))
                    Console.WriteLine($"{h.Address}:{h.Line}  {h.Where}  {h.Snippet}");
                foreach (var err in st.Errors) Console.WriteLine("failed: " + err);
                return 0;
            }
            case "--extract":
            {
                // the app's extraction path: --extract --address <address> --out <folder> [--raw]
                var ctx = Context(eboot, dump);
                var n = Resolve(ctx, Arg("--address", ""));
                Console.WriteLine(Extractor.Run(ctx, new List<Node> { n }, Arg("--out", "out"), args.Contains("--raw"), new ConsoleSink(), CancellationToken.None));
                return 0;
            }
            case "--census": return Census(dump, eboot, Arg("--out", ""));
            case "--harvest": return NameHarvest.Run(dump, eboot, Arg("--out", "names.txt"), args);
            case "--coverage": return Coverage(dump, eboot, Arg("--names", ""), Arg("--out", ""));
            case "--export-records": return RecordExport.Run(dump, eboot, args);
            default:
                Console.WriteLine("ViceViewerVI [--selftest [--sample N]] [--list --archive <rel path>] [--census] [--coverage]\n" +
                                  "            [--find <text> [--scope <address>]] [--extract --address <address> --out <folder> [--raw]]\n" +
                                  "            [--td <address> --out <folder>] [--harvest] [--export-records --out <folder> [--json]]\n" +
                                  "            [--dump <folder>] [--eboot <file>]");
                return 1;
        }
    }

    static ExplorerContext Context(string eboot, string dump)
    {
        var names = new NameDictionary();
        names.LoadBuiltIn();
        return new ExplorerContext(new CryptoContext(new Eboot(eboot)), names, dump);
    }

    // An address as the app's address bar takes it: the names from the game folder down, joined by '/'.
    static Node Resolve(ExplorerContext ctx, string address)
    {
        Node n = new DiskFolderNode(ctx, ctx.DumpFolder, null);
        foreach (var part in address.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            n.EnsureLoadedAsync().GetAwaiter().GetResult();
            n = n.Child(part) ?? throw new InvalidOperationException($"not found: {part}" + (n.LoadProblem is { } p ? $" (problem: {p})" : ""));
        }
        n.EnsureLoadedAsync().GetAwaiter().GetResult();
        return n;
    }

    // chain = root path then nested entry indexes: levels_concat.rpf/0/3
    public static Archive OpenChain(CryptoContext crypto, string dump, string chain)
    {
        var parts = chain.Split('/');
        int i = Array.FindIndex(parts, p => p.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase));
        var a = new Archive(crypto, new FileSource(Path.Combine(dump, string.Join('/', parts[..(i + 1)]))), string.Join('/', parts[..(i + 1)]));
        foreach (var idx in parts[(i + 1)..]) a = a.OpenNested(a.Entries[int.Parse(idx)], a.DisplayName + "/" + idx);
        return a;
    }

    // Opens every archive and every nested archive at any depth; counts entries, nested archives and problems.
    static int Census(string dump, string ebootPath, string outFile)
    {
        var crypto = new CryptoContext(new Eboot(ebootPath));
        var sw = Stopwatch.StartNew();
        long archives = 0, entries = 0, problems = 0;
        var probs = new List<string>();
        var perRoot = new List<string>();
        foreach (var path in Walk.RootArchives(dump))
        {
            string rel = Walk.Rel(dump, path);
            long ra = 0, re = 0, rp = 0;
            foreach (var a in Walk.All(crypto, path, rel, err => { rp++; probs.Add(err); }))
            {
                ra++;
                if (a.Problem != null) { rp++; probs.Add(a.DisplayName + ": " + a.Problem); continue; }
                if (a.Entries.Count != a.EntryCount) { rp++; probs.Add($"{a.DisplayName}: file list incomplete, {a.Entries.Count} of {a.EntryCount} entries"); }
                re += a.Entries.Count;
            }
            archives += ra; entries += re; problems += rp;
            perRoot.Add($"{rel}	{ra}	{re}	{rp}");
            Console.WriteLine($"{rel}: archives {ra}, entries {re}, problems {rp} ({sw.Elapsed.TotalSeconds:F0} s)");
        }
        Console.WriteLine($"total: archives {archives}, entries {entries}, problems {problems}");
        foreach (var p in probs.Take(40)) Console.WriteLine("  " + p);
        if (outFile != "") File.WriteAllLines(outFile, perRoot.Concat(probs.Select(p => "#problem	" + p)));
        return problems == 0 ? 0 : 1;
    }

    static int List(string dump, string ebootPath, string rel)
    {
        var crypto = new CryptoContext(new Eboot(ebootPath));
        var a = OpenChain(crypto, dump, rel);
        Console.WriteLine($"{rel}: entry_count={a.EntryCount} parsed={a.Entries.Count} root_records={a.RootRecords} {a.Problem}");
        foreach (var e in a.Entries)
            Console.WriteLine($"  {e.Index,5} off=0x{e.Offset:x} od=0x{e.OnDisk:x} size=0x{e.Size:x} codec={e.Codec} res={e.ResType} enc={(e.Enc != null ? $"0x{e.Enc.KeyId:x}" : "-")} name={(e.NameHash is ulong n ? n.ToString("x16") : "-")}");
        if (a.Problem != null || a.Entries.Count != a.EntryCount)
        {
            Console.WriteLine($"FILE LIST INCOMPLETE: {a.Entries.Count} of {a.EntryCount} entries listed" + (a.Problem != null ? $": {a.Problem}" : ""));
            return 3;
        }
        Console.WriteLine($"file list complete: {a.Entries.Count} of {a.EntryCount} entries");
        return 0;
    }

    static int Coverage(string dump, string ebootPath, string namesFile, string outFile)
    {
        var crypto = new CryptoContext(new Eboot(ebootPath));
        var names = new NameDictionary();
        if (File.Exists(namesFile)) names.Load(namesFile); else names.LoadBuiltIn();
        var lines = new List<string> { "| Archive | Entries | Named | Nested archives | Entries inside nested | Named inside |", "|---|---|---|---|---|---|" };
        long tE = 0, tN = 0, tNE = 0, tNN = 0;
        int Named(Archive a) => a.Entries.Count(e => e.NameHash is ulong h && names.Contains(h));
        foreach (var path in Walk.RootArchives(dump))
        {
            string rel = Walk.Rel(dump, path);
            int entries = 0, named = 0, nested = 0;
            long ne = 0, nn = 0;
            foreach (var a in Walk.All(crypto, path, rel))
            {
                if (a.Parent == null) { entries = a.Entries.Count; named = Named(a); continue; }
                if (a.Problem != null) continue;
                nested++; ne += a.Entries.Count; nn += Named(a);
            }
            lines.Add($"| {rel} | {entries} | {named} | {nested} | {ne} | {nn} |");
            tE += entries; tN += named; tNE += ne; tNN += nn;
            Console.WriteLine(lines[^1]);
        }
        lines.Add($"| **total** | {tE} | {tN} | | {tNE} | {tNN} |");
        Console.WriteLine(lines[^1]);
        if (outFile != "") File.WriteAllLines(outFile, lines);
        return 0;
    }
}
