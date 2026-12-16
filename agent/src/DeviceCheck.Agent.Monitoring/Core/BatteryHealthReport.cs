using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Monitoring.Core;

// BatteryHealthReport v1.0 — System Health Monitor, battery part. Same building blocks as StorageHealthReport.
// Units are part of the names: *_mwh, *_mw, *_mv, *_percent.

public static class BatteryHealthSchema
{
    public const string Version = "1.0";
    public const string Kind = "battery_health";
}

public sealed class BatteryHealthReport
{
    public string SchemaVersion { get; init; } = BatteryHealthSchema.Version;
    public string Kind { get; init; } = BatteryHealthSchema.Kind;
    public DateTimeOffset CollectedAt { get; set; } = DateTimeOffset.UtcNow;
    public ScanInfo Scan { get; set; } = new();
    public BatteryHealthSection BatteryHealth { get; set; } = new();
    public List<Limitation> Limitations { get; set; } = [];
    public ScanDiagnostics Diagnostics { get; set; } = new();
}

public sealed class BatteryHealthSection
{
    /// <summary>Empty on a desktop (see the no_battery limitation).</summary>
    public List<BatteryDevice> Batteries { get; set; } = [];
    public List<HealthAlert> Alerts { get; set; } = [];
}

public sealed class BatteryDevice
{
    /// <summary>Stable id: hash of the device path. Never the serial number.</summary>
    public string Id { get; set; } = "";
    public Field<string?> Name { get; set; } = F.None<string?>();
    public Field<string?> Manufacturer { get; set; } = F.None<string?>();
    /// <summary>li_ion | li_polymer | nimh | nicd | lead_acid | lithium | rechargeable_alkaline | unknown.</summary>
    public Field<string?> Chemistry { get; set; } = F.None<string?>();
    public Field<string?> Serial { get; set; } = F.Private<string?>();

    public Field<long?> DesignCapacityMwh { get; set; } = F.None<long?>();
    public Field<long?> FullChargeCapacityMwh { get; set; } = F.None<long?>();
    /// <summary>Full charge capacity as a share of the design capacity (may exceed 100 for a new battery).</summary>
    public Field<double?> CapacityPercent { get; set; } = F.None<double?>();
    /// <summary>100 − capacity_percent, not below 0.</summary>
    public Field<double?> WearPercent { get; set; } = F.None<double?>();
    public Field<long?> CycleCount { get; set; } = F.None<long?>();

    public Field<long?> RemainingCapacityMwh { get; set; } = F.None<long?>();
    /// <summary>Charge level against the current full charge capacity, as Windows shows it.</summary>
    public Field<double?> ChargePercent { get; set; } = F.None<double?>();
    /// <summary>charging | discharging | on_ac (plugged in, not charging) | unknown.</summary>
    public Field<string?> PowerState { get; set; } = F.None<string?>();
    /// <summary>Positive while charging, negative while discharging.</summary>
    public Field<long?> RateMw { get; set; } = F.None<long?>();
    public Field<long?> VoltageMv { get; set; } = F.None<long?>();

    public BatteryHealthState Health { get; set; } = new();
}

public sealed class BatteryHealthState
{
    /// <summary>healthy | good | warning | critical, from capacity_percent. Unavailable without the design capacity.</summary>
    public Field<string?> Status { get; set; } = F.Unavailable<string?>("health engine", "not_evaluated");
}

/// <summary>Raw battery data from the OS (IOCTL_BATTERY_QUERY_INFORMATION / _STATUS on Windows). Nulls = not reported.</summary>
public sealed record BatteryData(
    string DevicePath,
    string? Name,
    string? Manufacturer,
    string? Chemistry,
    long? DesignCapacityMwh,
    long? FullChargeCapacityMwh,
    long? CycleCount,
    bool RelativeCapacity,
    long? RemainingCapacityMwh,
    long? RateMw,
    long? VoltageMv,
    bool? PowerOnline,
    bool? Charging,
    bool? Discharging);

/// <summary>Battery enumeration (read-only). An exception is recorded in the report diagnostics by the monitor.</summary>
public interface IBatterySource
{
    IReadOnlyList<BatteryData> Batteries();
}
