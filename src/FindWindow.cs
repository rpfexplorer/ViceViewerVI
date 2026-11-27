using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ViceViewerVI;

// Find in files: the text, the options, the scope (this folder, this archive with its nested archives, or the whole
// dump), then results streaming in (file, line or record path, a snippet with the match marked). Double-click opens
// the file in the viewer at the match.
public sealed class FindWindow : Window
{
    public sealed class Row
    {
        public FindHit Hit { get; init; } = null!;
        public string File => Hit.Address;
        public string At => Hit.Kind == "text" ? Hit.Line.ToString("N0") : Hit.Where;
    }

    readonly ExplorerContext _ctx;
    readonly Func<FindHit, Regex, Task> _open;
    readonly TextBox _query = new() { Margin = new Thickness(0, 0, 8, 0) };
    readonly CheckBox _case = new() { Content = "Match case", Margin = new Thickness(0, 0, 14, 0) };
    readonly CheckBox _word = new() { Content = "Whole word", Margin = new Thickness(0, 0, 14, 0) };
    readonly CheckBox _regex = new() { Content = "Regex", Margin = new Thickness(0, 0, 14, 0) };
    readonly ComboBox _scope = new() { MinWidth = 420 };
    readonly Button _go = new() { Content = "Find", MinWidth = 90 };
    readonly ProgressBar _bar = new() { Height = 6, Maximum = 1, Margin = new Thickness(0, 10, 0, 6) };
    readonly TextBlock _stats = new();
    readonly ListView _list = new();
    readonly ObservableCollection<Row> _rows = new();
    readonly ConcurrentQueue<FindHit> _incoming = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly List<Node> _scopes;
    CancellationTokenSource? _cts;
    FindStats? _st;
    Regex? _rx;

    // scopes: the choices, first the default (folder, archive, dump); labels name them
    public FindWindow(Window owner, ExplorerContext ctx, List<(string label, Node node)> scopes, int pick, Func<FindHit, Regex, Task> open)
    {
        Owner = owner; _ctx = ctx; _open = open; _scopes = scopes.Select(s => s.node).ToList();
        Title = "Find in files"; Width = 1100; Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Viewers.Res("Panel");
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

        var root = new DockPanel { Margin = new Thickness(16) };
        var top = new DockPanel();
        _query.Style = (Style)FindResource("SearchField"); _query.Tag = "Text to find in the files";
        _go.Style = (Style)FindResource("AccentButton"); _go.Foreground = Brushes.White;
        DockPanel.SetDock(_go, Dock.Right);
        top.Children.Add(_go); top.Children.Add(_query);
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);

        var opts = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var c in new[] { _case, _word, _regex }) { c.VerticalAlignment = VerticalAlignment.Center; opts.Children.Add(c); }
        opts.Children.Add(new TextBlock { Text = "In", Foreground = Viewers.Res("Dim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0) });
        foreach (var (label, _) in scopes) _scope.Items.Add(label);
        _scope.SelectedIndex = pick;
        opts.Children.Add(_scope);
        DockPanel.SetDock(opts, Dock.Top); root.Children.Add(opts);

        _bar.Template = Viewers.BarTemplate();
        DockPanel.SetDock(_bar, Dock.Top); root.Children.Add(_bar);
        _stats.Foreground = Viewers.Res("Dim"); _stats.Margin = new Thickness(0, 0, 0, 10);
        _stats.Text = "Searches text, XML and meta files, RBF0 and PSO records (names and values) and fxdb effect and program names.";
        DockPanel.SetDock(_stats, Dock.Top); root.Children.Add(_stats);

        var gv = new GridView();
        gv.Columns.Add(new GridViewColumn { Header = "File", Width = 430, DisplayMemberBinding = new System.Windows.Data.Binding("File") });
        gv.Columns.Add(new GridViewColumn { Header = "Line or record", Width = 170, DisplayMemberBinding = new System.Windows.Data.Binding("At") });
        var snip = new FrameworkElementFactory(typeof(SnippetText));
        snip.SetBinding(SnippetText.HitProperty, new System.Windows.Data.Binding("Hit"));
        gv.Columns.Add(new GridViewColumn { Header = "Match", Width = 440, CellTemplate = new DataTemplate { VisualTree = snip } });
        _list.View = gv; _list.ItemsSource = _rows; _list.Background = Viewers.Res("Bg");
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        _list.MouseDoubleClick += (_, _) => OpenSelected();
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { OpenSelected(); e.Handled = true; } };
        root.Children.Add(_list);
        Content = root;

        _go.Click += (_, _) => { if (_cts != null) _cts.Cancel(); else Start(); };
        _query.KeyDown += (_, e) => { if (e.Key == Key.Enter && _cts == null) { Start(); e.Handled = true; } };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { if (_cts != null) _cts.Cancel(); else Close(); } };
        Closed += (_, _) => _cts?.Cancel();
        _timer.Tick += (_, _) => Drain();
        Loaded += (_, _) => _query.Focus();
    }


    public async void Start()
    {
        if (_query.Text.Length == 0 || _cts != null) return;
        try { _rx = FindInFiles.Build(_query.Text, _case.IsChecked == true, _word.IsChecked == true, _regex.IsChecked == true); }
        catch (ArgumentException ex) { _stats.Text = "Not a valid regex: " + ex.Message; return; }
        var scope = _scopes[Math.Max(0, _scope.SelectedIndex)];
        _rows.Clear(); _incoming.Clear();
        _st = new FindStats(); _cts = new CancellationTokenSource();
        _go.Content = "Cancel"; _bar.Value = 0;
        _timer.Start();
        string end;
        var st = _st; var rx = _rx; var ct = _cts.Token;
        try
        {
            await Task.Run(() => FindInFiles.Run(_ctx, scope, rx, st, _incoming.Enqueue, ct));
            end = "Done";
        }
        catch (OperationCanceledException) { end = "Cancelled"; }
        catch (Exception ex) { end = "Stopped: " + ex.Message; }
        _timer.Stop();
        Drain();
        _stats.Text = end + ": " + _stats.Text;
        _cts = null; _go.Content = "Find";
    }

    void Drain()
    {
        if (_st is not { } st) return;
        int n = 0;
        while (n < 5000 && _incoming.TryDequeue(out var h)) { _rows.Add(new Row { Hit = h }); n++; }
        _bar.Value = st.Total == 0 ? 0 : (double)st.Done / st.Total;
        _stats.Text = st.Listing ? $"Listing the files... {st.Skipped:N0} skipped by type so far"
            : $"{st.Done:N0} of {st.Total:N0} files  ·  {st.Bytes / 1048576.0:N1} MB read  ·  {st.Matches:N0} matches" +
              (st.Capped ? $" (listing the first {FindInFiles.MaxHitsPerFile:N0} per file, {FindInFiles.MaxHits:N0} in all)" : "") +
              $"  ·  {st.Skipped:N0} files skipped by type (textures, models, audio, movies, binaries)" +
              (st.Failed > 0 ? $"  ·  {st.Failed:N0} could not be read" : "") + $"  ·  {st.Clock.Elapsed.TotalSeconds:F1} s";
    }

    void OpenSelected() { if (_list.SelectedItem is Row r && _rx != null) _ = _open(r.Hit, _rx); }
}

// A result's snippet with the match marked.
public sealed class SnippetText : TextBlock
{
    public static readonly DependencyProperty HitProperty = DependencyProperty.Register(nameof(Hit), typeof(FindHit), typeof(SnippetText),
        new PropertyMetadata(null, (o, _) => ((SnippetText)o).Update()));
    public FindHit? Hit { get => (FindHit?)GetValue(HitProperty); set => SetValue(HitProperty, value); }
    public static readonly Brush Mark = Frozen(Color.FromArgb(0xB0, 0xC8, 0x8A, 0x10));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public SnippetText() { TextTrimming = TextTrimming.CharacterEllipsis; FontFamily = new FontFamily("Consolas"); }

    void Update()
    {
        Inlines.Clear();
        if (Hit is not { } h) return;
        string s = h.Snippet;
        int a = Math.Clamp(h.At, 0, s.Length), b = Math.Clamp(h.At + h.Len, a, s.Length);
        Inlines.Add(new Run(s[..a]));
        Inlines.Add(new Run(s[a..b]) { Background = Mark, Foreground = Brushes.White });
        Inlines.Add(new Run(s[b..]));
        ToolTip = s;
    }
}
