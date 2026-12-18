using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// A drawable dictionary (#dd) opens like a folder: one model per drawable, its bytes the high-detail OBJ.
public sealed class DdBrowser : IFileBrowser
{
    public List<Node> Load(EntryNode file)
    {
        var e = file.Entry;
        Node? n = file.Parent;
        while (n is not (ArchiveNode or null)) n = n.Parent;
        var names = (n as ArchiveNode)?.Context.Names;
        return ModelReader.Read(e.Archive.ReadDecoded(e), e.VirtSize, e.ResType, names == null ? null : names.Joaat).Select(dr =>
        {
            string name = (dr.Name.EndsWith(".#dr") ? dr.Name[..^4] : dr.Name) + ".obj";   // its bytes are the OBJ, as textures list as .png
            return (Node)new VirtualItemNode(file, name, "Model", 12L * dr.Lods.Sum(l => l.Sum(g => g.VertexCount + g.Triangles.Length)), () => ModelView.ObjBytes(dr), ModelView.Info(dr), "in " + file.Name)
                { ViewKind = "model", Tag = dr };
        }).ToList();
    }
}

// Shows a drawable in 3D: drag to turn it, wheel to zoom, a LOD to choose; Save OBJ writes the chosen LOD. Each
// geometry wears its shader's colour map (DiffuseTex) from the game's texture packs, decoded on a worker.
public sealed class ModelView : DockPanel
{
    readonly Drawable _dr;
    readonly string _name;
    readonly ExplorerContext? _ctx;
    readonly Dictionary<(ulong, bool), Brush> _brushes = new();   // (texture, with alpha)
    readonly CheckBox _tex = new() { Content = "Textures", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
    string _texNote = "";
    readonly Viewport3D _view = new() { ClipToBounds = true };
    readonly ModelVisual3D _content = new();
    readonly PerspectiveCamera _cam = new() { UpDirection = new Vector3D(0, 0, 1), FieldOfView = 40 };
    readonly ComboBox _lod = new() { Width = 170, Margin = new Thickness(4, 0, 4, 0) };
    readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    Point3D _center; double _height = 1, _radius = 1, _yaw = -55, _pitch = 25, _dist = 1;
    Point? _drag;

    public ModelView(Drawable dr, string name, ExplorerContext? ctx)
    {
        _dr = dr; _name = name; _ctx = ctx;
        var bar = new WrapPanel { Margin = new Thickness(4, 2, 4, 6) };
        for (int l = 0; l < 4; l++)
            if (dr.Lods[l].Count > 0) _lod.Items.Add(new ComboBoxItem { Content = $"{Drawable.LodNames[l]} detail", Tag = l });
        bar.Children.Add(_lod);
        bar.Children.Add(_tex);
        bar.Children.Add(Viewers.Tool("", "Reset view", (_, _) => { _yaw = -55; _pitch = 25; _dist = StartDistance(); Place(); }, "Turns and zooms back to the start (0)"));
        bar.Children.Add(Viewers.Tool("", "Save OBJ", (_, _) => SaveObj(), "Saves this level of detail as a Wavefront OBJ file"));
        _status.Foreground = Viewers.Res("Dim");
        bar.Children.Add(_status);
        SetDock(bar, Dock.Top);
        Children.Add(bar);

        _view.Camera = _cam;
        _view.Children.Add(new ModelVisual3D { Content = new Model3DGroup { Children =
        {
            new AmbientLight(Color.FromRgb(100, 100, 104)),
            new DirectionalLight(Color.FromRgb(200, 200, 196), new Vector3D(-0.4, -0.5, -0.8)),
            new DirectionalLight(Color.FromRgb(80, 86, 100), new Vector3D(0.5, 0.6, 0.3)),
        } } });
        _view.Children.Add(_content);
        // a Border takes the mouse where the viewport has no geometry
        var host = new Border { Background = Viewers.Res("Bg"), Child = _view, Focusable = true };
        Children.Add(host);

        if (_lod.Items.Count == 0) { _status.Text = "This drawable has no geometry."; return; }
        _lod.SelectionChanged += (_, _) => Show(true);
        _lod.SelectedIndex = 0;
        _tex.Click += (_, _) => Show(false);
        LoadTextures();
        host.MouseWheel += (_, e) => { _dist *= e.Delta > 0 ? 0.85 : 1 / 0.85; Place(); e.Handled = true; };
        host.MouseLeftButtonDown += (_, e) => { _drag = e.GetPosition(host); host.Focus(); host.CaptureMouse(); };
        host.MouseLeftButtonUp += (_, _) => { _drag = null; host.ReleaseMouseCapture(); };
        host.MouseMove += (_, e) =>
        {
            if (_drag is not { } d) return;
            var p = e.GetPosition(host);
            _yaw -= (p.X - d.X) * 0.4; _pitch = Math.Clamp(_pitch + (p.Y - d.Y) * 0.4, -89, 89); _drag = p;
            Place();
        };
        host.PreviewKeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.OemPlus or Key.Add: _dist *= 0.85; break;
                case Key.OemMinus or Key.Subtract: _dist /= 0.85; break;
                case Key.D0 or Key.NumPad0: _yaw = -55; _pitch = 25; _dist = StartDistance(); break;
                case Key.Left: _yaw += 10; break;
                case Key.Right: _yaw -= 10; break;
                case Key.Up: _pitch = Math.Min(89, _pitch + 10); break;
                case Key.Down: _pitch = Math.Max(-89, _pitch - 10); break;
                default: return;
            }
            Place(); e.Handled = true;
        };
    }

    int Lod => _lod.SelectedItem is ComboBoxItem { Tag: int l } ? l : _dr.FirstLod;

    readonly Dictionary<int, ulong> _colour = new();   // shader -> colour map, found once the pack index is built
    readonly HashSet<int> _blend = new();               // shaders whose colour map's alpha is coverage
    readonly Dictionary<int, Brush> _palette = new();   // shader -> its tint palette (vehicle shaders), used instead
    readonly Dictionary<int, Brush> _dirt = new();      // shader -> its dirt layer ("_dirt" effects), drawn over the colour
    const uint PaintShader = 0x4AA38282, GlassShader = 0xFA9CC069;   // standard_vehicle_2lyr, standard_vehicle_glass
    // WPF's lighting has highlights but no reflections: a grey specular keeps them from washing the paint out
    static readonly SpecularMaterial Gloss = Freeze(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(120, 120, 120)), 60));
    static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
    readonly HashSet<int> _hidden = new();   // shaders of meshes the game does not draw as a surface (masks, stencils)
    List<(ModelGeometry G, bool Tyre)> _wheels = new();   // vehicles: the recipe's rims and tyres, placed on the wheel bones
    readonly Dictionary<int, Brush[]> _layer1 = new();  // shader -> its layer 1 (2-layer effects) per weight eighth, drawn over the colour

    sealed record TexSet(Dictionary<int, ulong> colour, HashSet<int> blend, IDictionary<(ulong, bool), Brush> got,
                         Dictionary<int, Brush> palette, Dictionary<int, Brush> dirt, Dictionary<int, Brush[]> layer1, int wanted,
                         List<(ModelGeometry G, bool Tyre)> wheels, HashSet<int> hidden);

    Brush? Texture(ModelGeometry g) => _brushes.GetValueOrDefault((_colour.GetValueOrDefault(g.Shader), _blend.Contains(g.Shader)));

    void LoadTextures()
    {
        if (_ctx == null || _dr.Shaders.Count == 0) return;
        _texNote = "loading textures...";
        var ctx = _ctx;
        Task.Run(() => FindTextures(_dr, ctx)).ContinueWith(t => Dispatcher.Invoke(() =>
        {
            if (t.IsFaulted) { _texNote = "textures: " + t.Exception!.InnerException!.Message; Show(false); return; }
            UseTextures(t.Result);
        }));
    }

    void UseTextures(TexSet r)
    {
        foreach (var (k, h) in r.colour) _colour[k] = h;
        _blend.UnionWith(r.blend);
        foreach (var (h, b) in r.got) _brushes[h] = b;
        foreach (var (k, b) in r.palette) _palette[k] = b;
        foreach (var (k, b) in r.dirt) _dirt[k] = b;
        foreach (var (k, b) in r.layer1) _layer1[k] = b;
        _wheels = r.wheels;
        _hidden.UnionWith(r.hidden);
        _texNote = r.wanted + r.palette.Count == 0 ? "no colour maps" : $"{r.got.Count} of {r.wanted} textures" + (r.palette.Count > 0 ? $", {r.palette.Count} tint palettes" : "")
                   + (r.layer1.Count > 0 ? $", {r.layer1.Count} second layers" : "") + (r.dirt.Count > 0 ? $", {r.dirt.Count} dirt layers" : "")
                   + (r.wheels.Count > 0 ? ", recipe wheels" : "");
        Show(false);
    }

    // on a worker: each used shader's colour map, whether it blends, and the decoded brushes (frozen)
    static TexSet FindTextures(Drawable dr, ExplorerContext ctx)
    {
        var _dr = dr;
        var shaders = _dr.Lods.SelectMany(l => l).Where(g => g.Uvs != null && g.Shader >= 0 && g.Shader < _dr.Shaders.Count).Select(g => g.Shader).Distinct().ToList();
        {
            var idx = PackIndex.For(ctx.DumpFolder, ctx.Crypto);
            Dictionary<uint, string> effects;
            try { effects = EffectNames.For(ctx.Crypto, ctx.DumpFolder); } catch { effects = new(); }   // no names: all opaque
            // a colour map is a pack texture's name hash, or EmbeddedKey of one of the model's own textures
            var colour = shaders.ToDictionary(s => s, s => _dr.Shaders[s].ColourMapFrom(idx, _dr.Embedded) is var c && c.Embedded is { } e ? EmbeddedKey(e) : c.Texture);
            foreach (int s in shaders) if (colour[s] == 0) colour[s] = _dr.Shaders[s].SetColourMap(_dr.Shaders[s].Part is { Length: > 0 } pt ? pt : _dr.Name, idx) is var sc and not 0 ? sc
                                                 : idx.IsSrgb(_dr.Shaders[s].PartColour) ? _dr.Shaders[s].PartColour : 0;   // ped clothes, then the kit state's colour map (skin)
            var blend = shaders.Where(s => effects.TryGetValue(_dr.Shaders[s].Hash, out var n) && EffectNames.Blends(n)).ToHashSet();
            var hidden = _dr.Lods.SelectMany(l => l).Select(g => g.Shader).Where(s => s >= 0 && s < _dr.Shaders.Count && effects.TryGetValue(_dr.Shaders[s].Hash, out var n) && EffectNames.Hidden(n)).ToHashSet();
            var palette = new Dictionary<int, Brush>();
            // vehicles (the paint shader standard_vehicle_2lyr): the paint rows take the colour of the vehicle's first
            // recipe, and its rim and tyre go on the wheel bones
            var recipe = shaders.Any(s => _dr.Shaders[s].Hash == PaintShader) ? VehicleInfo.First(_dr.Name, ctx.DumpFolder, ctx.Crypto) : null;
            var paint = recipe?.Paint;
            var wheels = Wheels.For(_dr, recipe, ctx);
            foreach (int s in shaders)
            {
                ulong ph = _dr.Shaders[s].Palette(idx);
                try { if (ph != 0 && idx.TryGet(ph, out var pack, out var t) && t.Info.Format != null) { palette[s] = PaletteBrush(pack, t, paint); colour[s] = 0; } }
                catch { }   // no palette: the shader keeps its colour map
            }
            var dirt = new System.Collections.Concurrent.ConcurrentDictionary<int, Brush>();
            var layer1 = new System.Collections.Concurrent.ConcurrentDictionary<int, Brush[]>();
            Parallel.ForEach(shaders, new ParallelOptions { MaxDegreeOfParallelism = 4 }, s =>
            {
                ulong dh = _dr.Shaders[s].DirtMap(idx);
                try
                {
                    if (dh != 0 && idx.TryGet(dh, out var pack, out var t) && t.Info.Format != null) dirt[s] = MakeBrush(pack, t, true);
                    else if (_dr.Shaders[s].DirtMapEmbedded(_dr.Embedded) is { } e) dirt[s] = MakeBrush(_dr.Data, e, true);
                }
                catch { }   // no dirt layer
                try
                {
                    var sh = _dr.Shaders[s];
                    byte[]? Pixels((ulong h, TextureInfo? e) m, out int w, out int hh)
                    {
                        w = hh = 0;
                        if (m.e != null) return TextureDict.Decode(_dr.Data, m.e, 0, 0, out w, out hh);
                        if (m.h != 0 && idx.TryGet(m.h, out var pack, out var t) && t.Info.Format != null) return TextureDict.Decode(TexturePack.ReadPixels(pack, t), t.Info, 0, 0, out w, out hh);
                        return null;
                    }
                    if (Pixels(sh.Layer1Map(idx, _dr.Embedded), out int lw, out int lh) is { } l1)
                    {
                        byte[]? mask = null; int mw = 0, mh = 0;
                        try { mask = Pixels(sh.Layer1Mask(_dr.Embedded), out mw, out mh); } catch { }   // no mask: weight from the vertices alone
                        layer1[s] = Layer1Brushes(sh, l1, lw, lh, mask, mw, mh);
                    }
                }
                catch { }   // no second layer
            });
            var want = colour.Where(c => c.Value != 0).Select(c => (c.Value, blend.Contains(c.Key))).Distinct().ToList();
            var got = new System.Collections.Concurrent.ConcurrentDictionary<(ulong, bool), Brush>();
            Parallel.ForEach(want, new ParallelOptions { MaxDegreeOfParallelism = 4 }, k =>
            {
                try
                {
                    if ((k.Item1 & EmbeddedTag) == EmbeddedTag) { if (_dr.Embedded.TryGetValue((long)(k.Item1 & ~EmbeddedTag), out var e)) got[k] = MakeBrush(_dr.Data, e, k.Item2); }
                    else if (idx.TryGet(k.Item1, out var pack, out var t) && t.Info.Format != null) got[k] = MakeBrush(pack, t, k.Item2);
                }
                catch { }   // a texture that does not decode stays grey
            });
            return new TexSet(colour, blend, got, palette, new Dictionary<int, Brush>(dirt), new Dictionary<int, Brush[]>(layer1), want.Count, wheels, hidden);
        }
    }

    // Offscreen picture of the view as it opens, textures loaded (the command line's --render).
    public static System.Windows.Media.Imaging.BitmapSource Render(Drawable dr, ExplorerContext ctx, int w, int h)
    {
        var v = new ModelView(dr, "", null);
        v.UseTextures(FindTextures(dr, ctx));
        v.Measure(new Size(w, h)); v.Arrange(new Rect(0, 0, w, h)); v.UpdateLayout();
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }

    // level 0 halved down to 1024 px at most (the baked layer-1 blends: 512, as each is eight brushes), repeating with
    // the UVs; opaque unless its alpha is coverage (WPF has no alpha test: blended instead).
    // brush keys of the model's own textures: their texture object's offset, tagged (pack name hashes never have this top byte)
    const ulong EmbeddedTag = 0xee00_0000_0000_0000;
    static ulong EmbeddedKey(TextureInfo e) => EmbeddedTag | (ulong)e.Object;

    static Brush MakeBrush(string pack, PackTexture t, bool alpha) =>
        MakeBrush(TextureDict.Decode(TexturePack.ReadPixels(pack, t), t.Info, 0, 0, out int w, out int h), w, h, alpha);
    static Brush MakeBrush(byte[] resource, TextureInfo t, bool alpha) =>
        MakeBrush(TextureDict.Decode(resource, t, 0, 0, out int w, out int h), w, h, alpha);

    static Brush MakeBrush(byte[] rgba, int w, int h, bool alpha)
    {
        while (w > 1024 && h > 1 || h > 1024 && w > 1) (rgba, w, h) = Half(rgba, w, h);
        var b = new ImageBrush(TexturePng.Bitmap(rgba, w, h, alpha))
            { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1) };
        b.Freeze();
        return b;
    }

    // Layer 1 baked once per weight eighth b (1-8): its colour, its alpha the weight a vertex weight of b/8 gets with
    // each texel's mask (nearest texel when the sizes differ), so its patches land where the game draws them.
    static Brush[] Layer1Brushes(ModelShader sh, byte[] rgba, int w, int h, byte[]? mask, int mw, int mh)
    {
        while (w > 512 && h > 1 || h > 512 && w > 1) (rgba, w, h) = Half(rgba, w, h);
        var m = new float[w * h];
        if (mask != null)
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = 4 * ((int)((long)y * mh / h) * mw + (int)((long)x * mw / w));
                    m[y * w + x] = sh.Layer1MaskValue(mask[i], mask[i + 1], mask[i + 2], mask[i + 3]);
                }
        var r = new Brush[9];
        for (int b = 1; b <= 8; b++)
        {
            var o = (byte[])rgba.Clone();
            for (int i = 0; i < m.Length; i++)
                o[4 * i + 3] = (byte)(255 * sh.Layer1Weight(b / 8f, m[i]) * (sh.Layer1UsesAlpha ? rgba[4 * i + 3] / 255f : 1) + 0.5f);
            r[b] = MakeBrush(o, w, h, true);
        }
        return r;
    }

    // The tint palette as a brush. Rows 0-31 are black in the file: paint slots the game fills at run time (the
    // vehicle's colours), shown here in the vehicle's paint, or a neutral grey. Nearest texels, so a vertex's row does
    // not bleed into the next.
    static Brush PaletteBrush(string pack, PackTexture t, (byte R, byte G, byte B)? paint)
    {
        var rgba = TextureDict.Decode(TexturePack.ReadPixels(pack, t), t.Info, 0, 0, out int w, out int h);
        var (pr, pg, pb) = paint ?? ((byte)165, (byte)165, (byte)165);
        for (int i = 0; i < Math.Min(32, h) * w; i++) { rgba[4 * i] = pr; rgba[4 * i + 1] = pg; rgba[4 * i + 2] = pb; rgba[4 * i + 3] = 255; }
        var b = new ImageBrush(TexturePng.Bitmap(rgba, w, h, false)) { ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1) };
        RenderOptions.SetBitmapScalingMode(b, BitmapScalingMode.NearestNeighbor);
        b.Freeze();
        return b;
    }

    // Where a vertex samples the palette: its row, and column 48 of 128, where each row's ramp holds its base tone
    // (the ramps run dark to light and level off there; the shader's own column comes from per-pixel data the view
    // does not model).
    const double PaletteColumn = 48.5 / 128;

    // A layer over a part (layer 1, the dirt): WPF has one uv set and no vertex colours, so the part is drawn again,
    // lifted lift x 2e-4 of the box diagonal along its normals, on the layer's uv set, u' = su u + bu, v' = sv (v - 1) + 1 + bv,
    // with the layer's map (its alpha the coverage); each triangle takes its vertices' mean weight byte through the
    // layer's weight rule, rounded to eighths, one mesh per eighth with that eighth's brush.
    IEnumerable<GeometryModel3D> LayerOverlays(ModelGeometry g, Func<int, Brush> map, float[]? uvs, (float U, float V) scale, (float U, float V) bias,
                                               byte[]? w, Func<float, float> weight, double lift)
    {
        if (uvs is not { } uv1 || w == null) yield break;
        int n = g.VertexCount;
        var nrm = new Vector3D[n];
        var tri = g.Triangles;
        Point3D P(int i) => new(g.Positions[3 * i], g.Positions[3 * i + 1], g.Positions[3 * i + 2]);
        for (int t = 0; t + 2 < tri.Length; t += 3)
        {
            var f = Vector3D.CrossProduct(P(tri[t + 1]) - P(tri[t]), P(tri[t + 2]) - P(tri[t]));   // area-weighted
            nrm[tri[t]] += f; nrm[tri[t + 1]] += f; nrm[tri[t + 2]] += f;
        }
        lift *= Math.Sqrt(Enumerable.Range(0, 3).Sum(k => Math.Pow(_dr.BoxMax[k] - _dr.BoxMin[k], 2))) * 2e-4;
        var pos = new Point3DCollection(n);
        for (int i = 0; i < n; i++)
        {
            var v = nrm[i]; if (v.LengthSquared > 0) v.Normalize();
            pos.Add(P(i) + v * lift);
        }
        pos.Freeze();
        var (su, sv) = scale; var (bu, bv) = bias;
        var uv = new PointCollection(n);
        for (int i = 0; i < n; i++) uv.Add(new Point(su * uv1[2 * i] + bu, sv * (uv1[2 * i + 1] - 1) + 1 + bv));
        uv.Freeze();
        var bins = new List<int>[9];
        for (int t = 0; t + 2 < tri.Length; t += 3)
        {
            int b = (int)Math.Round(8 * Math.Clamp(weight((w[tri[t]] + w[tri[t + 1]] + w[tri[t + 2]]) / 765f), 0, 1));
            if (b > 0) (bins[b] ??= new()).AddRange(new[] { tri[t], tri[t + 1], tri[t + 2] });
        }
        for (int b = 1; b <= 8; b++)
        {
            if (bins[b] == null) continue;
            var mesh = new MeshGeometry3D { Positions = pos, TextureCoordinates = uv, TriangleIndices = new Int32Collection(bins[b]) };
            mesh.Freeze();
            var mat = new DiffuseMaterial(map(b)); mat.Freeze();
            yield return new GeometryModel3D(mesh, mat);
        }
    }

    static (byte[], int, int) Half(byte[] s, int w, int h)
    {
        int nw = w / 2, nh = h / 2;
        var d = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
                for (int c = 0; c < 4; c++)
                {
                    int a = (2 * y * w + 2 * x) * 4 + c;
                    d[(y * nw + x) * 4 + c] = (byte)((s[a] + s[a + 4] + s[a + w * 4] + s[a + w * 4 + 4] + 2) / 4);
                }
        return (d, nw, nh);
    }

    void Show(bool reframe)
    {
        var geos = _dr.Lods[Lod].Where(g => !_hidden.Contains(g.Shader)).Concat(_wheels.Select(w => w.G)).ToList();
        // shadow proxies (models outside the main pass) only cast shadows: shown only when nothing else is
        if (geos.Any(g => (g.RenderMask & 1) != 0)) geos = geos.Where(g => (g.RenderMask & 1) != 0).ToList();
        var group = new Model3DGroup();
        double[] mn = { double.MaxValue, double.MaxValue, double.MaxValue }, mx = { double.MinValue, double.MinValue, double.MinValue };
        int verts = 0, tris = 0, gi = 0;
        var overlays = new List<GeometryModel3D>();   // drawn last: their clear texels still hide what is drawn after them
        // blended parts last: WPF blends with what is already drawn and does not sort
        foreach (var g in geos.OrderBy(g => _tex.IsChecked == true && _blend.Contains(g.Shader)))
        {
            var mesh = new MeshGeometry3D();
            var pos = new Point3DCollection(g.VertexCount);
            for (int i = 0; i < g.Positions.Length; i += 3)
            {
                pos.Add(new Point3D(g.Positions[i], g.Positions[i + 1], g.Positions[i + 2]));
                for (int k = 0; k < 3; k++) { mn[k] = Math.Min(mn[k], g.Positions[i + k]); mx[k] = Math.Max(mx[k], g.Positions[i + k]); }
            }
            mesh.Positions = pos;
            if (g.Normals is { } nrm)
            {
                var nc = new Vector3DCollection(g.VertexCount);
                for (int i = 0; i < nrm.Length; i += 3) nc.Add(new Vector3D(nrm[i], nrm[i + 1], nrm[i + 2]));
                mesh.Normals = nc;
            }
            mesh.TriangleIndices = new Int32Collection(g.Triangles);
            Brush? tex = null;
            if (_tex.IsChecked == true && _palette.TryGetValue(g.Shader, out var pal) && g.Channel1Byte3() is { } rows)
            {
                tex = pal;
                var uv = new PointCollection(rows.Length);
                foreach (byte r in rows) uv.Add(new Point(PaletteColumn, (r + 0.5) / 256));
                mesh.TextureCoordinates = uv;
            }
            else if (_tex.IsChecked == true && g.Uvs != null && (tex = Texture(g)) != null)
            {
                var uv = new PointCollection(g.VertexCount);
                for (int i = 0; i < g.Uvs.Length; i += 2) uv.Add(new Point(g.Uvs[i], g.Uvs[i + 1]));
                mesh.TextureCoordinates = uv;
            }
            mesh.Freeze();
            // untextured: a slightly different grey per material, so the parts stand apart (not per geometry: the game cuts
            // one piece of clothing into many)
            byte c = _wheels.Any(w => w.Tyre && w.G == g) ? (byte)60 : (byte)(170 + ((g.Shader >= 0 ? g.Shader : gi++) * 37) % 60);
            Material mat = new DiffuseMaterial(tex ?? new SolidColorBrush(Color.FromRgb(c, c, (byte)(c - 8))));
            var sh = g.Shader >= 0 && g.Shader < _dr.Shaders.Count ? _dr.Shaders[g.Shader] : null;
            if (_tex.IsChecked == true && (sh?.Hash is PaintShader or GlassShader || _wheels.Any(w => !w.Tyre && w.G == g)))
                mat = new MaterialGroup { Children = { mat, Gloss } };   // vehicle paint, glass and rims: highlights where the lights hit
            mat.Freeze();
            group.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
            if (_tex.IsChecked == true && sh != null && _layer1.TryGetValue(g.Shader, out var l1))
                overlays.AddRange(LayerOverlays(g, b => l1[b], sh.Layer1OnUv1 ? g.Uvs1 : g.Uvs, sh.Layer1UvScale, (0, 0), g.ChannelByte(12, 0), v => v, 1));
            if (_tex.IsChecked == true && sh != null && _dirt.TryGetValue(g.Shader, out var dirt))
                overlays.AddRange(LayerOverlays(g, b => { var br = dirt.Clone(); br.Opacity = b / 8.0; br.Freeze(); return br; }, g.Uvs1, sh.DirtUvScale, sh.DirtUvBias, g.Channel1Byte3(), sh.DirtWeight, 2));
            verts += g.VertexCount; tris += g.Triangles.Length / 3;
        }
        foreach (var m in overlays) group.Children.Add(m);
        group.Freeze();
        _content.Content = group;
        if (verts == 0) { _status.Text = "No vertices."; return; }
        if (reframe)
        {
            _center = new Point3D((mn[0] + mx[0]) / 2, (mn[1] + mx[1]) / 2, (mn[2] + mx[2]) / 2);
            _radius = Math.Max(1e-3, Math.Sqrt(Math.Pow(mx[0] - mn[0], 2) + Math.Pow(mx[1] - mn[1], 2) + Math.Pow(mx[2] - mn[2], 2)) / 2);
            _height = mx[2] - mn[2];
            _dist = StartDistance();
            _cam.NearPlaneDistance = _radius * 0.01; _cam.FarPlaneDistance = _radius * 100;
            Place();
        }
        _status.Text = $"{geos.Count} geometr{(geos.Count == 1 ? "y" : "ies")}, {verts:N0} vertices, {tris:N0} triangles, " +
                       $"{mx[0] - mn[0]:F2} x {mx[1] - mn[1]:F2} x {mx[2] - mn[2]:F2} m" + (_texNote == "" ? "" : ", " + _texNote);
    }

    // the camera on a sphere round the model's centre
    // far enough that the bounding sphere mostly fills the view, and a tall model (a character) its whole height: the
    // field of view is horizontal, so the vertical one is narrower in a wide view
    double StartDistance()
    {
        double aspect = ActualWidth > 0 && ActualHeight > 0 ? ActualWidth / ActualHeight : 1.5;
        double vfov = 2 * Math.Atan(Math.Tan(_cam.FieldOfView * Math.PI / 360) / aspect);
        return Math.Max(_radius * 2.6, 1.15 * _height / 2 / Math.Tan(vfov / 2) + _radius * 0.5);
    }

    void Place()
    {
        double y = _yaw * Math.PI / 180, p = _pitch * Math.PI / 180;
        var dir = new Vector3D(Math.Cos(p) * Math.Cos(y), Math.Cos(p) * Math.Sin(y), Math.Sin(p));
        _cam.Position = _center + dir * _dist;
        _cam.LookDirection = -dir;
    }

    void SaveObj()
    {
        string stem = Path.GetFileNameWithoutExtension(_name.Replace(".#", "."));
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = stem + ".obj", Filter = "Wavefront OBJ (*.obj)|*.obj" };
        if (dlg.ShowDialog() == true) File.WriteAllText(dlg.FileName, ModelReader.Obj(_dr, Lod));
    }

    public static byte[] ObjBytes(Drawable dr) => System.Text.Encoding.ASCII.GetBytes(ModelReader.Obj(dr, Math.Max(0, dr.FirstLod)));

    public static List<KeyValuePair<string, string>> Info(Drawable dr)
    {
        var info = new List<KeyValuePair<string, string>>();
        for (int l = 0; l < 4; l++)
        {
            var g = dr.Lods[l];
            if (g.Count == 0) continue;
            info.Add(new($"{char.ToUpper(Drawable.LodNames[l][0])}{Drawable.LodNames[l][1..]} detail",
                $"{g.Count} geometr{(g.Count == 1 ? "y" : "ies")}, {g.Sum(x => x.VertexCount):N0} vertices, {g.Sum(x => x.Triangles.Length / 3):N0} triangles"));
        }
        info.Add(new("Box", $"{dr.BoxMax[0] - dr.BoxMin[0]:F2} x {dr.BoxMax[1] - dr.BoxMin[1]:F2} x {dr.BoxMax[2] - dr.BoxMin[2]:F2} m"));
        if (dr.Problems.Count > 0) info.Add(new("Not read", string.Join("; ", dr.Problems.Take(3)) + (dr.Problems.Count > 3 ? $" (and {dr.Problems.Count - 3} more)" : "")));
        return info;
    }
}
