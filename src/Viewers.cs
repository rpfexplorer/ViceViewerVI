using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// Document viewers for the preview pane and the viewer window: text (line numbers, XML colours, find, wrap, copy) and
// records (RBF0 and PSO as a collapsible tree, with XML/JSON export). Built in code with the theme's resources.
public static class Viewers
{
    public const long MaxBytes = 64L << 20;   // shortcut: larger documents are not previewed; raise when a viewer streams

    internal static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase)
        { "xml", "meta", "txt", "json", "ini", "csv", "dat", "log", "cfg", "ymt", "html", "htm", "lua", "md" };

    // What viewer fits: "rbf", "pso", "text", or null (hex only).
    public static string? Kind(string name, ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4 && head[..4].SequenceEqual("RBF0"u8)) return "rbf";
        if (Pso.IsPso(head)) return "pso";
        string m = Formats.Magic(head);
        if (m is "XML" or "TEXT") return "text";
        int dot = name.LastIndexOf('.');
        if (dot > 0 && TextExt.Contains(name[(dot + 1)..]) && m == "BIN" && LooksText(head)) return "text";
        return null;
    }

    static bool LooksText(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 2 && (b[0] == 0xFF && b[1] == 0xFE || b[0] == 0xFE && b[1] == 0xFF)) return true;
        int bad = 0;
        foreach (var c in b) if (c < 9 || c is > 13 and < 32) bad++;
        return bad * 50 < b.Length + 1;
    }

    // Parses on the calling (worker) thread; returns a function that builds the view on the UI thread.
    public static Func<FrameworkElement> Prepare(string kind, string name, byte[] data, ExplorerContext ctx, bool truncated)
    {
        switch (kind)
        {
            case "rbf": { var root = Rbf.Parse(data); return () => new RecordView(name, root, "RBF0", ctx); }
            case "pso": { var root = Pso.Parse(data, ctx.Names.Joaat, ctx.Names.PathOf); return () => new RecordView(name, root, "PSO", ctx); }
            default:
            {
                var lines = TextView.Split(Decode(data));
                bool xml = Formats.Magic(data.AsSpan(0, Math.Min(64, data.Length))) == "XML";
                return () => new TextView(lines, xml, truncated ? $"Showing the first {SizeConverter.Format(data.Length)}." : null);
            }
        }
    }

    public static string Decode(byte[] b)
    {
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        return Encoding.UTF8.GetString(b);
    }

    internal static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    internal static Button Tool(string icon, string text, RoutedEventHandler click, string? tip = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = icon, Style = (Style)Application.Current.FindResource("Icon"), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var b = new Button { Content = sp, Style = (Style)Application.Current.FindResource("ToolButton"), ToolTip = tip };
        b.Click += click;
        return b;
    }

    // a 6 px rounded track with a rounded accent fill (the extract and find windows)
    internal static ControlTemplate BarTemplate()
    {
        var t = new ControlTemplate(typeof(ProgressBar));
        var grid = new FrameworkElementFactory(typeof(Grid));
        var track = new FrameworkElementFactory(typeof(Border), "PART_Track");
        track.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        track.SetValue(Border.BackgroundProperty, Res("Raised"));
        var fill = new FrameworkElementFactory(typeof(Border), "PART_Indicator");
        fill.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        fill.SetValue(Border.BackgroundProperty, Res("Accent"));
        fill.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        grid.AppendChild(track); grid.AppendChild(fill);
        t.VisualTree = grid;
        return t;
    }

    internal static Style LineItemStyle()
    {
        // flat rows: no padding, the theme's selection tint
        var t = new ControlTemplate(typeof(ListBoxItem));
        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        t.VisualTree = bd;
        var sel = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        sel.Setters.Add(new Setter(Border.BackgroundProperty, Res("AccentSoft"), "bd"));
        t.Triggers.Add(sel);
        var s = new Style(typeof(ListBoxItem));
        s.Setters.Add(new Setter(Control.TemplateProperty, t));
        s.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        return s;
    }
}

// ---------------------------------------------------------------- text

public sealed class TextView : DockPanel
{
    public sealed record Line(int No, string Text, int Width);

    readonly List<Line> _lines;
    readonly ListBox _list = new();
    readonly TextBox _find = new() { Width = 200, Margin = new Thickness(4, 0, 4, 0) };
    readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    readonly bool _xml;
    bool _wrap;
    Regex? _mark;   // find in files: every match of it is marked

    // Selects the line (1-based) and marks the matches of rx.
    public void GoTo(int line, Regex? rx)
    {
        _mark = rx; Rebuild();
        if (line < 1 || line > _lines.Count) return;
        var l = _lines[line - 1];
        _list.SelectedItem = l;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => { _list.ScrollIntoView(l); _list.UpdateLayout(); _list.ScrollIntoView(l); });
        _status.Text = $"line {line:N0} of {_lines.Count:N0}";
    }

    public static List<Line> Split(string text)
    {
        var raw = text.Split('\n');
        int w = raw.Length.ToString().Length;
        var l = new List<Line>(raw.Length);
        for (int i = 0; i < raw.Length; i++) l.Add(new Line(i + 1, raw[i].TrimEnd('\r'), w));
        return l;
    }

    public TextView(List<Line> lines, bool xml, string? note)
    {
        _lines = lines; _xml = xml;
        var bar = new WrapPanel { Margin = new Thickness(4, 2, 4, 6) };
        _find.Style = (Style)FindResource("SearchField"); _find.Tag = "Find (Ctrl+F)";
        _find.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Find(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); e.Handled = true; } };
        bar.Children.Add(_find);
        bar.Children.Add(Viewers.Tool("", "Next", (_, _) => Find(1)));
        var wrap = new CheckBox { Content = "Wrap", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        wrap.Click += (_, _) => { _wrap = wrap.IsChecked == true; Rebuild(); };
        bar.Children.Add(wrap);
        bar.Children.Add(Viewers.Tool("", "Copy", (_, _) => Copy(), "Copies the selected lines, or everything when none is selected"));
        _status.Foreground = Viewers.Res("Dim");
        _status.Text = note ?? $"{lines.Count:N0} lines";
        bar.Children.Add(_status);
        SetDock(bar, Dock.Top);
        Children.Add(bar);

        _list.Background = Viewers.Res("Bg"); _list.BorderThickness = new Thickness(0);
        _list.FontFamily = new FontFamily("Consolas"); _list.FontSize = 12;
        _list.SelectionMode = SelectionMode.Extended;
        _list.ItemContainerStyle = Viewers.LineItemStyle();
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        _list.ItemsSource = _lines;
        _list.KeyDown += (_, e) => { if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { Copy(); e.Handled = true; } };
        Rebuild();
        Children.Add(_list);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { _find.Focus(); _find.SelectAll(); e.Handled = true; } };
    }

    void Rebuild()
    {
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, _wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        var grid = new FrameworkElementFactory(typeof(DockPanel));
        var no = new FrameworkElementFactory(typeof(LineNumber));
        no.SetBinding(LineNumber.LineProperty, new System.Windows.Data.Binding());
        no.SetValue(DockPanel.DockProperty, Dock.Left);
        var tx = new FrameworkElementFactory(typeof(LineText));
        tx.SetValue(LineText.XmlProperty, _xml);
        if (_mark != null) tx.SetValue(LineText.MarkProperty, _mark);
        tx.SetValue(TextBlock.TextWrappingProperty, _wrap ? TextWrapping.Wrap : TextWrapping.NoWrap);
        tx.SetBinding(LineText.LineProperty, new System.Windows.Data.Binding());
        grid.AppendChild(no); grid.AppendChild(tx);
        _list.ItemTemplate = new DataTemplate { VisualTree = grid };
    }

    void Find(int dir)
    {
        string q = _find.Text;
        if (q.Length == 0) return;
        int start = _list.SelectedIndex < 0 ? (dir > 0 ? -1 : _lines.Count) : _list.SelectedIndex;
        for (int k = 1; k <= _lines.Count; k++)
        {
            int i = ((start + dir * k) % _lines.Count + _lines.Count) % _lines.Count;
            if (_lines[i].Text.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _list.SelectedIndex = i; _list.ScrollIntoView(_lines[i]);
                _status.Text = $"line {i + 1:N0} of {_lines.Count:N0}";
                return;
            }
        }
        _status.Text = $"\"{q}\" not found";
    }

    void Copy()
    {
        var sel = _list.SelectedItems.Cast<Line>().OrderBy(l => l.No).ToList();
        var src = sel.Count > 0 ? sel : _lines;
        Clipboard.SetText(string.Join(Environment.NewLine, src.Select(l => l.Text)));
        _status.Text = sel.Count > 0 ? $"{sel.Count:N0} lines copied" : "all text copied";
    }
}

public sealed class LineNumber : TextBlock
{
    public static readonly DependencyProperty LineProperty = DependencyProperty.Register(nameof(Line), typeof(TextView.Line), typeof(LineNumber),
        new PropertyMetadata(null, (o, _) => ((LineNumber)o).Update()));
    public TextView.Line? Line { get => (TextView.Line?)GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public LineNumber() { Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0x62, 0x70)); Margin = new Thickness(8, 0, 14, 0); TextAlignment = TextAlignment.Right; }
    void Update() { if (Line is { } l) { Text = l.No.ToString(); MinWidth = 8 * l.Width; } }
}

// One line of text; XML lines get colours (tags, attribute names, values, comments). Stateless per line.
public sealed class LineText : TextBlock
{
    public static readonly DependencyProperty LineProperty = DependencyProperty.Register(nameof(Line), typeof(TextView.Line), typeof(LineText),
        new PropertyMetadata(null, (o, _) => ((LineText)o).Update()));
    public static readonly DependencyProperty XmlProperty = DependencyProperty.Register(nameof(Xml), typeof(bool), typeof(LineText),
        new PropertyMetadata(false, (o, _) => ((LineText)o).Update()));
    public TextView.Line? Line { get => (TextView.Line?)GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public bool Xml { get => (bool)GetValue(XmlProperty); set => SetValue(XmlProperty, value); }
    public static readonly DependencyProperty MarkProperty = DependencyProperty.Register(nameof(Mark), typeof(Regex), typeof(LineText),
        new PropertyMetadata(null, (o, _) => ((LineText)o).Update()));
    public Regex? Mark { get => (Regex?)GetValue(MarkProperty); set => SetValue(MarkProperty, value); }

    static readonly Brush TagBrush = Frozen(0x56, 0x9C, 0xD6), Attr = Frozen(0x9C, 0xDC, 0xFE), Val = Frozen(0xCE, 0x91, 0x78),
        Comment = Frozen(0x6A, 0x99, 0x55), Plain = Frozen(0xE6, 0xE9, 0xEE);
    static readonly Regex Tok = new(@"(<!--.*?(-->|$))|(</?[\w:.\-]+)|([\w:.\-]+)(\s*=\s*)(""[^""]*""?|'[^']*'?)|(/?>|\?>)|(<\?[\w]+)", RegexOptions.Compiled);
    static Brush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    public LineText() { Foreground = Plain; }

    void Update()
    {
        Inlines.Clear();
        if (Line is not { } l) return;
        string s = l.Text.Length > 20000 ? l.Text[..20000] + " ..." : l.Text;
        if (Mark is { } rx && rx.IsMatch(s))
        {
            // a line with a find-in-files match: plain colours, the matches marked
            int q = 0;
            foreach (Match m in rx.Matches(s))
            {
                if (m.Length == 0) continue;
                if (m.Index > q) Inlines.Add(new Run(s[q..m.Index]));
                Inlines.Add(new Run(m.Value) { Background = SnippetText.Mark, Foreground = Brushes.White });
                q = m.Index + m.Length;
            }
            if (q < s.Length) Inlines.Add(new Run(s[q..]));
            return;
        }
        if (!Xml || s.IndexOf('<') < 0 && s.IndexOf('=') < 0) { Text = s; return; }
        int p = 0;
        foreach (Match m in Tok.Matches(s))
        {
            if (m.Index > p) Inlines.Add(new Run(s[p..m.Index]));
            if (m.Groups[1].Success) Inlines.Add(new Run(m.Value) { Foreground = Comment });
            else if (m.Groups[3].Success || m.Groups[7].Success || m.Groups[8].Success) Inlines.Add(new Run(m.Value) { Foreground = TagBrush });
            else
            {
                Inlines.Add(new Run(m.Groups[4].Value) { Foreground = Attr });
                Inlines.Add(new Run(m.Groups[5].Value));
                Inlines.Add(new Run(m.Groups[6].Value) { Foreground = Val });
            }
            p = m.Index + m.Length;
        }
        if (p < s.Length) Inlines.Add(new Run(s[p..]));
    }
}

// ---------------------------------------------------------------- records (RBF0, PSO)

public sealed class RecordView : DockPanel
{
    public sealed class Row
    {
        readonly RbfNode _n;
        readonly int _depth;
        List<Row>? _kids;
        public Row(RbfNode n, int depth)
        {
            _n = n; _depth = depth;
            IsExpanded = depth < 1 || depth < 4 && n.Children.Count is > 0 and <= 12;   // open the first levels of small records
        }
        public bool IsExpanded { get; set; }
        public string Name => _n.Name;
        public string Extra => string.Join("  ", _n.Attributes.Select(a => $"{a.name}={a.value}"));
        public string Value
        {
            get
            {
                string? v = _n.Value ?? _n.Text;
                if (v == null) return "";
                v = v.Replace("\n", " ");
                return " = " + (v.Length > 300 ? v[..300] + " ..." : v);
            }
        }
        public bool IsRaw => _n.Kind == "bytes";
        public List<Row> Children => _kids ??= _n.Children.Select(c => new Row(c, _depth + 1)).ToList();
    }

    readonly RbfNode _root;
    readonly string _name;
    readonly ExplorerContext _ctx;
    readonly ContentControl _body = new();
    TreeView? _tree;
    FrameworkElement? _xml;

    public RecordView(string name, RbfNode root, string format, ExplorerContext ctx)
    {
        _root = root; _name = name; _ctx = ctx;
        var bar = new WrapPanel { Margin = new Thickness(4, 2, 4, 6) };
        bar.Children.Add(Viewers.Tool("", "Tree", (_, _) => ShowTree()));
        bar.Children.Add(Viewers.Tool("", "XML", (_, _) => ShowXml()));
        bar.Children.Add(Viewers.Tool("", "Export as XML", (_, _) => Export(false)));
        bar.Children.Add(Viewers.Tool("", "Export as JSON", (_, _) => Export(true)));
        int raw = 0; void Count(RbfNode n) { if (n.Kind == "bytes") raw++; foreach (var c in n.Children) Count(c); }
        Count(root);
        bar.Children.Add(new TextBlock
        {
            Text = format + (raw > 0 ? $"  ·  {raw:N0} fields shown as hex (type not decoded)" : ""),
            Foreground = Viewers.Res("Dim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
        });
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(_body);
        ShowTree();
    }

    void ShowTree()
    {
        if (_tree == null)
        {
            _tree = new TreeView { Background = Viewers.Res("Bg"), BorderThickness = new Thickness(0) };
            VirtualizingPanel.SetIsVirtualizing(_tree, true);
            VirtualizingPanel.SetVirtualizationMode(_tree, VirtualizationMode.Recycling);
            var sp = new FrameworkElementFactory(typeof(StackPanel));
            sp.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            var n = new FrameworkElementFactory(typeof(TextBlock), "n");
            n.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name"));
            n.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0x9C, 0xDC, 0xFE)));
            var x = new FrameworkElementFactory(typeof(TextBlock));
            x.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Extra"));
            x.SetValue(TextBlock.ForegroundProperty, Viewers.Res("Dim"));
            x.SetValue(MarginProperty, new Thickness(8, 0, 0, 0));
            var v = new FrameworkElementFactory(typeof(TextBlock), "v");
            v.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Value"));
            v.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0xCE, 0x91, 0x78)));
            sp.AppendChild(n); sp.AppendChild(v); sp.AppendChild(x);
            var t = new HierarchicalDataTemplate(typeof(Row)) { VisualTree = sp, ItemsSource = new System.Windows.Data.Binding("Children") };
            var raw = new DataTrigger { Binding = new System.Windows.Data.Binding("IsRaw"), Value = true };
            raw.Setters.Add(new Setter(TextBlock.ForegroundProperty, Viewers.Res("Dim"), "v"));
            t.Triggers.Add(raw);
            _tree.ItemTemplate = t;
            var item = new Style(typeof(TreeViewItem), (Style)FindResource(typeof(TreeViewItem)));
            item.Setters.Add(new Setter(TreeViewItem.IsExpandedProperty, new System.Windows.Data.Binding("IsExpanded") { Mode = System.Windows.Data.BindingMode.TwoWay }));
            _tree.ItemContainerStyle = item;
            _tree.ItemsSource = new[] { new Row(_root, 0) };
        }
        _body.Content = _tree;
    }

    // Opens the XML tab at the line of a find-in-files hit (its record path), with the matches marked.
    public async void ShowXmlAt(string where, Regex rx)
    {
        await ShowXmlAsync();
        if (_xml is TextView tv) tv.GoTo(FindInFiles.RecordLine(_lines!, where, rx), rx);
    }

    async void ShowXml() => await ShowXmlAsync();

    List<TextView.Line>? _lines;

    async Task ShowXmlAsync()
    {
        if (_xml == null)
        {
            _body.Content = new TextBlock { Text = "Writing XML...", Foreground = Viewers.Res("Dim"), Margin = new Thickness(12) };
            var lines = await Task.Run(() => TextView.Split(Rbf.ToXml(_root)));
            _lines = lines;
            _xml = new TextView(lines, true, null);
        }
        _body.Content = _xml;
    }

    void Export(bool json)
    {
        string stem = _name.Contains('.') ? _name[.._name.LastIndexOf('.')] : _name;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = stem + (json ? ".json" : ".xml"), Filter = json ? "JSON|*.json" : "XML|*.xml",
            InitialDirectory = Settings.Shared.LastExportFolder ?? "",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        if (Extractor.RefuseInDump(Window.GetWindow(this), dlg.FileName, _ctx.DumpFolder)) return;
        File.WriteAllText(dlg.FileName, json ? Rbf.ToJson(_root) : Rbf.ToXml(_root));
        Settings.Shared.RememberExportFolder(dlg.FileName);
    }
}

// The viewer window: shows the selected file and follows the selection of the main window while it is open.
public sealed class ViewerWindow : Window
{
    readonly ContentControl _host = new();
    public ViewerWindow(Window owner)
    {
        Owner = owner; Width = 1000; Height = 760; Title = "Viewer";
        Background = Viewers.Res("Panel");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Content = new Border { Padding = new Thickness(8), Child = _host };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public void Show(string title, FrameworkElement view) { Title = title + " - Viewer"; _host.Content = view; }
}
