using ViceViewerVI.Core;

namespace ViceViewerVI;

// Files that open like a folder: an EntryNode with a browser lists what is inside the file (fxdb effects and programs;
// later texture dictionaries). The browser builds plain nodes on a worker thread; the UI thread adds them.
public interface IFileBrowser
{
    List<Node> Load(EntryNode file);
}

public static class FileBrowsers
{
    public static IFileBrowser? For(Entry e) => e.Magic switch
    {
        "SGD5" => new FxdbBrowser(),
        "ADAT" => new AdatBrowser(),
        _ when e.ResType == 4 => new DdBrowser(),
        _ => TextureDict.IsTd(e) ? new TdBrowser() : null,
    };
}

// A folder inside a file; its children are built on first use (Built is safe to call from a worker thread).
public sealed class VirtualFolderNode : Node
{
    readonly Func<VirtualFolderNode, List<Node>> _build;
    readonly string _type;
    readonly string? _source;
    List<Node>? _built;
    Task? _load;

    public VirtualFolderNode(Node parent, string name, string type, Func<VirtualFolderNode, List<Node>> build, string? source = null)
    {
        Parent = parent; Name = name; _type = type; _build = build; _source = source;
        TreeChildren.Add(new Placeholder());
    }
    public override bool IsContainer => true;
    public override string TypeText => _type;
    public override string Kind => "folder";
    public override string NameSource => _source ?? "inside " + FileAncestor()?.Name;
    public List<Node> Built { get { lock (_build) return _built ??= _build(this); } }
    public override Task EnsureLoadedAsync() => _load ??= LoadAsync();

    async Task LoadAsync()
    {
        var kids = await Task.Run(() => Built);
        TreeChildren.Clear();
        foreach (var c in kids) AddChild(c);
    }

    Node? FileAncestor() { for (Node? n = Parent; n != null; n = n.Parent) if (n is EntryNode) return n; return null; }
}

// A part of a file shown as an item: its bytes (Read), its size and its fields for the details pane.
public sealed class VirtualItemNode : Node
{
    readonly string _type, _source;
    readonly long _size;
    public Func<byte[]> Read { get; }
    public string? ViewKind { get; init; }   // a viewer chosen by the browser ("texture"), instead of sniffing the bytes
    public object? Tag { get; init; }
    public List<KeyValuePair<string, string>> Info { get; }

    public VirtualItemNode(Node parent, string name, string type, long size, Func<byte[]> read, List<KeyValuePair<string, string>> info, string source)
    {
        Parent = parent; Name = name; _type = type; _size = size; Read = read; Info = info; _source = source;
    }
    public override string TypeText => _type;
    public override long? Size => _size;
    public override string NameSource => _source;
}

// fxdb (SGD5): Effects (techniques, passes, the programs each pass uses) and Programs by stage.
public sealed class FxdbBrowser : IFileBrowser
{
    public List<Node> Load(EntryNode file)
    {
        var fx = Fxdb.Parse(file.Entry.Archive.ReadDecoded(file.Entry));
        string src = "named in " + file.Name;
        // a name used by more than one program of a stage gets the program number, so extracted files do not overwrite each other
        var dup = fx.Programs.Select(l => l.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)).ToArray();
        Node Item(Node parent, Fxdb.Program p) => new VirtualItemNode(parent, dup[p.Stage].Contains(p.Name) ? $"{p.Name} #{p.Index}" : p.Name, $"{Fxdb.StageShort[p.Stage]} program", p.RecordLength,
            () => fx.Data.AsSpan(p.RecordOffset, p.RecordLength).ToArray(), Info(p), src);

        var effects = new VirtualFolderNode(file, "Effects", "Effects", f => fx.Effects.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => (Node)new VirtualFolderNode(f, e.Name, "Effect", ef => e.Techniques.Select(t =>
                (Node)new VirtualFolderNode(ef, t.Name, "Technique", tf => t.Passes.Select((ps, i) =>
                    (Node)new VirtualFolderNode(tf, $"Pass {i + 1}", "Pass", pf => Enumerable.Range(0, 6).Where(s => ps.Programs[s] >= 0)
                        .Select(s => Item(pf, fx.Programs[s][ps.Programs[s]])).ToList())).ToList())).ToList())).ToList());
        var programs = new VirtualFolderNode(file, "Programs", "Programs", f => Enumerable.Range(0, 6).Where(s => fx.Programs[s].Count > 0)
            .OrderBy(s => Fxdb.StageNames[s], StringComparer.OrdinalIgnoreCase)
            .Select(s => (Node)new VirtualFolderNode(f, Fxdb.StageNames[s], "Programs", sf => fx.Programs[s].Select(p => Item(sf, p)).ToList())).ToList());
        return new List<Node> { effects, programs };
    }

    static List<KeyValuePair<string, string>> Info(Fxdb.Program p)
    {
        var used = p.UsedBy.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        return new()
        {
            new("Stage", Fxdb.StageNames[p.Stage]),
            new("Shader hash", $"0x{p.Hash:x16} (the emulator's key, XXH3-64 of {p.ProgramSize:N0} bytes)"),
            new("Program", $"#{p.Index} of its stage list"),
            new("Record", $"{p.RecordLength:N0} bytes at 0x{p.RecordOffset:x} in the fxdb"),
            new("sgaProg body", $"{p.BodySize:N0} bytes: AGC header {p.HeaderSize:N0}, code {p.CodeSize:N0}"),
            new("After the body", $"u64 0x{p.Tail:x16}, a 0x90-byte header, {p.Extra:N0} bytes of lists"),
            new("Flag", $"0x{p.Flag:x2}"),
            new("Used by", used.Count == 0 ? "no pass" : $"{used.Count} effect{(used.Count == 1 ? "" : "s")}: " + string.Join(", ", used.Take(30)) + (used.Count > 30 ? ", ..." : "")),
        };
    }
}
