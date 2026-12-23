using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;

namespace DropLane;

/// <summary>Something offered to the phone: a file on this PC, or a piece of text.</summary>
public sealed record OutItem(string Id, string Name, string? FilePath, string? Text, long Size);

/// <summary>Something that arrived from a device.</summary>
public sealed record InItem(string Name, string? FilePath, string? Text, long Size, string From);

/// <summary>How much of an interruptible upload has arrived.</summary>
public sealed record UploadState(long Received, bool Done);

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

    private sealed class Partial(string path)
    {
        public readonly string Path = path;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public CancellationTokenSource? Active;
        public DateTime Touched = DateTime.UtcNow;
        public bool Done;
        public long Size;

        /// <summary>Stops a request that may be stuck on a dead connection, so a new one can continue its work.</summary>
        public async Task TakeOver(CancellationToken ct)
        {
            Volatile.Read(ref Active)?.Cancel();
            await Gate.WaitAsync(ct);
        }
    }

    private readonly ConcurrentDictionary<string, Partial> _partials = new();

    /// <summary>Where to continue an upload. Zero when nothing is known about it.</summary>
    public async Task<UploadState> UploadProgress(string id, CancellationToken ct)
    {
        if (!_partials.TryGetValue(id, out var p)) return new(0, false);
        await p.TakeOver(ct);
        try { return p.Done ? new(p.Size, true) : new(File.Exists(p.Path) ? new FileInfo(p.Path).Length : 0, false); }
        finally { p.Gate.Release(); }
    }

    /// <summary>Adds to an upload that may arrive over several connections. What arrived before a break is kept.</summary>
    /// <returns>The state afterwards, or null when <paramref name="offset"/> is not where the file ends.</returns>
    public async Task<UploadState?> ReceivePart(Stream body, string id, string rawName, long offset, long size, string from, CancellationToken ct)
    {
        DropOldParts();
        var folder = Directory.CreateDirectory(settings.Folder).FullName;
        var p = _partials.GetOrAdd(id, _ => new Partial(Path.Combine(folder, $".{NewId()}.part")));
        await p.TakeOver(ct);
        try
        {
            if (p.Done) return new(p.Size, true);
            using var mine = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Volatile.Write(ref p.Active, mine);
            try
            {
                var isNew = !File.Exists(p.Path);
                if (offset != (isNew ? 0 : new FileInfo(p.Path).Length)) return null;
                if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < size - offset + 50_000_000) throw new NoSpaceException();
                await using (var file = new FileStream(p.Path, new FileStreamOptions
                {
                    Mode = isNew ? FileMode.CreateNew : FileMode.Open, Access = FileAccess.Write, Share = FileShare.Read,
                    BufferSize = 1 << 18, Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                    PreallocationSize = isNew ? size : 0, // one stretch of disk instead of many pieces
                }))
                {
                    if (isNew) File.SetAttributes(p.Path, FileAttributes.Hidden);
                    file.Position = offset;
                    await body.CopyToAsync(file, 1 << 18, mine.Token);
                }
            }
            finally { Volatile.Write(ref p.Active, null); p.Touched = DateTime.UtcNow; }

            var length = new FileInfo(p.Path).Length;
            if (length < size) return new(length, false);
            if (length > size) { File.Delete(p.Path); throw new InvalidDataException(); }
            File.SetAttributes(p.Path, FileAttributes.Normal);
            var final = MoveToFreeName(p.Path, folder, SafeName(rawName));
            (p.Done, p.Size) = (true, size);
            Received?.Invoke(new InItem(Path.GetFileName(final), final, null, size, from));
            return new(size, true);
        }
        finally { p.Gate.Release(); }
    }

    private void DropOldParts()
    {
        foreach (var (id, p) in _partials)
        {
            if (DateTime.UtcNow - p.Touched < TimeSpan.FromHours(12) || !p.Gate.Wait(0)) continue;
            try { _partials.TryRemove(id, out _); if (!p.Done) File.Delete(p.Path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            finally { p.Gate.Release(); }
        }
    }

    /// <summary>Removes unfinished uploads left from last time.</summary>
    public void CleanParts()
    {
        try
        {
            if (!Directory.Exists(settings.Folder)) return;
            foreach (var f in new DirectoryInfo(settings.Folder).EnumerateFiles(".*.part", new EnumerationOptions { AttributesToSkip = 0 }))
                if (System.Text.RegularExpressions.Regex.IsMatch(f.Name, @"^\.[0-9a-f]{12}\.part$")) f.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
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
