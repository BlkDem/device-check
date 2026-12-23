using System.Globalization;
using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Monitoring.Sensors;

public sealed class SensorHubOptions
{
    /// <summary>Requests closer together than this share one sample (several pages may poll at once).</summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromMilliseconds(900);
    /// <summary>Counters are closed after this long without a request; nothing is sampled while nobody looks.</summary>
    public TimeSpan IdleClose { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Rates over a longer interval than this are not "current": such a sample is taken twice.</summary>
    public TimeSpan StaleRate { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan Warmup { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// Live sensors on demand: opens the counters on the first request, samples at most once per
/// <see cref="SensorHubOptions.MinInterval"/>, and closes them again when nobody asked for a while.
/// </summary>
public sealed class SensorHub(Func<ICpuSensorSource> openCpu, Func<IGpuSensorSource> openGpu, ICpuPowerProvider? power = null,
    SensorHubOptions? options = null) : IDisposable
{
    private readonly SensorHubOptions _o = options ?? new();
    private readonly object _lock = new();
    private ICpuSensorSource? _cpu;
    private IGpuSensorSource? _gpu;
    private DateTimeOffset _collectedAt;
    private SensorsSnapshot? _last;
    private Timer? _idle;
    private bool _disposed;

    public const string CpuLoadSource = @"PDH \Processor Information(*)\% Processor Time";
    public const string CpuClockSource = @"PDH \Processor Information(*)\% Processor Performance × nominal clock";
    public const string CpuNominalSource = "CallNtPowerInformation ProcessorInformation.MaxMhz";
    public const string GpuPerfSource = "D3DKMTQueryAdapterInfo ADAPTERPERFDATA";
    public const string GpuNodeSource = "D3DKMTQueryAdapterInfo NODEPERFDATA";
    public const string GpuLoadSource = @"PDH \GPU Engine(*)\Utilization Percentage";
    public const string GpuMemorySource = @"PDH \GPU Adapter Memory(*)";

    public SensorsSnapshot Sample()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var now = DateTimeOffset.UtcNow;
            _idle ??= new Timer(_ => CloseIfIdle(), null, _o.IdleClose, _o.IdleClose);
            _lastRequest = now;
            if (_last is not null && now - _last.CollectedAt < _o.MinInterval) return _last;

            bool fresh = _cpu is null || now - _collectedAt > _o.StaleRate;
            _cpu ??= Try(openCpu);
            _gpu ??= Try(openGpu);
            if (fresh)
            {
                // Rates need two collections: the first one only starts the measuring interval.
                TrySample(_cpu);
                TrySample(_gpu);
                Thread.Sleep(_o.Warmup);
            }
            var cpu = TrySample(_cpu);
            var gpus = TrySample(_gpu) ?? [];
            _collectedAt = DateTimeOffset.UtcNow;
            _last = Build(cpu, gpus, power?.Latest, power?.UnavailableReason ?? F.Reasons.RequiresAdmin, _collectedAt);
            return _last;
        }
    }

    private DateTimeOffset _lastRequest;

    private static T? Try<T>(Func<T> open) where T : class
    {
        try { return open(); }
        catch (Exception) { return null; }
    }

    private static CpuSample? TrySample(ICpuSensorSource? s)
    {
        try { return s?.Sample(); }
        catch (Exception) { return null; }
    }

    private static IReadOnlyList<GpuSample>? TrySample(IGpuSensorSource? s)
    {
        try { return s?.Sample(); }
        catch (Exception) { return null; }
    }

    private void CloseIfIdle()
    {
        lock (_lock)
        {
            if (_disposed || DateTimeOffset.UtcNow - _lastRequest < _o.IdleClose) return;
            CloseSources();
            _idle?.Dispose();
            _idle = null;
        }
    }

    private void CloseSources()
    {
        _cpu?.Dispose();
        _gpu?.Dispose();
        _cpu = null;
        _gpu = null;
        _last = null;
    }

    // ---------------------------------------------------------------- mapping (pure, tested)

    internal static SensorsSnapshot Build(CpuSample? cpu, IReadOnlyList<GpuSample> gpus, CpuPowerSample? power, string powerReason, DateTimeOffset at)
    {
        var s = new SensorsSnapshot { CollectedAt = at };
        var c = s.Cpu;
        if (cpu is null)
        {
            c.LoadPercent = F.Unavailable<double?>(CpuLoadSource, F.Reasons.NotExposed);
            c.ClockMhz = c.MaxClockMhz = F.Unavailable<int?>(CpuClockSource, F.Reasons.NotExposed);
            c.BaseClockMhz = F.Unavailable<int?>(CpuNominalSource, F.Reasons.NotExposed);
        }
        else
        {
            int nominal = cpu.Threads.Count > 0 ? cpu.Threads.Max(t => t.NominalMhz) : 0;
            c.LoadPercent = cpu.TotalLoadPercent is double l
                ? F.Exact<double?>(Math.Round(Math.Clamp(l, 0, 100), 1), CpuLoadSource)
                : F.Unavailable<double?>(CpuLoadSource, F.Reasons.NotReported);
            c.BaseClockMhz = nominal > 0 ? F.Exact<int?>(nominal, CpuNominalSource) : F.Unavailable<int?>(CpuNominalSource, F.Reasons.NotReported);
            c.ClockMhz = cpu.TotalPerformancePercent is double p && nominal > 0
                ? F.Approx<int?>((int)Math.Round(p / 100 * nominal), CpuClockSource, "effective_clock")
                : F.Unavailable<int?>(CpuClockSource, F.Reasons.NotReported);
            c.Threads = cpu.Threads
                .Select(t => new CpuThreadSensors(t.Index, Math.Round(Math.Clamp(t.LoadPercent, 0, 100), 1), (int)Math.Round(t.PerformancePercent / 100 * t.NominalMhz)))
                .ToList();
            c.MaxClockMhz = c.Threads.Count > 0 && c.Threads.Max(t => t.ClockMhz) is > 0 and var max
                ? F.Approx<int?>(max, CpuClockSource, "effective_clock")
                : F.Unavailable<int?>(CpuClockSource, F.Reasons.NotReported);
        }

        if (power is null)
        {
            c.TemperatureC = F.Unavailable<double?>("PawnIO", powerReason);
            c.PackagePowerW = F.Unavailable<double?>("PawnIO", powerReason);
        }
        else
        {
            c.TemperatureC = power.TemperatureC is double t
                ? F.Exact<double?>(Math.Round(t, 1), power.Source + " THM_TCON_CUR_TMP")
                : F.Unavailable<double?>(power.Source, F.Reasons.NotReported);
            c.PackagePowerW = power.PackagePowerW is double w
                ? F.Approx<double?>(Math.Round(w, 1), power.Source + " RAPL PKG_ENERGY_STAT", "rapl_estimate")
                : F.Unavailable<double?>(power.Source, F.Reasons.NotReported);
        }

        foreach (var g in gpus) s.Gpus.Add(Map(g));
        return s;
    }

    private static GpuSensors Map(GpuSample g)
    {
        static Field<int?> Int(int? v, string src) => v is > 0 ? F.Exact<int?>(v, src) : F.Unavailable<int?>(src, F.Reasons.NotReported);
        return new GpuSensors
        {
            Id = $"gpu:{g.Luid:X16}",
            Name = F.Exact<string?>(g.Name, "DXGI IDXGIAdapter1::GetDesc1"),
            VendorId = F.Exact<string?>("0x" + g.VendorId.ToString("X4", CultureInfo.InvariantCulture), "DXGI IDXGIAdapter1::GetDesc1"),
            LoadPercent = g.LoadPercent is double l
                ? F.Exact<double?>(Math.Round(Math.Clamp(l, 0, 100), 1), GpuLoadSource)
                : F.Unavailable<double?>(GpuLoadSource, F.Reasons.NotReported),
            // A driver that does not report a value leaves it at zero.
            TemperatureC = g.TemperatureC is > 0 and var t
                ? F.Exact<double?>(Math.Round(t, 1), GpuPerfSource)
                : F.Unavailable<double?>(GpuPerfSource, F.Reasons.NotReported),
            CoreClockMhz = Int(g.CoreClockMhz, GpuNodeSource),
            CoreClockMaxMhz = Int(g.CoreClockMaxMhz, GpuNodeSource),
            MemoryClockMhz = Int(g.MemoryClockMhz, GpuPerfSource),
            MemoryClockMaxMhz = Int(g.MemoryClockMaxMhz, GpuPerfSource),
            VoltageMv = Int(g.VoltageMv, GpuNodeSource),
            PowerPercent = g.PowerPercent is > 0 and var p
                ? F.Approx<double?>(Math.Round(p, 1), GpuPerfSource, "driver_power_share")
                : F.Unavailable<double?>(GpuPerfSource, F.Reasons.NotReported),
            FanRpm = g.FanRpm is { } fan ? F.Exact<int?>(fan, GpuPerfSource) : F.Unavailable<int?>(GpuPerfSource, F.Reasons.NotReported),
            DedicatedUsedBytes = g.DedicatedUsedBytes is long d ? F.Exact<long?>(d, GpuMemorySource + @"\Dedicated Usage") : F.Unavailable<long?>(GpuMemorySource, F.Reasons.NotReported),
            SharedUsedBytes = g.SharedUsedBytes is long sh ? F.Exact<long?>(sh, GpuMemorySource + @"\Shared Usage") : F.Unavailable<long?>(GpuMemorySource, F.Reasons.NotReported),
        };
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _idle?.Dispose();
            CloseSources();
        }
    }
}
