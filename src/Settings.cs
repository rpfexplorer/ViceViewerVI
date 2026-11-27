using System.Text.Json;

namespace ViceViewerVI;

// Settings in settings.json next to the exe (errors.log too): the dump folder and, optionally, another eboot.bin.
public sealed class Settings
{
    public string? DumpFolder { get; set; }                                 // the last folder opened; null until one is chosen
    public List<string> RecentFolders { get; set; } = new();

    public void Remember(string folder)
    {
        DumpFolder = folder;
        RecentFolders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
        RecentFolders.Insert(0, folder);
        if (RecentFolders.Count > 8) RecentFolders.RemoveRange(8, RecentFolders.Count - 8);
        Save();
    }
    public string? Eboot { get; set; }
    public List<string> Favorites { get; set; } = new();
    public string? LastExportFolder { get; set; }
    public double Zoom { get; set; } = 1.0;                                 // View > Zoom, 0.8 to 1.3
    public bool ShowPhysical { get; set; }                                   // View > Show physical archive files

    public string EbootPath(string dump) => string.IsNullOrEmpty(Eboot) ? Path.Combine(dump, "eboot.bin") : Eboot!;

    public static string Folder => AppContext.BaseDirectory;   // the exe's folder, also for a single-file build
    static string File_ => Path.Combine(Folder, "settings.json");

    // the app's one instance: the main window and the viewers' save dialogs share it, so neither overwrites the other's change
    public static Settings Shared { get; } = Load();

    public void RememberExportFolder(string savedFile) { LastExportFolder = Path.GetDirectoryName(savedFile); Save(); }

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_)) ?? new(); }
        catch { return new(); }
    }

    // What a game folder must hold: eboot.bin with a readable key table, and .rpf archives this app can open.
    // Returns null when the folder is usable, otherwise what is missing, in plain words.
    public static string? CheckFolder(string folder, string? ebootOverride)
    {
        if (!Directory.Exists(folder)) return $"The folder {folder} does not exist.";
        string eboot = string.IsNullOrEmpty(ebootOverride) ? Path.Combine(folder, "eboot.bin") : ebootOverride!;
        if (!File.Exists(eboot)) return "There is no eboot.bin in this folder. Choose the game's folder itself (the one that holds eboot.bin).";
        Core.CryptoContext crypto;
        try { crypto = new Core.CryptoContext(new Core.Eboot(eboot)); }
        catch (Exception ex) { return "eboot.bin is there, but its key table cannot be read: " + ex.Message; }
        string? rpf = Directory.EnumerateFiles(folder, "*.rpf").FirstOrDefault()
                      ?? Directory.EnumerateFiles(folder, "*.rpf", SearchOption.AllDirectories).FirstOrDefault();
        if (rpf == null) return "There are no .rpf archives in this folder.";
        var head = new byte[4];
        using (var f = File.OpenRead(rpf)) f.ReadExactly(head);
        if (!Core.Archive.LooksLikeRpf9(head)) return $"{Path.GetFileName(rpf)} is not an RPF9 archive (no RPF9 magic).";
        try
        {
            using var src = new Core.FileSource(rpf);
            var a = new Core.Archive(crypto, src, Path.GetFileName(rpf));
            if (a.Problem != null) return $"{Path.GetFileName(rpf)} cannot be opened with this eboot.bin: {a.Problem}";
        }
        catch (Exception ex) { return $"{Path.GetFileName(rpf)} cannot be opened with this eboot.bin: {ex.Message}"; }
        return null;
    }

    // In a folder the app may not write to (Program Files, a read-only share) settings are just not remembered.
    public void Save()
    {
        try { File.WriteAllText(File_, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
