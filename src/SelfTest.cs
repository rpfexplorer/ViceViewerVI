using System.Diagnostics;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// --selftest: every root archive file opens and lists entry_count entries; a sample of its entries (and of its
// first nested archives) decrypts and inflates to exactly the TOC size; known paths hash to their entries.
public static class SelfTest
{
    // Paths whose 64-bit hash must name an entry of the archive (the engine notes 5.2.6).
    static readonly (string archive, string path)[] KnownNames =
    {
        ("shaders.rpf", "shaders/v2/fxdb/sga_ps5_final.fxdb"),
        ("common.rpf", "data/version.txt"),
        ("common.rpf", "data/control/prompts.meta"),
        ("data.rpf", "data/events"),
    };

    public static int Run(string dump, string ebootPath, int sample)
    {
        var crypto = new CryptoContext(new Eboot(ebootPath));
        var names = new NameDictionary();
        names.LoadBuiltIn();
        string r = RunInto(crypto, dump, names, sample, new ConsoleSink(), CancellationToken.None);
        Console.WriteLine(r);
        return r.StartsWith("PASS") ? 0 : 1;
    }

    public static string RunInto(CryptoContext crypto, string dump, NameDictionary names, int sample, IProgressSink p, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int fails = 0, archives = 0, decoded = 0, nestedOpened = 0;
        void Check(bool ok, string what) { if (!ok) fails++; p.Log((ok ? "pass  " : "FAIL  ") + what); }
        p.Log($"eboot: {crypto.Eboot.Keys.Count} key-table blobs, white-box tables loaded");
        // extract paths come from archive names: none may climb out of the target folder or name a drive
        string safe = Extractor.Safe("../a/..\\b:c/./d/..");
        Check(!safe.Split('\\').Any(s => s is ".." or "." or "") && !safe.Contains(':') && !Path.IsPathRooted(safe), $"extract path '{safe}' stays inside the target folder");
        var roots = Walk.RootArchives(dump).ToList();
        Check(roots.Count > 0, $"{roots.Count} archive files in {dump}");
        foreach (var path in roots)
        {
            ct.ThrowIfCancellationRequested();
            string rel = Walk.Rel(dump, path);
            p.Report((double)archives / roots.Count, rel);
            archives++;
            var a = new Archive(crypto, new FileSource(path), rel);
            if (a.Problem != null) { Check(false, $"{rel}: {a.Problem}"); continue; }
            int ok = Sample(a, sample, out string bad);
            decoded += ok;
            string line = $"{rel}: {a.Entries.Count}/{a.EntryCount} entries, {ok} sample entries decode to their TOC size";
            int nn = 0;
            foreach (var e in a.Entries.Where(Walk.IsNested).Take(3))
            {
                var n = a.OpenNested(e, rel + "/" + e.Index);
                if (n.Problem != null) { bad += $" nested #{e.Index}: {n.Problem};"; continue; }
                if (n.Entries.Count != n.EntryCount) bad += $" nested #{e.Index} lists {n.Entries.Count}/{n.EntryCount};";
                decoded += Sample(n, 3, out string b2); bad += b2; nn++;
            }
            nestedOpened += nn;
            if (nn > 0) line += $", {nn} nested archives open";
            Check(a.Entries.Count == a.EntryCount && bad.Length == 0, line + (bad.Length > 0 ? " |" + bad : ""));
        }
        foreach (var (arch, name) in KnownNames)
        {
            string f = Path.Combine(dump, arch);
            if (!File.Exists(f)) continue;
            var a = new Archive(crypto, new FileSource(f), arch);
            ulong h = Hashes.Name(name);
            int dot = name.LastIndexOf('.');
            ulong h2 = dot > 0 ? Hashes.Name(name[..dot]) : h;
            Check(a.Entries.Any(e => e.NameHash == h || e.NameHash == h2), $"name hash of '{name}' (0x{h:x16}) names an entry of {arch}");
        }
        // documents: the first PSO files of data.rpf (both layouts) and an RBF0 file decode into a tree
        string dataRpf = Path.Combine(dump, "data.rpf");
        if (File.Exists(dataRpf))
        {
            var a = new Archive(crypto, new FileSource(dataRpf), "data.rpf");
            var plain = a.Entries.Where(e => e.ResType < 0 && !Walk.IsNested(e) && e.Size is > 0 and < (1 << 20)).ToList();
            foreach (var e in plain) Formats.Probe(e);
            var psos = plain.Where(e => e.Magic == "PSIN").Take(40).ToList();
            int psoOk = 0, layouts = 0; var seen = new HashSet<string>(); string err = "";
            foreach (var e in psos)
            {
                try
                {
                    var root = Pso.Parse(a.ReadDecoded(e), names.Joaat, names.PathOf);
                    if (root.Children.Count > 0 || root.Value != null) psoOk++;
                    if (seen.Add(root.Attributes[0].value)) layouts++;
                }
                catch (Exception ex) { err += $" #{e.Index}: {ex.Message};"; }
            }
            Check(psos.Count > 0 && psoOk == psos.Count, $"PSO: {psoOk}/{psos.Count} data.rpf files decode ({layouts} layouts seen){err}");
            var rbf = plain.FirstOrDefault(e => e.Magic == "RBF0");
            string rbfMsg = "no RBF0 file";
            bool rbfOk = false;
            if (rbf != null) try { rbfOk = Rbf.Parse(a.ReadDecoded(rbf)).Children.Count > 0; rbfMsg = $"RBF0: data.rpf #{rbf.Index} decodes"; } catch (Exception ex) { rbfMsg = "RBF0: " + ex.Message; }
            Check(rbfOk, rbfMsg);
        }
        // shaders: the init fxdb parses, and a program's XXH3 key matches its known value
        string shadersRpf = Path.Combine(dump, "shaders.rpf");
        if (File.Exists(shadersRpf))
        {
            string msg; bool ok = false;
            try
            {
                var a = new Archive(crypto, new FileSource(shadersRpf), "shaders.rpf");
                ulong h = Hashes.Name("shaders/v2/fxdb/sga_ps5_final_init.fxdb");
                var e = a.Entries.First(x => x.NameHash == h);
                var fx = Fxdb.Parse(a.ReadDecoded(e));
                int n = fx.Programs.Sum(l => l.Count);
                var pr = fx.Programs[1].FirstOrDefault(x => x.Name == "FSColorInnerShadow_15764a3f_Wrapped");
                ok = n == 941 && fx.Effects.Count > 0 && pr?.Hash == 0x0094ce769c43f374;
                msg = $"fxdb: sga_ps5_final_init has {n} programs, {fx.Effects.Count} effects; FSColorInnerShadow key 0x{pr?.Hash ?? 0:x16}";
            }
            catch (Exception ex) { msg = "fxdb: " + ex.Message; }
            Check(ok, msg);
        }
        // textures: breakableglass's dictionary parses, and cracktempered (BC7, tiled) decodes to the pixels checked by eye
        string texturesRpf = Path.Combine(dump, "textures_concat.rpf");   // textures.rpf's second file
        if (File.Exists(texturesRpf))
        {
            string msg; bool ok = false;
            try
            {
                var a = new Archive(crypto, new FileSource(texturesRpf), "textures_concat.rpf");
                var ne = a.Entries.First(x => Walk.IsNested(x) && EntryNaming.Resolve(x, names).path.StartsWith("textures/breakableglass."));
                var n = a.OpenNested(ne, "textures.rpf/textures/breakableglass.rpf");
                var e = n.Entries.First(x => TextureDict.IsTd(x) && EntryNaming.Resolve(x, names).path.StartsWith("breakableglass."));
                var d = n.ReadDecoded(e);
                var texs = TextureDict.Parse(d, e.VirtSize);
                var t = texs.First(x => x.Name == "cracktempered");
                var rgba = TextureDict.Decode(d, t, 0, 0, out int w, out int hh);
                var tail = TextureDict.Decode(d, t, t.Levels - 1, 0, out int tw, out _);
                string sum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgba))[..16];
                ok = texs.Count == 7 && w == 1024 && hh == 1024 && tw == 4 && sum == "DB477AC73B5DDDE6";
                msg = $"texture: breakableglass.#td has {texs.Count} textures; cracktempered {Bcn.Name(t.Dxgi)} {w}x{hh}, {t.Levels} levels, level 0 sha256 {sum}";
            }
            catch (Exception ex) { msg = "texture: " + ex.Message; }
            Check(ok, msg);
        }
        // find in files: searching common.rpf/data finds a key of tune/collisionscannertuning.meta once, on the line
        // the text viewer shows it on
        string commonRpf = Path.Combine(dump, "common.rpf");
        if (File.Exists(commonRpf))
        {
            string msg; bool ok = false;
            try
            {
                const string key = "RAGDOLL_DAMAGE_VEHICLE_MASS_HEAVY", file = "data/tune/collisionscannertuning.meta";
                var ctx = new ExplorerContext(crypto, names, dump);
                Node n = new DiskFolderNode(ctx, dump, null);
                foreach (var part in new[] { "common.rpf", "data" })
                {
                    n.EnsureLoadedAsync().GetAwaiter().GetResult();
                    n = n.Child(part) ?? throw new InvalidOperationException($"not found: {part}");
                }
                n.EnsureLoadedAsync().GetAwaiter().GetResult();
                var st = new FindStats();
                var hits = new System.Collections.Concurrent.ConcurrentQueue<FindHit>();
                FindInFiles.Run(ctx, n, FindInFiles.Build(key, false, true, false), st, hits.Enqueue, ct);
                var a = new Archive(crypto, new FileSource(commonRpf), "common.rpf");
                var e = a.Entries.First(x => x.NameHash == Hashes.Name(file));
                var lines = TextView.Split(Viewers.Decode(a.ReadDecoded(e)));
                var h = hits.FirstOrDefault();
                ok = hits.Count == 1 && h!.Address == "common.rpf/" + file && h.Line >= 1 && h.Line <= lines.Count && lines[h.Line - 1].Text.Contains(key);
                msg = $"find in files: '{key}' in common.rpf/data: {hits.Count} hit(s), {h?.Address}:{h?.Line} ({st.Done} files, {st.Clock.Elapsed.TotalSeconds:F1} s)";
            }
            catch (Exception ex) { msg = "find in files: " + ex.Message; }
            Check(ok, msg);
        }
        string verdict = fails == 0 ? "PASS" : $"FAIL ({fails} checks failed)";
        return $"{verdict}: {archives} archive files, {nestedOpened} nested archives, {decoded} entries decoded, {sw.Elapsed.TotalSeconds:F0} s";
    }

    // Decodes the smallest compressed or encrypted entries and a few stored ones; each must give exactly the TOC
    // size (the inflated stream must also end there).
    static int Sample(Archive a, int n, out string bad)
    {
        bad = "";
        var pick = a.Entries.Where(e => e.Codec != 0 || e.Enc != null).OrderBy(e => e.OnDisk).Take(n)
            .Concat(a.Entries.Where(e => e.Codec == 0 && e.Enc == null && e.Size > 0).OrderBy(e => e.Size).Take(Math.Max(1, n / 8))).ToList();
        int ok = 0;
        var buf = new byte[1 << 16];
        foreach (var e in pick)
        {
            try
            {
                long got = 0; int r;
                using (var s = a.OpenDecoded(e, false))
                    while ((r = s.Read(buf, 0, buf.Length)) > 0) { got += r; if (got > e.Size + (1 << 20)) break; }
                // stored entries are read for exactly Size bytes; deflate must end on its own at Size
                if (got == e.Size) ok++;
                else bad += $" #{e.Index}: {got} bytes, TOC says {e.Size};";
            }
            catch (Exception ex) { bad += $" #{e.Index}: {ex.Message};"; }
        }
        return ok;
    }
}
