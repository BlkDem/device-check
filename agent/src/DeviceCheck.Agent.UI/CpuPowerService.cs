using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Monitoring.Sensors;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.UI;

/// <summary>
/// CPU temperature and package power for the stress tests. The tray app never runs elevated: on request it starts
/// itself with <c>--cpu-sensors</c> through UAC; that helper reads the sensors through PawnIO once a second into a file
/// in this user's agent temp folder, and exits when the tray app exits (or after 8 hours). Started only when the user
/// asks for it on the dashboard; never at startup.
/// </summary>
internal sealed class CpuPowerService : ICpuPowerProvider, IDisposable
{
    public const string HelperArgument = "--cpu-sensors";
    private const int ErrorCancelled = 1223;
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxHelperLifetime = TimeSpan.FromHours(8);

    private readonly string? _precheck;
    private readonly LocalCpuPowerProvider? _local;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private string? _file;
    private (DateTimeOffset At, CpuPowerSample? Sample) _cache;

    /// <param name="elevationAllowed">False in the Store build (no driver, no UAC helper).</param>
    public CpuPowerService(bool elevationAllowed)
    {
        _precheck = !elevationAllowed ? "elevation_unavailable" : AmdCpuSensors.Precheck();
        if (_precheck is null && Environment.IsPrivilegedProcess) _local = new LocalCpuPowerProvider();
    }

    public string UnavailableReason
    {
        get
        {
            if (_precheck is { } p) return p;
            if (_local is not null) return _local.UnavailableReason;
            lock (_lock) return _file is null ? F.Reasons.RequiresAdmin : "sensor_stopped";
        }
    }

    public CpuPowerSample? Latest => _local is not null ? _local.Latest : ReadHelper();

    /// <summary>Starts the helper (UAC prompt on the desktop) and waits for its first reading.</summary>
    /// <returns>ok | elevation_cancelled | pawnio_not_installed | unsupported_platform | elevation_unavailable | failed</returns>
    public async Task<string> StartAsync(CancellationToken ct)
    {
        if (_precheck is { } p) return p;
        if (_local is not null) return _local.Latest is not null ? "ok" : _local.UnavailableReason;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ReadHelper() is not null) return "ok";
            Directory.CreateDirectory(MemoryTimingsService.ResultFolder);
            var file = Path.Combine(MemoryTimingsService.ResultFolder, $"cpu-sensors-{Guid.NewGuid():N}.json");
            Process? proc;
            try
            {
                proc = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{HelperArgument} \"{file}\" {Environment.ProcessId}")
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled) { return "elevation_cancelled"; }
            if (proc is null) return "failed";
            using (proc)
            {
                lock (_lock) { _file = file; _cache = default; }
                var until = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < until)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    var f = ReadFile(file);
                    if (f?.Error is { } err) return err;
                    if (f is not null) return "ok";
                    if (proc.HasExited) return "failed";
                }
                return "failed";
            }
        }
        finally { _gate.Release(); }
    }

    private CpuPowerSample? ReadHelper()
    {
        lock (_lock)
        {
            if (_file is null) return null;
            if (DateTimeOffset.UtcNow - _cache.At < TimeSpan.FromMilliseconds(500)) return _cache.Sample;
            var f = ReadFile(_file);
            var sample = f is { Error: null } && DateTimeOffset.UtcNow - f.At < Stale
                ? new CpuPowerSample(f.At, f.TemperatureC, f.PackagePowerW, f.Source ?? AmdCpuSensors.Source)
                : null;
            _cache = (DateTimeOffset.UtcNow, sample);
            return sample;
        }
    }

    internal sealed record SensorFile(DateTimeOffset At, double? TemperatureC, double? PackagePowerW, string? Source, string? Error);

    private static SensorFile? ReadFile(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<SensorFile>(s, ReportJson.Options);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Asks the helper to exit (it checks for the stop file every second).</summary>
    public void Stop()
    {
        string? file;
        lock (_lock) { file = _file; _file = null; }
        if (file is null) return;
        try { File.WriteAllText(file + ".stop", ""); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        Stop();
        _local?.Dispose();
    }

    // ---------------------------------------------------------------- elevated side

    /// <summary>
    /// The elevated helper: reads the sensors once a second into <paramref name="outFile"/> (a cpu-sensors-*.json file
    /// directly in this user's agent temp folder, nowhere else) until the tray app exits, the stop file appears, or
    /// 8 hours have passed.
    /// </summary>
    public static int RunHelper(string outFile, string parentPid)
    {
        var full = Path.GetFullPath(outFile);
        var name = Path.GetFileName(full);
        if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(MemoryTimingsService.ResultFolder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            || !name.StartsWith("cpu-sensors-", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal))
            return 2;
        Process parent;
        try
        {
            parent = Process.GetProcessById(int.Parse(parentPid, System.Globalization.CultureInfo.InvariantCulture));
            _ = parent.SafeHandle; // hold the process handle: a reused PID later cannot be mistaken for the tray app
        }
        catch (Exception) { return 2; }

        AmdCpuSensors sensors;
        try { sensors = AmdCpuSensors.Open(); }
        catch (PawnIoException e)
        {
            Write(full, new SensorFile(DateTimeOffset.UtcNow, null, null, null, e.Code == "failed" ? "failed" : e.Code));
            return 3;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Write(full, new SensorFile(DateTimeOffset.UtcNow, null, null, null, "pawnio_not_installed"));
            return 3;
        }

        using (sensors)
        using (parent)
        {
            var stop = full + ".stop";
            var until = DateTime.UtcNow + MaxHelperLifetime;
            try
            {
                var s = sensors.Read(); // starts the energy interval
                Write(full, new SensorFile(s.At, s.TemperatureC, null, s.Source, null));
                while (!parent.HasExited && !File.Exists(stop) && DateTime.UtcNow < until)
                {
                    Thread.Sleep(1000);
                    s = sensors.Read();
                    Write(full, new SensorFile(s.At, s.TemperatureC, s.PackagePowerW, s.Source, null));
                }
            }
            catch (PawnIoException) { }
            finally
            {
                foreach (var f in new[] { full, stop, full + ".tmp" })
                    try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        return 0;
    }

    private static void Write(string path, SensorFile f)
    {
        try
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(f, ReportJson.CompactOptions), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the reader had it open: next second
    }
}
