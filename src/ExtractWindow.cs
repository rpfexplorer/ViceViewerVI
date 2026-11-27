using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace ViceViewerVI;

// The extract window: what is extracted from where to where, a thin progress bar with counts and time left, one row per
// file (failures first, in red), and Open folder / Copy path / Close when done. Used by every extract and the drag-out.
public sealed class ExtractWindow : Window, IProgressSink, IExtractSink
{
    public sealed class Row
    {
        public string Icon { get; init; } = "";
        public string Name { get; init; } = "";
        public string Size { get; init; } = "";
        public string Status { get; init; } = "";
        public bool Failed { get; init; }
    }

    const int MaxRows = 5000;   // shortcut: rows past this are counted, not listed; raise if someone needs the full list
    readonly ObservableCollection<Row> _rows = new();
    readonly TextBlock _title = new() { FontSize = 16, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _icon = new() { Text = "", FontSize = 19, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _stats = new() { Margin = new Thickness(0, 0, 0, 2) };
    readonly TextBlock _current = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    readonly ProgressBar _bar = new() { Height = 6, Maximum = 1, Margin = new Thickness(0, 14, 0, 8) };
    readonly ListView _list = new() { MaxHeight = 320, Margin = new Thickness(0, 14, 0, 0) };
    readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
    readonly CancellationTokenSource _cts = new();
    readonly string _target;
    readonly bool _autoClose;
    IReadOnlyList<(string rel, long size)> _files = Array.Empty<(string, long)>();
    long _total, _done;
    int _finished, _failed, _index;
    string? _singlePath;
    DateTime _start = DateTime.UtcNow, _lastUi;

    public bool Succeeded { get; private set; }

    ExtractWindow(Window owner, string title, string from, string target, string? singleInfo, bool autoClose)
    {
        Owner = owner; _target = target; _autoClose = autoClose;
        Title = "Extract"; Width = 680; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false; ResizeMode = ResizeMode.NoResize;
        Background = Brush("Panel");
        SourceInitialized += (_, _) => { DarkTitleBar.Apply(this); NoMinMax(this); };

        _icon.FontFamily = (FontFamily)FindResource("IconFont"); _icon.Foreground = Brush("Accent");
        _template = title; _title.Text = string.Format(title, "files");
        var head = new DockPanel();
        DockPanel.SetDock(_icon, Dock.Left);
        head.Children.Add(_icon); head.Children.Add(_title);

        var info = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        info.ColumnDefinitions.Add(new ColumnDefinition());
        void Line(string k, string v)
        {
            int r = info.RowDefinitions.Count; info.RowDefinitions.Add(new RowDefinition());
            var a = new TextBlock { Text = k, Foreground = Brush("Dim"), Margin = new Thickness(0, 2, 0, 2) };
            var b = new TextBlock { Text = v, Foreground = Brush("Dim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
            Grid.SetRow(a, r); Grid.SetRow(b, r); Grid.SetColumn(b, 1);
            info.Children.Add(a); info.Children.Add(b);
        }
        Line("From", from);
        Line("To", target);
        if (singleInfo != null) Line("File", singleInfo);

        _bar.Template = Viewers.BarTemplate();
        _stats.Foreground = Brush("Text"); _current.Foreground = Brush("Dim");

        var gv = new GridView();
        gv.Columns.Add(new GridViewColumn { Header = "File", Width = 370, CellTemplate = RowTemplate() });
        gv.Columns.Add(new GridViewColumn { Header = "Size", Width = 90, CellTemplate = Cell("Size", HorizontalAlignment.Right) });
        gv.Columns.Add(new GridViewColumn { Header = "Status", Width = 140, CellTemplate = Cell("Status", HorizontalAlignment.Left) });
        _list.View = gv; _list.ItemsSource = _rows; _list.Background = Brush("Bg");
        _list.BorderBrush = Brush("Line"); _list.BorderThickness = new Thickness(1);
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 96 };
        cancel.Click += (_, _) => { _cts.Cancel(); _current.Text = "Cancelling..."; cancel.IsEnabled = false; };
        _buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        foreach (var c in new UIElement[] { head, info, _bar, _stats, _current, _list, _buttons }) root.Children.Add(c);
        Content = root;
        Closing += (_, e) => { if (!_finishedAll) _cts.Cancel(); };
    }
    bool _finishedAll;
    readonly string _template;

    // Runs the extraction on a thread pool thread and shows it. Returns when the work ends (the window may stay open).
    public static Task<ExtractWindow> RunAsync(Window owner, string title, string from, string target, string? singleInfo,
        Func<IProgressSink, CancellationToken, string> work, bool autoClose = false)
    {
        var w = new ExtractWindow(owner, title, from, target, singleInfo, autoClose);
        w.Show();
        var tcs = new TaskCompletionSource<ExtractWindow>();
        Task.Run(() =>
        {
            try { work(w, w._cts.Token); return (string?)null; }
            catch (OperationCanceledException) { return "cancelled"; }
            catch (Exception ex) { return ex.Message; }
        }).ContinueWith(t => w.Dispatcher.InvokeAsync(() => { w.Finish(t.Result); tcs.SetResult(w); }));
        return tcs.Task;
    }

    // Extracts a selection: the title names the file, or the count and the folder it comes from.
    public static Task<ExtractWindow> ForSelection(Window owner, ExplorerContext ctx, List<Node> sel, string target, bool raw, bool autoClose = false)
    {
        string root = Path.GetFileName(ctx.DumpFolder.TrimEnd('\\', '/'));
        string Where(Node? n) => n == null || n.Address.Length == 0 ? root : root + "/" + n.Address;
        string title, from; string? info = null;
        if (sel.Count == 1 && sel[0] is EntryNode or LocalFileNode)
        {
            var n = sel[0];
            title = "Extracting " + n.Name; from = Where(n.Parent);
            info = $"{n.TypeText}  ·  {SizeConverter.Format(raw && n.OnDiskSize is long d ? d : n.Size ?? 0)}  ·  {(raw ? "raw, as stored" : "decoded")}";
        }
        else
        {
            title = "Extracting {0} from " + (sel.Count == 1 ? sel[0].Name : Where(sel[0].Parent));
            from = sel.Count == 1 ? Where(sel[0]) : Where(sel[0].Parent);
        }
        if (raw) title += " (raw)";
        return RunAsync(owner, title, from, target, info, (p, ct) => Extractor.Run(ctx, sel, target, raw, p, ct), autoClose);
    }

    // ------------------------------------------------------------ IExtractSink / IProgressSink (worker thread)

    public void Begin(IReadOnlyList<(string rel, long size)> files, long totalBytes)
    {
        _files = files; _total = totalBytes; _start = DateTime.UtcNow;
        Dispatcher.BeginInvoke(() =>
        {
            if (files.Count > 1) { ResizeMode = ResizeMode.CanResize; MinHeight = 360; NoMinMax(this); }   // the list may need room
            _title.Text = string.Format(_template, Files(files.Count));
            UpdateStats(force: true);
        });
    }

    public void Bytes(int index, long doneBytes)
    {
        _index = index; _done = doneBytes;
        if ((DateTime.UtcNow - _lastUi).TotalMilliseconds < 120) return;
        _lastUi = DateTime.UtcNow;
        Dispatcher.BeginInvoke(() => UpdateStats(false));
    }

    public void FileDone(int index, string path, string? error)
    {
        Interlocked.Increment(ref _finished);
        if (error != null) Interlocked.Increment(ref _failed);
        if (_files.Count == 1 && error == null) _singlePath = path;
        var (rel, size) = _files[index];
        var row = new Row
        {
            Name = rel, Size = SizeConverter.Format(size), Failed = error != null,
            Status = error == null ? "written" : "failed: " + error, Icon = error == null ? "" : "",
        };
        Dispatcher.BeginInvoke(() =>
        {
            if (row.Failed) _rows.Insert(0, row);                       // failures first
            else if (_rows.Count < MaxRows) _rows.Add(row);
            UpdateStats(false);
        });
    }

    public void Report(double fraction, string text)
    {
        if (_files.Count == 0) Dispatcher.BeginInvoke(() => _current.Text = text);   // "Listing the files..."
    }

    public void Log(string line) { }   // failures come through FileDone

    // ------------------------------------------------------------ UI thread

    void UpdateStats(bool force)
    {
        int n = _files.Count;
        _bar.Value = _total > 0 ? (double)_done / _total : n > 0 ? (double)_finished / n : 0;
        var parts = new List<string>();
        if (n > 1) parts.Add($"{_finished:N0} of {Files(n)}");
        parts.Add($"{SizeConverter.Format(_done)} of {SizeConverter.Format(_total)}");
        double secs = (DateTime.UtcNow - _start).TotalSeconds;
        if (_done > 0 && secs > 1 && _done < _total) parts.Add(TimeLeft((_total - _done) / (_done / secs)));
        _stats.Text = string.Join("  ·  ", parts);
        if (n > 0 && _index < n && !_finishedAll) _current.Text = "Writing " + _files[_index].rel;
    }

    void Finish(string? stopped)
    {
        _finishedAll = true;
        int n = _files.Count, ok = _finished - _failed;
        bool good = stopped == null && _failed == 0;
        Succeeded = good;
        _icon.Text = good ? "" : "";
        _icon.Foreground = good ? new SolidColorBrush(Color.FromRgb(0x3F, 0xB9, 0x50)) : new SolidColorBrush(Color.FromRgb(0xE5, 0x53, 0x4B));
        _title.Text = stopped == "cancelled" ? $"Cancelled after {Files(ok)}"
            : stopped != null ? "Extraction stopped"
            : _failed > 0 ? $"Extracted {Files(ok)}, {_failed:N0} failed"
            : $"Extracted {Files(ok)}";
        _bar.Value = 1;
        UpdateStats(true);
        _current.Text = stopped != null && stopped != "cancelled" ? stopped
            : _rows.Count < ok ? $"The list shows the first {MaxRows:N0} files." : "";
        _current.Foreground = stopped != null && stopped != "cancelled" ? Red : Brush("Dim");
        if (n == 0 && stopped == null) _current.Text = "There was nothing to extract.";
        if (_current.Text.Length == 0) _current.Visibility = Visibility.Collapsed;

        if (_autoClose && good) { Close(); return; }
        _buttons.Children.Clear();
        var open = new Button { Content = "Open folder", Style = (Style)FindResource("AccentButton"), IsDefault = true, MinWidth = 120 };
        open.Click += (_, _) => OpenFolder();
        var copy = new Button { Content = "Copy path", MinWidth = 96 };
        copy.Click += (_, _) => Clipboard.SetText(_singlePath ?? _target);
        var close = new Button { Content = "Close", IsCancel = true, MinWidth = 96 };
        close.Click += (_, _) => Close();
        _buttons.Children.Add(open); _buttons.Children.Add(copy); _buttons.Children.Add(close);
        open.Focus();
    }

    void OpenFolder()
    {
        try
        {
            if (_singlePath != null && File.Exists(_singlePath))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_singlePath}\"");
            else if (Directory.Exists(_target))
                System.Diagnostics.Process.Start("explorer.exe", $"\"{_target}\"");
        }
        catch { }
    }

    public static string Files(int n) => n == 1 ? "1 file" : $"{n:N0} files";

    static string TimeLeft(double s) =>
        double.IsNaN(s) || double.IsInfinity(s) ? "" : s < 60 ? $"{Math.Max(1, (int)s)} s left" : s < 3600 ? $"{(int)(s / 60)} min {(int)(s % 60)} s left" : $"{s / 3600:F1} h left";

    static readonly SolidColorBrush Red = new(Color.FromRgb(0xF0, 0xA8, 0xA3));
    Brush Brush(string key) => (Brush)FindResource(key);

    DataTemplate RowTemplate()
    {
        var sp = new FrameworkElementFactory(typeof(StackPanel));
        sp.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var ic = new FrameworkElementFactory(typeof(TextBlock));
        ic.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Icon"));
        ic.SetValue(TextBlock.FontFamilyProperty, (FontFamily)FindResource("IconFont"));
        ic.SetValue(TextBlock.ForegroundProperty, Brush("Dim"));
        ic.SetValue(MarginProperty, new Thickness(0, 0, 8, 0));
        ic.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var tx = new FrameworkElementFactory(typeof(TextBlock));
        tx.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name"));
        tx.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Name"));
        tx.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        sp.AppendChild(ic); sp.AppendChild(tx);
        var dt = new DataTemplate { VisualTree = sp };
        dt.Triggers.Add(FailedTrigger(tx));
        return dt;
    }

    DataTemplate Cell(string prop, HorizontalAlignment align)
    {
        var tx = new FrameworkElementFactory(typeof(TextBlock));
        tx.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(prop));
        tx.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(prop));
        tx.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        tx.SetValue(TextBlock.TextAlignmentProperty, align == HorizontalAlignment.Right ? TextAlignment.Right : TextAlignment.Left);
        tx.SetValue(MinWidthProperty, 70.0);
        tx.SetValue(TextBlock.ForegroundProperty, Brush("Dim"));
        var dt = new DataTemplate { VisualTree = tx };
        dt.Triggers.Add(FailedTrigger(tx));
        return dt;
    }

    static DataTrigger FailedTrigger(FrameworkElementFactory target)
    {
        target.Name ??= "t" + Guid.NewGuid().ToString("N")[..6];
        var tr = new DataTrigger { Binding = new System.Windows.Data.Binding("Failed"), Value = true };
        tr.Setters.Add(new Setter(TextBlock.ForegroundProperty, Red, target.Name));
        return tr;
    }

    // ------------------------------------------------------------ no minimize / maximize buttons

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    public static void NoMinMax(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        SetWindowLong(h, -16, GetWindowLong(h, -16) & ~0x00030000);   // GWL_STYLE without WS_MINIMIZEBOX | WS_MAXIMIZEBOX
    }
}
