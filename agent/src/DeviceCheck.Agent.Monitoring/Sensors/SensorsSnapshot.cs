using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Monitoring.Sensors;

// SensorsSnapshot v1.0 — live readings for the stress tests (GET /api/sensors), sampled about once a second.
// Units are part of the names: *_mhz, *_c, *_w, *_mv, *_rpm, *_percent, *_bytes.
// Everything readable without administrator rights comes from Windows itself (performance counters, the WDDM kernel
// thunks that Task Manager uses). CPU temperature and package power need the elevated PawnIO helper.

public static class SensorsSchema
{
    public const string Version = "1.0";
    public const string Kind = "sensors";
}

public sealed class SensorsSnapshot
{
    public string SchemaVersion { get; init; } = SensorsSchema.Version;
    public string Kind { get; init; } = SensorsSchema.Kind;
    public DateTimeOffset CollectedAt { get; set; } = DateTimeOffset.UtcNow;
    public CpuSensors Cpu { get; set; } = new();
    public List<GpuSensors> Gpus { get; set; } = [];
}

public sealed class CpuSensors
{
    /// <summary>Busy share of all logical processors (% Processor Time): 100 when every thread is busy, whatever the clock.</summary>
    public Field<double?> LoadPercent { get; set; } = F.None<double?>();
    /// <summary>Effective clock averaged over all logical processors: nominal clock × % Processor Performance.</summary>
    public Field<int?> ClockMhz { get; set; } = F.None<int?>();
    /// <summary>Highest effective clock of a single logical processor in this sample.</summary>
    public Field<int?> MaxClockMhz { get; set; } = F.None<int?>();
    /// <summary>Nominal (base) clock the effective clock is relative to.</summary>
    public Field<int?> BaseClockMhz { get; set; } = F.None<int?>();
    /// <summary>Tctl/Tdie through PawnIO (elevated helper). Unavailable otherwise: the ACPI thermal zone is not the CPU.</summary>
    public Field<double?> TemperatureC { get; set; } = F.None<double?>();
    /// <summary>Package power from the RAPL energy counter (elevated helper).</summary>
    public Field<double?> PackagePowerW { get; set; } = F.None<double?>();
    public List<CpuThreadSensors> Threads { get; set; } = [];
}

/// <summary>One logical processor. <see cref="Index"/> is its position in Windows' processor order (group-major).</summary>
public sealed record CpuThreadSensors(int Index, double LoadPercent, int ClockMhz);

public sealed class GpuSensors
{
    /// <summary>"gpu:" + adapter LUID: stable while Windows runs, never sent anywhere else.</summary>
    public string Id { get; set; } = "";
    public Field<string?> Name { get; set; } = F.None<string?>();
    /// <summary>PCI vendor id, "0x1002".</summary>
    public Field<string?> VendorId { get; set; } = F.None<string?>();
    /// <summary>Highest engine utilization (3D, compute, copy…) summed over processes, like Task Manager.</summary>
    public Field<double?> LoadPercent { get; set; } = F.None<double?>();
    public Field<double?> TemperatureC { get; set; } = F.None<double?>();
    public Field<int?> CoreClockMhz { get; set; } = F.None<int?>();
    public Field<int?> CoreClockMaxMhz { get; set; } = F.None<int?>();
    public Field<int?> MemoryClockMhz { get; set; } = F.None<int?>();
    public Field<int?> MemoryClockMaxMhz { get; set; } = F.None<int?>();
    public Field<int?> VoltageMv { get; set; } = F.None<int?>();
    /// <summary>Power draw relative to the adapter's limit, as the driver reports it to Windows.</summary>
    public Field<double?> PowerPercent { get; set; } = F.None<double?>();
    public Field<int?> FanRpm { get; set; } = F.None<int?>();
    public Field<long?> DedicatedUsedBytes { get; set; } = F.None<long?>();
    public Field<long?> SharedUsedBytes { get; set; } = F.None<long?>();
}

// ---------------------------------------------------------------- sources

/// <summary>Raw per-processor counters. Load and performance are rates: the first sample after opening has none.</summary>
public sealed record CpuSample(double? TotalLoadPercent, double? TotalPerformancePercent, IReadOnlyList<CpuThreadSample> Threads);

/// <param name="Index">Windows processor order (group-major).</param>
/// <param name="PerformancePercent">Effective clock as a share of <paramref name="NominalMhz"/>; above 100 while boosting.</param>
public sealed record CpuThreadSample(int Index, int Group, int Number, double LoadPercent, double PerformancePercent, int NominalMhz);

public interface ICpuSensorSource : IDisposable
{
    /// <summary>Collects the counters (each call ends the previous measuring interval). Null when unavailable.</summary>
    CpuSample? Sample();
}

public sealed record GpuSample(
    ulong Luid,
    string Name,
    uint VendorId,
    double? LoadPercent,
    double? TemperatureC,
    double? TemperatureMaxC,
    int? CoreClockMhz,
    int? CoreClockMaxMhz,
    int? MemoryClockMhz,
    int? MemoryClockMaxMhz,
    int? VoltageMv,
    double? PowerPercent,
    int? FanRpm,
    long? DedicatedUsedBytes,
    long? SharedUsedBytes);

public interface IGpuSensorSource : IDisposable
{
    IReadOnlyList<GpuSample> Sample();
}

/// <summary>CPU temperature and package power read through PawnIO by the elevated helper (or directly when elevated).</summary>
public sealed record CpuPowerSample(DateTimeOffset At, double? TemperatureC, double? PackagePowerW, string Source);

/// <summary>Why CPU temperature is not shown: requires_admin, pawnio_not_installed, unsupported_platform…</summary>
public interface ICpuPowerProvider
{
    /// <summary>Latest reading, or null with <see cref="UnavailableReason"/>.</summary>
    CpuPowerSample? Latest { get; }
    string UnavailableReason { get; }
}
