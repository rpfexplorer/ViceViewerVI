using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// Find in files: searches the decoded content of text files (line by line, streamed), RBF0 and PSO records (their XML
// form: field names and values, with the record path) and fxdb effect, technique and program names. Other formats are
// skipped by type. Files are handed out in archive and offset order to ProcessorCount - 1 workers.
public sealed record FindHit(string Address, int Line, string Where, string Snippet, int At, int Len, string Kind);

public sealed class FindStats
{
    public int Total, Done, Skipped, Failed, Matches;
    public long Bytes;
    public bool Listing = true, Capped;
    public double ListSeconds;
    public readonly ConcurrentDictionary<string, long> Ticks = new();   // worker time per kind, for --find
    public readonly ConcurrentQueue<string> Errors = new();   // the files that could not be read, with the reason
    public readonly Stopwatch Clock = Stopwatch.StartNew();
}

public static class FindInFiles
{
    public const int MaxHits = 100_000, MaxHitsPerFile = 1_000;   // shortcut: later hits are counted, not listed

    public static Regex Build(string text, bool matchCase, bool wholeWord, bool regex)
    {
        string p = regex ? text : Regex.Escape(text);
        if (wholeWord) p = $@"(?<![\w]){p}(?![\w])";
        // the time limit stops a runaway user regex; the timeout counts that file as failed
        return new Regex(p, (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    // scope: a folder, an archive or the dump's root node. hit is called from worker threads.
    public static void Run(ExplorerContext ctx, Node scope, Regex rx, FindStats st, Action<FindHit> hit, CancellationToken ct)
    {
        string baseAddr = scope.Parent?.Address ?? "";
        string Addr(string rel)
        {
            if (scope.Parent == null) { int s = rel.IndexOf('/'); rel = s < 0 ? "" : rel[(s + 1)..]; }
            string a = baseAddr.Length == 0 ? rel : baseAddr + "/" + rel;
            return DiskFolderNode.MergeConcat ? Walk.Logical(a) : a;
        }
        // 1. list everything in the scope; keep the searchable files, in archive and offset order
        var work = new List<(Extractor.Job job, string kind)>();
        foreach (var g in Extractor.Expand(ctx, new[] { scope }).GroupBy(j => (object?)j.Archive ?? "local"))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var j in g.OrderBy(j => j.Entry?.Offset ?? 0))
            {
                string? kind = Kind(j);
                if (kind == null) st.Skipped++; else work.Add((j, kind));
            }
        }
        st.Total = work.Count; st.Listing = false; st.ListSeconds = st.Clock.Elapsed.TotalSeconds;
        // 2. search; NoBuffering hands the files out in order, so each archive file is read front to back
        var opt = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1), CancellationToken = ct };
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(work, EnumerablePartitionerOptions.NoBuffering), opt, w =>
        {
            int n = 0;
            void Hit(int line, string where, string text, Match m)
            {
                Interlocked.Increment(ref st.Matches);
                if (++n > MaxHitsPerFile || st.Matches > MaxHits) { st.Capped = true; return; }
                var (snip, at) = Snippet(text, m.Index, m.Length);
                hit(new FindHit(Addr(w.job.Rel) + (w.kind == "fxdb" ? "/" + where : ""), line, where, snip, at, m.Length, w.kind));
            }
            long t0 = Stopwatch.GetTimestamp();
            try
            {
                long bytes = w.kind switch
                {
                    "text" => SearchText(w.job, rx, Hit, ct),
                    "rbf" or "pso" => SearchRecords(ctx, w.job, w.kind, rx, Hit),
                    _ => SearchFxdb(w.job, rx, Hit),
                };
                Interlocked.Add(ref st.Bytes, bytes);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Interlocked.Increment(ref st.Failed); st.Errors.Enqueue($"{w.job.Rel}: {ex.Message}"); }
            st.Ticks.AddOrUpdate(w.kind, Stopwatch.GetTimestamp() - t0, (_, v) => v + Stopwatch.GetTimestamp() - t0);
            Interlocked.Increment(ref st.Done);
        });
    }

    // text, rbf, pso, fxdb, or null (skipped by type: resources, textures, audio, movies, binaries)
    static string? Kind(Extractor.Job j)
    {
        if (j.Item != null) return null;
        string name = j.Rel[(j.Rel.LastIndexOf('/') + 1)..];
        if (j.LocalPath != null)
        {
            var head = new byte[4096];
            int n;
            try { using var f = File.OpenRead(j.LocalPath); n = f.Read(head, 0, head.Length); } catch { return null; }
            return Viewers.Kind(name, head.AsSpan(0, n));
        }
        var e = j.Entry;
        if (e.ResType >= 0 || e.IsDirectoryLike || e.Size == 0) return null;
        switch (e.Magic)
        {
            case "XML" or "TEXT": return "text";
            case "RBF0": return "rbf";
            case "PSIN": return "pso";
            case "SGD5": return "fxdb";
            case "BIN":
                // a .meta or .txt with bytes the 64-byte probe did not call text: look at more of it
                int dot = name.LastIndexOf('.');
                if (dot < 0 || !Viewers.TextExt.Contains(name[(dot + 1)..])) return null;
                try { return Viewers.Kind(name, j.Archive.ReadDecoded(e, 4096)) == "text" ? "text" : null; } catch { return null; }
            default: return null;
        }
    }

    // Line by line from the decoded stream; never the whole file in memory. Line numbers as the text viewer counts them.
    static long SearchText(Extractor.Job j, Regex rx, Action<int, string, string, Match> hit, CancellationToken ct)
    {
        using var s = j.LocalPath != null ? File.OpenRead(j.LocalPath) : j.Archive.OpenDecoded(j.Entry);
        using var r = new StreamReader(s, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16);
        int no = 0;
        string? line;
        while ((line = ReadLine(r)) != null)
        {
            no++;
            if ((no & 1023) == 0) ct.ThrowIfCancellationRequested();
            var m = rx.Match(line);
            if (m.Success) hit(no, "", line, m);   // one hit per line; the viewer marks every match
        }
        return j.LocalPath != null ? new FileInfo(j.LocalPath).Length : j.Entry.Size;
    }

    // Splits at '\n' only (and drops a trailing '\r'), like TextView.Split, so a hit's line number is the viewer's.
    static string? ReadLine(StreamReader r)
    {
        var sb = new StringBuilder();
        int c;
        while ((c = r.Read()) >= 0)
        {
            if (c == '\n') return sb.Length > 0 && sb[^1] == '\r' ? sb.ToString(0, sb.Length - 1) : sb.ToString();
            sb.Append((char)c);
        }
        return sb.Length > 0 || !r.EndOfStream ? sb.ToString() : null;
    }

    // RBF0 and PSO: field names, attributes and values of every record node; a hit names its record path (the element
    // names of the viewer's XML tab, which RecordLine finds again).
    static long SearchRecords(ExplorerContext ctx, Extractor.Job j, string kind, Regex rx, Action<int, string, string, Match> hit)
    {
        var data = j.LocalPath != null ? File.ReadAllBytes(j.LocalPath) : j.Archive.ReadDecoded(j.Entry);
        var root = kind == "rbf" ? Rbf.Parse(data) : Pso.Parse(data, ctx.Names.Joaat, ctx.Names.PathOf);
        var path = new List<string>();
        void Walk(RbfNode n)
        {
            path.Add(System.Xml.XmlConvert.EncodeLocalName(n.Name));
            string? text = null;
            bool Try(string s) { var m = rx.Match(s); if (!m.Success) return false; hit(0, string.Join("/", path), s, m); return true; }
            if (!Try(n.Name))
            {
                bool found = false;
                foreach (var (an, av) in n.Attributes) if (Try(text = $"{an}=\"{av}\"")) { found = true; break; }
                if (!found && (n.Value ?? n.Text) is { } v) Try(v.Length > 2000 ? v[..2000] : v);
            }
            foreach (var c in n.Children) Walk(c);
            path.RemoveAt(path.Count - 1);
        }
        Walk(root);
        return data.Length;
    }

    // The line of the viewer's XML tab (TextView.Split of Rbf.ToXml) for a record hit: the first line inside the
    // record path that matches. 0 when none does.
    public static int RecordLine(List<TextView.Line> lines, string where, Regex rx)
    {
        var path = new List<string>();
        foreach (var l in lines)
        {
            string t = l.Text.TrimStart();
            bool open = t.StartsWith('<') && !t.StartsWith("</") && !t.StartsWith("<?") && !t.StartsWith("<!");
            string name = open ? new string(t.Skip(1).TakeWhile(ch => ch is not (' ' or '>' or '/')).ToArray()) : "";
            if (open) path.Add(name);
            if (string.Join("/", path) == where && rx.IsMatch(l.Text)) return l.No;
            if (open && (t.EndsWith("/>") || t.Contains("</" + name + ">"))) path.RemoveAt(path.Count - 1);
            else if (t.StartsWith("</") && path.Count > 0) path.RemoveAt(path.Count - 1);
        }
        return 0;
    }

    // fxdb: effect, technique and program names; the hit's address is the item's address in the fxdb folder.
    static long SearchFxdb(Extractor.Job j, Regex rx, Action<int, string, string, Match> hit)
    {
        var fx = Fxdb.Parse(j.Archive.ReadDecoded(j.Entry));
        void Try(string text, string where) { var m = rx.Match(text); if (m.Success) hit(0, where, text, m); }
        foreach (var e in fx.Effects)
        {
            Try(e.Name, $"Effects/{e.Name}");
            foreach (var t in e.Techniques) Try(t.Name, $"Effects/{e.Name}/{t.Name}");
        }
        for (int s = 0; s < fx.Programs.Length; s++)
        {
            var dup = fx.Programs[s].GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var p in fx.Programs[s]) Try(p.Name, $"Programs/{Fxdb.StageNames[s]}/{(dup.Contains(p.Name) ? $"{p.Name} #{p.Index}" : p.Name)}");
        }
        return j.Entry.Size;
    }

    // Up to 60 characters before the match and the rest of 200 after it.
    static (string, int) Snippet(string text, int at, int len)
    {
        int from = Math.Max(0, at - 60);
        while (from < at && char.IsWhiteSpace(text[from])) from++;
        int to = Math.Min(text.Length, Math.Max(at + len, from + 200));
        string s = (from > 0 ? "…" : "") + text[from..to] + (to < text.Length ? "…" : "");
        return (s, at - from + (from > 0 ? 1 : 0));
    }
}
