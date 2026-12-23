using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace DropLane;

/// <summary>Saved preferences, including the key that paired devices hold.</summary>
public sealed class Settings
{
    public string Key { get; set; } = "";
    public string Folder { get; set; } = "";
    public int Port { get; set; } = 53530;
    public bool TrayHintShown { get; set; }

    private string _file = "";

    public static Settings Load(string dataDir, bool isolated)
    {
        Directory.CreateDirectory(dataDir);
        var file = Path.Combine(dataDir, "settings.json");
        Settings? s = null;
        try { if (File.Exists(file)) s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(file)); }
        catch (Exception e) when (e is JsonException or IOException) { }
        s ??= new Settings();
        s._file = file;
        if (s.Key.Length < 22) s.Key = NewKey();
        if (s.Folder == "")
            s.Folder = isolated ? Path.Combine(dataDir, "Received") : Path.Combine(DownloadsFolder(), "DropLane");
        s.Save();
        return s;
    }

    public void ReplaceKey() { Key = NewKey(); Save(); }

    public void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _file, true);
    }

    private static string NewKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern string SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, nint token);

    private static string DownloadsFolder()
    {
        try { return SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0); }
        catch (Exception) { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"); }
    }
}
