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
            var a = new Archive(crypto, GameFs.Open(path), rel);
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
            if (!GameFs.FileExists(f)) continue;
            var a = new Archive(crypto, GameFs.Open(f), arch);
            ulong h = Hashes.Name(name);
            int dot = name.LastIndexOf('.');
            ulong h2 = dot > 0 ? Hashes.Name(name[..dot]) : h;
            Check(a.Entries.Any(e => e.NameHash == h || e.NameHash == h2), $"name hash of '{name}' (0x{h:x16}) names an entry of {arch}");
        }
        // documents: the first PSO files of data.rpf (both layouts) and an RBF0 file decode into a tree
        string dataRpf = Path.Combine(dump, "data.rpf");
        if (GameFs.FileExists(dataRpf))
        {
            var a = new Archive(crypto, GameFs.Open(dataRpf), "data.rpf");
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
        if (GameFs.FileExists(shadersRpf))
        {
            string msg; bool ok = false;
            try
            {
                var a = new Archive(crypto, GameFs.Open(shadersRpf), "shaders.rpf");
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
        if (GameFs.FileExists(texturesRpf))
        {
            string msg; bool ok = false;
            try
            {
                var a = new Archive(crypto, GameFs.Open(texturesRpf), "textures_concat.rpf");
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
        // texture pack: data/ttdb/graphics opens with one item per texture, every texture's levels fit its space in the
        // pack, and the first BC7 texture with mips decodes to the pixels checked by eye
        string pack = Path.Combine(dump, "data", "ttdb", "graphics", "ttdb_graphics.ttpf");
        if (GameFs.FileExists(pack))
        {
            string msg; bool ok = false;
            try
            {
                var ctx = new ExplorerContext(crypto, names, dump);
                Node n = new DiskFolderNode(ctx, dump, null);
                foreach (var part in new[] { "data", "ttdb", "graphics", "ttdb_graphics.ttpf" })
                {
                    n.EnsureLoadedAsync().GetAwaiter().GetResult();
                    n = n.Child(part) ?? throw new InvalidOperationException($"not found: {part}");
                }
                n.EnsureLoadedAsync().GetAwaiter().GetResult();
                var texs = TexturePack.Read(pack);
                int over = texs.Count(t => t.Info.Format != null && TextureDict.StorageSize(t.Info) > t.Info.DataSize);
                var pt = texs.First(t => t.Info.Dxgi is 98 or 99 && t.Levels >= 5);
                var rgba = TextureDict.Decode(TexturePack.ReadPixels(pack, pt), pt.Info, 0, 0, out int w, out int hh);
                string sum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgba))[..16];
                // an array streamed in one step (all slices' small levels first) and a streamed cube map, checked by eye
                string Sum(int i) { var t = texs[i]; return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(TextureDict.Decode(TexturePack.ReadPixels(pack, t), t.Info, 0, 0, out _, out _)))[..16]; }
                string array = Sum(236), cube = Sum(86);
                ok = n.Items.Count == texs.Count && texs.Count == 912 && over == 0 && sum == "115FFF9E5D293256" && array == "8ED85BD366AD3B73" && cube == "2DB132CB9C41061F";
                msg = $"texture pack: ttdb_graphics.ttpf has {texs.Count} textures ({n.Items.Count} items), {over} over their space; " +
                      $"#{pt.Index} {Bcn.Name(pt.Info.Dxgi)} {w}x{hh}, {pt.Levels} levels, level 0 sha256 {sum}; slice 0 of array #236 {array}, of cube #86 {cube}";
            }
            catch (Exception ex) { msg = "texture pack: " + ex.Message; }
            Check(ok, msg);
        }
        // audio: an empty bank parses to no sounds; the first bank of audio_concat.rpf's nested archive #102 parses and
        // one of its Opus sounds decodes with no bad packets, as long as its format says (11.1 s)
        string audioRpf = Path.Combine(dump, "audio_concat.rpf");
        {
            string msg; bool ok = false;
            try
            {
                var empty = AdatBank.Parse(new byte[] { 0x41, 0x44, 0x41, 0x54, 1, 0, 0x02, 0xff, 0, 0, 0, 0, 0x14, 0, 0, 0, 0, 0, 0, 0 });
                msg = $"audio: an empty bank has {empty.Sounds.Count} sounds";
                ok = empty.Sounds.Count == 0;
                if (GameFs.FileExists(audioRpf))
                {
                    var a = new Archive(crypto, GameFs.Open(audioRpf), "audio_concat.rpf");
                    var nested = a.OpenNested(a.Entries.First(x => x.Index == 102), "audio_concat.rpf/102");
                    var d = nested.ReadDecoded(nested.Entries.First(x => x.Index == 0));
                    var bank = AdatBank.Parse(d);
                    var s = bank.Sounds.First(x => x.Id == 0x0117cead);
                    var pcm = bank.Decode(d, s, out int ch, out int bad);
                    string sum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.AsSpan())))[..16];
                    ok &= ch == 1 && bad == 0 && pcm.Length == 532800 && sum == "C2625AA08CFE4BA1";
                    msg += $"; audio_concat.rpf/102/0 has {bank.Sounds.Count} sounds, {s.Name}: {ch} ch, {pcm.Length:N0} samples, {bad} bad packets, sha256 {sum}";
                }
            }
            catch (Exception ex) { msg = "audio: " + ex.Message; }
            Check(ok, msg);
        }
        // models: the coffee kiosk drawable reads whole (geometries, vertices, triangles as checked by eye in the model
        // view) and every high-detail vertex lies in the drawable's box
        if (GameFs.FileExists(Path.Combine(dump, "levels.rpf")))
        {
            string msg; bool ok = false;
            try
            {
                var ctx = new ExplorerContext(crypto, names, dump);
                Node n = new DiskFolderNode(ctx, dump, null);
                foreach (var part in new[] { "levels.rpf", "levels", "americas", "interiors", "instanced", "int_ter_interiors.rpf", "int_ter1b_coffee_kiosk_01.#dr" })
                {
                    n.EnsureLoadedAsync().GetAwaiter().GetResult();
                    n = n.Child(part) ?? throw new InvalidOperationException($"not found: {part}");
                }
                var e = ((EntryNode)n).Entry;
                var dr = ModelReader.Read(e.Archive.ReadDecoded(e), e.VirtSize, e.ResType)[0];
                var hi = dr.Lods[0];
                int verts = hi.Sum(g => g.VertexCount), tris = hi.Sum(g => g.Triangles.Length / 3);
                bool inside = hi.All(g => g.Positions.Select((v, i) => v >= dr.BoxMin[i % 3] - 0.01f && v <= dr.BoxMax[i % 3] + 0.01f).All(x => x));
                // textures: 29 of the 31 shaders the high detail uses find their colour map in the texture packs (as
                // the model view shows it), the marble counter's diffuse map among them
                var packs = PackIndex.For(dump);
                var used = hi.Select(g => g.Shader).Where(s => s >= 0).Distinct().ToList();
                var maps = used.Select(s => dr.Shaders[s].ColourMap(packs)).ToList();
                int found = maps.Count(m => m != 0);
                bool marble = maps.Contains(0x44bee1d5ff16fac0);
                ok = dr.Problems.Count == 0 && hi.Count == 31 && verts == 40723 && tris == 35178 && inside && dr.Name == "int_ter1b_coffee_kiosk_01.#dr"
                     && used.Count == 31 && found == 29 && marble;
                msg = $"model: {dr.Name} high detail has {hi.Count} geometries, {verts:N0} vertices, {tris:N0} triangles, {(inside ? "inside" : "OUTSIDE")} its box, {dr.Problems.Count} problems; colour maps for {found} of {used.Count} shaders in {packs.Count:N0} pack textures, marble map {(marble ? "found" : "MISSING")}";
            }
            catch (Exception ex) { msg = "model: " + ex.Message; }
            Check(ok, msg);
        }
        // texture rules: the ejection seat's vehicle shaders get no colour map (their colour slots hold a linear detail
        // map, a 4x4 stand-in and a 128x256 palette) but a tint palette each, and most of its vertices pick a fixed palette
        // row (32 or above, not a paint slot); the kiosk's decal shaders blend and its dirt shaders do not
        if (GameFs.FileExists(Path.Combine(dump, "levels.rpf")) && GameFs.FileExists(Path.Combine(dump, "shaders.rpf")))
        {
            string msg; bool ok = false;
            try
            {
                var ctx = new ExplorerContext(crypto, names, dump);
                Drawable Open(params string[] parts)
                {
                    Node n = new DiskFolderNode(ctx, dump, null);
                    foreach (var part in parts)
                    {
                        n.EnsureLoadedAsync().GetAwaiter().GetResult();
                        n = n.Child(part) ?? throw new InvalidOperationException($"not found: {part}");
                    }
                    var e = ((EntryNode)n).Entry;
                    return ModelReader.Read(e.Archive.ReadDecoded(e), e.VirtSize, e.ResType)[0];
                }
                var packs = PackIndex.For(dump);
                var effects = EffectNames.For(crypto, dump);
                var seat = Open("levels.rpf", "levels", "americas", "props", "vehicles_static", "am_aircraft.rpf", "prop_am_ac_ejectionseat_01a.#ft");
                var seatUsed = seat.Lods[0].Select(g => g.Shader).Distinct().ToList();
                int seatMaps = seatUsed.Count(s => seat.Shaders[s].ColourMap(packs) != 0);
                int seatPal = seatUsed.Count(s => seat.Shaders[s].Palette(packs) != 0);
                var rows = seat.Lods[0].SelectMany(g => g.Channel1Byte3() ?? Array.Empty<byte>()).ToList();
                int fixedRows = rows.Count(r => r >= 32);
                // the floatplane sculpture: its seven "_dirt" parts each get a dirt map, an amount in (0, 1], a second
                // uv set and a weight per vertex
                var plane = Open("levels.rpf", "levels", "americas", "props", "vehicles_static", "am_aircraft.rpf", "mint_airplane_sculpture_01a.#dr");
                var dirtGeos = plane.Lods[0].Where(g => plane.Shaders[g.Shader].DirtMap(packs) != 0).ToList();
                int dirtOk = dirtGeos.Count(g => plane.Shaders[g.Shader].DirtAmount is > 0 and <= 1 && g.Uvs1 != null && g.Channel1Byte3() != null);
                var kiosk = Open("levels.rpf", "levels", "americas", "interiors", "instanced", "int_ter_interiors.rpf", "int_ter1b_coffee_kiosk_01.#dr");
                var kUsed = kiosk.Lods[0].Select(g => g.Shader).Distinct().Select(s => effects.GetValueOrDefault(kiosk.Shaders[s].Hash, "?")).ToList();
                int blend = kUsed.Count(EffectNames.Blends), dirt = kUsed.Count(n => n == "standard_dirt"), dirtBlend = kUsed.Count(n => n == "standard_dirt" && EffectNames.Blends(n));
                // its 2-layer part: all 92 value parameters read, layer 1 with its weight mask and vertex weights, the dirt
                // layer on "dirtdiffusetex" with its amount
                var two = kiosk.Lods[0].Where(g => effects.GetValueOrDefault(kiosk.Shaders[g.Shader].Hash) == "standard_2lyr").ToList();
                int twoOk = two.Count(g => kiosk.Shaders[g.Shader] is var sh && sh.Values.Count == 92 && sh.Layer1Map(packs, kiosk.Embedded).Texture != 0
                                           && sh.Layer1Mask(kiosk.Embedded).Texture != 0 && g.ChannelByte(12, 0) != null && sh.DirtMap(packs) != 0 && sh.DirtAmount is > 0 and <= 1);
                ok = seatUsed.Count == 2 && seatMaps == 0 && seatPal == 2 && rows.Count == seat.Lods[0].Sum(g => g.VertexCount) && fixedRows * 2 > rows.Count && effects.Count > 0 && blend == 18 && dirt > 0 && dirtBlend == 0 && !kUsed.Contains("?") && dirtGeos.Count == 7 && dirtOk == 7 && two.Count == 1 && twoOk == 1;
                msg = $"texture rules: ejection seat {seatMaps} colour maps and {seatPal} tint palettes for {seatUsed.Count} vehicle shaders, {fixedRows} of {rows.Count} vertices on fixed palette rows; {effects.Count} effect names, the kiosk's shaders {blend} blend, {dirt} standard_dirt opaque; the floatplane {dirtOk} of {dirtGeos.Count} dirt layers complete; the kiosk's 2-layer parts {twoOk} of {two.Count} complete";
            }
            catch (Exception ex) { msg = "texture rules: " + ex.Message; }
            Check(ok, msg);
        }
        // find in files: searching common.rpf/data finds a key of tune/collisionscannertuning.meta once, on the line
        // the text viewer shows it on
        string commonRpf = Path.Combine(dump, "common.rpf");
        if (GameFs.FileExists(commonRpf))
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
                var a = new Archive(crypto, GameFs.Open(commonRpf), "common.rpf");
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
                    while ((r = s.Read(buf, 0, buf.Length)) > 0) { got += r; if (got > e.DecodedSize + (1 << 20)) break; }
                // stored entries are read for exactly their size; deflate must end on its own there (a resource: TOC size + its 16-byte header)
                if (got == e.DecodedSize) ok++;
                else bad += $" #{e.Index}: {got} bytes, expected {e.DecodedSize} (TOC size {e.Size});";
            }
            catch (Exception ex) { bad += $" #{e.Index}: {ex.Message};"; }
        }
        return ok;
    }
}
