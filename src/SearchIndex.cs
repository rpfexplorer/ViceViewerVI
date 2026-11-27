using ViceViewerVI.Core;

namespace ViceViewerVI;

// Background index of every entry of every archive (nested ones too), built once per dump. A search runs over
// what is indexed so far and keeps going while indexing continues, so the first names show early.
public sealed class SearchIndex
{
    public const int MaxResults = 20000;

    struct Item
    {
        public int Arch;          // index into _prefixes (address of the archive)
        public string? Path;      // path inside the archive (named entries)
        public ulong Hash;        // name hash (unnamed entries)
        public byte Cat;          // index into Formats.Categories
        public byte Ext;          // index into _exts (unnamed entries' extension)
        public bool Container;    // nested archive
    }

    readonly ExplorerContext _ctx;
    readonly List<Item> _items = new();
    readonly List<string> _prefixes = new();
    readonly List<string> _exts = new() { "" };
    readonly object _lock = new();
    readonly CancellationTokenSource _cts = new();
    int _archives, _rootsDone, _roots;
    public bool Done { get; private set; }
    public event Action? Progress;

    public SearchIndex(ExplorerContext ctx) { _ctx = ctx; }
    public void Cancel() => _cts.Cancel();

    public string ProgressText
    {
        get
        {
            lock (_lock)
                return Done ? $"Search index: {_items.Count:N0} entries in {_archives:N0} archives"
                            : $"Indexing archives for search: {_rootsDone}/{_roots} archive files, {_archives:N0} archives, {_items.Count:N0} entries...";
        }
    }

    public void Start() => Task.Run(Build);

    void Build()
    {
        string dump = _ctx.DumpFolder;
        string rootName = Path.GetFileName(dump.TrimEnd('\\', '/'));
        var files = Walk.RootArchives(dump).ToList();
        _roots = files.Count;
        var last = DateTime.UtcNow;
        foreach (var f in files)
        {
            if (_cts.IsCancellationRequested) return;
            var stack = new Stack<(Archive a, string addr)>();
            try { stack.Push((new Archive(_ctx.Crypto, new FileSource(f), Path.GetFileName(f)), Walk.Rel(dump, f))); }
            catch { continue; }
            while (stack.Count > 0)
            {
                if (_cts.IsCancellationRequested) return;
                var (a, addr) = stack.Pop();
                if (a.Problem != null) continue;
                int ai;
                var batch = new List<Item>(a.Entries.Count);
                lock (_lock) { ai = _prefixes.Count; _prefixes.Add(addr); _archives++; }
                foreach (var e in a.Entries)
                {
                    bool nested = Walk.IsNested(e);
                    var (p, _, named) = EntryNaming.Resolve(e, _ctx.Names);   // same naming as the tree
                    int dot = p.LastIndexOf('.'), sl = p.LastIndexOf('/');
                    string? ext = dot > sl ? p[(dot + 1)..] : null;
                    var it = new Item
                    {
                        Arch = ai, Path = named ? p : null, Hash = e.NameHash ?? 0, Container = nested,
                        Cat = (byte)Array.IndexOf(Formats.Categories, Formats.Category(e, ext)),
                    };
                    if (!named) it.Ext = ExtIndex(ext ?? "");
                    batch.Add(it);
                    if (nested)
                    {
                        try { stack.Push((a.OpenNested(e, p), addr + "/" + p)); } catch { }
                    }
                }
                lock (_lock) _items.AddRange(batch);
                if ((DateTime.UtcNow - last).TotalMilliseconds > 500) { last = DateTime.UtcNow; Progress?.Invoke(); }
            }
            lock (_lock) _rootsDone++;
        }
        Done = true;
        Progress?.Invoke();
    }

    byte ExtIndex(string ext)
    {
        lock (_lock)
        {
            int i = _exts.IndexOf(ext);
            if (i < 0) { if (_exts.Count >= 255) return 0; _exts.Add(ext); i = _exts.Count - 1; }
            return (byte)i;
        }
    }

    string Leaf(in Item it) => it.Path != null ? it.Path : $"(unnamed)/0x{it.Hash:x16}" + (_exts[it.Ext] is { Length: > 0 } x ? "." + x : "");

    // query: part of a name (case-insensitive), or a 16-digit hex name hash; empty = everything in the category.
    public Task SearchAsync(string query, string category, string? scope, Action<List<SearchResultNode>> onBatch, CancellationToken ct) => Task.Run(async () =>
    {
        string q = query.Trim().ToLowerInvariant().Replace('\\', '/');
        ulong? hash = null;
        string hx = q.StartsWith("0x") ? q[2..] : q;
        if (hx.Length == 16 && ulong.TryParse(hx, System.Globalization.NumberStyles.HexNumber, null, out var hv)) hash = hv;
        int cat = category == "All" ? -1 : Array.IndexOf(Formats.Categories, category);
        int pos = 0, found = 0;
        while (!ct.IsCancellationRequested)
        {
            bool done = Done;
            List<Item> chunk;
            lock (_lock) { chunk = _items.GetRange(pos, _items.Count - pos); }
            pos += chunk.Count;
            var batch = new List<SearchResultNode>();
            foreach (var it in chunk)
            {
                if (cat >= 0 && it.Cat != cat) continue;
                bool m = hash != null ? it.Hash == hash : q.Length == 0 || (it.Path != null && it.Path.Contains(q, StringComparison.Ordinal));
                if (!m) continue;
                string pre; lock (_lock) pre = _prefixes[it.Arch];
                if (DiskFolderNode.MergeConcat) pre = Walk.Logical(pre);
                if (scope != null && !(pre == scope || pre.StartsWith(scope + "/", StringComparison.OrdinalIgnoreCase))) continue;
                string leaf = Leaf(it);
                batch.Add(new SearchResultNode(pre + "/" + leaf, leaf, Formats.Categories[it.Cat], pre, it.Path != null, it.Container));
                if (++found >= MaxResults) break;
            }
            if (batch.Count > 0) onBatch(batch);
            if (found >= MaxResults || done && pos >= Count) break;
            await Task.Delay(300, ct).ContinueWith(_ => { });
        }
    }, ct);

    int Count { get { lock (_lock) return _items.Count; } }
}

public sealed class SearchResultNode : Node
{
    public string Target { get; }
    readonly string _cat, _where; readonly bool _named, _container;
    public SearchResultNode(string target, string leaf, string cat, string where, bool named, bool container)
    {
        Target = target; Name = leaf; _cat = cat; _where = where; _named = named; _container = container;
    }
    public override string TypeText => _cat;
    public override string NameSource => "in " + _where + (_named ? "" : " (unnamed)");
    public override string Kind => _container ? "archive" : "file";
}

public sealed class SearchResultsNode : Node
{
    public void Reset(Node root, string title) { Parent = root; Name = title; Items.Clear(); }
    public void Add(SearchResultNode r) => Items.Add(r);
    public override bool IsContainer => true;
    public override string TypeText => "Search results";
}
