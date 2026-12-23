using System.Diagnostics;
using System.Windows;
using Forms = System.Windows.Forms;

namespace DropLane;

public partial class App : Application
{
    private SingleInstance? _single;
    private Server? _server;
    private Forms.NotifyIcon? _tray;
    private string _tempDir = "";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        // The elevated copy started by "Allow my devices" does this one job and leaves.
        if (args is ["--allow-firewall", var portText] && int.TryParse(portText, out var rulePort) && rulePort is > 0 and < 65536)
        {
            Shutdown(await Net.AddFirewallRule(Environment.ProcessPath!, rulePort));
            return;
        }

        var paths = new List<string>();
        string? data = null;
        int? port = null;
        bool hidden = false, loopback = false;
        for (var i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--hidden": hidden = true; break;
                case "--loopback": loopback = true; break; // for tests: never listens on the network
                case "--data" when i + 1 < args.Length: data = Path.GetFullPath(args[++i]); break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p): port = p; i++; break;
                default: paths.Add(Path.GetFullPath(args[i])); break;
            }

        var dataDir = data ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DropLane");
        var id = "DropLane" + (data is null ? "" : "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data.ToLowerInvariant())))[..12]);
        _single = new SingleInstance(id);
        if (!_single.TryOwn())
        {
            if (!_single.HandOver([.. paths]))
                MessageBox.Show("DropLane is already running but did not answer. Quit it from the icon near the clock, then open it again.", "DropLane");
            Shutdown();
            return;
        }

        _tempDir = Path.Combine(dataDir, "Temp");
        CleanTemp();
        var settings = Settings.Load(dataDir, data != null);
        if (port is { } given) settings.Port = given;
        var store = new Store(settings, _tempDir);
        store.CleanParts();
        _server = new Server(settings, store);
        store.OutChanged += _server.NotifyDevices;

        var window = new MainWindow(settings, store, _server, loopback);
        MainWindow = window;
        MakeTray(window, settings, store);
        _single.Listen(p => Dispatcher.Invoke(() => { window.AddPaths(p); window.Reveal(); }));
        if (!hidden) window.Show();
        window.AddPaths(paths);
        await window.StartServer();
    }

    private void MakeTray(MainWindow window, Settings settings, Store store)
    {
        using var icon = GetResourceStream(new Uri("pack://application:,,,/Assets/droplane.ico"))!.Stream;
        _tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(icon, Forms.SystemInformation.SmallIconSize), Text = "DropLane", Visible = true, ContextMenuStrip = new Forms.ContextMenuStrip() };
        _tray.ContextMenuStrip.Items.Add("Open DropLane", null, (_, _) => window.Reveal());
        _tray.ContextMenuStrip.Items.Add("Open received files", null, (_, _) => window.OpenFolder());
        _tray.ContextMenuStrip.Items.Add("Quit", null, async (_, _) => await Quit());
        _tray.MouseClick += (_, a) => { if (a.Button == Forms.MouseButtons.Left) window.Reveal(); };
        _tray.BalloonTipClicked += (_, _) => window.Reveal();

        window.HiddenToTray += () =>
        {
            if (settings.TrayHintShown) return;
            settings.TrayHintShown = true;
            settings.Save();
            _tray.ShowBalloonTip(5000, "DropLane is still running", "Your devices stay connected. To quit, right-click this icon.", Forms.ToolTipIcon.None);
        };

        // One notice for a batch of photos, not one each.
        var batch = new List<InItem>();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var title = batch.Count == 1 ? $"Received from {batch[0].From}" : $"Received {batch.Count} items";
            if (!window.IsActive) _tray.ShowBalloonTip(5000, title, batch.Count == 1 ? batch[0].Name : "Open DropLane to see them.", Forms.ToolTipIcon.None);
            batch.Clear();
        };
        store.Received += item => Dispatcher.BeginInvoke(() => { batch.Add(item); timer.Stop(); timer.Start(); });
    }

    private async Task Quit()
    {
        _tray!.Visible = false;
        await _server!.Stop();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        if (_tempDir != "") CleanTemp();
        _single?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Removes zips and clipboard pictures left from last time.</summary>
    private void CleanTemp()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Debug.WriteLine(e); }
    }
}
