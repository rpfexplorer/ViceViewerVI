using System.Collections.Concurrent;

namespace ViceViewerVI.Core;

// The game's files, from a folder or from a .zar that stands for the folder: "D:\Games\game.zar\data\x.rpf" is the file
// data/x.rpf inside game.zar. Every read of the game goes through here, so the rest of the app only sees paths.
public static class GameFs
{
    static readonly ConcurrentDictionary<string, Zar> Zars = new(StringComparer.OrdinalIgnoreCase);

    // (archive, path inside it) when the path is in a .zar; (null, path) for a plain file or folder
    static (Zar? zar, string inner) Split(string path)
    {
        for (int i = path.IndexOf(".zar", StringComparison.OrdinalIgnoreCase); i >= 0; i = path.IndexOf(".zar", i + 4, StringComparison.OrdinalIgnoreCase))
        {
            int end = i + 4;
            if (end < path.Length && path[end] != '\\' && path[end] != '/') continue;
            string file = path[..end];
            if (!File.Exists(file)) continue;
            return (Zars.GetOrAdd(file, f => new Zar(f)), path[end..].TrimStart('\\', '/'));
        }
        return (null, path);
    }

    static int Node(Zar z, string inner, bool file)
    {
        int n = z.Find(inner);
        return n >= 0 && z.IsFile(n) == file ? n : -1;
    }

    public static bool FileExists(string path) { var (z, i) = Split(path); return z == null ? File.Exists(path) : Node(z, i, true) >= 0; }
    public static bool DirectoryExists(string path) { var (z, i) = Split(path); return z == null ? Directory.Exists(path) : Node(z, i, false) >= 0; }

    public static Source Open(string path)
    {
        var (z, i) = Split(path);
        if (z == null) return new FileSource(path);
        int n = Node(z, i, true);
        return n >= 0 ? new ZarSource(z, n) : throw new FileNotFoundException($"not in {Path.GetFileName(z.Path)}: {i}", path);
    }

    public static Stream OpenRead(string path) { var s = Open(path); return new SourceStream(s, 0, s.Length, owns: true); }
    public static long Length(string path) { using var s = Open(path); return s.Length; }
    public static byte[] ReadAll(string path) { using var s = Open(path); return s.ReadBytes(0, checked((int)s.Length)); }
    public static DateTime LastWrite(string path) { var (z, _) = Split(path); return File.GetLastWriteTime(z?.Path ?? path); }

    // pattern: "*" or "*.ext"
    public static IEnumerable<string> Files(string dir, string pattern = "*", bool recursive = false) => Entries(dir, true, pattern, recursive);
    public static IEnumerable<string> Directories(string dir) => Entries(dir, false, "*", false);

    static IEnumerable<string> Entries(string dir, bool files, string pattern, bool recursive)
    {
        var (z, inner) = Split(dir);
        if (z == null)
        {
            var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            foreach (var p in files ? Directory.EnumerateFiles(dir, pattern, opt) : Directory.EnumerateDirectories(dir)) yield return p;
            yield break;
        }
        string ext = pattern.StartsWith("*.") ? pattern[1..] : "";
        int root = Node(z, inner, false);
        if (root < 0) throw new DirectoryNotFoundException(dir);
        var stack = new Stack<(int node, string path)>();
        stack.Push((root, dir.TrimEnd('\\', '/')));
        while (stack.Count > 0)
        {
            var (node, path) = stack.Pop();
            foreach (int c in z.Children(node))
            {
                string p = path + "\\" + z.Name(c);
                if (!z.IsFile(c)) { if (!files) yield return p; if (recursive) stack.Push((c, p)); }
                else if (files && (ext.Length == 0 || p.EndsWith(ext, StringComparison.OrdinalIgnoreCase))) yield return p;
            }
        }
    }

    // The decrypted eboot of a game folder: eboot.bin when it is an ELF, else another eboot*.bin that is (some dumps keep
    // the signed eboot.bin and put the decrypted one beside it).
    public static string FindEboot(string dump)
    {
        string main = Path.Combine(dump, "eboot.bin");
        if (!DirectoryExists(dump)) return main;
        var candidates = Files(dump, "*.bin").Where(f => Path.GetFileName(f).StartsWith("eboot", StringComparison.OrdinalIgnoreCase))
                                             .OrderBy(f => !Path.GetFileName(f).Equals("eboot.bin", StringComparison.OrdinalIgnoreCase));
        foreach (var f in candidates)
            try { using var s = Open(f); if (s.Length > 4 && s.ReadBytes(0, 4).AsSpan().SequenceEqual(Elf)) return f; }
            catch (IOException) { }
        return main;
    }
    static readonly byte[] Elf = { 0x7f, (byte)'E', (byte)'L', (byte)'F' };
}
