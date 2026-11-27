namespace ViceViewerVI.Core;

// Walks every archive file of the dump and every nested archive at any depth.
public static class Walk
{
    public static IEnumerable<string> RootArchives(string dump) =>
        Directory.EnumerateFiles(dump, "*.rpf", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

    public static string Rel(string dump, string path) => Path.GetRelativePath(dump, path).Replace('\\', '/');

    // The explorer's name for an archive file: "<x>_concat.rpf" (the rest of "<x>.rpf") is shown as "<x>.rpf". Applied to
    // the first segment of an address that ends in .rpf.
    public static string Logical(string address)
    {
        int end = address.IndexOf(".rpf", StringComparison.OrdinalIgnoreCase);
        if (end < 7 || (end + 4 < address.Length && address[end + 4] != '/')) return address;
        return address[(end - 7)..end].Equals("_concat", StringComparison.OrdinalIgnoreCase) ? address[..(end - 7)] + address[end..] : address;
    }

    // A nested archive is a resource of type 0 or a plain file that starts with the RPF9 magic.
    public static bool IsNested(Entry e)
    {
        if (e.ResType == 0) return true;
        if (e.ResType >= 0 || e.IsDirectoryLike || e.Size < 0x40) return false;
        Formats.Probe(e);
        return e.Magic == "RPF9";
    }

    // Depth-first over one archive file: (archive, depth). Nested archives are opened as they are reached.
    public static IEnumerable<Archive> All(CryptoContext crypto, string path, string rel, Action<string>? onError = null)
    {
        var stack = new Stack<Archive>();
        stack.Push(new Archive(crypto, new FileSource(path), rel));
        while (stack.Count > 0)
        {
            var a = stack.Pop();
            yield return a;
            if (a.Problem != null) continue;
            foreach (var e in a.Entries)
                if (IsNested(e))
                {
                    Archive n;
                    try { n = a.OpenNested(e, a.DisplayName + "/" + e.Index); }
                    catch (Exception ex) { onError?.Invoke($"{a.DisplayName}/{e.Index}: {ex.Message}"); continue; }
                    stack.Push(n);
                }
        }
    }
}
