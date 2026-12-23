using System.Diagnostics;
using System.Globalization;
using DeviceCheck.Agent.Benchmarks;
using DeviceCheck.Agent.Benchmarks.Cpu;
using DeviceCheck.Agent.Benchmarks.Disk;
using DeviceCheck.Agent.Collectors;
using DeviceCheck.Agent.Core.Collection;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.LocalApi;
using DeviceCheck.Agent.Monitoring.Battery;
using DeviceCheck.Agent.Monitoring.Core;
using DeviceCheck.Agent.Monitoring.Health;
using DeviceCheck.Agent.Monitoring.Sensors;
using DeviceCheck.Agent.Monitoring.Storage;
using DeviceCheck.Agent.UI.Updates;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.UI;

/// <summary>
/// Tray-only application: no main window. The Device Check site is the UI; the tray menu opens it with a link
/// carrying the local API port and token. Nothing keeps running after Exit (no services, no autostart).
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly AgentSettings _settings;
    private readonly string _version;
    private readonly SynchronizationContext _ui;
    private readonly ScanService _scans;
    private readonly HealthCache<StorageHealthReport> _storage;
    private readonly HealthCache<BatteryHealthReport> _battery;
    private readonly AlertNotifier _notifier = new();
    private readonly CancellationTokenSource _lifetime = new();
    private bool _balloonOpensHealth;
    private readonly MemoryBenchmarkService _memoryBenchmark;
    private readonly MemoryTimingsService? _timings;
    private readonly CpuPowerService _cpuPower;
    private readonly SensorHub _sensorHub;
    private readonly CpuTestService _cpuTest;
    private readonly DiskTestService _diskTest;
    private readonly IStaticSite? _site = LoadSite();
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _status, _summary, _update, _open, _rescan, _save, _copy, _stopTest, _stopDiskTest;
    private readonly UpdateService? _updates;
    private readonly HttpClient? _http;
    private readonly Action _releaseInstance;
    private int _installing;
    private readonly RegisteredWaitHandle _openWait;
    private LocalApiServer? _api;
    private bool _siteOpenedOnStart, _exiting;

    public TrayApp(AgentSettings settings, string version, EventWaitHandle openRequest, Action releaseInstance)
    {
        _settings = settings;
        _version = version;
        _releaseInstance = releaseInstance;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        var wmi = new WmiClient(TimeSpan.FromSeconds(10));
        _scans = new ScanService(
            () => CollectorSet.Create(wmi, new SmbiosSource(), new ProcessorSource(), new GraphicsSource(), new DisplaySource(), new PlatformSource()),
            new ScanOptions { AgentVersion = version, CollectorTimeout = TimeSpan.FromSeconds(20), MaxParallelism = 3 });
        _storage = new HealthCache<StorageHealthReport>(new StorageHealthMonitor(wmi, new StorageDeviceSource(), new PlatformSource(),
            new StorageMonitorOptions { AgentVersion = version }), r => ReportJson.Serialize(r, indented: false), TimeSpan.FromSeconds(60));
        _battery = new HealthCache<BatteryHealthReport>(new BatteryHealthMonitor(new BatterySource(), version),
            r => ReportJson.Serialize(r, indented: false), TimeSpan.FromSeconds(10));
        _memoryBenchmark = new MemoryBenchmarkService(() => _scans.Latest?.Memory,
            () => new MemoryBenchmark(new MemoryBenchmarkOptions { AgentVersion = version }));
        // Reading timings needs a driver and elevation; not offered in the Store build.
        if (InstallKindDetector.Detect(AppContext.BaseDirectory) != InstallKind.Store)
        {
            _timings = new MemoryTimingsService();
            _scans.Completed += r => _timings.Apply(r);
        }
        // Live sensors and the CPU test (the GPU test runs in the browser; it only reads the sensors).
        _cpuPower = new CpuPowerService(elevationAllowed: InstallKindDetector.Detect(AppContext.BaseDirectory) != InstallKind.Store);
        _sensorHub = new SensorHub(() => new CpuSensorSource(), () => new GpuSensorSource(), _cpuPower);
        _cpuTest = new CpuTestService(o => new CpuTest(o, new WindowsCpuTopology()), _sensorHub.Sample, version, () => _scans.Latest?.Cpu.Model.Value);
        _cpuTest.RunningChanged += running => Ui(() => OnCpuTest(running));
        var devices = new StorageDeviceSource();
        _diskTest = new DiskTestService(
            async ct => (await _storage.GetAsync(ct).ConfigureAwait(false)).Report,
            VolumeDisks.DiskNumbers,
            disk => DiskInstance(wmi, disk) is { } id ? PcieLinkReader.ForDiskInstance(id) : null,
            disk => devices.DeviceTemperature(disk)?.CurrentCelsius,
            version);
        _diskTest.RunningChanged += running => Ui(() => OnDiskTest(running));
        // Test files of a test that ended with Windows itself (power loss): a normal agent crash leaves none.
        _ = Task.Run(DiskTestFolders.CleanLeftovers);
        _scans.Progress += p => Ui(() => OnProgress(p));
        _scans.Completed += r => Ui(() => OnCompleted(r));

        var title = new ToolStripMenuItem($"Device Check Agent {version}") { Enabled = false };
        _status = new ToolStripMenuItem(Strings.Scanning) { Enabled = false };
        _summary = new ToolStripMenuItem { Enabled = false, Visible = false };
        _update = new ToolStripMenuItem(Strings.Updating, null, async (_, _) => await UpdateFromMenuAsync()) { Visible = false };
        _open = new ToolStripMenuItem(Strings.Open, null, (_, _) => OpenSite()) { Font = new Font(_menu.Font, FontStyle.Bold) };
        _rescan = new ToolStripMenuItem(Strings.Rescan, null, (_, _) => Scan());
        _save = new ToolStripMenuItem(Strings.SaveJson, null, async (_, _) => await SaveJsonAsync()) { Enabled = false };
        _copy = new ToolStripMenuItem(Strings.CopyJson, null, (_, _) => CopyJson()) { Enabled = false };
        _stopTest = new ToolStripMenuItem(Strings.StopCpuTest, null, (_, _) => _cpuTest.StopFromTray()) { Visible = false, Font = new Font(_menu.Font, FontStyle.Bold) };
        _stopDiskTest = new ToolStripMenuItem(Strings.StopDiskTest, null, (_, _) => _diskTest.StopFromTray()) { Visible = false, Font = new Font(_menu.Font, FontStyle.Bold) };
        var exit = new ToolStripMenuItem(Strings.Exit, null, async (_, _) => await ExitAsync());
        _menu.Items.AddRange([title, _status, _summary, _update, _stopTest, _stopDiskTest, new ToolStripSeparator(), _open, _rescan, new ToolStripSeparator(), _save, _copy, new ToolStripSeparator(), exit]);

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Device Check Agent",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenSite(); };
        _icon.BalloonTipClicked += (_, _) => { if (_balloonOpensHealth) OpenSite("health"); };

        // A second launch of the EXE signals this event: open the site instead of starting another agent.
        _openWait = ThreadPool.RegisterWaitForSingleObject(openRequest, (_, _) => Ui(OpenSite), null, Timeout.Infinite, false);

        var kind = InstallKindDetector.Detect(AppContext.BaseDirectory);
        if (settings.CheckUpdates && kind != InstallKind.Store)
        {
            _http = UpdateService.CreateHttpClient(version);
            _updates = new UpdateService(_http, settings.UpdateManifestUrl, version, kind, ManifestSignature.TrustedKeys,
                Path.Combine(Path.GetTempPath(), "DeviceCheckAgentUpdate"));
            _updates.Found += u => Ui(() => OnUpdateFound(u));
        }

        foreach (var w in settings.Warnings) Notify(w, ToolTipIcon.Warning);
        _ = StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            _api = await LocalApiServer.StartAsync(_scans, new LocalApiOptions
            {
                PreferredPort = _settings.Port,
                AllowedOrigins = _settings.AllowedOrigins,
                AgentVersion = _version,
                StorageHealth = _storage.GetJsonAsync,
                BatteryHealth = _battery.GetJsonAsync,
                Update = _updates is null ? null : UpdateStatus,
                InstallUpdate = _updates is null ? null : InstallFromApiAsync,
                MemoryBenchmark = _memoryBenchmark.RunJsonAsync,
                LatestMemoryBenchmark = () => _memoryBenchmark.Latest,
                MemoryTimings = _timings is null ? null : ReadTimingsAsync,
                Sensors = () => ReportJson.Serialize(_sensorHub.Sample(), indented: false),
                EnableCpuSensors = _cpuPower.StartAsync,
                CpuTest = _cpuTest,
                DiskTest = _diskTest,
                Site = _site,
            });
        }
        catch (Exception e)
        {
            Notify(Strings.ApiFailed(e.Message), ToolTipIcon.Error);
        }

        // The site waits for the running scan through the API, so it can be opened right away.
        if (_settings.OpenSiteOnStart && _api is not null)
        {
            _siteOpenedOnStart = true;
            OpenSite();
        }
        else Notify(Strings.RunningInTray);
        Scan();
        if (_settings.HealthNotifications) _ = WatchHealthAsync(_lifetime.Token);
        if (_settings.UpdateNow) await UpdateNowAsync();
        _updates?.StartPeriodicChecks();
    }

    /// <summary>--update: check immediately; install when possible, otherwise say why.</summary>
    private async Task UpdateNowAsync()
    {
        if (_updates is null) { Notify(Strings.UpdateFailed("update checks are off or not used in this build")); return; }
        try
        {
            var u = await _updates.CheckAsync(CancellationToken.None);
            if (u is null) Notify(Strings.UpToDate(_version));
            else if (_updates.CanInstall) await InstallAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            Notify(Strings.UpdateFailed(e.Message), ToolTipIcon.Error);
        }
    }

    private async Task<string> ReadTimingsAsync(CancellationToken ct)
    {
        var r = await _timings!.ReadAsync(ct);
        _timings.Apply(_scans.Latest);
        return ReportJson.Serialize(r, indented: false);
    }

    // ---------------------------------------------------------------- health alerts

    /// <summary>First check a little after start (the scan comes first), then every 30 minutes.</summary>
    internal static readonly TimeSpan HealthFirstCheck = TimeSpan.FromMinutes(2), HealthInterval = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Background health check: storage (cached SMART sample) and battery through the Health Engine; announces new
    /// serious alerts in the tray. Turned off with "health_notifications": false or --no-health-notifications.
    /// </summary>
    private async Task WatchHealthAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(HealthFirstCheck, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                var found = new List<(HealthAlert Alert, string? Subject)>();
                try
                {
                    var (r, _) = await _storage.GetAsync(ct).ConfigureAwait(false);
                    found.AddRange(r.StorageHealth.Alerts.Select(a => (a, Subject(r, a))));
                }
                catch (Exception e) when (e is not OperationCanceledException) { }
                try
                {
                    var (r, _) = await _battery.GetAsync(ct).ConfigureAwait(false);
                    found.AddRange(r.BatteryHealth.Alerts.Select(a => (a, (string?)null)));
                }
                catch (Exception e) when (e is not OperationCanceledException) { }

                var fresh = _notifier.Next(found.Select(f => f.Alert)).Select(a => found.First(f => f.Alert == a)).ToList();
                if (fresh.Count > 0) Ui(() => NotifyHealth(fresh));
                await Task.Delay(HealthInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>What the alert is about, for the notification: the volume letter or the drive model.</summary>
    internal static string? Subject(StorageHealthReport r, HealthAlert a)
    {
        var sh = r.StorageHealth;
        if (a.VolumeId is { } vid)
            return sh.Devices.SelectMany(d => d.Volumes).Concat(sh.OtherVolumes).FirstOrDefault(v => v.Id == vid)?.Letter.Value;
        var d = sh.Devices.FirstOrDefault(d => d.Id == a.DeviceId);
        return d?.Model.Value ?? (d?.DiskNumber.Value is int n ? $"#{n}" : null);
    }

    private void NotifyHealth(List<(HealthAlert Alert, string? Subject)> alerts)
    {
        if (_exiting) return;
        var (first, subject) = alerts[0];
        var text = Strings.Alert(first, subject);
        if (alerts.Count > 1) text += "\n" + Strings.MoreAlerts(alerts.Count - 1);
        var icon = first.Severity is "critical" or "emergency" ? ToolTipIcon.Error : ToolTipIcon.Warning;
        _icon.ShowBalloonTip(10000, Strings.HealthTitle, Clip(text, 255), icon);
        _balloonOpensHealth = true;
    }

    // ---------------------------------------------------------------- updates

    private void OnUpdateFound(UpdateInfo u)
    {
        if (_updates is null || _exiting) return;
        bool install = _updates.CanInstall;
        _update.Text = install ? Strings.UpdateTo(u.Version) : Strings.DownloadUpdate(u.Version);
        _update.Font = new Font(_menu.Font, FontStyle.Bold);
        _update.Visible = true;
        Notify(install ? Strings.UpdateAvailable(u.Version) : Strings.UpdateAvailablePortable(u.Version));
    }

    /// <summary>For /api/status: null when up to date or not checked yet.</summary>
    private object? UpdateStatus()
    {
        var u = _updates?.Available;
        if (u is null) return null;
        return new
        {
            u.Version,
            u.ReleaseUrl,
            DownloadUrl = DownloadPage,
            CanInstall = _updates!.CanInstall,
            Installing = Volatile.Read(ref _installing) == 1,
        };
    }

    private string DownloadPage => $"{AgentSettings.DefaultSite}/agent";

    private async Task UpdateFromMenuAsync()
    {
        if (_updates is null) return;
        if (!_updates.CanInstall)
        {
            OpenUrl(DownloadPage);
            return;
        }
        var code = await InstallAsync(CancellationToken.None);
        if (code != "installing") _update.Enabled = true;
    }

    private Task<string> InstallFromApiAsync(CancellationToken ct) => InstallAsync(ct);

    /// <summary>
    /// Downloads and verifies the installer, then hands over: releases the single-instance mutex, starts the installer
    /// (silent, same folder, relaunches the agent) and exits. Returns "installing" or an error code.
    /// </summary>
    private async Task<string> InstallAsync(CancellationToken ct)
    {
        if (_updates is null) return "not_available";
        if (Interlocked.Exchange(ref _installing, 1) == 1) return "installing";
        Ui(() => { _update.Enabled = false; _update.Text = Strings.Updating; });
        try
        {
            var path = await _updates.DownloadInstallerAsync(ct).ConfigureAwait(false);
            // Let the HTTP response (if any) leave before the port closes.
            Ui(async () =>
            {
                await Task.Delay(700);
                await HandOverAsync(path);
            });
            return "installing";
        }
        catch (Exception e)
        {
            Volatile.Write(ref _installing, 0);
            var code = e is UpdateException u ? u.Code : e is OperationCanceledException ? "cancelled" : "download_failed";
            Ui(() =>
            {
                if (_updates.Available is { } a) OnUpdateFound(a);
                _update.Enabled = true;
                Notify(Strings.UpdateFailed(e.Message), ToolTipIcon.Error);
            });
            return code;
        }
    }

    private async Task HandOverAsync(string installer)
    {
        _exiting = true;
        _lifetime.Cancel();
        _icon.Visible = false;
        StopTests();
        if (_api is not null) await _api.DisposeAsync();
        _releaseInstance(); // the installer waits for the agent's mutex (AppMutex) to disappear
        try
        {
            Process.Start(new ProcessStartInfo(installer, UpdateService.InstallerArguments) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e)
        {
            // Could not start the installer (blocked, cancelled UAC...): keep it simple and tell the user where it is.
            MessageBox.Show(Strings.UpdateFailed($"{e.Message}\n{installer}"), "Device Check Agent", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        ExitThread();
    }

    private void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) { Notify(e.Message, ToolTipIcon.Error); }
    }

    private void Scan()
    {
        if (_exiting) return;
        _status.Text = Strings.Scanning;
        _rescan.Enabled = false;
        _scans.ScanAsync().ContinueWith(t =>
        {
            if (t.IsFaulted) Ui(() => { _status.Text = Strings.ScanFailed; _rescan.Enabled = true; });
        }, TaskScheduler.Default);
    }

    private void OnProgress(ScanProgress p)
    {
        if (p.Status != "running") _status.Text = Strings.ScanningStep(p.Completed, p.Total);
        _icon.Text = Clip($"Device Check Agent — {_status.Text}");
    }

    private void OnCompleted(HardwareReport r)
    {
        int ok = r.Diagnostics.Collectors.Count(c => c.Status == "ok");
        _status.Text = Strings.ReportAt(r.Scan.CreatedAt, ok, r.Diagnostics.Collectors.Count);
        _summary.Text = Summary(r);
        _summary.Visible = _summary.Text.Length > 0;
        _rescan.Enabled = _save.Enabled = _copy.Enabled = true;
        _icon.Text = Clip($"Device Check Agent — {_status.Text}");
        if (!_siteOpenedOnStart && _api is null) Notify(_status.Text);
    }

    /// <summary>While a CPU test runs, the menu offers to stop it and the icon says so.</summary>
    private void OnCpuTest(bool running)
    {
        if (_exiting) return;
        _stopTest.Visible = running;
        _icon.Text = Clip(running ? $"Device Check Agent — {Strings.CpuTestRunning}" : $"Device Check Agent — {_status.Text}");
    }

    private void OnDiskTest(bool running)
    {
        if (_exiting) return;
        _stopDiskTest.Visible = running;
        _icon.Text = Clip(running ? $"Device Check Agent — {Strings.DiskTestRunning}" : $"Device Check Agent — {_status.Text}");
    }

    /// <summary>Device instance id of a disk (Win32_DiskDrive.PNPDeviceID), for its PCIe link.</summary>
    private static string? DiskInstance(WmiClient wmi, int disk)
    {
        try
        {
            var rows = wmi.QueryAsync(DiskInventory.Cimv2, $"SELECT PNPDeviceID FROM Win32_DiskDrive WHERE Index = {disk}", CancellationToken.None).GetAwaiter().GetResult();
            return rows.FirstOrDefault()?.Str("PNPDeviceID");
        }
        catch (Exception) { return null; }
    }

    /// <summary>Stops running tests and the CPU sensor helper: nothing keeps loading the PC after Exit.</summary>
    private void StopTests()
    {
        _cpuTest.Dispose();
        _diskTest.Dispose();
        _cpuPower.Stop();
    }

    private void OpenSite() => OpenSite(null);

    private void OpenSite(string? tab)
    {
        if (_api is null || _exiting) return;
        try
        {
            var url = _site is not null && _settings.Dashboard == "local"
                ? AgentSettings.LocalLink(_api.BaseUrl, _api.Port, _api.Token, tab)
                : _settings.SiteLink(_api.Port, _api.Token, tab);
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e)
        {
            Notify(e.Message, ToolTipIcon.Error);
        }
    }

    private async Task SaveJsonAsync()
    {
        var r = _scans.Latest;
        if (r is null) return;
        using var dlg = new SaveFileDialog
        {
            FileName = ReportJson.FileName(r),
            Filter = Strings.SaveFilter,
            DefaultExt = "json",
            AddExtension = true,
            OverwritePrompt = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        try
        {
            var path = await ReportJson.WriteAsync(r, dlg.FileName);
            Notify(Strings.Saved(path));
        }
        catch (Exception e)
        {
            Notify(Strings.SaveFailed(e.Message), ToolTipIcon.Error);
        }
    }

    private void CopyJson()
    {
        var r = _scans.Latest;
        if (r is null) return;
        Clipboard.SetText(ReportJson.Serialize(r));
        Notify(Strings.Copied);
    }

    private async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _lifetime.Cancel();
        _icon.Visible = false;
        StopTests();
        if (_api is not null) await _api.DisposeAsync(); // closes the port before the process ends
        ExitThread();
    }

    internal static string Summary(HardwareReport r)
    {
        var parts = new List<string>();
        if (r.Cpu.Model.HasValue) parts.Add(r.Cpu.Model.Value!);
        if (r.Memory.TotalBytes.Value is long b)
        {
            var mem = $"{b / (double)(1L << 30):0.#} GiB".Replace(',', '.');
            if (r.Memory.MemoryType.HasValue) mem += $" {r.Memory.MemoryType.Value}";
            if (r.Memory.SpeedMts.Value is int s) mem += $"-{s.ToString(CultureInfo.InvariantCulture)}";
            parts.Add(mem);
        }
        parts.AddRange(r.Gpu.Where(g => g.Model.HasValue).Select(g => g.Model.Value!));
        return string.Join(" · ", parts);
    }

    private void Notify(string text, ToolTipIcon kind = ToolTipIcon.Info)
    {
        _balloonOpensHealth = false;
        _icon.ShowBalloonTip(4000, "Device Check Agent", text, kind);
    }

    private void Ui(Action a) => _ui.Post(_ => a(), null);

    // NotifyIcon.Text is limited to 127 characters, a balloon text to 255.
    private static string Clip(string s, int max = 127) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>The site build embedded at publish time; null in development builds (then the public site is used).</summary>
    private static IStaticSite? LoadSite()
    {
        using var s = typeof(TrayApp).Assembly.GetManifestResourceStream("site.zip");
        return s is null ? null : new ZipStaticSite(s);
    }

    private static Icon LoadIcon()
    {
        using var s = typeof(TrayApp).Assembly.GetManifestResourceStream("agent.ico");
        return s is null ? SystemIcons.Application : new Icon(s, SystemInformation.SmallIconSize);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _openWait.Unregister(null);
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            StopTests();
            if (_api is not null) _api.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _sensorHub.Dispose();
            _cpuPower.Dispose();
            _updates?.Dispose();
            _http?.Dispose();
        }
        base.Dispose(disposing);
    }
}
