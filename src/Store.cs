using System.IO.Compression;
using System.Text;

namespace DropLane;

/// <summary>Something offered to the phone: a file on this PC, or a piece of text.</summary>
public sealed record OutItem(string Id, string Name, string? FilePath, string? Text, long Size);

/// <summary>Something that arrived from a device.</summary>
public sealed record InItem(string Name, string? FilePath, string? Text, long Size, string From);

/// <summary>Holds what is on offer and saves what arrives.</summary>
public sealed class Store(Settings settings, string tempDir)
{
    private readonly List<OutItem> _out = [];
    private readonly Lock _lock = new();

    public event Action? OutChanged;
    public event Action<InItem>? Received;

    public IReadOnlyList<OutItem> Out { get { lock (_lock) return [.. _out]; } }
    public OutItem? Find(string id) { lock (_lock) return _out.Find(i => i.Id == id); }

    public void AddPath(string path)
    {
        if (Directory.Exists(path))
        {
            // Phones cannot receive a folder, so it travels as a zip.
            var name = SafeName(new DirectoryInfo(path).Name) + ".zip";
            var dir = Directory.CreateDirectory(Path.Combine(tempDir, NewId())).FullName;
            var zip = Path.Combine(dir, name);
            ZipFile.CreateFromDirectory(path, zip, CompressionLevel.Fastest, true);
            path = zip;
        }
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists) throw new FileNotFoundException("File not found", full);
        lock (_lock)
        {
            _out.RemoveAll(i => string.Equals(i.FilePath, full, StringComparison.OrdinalIgnoreCase));
            _out.Insert(0, new OutItem(NewId(), info.Name, full, null, info.Length));
        }
        OutChanged?.Invoke();
    }

    public void AddText(string text)
    {
        var line = text.Trim().ReplaceLineEndings(" ");
        lock (_lock)
            _out.Insert(0, new OutItem(NewId(), line.Length > 80 ? line[..80] + "…" : line, null, text, Encoding.UTF8.GetByteCount(text)));
        OutChanged?.Invoke();
    }

    public string NewTempFile(string name) =>
        Path.Combine(Directory.CreateDirectory(Path.Combine(tempDir, NewId())).FullName, name);

    public void Remove(string id) { lock (_lock) _out.RemoveAll(i => i.Id == id); OutChanged?.Invoke(); }
    public void Clear() { lock (_lock) _out.Clear(); OutChanged?.Invoke(); }

    public void ReceiveText(string text, string from)
    {
        var line = text.Trim().ReplaceLineEndings(" ");
        Received?.Invoke(new InItem(line.Length > 200 ? line[..200] + "…" : line, null, text, text.Length, from));
    }

    /// <summary>Streams to a hidden part file first, so a broken transfer never looks finished.</summary>
    public async Task<string> ReceiveFile(Stream body, string rawName, long? length, string from, CancellationToken ct)
    {
        var folder = Directory.CreateDirectory(settings.Folder).FullName;
        if (length is { } need && new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < need + 50_000_000)
            throw new NoSpaceException();

        var part = Path.Combine(folder, $".{NewId()}.part");
        try
        {
            long size;
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 17, true))
            {
                File.SetAttributes(part, FileAttributes.Hidden);
                await body.CopyToAsync(file, 1 << 17, ct);
                size = file.Length;
            }
            File.SetAttributes(part, FileAttributes.Normal);
            var final = MoveToFreeName(part, folder, SafeName(rawName));
            Received?.Invoke(new InItem(Path.GetFileName(final), final, null, size, from));
            return Path.GetFileName(final);
        }
        catch
        {
            try { File.Delete(part); } catch (IOException) { }
            throw;
        }
    }

    private static string MoveToFreeName(string part, string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var n = 1; ; n++)
        {
            var target = Path.Combine(folder, n == 1 ? name : $"{stem} ({n}){ext}");
            if (Path.Exists(target)) continue;
            try { File.Move(part, target, false); return target; }
            catch (IOException) when (Path.Exists(target)) { } // another upload took the name first
        }
    }

    /// <summary>Turns a name chosen by a remote device into one that is safe to create on Windows.</summary>
    public static string SafeName(string raw)
    {
        var name = raw[(raw.LastIndexOfAny(['/', '\\']) + 1)..];
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormC))
        {
            // Format characters can make "exe.jpg" display in reverse, so they are dropped.
            if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) continue;
            sb.Append(bad.Contains(c) ? '_' : c);
        }
        name = sb.ToString().Trim().TrimEnd('.', ' ');
        if (name.Trim('.', '_', ' ') == "") name = "file";
        var ext = Path.GetExtension(name);
        if (ext.Length > 20) ext = "";
        var stem = name[..^ext.Length];
        if (stem.Length > 120) stem = stem[..120].TrimEnd();
        var device = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT")) && !char.IsAsciiLetter(device[3])))
            stem = "_" + stem;
        return stem + ext;
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];
}

public sealed class NoSpaceException : IOException;
