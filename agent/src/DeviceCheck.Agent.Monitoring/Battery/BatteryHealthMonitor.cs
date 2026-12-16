using System.Diagnostics;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Monitoring.Core;
using DeviceCheck.Agent.Monitoring.Health;
using DeviceCheck.Agent.Monitoring.Storage;

namespace DeviceCheck.Agent.Monitoring.Battery;

/// <summary>
/// Battery part of the System Health Monitor: capacity against design (wear), cycles and the current charge state.
/// Read-only; no admin rights needed. A desktop has no battery: an empty list with the no_battery limitation.
/// </summary>
public sealed class BatteryHealthMonitor(IBatterySource source, string agentVersion = "0.0.0", HealthThresholds? thresholds = null)
    : IHealthMonitor<BatteryHealthReport>
{
    public const string SourceName = "IOCTL_BATTERY_QUERY_INFORMATION";
    private const string StatusSource = "IOCTL_BATTERY_QUERY_STATUS";

    public string Id => "battery";

    public Task<BatteryHealthReport> SampleAsync(SampleKind kind, CancellationToken ct = default) =>
        Task.Run(() => Sample(), ct);

    public BatteryHealthReport Sample()
    {
        var sw = Stopwatch.StartNew();
        var report = new BatteryHealthReport();
        report.Scan.AgentVersion = agentVersion;
        report.Scan.Collector.Version = agentVersion;
        report.Scan.Platform = "Windows";
        var diag = new CollectorDiagnostics { Id = "battery" };
        report.Diagnostics.Collectors.Add(diag);
        try
        {
            foreach (var b in source.Batteries()) report.BatteryHealth.Batteries.Add(Map(b));
            diag.Status = "ok";
        }
        catch (Exception e)
        {
            diag.Status = "failed";
            diag.Errors.Add($"{e.GetType().Name}: {e.Message}");
        }
        diag.DurationMs = sw.ElapsedMilliseconds;
        if (diag.Status == "ok" && report.BatteryHealth.Batteries.Count == 0) report.Limitations.Add(new Limitation("battery", "no_battery"));

        HealthEngine.Evaluate(report, thresholds);
        report.CollectedAt = DateTimeOffset.UtcNow;
        report.Diagnostics.DurationMs = sw.ElapsedMilliseconds;
        return report;
    }

    public static BatteryDevice Map(BatteryData b)
    {
        var d = new BatteryDevice
        {
            Id = DiskInventory.StableId("battery", b.DevicePath),
            Name = F.Exact(b.Name, SourceName),
            Manufacturer = F.Exact(b.Manufacturer, SourceName),
            Chemistry = F.Exact(b.Chemistry, SourceName),
            // The battery reports 0 when it has no cycle counter.
            CycleCount = b.CycleCount is > 0 ? F.Exact(b.CycleCount, SourceName) : F.Unavailable<long?>(SourceName, F.Reasons.NotReported),
            VoltageMv = b.VoltageMv is > 0 ? F.Exact(b.VoltageMv, StatusSource) : F.Unavailable<long?>(StatusSource, F.Reasons.NotReported),
        };

        // Some batteries report capacities in relative units instead of mWh: the ratios still hold, the energy does not.
        Field<long?> Energy(long? v, string src, bool zeroIsValue = false) =>
            b.RelativeCapacity ? F.Unavailable<long?>(src, "relative_capacity_units")
            : v is long x && (x > 0 || (zeroIsValue && x == 0)) ? F.Exact<long?>(x, src)
            : F.Unavailable<long?>(src, F.Reasons.NotReported);
        d.DesignCapacityMwh = Energy(b.DesignCapacityMwh, SourceName);
        d.FullChargeCapacityMwh = Energy(b.FullChargeCapacityMwh, SourceName);
        d.RemainingCapacityMwh = Energy(b.RemainingCapacityMwh, StatusSource, zeroIsValue: true);
        // Rate is in the same units as the capacity: signed mW, or meaningless relative units.
        d.RateMw = b.RelativeCapacity ? F.Unavailable<long?>(StatusSource, "relative_capacity_units")
            : b.RateMw is long rate ? F.Exact<long?>(rate, StatusSource)
            : F.Unavailable<long?>(StatusSource, F.Reasons.NotReported);

        if (b.DesignCapacityMwh is long design and > 0 && b.FullChargeCapacityMwh is long full and > 0)
        {
            double cap = Math.Round(100.0 * full / design, 1);
            d.CapacityPercent = F.Detected<double?>(cap, "full charge capacity / design capacity");
            d.WearPercent = F.Detected<double?>(Math.Max(0, Math.Round(100 - cap, 1)), "100 − capacity_percent");
        }
        else
        {
            var reason = b.DesignCapacityMwh is > 0 ? "full_capacity_not_reported" : "design_capacity_not_reported";
            d.CapacityPercent = F.Unavailable<double?>(SourceName, reason);
            d.WearPercent = F.Unavailable<double?>(SourceName, reason);
        }

        d.ChargePercent = b.FullChargeCapacityMwh is long fc and > 0 && b.RemainingCapacityMwh is long rem and >= 0
            ? F.Exact<double?>(Math.Round(Math.Min(100, 100.0 * rem / fc), 1), StatusSource)
            : F.Unavailable<double?>(StatusSource, F.Reasons.NotReported);

        string? state = b.Charging == true ? "charging" : b.Discharging == true ? "discharging" : b.PowerOnline == true ? "on_ac" : null;
        d.PowerState = state is null ? F.Unavailable<string?>(StatusSource, F.Reasons.NotReported) : F.Exact<string?>(state, StatusSource);
        return d;
    }
}
