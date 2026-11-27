using System.Windows;
using System.Windows.Controls;
using ViceViewerVI.Core;

namespace ViceViewerVI;

public interface IProgressSink
{
    void Report(double fraction, string text);
    void Log(string line);
}

// For the command line: progress is not shown, log lines go to the console.
public sealed class ConsoleSink : IProgressSink
{
    public void Report(double fraction, string text) { }
    public void Log(string line) => Console.WriteLine(line);
}

// What the extract window needs beyond IProgressSink: the job list, bytes as they are written, and each file's outcome.
public interface IExtractSink
{
    void Begin(IReadOnlyList<(string rel, long size)> files, long totalBytes);
    void Bytes(int index, long doneBytes);
    void FileDone(int index, string path, string? error);   // error null: written
}

// Writes entries out, decoded (decrypted + inflated) or raw (the bytes as stored). Never into the dump folder.
public static class Extractor
{
    public static bool IsInside(string target, string dump)
    {
        string t = Path.GetFullPath(target).TrimEnd('\\', '/') + "\\", d = Path.GetFullPath(dump).TrimEnd('\\', '/') + "\\";
        return t.StartsWith(d, StringComparison.OrdinalIgnoreCase);
    }

    // Every save dialog's check: true, with a message, when the chosen path is inside the read-only dump folder.
    public static bool RefuseInDump(Window? owner, string path, string dump)
    {
        if (!IsInside(path, dump)) return false;
        const string text = "The dump folder is read only: pick a folder outside it.";
        if (owner != null) MessageBox.Show(owner, text, "Vice Viewer VI", MessageBoxButton.OK, MessageBoxImage.Warning);
        else MessageBox.Show(text, "Vice Viewer VI", MessageBoxButton.OK, MessageBoxImage.Warning);
        return true;
    }

    // An archive entry, or a loose local file of the dump (LocalPath set; Archive and Entry are null).
    public record Job(Archive Archive, Entry Entry, string Rel, string? LocalPath = null, VirtualItemNode? Item = null)
    {
        public long Length(bool raw) => Item != null ? Item.Size ?? 0 : LocalPath != null ? new FileInfo(LocalPath).Length : raw ? Entry.OnDisk : Entry.Size;
    }

    // Expands the selection into (archive, entry, relative path) jobs. Containers export their contents.
    public static IEnumerable<Job> Expand(ExplorerContext ctx, IEnumerable<Node> nodes, string prefix = "")
    {
        foreach (var n in nodes)
        {
            string rel = prefix.Length == 0 ? n.Name : prefix + "/" + n.Name;
            switch (n)
            {
                case EntryNode en: yield return new Job(en.Entry.Archive, en.Entry, rel); break;
                case ArchiveFolderNode f: foreach (var j in Expand(ctx, f.Items.ToList(), rel)) yield return j; break;
                case ArchiveNode an:
                {
                    // a merged root archive ("<x>.rpf" + "<x>_concat.rpf") exports both files' entries into one folder
                    var archives = an.Archives.Count > 0 ? an.Archives
                        : an.FilePath != null ? an.FilePaths.Select(p => new Archive(ctx.Crypto, new FileSource(p), Path.GetFileName(p))).ToList()
                        : new List<Archive> { an.ParentArchive!.OpenNested(an.Entry!, an.Name) };
                    foreach (var a in archives)
                    {
                        if (a.Problem != null) throw new InvalidDataException($"{rel}: {a.Problem}");
                        foreach (var j in Contents(ctx, a, rel)) yield return j;
                    }
                    break;
                }
                case LocalFileNode lf: yield return new Job(null!, null!, rel, lf.FullPath); break;
                case VirtualItemNode vi: yield return new Job(null!, null!, rel, null, vi); break;
                case VirtualFolderNode vf: foreach (var j in Expand(ctx, vf.Built, rel)) yield return j; break;
                case DiskFolderNode d:
                    foreach (var f in Directory.EnumerateFiles(d.FullPath, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)))
                        yield return new Job(null!, null!, rel + "/" + Path.GetRelativePath(d.FullPath, f).Replace('\\', '/'), f);
                    foreach (var f in Walk.RootArchives(d.FullPath))
                    {
                        var a = new Archive(ctx.Crypto, new FileSource(f), Path.GetFileName(f));
                        string r = rel + "/" + Path.GetRelativePath(d.FullPath, f).Replace('\\', '/');
                        if (a.Problem != null) throw new InvalidDataException($"{r}: {a.Problem}");
                        foreach (var j in Contents(ctx, a, r)) yield return j;
                    }
                    break;
                case SearchResultNode: break;
            }
        }
    }

    // Every entry of an archive, nested archives as folders of their contents.
    public static IEnumerable<Job> Contents(ExplorerContext ctx, Archive a, string rel)
    {
        foreach (var e in a.Entries)
        {
            bool nested = Walk.IsNested(e);
            var (p, _, _) = EntryNaming.Resolve(e, ctx.Names);
            if (nested)
            {
                var n = a.OpenNested(e, p);
                if (n.Problem != null) throw new InvalidDataException($"{rel}/{p}: {n.Problem}");
                foreach (var j in Contents(ctx, n, rel + "/" + p)) yield return j;
            }
            else yield return new Job(a, e, rel + "/" + p);
        }
    }

    public static string Safe(string rel)
    {
        var bad = Path.GetInvalidFileNameChars();
        return string.Join(Path.DirectorySeparatorChar, rel.Split('/').Select(s =>
        {
            var c = s.Select(ch => bad.Contains(ch) ? '_' : ch).ToArray();
            var r = new string(c).TrimEnd('.', ' ');
            return r.Length == 0 ? "_" : r;
        }));
    }

    public static string Run(ExplorerContext ctx, List<Node> nodes, string target, bool raw, IProgressSink p, CancellationToken ct)
    {
        if (IsInside(target, ctx.DumpFolder)) throw new InvalidOperationException("refusing to write into the dump folder");
        p.Report(0, "Listing the files...");
        var jobs = new List<Job>();
        foreach (var j in Expand(ctx, nodes)) { jobs.Add(j); ct.ThrowIfCancellationRequested(); if (jobs.Count % 5000 == 0) p.Report(0, $"Listing the files... {jobs.Count:N0}"); }
        long total = jobs.Sum(j => j.Length(raw)), done = 0;
        int ok = 0, failed = 0;
        var buf = new byte[1 << 20];
        var x = p as IExtractSink;
        x?.Begin(jobs.Select(j => (j.Rel, j.Length(raw))).ToList(), total);
        for (int i = 0; i < jobs.Count; i++)
        {
            var j = jobs[i];
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(target, Safe(j.Rel) + (raw && j.Item == null && j.LocalPath == null && (j.Entry.Codec != 0 || j.Entry.Enc != null) ? ".raw" : ""));
            p.Report(total == 0 ? 1 : (double)done / total, $"{ok + failed + 1:N0}/{jobs.Count:N0}  {j.Rel}");
            try
            {
                long start = done;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (Directory.Exists(path)) path += "_file";
                using var src = j.Item != null ? new MemoryStream(j.Item.Read()) : j.LocalPath != null ? File.OpenRead(j.LocalPath) : raw ? j.Archive.OpenRaw(j.Entry) : j.Archive.OpenDecoded(j.Entry);
                using (var dst = File.Create(path))
                {
                    int n;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        dst.Write(buf, 0, n); done += n;
                        x?.Bytes(i, done);
                    }
                }
                // a converted item (a PNG of a texture) is written at another size than the one listed: count the listed one
                if (j.Item != null) { done = start + j.Length(raw); x?.Bytes(i, done); }
                ok++;
                x?.FileDone(i, path, null);
            }
            catch (OperationCanceledException) { TryDelete(path); throw; }
            catch (Exception ex) { failed++; p.Log($"FAILED {j.Rel}: {ex.Message}"); TryDelete(path); x?.FileDone(i, path, ex.Message); }
        }
        return $"{ok:N0} files written to {target}" + (failed > 0 ? $", {failed:N0} failed (see the log)" : "") + $" ({SizeConverter.Format(done)}).";
    }

    static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
}

// A small progress window with Cancel; the work runs on a thread pool thread.
public sealed class ProgressWindow : Window, IProgressSink
{
    readonly ProgressBar _bar = new() { Height = 6, Maximum = 1, Margin = new Thickness(0, 8, 0, 8) };
    readonly TextBlock _text = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBox _log = new() { IsReadOnly = true, Height = 180, FontFamily = new System.Windows.Media.FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap };
    readonly Button _btn = new() { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
    readonly CancellationTokenSource _cts = new();
    DateTime _last;

    ProgressWindow(Window owner, string title)
    {
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Title = title; Owner = owner; Width = 640; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var sp = new StackPanel { Margin = new Thickness(14) };
        sp.Children.Add(_text); sp.Children.Add(_bar); sp.Children.Add(_log); sp.Children.Add(_btn);
        Content = sp;
        _btn.Click += (_, _) => { if (_cts.IsCancellationRequested || (string)_btn.Content == "Close") Close(); else { _cts.Cancel(); _text.Text = "Cancelling..."; } };
        Closing += (_, _) => _cts.Cancel();
    }

    public static void Run(Window owner, string title, Func<IProgressSink, CancellationToken, string> work)
    {
        var w = new ProgressWindow(owner, title);
        w.Show();
        Task.Run(() =>
        {
            try { return work(w, w._cts.Token); }
            catch (OperationCanceledException) { return "Cancelled."; }
            catch (Exception ex) { return "Stopped: " + ex.Message; }
        }).ContinueWith(t => w.Dispatcher.Invoke(() =>
        {
            w._text.Text = t.Result; w._bar.Value = 1; w._btn.Content = "Close";
        }));
    }

    public void Report(double fraction, string text)
    {
        if ((DateTime.UtcNow - _last).TotalMilliseconds < 100) return;
        _last = DateTime.UtcNow;
        Dispatcher.BeginInvoke(() => { _bar.Value = fraction; _text.Text = text; });
    }

    public void Log(string line) => Dispatcher.BeginInvoke(() => { _log.AppendText(line + Environment.NewLine); _log.ScrollToEnd(); });
}

// Drag out: the selection is extracted (decoded) to a temp folder, then handed to Windows as a file drop.
public static class DragOut
{
    static readonly string Root = Path.Combine(Path.GetTempPath(), "ViceViewerVI-drag");
    const long Limit = 2L << 30;

    public static async void Start(Window owner, ExplorerContext ctx, List<Node> nodes)
    {
        if (nodes.Count == 0 || nodes.Any(n => n is SearchResultNode or DiskFolderNode)) return;
        static long Size(Node n) => n switch
        {
            EntryNode e => e.Entry.Size, ArchiveNode a => a.Entry?.Size ?? long.MaxValue / 4,
            ArchiveFolderNode f => f.Items.Sum(Size), LocalFileNode l => l.Size ?? 0, VirtualItemNode v => v.Size ?? 0,
            VirtualFolderNode vf => vf.Built.Sum(Size), _ => 0,
        };
        long size = nodes.Sum(Size);
        if (size > Limit || nodes.Any(n => n.IsContainer && n is ArchiveNode { FilePath: not null }))
        {
            MessageBox.Show(owner, "That is too much to drag (over 2 GB or a whole archive file): use Extract instead.", "Vice Viewer VI");
            return;
        }
        string dir = Path.Combine(Root, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        // the extract window closes itself when all went well; on a failure it stays open with the list
        var w = await ExtractWindow.ForSelection(owner, ctx, nodes, dir, false, autoClose: true);
        if (!w.Succeeded) return;
        // shortcut: the drop only follows when the button is still held; a long extract means dragging again
        if (System.Windows.Input.Mouse.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
        var paths = Directory.EnumerateFileSystemEntries(dir).ToArray();
        if (paths.Length == 0) return;
        var data = new DataObject(DataFormats.FileDrop, paths);
        DragDrop.DoDragDrop(owner, data, DragDropEffects.Copy);
    }

    public static void Cleanup()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
    }
}
