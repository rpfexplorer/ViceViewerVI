using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// A texture: where its bytes come from (a dictionary's decoded data, or its part of a pack) and its header.
public sealed record TextureRef(Func<byte[]> Read, TextureInfo Texture);

// A #td opens like a folder: one PNG item per texture (mip 0, layer 0), which the extract window saves as PNG.
public sealed class TdBrowser : IFileBrowser
{
    public List<Node> Load(EntryNode file)
    {
        var data = file.Entry.Archive.ReadDecoded(file.Entry);
        var texs = TextureDict.Parse(data, file.Entry.VirtSize);
        var dup = texs.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return texs.Select((t, i) =>
        {
            string name = (dup.Contains(t.Name) ? $"{t.Name} #{i}" : t.Name) + ".png";
            var r = new TextureRef(() => data, t);
            return (Node)new VirtualItemNode(file, name, $"Texture, {Bcn.Name(t.Dxgi)}", TextureDict.StorageSize(t),
                () => Png(r, 0, 0), Info(t), "named in " + file.Name) { ViewKind = "texture", Tag = r };
        }).ToList();
    }

    public static byte[] Png(TextureRef r, int level, int layer)
    {
        var rgba = TextureDict.Decode(r.Read(), r.Texture, level, layer, out int w, out int h);
        using var ms = new MemoryStream();
        TexturePng.Encode(rgba, w, h, ms);
        return ms.ToArray();
    }

    static List<KeyValuePair<string, string>> Info(TextureInfo t) => new()
    {
        new("Texture", $"{t.Width} x {t.Height}, {t.DimensionText}"),
        new("Format", Bcn.Name(t.Dxgi) + (t.Format == null ? " (not decoded)" : "")),
        new("Levels", $"{t.Levels} ({t.Width} down to {Math.Max(1, t.Width >> (t.Levels - 1))} px wide)"),
        new("Resolution", Math.Max(t.Width, t.Height) <= 4
            ? "4 x 4 only: likely a stand-in, the streamed texture being in a .ttpf pack (inferred, not shown here)"
            : Math.Max(1, Math.Max(t.Width, t.Height) >> (t.Levels - 1)) <= 4 ? "full: every level down to 4 px is in the file"
            : t.Levels == 1 ? "level 0 only (no smaller levels in the file)" : $"level 0 and {t.Levels - 1} smaller (the chain stops above 4 px)"),
        new("Tiling", t.TileMode == 5 ? "tile mode 5, the 4 KB standard swizzle" : $"tile mode {t.TileMode} (not decoded)"),
        new("Name hash", $"0x{t.Hash:x8}"),
        new("Pixels", t.DataOffset < 0 ? "not in this file" : $"{TextureDict.StorageSize(t):N0} bytes at 0x{t.DataOffset:x} in the dictionary"),
    };
}

// A texture pack (.ttpf) in the dump folder opens like a folder: one PNG item per texture, named when the name list
// knows the texture's name hash. A texture's bytes are read from the pack when it is shown or extracted.
public static class PackBrowser
{
    public static VirtualFolderNode Node(Node parent, string path, ExplorerContext ctx) =>
        new(parent, Path.GetFileName(path), "Texture pack (ttpf)", n => Load(n, path, ctx.Names), "a file in the dump folder");

    static List<Node> Load(Node parent, string path, NameDictionary names) => TexturePack.Read(path).Select(t =>
    {
        bool named = names.TryGet(t.Hash, out string name, out string source, out _);
        if (named) t.Info.Name = name;
        var r = new TextureRef(() => TexturePack.ReadPixels(path, t), t.Info);
        return (Node)new VirtualItemNode(parent, t.Info.Name + ".png", $"Texture, {Bcn.Name(t.Info.Dxgi)}", TextureDict.StorageSize(t.Info),
            () => TdBrowser.Png(r, 0, 0), Info(t, named ? source : null), named ? source : "not named: the name list has no name for its hash") { ViewKind = "texture", Tag = r };
    }).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();

    static List<KeyValuePair<string, string>> Info(PackTexture p, string? source)
    {
        var t = p.Info;
        return new()
        {
            new("Texture", $"{t.Width} x {t.Height}, {t.DimensionText}"),
            new("Format", Bcn.Name(t.Dxgi) + (t.Format == null ? " (not decoded)" : "")),
            new("Levels", $"{p.Levels} in the pack ({t.Width} down to {Math.Max(1, t.Width >> (p.Levels - 1))} px wide); level 0 is shown"),
            new("Tiling", t.TileMode == TextureDict.Tile64K ? "the 64 KB standard swizzle" : "the 4 KB standard swizzle"),
            new("Name hash", $"0x{p.Hash:x16}" + (source == null ? " (no name known)" : $", named from {source}")),
            new("Pixels", $"level 0: {TextureDict.StorageSize(t):N0} bytes at 0x{p.Offset + p.Level0:x} in the pack (texture #{p.Index} starts at 0x{p.Offset:x})"),
        };
    }
}

// Shows one texture: level, layer or slice, alpha on or off; scroll zooms at the mouse, drag or the arrow keys move,
// + and - zoom, 0 fits, 1 is actual size.
public sealed class TextureView : DockPanel
{
    readonly TextureRef _r;
    readonly string _dump;
    readonly Image _img = new() { Stretch = Stretch.None, SnapsToDevicePixels = true };
    readonly Canvas _canvas = new() { ClipToBounds = true, Focusable = true };
    readonly ComboBox _level = new() { Width = 150, Margin = new Thickness(4, 0, 4, 0) };
    readonly ComboBox _layer = new() { Width = 120, Margin = new Thickness(4, 0, 4, 0) };
    readonly CheckBox _alpha = new() { Content = "Alpha", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
    readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    readonly ScaleTransform _scale = new();
    readonly TranslateTransform _move = new();
    byte[]? _rgba; int _w, _h; int _gen;
    Point? _drag;
    bool _fitPending = true;

    public TextureView(TextureRef r, string dump)
    {
        _r = r; _dump = dump;
        var t = r.Texture;
        var bar = new WrapPanel { Margin = new Thickness(4, 2, 4, 6) };
        for (int l = 0; l < t.Levels; l++) { var (w, h) = TextureDict.MipSize(t, l); _level.Items.Add($"Level {l}: {w} x {h}"); }
        _level.SelectedIndex = 0;
        bar.Children.Add(_level);
        int layers = Math.Max(TextureDict.Layers(t), TextureDict.Slices(t, 0));
        if (layers > 1)
        {
            for (int i = 0; i < layers; i++) _layer.Items.Add(t.Volume ? $"Slice {i}" : $"Layer {i}");
            _layer.SelectedIndex = 0;
            bar.Children.Add(_layer);
        }
        bar.Children.Add(_alpha);
        bar.Children.Add(Viewers.Tool("", "Save PNG", (_, _) => SavePng(), "Saves this level and layer as PNG"));
        _status.Foreground = Viewers.Res("Dim");
        bar.Children.Add(_status);
        SetDock(bar, Dock.Top);
        Children.Add(bar);

        _img.RenderTransform = new TransformGroup { Children = { _scale, _move } };
        RenderOptions.SetBitmapScalingMode(_img, BitmapScalingMode.NearestNeighbor);
        _canvas.Background = Checker();
        _canvas.Children.Add(_img);
        Children.Add(_canvas);

        _level.SelectionChanged += (_, _) => { if (TextureDict.Slices(t, _level.SelectedIndex) < _layer.Items.Count && t.Volume) RefillSlices(); _fitPending = true; Load(); };
        _layer.SelectionChanged += (_, _) => Load();
        _alpha.Click += (_, _) => Show();
        _canvas.MouseWheel += (_, e) => { Zoom(e.Delta > 0 ? 1.25 : 0.8, e.GetPosition(_canvas)); e.Handled = true; };
        _canvas.MouseLeftButtonDown += (_, e) => { _drag = e.GetPosition(_canvas); _canvas.Focus(); _canvas.CaptureMouse(); };
        _canvas.MouseLeftButtonUp += (_, _) => { _drag = null; _canvas.ReleaseMouseCapture(); };
        _canvas.MouseMove += (_, e) =>
        {
            if (_drag is not { } d) return;
            var p = e.GetPosition(_canvas);
            _move.X += p.X - d.X; _move.Y += p.Y - d.Y; _drag = p;
        };
        _canvas.SizeChanged += (_, _) => { if (_fitPending && _rgba != null) Fit(); };
        PreviewKeyDown += OnKey;
        Loaded += (_, _) => Load();
    }

    void RefillSlices()
    {
        int n = TextureDict.Slices(_r.Texture, _level.SelectedIndex);
        _layer.Items.Clear();
        for (int i = 0; i < n; i++) _layer.Items.Add($"Slice {i}");
        _layer.SelectedIndex = 0;
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        var c = new Point(_canvas.ActualWidth / 2, _canvas.ActualHeight / 2);
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add: Zoom(1.25, c); break;
            case Key.OemMinus or Key.Subtract: Zoom(0.8, c); break;
            case Key.D0 or Key.NumPad0: Fit(); break;
            case Key.D1 or Key.NumPad1: SetScale(1, c); break;
            case Key.Left: _move.X += 40; break;
            case Key.Right: _move.X -= 40; break;
            case Key.Up: _move.Y += 40; break;
            case Key.Down: _move.Y -= 40; break;
            default: return;
        }
        e.Handled = true;
    }

    async void Load()
    {
        int level = Math.Max(0, _level.SelectedIndex), layer = Math.Max(0, _layer.SelectedIndex), gen = ++_gen;
        _status.Text = "Decoding...";
        try
        {
            var (rgba, w, h) = await Task.Run(() => { var b = TextureDict.Decode(_r.Read(), _r.Texture, level, layer, out int w, out int h); return (b, w, h); });
            if (gen != _gen) return;
            _rgba = rgba; _w = w; _h = h;
            Show();
            if (_fitPending && _canvas.ActualWidth > 0) Fit();
        }
        catch (Exception ex) { if (gen == _gen) { _rgba = null; _img.Source = null; _status.Text = "Cannot decode: " + ex.Message; } }
    }

    void Show()
    {
        if (_rgba == null) return;
        _img.Source = TexturePng.Bitmap(_rgba, _w, _h, _alpha.IsChecked == true);
        UpdateStatus();
    }

    void UpdateStatus()
    {
        var t = _r.Texture;
        _status.Text = $"{Bcn.Name(t.Dxgi)}, {t.DimensionText}, {t.Levels} level{(t.Levels == 1 ? "" : "s")}  |  {_scale.ScaleX * 100:F0} %";
    }

    void Fit()
    {
        if (_rgba == null || _canvas.ActualWidth <= 0) return;
        _fitPending = false;
        double s = Math.Min(_canvas.ActualWidth / _w, _canvas.ActualHeight / _h);
        s = s >= 1 ? Math.Floor(s) : s;   // whole steps when enlarging, so texels stay square
        _scale.ScaleX = _scale.ScaleY = s;
        _move.X = (_canvas.ActualWidth - _w * s) / 2; _move.Y = (_canvas.ActualHeight - _h * s) / 2;
        UpdateStatus();
    }

    void Zoom(double f, Point at) => SetScale(Math.Clamp(_scale.ScaleX * f, 1 / 64.0, 64), at);

    void SetScale(double s, Point at)
    {
        _fitPending = false;
        // keep the texel under the point where it is
        double ix = (at.X - _move.X) / _scale.ScaleX, iy = (at.Y - _move.Y) / _scale.ScaleY;
        _scale.ScaleX = _scale.ScaleY = s;
        _move.X = at.X - ix * s; _move.Y = at.Y - iy * s;
        UpdateStatus();
    }

    void SavePng()
    {
        if (_rgba == null) return;
        var t = _r.Texture;
        string suffix = (_level.SelectedIndex > 0 ? $"_level{_level.SelectedIndex}" : "") + (_layer.SelectedIndex > 0 ? $"_{(t.Volume ? "slice" : "layer")}{_layer.SelectedIndex}" : "");
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = t.Name + suffix + ".png", Filter = "PNG image|*.png",
            InitialDirectory = Settings.Shared.LastExportFolder ?? "",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        if (Extractor.RefuseInDump(Window.GetWindow(this), dlg.FileName, _dump)) return;
        TexturePng.Save(_rgba, _w, _h, dlg.FileName);
        Settings.Shared.RememberExportFolder(dlg.FileName);
        _status.Text = "Saved " + dlg.FileName;
    }

    static Brush Checker()
    {
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x2a, 0x2d, 0x33)), null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x22, 0x25, 0x2a)), null,
            new GeometryGroup { Children = { new RectangleGeometry(new Rect(0, 0, 8, 8)), new RectangleGeometry(new Rect(8, 8, 8, 8)) } }));
        var b = new DrawingBrush(g) { TileMode = System.Windows.Media.TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };
        b.Freeze();
        return b;
    }
}
