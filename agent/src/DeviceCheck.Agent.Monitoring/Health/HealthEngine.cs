using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Monitoring.Core;

namespace DeviceCheck.Agent.Monitoring.Health;

/// <summary>
/// Thresholds of the Health Engine. Manufacturer thresholds (NVMe WCTEMP / CCTEMP, SMART attribute thresholds,
/// NVMe available spare threshold) always win; the generic ones below are used only where the device gives none.
/// </summary>
public sealed record HealthThresholds
{
    // Free space of fixed volumes: a level applies when BOTH the share and the amount are below it, so a large
    // disk with 8% (but 45 GB) free is not "critical". Same levels as the dashboard bars (web/lib/storage.ts).
    public double SpaceWarningPercent { get; init; } = 20;
    public long SpaceWarningBytes { get; init; } = 50L << 30;
    public double SpaceCriticalPercent { get; init; } = 10;
    public long SpaceCriticalBytes { get; init; } = 25L << 30;
    public double SpaceEmergencyPercent { get; init; } = 5;
    public long SpaceEmergencyBytes { get; init; } = 10L << 30;
    /// <summary>Volumes smaller than this (recovery, EFI-like) are not checked.</summary>
    public long SpaceMinVolumeBytes { get; init; } = 1L << 30;

    // Generic temperature guidance when the drive reports no thresholds, °C.
    public int HddTempWarning { get; init; } = 55;
    public int HddTempCritical { get; init; } = 60;
    public int SsdTempWarning { get; init; } = 70;
    public int SsdTempCritical { get; init; } = 80;

    // NVMe Percentage Used (share of rated endurance consumed), %.
    public int WearGood { get; init; } = 50;
    public int WearWarning { get; init; } = 90;
    public int WearCritical { get; init; } = 100;

    // Battery full charge capacity as % of design.
    public double BatteryGood { get; init; } = 90;
    public double BatteryWarning { get; init; } = 80;
    public double BatteryCritical { get; init; } = 50;

    public static HealthThresholds Default { get; } = new();
}

/// <summary>
/// Health Engine: turns collected indicators into a device status and a list of alerts. Pure and deterministic
/// (no I/O), so every rule is covered by tests. Missing data is never treated as a problem: a disk without SMART
/// is judged by what Windows reports, and with nothing to judge by its status stays unavailable.
/// </summary>
public static class HealthEngine
{
    public const string Source = "Device Check health engine";

    // Every code the engine emits (the site and the tray translate each of them; ContractTests checks the site).
    public static readonly IReadOnlyList<string> Statuses = ["healthy", "good", "warning", "critical"];
    public static readonly string[] Severities = ["emergency", "critical", "warning", "info"];
    public static readonly IReadOnlyList<string> AlertTypes =
        ["smart_critical", "smart_warning", "ssd_wear", "media_errors", "interface_errors", "high_temperature", "low_disk_space", "critical_disk_space", "battery_wear"];
    public static readonly IReadOnlyList<string> AlertReasons =
    [
        "nvme_spare_below_threshold", "nvme_reliability_degraded", "nvme_read_only", "nvme_pmr_read_only", "nvme_volatile_backup_failed",
        "smart_predict_failure", "os_unhealthy", "os_warning", "attribute_failing", "attribute_worn", "reallocated_sectors", "pending_sectors",
        "uncorrectable_sectors", "media_errors", "crc_errors", "endurance_used", "manufacturer_threshold", "generic_threshold",
        "nvme_temperature_flag", "free_space", "capacity_below_design",
    ];

    /// <summary>0 = most severe (emergency); unknown values sort last.</summary>
    public static int Rank(string severity) => Array.IndexOf(Severities, severity) is var i and >= 0 ? i : Severities.Length;

    // ---------------------------------------------------------------- storage

    public static void Evaluate(StorageHealthReport report, bool smartSampled, HealthThresholds? thresholds = null, DateTimeOffset? now = null)
    {
        var t = thresholds ?? HealthThresholds.Default;
        var at = now ?? DateTimeOffset.UtcNow;
        var alerts = new List<HealthAlert>();

        foreach (var d in report.StorageHealth.Devices)
        {
            var found = new List<HealthAlert>();
            DeviceFindings(d, t, at, found);
            if (smartSampled) d.Health.Status = DeviceStatus(d, found);
            Temperature(d, t, at, found);
            alerts.AddRange(found);
            foreach (var v in d.Volumes) Space(v, d.Id, t, at, alerts);
        }
        // Volumes outside the reported disks: only spanned ones (they list their disks). Without a disk mapping it is a
        // virtual or cloud drive (subst, Google Drive…) whose numbers mirror another volume or a quota.
        foreach (var v in report.StorageHealth.OtherVolumes.Where(v => v.DiskNumbers.HasValue)) Space(v, null, t, at, alerts);

        report.StorageHealth.Alerts = Sort(alerts);
    }

    /// <summary>Findings about the drive itself (they set its status). Temperature is handled separately.</summary>
    private static void DeviceFindings(StorageHealthDevice d, HealthThresholds t, DateTimeOffset at, List<HealthAlert> found)
    {
        var s = d.Smart;
        void Add(string type, string severity, string reason, string source, double? value = null, double? threshold = null, string? unit = null) =>
            found.Add(new HealthAlert
            {
                Id = $"{type}:{d.Id}:{reason}", Type = type, Severity = severity, Reason = reason, DetectedAt = at,
                Source = source, DeviceId = d.Id, Value = value, Threshold = threshold, Unit = unit,
            });

        // NVMe Critical Warning (log 02h byte 0): the drive's own verdict.
        if (s.Nvme?.CriticalWarningFlags is { HasValue: true, Value: { } flags })
        {
            foreach (var f in flags)
            {
                switch (f)
                {
                    case "available_spare_below_threshold": Add("smart_critical", "critical", "nvme_spare_below_threshold", "NVMe Critical Warning"); break;
                    case "reliability_degraded": Add("smart_critical", "critical", "nvme_reliability_degraded", "NVMe Critical Warning"); break;
                    case "read_only": Add("smart_critical", "critical", "nvme_read_only", "NVMe Critical Warning"); break;
                    case "persistent_memory_read_only": Add("smart_critical", "critical", "nvme_pmr_read_only", "NVMe Critical Warning"); break;
                    case "volatile_backup_failed": Add("smart_warning", "warning", "nvme_volatile_backup_failed", "NVMe Critical Warning"); break;
                }
            }
        }

        // Available spare at or below the manufacturer threshold, even if the flag was not raised yet.
        if (s.AvailableSparePercent is { HasValue: true, Value: { } spare } && s.AvailableSpareThresholdPercent is { HasValue: true, Value: { } spareThr }
            && spareThr > 0 && spare <= spareThr && !found.Any(a => a.Reason == "nvme_spare_below_threshold"))
            Add("smart_critical", "critical", "nvme_spare_below_threshold", s.AvailableSparePercent.Source, spare, spareThr, "percent");

        if (d.Health.PredictFailure is { HasValue: true, Value: true })
            Add("smart_critical", "critical", "smart_predict_failure", d.Health.PredictFailure.Source);

        switch (d.Health.OsStatus.Value)
        {
            case "unhealthy" when d.Health.OsStatus.HasValue: Add("smart_critical", "critical", "os_unhealthy", d.Health.OsStatus.Source); break;
            case "warning" when d.Health.OsStatus.HasValue: Add("smart_warning", "warning", "os_warning", d.Health.OsStatus.Source); break;
        }

        // ATA attributes at or below the manufacturer threshold: pre-failure → failing, old-age → worn out.
        foreach (var a in s.Ata?.Attributes ?? [])
        {
            if (a.Threshold is not { HasValue: true, Value: > 0 and < 255 } thr || a.Normalized is not { HasValue: true, Value: { } norm } || norm > thr.Value) continue;
            found.Add(new HealthAlert
            {
                Id = $"{(a.PreFailure ? "smart_critical" : "smart_warning")}:{d.Id}:attribute_{a.Id}",
                Type = a.PreFailure ? "smart_critical" : "smart_warning", Severity = a.PreFailure ? "critical" : "warning",
                Reason = a.PreFailure ? "attribute_failing" : "attribute_worn", DetectedAt = at, DeviceId = d.Id,
                Source = $"ATA SMART {a.Id}{(a.Name is null ? "" : " " + a.Name)}", Value = norm, Threshold = thr.Value,
            });
        }

        // Sector counters: any non-zero value means the surface or flash is degrading.
        foreach (var (field, reason) in new[] { (s.ReallocatedSectors, "reallocated_sectors"), (s.PendingSectors, "pending_sectors"), (s.UncorrectableSectors, "uncorrectable_sectors") })
            if (field is { HasValue: true, Value: > 0 }) Add("smart_warning", "warning", reason, field.Source, field.Value, 0, "count");

        if (s.MediaErrors is { HasValue: true, Value: > 0 })
            Add("media_errors", "warning", "media_errors", s.MediaErrors.Source, s.MediaErrors.Value, 0, "count");

        // Interface CRC errors point at the cable or port, not the drive: worth a look, not a bad status.
        if (s.CrcErrors is { HasValue: true, Value: > 0 })
            Add("interface_errors", "info", "crc_errors", s.CrcErrors.Source, s.CrcErrors.Value, 0, "count");

        if (s.PercentageUsed is { HasValue: true, Value: { } used })
        {
            var (sev, thr) = used >= t.WearCritical ? ("critical", t.WearCritical) : used >= t.WearWarning ? ("warning", t.WearWarning)
                : used >= t.WearGood ? ("info", t.WearGood) : (null, 0);
            if (sev is not null) Add("ssd_wear", sev, "endurance_used", s.PercentageUsed.Source, used, thr, "percent");
        }
    }

    private static Field<string?> DeviceStatus(StorageHealthDevice d, List<HealthAlert> found)
    {
        // A virtual disk's health is the health of whatever stores it on the host: nothing to judge here.
        if (d.Type.Value == "virtual") return F.Unavailable<string?>(Source, F.Reasons.NotApplicable);
        bool smart = d.Smart.Interface.HasValue;
        bool os = d.Health.OsStatus.HasValue && d.Health.OsStatus.Value is "healthy" or "warning" or "unhealthy";
        if (!smart && !os && !d.Health.PredictFailure.HasValue)
            return F.Unavailable<string?>(Source, "no_health_data");

        var worst = found.Select(a => a.Severity).OrderBy(Rank).FirstOrDefault();
        var status = worst switch
        {
            "emergency" or "critical" => "critical",
            "warning" => "warning",
            "info" => "good",
            _ => "healthy",
        };
        // Without SMART the verdict rests on the Windows status alone: say so.
        return smart ? F.Detected<string?>(status, Source) : F.Approx<string?>(status, Source, "os_status_only");
    }

    private static void Temperature(StorageHealthDevice d, HealthThresholds t, DateTimeOffset at, List<HealthAlert> found)
    {
        var tp = d.Temperature;
        if (tp.CurrentCelsius is { HasValue: true, Value: { } c })
        {
            bool hdd = d.Type.Value == "sata_hdd" || d.MediaType.Value == "hdd";
            bool ssd = !hdd && (d.Type.Value is "nvme" or "sata_ssd" || d.MediaType.Value == "ssd");
            int? warn = tp.WarningCelsius.HasValue ? tp.WarningCelsius.Value : hdd ? t.HddTempWarning : ssd ? t.SsdTempWarning : null;
            int? crit = tp.CriticalCelsius.HasValue ? tp.CriticalCelsius.Value : hdd ? t.HddTempCritical : ssd ? t.SsdTempCritical : null;
            string? sev = null;
            int? thr = null;
            bool manufacturer = false;
            if (crit is { } cr && c >= cr) (sev, thr, manufacturer) = ("critical", cr, tp.CriticalCelsius.HasValue);
            else if (warn is { } w && c >= w) (sev, thr, manufacturer) = ("warning", w, tp.WarningCelsius.HasValue);
            if (sev is not null)
            {
                found.Add(new HealthAlert
                {
                    Id = $"high_temperature:{d.Id}", Type = "high_temperature", Severity = sev,
                    Reason = manufacturer ? "manufacturer_threshold" : "generic_threshold", DetectedAt = at,
                    Source = tp.CurrentCelsius.Source, DeviceId = d.Id, Value = c, Threshold = thr, Unit = "celsius",
                });
                return;
            }
        }
        if (d.Smart.Nvme?.CriticalWarningFlags is { HasValue: true, Value: { } flags } && flags.Contains("temperature_threshold"))
            found.Add(new HealthAlert
            {
                Id = $"high_temperature:{d.Id}", Type = "high_temperature", Severity = "warning", Reason = "nvme_temperature_flag",
                DetectedAt = at, Source = "NVMe Critical Warning", DeviceId = d.Id,
            });
    }

    private static void Space(VolumeHealth v, string? deviceId, HealthThresholds t, DateTimeOffset at, List<HealthAlert> alerts)
    {
        if (v.DriveType.Value != "fixed" || !v.Letter.HasValue || v.TotalBytes.Value is not { } total || total < t.SpaceMinVolumeBytes) return;
        if (v.FreePercent is not { HasValue: true, Value: { } free } || v.FreeBytes.Value is not { } freeBytes) return;
        var (type, sev) = SpaceLevel(free, freeBytes, t) switch
        {
            "emergency" => ("critical_disk_space", "emergency"),
            "critical" => ("critical_disk_space", "critical"),
            "warning" => ("low_disk_space", "warning"),
            _ => (null, null),
        };
        if (type is null) return;
        alerts.Add(new HealthAlert
        {
            Id = $"{type}:{v.Id}", Type = type, Severity = sev!, Reason = "free_space", DetectedAt = at, Source = v.FreePercent.Source,
            // No single threshold: the level depends on both the share and the amount (see SpaceLevel).
            DeviceId = deviceId, VolumeId = v.Id, Value = free, Unit = "percent",
        });
    }

    /// <summary>normal | warning | critical | emergency.</summary>
    public static string SpaceLevel(double freePercent, long freeBytes, HealthThresholds? thresholds = null)
    {
        var t = thresholds ?? HealthThresholds.Default;
        if (freePercent < t.SpaceEmergencyPercent && freeBytes < t.SpaceEmergencyBytes) return "emergency";
        if (freePercent < t.SpaceCriticalPercent && freeBytes < t.SpaceCriticalBytes) return "critical";
        if (freePercent <= t.SpaceWarningPercent && freeBytes < t.SpaceWarningBytes) return "warning";
        // Even a large volume that is almost full deserves a note (fragmentation, no room for updates).
        if (freePercent < t.SpaceEmergencyPercent) return "warning";
        return "normal";
    }

    // ---------------------------------------------------------------- battery

    public static void Evaluate(BatteryHealthReport report, HealthThresholds? thresholds = null, DateTimeOffset? now = null)
    {
        var t = thresholds ?? HealthThresholds.Default;
        var at = now ?? DateTimeOffset.UtcNow;
        var alerts = new List<HealthAlert>();
        foreach (var b in report.BatteryHealth.Batteries)
        {
            if (b.CapacityPercent is not { HasValue: true, Value: { } cap })
            {
                b.Health.Status = F.Unavailable<string?>(Source, "no_health_data");
                continue;
            }
            string status = cap < t.BatteryCritical ? "critical" : cap < t.BatteryWarning ? "warning" : cap < t.BatteryGood ? "good" : "healthy";
            string? sev = status is "critical" or "warning" ? status : null;
            double thr = status == "critical" ? t.BatteryCritical : t.BatteryWarning;
            b.Health.Status = F.Detected<string?>(status, Source);
            if (sev is not null)
                alerts.Add(new HealthAlert
                {
                    Id = $"battery_wear:{b.Id}", Type = "battery_wear", Severity = sev, Reason = "capacity_below_design", DetectedAt = at,
                    Source = b.CapacityPercent.Source, DeviceId = b.Id, Value = cap, Threshold = thr, Unit = "percent",
                });
        }
        report.BatteryHealth.Alerts = Sort(alerts);
    }

    private static List<HealthAlert> Sort(List<HealthAlert> alerts) =>
        alerts.DistinctBy(a => a.Id).OrderBy(a => Rank(a.Severity)).ThenBy(a => a.Type, StringComparer.Ordinal).ThenBy(a => a.Id, StringComparer.Ordinal).ToList();
}
