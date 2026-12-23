using System.Globalization;
using DeviceCheck.Agent.Benchmarks.Cpu;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.LocalApi;
using DeviceCheck.Agent.Monitoring.Sensors;

namespace DeviceCheck.Agent.UI;

/// <summary>
/// CPU test for the local API: one test at a time, sensors sampled once a second into its timeline, the last test
/// kept for the page until the next one starts. Safety: a test the page stopped asking about for
/// <see cref="ViewerTimeout"/> is stopped (closed tab, sleeping laptop…), and so is any test when the agent exits.
/// The timeout is longer than a minute: Chrome runs the timers of a tab hidden for 5 minutes only once a minute.
/// </summary>
internal sealed class CpuTestService(Func<CpuTestOptions, CpuTest> create, Func<SensorsSnapshot>? sensors, string version, Func<string?> cpuModel,
    TimeSpan? viewerTimeout = null) : ICpuTestEndpoint, IDisposable
{
    public static readonly TimeSpan ViewerTimeout = TimeSpan.FromSeconds(150);
    private readonly TimeSpan _viewerTimeout = viewerTimeout ?? ViewerTimeout;
    public const int MinSeconds = 10, MaxSeconds = 24 * 3600;

    private readonly object _lock = new();
    private CpuTest? _test;
    private System.Threading.Timer? _tick;
    private int _sampling;
    private long _lastSeen = Environment.TickCount64;
    private (int Version, byte[] Png)? _png;

    /// <summary>Raised (on a worker thread) when a test starts (true) or ends (false).</summary>
    public event Action<bool>? RunningChanged;

    public bool IsRunning { get { lock (_lock) return _test?.IsRunning == true; } }

    public (string? Json, string? Error) Start(string? mode, string? load, string? seconds)
    {
        mode ??= CpuTestModes.Benchmark;
        if (!CpuTestModes.All.Contains(mode)) return (null, "bad_mode");
        bool stress = mode == CpuTestModes.Stress;
        load = stress ? load ?? CpuTestLoads.Render : null;
        if (stress && !CpuTestLoads.All.Contains(load)) return (null, "bad_load");
        TimeSpan? duration = null;
        if (stress && !string.IsNullOrEmpty(seconds) && seconds != "0")
        {
            if (!int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out int s) || s is < MinSeconds or > MaxSeconds) return (null, "bad_duration");
            duration = TimeSpan.FromSeconds(s);
        }

        CpuTest test;
        lock (_lock)
        {
            if (_test?.IsRunning == true) return (null, "already_running");
            test = create(new CpuTestOptions
            {
                AgentVersion = version, CpuModel = cpuModel(), Mode = mode, Load = load ?? CpuTestLoads.Render, Duration = duration,
            });
            _test = test;
            _png = null;
            _lastSeen = Environment.TickCount64;
            _tick?.Dispose();
            _tick = new System.Threading.Timer(_ => Tick(test), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
        RunningChanged?.Invoke(true);
        _ = test.RunAsync().ContinueWith(_ =>
        {
            Tick(test); // the last sample
            lock (_lock)
            {
                if (_test == test) { _tick?.Dispose(); _tick = null; }
            }
            RunningChanged?.Invoke(false);
        }, TaskScheduler.Default);
        return (ReportJson.Serialize(test.Snapshot(0), indented: false), null);
    }

    private void Tick(CpuTest test)
    {
        if (Interlocked.Exchange(ref _sampling, 1) == 1) return;
        try
        {
            if (test.IsRunning && Environment.TickCount64 - Interlocked.Read(ref _lastSeen) > _viewerTimeout.TotalMilliseconds)
                test.Stop(CpuTestStopReasons.NoViewer);
            if (sensors is null) return;
            var s = sensors();
            var c = s.Cpu;
            test.AddSample(new CpuTestSample((long)test.Elapsed.TotalMilliseconds, c.ClockMhz.Value, c.MaxClockMhz.Value,
                c.LoadPercent.Value, c.TemperatureC.Value, c.PackagePowerW.Value));
        }
        catch (Exception) { } // a sensor failure never stops the test
        finally { Volatile.Write(ref _sampling, 0); }
    }

    public string? Status(int since)
    {
        CpuTest? test;
        lock (_lock) test = _test;
        if (test is null) return null;
        Interlocked.Exchange(ref _lastSeen, Environment.TickCount64);
        return ReportJson.Serialize(test.Snapshot(since), indented: false);
    }

    public string? Stop()
    {
        CpuTest? test;
        lock (_lock) test = _test;
        if (test is null) return null;
        test.Stop(CpuTestStopReasons.User);
        return ReportJson.Serialize(test.Snapshot(int.MaxValue), indented: false);
    }

    /// <summary>The picture as PNG, encoded again only when it changed.</summary>
    public byte[]? Png()
    {
        CpuTest? test;
        lock (_lock) test = _test;
        if (test is null) return null;
        Interlocked.Exchange(ref _lastSeen, Environment.TickCount64);
        int version = test.FrameVersion;
        lock (_lock)
        {
            if (_png is { } p && p.Version == version) return p.Png;
        }
        var png = PngWriter.Encode(test.Scene.Width, test.Scene.Height, test.Frame);
        lock (_lock) _png = (version, png);
        return png;
    }

    public void StopFromTray()
    {
        lock (_lock) _test?.Stop(CpuTestStopReasons.User);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _test?.Stop(CpuTestStopReasons.AgentExit);
            _tick?.Dispose();
            _tick = null;
        }
    }
}
