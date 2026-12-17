using System.Text;
using System.Text.Json;
using System.Xml;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// --export-records: the data records of an archive (data.rpf by default, nested archives included) as XML or JSON.
// RBF0 and PSO (PSIN) files are converted; XML/meta files are written as they are (or converted to JSON). PSO members
// whose type is not decoded are written as hex with a note, so every file exports.
public static class RecordExport
{
    public static int Run(string dump, string ebootPath, string[] args)
    {
        string Arg(string n, string d) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : d; }
        string target = Arg("--out", "");
        if (target == "") { Console.WriteLine("--export-records --out <folder> [--archive data.rpf] [--json]"); return 1; }
        var crypto = new CryptoContext(new Eboot(ebootPath));
        var names = new NameDictionary();
        names.LoadBuiltIn();
        var ctx = new ExplorerContext(crypto, names, dump);
        string r = Export(ctx, Arg("--archive", "data.rpf"), target, args.Contains("--json"), new ConsoleSink(), CancellationToken.None);
        Console.WriteLine(r);
        return r.StartsWith("SUCCESS") ? 0 : 2;
    }

    public static string Export(ExplorerContext ctx, string archiveRel, string target, bool json, IProgressSink p, CancellationToken ct)
    {
        if (Extractor.IsInside(target, ctx.DumpFolder)) throw new InvalidOperationException("refusing to write into the dump folder");
        // "<x>.rpf" and its rest "<x>_concat.rpf" are one archive in the explorer: export both into one folder
        var jobs = new List<Extractor.Job>();
        foreach (var rel in new[] { archiveRel, archiveRel[..^4] + "_concat.rpf" })
        {
            string path = Path.Combine(ctx.DumpFolder, rel);
            if (rel != archiveRel && !GameFs.FileExists(path)) continue;
            var a = new Archive(ctx.Crypto, GameFs.Open(path), rel);
            if (a.Problem != null) throw new InvalidDataException($"{rel}: {a.Problem}");
            jobs.AddRange(Extractor.Contents(ctx, a, Path.GetFileNameWithoutExtension(archiveRel)));
        }
        int rbf = 0, xml = 0, pso = 0, other = 0, failed = 0, i = 0;
        foreach (var j in jobs)
        {
            ct.ThrowIfCancellationRequested();
            p.Report((double)i++ / jobs.Count, j.Rel);
            if (j.Entry.ResType >= 0) continue;   // resources are not records
            string outPath = Path.Combine(target, Extractor.Safe(j.Rel));
            try
            {
                byte[] b = j.Archive.ReadDecoded(j.Entry);
                string m = Formats.Magic(b.AsSpan(0, Math.Min(64, b.Length)));
                string stem = StripExt(outPath);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                switch (m)
                {
                    case "RBF0":
                        var root = Rbf.Parse(b);
                        File.WriteAllText(stem + (json ? ".json" : ".xml"), json ? Rbf.ToJson(root) : Rbf.ToXml(root));
                        rbf++; break;
                    case "XML":
                        if (json) File.WriteAllText(stem + ".json", XmlToJson(b)); else File.WriteAllBytes(stem + ".xml", b);
                        xml++; break;
                    case "PSIN":
                        var proot = Pso.Parse(b, ctx.Names.Joaat, ctx.Names.PathOf);
                        File.WriteAllText(stem + (json ? ".json" : ".xml"), json ? Rbf.ToJson(proot) : Rbf.ToXml(proot));
                        pso++; break;
                    default:
                        other++; break;
                }
            }
            catch (Exception ex) { failed++; p.Log($"FAILED {j.Rel}: {ex.Message}"); }
        }
        bool all = failed == 0;
        return $"{(all ? "SUCCESS" : "INCOMPLETE")}: {rbf} RBF0 records and {xml} XML documents written as {(json ? "JSON" : "XML")} to {target}; " +
               $"{pso} PSO files decoded; {failed} failed; {other} other files skipped.";
    }

    static string StripExt(string p)
    {
        string d = Path.GetDirectoryName(p)!, f = Path.GetFileName(p);
        int dot = f.LastIndexOf('.');
        return Path.Combine(d, dot > 0 ? f[..dot] : f);
    }

    static string XmlToJson(byte[] b)
    {
        var doc = new XmlDocument { XmlResolver = null };
        using (var r = XmlReader.Create(new MemoryStream(b), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore })) doc.Load(r);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            void Write(XmlElement e)
            {
                w.WriteStartObject();
                w.WriteString("name", e.Name);
                if (e.Attributes.Count > 0)
                {
                    w.WriteStartObject("attributes");
                    foreach (XmlAttribute at in e.Attributes) w.WriteString(at.Name, at.Value);
                    w.WriteEndObject();
                }
                var kids = e.ChildNodes.OfType<XmlElement>().ToList();
                string text = string.Concat(e.ChildNodes.OfType<XmlText>().Select(t => t.Value)).Trim();
                if (text.Length > 0) w.WriteString("text", text);
                if (kids.Count > 0)
                {
                    w.WriteStartArray("children");
                    foreach (var k in kids) Write(k);
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            Write(doc.DocumentElement!);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
