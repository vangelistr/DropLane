using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace DropLane;

/// <summary>Windows integration: start at sign-in and the "Send to" menu.</summary>
public static class Shell
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string Exe => Environment.ProcessPath!;
    private static string SendToLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "DropLane.lnk");

    public static bool StartsWithWindows
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("DropLane") as string == $"\"{Exe}\" --hidden"; }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue("DropLane", $"\"{Exe}\" --hidden"); else k.DeleteValue("DropLane", false);
        }
    }

    public static bool InSendToMenu
    {
        get => File.Exists(SendToLink);
        set
        {
            if (!value) { File.Delete(SendToLink); return; }
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            try
            {
                dynamic link = shell.CreateShortcut(SendToLink);
                link.TargetPath = Exe;
                link.Description = "Send to your iPhone, iPad or Mac";
                link.Save();
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }
    }
}

/// <summary>Keeps one copy running. Later launches, such as from "Send to", hand their files to it.</summary>
public sealed class SingleInstance(string name) : IDisposable
{
    private readonly Mutex _mutex = new(false, @"Local\" + name);
    private readonly CancellationTokenSource _stop = new();
    private bool _owned;

    public bool TryOwn()
    {
        try { _owned = _mutex.WaitOne(0); } catch (AbandonedMutexException) { _owned = true; }
        return _owned;
    }

    public bool HandOver(string[] paths)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(5000);
            JsonSerializer.Serialize(pipe, paths);
            return true;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException) { return false; }
    }

    public async void Listen(Action<string[]> onPaths)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token);
                onPaths(await JsonSerializer.DeserializeAsync<string[]>(pipe, cancellationToken: _stop.Token) ?? []);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or JsonException) { }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_owned) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
