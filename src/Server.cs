using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using MinDataRate = Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate;

namespace DropLane;

/// <summary>The web server that Apple devices talk to. Every useful address starts with the secret key.</summary>
public sealed class Server(Settings settings, Store store)
{
    private const long ZipLimit = 3_500_000_000;
    private const int MaxText = 1_000_000;
    private static readonly string[] Devices = ["iPhone", "iPad", "Mac"];
    private static readonly FileExtensionContentTypeProvider Types = MakeTypes();

    private readonly ConcurrentDictionary<Guid, (string Device, Channel<bool> Queue)> _live = new();
    private readonly SemaphoreSlim _restart = new(1, 1);
    private WebApplication? _app;

    public PairingCode Code { get; } = new();
    public event Action? DevicesChanged;
    public IReadOnlyList<string> ConnectedDevices => [.. _live.Values.Select(v => v.Device).Distinct().Order()];

    /// <summary>Starts, or restarts with current settings. Restarting drops every open connection.</summary>
    public async Task Start(bool lan)
    {
        await _restart.WaitAsync();
        try
        {
            await StopApp();
            var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            b.Logging.ClearProviders();
            b.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = null; // videos can be many gigabytes
                k.Limits.MaxRequestBufferSize = 8 << 20; // keeps Wi-Fi busy while the disk catches up
                // Phones pause for a while when the screen locks or a video is paused.
                k.Limits.MinRequestBodyDataRate = new MinDataRate(240, TimeSpan.FromSeconds(30));
                k.Limits.MinResponseDataRate = new MinDataRate(240, TimeSpan.FromSeconds(60));
                k.Listen(lan ? IPAddress.Any : IPAddress.Loopback, settings.Port);
            });
            var app = b.Build();
            Map(app, settings.Key);
            try { await app.StartAsync(); }
            catch { await app.DisposeAsync(); throw; }
            _app = app;
        }
        finally { _restart.Release(); }
    }

    public async Task Stop()
    {
        await _restart.WaitAsync();
        try { await StopApp(); } finally { _restart.Release(); }
    }

    private async Task StopApp()
    {
        if (_app is null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await _app.StopAsync(limit.Token); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
        _app = null;
    }

    public void NotifyDevices() { foreach (var c in _live.Values) c.Queue.Writer.TryWrite(true); }

    private void Map(WebApplication app, string key)
    {
        var keyBytes = Encoding.UTF8.GetBytes(key);
        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h.CacheControl = "no-store";
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "no-referrer"; // the address contains the key
            h.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; media-src 'self'; " +
                                      "connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

            var parts = ctx.Request.Path.Value!.Split('/', 3);
            var first = parts.Length > 1 ? parts[1] : "";
            if (first is "" or "pair" or "style.css" or "icon.png" && parts.Length == 2) { await next(); return; }
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(first), keyBytes))
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("This link no longer works. Scan the code on your PC again.");
                return;
            }
            if (parts.Length == 2) { ctx.Response.Redirect($"/{key}/"); return; }
            try { await next(); }
            catch (NoSpaceException) { await Fail(ctx, 507, "Your PC does not have enough free space."); }
            catch (OperationCanceledException) { }
            catch (IOException) when (ctx.RequestAborted.IsCancellationRequested) { }
            catch (BadHttpRequestException) { await Fail(ctx, 400, "The transfer was interrupted."); }
            catch (InvalidDataException) { await Fail(ctx, 400, "The request was not understood."); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { await Fail(ctx, 500, "Your PC could not read or save the file."); }
        });
        app.UseRouting();

        app.MapGet("/", () => Page("pair.html"));
        app.MapGet("/style.css", () => Page("style.css"));
        app.MapGet("/icon.png", () => Page("icon.png"));
        app.MapPost("/pair", async (HttpContext ctx) =>
        {
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 1000;
            var given = ctx.Request.HasFormContentType ? (await ctx.Request.ReadFormAsync())["code"].ToString() : "";
            return Code.Try(given) switch
            {
                PairingCode.Result.Ok => Results.Redirect($"/{key}/"),
                PairingCode.Result.Locked => Results.Redirect("/?locked"),
                _ => Results.Redirect("/?wrong"),
            };
        });

        var g = app.MapGroup("/" + key);
        g.MapGet("/", () => Page("index.html"));
        g.MapGet("/app.js", () => Page("app.js"));
        g.MapGet("/style.css", () => Page("style.css"));
        g.MapGet("/icon.png", () => Page("icon.png"));
        g.MapGet("/items", () =>
        {
            var items = store.Out;
            return Results.Json(new
            {
                pc = Environment.MachineName,
                canZip = items.Count > 1 && items.Sum(i => i.Size) < ZipLimit,
                items = items.Select(i => new { i.Id, i.Name, i.Size, i.Text, kind = Kind(i) }),
            });
        });
        g.MapGet("/events", Events);
        g.MapGet("/file/{id}", SendFile);
        g.MapGet("/thumb/{id}", (string id) => store.Find(id) is { FilePath: { } p } i
            && (Kind(i) == "image" ? Thumbnail(p) ?? ShellThumbnail.Get(p) : Kind(i) == "video" ? ShellThumbnail.Get(p) : null) is { } jpg
            ? Results.Bytes(jpg, "image/jpeg") : Results.NotFound());
        g.MapGet("/all.zip", SendAll);
        g.MapMethods("/upload", ["POST", "PUT"], (Delegate)Upload);
        g.MapGet("/upload/{id}", async (string id, HttpContext ctx) => Results.Json(await store.UploadProgress(id, ctx.RequestAborted)));
        g.MapPost("/text", async (HttpContext ctx) =>
        {
            ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = MaxText;
            using var r = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var text = await r.ReadToEndAsync(ctx.RequestAborted);
            if (string.IsNullOrWhiteSpace(text)) return Results.Text("There was no text to send.", statusCode: 400);
            store.ReceiveText(text, DeviceOf(ctx));
            return Results.Text("Sent");
        });
    }

    private async Task Events(HttpContext ctx, IHostApplicationLifetime life)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, life.ApplicationStopping);
        var id = Guid.NewGuid();
        var queue = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        ctx.Response.ContentType = "text/event-stream";
        _live[id] = (DeviceOf(ctx), queue);
        DevicesChanged?.Invoke();
        try
        {
            await ctx.Response.WriteAsync("data: changed\n\n", stop.Token);
            while (true)
            {
                await ctx.Response.Body.FlushAsync(stop.Token);
                using var beat = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                beat.CancelAfter(10_000);
                var changed = true;
                try { await queue.Reader.ReadAsync(beat.Token); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { changed = false; }
                await ctx.Response.WriteAsync(changed ? "data: changed\n\n" : ": still here\n\n", stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { _live.TryRemove(id, out _); DevicesChanged?.Invoke(); }
    }

    private IResult SendFile(string id, HttpContext ctx)
    {
        if (store.Find(id) is not { FilePath: { } path } item) return Results.NotFound();
        if (!File.Exists(path)) return Results.Text("This file was moved or deleted on your PC.", statusCode: 410);
        ctx.Response.Headers.CacheControl = "private, no-cache"; // no-store would stop Safari from resuming a download
        var download = ctx.Request.Query.ContainsKey("save") || Kind(item) == "file";
        // Range support is what lets Safari play video.
        return Results.File(path, TypeOf(item.Name), download ? item.Name : null, enableRangeProcessing: true);
    }

    private async Task SendAll(HttpContext ctx)
    {
        var items = store.Out;
        if (items.Sum(i => i.Size) >= ZipLimit) { await Fail(ctx, 413, "Too large to save together. Save the files one at a time."); return; }
        ctx.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true; // ZipArchive finishes synchronously
        ctx.Response.ContentType = "application/zip";
        ctx.Response.Headers.ContentDisposition = "attachment; filename=\"DropLane.zip\"";
        using var zip = new ZipArchive(ctx.Response.Body, ZipArchiveMode.Create, true);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in items)
        {
            if (i.FilePath != null && !File.Exists(i.FilePath)) continue;
            var name = i.FilePath != null ? i.Name : "Text.txt";
            for (var n = 2; !used.Add(name); n++)
                name = $"{Path.GetFileNameWithoutExtension(i.FilePath != null ? i.Name : "Text.txt")} ({n}){Path.GetExtension(name)}";
            await using var to = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
            if (i.FilePath != null) { await using var from = OpenShared(i.FilePath); await from.CopyToAsync(to, ctx.RequestAborted); }
            else await to.WriteAsync(Encoding.UTF8.GetBytes(i.Text!), ctx.RequestAborted);
        }
    }

    /// <summary>Takes a raw body with ?name= from our page, or a form from Apple Shortcuts.</summary>
    private async Task<IResult> Upload(HttpContext ctx)
    {
        var (req, from, ct) = (ctx.Request, DeviceOf(ctx), ctx.RequestAborted);
        MediaTypeHeaderValue.TryParse(req.ContentType, out var type);
        if (type?.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
        {
            var name = req.Query["name"].ToString();
            if (name == "") name = DefaultName(type?.MediaType.Value);
            if (req.Query["id"].ToString() is { Length: > 0 } id)
            {
                if (id.Length is < 16 or > 64 || !id.All(char.IsAsciiLetterOrDigit) ||
                    !long.TryParse(req.Query["size"], out var size) || !long.TryParse(req.Query["offset"], out var offset) || offset < 0 || size < offset)
                    return Results.Text("The request was not understood.", statusCode: 400);
                return await store.ReceivePart(req.Body, id, name, offset, size, from, ct) is { } state
                    ? Results.Json(state) : Results.Text("Continue from another place.", statusCode: 409);
            }
            return Results.Text(await store.ReceiveFile(req.Body, name, req.ContentLength, from, ct));
        }

        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 200) return Results.Text("The request was not understood.", statusCode: 400);
        var reader = new MultipartReader(boundary, req.Body);
        var count = 0;
        while (await reader.ReadNextSectionAsync(ct) is { } part)
        {
            ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var cd);
            var name = HeaderUtilities.RemoveQuotes(cd?.FileNameStar.HasValue == true ? cd.FileNameStar : cd?.FileName ?? default).Value;
            if (!string.IsNullOrEmpty(name) || (part.ContentType != null && !part.ContentType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase)))
                await store.ReceiveFile(part.Body, string.IsNullOrEmpty(name) ? DefaultName(part.ContentType) : name, req.ContentLength, from, ct);
            else
            {
                part.Body = new LimitedStream(part.Body, MaxText);
                using var r = new StreamReader(part.Body, Encoding.UTF8);
                var text = await r.ReadToEndAsync(ct);
                if (string.IsNullOrWhiteSpace(text)) continue;
                store.ReceiveText(text, from);
            }
            count++;
        }
        return count > 0 ? Results.Text($"Sent {count}") : Results.Text("There was nothing to send.", statusCode: 400);
    }

    private static async Task Fail(HttpContext ctx, int status, string message)
    {
        if (ctx.Response.HasStarted) { ctx.Abort(); return; }
        ctx.Response.StatusCode = status;
        try { await ctx.Response.WriteAsync(message); } catch (OperationCanceledException) { }
    }

    private static string DeviceOf(HttpContext ctx)
    {
        var d = ctx.Request.Query["device"].ToString();
        if (Devices.Contains(d)) return d;
        var ua = ctx.Request.Headers.UserAgent.ToString();
        return Devices.FirstOrDefault(x => ua.Contains(x, StringComparison.Ordinal)) ?? "device";
    }

    private static string Kind(OutItem i)
    {
        if (i.Text != null) return "text";
        var t = TypeOf(i.Name);
        if (t.StartsWith("image/") && t != "image/svg+xml") return "image";
        return t.StartsWith("video/") ? "video" : "file";
    }

    private static string TypeOf(string name) => Types.TryGetContentType(name, out var t) ? t : "application/octet-stream";

    private static string DefaultName(string? type)
    {
        var mime = type?.Split(';')[0].Trim();
        var ext = mime switch
        {
            "image/jpeg" => ".jpg", "image/png" => ".png", "image/heic" => ".heic", "video/quicktime" => ".mov",
            "video/mp4" => ".mp4", "application/pdf" => ".pdf", "text/plain" => ".txt",
            _ => Types.Mappings.FirstOrDefault(m => m.Value == mime && mime != "application/octet-stream").Key ?? "",
        };
        return $"From Apple device {DateTime.Now:yyyy-MM-dd HH.mm.ss}{ext}";
    }

    private static FileExtensionContentTypeProvider MakeTypes()
    {
        var p = new FileExtensionContentTypeProvider();
        p.Mappings[".heic"] = "image/heic";
        p.Mappings[".heif"] = "image/heif";
        p.Mappings[".avif"] = "image/avif";
        p.Mappings[".m4v"] = "video/x-m4v";
        return p;
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 17, true);

    private static byte[]? Thumbnail(string path)
    {
        try
        {
            using var file = OpenShared(path);
            var frame = BitmapFrame.Create(file, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var (w, h) = (frame.PixelWidth, frame.PixelHeight);
            var turn = 0;
            try { turn = (frame.Metadata as BitmapMetadata)?.GetQuery("/app1/ifd/{ushort=274}") switch { (ushort)3 => 180, (ushort)6 => 90, (ushort)8 => 270, _ => 0 }; }
            catch (Exception e) when (e is NotSupportedException or ArgumentException or InvalidOperationException) { }

            file.Position = 0;
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (w >= h) img.DecodePixelHeight = Math.Min(h, 168); else img.DecodePixelWidth = Math.Min(w, 168);
            img.StreamSource = file;
            img.EndInit();
            var jpg = new JpegBitmapEncoder { QualityLevel = 80 };
            jpg.Frames.Add(BitmapFrame.Create(new TransformedBitmap(img, new RotateTransform(turn))));
            using var o = new MemoryStream();
            jpg.Save(o);
            return o.ToArray();
        }
        // Formats Windows cannot decode simply go without a thumbnail.
        catch (Exception e) when (e is NotSupportedException or IOException or ArgumentException or InvalidOperationException
                                      or UnauthorizedAccessException or OverflowException or System.Runtime.InteropServices.COMException) { return null; }
    }

    private static IResult Page(string name)
    {
        using var s = typeof(Server).Assembly.GetManifestResourceStream("web/" + name)!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return Results.Bytes(m.ToArray(), Path.GetExtension(name) switch
        {
            ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8", _ => "image/png",
        });
    }

    /// <summary>Stops an endless text field from filling memory.</summary>
    private sealed class LimitedStream(Stream inner, long left) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct);
            if ((left -= n) < 0) throw new InvalidDataException();
            return n;
        }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}

/// <summary>Six digits to type on a Mac, where there is no camera to scan with. Guessing locks it for five minutes.</summary>
public sealed class PairingCode
{
    public enum Result { Ok, Wrong, Locked }
    private readonly Lock _lock = new();
    private int _misses;
    private DateTime _lockedUntil;

    public string Value { get; private set; } = New();
    public event Action? Changed;

    public Result Try(string given)
    {
        Result r;
        lock (_lock)
        {
            if (DateTime.UtcNow < _lockedUntil) return Result.Locked;
            var digits = new string([.. given.Where(char.IsAsciiDigit)]);
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(digits), Encoding.ASCII.GetBytes(Value))) r = Result.Ok;
            else if (++_misses < 5) return Result.Wrong;
            else { _lockedUntil = DateTime.UtcNow.AddMinutes(5); r = Result.Locked; }
            _misses = 0;
            Value = New();
        }
        Changed?.Invoke();
        return r;
    }

    private static string New() => RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
}
