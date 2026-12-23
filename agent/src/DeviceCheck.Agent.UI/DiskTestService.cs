using System.Globalization;
using DeviceCheck.Agent.Benchmarks.Disk;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.LocalApi;
using DeviceCheck.Agent.Monitoring.Core;

namespace DeviceCheck.Agent.UI;

/// <summary>
/// Drive test for the local API: one at a time, on a fixed or removable volume with a letter, only on files of its own.
/// The drive temperature is sampled once a second; the PCIe link is read at the start and again once the drive is
/// busy. Same safety as the CPU test: stopped when the page stops asking (2.5 min) and when the agent exits.
/// </summary>
internal sealed class DiskTestService(
    Func<CancellationToken, Task<StorageHealthReport?>> storage,
    Func<char, IReadOnlyList<int>> disks,
    Func<int, PcieLinkInfo?> link,
    Func<int, double?> temperature,
    string version,
    TimeSpan? viewerTimeout = null,
    Func<DiskTestOptions, DiskTestOptions>? tune = null) : IDiskTestEndpoint, IDisposable
{
    public static readonly TimeSpan ViewerTimeout = TimeSpan.FromSeconds(150);
    public const int MinSizeMb = 64, MaxSizeMb = 16_384, MinTotalGb = 1, MaxTotalGb = 1000;
    private const long Margin = 1L << 30;

    private readonly TimeSpan _viewerTimeout = viewerTimeout ?? ViewerTimeout;
    private readonly object _lock = new();
    private DiskTest? _test;
    private System.Threading.Timer? _tick;
    private int _ticking;
    private long _lastSeen = Environment.TickCount64;
    private int? _disk;

    public event Action<bool>? RunningChanged;

    public bool IsRunning { get { lock (_lock) return _test?.IsRunning == true; } }

    public async Task<(string? Json, string? Error)> StartAsync(string? volume, string? mode, string? sizeMb, string? totalGb, CancellationToken ct)
    {
        mode ??= DiskTestModes.Speed;
        if (!DiskTestModes.All.Contains(mode)) return (null, "bad_mode");
        var v = (volume ?? "").Trim().TrimEnd('\\').TrimEnd(':');
        if (v.Length != 1 || !char.IsAsciiLetter(v[0])) return (null, "bad_volume");
        char letter = char.ToUpperInvariant(v[0]);

        long fileBytes = 1L << 30, totalBytes = 10_000_000_000;
        if (mode == DiskTestModes.Speed && !string.IsNullOrEmpty(sizeMb))
        {
            if (!int.TryParse(sizeMb, NumberStyles.None, CultureInfo.InvariantCulture, out int mb) || mb is < MinSizeMb or > MaxSizeMb) return (null, "bad_size");
            fileBytes = (long)mb << 20;
        }
        if (mode == DiskTestModes.Sustained && !string.IsNullOrEmpty(totalGb))
        {
            if (!int.TryParse(totalGb, NumberStyles.None, CultureInfo.InvariantCulture, out int gb) || gb is < MinTotalGb or > MaxTotalGb) return (null, "bad_size");
            totalBytes = gb * 1_000_000_000L;
        }

        DriveInfo drive;
        try
        {
            drive = new DriveInfo($"{letter}:\\");
            if (!drive.IsReady) return (null, "volume_not_ready");
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return (null, "volume_not_ready"); }
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) return (null, "unsupported_volume");
        string fs = drive.DriveFormat;
        if (fs.Equals("FAT32", StringComparison.OrdinalIgnoreCase)) fileBytes = Math.Min(fileBytes, (4L << 30) - (8L << 20));
        long free = drive.AvailableFreeSpace;
        if (mode == DiskTestModes.Speed ? fileBytes + Margin > free : totalBytes > free / 2 || totalBytes + Margin > free) return (null, "not_enough_space");

        lock (_lock)
        {
            if (_test?.IsRunning == true) return (null, "already_running");
        }

        // Cloud and virtual file systems (Google Drive, subst…) have no physical disk under them: nothing to measure.
        var numbers = disks(letter);
        if (numbers.Count == 0) return (null, "unsupported_volume");

        string folder = DiskTestFolders.For(letter);
        try
        {
            Directory.CreateDirectory(folder);
            using (File.Create(Path.Combine(folder, $"{DiskTest.FilePrefix}probe-{Guid.NewGuid():N}.tmp"), 1, FileOptions.DeleteOnClose)) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, "volume_not_writable"); }

        var target = new DiskTestTarget
        {
            Volume = $"{letter}:", Label = string.IsNullOrEmpty(drive.VolumeLabel) ? null : drive.VolumeLabel, Filesystem = fs,
            DriveType = drive.DriveType == DriveType.Removable ? "removable" : "fixed", TotalBytes = drive.TotalSize, FreeBytes = free,
        };
        if (numbers.Count == 1) target.DiskNumber = numbers[0];
        StorageHealthReport? report = null;
        try { report = await storage(ct).WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { }
        var device = report?.StorageHealth.Devices.FirstOrDefault(d => target.DiskNumber is int n ? d.DiskNumber.Value == n : d.Volumes.Any(x => x.Letter.Value == target.Volume));
        if (device is not null)
        {
            target.DiskNumber ??= device.DiskNumber.Value;
            target.Model = device.Model.Value;
            target.BusType = device.BusType.Value;
            target.MediaType = device.MediaType.Value;
        }
        var pcie = target.DiskNumber is int disk && target.BusType is null or "nvme" ? SafeLink(disk) : null;

        var options = new DiskTestOptions
        {
            AgentVersion = version, Mode = mode, Folder = folder, FileBytes = fileBytes, TotalBytes = totalBytes, Target = target, Link = pcie,
            Limitations = numbers.Count > 1 ? [new Core.Model.Limitation("disk_test", "volume_spans_disks")] : [],
        };
        if (tune is not null) options = tune(options);
        DiskTest test;
        lock (_lock)
        {
            if (_test?.IsRunning == true) return (null, "already_running");
            test = new DiskTest(options);
            _test = test;
            _disk = target.DiskNumber;
            _lastSeen = Environment.TickCount64;
            _tick?.Dispose();
            _tick = new System.Threading.Timer(_ => Tick(test), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }
        RunningChanged?.Invoke(true);
        _ = test.RunAsync().ContinueWith(_ =>
        {
            lock (_lock)
            {
                if (_test == test) { _tick?.Dispose(); _tick = null; }
            }
            RunningChanged?.Invoke(false);
        }, TaskScheduler.Default);
        if (pcie is { Downgraded: true } && target.DiskNumber is int d2)
            _ = Task.Delay(3000).ContinueWith(_ => { if (SafeLink(d2) is { } again && Better(again, pcie)) test.UpdateLink(again); }, TaskScheduler.Default);
        return (ReportJson.Serialize(test.Snapshot(0), indented: false), null);
    }

    private PcieLinkInfo? SafeLink(int disk)
    {
        try { return link(disk); }
        catch (Exception) { return null; }
    }

    private static bool Better(PcieLinkInfo a, PcieLinkInfo b) => (a.CurrentMbps ?? 0) > (b.CurrentMbps ?? 0);

    private void Tick(DiskTest test)
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            if (test.IsRunning && Environment.TickCount64 - Interlocked.Read(ref _lastSeen) > _viewerTimeout.TotalMilliseconds)
                test.Stop(DiskTestStopReasons.NoViewer);
            int? disk;
            lock (_lock) disk = _disk;
            if (disk is int n) test.SetTemperature(temperature(n));
        }
        catch (Exception) { } // a missing temperature never stops the test
        finally { Volatile.Write(ref _ticking, 0); }
    }

    public string? Status(int since)
    {
        DiskTest? test;
        lock (_lock) test = _test;
        if (test is null) return null;
        Interlocked.Exchange(ref _lastSeen, Environment.TickCount64);
        return ReportJson.Serialize(test.Snapshot(since), indented: false);
    }

    public string? Stop()
    {
        DiskTest? test;
        lock (_lock) test = _test;
        if (test is null) return null;
        test.Stop(DiskTestStopReasons.User);
        return ReportJson.Serialize(test.Snapshot(int.MaxValue), indented: false);
    }

    public void StopFromTray()
    {
        lock (_lock) _test?.Stop(DiskTestStopReasons.User);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _test?.Stop(DiskTestStopReasons.AgentExit);
            _tick?.Dispose();
            _tick = null;
        }
    }
}
