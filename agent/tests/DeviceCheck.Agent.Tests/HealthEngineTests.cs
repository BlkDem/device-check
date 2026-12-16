using System.Text.Json.Nodes;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Core.Sources;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Monitoring.Battery;
using DeviceCheck.Agent.Monitoring.Core;
using DeviceCheck.Agent.Monitoring.Health;
using DeviceCheck.Agent.Tests.Fixtures;
using static DeviceCheck.Agent.Tests.Fixtures.StorageMachines;

namespace DeviceCheck.Agent.Tests;

public class HealthEngineTests
{
    private static async Task<StorageHealthReport> Full(FakeWmi? wmi = null, FakeStorageDevices? devices = null, FakeVolumes? platform = null) =>
        await Monitor(wmi, devices, platform).SampleAsync(SampleKind.Full);

    private static StorageHealthDevice Disk(StorageHealthReport r, int n) => r.StorageHealth.Devices.Single(d => d.DiskNumber.Value == n);
    private static List<HealthAlert> Alerts(StorageHealthReport r, int n) => r.StorageHealth.Alerts.Where(a => a.DeviceId == Disk(r, n).Id && a.VolumeId is null).ToList();

    [Fact]
    public async Task Healthy_drives_and_degraded_hdd()
    {
        var r = await Full();
        Assert.Equal("healthy", Disk(r, 0).Health.Status.Value);                 // NVMe: 15% used, no warnings
        Assert.Equal(Confidence.Detected, Disk(r, 0).Health.Status.Confidence);
        Assert.Empty(Alerts(r, 0));
        Assert.Equal("healthy", Disk(r, 1).Health.Status.Value);                 // SATA SSD, all attributes fine

        // HDD: Windows says "warning", 8 reallocated, 2 pending, 1 uncorrectable sector.
        var hdd = Disk(r, 2);
        Assert.Equal("warning", hdd.Health.Status.Value);
        Assert.Equal(new[] { "os_warning", "pending_sectors", "reallocated_sectors", "uncorrectable_sectors" },
            Alerts(r, 2).Select(a => a.Reason).Order());
        Assert.All(Alerts(r, 2), a => Assert.Equal("warning", a.Severity));
        Assert.Equal(8, Alerts(r, 2).Single(a => a.Reason == "reallocated_sectors").Value);

        Assert.Equal("healthy", Disk(r, 3).Health.Status.Value);                 // USB stick: Windows counters, 7% wear
        Assert.Equal(F.Reasons.NotApplicable, Disk(r, 4).Health.Status.Reason);   // virtual disk: depends on the host
    }

    [Fact]
    public async Task Free_space_alerts_use_share_and_amount()
    {
        var r = await Full();
        var space = r.StorageHealth.Alerts.Where(a => a.VolumeId is not null).ToList();
        var e = Disk(r, 1).Volumes.Single(v => v.Letter.Value == "E:");          // 400 GB, 15 GB (3.75%) free
        var f = Disk(r, 2).Volumes.Single(v => v.Letter.Value == "F:");          // 4 TB, 150 GB (3.75%) free
        Assert.Equal(new[] { (e.Id, "critical_disk_space", "critical"), (f.Id, "low_disk_space", "warning") },
            space.Select(a => (a.VolumeId!, a.Type, a.Severity)).OrderBy(x => x.Item3));
        Assert.Equal(3.8, space.Single(a => a.VolumeId == e.Id).Value);
        Assert.Null(space[0].Threshold);
        Assert.Equal(Disk(r, 1).Id, space.Single(a => a.VolumeId == e.Id).DeviceId);
        // Alerts are sorted: most severe first.
        Assert.Equal(r.StorageHealth.Alerts.OrderBy(a => HealthEngine.Rank(a.Severity)).Select(a => a.Id), r.StorageHealth.Alerts.Select(a => a.Id));
    }

    [Theory]
    [InlineData(50.0, 500L, "normal")]
    [InlineData(20.0, 49L, "warning")]
    [InlineData(15.0, 60L, "normal")]     // 15% of a big disk: still 60 GiB
    [InlineData(8.0, 45L, "warning")]     // this PC's C: (577 GiB, 45 GiB free) is low, not critical
    [InlineData(8.0, 20L, "critical")]
    [InlineData(4.0, 140L, "warning")]    // almost full, however big
    [InlineData(4.0, 20L, "critical")]
    [InlineData(4.0, 9L, "emergency")]
    public void Space_levels(double freePercent, long freeGiB, string level) =>
        Assert.Equal(level, HealthEngine.SpaceLevel(freePercent, freeGiB << 30));

    [Fact]
    public async Task Removable_unmapped_and_small_volumes_are_not_checked()
    {
        var wmi = Wmi();
        var r = await Full(wmi);
        Assert.DoesNotContain(r.StorageHealth.Alerts, a => a.VolumeId == Disk(r, 3).Volumes[0].Id); // removable stick

        // Other volumes: Z: (subst, no disk mapping) never alerts, even when it is full.
        var full = new FakeVolumes(new VolumeData(@"C:\", "NTFS", "fixed", 1900 * GB, 1400 * GB), new VolumeData(@"Z:\", "NTFS", "fixed", 1900 * GB, 1 * GB));
        r = await Full(platform: full);
        var z = r.StorageHealth.OtherVolumes.Single(v => v.Letter.Value == "Z:");
        Assert.True(z.FreePercent.Value < 1);
        Assert.DoesNotContain(r.StorageHealth.Alerts, a => a.VolumeId == z.Id);
    }

    [Fact]
    public async Task Without_admin_hdd_is_judged_by_windows_only()
    {
        var wmi = Wmi()
            .Throw("MSStorageDriver_ATAPISmartData", new WmiException("q", "denied", null, "AccessDenied"))
            .Throw("MSFT_StorageReliabilityCounter", new WmiException("q", "denied", null, "AccessDenied"));
        var r = await Full(wmi, platform: Platform(elevated: false));
        var hdd = Disk(r, 2);
        Assert.Equal("warning", hdd.Health.Status.Value);
        Assert.Equal(Confidence.Approximate, hdd.Health.Status.Confidence);
        Assert.Equal("os_status_only", hdd.Health.Status.Note);
        Assert.Equal("healthy", Disk(r, 1).Health.Status.Value);
        Assert.Equal("os_status_only", Disk(r, 1).Health.Status.Note);
    }

    [Fact]
    public async Task Quick_sample_keeps_status_unevaluated_but_checks_space()
    {
        var r = await Monitor().SampleAsync(SampleKind.Quick);
        Assert.All(r.StorageHealth.Devices, d => Assert.Equal("not_evaluated", d.Health.Status.Reason));
        Assert.Contains(r.StorageHealth.Alerts, a => a.Type == "critical_disk_space");
    }

    [Theory]
    [InlineData((byte)0x01, "nvme_spare_below_threshold", "critical")]
    [InlineData((byte)0x04, "nvme_reliability_degraded", "critical")]
    [InlineData((byte)0x08, "nvme_read_only", "critical")]
    [InlineData((byte)0x10, "nvme_volatile_backup_failed", "warning")]
    public async Task Nvme_critical_warning(byte bits, string reason, string status)
    {
        var dev = Devices();
        dev.Health[0] = () => NvmeLogBuilder.Health(criticalWarning: bits);
        var r = await Full(devices: dev);
        Assert.Equal(status, Disk(r, 0).Health.Status.Value);
        Assert.Contains(Alerts(r, 0), a => a.Reason == reason);
    }

    [Fact]
    public async Task Nvme_spare_media_errors_and_temperature_flag()
    {
        var dev = Devices();
        dev.Health[0] = () => NvmeLogBuilder.Health(spare: 8, spareThr: 10, mediaErrors: 3, criticalWarning: 0x02);
        var r = await Full(devices: dev);
        Assert.Equal("critical", Disk(r, 0).Health.Status.Value);
        var a = Alerts(r, 0);
        var spare = a.Single(x => x.Reason == "nvme_spare_below_threshold");
        Assert.Equal((8.0, 10.0, "percent"), (spare.Value!.Value, spare.Threshold!.Value, spare.Unit));
        Assert.Equal(3, a.Single(x => x.Type == "media_errors").Value);
        // Temperature flag raised but the reading (42 °C) is under every threshold: the drive's flag is reported as such.
        Assert.Equal("nvme_temperature_flag", a.Single(x => x.Type == "high_temperature").Reason);
    }

    [Theory]
    [InlineData(49, "healthy", null)]
    [InlineData(50, "good", "info")]
    [InlineData(90, "warning", "warning")]
    [InlineData(100, "critical", "critical")]
    [InlineData(140, "critical", "critical")]
    public async Task Nvme_wear(int used, string status, string? severity)
    {
        var dev = Devices();
        dev.Health[0] = () => NvmeLogBuilder.Health(used: used);
        var r = await Full(devices: dev);
        Assert.Equal(status, Disk(r, 0).Health.Status.Value);
        Assert.Equal(severity, Alerts(r, 0).SingleOrDefault(a => a.Type == "ssd_wear")?.Severity);
    }

    [Theory]
    [InlineData(84, null, null)]
    [InlineData(85, "warning", "manufacturer_threshold")]  // WCTEMP 85
    [InlineData(96, "critical", "manufacturer_threshold")] // CCTEMP 95
    public async Task Temperature_against_manufacturer_thresholds(int temp, string? severity, string? reason)
    {
        var dev = Devices();
        dev.Health[0] = () => NvmeLogBuilder.Health(tempC: temp);
        var r = await Full(devices: dev);
        var t = Alerts(r, 0).SingleOrDefault(a => a.Type == "high_temperature");
        Assert.Equal((severity, reason), (t?.Severity, t?.Reason));
        Assert.Equal("healthy", Disk(r, 0).Health.Status.Value); // heat is a condition, not a drive fault
        if (t is not null) Assert.Equal("celsius", t.Unit);
    }

    [Fact]
    public async Task Temperature_without_thresholds_uses_generic_guidance()
    {
        var dev = Devices();
        dev.Health[0] = () => NvmeLogBuilder.Health(tempC: 81);
        dev.Identify[0] = () => NvmeLogBuilder.Identify(warnC: 0, critC: 0);
        dev.Temperature[0] = () => new DeviceTemperatureData(81, null, null);
        var r = await Full(devices: dev);
        var t = Alerts(r, 0).Single(a => a.Type == "high_temperature");
        Assert.Equal(("critical", "generic_threshold", 80.0), (t.Severity, t.Reason, t.Threshold!.Value));
    }

    [Fact]
    public void Ata_attribute_at_threshold()
    {
        var report = new StorageHealthReport();
        var d = new StorageHealthDevice { Id = "disk-1" };
        d.Smart.Interface = F.Exact<string?>("ata_smart", "test");
        d.Smart.Ata = new AtaSmartInfo
        {
            Attributes =
            [
                new SmartAttribute { Id = 5, PreFailure = true, Normalized = F.Exact<int?>(10, "t"), Threshold = F.Exact<int?>(10, "t") },
                new SmartAttribute { Id = 9, PreFailure = false, Normalized = F.Exact<int?>(1, "t"), Threshold = F.Exact<int?>(2, "t") },
                new SmartAttribute { Id = 12, PreFailure = true, Normalized = F.Exact<int?>(0, "t"), Threshold = F.Exact<int?>(0, "t") }, // threshold 0 = always passing
            ],
        };
        report.StorageHealth.Devices.Add(d);
        HealthEngine.Evaluate(report, smartSampled: true);
        Assert.Equal("critical", d.Health.Status.Value);
        Assert.Equal(new[] { ("smart_critical", "attribute_failing"), ("smart_warning", "attribute_worn") },
            report.StorageHealth.Alerts.Select(a => (a.Type, a.Reason)));
        Assert.Equal("smart_critical:disk-1:attribute_5", report.StorageHealth.Alerts[0].Id);
    }

    [Fact]
    public void Nothing_to_judge_by()
    {
        var report = new StorageHealthReport();
        var d = new StorageHealthDevice { Id = "disk-1" };
        report.StorageHealth.Devices.Add(d);
        HealthEngine.Evaluate(report, smartSampled: true);
        Assert.Equal("no_health_data", d.Health.Status.Reason);
        Assert.Empty(report.StorageHealth.Alerts);
    }

    [Fact]
    public void Crc_errors_point_at_the_cable()
    {
        var report = new StorageHealthReport();
        var d = new StorageHealthDevice { Id = "disk-1" };
        d.Smart.Interface = F.Exact<string?>("ata_smart", "test");
        d.Smart.CrcErrors = F.Exact<long?>(12, "test");
        report.StorageHealth.Devices.Add(d);
        HealthEngine.Evaluate(report, smartSampled: true);
        Assert.Equal("good", d.Health.Status.Value);
        Assert.Equal(("interface_errors", "info"), (report.StorageHealth.Alerts[0].Type, report.StorageHealth.Alerts[0].Severity));
    }

    [Fact]
    public void Predict_failure_and_unhealthy_windows_status_are_critical()
    {
        var report = new StorageHealthReport();
        var a = new StorageHealthDevice { Id = "a" };
        a.Health.PredictFailure = F.Exact<bool?>(true, "test");
        var b = new StorageHealthDevice { Id = "b" };
        b.Health.OsStatus = F.Exact<string?>("unhealthy", "test");
        report.StorageHealth.Devices.AddRange([a, b]);
        HealthEngine.Evaluate(report, smartSampled: true);
        Assert.Equal(("critical", "critical"), (a.Health.Status.Value, b.Health.Status.Value));
        Assert.Equal(new[] { "os_unhealthy", "smart_predict_failure" }, report.StorageHealth.Alerts.Select(x => x.Reason).Order());
    }

    // ---------------------------------------------------------------- battery

    private static BatteryData Bat(long? design = 63855, long? full = 57759, long? cycles = 0, bool relative = false, long? remaining = 53696,
        long? rate = 3900, bool? charging = true) =>
        new(@"\\?\acpi#pnp0c0a#1#{72631e54}", "Smart-BAT", "WLS", "li_ion", design, full, cycles, relative, remaining, rate, 13356, true, charging, false);

    private sealed class FakeBatteries(params BatteryData[] batteries) : IBatterySource
    {
        public Exception? Fail { get; init; }
        public IReadOnlyList<BatteryData> Batteries() => Fail is null ? batteries : throw Fail;
    }

    [Fact]
    public void Battery_of_this_laptop()
    {
        var r = new BatteryHealthMonitor(new FakeBatteries(Bat())).Sample();
        var b = Assert.Single(r.BatteryHealth.Batteries);
        Assert.Matches("^battery-[0-9a-f]{12}$", b.Id);
        Assert.Equal((63855L, 57759L), (b.DesignCapacityMwh.Value!.Value, b.FullChargeCapacityMwh.Value!.Value));
        Assert.Equal((90.5, 9.5), (b.CapacityPercent.Value!.Value, b.WearPercent.Value!.Value));
        Assert.Equal(Confidence.Detected, b.CapacityPercent.Confidence);
        Assert.Equal(F.Reasons.NotReported, b.CycleCount.Reason);                 // 0 = no cycle counter
        Assert.Equal((93.0, "charging", 3900L), (b.ChargePercent.Value!.Value, b.PowerState.Value, b.RateMw.Value!.Value));
        Assert.Equal("healthy", b.Health.Status.Value);
        Assert.Empty(r.BatteryHealth.Alerts);
        Assert.Empty(r.Limitations);
    }

    [Theory]
    [InlineData(63855L, "healthy", null)]
    [InlineData(57000L, "good", null)]      // 89.3%
    [InlineData(50000L, "warning", "warning")]
    [InlineData(30000L, "critical", "critical")]
    [InlineData(66000L, "healthy", null)]   // new battery: above design
    public void Battery_wear_levels(long full, string status, string? severity)
    {
        var r = new BatteryHealthMonitor(new FakeBatteries(Bat(full: full))).Sample();
        Assert.Equal(status, r.BatteryHealth.Batteries[0].Health.Status.Value);
        Assert.Equal(severity, r.BatteryHealth.Alerts.SingleOrDefault()?.Severity);
        Assert.True(r.BatteryHealth.Batteries[0].WearPercent.Value >= 0);
    }

    [Fact]
    public void Battery_in_relative_units_and_without_design_capacity()
    {
        var b = BatteryHealthMonitor.Map(Bat(design: 100, full: 70, relative: true, remaining: 35));
        Assert.Equal("relative_capacity_units", b.DesignCapacityMwh.Reason);
        Assert.Equal("relative_capacity_units", b.RateMw.Reason);
        Assert.Equal(70.0, b.CapacityPercent.Value);  // the ratio still holds
        Assert.Equal(50.0, b.ChargePercent.Value);

        var r = new BatteryHealthMonitor(new FakeBatteries(Bat(design: null))).Sample();
        Assert.Equal("design_capacity_not_reported", r.BatteryHealth.Batteries[0].CapacityPercent.Reason);
        Assert.Equal("no_health_data", r.BatteryHealth.Batteries[0].Health.Status.Reason);
        Assert.Empty(r.BatteryHealth.Alerts);
    }

    [Fact]
    public void Desktop_without_battery_and_failing_source()
    {
        var r = new BatteryHealthMonitor(new FakeBatteries()).Sample();
        Assert.Empty(r.BatteryHealth.Batteries);
        Assert.Contains(r.Limitations, l => l.Code == "no_battery");

        r = new BatteryHealthMonitor(new FakeBatteries { Fail = new InvalidOperationException("boom") }).Sample();
        Assert.Equal("failed", r.Diagnostics.Collectors[0].Status);
        Assert.Empty(r.Limitations); // unknown, not "no battery"
    }

    [Fact]
    public void Battery_json_has_units_and_no_serial()
    {
        var json = ReportJson.Serialize(new BatteryHealthMonitor(new FakeBatteries(Bat())).Sample());
        var b = JsonNode.Parse(json)!["battery_health"]!["batteries"]![0]!;
        Assert.Equal(63855, (long?)b["design_capacity_mwh"]!["value"]);
        Assert.Equal("privacy", (string?)b["serial"]!["reason"]);
        Assert.Equal("battery_health", (string?)JsonNode.Parse(json)!["kind"]);
        Assert.Equal(json, ReportJson.Serialize(ReportJson.DeserializeBatteryHealth(json)!));
    }

    // ---------------------------------------------------------------- notifications

    private static HealthAlert A(string type, string severity, string id = "x") => new() { Id = $"{type}:{id}", Type = type, Severity = severity };

    [Fact]
    public void Notifier_announces_serious_alerts_once()
    {
        var n = new AlertNotifier();
        var alerts = new[]
        {
            A("low_disk_space", "warning"), A("high_temperature", "warning"), A("battery_wear", "warning"), A("interface_errors", "info"),
            A("smart_warning", "warning"), A("critical_disk_space", "critical"),
        };
        Assert.Equal(new[] { "critical_disk_space", "smart_warning" }, n.Next(alerts).Select(a => a.Type));
        Assert.Empty(n.Next(alerts));

        // Escalation is announced again; the same level is not.
        Assert.Equal("emergency", Assert.Single(n.Next([A("critical_disk_space", "emergency")])).Severity);
        Assert.Empty(n.Next([A("critical_disk_space", "critical")]));
        Assert.Single(n.Next([A("high_temperature", "critical")]));
    }
}
