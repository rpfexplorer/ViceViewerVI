using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ViceViewerVI.Core;

namespace ViceViewerVI;

public partial class MainWindow : Window
{
    public static readonly RoutedCommand FocusAddress = new(), PasteAddress = new(), FocusSearch = new(),
        GoBack = new(), GoForward = new(), GoUp = new(), Refresh = new(), ZoomIn = new(), ZoomOut = new(), ZoomReset = new(), FindFiles = new();

    Settings _settings = Settings.Shared;
    ExplorerContext? _ctx;
    Node? _root, _current;
    readonly Stack<Node> _back = new(), _fwd = new();
    ListCollectionView? _view;
    SearchIndex? _index;
    CancellationTokenSource? _searchCts;
    readonly SearchResultsNode _results = new();
    string _sortKey = "Name"; bool _sortDesc;

    readonly string? _startFolder;

    // folder: from the command line (skips the start screen).
    public MainWindow(string? folder = null)
    {
        _startFolder = folder;
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Resources.Add("BoolVis", new BooleanToVisibilityConverter());
        InitializeComponent();
        CommandBindings.Add(new CommandBinding(FocusAddress, (_, _) => ShowAddressBox()));
        CommandBindings.Add(new CommandBinding(PasteAddress, (_, _) => PasteAddress_Click(this, new RoutedEventArgs())));
        CommandBindings.Add(new CommandBinding(FocusSearch, (_, _) => { SearchBox.Focus(); SearchBox.SelectAll(); }));
        CommandBindings.Add(new CommandBinding(GoBack, (_, _) => Back_Click(this, new RoutedEventArgs())));
        CommandBindings.Add(new CommandBinding(GoForward, (_, _) => Forward_Click(this, new RoutedEventArgs())));
        CommandBindings.Add(new CommandBinding(GoUp, (_, _) => Up_Click(this, new RoutedEventArgs())));
        CommandBindings.Add(new CommandBinding(Refresh, (_, _) => Refresh_Click(this, new RoutedEventArgs())));
        CommandBindings.Add(new CommandBinding(ZoomIn, (_, _) => ZoomStep(1)));
        CommandBindings.Add(new CommandBinding(ZoomOut, (_, _) => ZoomStep(-1)));
        CommandBindings.Add(new CommandBinding(ZoomReset, (_, _) => ZoomStep(0)));
        CommandBindings.Add(new CommandBinding(FindFiles, (_, _) => OpenFind(null)));
        foreach (var (key, cmd) in new[] { (Key.OemPlus, ZoomIn), (Key.Add, ZoomIn), (Key.OemMinus, ZoomOut), (Key.Subtract, ZoomOut), (Key.D0, ZoomReset), (Key.NumPad0, ZoomReset) })
            InputBindings.Add(new KeyBinding(cmd, key, ModifierKeys.Control));
        ApplyZoom();
        PhysicalMenu.IsChecked = _settings.ShowPhysical; DiskFolderNode.MergeConcat = !_settings.ShowPhysical;
        foreach (var c in Formats.Categories) CategoryBox.Items.Add(c);
        CategoryBox.SelectedIndex = 0;
        var ver = typeof(MainWindow).Assembly.GetName().Version!;
        StatusApp.Text = $"Vice Viewer VI {ver.Major}.{ver.Minor}";
        UpdateSortArrows();
        Loaded += async (_, _) =>
        {
            string? f = _startFolder ?? _settings.DumpFolder;
            if (f == null) ShowStart(null);
            else await TryOpenAsync(f);
        };
        Closed += (_, _) => { _index?.Cancel(); DragOut.Cleanup(); };
    }

    // ---------------------------------------------------------------- opening the dump

    async Task OpenDumpAsync(string dump)
    {
        StatusText.Text = "Reading the key table and white-box tables from eboot.bin...";
        _index?.Cancel();
        if (!GameFs.DirectoryExists(dump)) { EmptyText.Text = $"The dump {dump} does not exist. File > Open dump folder."; StatusText.Text = ""; return; }
        string eboot = _settings.EbootPath(dump);
        try
        {
            var crypto = await Task.Run(() => new CryptoContext(new Eboot(eboot)));
            var names = new NameDictionary();
            await Task.Run(names.LoadBuiltIn);
            _ctx = new ExplorerContext(crypto, names, dump);
            StatusRight.Text = $"{crypto.Eboot.Keys.Count} keys from {Path.GetFileName(eboot)}, {names.Count:N0} name hashes known";
        }
        catch (Exception ex)
        {
            EmptyText.Text = $"Cannot use {eboot}:\n{ex.Message}\n\nFile > Use another eboot.bin, or open another dump folder.";
            StatusText.Text = "";
            return;
        }
        EmptyText.Text = "";
        _root = new DiskFolderNode(_ctx, dump, null, Path.GetFileName(dump.TrimEnd('\\', '/')));
        Tree.ItemsSource = new[] { _root };
        _back.Clear(); _fwd.Clear();
        await NavigateAsync(_root, false);
        _root.IsExpanded = true;
        _index = new SearchIndex(_ctx);
        _index.Progress += () => Dispatcher.BeginInvoke(() => IndexText.Text = _index.ProgressText);
        _index.Start();
    }

    // ---------------------------------------------------------------- navigation

    async Task NavigateAsync(Node n, bool history = true, string? select = null)
    {
        if (history && _current != null && _current != n) { _back.Push(_current); _fwd.Clear(); }
        _current = n;
        StatusText.Text = n is ArchiveNode an && !an.Loaded ? $"Opening {n.Name}..." : "";
        await n.EnsureLoadedAsync();
        if (_current != n) return;
        _view = new ListCollectionView(n.Items);
        ApplyFilterAndSort();
        List.ItemsSource = _view;
        EmptyText.Text = n.LoadProblem != null
            ? $"{n.Name} cannot be opened: {n.LoadProblem}"
            : n.Items.Count == 0 ? "This folder is empty." : "";
        CrumbList.ItemsSource = Chain(n);
        BackBtn.IsEnabled = _back.Count > 0; FwdBtn.IsEnabled = _fwd.Count > 0; UpBtn.IsEnabled = n.Parent != null;
        Title = n.Address == "" ? "Vice Viewer VI" : $"Vice Viewer VI - {n.Address}";
        ListTitle.Text = n.Name;
        if (select != null)
        {
            var it = n.Child(select);
            if (it != null) { List.SelectedItem = it; List.ScrollIntoView(it); List.Focus(); }
        }
        UpdateStatus();
        ShowDetails();
    }

    static List<Node> Chain(Node n)
    {
        var l = new List<Node>();
        for (Node? x = n; x != null; x = x.Parent) l.Add(x);
        l.Reverse();
        return l;
    }

    void ApplyFilterAndSort()
    {
        if (_view == null) return;
        string f = FilterBox.Text.Trim();
        _view.Filter = f.Length == 0 ? null : o => ((Node)o).Name.Contains(f, StringComparison.OrdinalIgnoreCase);
        _view.CustomSort = new NodeSorter(_sortKey, _sortDesc);
    }

    void UpdateStatus()
    {
        int shown = _view?.Count ?? 0, sel = List.SelectedItems.Count;
        long selSize = List.SelectedItems.Cast<Node>().Sum(x => x.Size ?? 0);
        var sb = new StringBuilder($"{shown:N0} items shown");
        if (_current != null && _view != null && shown != _current.Items.Count) sb.Append($" (of {_current.Items.Count:N0})");
        sb.Append(sel == 0 ? " | No selected items" : $" | {sel:N0} selected, {SizeConverter.Format(selSize)}");
        if (_current is ArchiveNode { Archives.Count: > 0 } an)
        {
            var all = an.Archives.SelectMany(a => a.Entries).ToList();
            int named = all.Count(e => e.NameHash is ulong h && _ctx!.Names.Contains(h));
            sb.Append($" | archive: {all.Count:N0} entries, {named:N0} named");
        }
        StatusText.Text = sb.ToString();
        ListCount.Text = shown == 1 ? "1 item" : $"{shown:N0} items";
    }

    // The columns fit the list: Name and Name source share what the fixed columns leave.
    void List_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (List.View is not GridView g) return;
        double fixedW = g.Columns.Where(c => c != ColName && c != ColSource).Sum(c => c.ActualWidth);
        double rest = Math.Max(320, List.ActualWidth - fixedW - SystemParameters.VerticalScrollBarWidth - 16);
        ColName.Width = Math.Floor(rest * 0.55);
        ColSource.Width = Math.Floor(rest * 0.45);
    }

    async void Home_Click(object sender, RoutedEventArgs e)
    {
        if (_root == null) return;
        await NavigateAsync(_root); ExpandTreeTo(_root);
    }

    static readonly Dictionary<string, string> SortKeys = new()
    {
        ["Name"] = "Name", ["Type"] = "Type", ["Size"] = "Size", ["On disk"] = "OnDisk", ["Modified"] = "Modified",
        ["Attributes"] = "Attr", ["Name source"] = "Source",
    };
    static string HeaderName(GridViewColumn c) => ((string)c.Header).TrimEnd(' ', '▴', '▾');

    void UpdateSortArrows()
    {
        if (List.View is not GridView g) return;
        foreach (var c in g.Columns)
        {
            string h = HeaderName(c);
            c.Header = SortKeys[h] == _sortKey ? h + (_sortDesc ? "  ▾" : "  ▴") : h;
        }
    }

    async Task<bool> GoToAddressAsync(string address)
    {
        if (_root == null) return false;
        address = address.Trim().Trim('"').Replace('\\', '/');
        var parts = address.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 0 && string.Equals(parts[0], _root.Name, StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
        Node n = _root;
        for (int i = 0; i < parts.Count; i++)
        {
            await n.EnsureLoadedAsync();
            // "<x>_concat.rpf" in an address finds the merged "<x>.rpf", and the other way round
            var c = n.Child(parts[i]) ?? (n == _root ? n.Child(Walk.Logical(parts[i])) ?? n.Child(parts[i].Replace(".rpf", "_concat.rpf", StringComparison.OrdinalIgnoreCase)) : null);
            if (c == null)
            {
                MessageBox.Show(this, $"Not found: '{parts[i]}' in {(n.Address == "" ? n.Name : n.Address)}.", "Vice Viewer VI");
                await NavigateAsync(n);
                return false;
            }
            if (!c.IsContainer && i == parts.Count - 1) { await NavigateAsync(n, true, c.Name); ExpandTreeTo(n); return true; }
            n = c;
        }
        await NavigateAsync(n);
        ExpandTreeTo(n);
        return true;
    }

    void ExpandTreeTo(Node n)
    {
        for (Node? p = n.Parent; p != null; p = p.Parent) p.IsExpanded = true;
        _syncingTree = true; n.IsSelected = true; _syncingTree = false;
    }

    bool _syncingTree;
    async void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_syncingTree || e.NewValue is not Node n || n is Placeholder || n == _current) return;
        await NavigateAsync(n);
    }

    async void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_back.Count == 0) return;
        var to = _back.Pop(); if (_current != null) _fwd.Push(_current);
        await NavigateAsync(to, false); ExpandTreeTo(to);
    }

    async void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (_fwd.Count == 0) return;
        var to = _fwd.Pop(); if (_current != null) _back.Push(_current);
        await NavigateAsync(to, false); ExpandTreeTo(to);
    }

    async void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_current?.Parent is not { } p) return;
        string from = _current.Name;
        await NavigateAsync(p, true, from); ExpandTreeTo(p);
    }

    async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_current != null) await NavigateAsync(_current, false);
    }

    async void Crumb_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is Node n) { await NavigateAsync(n); ExpandTreeTo(n); }
        e.Handled = true;
    }

    void Crumbs_MouseDown(object sender, MouseButtonEventArgs e) => ShowAddressBox();

    void ShowAddressBox()
    {
        AddressBox.Text = _current?.Address is { Length: > 0 } a ? a : _root?.Name ?? "";
        AddressBox.Visibility = Visibility.Visible; Crumbs.Visibility = Visibility.Hidden;
        AddressBox.Focus(); AddressBox.SelectAll();
    }

    void HideAddressBox() { AddressBox.Visibility = Visibility.Collapsed; Crumbs.Visibility = Visibility.Visible; }

    async void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { string a = AddressBox.Text; HideAddressBox(); await GoToAddressAsync(a); e.Handled = true; }
        else if (e.Key == Key.Escape) { HideAddressBox(); List.Focus(); e.Handled = true; }
    }

    void AddressBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => HideAddressBox();

    // ---------------------------------------------------------------- list

    IEnumerable<Node> Selected() => List.SelectedItems.Cast<Node>().ToList();

    async void List_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListViewItem { Content: Node n })
            await OpenNode(n);
    }

    async Task OpenNode(Node n)
    {
        if (n is SearchResultNode r) { await GoToAddressAsync(r.Target); return; }
        if (n.IsContainer) { await NavigateAsync(n); ExpandTreeTo(n); }
        else OpenViewer(n);
    }

    async void Open_Click(object sender, RoutedEventArgs e) { if (List.SelectedItem is Node n) await OpenNode(n); }

    async void List_KeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift),
             alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Back) { Up_Click(this, e); e.Handled = true; }
        else if (key == Key.Enter && alt) { Properties_Click(this, e); e.Handled = true; }
        else if (key == Key.Enter && List.SelectedItem is Node n) { await OpenNode(n); e.Handled = true; }
        else if (key == Key.E && ctrl) { Extract_Click(this, e); e.Handled = true; }
        else if (key == Key.C && ctrl && shift) { CopyAddress_Click(this, e); e.Handled = true; }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Backspace goes up unless a text box has the focus.
        if (e.Key == Key.Back && Keyboard.FocusedElement is not TextBox) { Up_Click(this, e); e.Handled = true; return; }
        base.OnPreviewKeyDown(e);
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e) { UpdateStatus(); ShowDetails(); }

    void Filter_TextChanged(object sender, TextChangedEventArgs e) { ApplyFilterAndSort(); UpdateStatus(); }

    void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } col }) return;
        string key = SortKeys[HeaderName(col)];
        _sortDesc = key == _sortKey && !_sortDesc;
        _sortKey = key;
        UpdateSortArrows();
        ApplyFilterAndSort();
    }

    void SelectAll_Click(object sender, RoutedEventArgs e) => List.SelectAll();

    // ---------------------------------------------------------------- details and hex

    CancellationTokenSource? _hexCts;
    ViewerWindow? _viewer;

    // The selection's bytes (decoded), up to max; null when the node is no file.
    static byte[]? ReadNode(Node n, long max)
    {
        switch (n)
        {
            case EntryNode en: return en.Entry.Archive.ReadDecoded(en.Entry, max);
            case VirtualItemNode vi: { var b = vi.Read(); return b.Length > max ? b[..(int)max] : b; }
            case LocalFileNode lf:
            {
                using var f = GameFs.OpenRead(lf.FullPath);
                var b = new byte[(int)Math.Min(max, f.Length)];
                f.ReadExactly(b);
                return b;
            }
            default: return null;
        }
    }

    static long NodeSize(Node n) => n switch { EntryNode en => en.Entry.Size, LocalFileNode lf => lf.Size ?? 0, VirtualItemNode vi => vi.Size ?? 0, _ => 0 };

    void ShowDetails()
    {
        var n = List.SelectedItem as Node ?? _current;
        DetailsList.ItemsSource = n == null ? null : Details(n);
        _hexCts?.Cancel();
        HexBox.Text = "";
        PreviewContent.Content = null; PreviewContent.Visibility = Visibility.Collapsed; HexBox.Visibility = Visibility.Visible;
        PreviewTitle.Text = "HEX (FIRST 4 KIB)"; OpenViewerBtn.Visibility = Visibility.Collapsed;
        if (List.SelectedItem is not (EntryNode or LocalFileNode or VirtualItemNode) || _ctx == null) return;
        var node = (Node)List.SelectedItem;
        var cts = _hexCts = new CancellationTokenSource();
        var ctx = _ctx;
        long size = NodeSize(node);
        var ui = TaskScheduler.FromCurrentSynchronizationContext();
        Task.Run(() =>
        {
            if (node is VirtualItemNode { ViewKind: { } vk }) return ("", vk);   // no hex: its bytes are made on demand
            byte[] head;
            try { head = ReadNode(node, 4096)!; }
            catch (Exception ex) { return ("Cannot read: " + ex.Message, (string?)null); }
            string hex = Hex.Dump(head, 0) + (size > 4096 ? $"\n(first 4 KiB of {size:N0} bytes)" : "");
            return (hex, KindOf(node, head));
        }, cts.Token).ContinueWith(t =>
        {
            if (cts.IsCancellationRequested || t.IsCanceled) return;
            var (hex, kind) = t.Result;
            if (HexMenu.IsChecked) HexBox.Text = hex;
            if (kind != null && (size <= Viewers.MaxBytes || kind == "model" || node is VirtualItemNode { ViewKind: not null }))
            {
                OpenViewerBtn.Visibility = Visibility.Visible;
                PreviewTitle.Text = "PREVIEW";
                HexBox.Text = "Loading the preview...";
                _ = LoadViewAsync(node, kind, ctx, cts.Token, v => { PreviewContent.Content = v; PreviewContent.Visibility = Visibility.Visible; HexBox.Visibility = Visibility.Collapsed; });
                if (_viewer != null && _viewerNode != node) OpenViewer(node);   // not when a find hit opened it already
            }
        }, ui);
    }

    // drawables and fragments open in the model view, characters' kits (type 113) in the outfit view; other files by their bytes
    static string? KindOf(Node n, byte[] head) => n is EntryNode { Entry.ResType: 2 or 3 } ? "model" : n is EntryNode { Entry.ResType: 113 } ? "outfit" : Viewers.Kind(n.Name, head);

    // Reads and parses on a worker thread, then builds the view on the UI thread; a failure shows its message.
    static async Task LoadViewAsync(Node node, string kind, ExplorerContext ctx, CancellationToken ct, Action<FrameworkElement> show)
    {
        Func<FrameworkElement> build;
        try
        {
            build = await Task.Run(() =>
            {
                if (node is VirtualItemNode { Tag: TextureRef tr }) return () => new TextureView(tr, ctx.DumpFolder);
                if (node is VirtualItemNode { Tag: SoundRef sr }) return () => new AudioView(sr, node.Name);
                if (node is VirtualItemNode { Tag: Drawable dd }) return () => new ModelView(dd, node.Name, ctx);
                if (kind == "model" && node is EntryNode { Entry: var me })
                {
                    var dr = ModelReader.Read(me.Archive.ReadDecoded(me), me.VirtSize, me.ResType, ctx.Names.Joaat)[0];
                    return () => new ModelView(dr, node.Name, ctx);
                }
                if (kind == "outfit" && node is EntryNode { Entry: var ke })
                {
                    var kit = new PsoResource(ke.Archive.ReadDecoded(ke));
                    var outfits = Outfits.List(kit);
                    if (outfits.Count > 0) return () => new OutfitView(kit, outfits, ctx);
                    kind = "pso";   // a type 113 resource without outfits: its structures
                }
                var data = ReadNode(node, Viewers.MaxBytes)!;
                return Viewers.Prepare(kind, node.Name, data, ctx, data.Length < NodeSize(node));
            }, ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { build = () => new TextBlock { Text = "Cannot show this file: " + ex.Message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) }; }
        if (!ct.IsCancellationRequested) show(build());
    }

    void OpenViewer_Click(object sender, RoutedEventArgs e) { if (List.SelectedItem is Node n) OpenViewer(n); }

    Node? _viewerNode;   // what the viewer shows or is loading

    void OpenViewer(Node n, Action<FrameworkElement>? after = null)
    {
        if (_ctx == null || n is not (EntryNode or LocalFileNode or VirtualItemNode)) return;
        string? kind = (n as VirtualItemNode)?.ViewKind;
        if (kind == null)
        {
            byte[] head;
            try { head = ReadNode(n, 4096)!; } catch { return; }
            kind = KindOf(n, head);
        }
        if (kind == null) { ShowProperties(n); return; }
        if (_viewer == null)
        {
            _viewer = new ViewerWindow(this);
            _viewer.Closed += (_, _) => { _viewer = null; _viewerNode = null; };
            _viewer.Show();
        }
        var w = _viewer; _viewerNode = n;
        w.Show(n.Name, new TextBlock { Text = "Loading...", Margin = new Thickness(8) });
        _ = LoadViewAsync(n, kind, _ctx, CancellationToken.None, v => { if (_viewer == w) { w.Show(n.Name, v); after?.Invoke(v); } });
    }

    // ---------------------------------------------------------------- find in files

    void FindInFiles_Click(object sender, RoutedEventArgs e) => OpenFind(null);
    void FindHere_Click(object sender, RoutedEventArgs e) => OpenFind(List.SelectedItem is Node { IsContainer: true } n ? n : null);

    // Scopes: the selected folder or archive (right-click), this folder, this archive with its nested archives, the dump.
    public FindWindow? OpenFind(Node? selected)
    {
        if (_ctx == null || _root == null) return null;
        var here = _current is null or SearchResultsNode ? _root : _current;
        Node? arch = null;
        for (Node? p = here; p != null; p = p.Parent) if (p is ArchiveNode) { arch = p; break; }
        string A(Node n) => n == _root ? _root.Name : n.Address;
        var scopes = new List<(string, Node)>();
        if (selected != null && selected != here) scopes.Add(($"{(selected is ArchiveNode ? "Archive" : "Folder")}: {A(selected)}", selected));
        scopes.Add(($"This folder: {A(here)}", here));
        if (arch != null && arch != here) scopes.Add(($"This archive: {A(arch)} (with its nested archives)", arch));
        if (here != _root) scopes.Add(($"The whole dump: {_root.Name}", _root));
        var w = new FindWindow(this, _ctx, scopes, 0, OpenFindHitAsync);
        w.Show();
        return w;
    }

    // Goes to the hit's file and opens it in the viewer at the match (text: the line; records: the XML tab at the record).
    async Task OpenFindHitAsync(FindHit h, System.Text.RegularExpressions.Regex rx)
    {
        if (!await GoToAddressAsync(h.Address) || h.Kind == "fxdb" || List.SelectedItem is not Node n) return;
        OpenViewer(n, v =>
        {
            if (v is TextView tv) tv.GoTo(h.Line, rx);
            else if (v is RecordView rv) rv.ShowXmlAt(h.Where, rx);
            _viewer?.Activate();
        });
    }

    public static List<KeyValuePair<string, string>> Details(Node n)
    {
        var d = new List<KeyValuePair<string, string>>();
        void Add(string k, string? v) { if (!string.IsNullOrEmpty(v)) d.Add(new(k, v)); }
        Add("Name", n.Name);
        Add("Type", n.TypeText);
        Add("Address", n is SearchResultNode r ? r.Target : n.Address);
        Add("Name source", n.NameSource);
        Entry? e = n is EntryNode en ? en.Entry : n is ArchiveNode an ? an.Entry : n is SearchResultNode sr ? null : null;
        if (n is LocalFileNode lf) { Add("File", lf.FullPath); Add("Size", $"{lf.Size:N0} bytes"); Add("Modified", $"{lf.Modified:yyyy-MM-dd HH:mm:ss}"); }
        if (n is ArchiveNode { FilePath: not null } fa)
            foreach (var fp in fa.FilePaths) Add(fa.FilePaths.Count > 1 ? "File " + Path.GetFileName(fp) : "File", $"{fp} ({GameFs.Length(fp):N0} bytes)");
        if (e != null)
        {
            Add("Size", $"{e.Size:N0} bytes");
            Add("Archive file", e.Archive.DisplayName.Split('/')[0]);
            Add("On disk", $"{e.OnDisk:N0} bytes at offset 0x{e.Offset:x} in {e.Archive.DisplayName}");
            Add("Name hash", e.NameHash is ulong h ? $"0x{h:x16}" : "(none)");
            Add("joaat", e.Joaat is uint j ? $"0x{j:x8}" : null);
            Add("Entry", $"#{e.Index} of {e.Archive.Entries.Count}");
            Add("Storage", (e.Codec == 0 ? "stored" : e.Codec == 1 ? "deflate" : $"codec {e.Codec}") + (e.ResType >= 0 ? $", resource type {e.ResType} ({Formats.ResourceExt(e.ResType)})" : ""));
            Add("Encryption", e.Enc != null ? $"AES-CTR spans, key id 0x{e.Enc.KeyId:x8}" : "none");
            Add("Signed", e.Signed ? "yes (RSA signature component)" : null);
            Add("Data", e.ProbeError != null ? "cannot be decoded: " + e.ProbeError : e.Magic);
        }
        if (n is ArchiveNode { Archives.Count: > 0 } na)
            foreach (var a in na.Archives)
            {
                string k = na.Archives.Count > 1 ? " of " + a.DisplayName : "";
                Add("Entries" + k, $"{a.Entries.Count:N0} (header entry_count {a.EntryCount:N0})");
                Add("Version" + k, $"0x{a.Version:x8}");
            }
        if (n is VirtualItemNode vi) { Add("Size", $"{vi.Size:N0} bytes"); foreach (var kv in vi.Info) Add(kv.Key, kv.Value); }
        Add("Problem", n.LoadProblem);
        return d;
    }

    void HexToggle_Click(object sender, RoutedEventArgs e) => ShowDetails();

    // View > Show physical archive files: "<x>.rpf" and "<x>_concat.rpf" as two archives instead of one
    async void PhysicalToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowPhysical = PhysicalMenu.IsChecked;
        _settings.Save();
        DiskFolderNode.MergeConcat = !_settings.ShowPhysical;
        if (_root == null || _ctx == null) return;
        string at = _current is SearchResultsNode || _current == null ? "" : _current.Address;
        _root = new DiskFolderNode(_ctx, _ctx.DumpFolder, null, _root.Name);
        Tree.ItemsSource = new[] { _root };
        _back.Clear(); _fwd.Clear();
        _root.IsExpanded = true;
        if (at.Length == 0 || !await GoToAddressAsync(at)) await NavigateAsync(_root, false);
    }

    // View > Zoom: 80 % to 130 % in steps of 10, a layout transform on the whole window, remembered between runs
    void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomStep(1);
    void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomStep(-1);
    void ZoomReset_Click(object sender, RoutedEventArgs e) => ZoomStep(0);
    void ZoomStep(int step)
    {
        _settings.Zoom = step == 0 ? 1.0 : Math.Clamp(Math.Round(_settings.Zoom * 10 + step) / 10, 0.8, 1.3);
        _settings.Save();
        ApplyZoom();
    }
    void ApplyZoom()
    {
        double z = Math.Clamp(_settings.Zoom, 0.8, 1.3);
        RootGrid.LayoutTransform = z == 1.0 ? System.Windows.Media.Transform.Identity : new System.Windows.Media.ScaleTransform(z, z);
        ZoomMenu.Header = $"_Zoom ({z * 100:F0} %)";
    }

    // ---------------------------------------------------------------- addresses

    void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        var n = List.SelectedItem as Node ?? _current;
        if (n == null) return;
        string a = n is SearchResultNode r ? r.Target : n.Address;
        Clipboard.SetText(_root!.Name + "/" + a);
        StatusText.Text = "Address copied; Ctrl+L goes back to it.";
    }

    void CopyHash_Click(object sender, RoutedEventArgs e)
    {
        var hs = Selected().Select(n => n is EntryNode en ? en.Entry : (n as ArchiveNode)?.Entry).Where(x => x?.NameHash != null)
            .Select(x => $"0x{x!.NameHash:x16}").ToList();
        if (hs.Count > 0) Clipboard.SetText(string.Join(Environment.NewLine, hs));
    }

    async void PasteAddress_Click(object sender, RoutedEventArgs e)
    {
        string t = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
        if (t.Length == 0) { ShowAddressBox(); return; }
        await GoToAddressAsync(t.Split('\n')[0]);
    }

    // ---------------------------------------------------------------- properties

    void Properties_Click(object sender, RoutedEventArgs e)
    {
        var n = List.SelectedItem as Node ?? _current;
        if (n != null) ShowProperties(n);
    }

    void ShowProperties(Node n)
    {
        var grid = new ItemsControl { ItemTemplate = DetailsList.ItemTemplate, ItemsSource = Details(n), Margin = new Thickness(12) };
        var w = new Window
        {
            Title = $"Properties - {n.Name}", Owner = this, Width = 620, SizeToContent = SizeToContent.Height, MaxHeight = 700,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanResizeWithGrip,
            Content = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        w.SourceInitialized += (_, _) => DarkTitleBar.Apply(w);
        w.KeyDown += (_, a) => { if (a.Key == Key.Escape) w.Close(); };
        w.Show();
    }

    // ---------------------------------------------------------------- extract

    void Extract_Click(object sender, RoutedEventArgs e) => ExtractSelection(false);
    void ExtractRaw_Click(object sender, RoutedEventArgs e) => ExtractSelection(true);

    void ExtractSelection(bool raw)
    {
        var sel = Selected().ToList();
        if (sel.Count == 0 && _current != null && _current != _root) sel.Add(_current);
        if (sel.Count == 0 || _ctx == null) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Extract to folder", InitialDirectory = _settings.LastExportFolder ?? "" };
        if (dlg.ShowDialog(this) != true) return;
        string target = dlg.FolderName;
        if (Extractor.RefuseInDump(this, target, _ctx.DumpFolder)) return;
        _settings.LastExportFolder = target; _settings.Save();
        _ = ExtractWindow.ForSelection(this, _ctx, sel, target, raw);
    }

    // drag selected items out to a Windows folder: extracted to a temp folder first
    Point _dragStart; bool _dragArmed;
    void List_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(List);
        _dragArmed = e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(List, d) is ListViewItem { IsSelected: true };
    }

    void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed || _ctx == null) return;
        var p = e.GetPosition(List);
        if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance * 2 &&
            Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        _dragArmed = false;
        DragOut.Start(this, _ctx, Selected().ToList());
    }

    // ---------------------------------------------------------------- search

    void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SearchButton_Click(this, e); e.Handled = true; }
    }

    async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_index == null || _root == null) return;
        string q = SearchBox.Text.Trim();
        string cat = CategoryBox.SelectedItem as string ?? "All";
        if (q.Length == 0 && cat == "All") { SearchBox.Focus(); return; }
        string? scope = null;
        if (ScopeBox.IsChecked == true)
        {
            for (Node? n = _current; n != null; n = n.Parent)
                if (n is ArchiveNode) { scope = n.Address; break; }
            if (scope == null) { MessageBox.Show(this, "Open an archive first (or untick 'This archive only').", "Vice Viewer VI"); return; }
        }
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        _results.Reset(_root, $"Search: {(q.Length > 0 ? q : "*")} in {cat}{(scope != null ? " under " + scope : "")}");
        await NavigateAsync(_results);
        EmptyText.Text = "Searching...";
        int found = 0;
        await _index.SearchAsync(q, cat, scope, batch => Dispatcher.Invoke(() =>
        {
            if (cts.IsCancellationRequested) return;
            foreach (var r in batch) _results.Add(r);
            found += batch.Count;
            EmptyText.Text = "";
            UpdateStatus();
        }), cts.Token);
        if (cts.IsCancellationRequested) return;
        EmptyText.Text = found == 0 ? "Nothing found." : "";
        StatusText.Text = $"{found:N0} found" + (found >= SearchIndex.MaxResults ? $" (stopped at {SearchIndex.MaxResults:N0})" : "") + " | double-click a result to go to it";
    }

    // ---------------------------------------------------------------- menu

    void OpenDump_Click(object sender, RoutedEventArgs e) => ShowStart(null);

    // ---------------------------------------------------------------- start screen

    void ShowStart(string? problem)
    {
        RecentList.ItemsSource = _settings.RecentFolders.ToList();
        RecentTitle.Visibility = _settings.RecentFolders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        StartError.Text = problem ?? "";
        StartErrorBox.Visibility = problem != null ? Visibility.Visible : Visibility.Collapsed;
        StartBusy.Visibility = Visibility.Collapsed;
        StartScreen.Visibility = Visibility.Visible;
        Title = "Vice Viewer VI";
    }

    // Checks the folder, then opens it in the explorer; otherwise says on the start screen what is missing.
    async Task<bool> TryOpenAsync(string folder)
    {
        StartBusy.Visibility = Visibility.Visible; StartErrorBox.Visibility = Visibility.Collapsed; ChooseBtn.IsEnabled = ChooseZarBtn.IsEnabled = false;
        string? problem;
        try { problem = await Task.Run(() => Settings.CheckFolder(folder, _settings.Eboot)); }
        finally { ChooseBtn.IsEnabled = ChooseZarBtn.IsEnabled = true; StartBusy.Visibility = Visibility.Collapsed; }
        if (problem != null) { ShowStart($"{folder}\n{problem}"); return false; }
        _settings.Remember(folder);
        StartScreen.Visibility = Visibility.Collapsed;
        await OpenDumpAsync(folder);
        return true;
    }

    async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "The PS5 game folder (with eboot.bin and the .rpf archives)", InitialDirectory = _settings.DumpFolder ?? "" };
        if (dlg.ShowDialog(this) != true) return;
        await TryOpenAsync(dlg.FolderName);
    }

    async void ChooseZar_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "The PS5 game packed as one ZArchive file", Filter = "ZArchive (*.zar)|*.zar" };
        if (dlg.ShowDialog(this) != true) return;
        await TryOpenAsync(dlg.FileName);
    }

    async void Recent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string f }) await TryOpenAsync(f);
    }

    async void OpenEboot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "A decrypted eboot.bin of the same game version", Filter = "eboot.bin|eboot.bin|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        _settings.Eboot = dlg.FileName; _settings.Save();
        if (_settings.DumpFolder != null) await TryOpenAsync(_settings.DumpFolder);
    }

    void Exit_Click(object sender, RoutedEventArgs e) => Close();

    void FavMenu_Opened(object sender, RoutedEventArgs e)
    {
        while (FavMenu.Items.Count > 2) FavMenu.Items.RemoveAt(2);
        foreach (var f in _settings.Favorites)
        {
            var mi = new MenuItem { Header = f.Replace("_", "__") };
            mi.Click += async (_, _) => await GoToAddressAsync(f);
            FavMenu.Items.Add(mi);
        }
    }

    void AddFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null || _current is SearchResultsNode) return;
        string a = _current.Address;
        if (!_settings.Favorites.Contains(a)) { _settings.Favorites.Add(a); _settings.Save(); }
    }

    void ExportRecordsXml_Click(object sender, RoutedEventArgs e) => ExportRecords(false);
    void ExportRecordsJson_Click(object sender, RoutedEventArgs e) => ExportRecords(true);

    void ExportRecords(bool json)
    {
        if (_ctx == null) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Export data.rpf records to folder" };
        if (dlg.ShowDialog(this) != true) return;
        if (Extractor.RefuseInDump(this, dlg.FolderName, _ctx.DumpFolder)) return;
        ProgressWindow.Run(this, "Export records", (p, ct) => RecordExport.Export(_ctx, "data.rpf", dlg.FolderName, json, p, ct));
    }

    void SelfTest_Click(object sender, RoutedEventArgs e)
    {
        if (_ctx == null) return;
        ProgressWindow.Run(this, "Self-test", (p, ct) => SelfTest.RunInto(_ctx.Crypto, _ctx.DumpFolder, _ctx.Names, 40, p, ct));
    }

    void HelpKeys_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        "Backspace, Alt+Up: up one folder\nAlt+Left / Alt+Right: back / forward\nAlt+D or a click on the path: type an address\n" +
        "Ctrl+Shift+C: copy the address of the selection\nCtrl+L: go to the address on the clipboard (selects the item)\n" +
        "Enter / double-click: open a folder or archive (a file shows its properties)\nAlt+Enter: properties\nCtrl+E: extract\n" +
        "Ctrl+F: search archives\nDrag files or folders out to a Windows folder to export them (decoded).\n\n" +
        "An address is the dump folder's name, then the folders, archives and names below it, joined by '/'.",
        "Keys and addresses");

    void About_Click(object sender, RoutedEventArgs e) => new AboutWindow(this).ShowDialog();
}

sealed class NodeSorter : IComparer
{
    readonly string _k; readonly int _d;
    public NodeSorter(string key, bool desc) { _k = key; _d = desc ? -1 : 1; }
    public int Compare(object? x, object? y)
    {
        var a = (Node)x!; var b = (Node)y!;
        // Folders first, then archives, then files (whatever the sort column).
        static int Rank(Node n) => n.Kind == "folder" ? 0 : n.IsContainer || n.Kind is "archive" or "bad" ? 1 : 2;
        int c = Rank(a).CompareTo(Rank(b));
        if (c != 0) return c;
        c = _k switch
        {
            "Type" => string.Compare(a.TypeText, b.TypeText, StringComparison.OrdinalIgnoreCase),
            "Size" => (a.Size ?? -1).CompareTo(b.Size ?? -1),
            "OnDisk" => (a.OnDiskSize ?? -1).CompareTo(b.OnDiskSize ?? -1),
            "Modified" => Nullable.Compare(a.Modified, b.Modified),
            "Attr" => string.Compare(a.Attributes, b.Attributes, StringComparison.OrdinalIgnoreCase),
            "Source" => string.Compare(a.NameSource, b.NameSource, StringComparison.OrdinalIgnoreCase),
            _ => 0,
        };
        if (c == 0) c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        return c * _d;
    }
}

public sealed class SizeConverter : IValueConverter
{
    public static string Format(long n) =>
        n < 1024 ? $"{n} B" : n < 1 << 20 ? $"{n / 1024.0:F1} KB" : n < 1L << 30 ? $"{n / 1048576.0:F1} MB" : $"{n / 1073741824.0:F2} GB";
    public object Convert(object v, Type t, object p, CultureInfo c) => v is long n ? Format(n) : "";
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public static class Hex
{
    public static string Dump(byte[] b, long baseOff)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < b.Length; i += 16)
        {
            sb.Append((baseOff + i).ToString("x8")).Append("  ");
            for (int k = 0; k < 16; k++) sb.Append(i + k < b.Length ? b[i + k].ToString("x2") + (k == 7 ? "  " : " ") : "   ");
            sb.Append(' ');
            for (int k = 0; k < 16 && i + k < b.Length; k++) { byte c = b[i + k]; sb.Append(c is >= 0x20 and < 0x7F ? (char)c : '.'); }
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
