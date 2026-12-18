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
            case "--audio":
            {
                // --audio <archive chain> [--out <folder> --wavs n] [--max banks]: parses every ADAT bank inside (nested too),
                // counts layouts and problems, decodes the first n sounds to WAV
                var crypto = new CryptoContext(new Eboot(eboot));
                string chain = Arg("--audio", ""), outDir = Arg("--out", "");
                int wavs = int.Parse(Arg("--wavs", "0")), max = int.Parse(Arg("--max", "1000000"));
                var root = OpenChain(crypto, dump, chain);
                var stats = new SortedDictionary<string, int>(StringComparer.Ordinal);
                void Count(string k) => stats[k] = stats.GetValueOrDefault(k) + 1;
                int banks = 0, sounds = 0, written = 0;
                var sw = Stopwatch.StartNew();
                var stack = new Stack<Archive>(); stack.Push(root);
                while (stack.Count > 0 && banks < max)
                {
                    var a = stack.Pop();
                    foreach (var e in a.Entries)
                    {
                        if (banks >= max) break;
                        if (Walk.IsNested(e)) { try { stack.Push(a.OpenNested(e, a.DisplayName + "/" + e.Index)); } catch (Exception ex) { Count("nested failed: " + ex.Message); } continue; }
                        Formats.Probe(e);
                        if (e.Magic != "ADAT") continue;
                        banks++;
                        try
                        {
                            var d = a.ReadDecoded(e);
                            var bank = AdatBank.Parse(d);
                            Count($"flags 0x{bank.Flags:x4}" + (bank.BlockData >= 0 ? $" blocks, {bank.Sounds.Count} ch" : ""));
                            foreach (var s in bank.Sounds)
                            {
                                sounds++; Count($"codec {s.Codec} rate {s.SampleRate}");
                                if (written >= wavs) continue;
                                var pcm = bank.Decode(d, s, out int ch, out int bad);
                                Console.WriteLine($"{a.DisplayName}/{e.Index} {s.Name}: {ch} ch, {pcm.Length / ch / 48000.0:F2} s, format says {s.Samples / ch / 48000.0:F2} s, {bad} bad packets");
                                if (outDir != "") { Directory.CreateDirectory(outDir); File.WriteAllBytes(Path.Combine(outDir, $"{written:d3}_{e.Index}_{s.Name}.wav"), AdatBank.Wav(pcm, ch, 48000)); }
                                written++;
                            }
                        }
                        catch (Exception ex)
                        {
                            Count("problem: " + ex.Message);
                            if (outDir != "" && args.Contains("--keep-bad") && stats.Count(k => k.Key.StartsWith("problem")) <= 40)
                            { Directory.CreateDirectory(outDir); File.WriteAllBytes(Path.Combine(outDir, $"bad_{a.DisplayName.Replace('/', '_')}_{e.Index}.adat"), a.ReadDecoded(e)); }
                        }
                    }
                }
                Console.WriteLine($"{banks:N0} banks, {sounds:N0} sounds ({sw.Elapsed.TotalSeconds:F0} s)");
                foreach (var (k, v) in stats) Console.WriteLine($"  {v,8:N0}  {k}");
                return 0;
            }
            case "--res":
            {
                // --res <archive chain or "all"> [--type n --max k --out folder]: counts resources by type (entries and
                // bytes); with --type, writes the first k decoded resources of that type as <archive>_<index>.bin
                var crypto = new CryptoContext(new Eboot(eboot));
                string chain = Arg("--res", "all"), outDir = Arg("--out", "");
                int type = int.Parse(Arg("--type", "-1")), max = int.Parse(Arg("--max", "20")), written = 0;
                var count = new SortedDictionary<int, (long n, long bytes)>();
                IEnumerable<Archive> archives = chain == "all"
                    ? Walk.RootArchives(dump).SelectMany(p => Walk.All(crypto, p, Walk.Rel(dump, p), _ => { }))
                    : Walk.All(crypto, Path.Combine(dump, chain), chain, _ => { });
                if (chain != "all" && chain.Contains('/')) { var root = OpenChain(crypto, dump, chain); archives = new[] { root }; }
                foreach (var a in archives)
                {
                    if (a.Problem != null) continue;
                    foreach (var e in a.Entries.Where(e => e.ResType > 0))
                    {
                        var (n, b) = count.GetValueOrDefault(e.ResType);
                        count[e.ResType] = (n + 1, b + e.Size);
                        if (e.ResType != type || written >= max || outDir == "" || (args.Contains("--codec") && e.Codec != int.Parse(Arg("--codec", "0")))) continue;
                        Directory.CreateDirectory(outDir);
                        var d = a.ReadDecoded(e);
                        File.WriteAllBytes(Path.Combine(outDir, $"{a.DisplayName.Replace('/', '_')}_{e.Index}_v{e.VirtSize:x}.bin"), d);
                        written++;
                    }
                }
                foreach (var (t, (n, b)) in count) Console.WriteLine($"{t,4} {Formats.ResourceExt(t),-8} {n,10:N0} entries {b / 1048576.0,12:N1} MB");
                return 0;
            }
            case "--models":
            {
                // --models <archive chain or "all"> [--max n] [--each k] [--obj folder --objs k]: reads every model (dr, dd, ft) or the first k
                // of each archive, checks
                // that each geometry's positions lie in its drawable's box, counts problems; writes the first k as OBJ
                var crypto = new CryptoContext(new Eboot(eboot));
                var names = new NameDictionary(); names.LoadBuiltIn();
                string chain = Arg("--models", "all"), objDir = Arg("--obj", "");
                int max = int.Parse(Arg("--max", "1000000000")), objs = int.Parse(Arg("--objs", "0")), each = int.Parse(Arg("--each", "1000000000")), seen = 0, written = 0;
                IEnumerable<Archive> archives = chain == "all"
                    ? Walk.RootArchives(dump).SelectMany(p => Walk.All(crypto, p, Walk.Rel(dump, p), _ => { }))
                    : Walk.All(crypto, Path.Combine(dump, chain), chain, _ => { });
                var stats = new SortedDictionary<string, long>(StringComparer.Ordinal);
                void Count(string k, long n = 1) => stats[k] = stats.GetValueOrDefault(k) + n;
                var packs = PackIndex.For(dump, crypto);
                var sw = Stopwatch.StartNew();
                foreach (var a in archives)
                {
                    if (a.Problem != null) continue;
                    foreach (var e in a.Entries.Where(ModelReader.IsModel).Take(each))
                    {
                        if (seen++ >= max) break;
                        string kind = Formats.ResourceExt(e.ResType);
                        try
                        {
                            var list = ModelReader.Read(a.ReadDecoded(e), e.VirtSize, e.ResType, names.Joaat);
                            Count($"{kind} read"); Count($"{kind} drawables", list.Count);
                            foreach (var dr in list)
                            {
                                // --effect <hex>: the addresses of models that use this effect
                                if (args.Contains("--effect") && dr.Shaders.Any(sh => sh.Hash == Convert.ToUInt32(Arg("--effect", "0"), 16)))
                                    Console.WriteLine($"effect: {a.DisplayName}/{names.PathOf(e.NameHash ?? 0) ?? "#" + e.Index} {dr.Name}");
                                foreach (var p in dr.Problems) Count("problem: " + System.Text.RegularExpressions.Regex.Replace(p, @"\d+", "n"));
                                if (dr.FirstLod < 0) { Count($"{kind} drawable with no geometry"); continue; }
                                if (dr.Embedded.Count > 0) { Count("drawables with embedded textures"); Count("embedded textures", dr.Embedded.Count); }
                                for (int l = 0; l < 4; l++)
                                    foreach (var g in dr.Lods[l])
                                    {
                                        Count($"lod {l} geometries"); Count($"lod {l} triangles", g.Triangles.Length / 3); Count($"position format {g.PositionFormat}");
                                        if (g.Uvs == null) Count("geometries without UV0");
                                        if ((g.RenderMask & 1) == 0) Count("shadow proxy geometries (not drawn)");
                                        else if (g.Shader >= 0 && g.Shader < dr.Shaders.Count)
                                        {
                                            var vc = dr.Shaders[g.Shader].ColourMapFrom(packs, dr.Embedded);
                                            Count(vc.Embedded != null ? "view colour: embedded" : vc.Texture != 0 ? "view colour: pack" : dr.Shaders[g.Shader].Palette(packs) != 0 ? "view colour: tint palette" : "view colour: none");
                                            foreach (var t in dr.Shaders[g.Shader].Textures.Where(t => t.Param is 0x2c8d7182 or 0x19df25d7))
                                                Count($"tint param {t.Param:x8} " + (packs.TryGet(t.Texture, out _, out var tp) ? $"{tp.Info.Width}x{tp.Info.Height}" : "not in packs") + $" effect {dr.Shaders[g.Shader].Hash:x8}");
                                            // --decode: try the colour map of every 50th drawn geometry
                                            if (args.Contains("--decode") && vc.Texture != 0 && stats.GetValueOrDefault("view colour: pack") % 50 == 1 && packs.TryGet(vc.Texture, out var dpk, out var dpt))
                                            {
                                                try
                                                {
                                                    var px = TextureDict.Decode(TexturePack.ReadPixels(dpk, dpt), dpt.Info, 0, 0, out int dw, out int dh2);
                                                    long sum = 0; int sat = 0;
                                                    for (int q = 0; q < px.Length; q += 4 * 17) { int mx = Math.Max(px[q], Math.Max(px[q + 1], px[q + 2])), mn = Math.Min(px[q], Math.Min(px[q + 1], px[q + 2])); sum++; if (mx - mn > 24) sat++; }
                                                    Count("decode ok"); Count(sat * 10 < sum ? "decoded map: greyish (under 10 % coloured texels)" : "decoded map: coloured");
                                                    if (sat * 10 < sum) Count($"greyish map effect {dr.Shaders[g.Shader].Hash:x8} param {vc.Param:x8}");
                                                }
                                                catch (Exception ex) { Count("decode failed: " + System.Text.RegularExpressions.Regex.Replace(ex.Message, @"\d+", "n")); }
                                            }
                                        }
                                        ulong dh = g.Shader >= 0 && g.Shader < dr.Shaders.Count ? dr.Shaders[g.Shader].ColourMap(packs) : 0;
                                        if (dh != 0 && packs.Has(dh)) Count(packs.IsSrgb(dh) ? "colour map: sRGB" : $"colour map: linear, shader {dr.Shaders[g.Shader].Hash:x8}");
                                        if (dh != 0 && packs.TryGet(dh, out _, out var cpt))
                                        {
                                            var how = dr.Shaders[g.Shader].ColourMapFrom(packs);
                                            Count($"colour from {(how.Named ? "named" : "fallback")} {how.Param:x8} {(packs.IsSrgb(dh) ? "srgb" : "linear")} {Bcn.Name(cpt.Info.Dxgi)} {(cpt.Info.Width < 256 || cpt.Info.Height < 256 ? "small" : "large")} effect {dr.Shaders[g.Shader].Hash:x8}");
                                        }
                                        Count(g.Shader < 0 || g.Shader >= dr.Shaders.Count ? "colour map: no shader" : dh == 0 ? "colour map: none found" : packs.TryGet(dh, out _, out _) ? "colour map: in a pack" : "colour map: not in the packs");
                                        if (dh != 0 && !packs.TryGet(dh, out _, out _) && stats.GetValueOrDefault("colour map: not in the packs") <= 8) Console.WriteLine($"missing colour map {dh:x16} ({names.PathOf(dh) ?? "no name"}) in {dr.Name}");
                                        if (dh == 0 && g.Shader >= 0 && g.Shader < dr.Shaders.Count) Count($"no colour map: shader {dr.Shaders[g.Shader].Hash:x8}, {dr.Shaders[g.Shader].Textures.Count} textures");
                                        float tol = 0.01f + 1e-4f * Math.Max(Math.Abs(dr.BoxMax[0] - dr.BoxMin[0]), Math.Max(Math.Abs(dr.BoxMax[1] - dr.BoxMin[1]), Math.Abs(dr.BoxMax[2] - dr.BoxMin[2])));
                                        bool inside = true;
                                        for (int i = 0; i < g.Positions.Length && inside; i++)
                                            inside = g.Positions[i] >= dr.BoxMin[i % 3] - tol && g.Positions[i] <= dr.BoxMax[i % 3] + tol;
                                        Count(inside ? "geometries inside their box" : "geometries OUTSIDE their box");
                                        if (!inside) Count($"outside: axis {g.Axis} format {g.PositionFormat}");
                                        if (!inside && stats["geometries OUTSIDE their box"] <= 12)
                                        {
                                            var mn = new float[3]; var mx = new float[3];
                                            for (int k = 0; k < 3; k++) { mn[k] = float.MaxValue; mx[k] = float.MinValue; }
                                            for (int i = 0; i < g.Positions.Length; i++) { mn[i % 3] = Math.Min(mn[i % 3], g.Positions[i]); mx[i % 3] = Math.Max(mx[i % 3], g.Positions[i]); }
                                            Console.WriteLine($"outside: {a.DisplayName}/{e.Index} {dr.Name} lod {l} axis {g.Axis} fmt {g.PositionFormat}: geometry ({string.Join(" ", mn.Select(v => v.ToString("F2")))})..({string.Join(" ", mx.Select(v => v.ToString("F2")))}) box ({string.Join(" ", dr.BoxMin.Select(v => v.ToString("F2")))})..({string.Join(" ", dr.BoxMax.Select(v => v.ToString("F2")))})");
                                        }
                                    }
                                if (objDir != "" && written < objs && dr.Name.Contains(Arg("--objname", "")))
                                {
                                    Directory.CreateDirectory(objDir);
                                    string fn = string.Concat((dr.Name == "" ? $"{e.Index}" : dr.Name).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                                    File.WriteAllText(Path.Combine(objDir, $"{written:d3}_{kind}_{fn}.obj"), ModelReader.Obj(dr, dr.FirstLod));
                                    written++;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Count($"{kind} failed: " + System.Text.RegularExpressions.Regex.Replace(ex.Message, @"0x[0-9a-f]+|\d+", "n"));
                            if (stats.Count(k => k.Key.Contains("failed")) < 20) Console.WriteLine($"failed: {a.DisplayName}/{e.Index}: {ex.Message}");
                        }
                    }
                    if (seen >= max) break;
                }
                Console.WriteLine($"{seen:N0} model resources ({sw.Elapsed.TotalSeconds:F0} s)");
                foreach (var (k, v) in stats) Console.WriteLine($"  {v,14:N0}  {k}");
                return 0;
            }
            case "--ttpf-check":
            {
                // --ttpf-check <folder with .ttpf files, inside the game folder or .zar>: every texture's level 0 against where its data ends
                var all = new SortedDictionary<string, int>(StringComparer.Ordinal);
                foreach (var pack in GameFs.Files(Arg("--ttpf-check", ""), "*.ttpf", recursive: true))
                {
                    var texs = TexturePack.Read(pack);
                    using var f = GameFs.OpenRead(pack);
                    var c = new SortedDictionary<string, int>(StringComparer.Ordinal);
                    var bad = new List<string>();
                    foreach (var t in texs)
                    {
                        if (t.Info.Format == null) { c["no format"] = c.GetValueOrDefault("no format") + 1; continue; }
                        string k = TexturePack.Check(f, t, out long needP, out long endP) + (t.Info.Depth > 1 ? " (array)" : "");
                        c[k] = c.GetValueOrDefault(k) + 1; all[k] = all.GetValueOrDefault(k) + 1;
                        if (k.StartsWith("BAD")) bad.Add($"BAD	{Path.GetFileName(pack)}	#{t.Index}	{t.Info.Width}x{t.Info.Height}	{Bcn.Name(t.Info.Dxgi)}	depth {t.Info.Depth}	F {t.Field}	steps {t.Steps}	c21 0x{t.C21:x}	levels {t.Levels}	l0 {t.Level0 / 4096}	need {needP}	end {endP}	space {t.Space / 4096}");
                    }
                    Console.WriteLine($"{Path.GetFileName(pack)}: " + string.Join(", ", c.Select(kv => $"{kv.Key} {kv.Value}")));
                    bad.ForEach(Console.WriteLine);
                }
                Console.WriteLine("total: " + string.Join(", ", all.Select(kv => $"{kv.Key} {kv.Value}")));
                return 0;
            }
            case "--ttpf":
            {
                // --ttpf <pack file> --out <folder> [--from i] [--count n]: lists a texture pack and saves level 0 as PNG
                string pack = Arg("--ttpf", ""), outDir = Arg("--out", "ttpf"); Directory.CreateDirectory(outDir);
                var texs = TexturePack.Read(pack);
                int from = int.Parse(Arg("--from", "0")), count = int.Parse(Arg("--count", "20"));
                Console.WriteLine($"{texs.Count:N0} textures");
                var pick = Arg("--pick", "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
                foreach (var t in pick.Count > 0 ? texs.Where(t => pick.Contains(t.Index)) : texs.Skip(from).Take(count))
                {
                    var i = t.Info;
                    Console.WriteLine($"{t.Index}\t{t.Name}\t{i.Width}x{i.Height}\t{Bcn.Name(i.Dxgi)}\ttile {i.TileMode}\tdepth {i.Depth}\tlevels {t.Levels}\tsteps {t.Steps}\tc21 0x{t.C21:x}\tat 0x{t.Offset:x} level 0 +0x{t.Level0:x}\tspace 0x{t.Space:x}\tneeds 0x{TextureDict.StorageSize(i):x}");
                    if (args.Contains("--list-only")) continue;
                    try { var px = TexturePack.ReadPixels(pack, t); TexturePng.Save(TextureDict.Decode(px, i, 0, 0, out int w, out int h), w, h, Path.Combine(outDir, $"{t.Index:d5}_{t.Name}.png")); }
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
            case "--lookup":
            {
                // --lookup <hex hash,...>: 64-bit hashes through the name list, 32-bit ones through joaat of every name and its stem
                var names = new NameDictionary(); names.LoadBuiltIn();
                var hs = Arg("--lookup", "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => Convert.ToUInt64(x, 16)).ToList();
                var want = hs.Where(h => h <= uint.MaxValue).Select(h => (uint)h).ToHashSet();
                foreach (var h in hs.Where(h => h > uint.MaxValue)) Console.WriteLine($"{h:x16}: {names.PathOf(h) ?? "?"}");
                var src = new StreamReader(new System.IO.Compression.GZipStream(typeof(NameDictionary).Assembly.GetManifestResourceStream("names.txt.gz")!, System.IO.Compression.CompressionMode.Decompress));
                for (string? l; (l = src.ReadLine()) != null;)
                {
                    string path = l.Split('	')[0], file = path[(path.LastIndexOf('/') + 1)..], stem = file.Contains('.') ? file[..file.IndexOf('.')] : file;
                    foreach (var c in new[] { path, file, stem }.Distinct())
                        if (want.Contains(Hashes.Joaat(c))) Console.WriteLine($"{Hashes.Joaat(c):x8}: {c}");
                }
                return 0;
            }
            case "--find-tex":
            {
                // --find-tex <hex hash,...>: which texture packs hold these 64-bit texture hashes
                var hs = Arg("--find-tex", "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => Convert.ToUInt64(x, 16)).ToHashSet();
                var sw = Stopwatch.StartNew(); int packs = 0, texs = 0;
                foreach (var pack in GameFs.Files(Path.Combine(dump, "data", "ttdb"), "*.ttpf", recursive: true))
                {
                    var all = TexturePack.Read(pack); packs++; texs += all.Count;
                    foreach (var t in all.Where(t => hs.Contains(t.Hash)))
                        Console.WriteLine($"{t.Hash:x16}: {Path.GetFileName(pack)} #{t.Index} {t.Info.Width}x{t.Info.Height} {Bcn.Name(t.Info.Dxgi)} levels {t.Levels}");
                }
                Console.WriteLine($"{packs} packs, {texs:N0} textures, {sw.Elapsed.TotalSeconds:F1} s");
                return 0;
            }
            case "--find-td":
            {
                // --find-td <hex hash,...|all>: every texture dictionary (#td) whose textures' name hashes match; "all"
                // writes every #td texture with its dictionary and whether the packs also hold it
                var crypto = new CryptoContext(new Eboot(eboot));
                var names = new NameDictionary(); names.LoadBuiltIn();
                string q = Arg("--find-td", "all");
                var hs = q == "all" ? null : q.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => Convert.ToUInt64(x, 16)).ToHashSet();
                var packs = PackIndex.For(dump, crypto);
                var sw = Stopwatch.StartNew(); int dicts = 0, texs = 0;
                foreach (var a in Walk.RootArchives(dump).SelectMany(p => Walk.All(crypto, p, Walk.Rel(dump, p), _ => { })))
                {
                    if (a.Problem != null) continue;
                    foreach (var e in a.Entries.Where(TextureDict.IsTd))
                    {
                        List<TextureInfo> list;
                        try { list = TextureDict.Parse(a.ReadDecoded(e), e.VirtSize); } catch { continue; }
                        dicts++; texs += list.Count;
                        foreach (var t in list)
                        {
                            ulong h = Hashes.Name(t.Name);
                            if (hs == null || hs.Contains(h))
                                Console.WriteLine($"{h:x16}\t{t.Name}\t{t.Width}x{t.Height}\t{Bcn.Name(t.Dxgi)}\t{(packs.Has(h) ? "in a pack" : "td only")}\t{a.DisplayName}/{names.PathOf(e.NameHash ?? 0) ?? "#" + e.Index}");
                        }
                    }
                }
                Console.Error.WriteLine($"{dicts:N0} dictionaries, {texs:N0} textures, {sw.Elapsed.TotalSeconds:F0} s");
                return 0;
            }
            case "--render":
            {
                // --render <address of a #dr or #ft, or archive chain::entry name (levels_concat.rpf/1963::x.#ft)> --out
                // <file.png> [--size 1600x1200]: the model view as it opens, textures loaded
                var ctx = Context(eboot, dump);
                var ent = ModelEntry(ctx, dump, Arg("--render", ""));
                Drawable dr;
                if (ent.ResType == 113)   // a character's kit: one of its outfits put together (--outfit <hex id>, else the first full one)
                {
                    var kit = new PsoResource(ent.Archive.ReadDecoded(ent));
                    var outfits = Outfits.List(kit);
                    uint id = Arg("--outfit", "") is { Length: > 0 } o ? Convert.ToUInt32(o, 16) : outfits.First().Id;
                    var missing = new List<string>();
                    var parts = Outfits.Parts(kit, id, ctx, missing);
                    Console.WriteLine($"outfit {id:x8} of {outfits.Count}: {parts.Count} parts" + (missing.Count > 0 ? $", missing {string.Join(", ", missing)}" : ""));
                    foreach (var pd in parts)
                    {
                        var ps = pd.Lods[Math.Max(0, pd.FirstLod)].SelectMany(g => g.Positions).ToArray();
                        string box = ps.Length == 0 ? "-" : string.Join(" ", Enumerable.Range(0, 3).Select(k => $"{ps.Where((_, i) => i % 3 == k).Min():F2}..{ps.Where((_, i) => i % 3 == k).Max():F2}"));
                        Console.WriteLine($"  {pd.Shaders.FirstOrDefault()?.Part} lod {pd.FirstLod} bones {pd.Bones.Count} {box} colour map {pd.Shaders.FirstOrDefault()?.PartColour:x16}");
                    }
                    dr = Outfits.Join(parts, $"outfit {id:x8}");
                }
                else dr = ModelReader.Read(ent.Archive.ReadDecoded(ent), ent.VirtSize, ent.ResType, ctx.Names.Joaat)[0];
                Exception? err = null;
                var th = new Thread(() =>
                {
                    try
                    {
                        var size = Arg("--size", "1600x1200").Split('x');
                        var bmp = ModelView.Render(dr, ctx, int.Parse(size[0]), int.Parse(size[1]));
                        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                        using var f = File.Create(Arg("--out", "render.png"));
                        enc.Save(f);
                    }
                    catch (Exception ex) { err = ex; }
                });
                th.SetApartmentState(ApartmentState.STA); th.Start(); th.Join();
                Console.WriteLine(err == null ? $"{dr.Name}: {Arg("--out", "render.png")}" : "render: " + err);
                return err == null ? 0 : 1;
            }
            case "--vertex":
            {
                // --vertex <address | chain::entry>: per high-detail geometry its vertex channels, and for the 4-byte
                // channels the distinct values of each byte (for study)
                var ctx = Context(eboot, dump);
                var ent = ModelEntry(ctx, dump, Arg("--vertex", ""));
                var dr = ModelReader.Read(ent.Archive.ReadDecoded(ent), ent.VirtSize, ent.ResType, ctx.Names.Joaat)[0];
                foreach (var (g, gi) in dr.Lods[dr.FirstLod].Select((g, i) => (g, i)))
                {
                    int n = g.VertexCount;
                    var used = g.Channels.Select((c, slot) => (slot, fmt: (int)(c & 127), off: (int)(c >> 7))).Where(c => c.fmt != 0 || c.off != 0).OrderBy(c => c.off).ToList();
                    Console.WriteLine($"geometry {gi}: shader {g.Shader}, {n} vertices, {g.VertexData.Length} bytes: " + string.Join(" ", used.Select((c, k) => $"[{c.slot}] f{c.fmt}@{c.off}" + (k + 1 < used.Count ? $"/{(used[k + 1].off - c.off) / (double)n:F1}B" : ""))));
                    if (Arg("--out", "") is { Length: > 0 } rawDir)
                    {
                        Directory.CreateDirectory(rawDir);
                        File.WriteAllBytes(Path.Combine(rawDir, $"geo{gi}.bin"), g.VertexData);
                        File.WriteAllText(Path.Combine(rawDir, $"geo{gi}.txt"), $"{n} {g.Shader}\n" + string.Join("\n", used.Select(c => $"{c.slot} {c.fmt} {c.off}")));
                    }
                    foreach (var c in used.Where(c => c.fmt == 38))
                    {
                        if (c.off + 4L * n > g.VertexData.Length) continue;
                        for (int b = 0; b < 4; b++)
                        {
                            var hist = new SortedDictionary<int, int>();
                            for (int i = 0; i < n; i++) { int v = g.VertexData[c.off + 4 * i + b]; hist[v] = hist.GetValueOrDefault(v) + 1; }
                            Console.WriteLine($"   [{c.slot}] byte {b}: {hist.Count} values: " + string.Join(" ", hist.OrderByDescending(x => x.Value).Take(10).Select(x => $"{x.Key}x{x.Value}")));
                        }
                    }
                    if (gi >= 5) break;
                }
                return 0;
            }
            case "--tex-png":
            {
                // --tex-png <hex hash,...> --out <folder>: level 0 of these pack textures as PNG, as decoded (for study)
                var packs = PackIndex.For(dump);
                string outDir = Arg("--out", "out");
                Directory.CreateDirectory(outDir);
                foreach (var x in Arg("--tex-png", "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    ulong h = Convert.ToUInt64(x, 16);
                    if (!packs.TryGet(h, out var pack, out var t) || t.Info.Format == null) { Console.WriteLine($"{h:x16}: not in the packs"); continue; }
                    var rgba = TextureDict.Decode(TexturePack.ReadPixels(pack, t), t.Info, 0, 0, out int w, out int hh);
                    TexturePng.Save(rgba, w, hh, Path.Combine(outDir, $"{h:x16}.png"));
                    Console.WriteLine($"{h:x16}: {Path.GetFileName(pack)} {w}x{hh} {Bcn.Name(t.Info.Dxgi)}");
                }
                return 0;
            }
            case "--shaders":
            {
                // --shaders <address of a #dr or #ft>: each shader's textures (slot order) with their pack, format and size
                var ctx = Context(eboot, dump);
                var ent = ModelEntry(ctx, dump, Arg("--shaders", ""));
                var dr = ModelReader.Read(ent.Archive.ReadDecoded(ent), ent.VirtSize, ent.ResType)[0];
                var packs = PackIndex.For(dump, ctx.Crypto);
                var swE = Stopwatch.StartNew();
                var effects = EffectNames.For(ctx.Crypto, dump);
                Console.WriteLine($"{effects.Count} effect names ({swE.Elapsed.TotalSeconds:F1} s)");
                for (int i = 0; i < dr.Shaders.Count; i++)
                {
                    var sh = dr.Shaders[i];
                    int uses = dr.Lods[Math.Max(0, dr.FirstLod)].Count(g => g.Shader == i), uvs = dr.Lods[Math.Max(0, dr.FirstLod)].Count(g => g.Shader == i && g.Uvs != null);
                    Console.WriteLine($"shader {i}: effect {sh.Hash:x8} {effects.GetValueOrDefault(sh.Hash, "?")}, {uses} geometries ({uvs} with UVs), colour map {sh.ColourMap(packs):x16}, {sh.Values.Count} values" + (sh.DirtMap(packs) is var dm and not 0 ? $", dirt {dm:x16} amount {sh.DirtAmount} uv scale {sh.DirtUvScale} bias {sh.DirtUvBias}" : ""));
                    foreach (var g in dr.Lods[Math.Max(0, dr.FirstLod)].Where(g => g.Shader == i && g.Uvs != null).Take(2))
                        Console.WriteLine($"   uv u {g.Uvs!.Where((_, k) => k % 2 == 0).Min():F2}..{g.Uvs!.Where((_, k) => k % 2 == 0).Max():F2} v {g.Uvs!.Where((_, k) => k % 2 == 1).Min():F2}..{g.Uvs!.Where((_, k) => k % 2 == 1).Max():F2}, {g.VertexCount} vertices, channels {string.Join(" ", g.Channels.Select((c, k) => (c, k)).Where(x => x.c != 0).Select(x => $"{x.k}:{x.c & 0x7f}@{x.c >> 7}"))}" + (g.ChannelByte(12, 0) is { } l1 ? $", channel 12 byte 0 {l1.Min()}..{l1.Max()} mean {l1.Average(b => b):F0}" : "") + (g.Channel1Byte3() is { } c13 ? $", channel 1 byte 3 {c13.Min()}..{c13.Max()} mean {c13.Average(b => b):F0}" : ""));
                    foreach (var (vn, (vo, vb)) in sh.Values.OrderBy(v => v.Value.Offset))
                        Console.WriteLine($"   value {vn:x8} at 0x{vo:x2} ({vb} bytes): {string.Join(" ", Enumerable.Range(0, Math.Max(1, vb / 4)).Select(k => sh.Value(vn, k, float.NaN).ToString("G4", System.Globalization.CultureInfo.InvariantCulture)))}");
                    foreach (var (p, t) in sh.Textures)
                        Console.WriteLine($"   {p:x8} {t:x16} {(packs.TryGet(t, out var pk, out var pt) ? $"{Path.GetFileName(pk)} {pt.Info.Width}x{pt.Info.Height} {Bcn.Name(pt.Info.Dxgi)}" : "not in the packs")} {ctx.Names.PathOf(t)}");
                }
                return 0;
            }
            case "--res-at":
            {
                // --res-at <address> --out <folder>: writes one decoded resource as <name>_v<virtual size>.bin (for study)
                var ctx = Context(eboot, dump);
                var en = (EntryNode)Resolve(ctx, Arg("--res-at", ""));
                string outDir = Arg("--out", "out");
                Directory.CreateDirectory(outDir);
                string fn = Path.Combine(outDir, $"{string.Concat(en.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c))}_v{en.Entry.VirtSize:x}.bin");
                File.WriteAllBytes(fn, en.Entry.Archive.ReadDecoded(en.Entry));
                Console.WriteLine($"{fn}: type {en.Entry.ResType}, virtual 0x{en.Entry.VirtSize:x}");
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
    // a model's entry by address, or by "<archive chain>::<entry name>" for entries no folder path reaches
    static Entry ModelEntry(ExplorerContext ctx, string dump, string addr)
    {
        if (addr.Split("::") is not [var chain, var entName]) return ((EntryNode)Resolve(ctx, addr)).Entry;
        var arch = OpenChain(ctx.Crypto, dump, chain);
        ulong h1 = Hashes.Name(entName), h2 = Hashes.Name(entName.Contains('.') ? entName[..entName.LastIndexOf('.')] : entName);
        return arch.Entries.First(x => x.NameHash == h1 || x.NameHash == h2);
    }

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
        var a = new Archive(crypto, GameFs.Open(Path.Combine(dump, string.Join('/', parts[..(i + 1)]))), string.Join('/', parts[..(i + 1)]));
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
