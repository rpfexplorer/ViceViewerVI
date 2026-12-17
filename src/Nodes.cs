using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// The explorer's tree: disk folders, archives (root or nested), folders inside archives, and entries.
public abstract class Node : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed(string p) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));

    public string Name { get; protected set; } = "";
    public Node? Parent { get; protected set; }
    public virtual bool IsContainer => false;
    public virtual string TypeText => "";
    public virtual long? Size => null;
    public virtual long? OnDiskSize => null;
    public virtual string Attributes => "";
    public virtual string NameSource => "";
    // Icon kind: folder (amber), archive (accent), bad (an archive that cannot be read), file (grey).
    public virtual string Kind => "file";
    public string Icon => Kind switch { "folder" => "\uE8D5", "archive" or "bad" => "\uE7B8", _ => "\uE8A5" };
    public virtual DateTime? Modified => null;

    // Tree view children (containers only); list view children (everything).
    public ObservableCollection<Node> TreeChildren { get; } = new();
    public ObservableCollection<Node> Items { get; } = new();

    bool _expanded, _selected;
    public bool IsExpanded { get => _expanded; set { _expanded = value; Changed(nameof(IsExpanded)); if (value) _ = EnsureLoadedAsync(); } }
    public bool IsSelected { get => _selected; set { _selected = value; Changed(nameof(IsSelected)); } }

    public virtual Task EnsureLoadedAsync() => Task.CompletedTask;
    public virtual string? LoadProblem => null;

    // Address: the names from the dump root down, joined by '/'.
    public string Address
    {
        get
        {
            var parts = new List<string>();
            for (Node? n = this; n != null && n.Parent != null; n = n.Parent) parts.Add(n.Name);
            parts.Reverse();
            return string.Join("/", parts);
        }
    }

    internal void AddChild(Node c)
    {
        Items.Add(c);
        if (c.IsContainer) TreeChildren.Add(c);
    }

    public Node? Child(string name) => Items.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
}

sealed class Placeholder : Node { public Placeholder() { Name = "loading..."; } }

public sealed class DiskFolderNode : Node
{
    // "<x>_concat.rpf" holds the rest of "<x>.rpf": shown as one archive "<x>.rpf" unless View > Show physical archive files
    public static bool MergeConcat = true;
    readonly string _path; readonly ExplorerContext _ctx; bool _loaded;
    public DiskFolderNode(ExplorerContext ctx, string path, Node? parent, string? name = null)
    {
        _ctx = ctx; _path = path; Parent = parent; Name = name ?? System.IO.Path.GetFileName(path);
        TreeChildren.Add(new Placeholder());
    }
    public string FullPath => _path;
    public override bool IsContainer => true;
    public override string TypeText => "Folder";
    public override string Kind => "folder";
    public override DateTime? Modified => GameFs.LastWrite(_path);
    public override Task EnsureLoadedAsync()
    {
        if (_loaded) return Task.CompletedTask;
        _loaded = true;
        TreeChildren.Clear();
        // Everything in the folder: sub-folders, .rpf archives, and the loose files (eboot.bin, sce_module, ...) as plain local files.
        foreach (var d in GameFs.Directories(_path).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            AddChild(new DiskFolderNode(_ctx, d, this));
        var files = GameFs.Files(_path).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var rpfs = files.Where(f => f.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => MergeConcat ? Walk.Logical(System.IO.Path.GetFileName(f)) : System.IO.Path.GetFileName(f), StringComparer.OrdinalIgnoreCase);
        foreach (var g in rpfs)
            AddChild(new ArchiveNode(_ctx, this, g.Key, null, null, null, parts: g.OrderBy(f => f.Length).ToArray()));
        foreach (var f in files.Where(f => !f.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)))
            AddChild(f.EndsWith(".ttpf", StringComparison.OrdinalIgnoreCase) ? PackBrowser.Node(this, f, _ctx) : new LocalFileNode(this, f));
        return Task.CompletedTask;
    }
}

// An archive: a root .rpf on disk (FilePaths: the file, or "<x>.rpf" and "<x>_concat.rpf" merged) or a nested one
// (ParentArchive + Entry).
public sealed class ArchiveNode : Node
{
    readonly ExplorerContext _ctx;
    public ExplorerContext Context => _ctx;
    public string? FilePath => FilePaths.Count > 0 ? FilePaths[0] : null;
    public IReadOnlyList<string> FilePaths { get; }
    public IReadOnlyList<Archive> Archives { get; private set; } = Array.Empty<Archive>();
    public Archive? ParentArchive { get; }
    public Entry? Entry { get; }          // the entry in the parent archive, for nested archives
    public Archive? Archive { get; private set; }
    Task? _load;
    string? _problem;
    readonly string _how = "";

    public ArchiveNode(ExplorerContext ctx, Node parent, string name, string? filePath, Archive? parentArchive, Entry? entry, string how = "", string[]? parts = null)
    {
        _ctx = ctx; Parent = parent; Name = name; ParentArchive = parentArchive; Entry = entry; _how = how;
        FilePaths = parts ?? (filePath != null ? new[] { filePath } : Array.Empty<string>());
        TreeChildren.Add(new Placeholder());
    }
    public override bool IsContainer => true;
    public override string TypeText => _problem != null ? "RPF9 archive (cannot be read)" : FilePaths.Count > 1 ? $"RPF9 archive ({FilePaths.Count} files)" : "RPF9 archive";
    public override long? Size => FilePath != null ? FilePaths.Sum(p => GameFs.Length(p)) : Entry?.Size;
    public override long? OnDiskSize => FilePath != null ? Size : Entry?.OnDisk;
    public override string Attributes => Entry == null ? "" : EntryNode.Attr(Entry);
    public override string NameSource => FilePath == null ? _how
        : FilePaths.Count > 1 || !string.Equals(System.IO.Path.GetFileName(FilePath), Name, StringComparison.OrdinalIgnoreCase)
            ? "files in the dump: " + string.Join(" + ", FilePaths.Select(System.IO.Path.GetFileName)) : "file in the dump";
    public override string Kind => _problem != null ? "bad" : "archive";
    public override DateTime? Modified => FilePath != null ? File.GetLastWriteTime(FilePath) : null;
    public override string? LoadProblem => _problem;
    public bool Loaded => _load is { IsCompleted: true };

    public override Task EnsureLoadedAsync() => _load ??= LoadAsync();

    async Task LoadAsync()
    {
        var names = _ctx.Names;
        List<(string path, string how, Entry e, bool nested)>? list = null;
        var archives = new List<Archive>();
        try
        {
            await Task.Run(() =>
            {
                if (FilePath != null)
                    foreach (var f in FilePaths) archives.Add(new Archive(_ctx.Crypto, GameFs.Open(f), System.IO.Path.GetFileName(f)));
                else archives.Add(ParentArchive!.OpenNested(Entry!, Name));
                if (archives.Any(x => x.Problem != null)) return;
                list = new();
                foreach (var e in archives.SelectMany(x => x.Entries))
                {
                    var (p, how, _) = EntryNaming.Resolve(e, names);
                    list.Add((p, how, e, Walk.IsNested(e)));
                }
            });
        }
        catch (Exception ex) { _problem = ex.Message; }
        Archives = archives;
        Archive = archives.FirstOrDefault();
        _problem ??= archives.Select(x => x.Problem is { } p ? $"{x.DisplayName}: {p}" : null).FirstOrDefault(p => p != null);
        TreeChildren.Clear();
        if (_problem != null || list == null) { Changed(nameof(TypeText)); Changed(nameof(Kind)); Changed(nameof(Icon)); return; }
        // Build the folder tree from the paths (sorted: folders first, then by name).
        var folders = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase) { [""] = this };
        Node Folder(string path)
        {
            if (folders.TryGetValue(path, out var f)) return f;
            int s = path.LastIndexOf('/');
            var parent = Folder(s < 0 ? "" : path[..s]);
            var nf = new ArchiveFolderNode(parent, s < 0 ? path : path[(s + 1)..]);
            parent.AddChild(nf);
            folders[path] = nf;
            return nf;
        }
        var nodes = new List<(Node parent, Node child)>();
        foreach (var (p, how, e, nested) in list.OrderBy(x => x.path, StringComparer.OrdinalIgnoreCase))
        {
            int s = p.LastIndexOf('/');
            var parent = Folder(s < 0 ? "" : p[..s]);
            string leaf = s < 0 ? p : p[(s + 1)..];
            Node c = nested ? new ArchiveNode(_ctx, parent, leaf, null, e.Archive, e, how) : new EntryNode(parent, leaf, e, how);
            parent.AddChild(c);
        }
        SortTree(this);
    }

    static void SortTree(Node n)
    {
        var sorted = n.Items.OrderBy(c => c.IsContainer ? 0 : 1).ThenBy(c => c.Name == "(unnamed)" ? 1 : 0)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        n.Items.Clear(); n.TreeChildren.Clear();
        foreach (var c in sorted) { n.Items.Add(c); if (c.IsContainer) n.TreeChildren.Add(c); }
        foreach (var c in sorted) if (c is ArchiveFolderNode) SortTree(c);
    }
}

public sealed class ArchiveFolderNode : Node
{
    public ArchiveFolderNode(Node parent, string name) { Parent = parent; Name = name; }
    public override bool IsContainer => true;
    public override string TypeText => "Folder";
    public override string Kind => "folder";
    public override string NameSource => Name == "(unnamed)" ? "entries whose name hash has no known string" : "folder of named entries";
}

public sealed class EntryNode : Node
{
    public Entry Entry { get; }
    readonly string _how;
    public IFileBrowser? Browser { get; }   // set for files that open like a folder (fxdb)
    Task? _load;
    string? _problem;
    public EntryNode(Node parent, string name, Entry e, string how)
    {
        Parent = parent; Name = name; Entry = e; _how = how;
        Browser = FileBrowsers.For(e);
        if (Browser != null) TreeChildren.Add(new Placeholder());
    }
    public override bool IsContainer => Browser != null;
    public override string Kind => Browser == null ? "file" : _problem != null ? "bad" : "archive";
    public override string? LoadProblem => _problem;
    public override Task EnsureLoadedAsync() => Browser == null ? Task.CompletedTask : _load ??= LoadAsync();

    async Task LoadAsync()
    {
        List<Node>? kids = null;
        try { kids = await Task.Run(() => Browser!.Load(this)); }
        catch (Exception ex) { _problem = ex.Message; Changed(nameof(Kind)); Changed(nameof(Icon)); }
        TreeChildren.Clear();
        if (kids != null) foreach (var c in kids) AddChild(c);
    }
    public override string TypeText
    {
        get
        {
            int dot = Name.LastIndexOf('.');
            return Formats.TypeText(Entry, dot > 0 ? Name[(dot + 1)..] : null);
        }
    }
    public override long? Size => Entry.Size;
    public override long? OnDiskSize => Entry.OnDisk;
    public override string Attributes => Attr(Entry);
    public override string NameSource => _how;
    public static string Attr(Entry e) =>
        string.Join(" ", new[] { e.IsCompressed ? "Compressed" : null, e.IsEncrypted ? "Encrypted" : null, e.Signed ? "Signed" : null,
            e.ResType >= 0 ? "Resource" : null }.Where(x => x != null));
}

// A loose file in the dump folder (not an archive): shown with its file system details, extracted as a copy.
public sealed class LocalFileNode : Node
{
    readonly long _length;
    public LocalFileNode(Node parent, string path) { Parent = parent; FullPath = path; Name = System.IO.Path.GetFileName(path); _length = GameFs.Length(path); }
    public string FullPath { get; }
    public override string TypeText { get { var x = System.IO.Path.GetExtension(FullPath); return x.Length > 1 ? x[1..].ToUpperInvariant() + " file" : "File"; } }
    public override long? Size => _length;
    public override long? OnDiskSize => _length;
    public override DateTime? Modified => GameFs.LastWrite(FullPath);
    public override string Attributes => "";
    public override string NameSource => "local file in the dump folder";
}

// Shared state: the crypto from the eboot and the name dictionary.
public sealed class ExplorerContext
{
    public CryptoContext Crypto { get; }
    public NameDictionary Names { get; }
    public string DumpFolder { get; }
    public ExplorerContext(CryptoContext crypto, NameDictionary names, string dump) { Crypto = crypto; Names = names; DumpFolder = dump; }
}
