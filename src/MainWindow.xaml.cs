using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;

namespace DropLane;

/// <summary>One line in either list.</summary>
public sealed record Line(string Name, string Detail, string Action, Action Run);

public partial class MainWindow : Window
{
    private readonly Settings _settings;
    private readonly Store _store;
    private readonly Server _server;
    private readonly bool _loopback;
    private readonly ObservableCollection<Line> _received = [];
    private Func<Task>? _bannerRun;
    private string? _shownLink;

    public event Action? HiddenToTray;

    public MainWindow(Settings settings, Store store, Server server, bool loopback)
    {
        (_settings, _store, _server, _loopback) = (settings, store, server, loopback);
        InitializeComponent();
        InList.ItemsSource = _received;
        StartBox.IsChecked = Shell.StartsWithWindows;
        SendToBox.IsChecked = Shell.InSendToMenu;

        store.OutChanged += () => Dispatcher.BeginInvoke(ShowOut);
        store.Received += i => Dispatcher.BeginInvoke(() => ShowReceived(i));
        server.DevicesChanged += () => Dispatcher.BeginInvoke(ShowDevices);
        server.Code.Changed += () => Dispatcher.BeginInvoke(ShowCode);
        NetworkChange.NetworkAddressChanged += (_, _) => Dispatcher.BeginInvoke(ShowAddress);
        ShowOut();
        ShowCode();
        ShowAddress();
    }

    // Connection

    public async Task StartServer()
    {
        var allowed = !_loopback && await Net.FirewallAllows(Environment.ProcessPath!, _settings.Port);
        try { await _server.Start(lan: allowed); }
        catch (IOException)
        {
            ShowBanner($"Another program is using port {_settings.Port}, so DropLane can't connect. Close that program, then try again.", "Try again", StartServer);
            return;
        }
        // Until this is approved the server answers only this PC.
        if (allowed || _loopback) Banner.Visibility = Visibility.Collapsed;
        else ShowBanner("Your devices can't reach this PC yet. Windows asks for your approval once, then lets devices on your own network connect to DropLane.", "Allow my devices", AllowDevices);
    }

    private async Task AllowDevices()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--allow-firewall", _settings.Port.ToString()]) { UseShellExecute = true, Verb = "runas" })!;
            await p.WaitForExitAsync();
        }
        catch (Win32Exception) { return; } // the person chose No
        await StartServer();
        if (Banner.Visibility == Visibility.Visible)
            MessageBox.Show(this, "Windows did not accept the change. If this PC is managed by your company, ask them to allow DropLane.", "DropLane");
    }

    private void ShowBanner(string text, string button, Func<Task> run)
    {
        BannerText.Text = text;
        BannerButton.Content = button;
        _bannerRun = run;
        Banner.Visibility = Visibility.Visible;
    }

    private async void BannerAction(object s, RoutedEventArgs e)
    {
        BannerButton.IsEnabled = false;
        try { await _bannerRun!(); } finally { BannerButton.IsEnabled = true; }
    }

    private void ShowAddress()
    {
        var ip = _loopback ? "127.0.0.1" : Net.LanAddress();
        QrNote.Visibility = ip is null ? Visibility.Visible : Visibility.Collapsed;
        if (ip is null)
        {
            Qr.Data = null;
            _shownLink = null;
            QrNote.Text = "This PC is not on a network. Connect it to the same Wi-Fi as your devices.";
            AddressText.Text = "";
            return;
        }
        AddressText.Text = $"{ip}:{_settings.Port}";
        var link = $"http://{ip}:{_settings.Port}/{_settings.Key}/";
        if (link == _shownLink) return;
        _shownLink = link;

        using var data = QRCodeGenerator.GenerateQrCode(link, QRCodeGenerator.ECCLevel.M);
        var shape = new StreamGeometry();
        using (var g = shape.Open())
            for (var y = 0; y < data.ModuleMatrix.Count; y++)
                for (var x = 0; x < data.ModuleMatrix.Count; x++)
                {
                    if (!data.ModuleMatrix[y][x]) continue;
                    var from = x;
                    while (x + 1 < data.ModuleMatrix.Count && data.ModuleMatrix[y][x + 1]) x++;
                    g.BeginFigure(new Point(from, y), true, true);
                    g.PolyLineTo([new(x + 1, y), new(x + 1, y + 1), new(from, y + 1)], false, false);
                }
        shape.Freeze();
        Qr.Data = shape;
    }

    private void ShowCode() => CodeText.Text = _server.Code.Value.Insert(3, " ");

    private void ShowDevices()
    {
        var d = _server.ConnectedDevices;
        DeviceText.Text = d.Count == 0 ? "No device connected" : $"{string.Join(", ", d.Select(x => x == "device" ? "Another device" : x))} connected";
    }

    private async void ResetKey(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Every device loses access and has to scan the new code. Shortcuts you made need the new address.", "Disconnect all devices?",
                MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        _settings.ReplaceKey();
        ShowAddress();
        await StartServer();
    }

    // Sending

    public async void AddPaths(IEnumerable<string> paths)
    {
        var failed = new List<string>();
        foreach (var p in paths.ToList())
        {
            var folder = Directory.Exists(p);
            if (folder) DropText.Text = "Preparing the folder";
            try { await Task.Run(() => _store.AddPath(p)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { failed.Add(Path.GetFileName(p)); }
            finally { if (folder) DropText.Text = "Drop files here to send them"; }
        }
        if (failed.Count > 0)
            MessageBox.Show(this, $"Could not read: {string.Join(", ", failed)}. The file may be open in another program or may have moved.", "DropLane");
    }

    private void ShowOut()
    {
        var items = _store.Out;
        OutList.ItemsSource = items.Select(i => new Line(i.Name, i.Text != null ? "Text" : Size(i.Size), "Remove", () => _store.Remove(i.Id))).ToList();
        OutEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Hidden;
    }

    private void ChooseFiles(object s, RoutedEventArgs e)
    {
        var d = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Choose files to send" };
        if (d.ShowDialog(this) == true) AddPaths(d.FileNames);
    }

    private void SendClipboard(object s, RoutedEventArgs e) => SendClipboard();

    private void SendClipboard()
    {
        try
        {
            if (Clipboard.ContainsFileDropList()) AddPaths(Clipboard.GetFileDropList().Cast<string>());
            else if (Clipboard.ContainsText() && Clipboard.GetText() is { } t && !string.IsNullOrWhiteSpace(t)) _store.AddText(t);
            else if (Clipboard.GetImage() is { } img)
            {
                var file = _store.NewTempFile($"Copied picture {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
                var png = new PngBitmapEncoder();
                // Some programs copy pictures with an empty alpha channel, which would save as fully transparent.
                png.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(img, PixelFormats.Bgr24, null, 0)));
                using (var o = File.Create(file)) png.Save(o);
                _store.AddPath(file);
            }
            else MessageBox.Show(this, "Copy some text, a link, a picture or files first.", "Nothing to send");
        }
        catch (System.Runtime.InteropServices.COMException) { MessageBox.Show(this, "Another program is using the clipboard. Try again.", "DropLane"); }
    }

    private void ClearOut(object s, RoutedEventArgs e) => _store.Clear();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control) { SendClipboard(); e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        var ok = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropEdge.Fill = ok ? new SolidColorBrush(Color.FromArgb(0x55, 0xF6, 0xB9, 0x3B)) : Brushes.Transparent;
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e) => DropEdge.Fill = Brushes.Transparent;

    protected override void OnDrop(DragEventArgs e)
    {
        DropEdge.Fill = Brushes.Transparent;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) AddPaths(files);
        else if (e.Data.GetData(DataFormats.UnicodeText) is string t && !string.IsNullOrWhiteSpace(t)) _store.AddText(t);
        e.Handled = true;
    }

    // Receiving

    private void ShowReceived(InItem i)
    {
        InEmpty.Visibility = Visibility.Collapsed;
        _received.Insert(0, i.FilePath is { } path
            ? new Line(i.Name, $"{Size(i.Size)} from {i.From}", "Show", () => ShowInFolder(path))
            : new Line(i.Name, $"Text from {i.From}", "Copy", () => CopyText(i.Text!)));
        while (_received.Count > 200) _received.RemoveAt(200);
    }

    private void CopyText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { MessageBox.Show(this, "Another program is using the clipboard. Try again.", "DropLane"); }
    }

    private void ShowInFolder(string path)
    {
        // Selects the file without opening it. Windows file names cannot contain quotes, so this is safe to quote.
        if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
        else OpenFolder();
    }

    public void OpenFolder()
    {
        Directory.CreateDirectory(_settings.Folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.Folder}\""));
    }

    private void OpenFolderClick(object s, RoutedEventArgs e) => OpenFolder();
    private void RowAction(object s, RoutedEventArgs e) => ((Line)((FrameworkElement)s).DataContext).Run();

    // Window

    private void ToggleStart(object s, RoutedEventArgs e) => Toggle(StartBox, v => Shell.StartsWithWindows = v);
    private void ToggleSendTo(object s, RoutedEventArgs e) => Toggle(SendToBox, v => Shell.InSendToMenu = v);

    private void Toggle(CheckBox box, Action<bool> set)
    {
        try { set(box.IsChecked == true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            box.IsChecked = !box.IsChecked;
            MessageBox.Show(this, "Windows did not allow that change.", "DropLane");
        }
    }

    public void Reveal()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true; // closing keeps it ready near the clock
        Hide();
        HiddenToTray?.Invoke();
    }

    private static string Size(long n)
    {
        string[] units = ["bytes", "KB", "MB", "GB"];
        double v = n;
        var u = 0;
        while (v >= 1000 && u < 3) { v /= 1000; u++; }
        return $"{(u > 0 && v < 10 ? v.ToString("0.0") : v.ToString("0"))} {units[u]}";
    }
}
