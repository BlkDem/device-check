using DeviceCheck.Agent.Benchmarks;
using DeviceCheck.Agent.Collectors;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Core.Normalization;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Tests.Fixtures;

namespace DeviceCheck.Agent.Tests;

public class MemoryProfileTests
{
    [Theory]
    [InlineData("CT32G56C46S5.M16D1", 5600, "CL46", "crucial")]
    [InlineData("CP2K16G56C46U5", 5600, "CL46", "crucial")]
    [InlineData("BL2K16G36C16U4B", 3600, "CL16", "crucial")]
    [InlineData("CMK32GX5M2B5600C36", 5600, "CL36", "corsair")]
    [InlineData("CMSX16GX4M1A2666C18", 2666, "CL18", "corsair")]
    [InlineData("F5-6000J3038F16GX2-TZ5N", 6000, "CL30-38", "gskill")]
    [InlineData("F4-3200C16D-16GVK", 3200, "CL16", "gskill")]
    [InlineData("KF556C40BBK2-32", 5600, "CL40", "kingston")]
    [InlineData("KF548S38IB-16", 4800, "CL38", "kingston")]
    [InlineData("HX432C16FB3/8", 3200, "CL16", "kingston")]
    [InlineData("KVR56S46BS8-16", 5600, "CL46", "kingston")]
    [InlineData("KVR26N19S8/8", 2666, "CL19", "kingston")]
    [InlineData("AX5U6000C3016G-DCLARBK", 6000, "CL30", "adata")]
    [InlineData("FF3D532G6000HC38ABK", 6000, "CL38", "teamgroup")]
    [InlineData("M425R2GA3BB0-CWMOD", 5600, "CL46-45-45", "samsung")]
    [InlineData("M471A1K43DB1-CWE", 3200, "CL22-22-22", "samsung")]
    [InlineData("HMA82GS6CJR8N-XN", 3200, "CL22-22-22", "skhynix")]
    [InlineData("MTA8ATF1G64HZ-3G2J1", 3200, null, "micron")]
    public void Part_numbers_with_a_known_scheme_are_decoded(string part, int speed, string? timings, string decoder)
    {
        var r = MemoryProfiles.DecodePartNumber(part);
        Assert.NotNull(r);
        Assert.Equal((speed, timings, decoder), (r!.SpeedMts, r.Timings, r.Decoder));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Unknown")]
    [InlineData("HMCG88AGBSA095N")]      // hynix DDR5: scheme not decoded
    [InlineData("M425R2GA3BB0-CZZOD")]   // Samsung, unknown speed code
    [InlineData("9905403-439.A00LF")]    // Kingston OEM
    [InlineData("CT8G4SFRA32A")]         // Crucial DDR4 JEDEC bin letter: not decoded
    public void Unknown_part_numbers_are_not_guessed(string? part) =>
        Assert.Null(MemoryProfiles.DecodePartNumber(part));

    private static Field<string?> Infer(params ProfileInput[] m) => MemoryProfiles.Infer(m, "test");

    [Fact]
    public void Jedec_voltage_and_speed_is_jedec()
    {
        var f = Infer(new ProfileInput("DDR5", 5600, 5600, 1100, 5600));
        Assert.Equal(("jedec", Confidence.Detected, "jedec_voltage_and_speed"), (f.Value, f.Confidence, f.Note));
    }

    [Fact]
    public void Xmp_kit_left_at_jedec_speed_is_flagged_as_below_rated()
    {
        var f = Infer(new ProfileInput("DDR5", 4800, 4800, 1100, 6000));
        Assert.Equal(("jedec", "jedec_below_rated"), (f.Value, f.Note));
    }

    [Theory]
    [InlineData("DDR4", 3200, 2133, 1350, "voltage_above_jedec")]
    [InlineData("DDR4", 3600, 3600, 1200, "speed_above_jedec")]   // firmware may keep reporting JEDEC voltage
    [InlineData("DDR5", 6000, 4800, 1100, "speed_above_rated")]
    [InlineData("DDR5", 6000, 6000, 1350, "voltage_above_jedec")]
    public void Above_jedec_limits_is_xmp_or_expo(string type, int configured, int rated, int mv, string note)
    {
        var f = Infer(new ProfileInput(type, configured, rated, mv, null));
        Assert.Equal(("xmp_expo", Confidence.Detected, note), (f.Value, f.Confidence, f.Note));
    }

    [Fact]
    public void Missing_voltage_leaves_the_profile_undetermined()
    {
        var f = Infer(new ProfileInput("DDR4", 3200, 3200, null, null));
        Assert.Equal((Confidence.Unavailable, "voltage_not_reported"), (f.Confidence, f.Reason));
        // ...unless the speed alone already proves it
        Assert.Equal("xmp_expo", Infer(new ProfileInput("DDR4", 3600, null, null, null)).Value);
    }

    [Fact]
    public void Lpddr_has_no_overclocking_profiles()
    {
        var f = Infer(new ProfileInput("LPDDR5", 6400, 6400, null, null));
        Assert.Equal(("jedec", "lpddr_no_oc_profiles"), (f.Value, f.Note));
    }

    [Fact]
    public void One_tuned_module_makes_the_whole_set_xmp()
    {
        var f = Infer(new ProfileInput("DDR4", 3200, 3200, 1200, null), new ProfileInput("DDR4", 3200, 3200, 1350, null));
        Assert.Equal("xmp_expo", f.Value);
        Assert.Equal(Confidence.Unavailable, Infer().Confidence);
    }

    [Fact]
    public void Theoretical_bandwidth_is_rate_times_bus_width()
    {
        Assert.Equal(89_600_000_000L, MemoryProfiles.TheoreticalBandwidth(5600, 128));
        Assert.Equal(25_600_000_000L, MemoryProfiles.TheoreticalBandwidth(3200, 64));
        Assert.Null(MemoryProfiles.TheoreticalBandwidth(5600, null));
    }

    [Fact]
    public async Task Collector_reports_profile_peak_timings_and_part_rating()
    {
        var r = await Machines.ScanAsync(Machines.AmdLaptop());
        var m = r.Memory;
        Assert.Equal("jedec", m.Profile.Value);
        Assert.Equal(89_600_000_000L, m.TheoreticalBandwidthBytesPerSec.Value);
        Assert.Equal(Confidence.Detected, m.TheoreticalBandwidthBytesPerSec.Confidence);

        // Current timings are never guessed: they need a driver.
        Assert.Equal(Confidence.Unavailable, m.Timings.CasLatency.Confidence);
        Assert.Equal(F.Reasons.DriverRequired, m.Timings.CasLatency.Reason);
        Assert.Equal(F.Reasons.DriverRequired, m.Timings.CommandRate.Reason);
        Assert.Contains(r.Limitations, l => l.Code == "timings_require_driver");

        var mod = m.Modules[0];
        Assert.Equal(5600, mod.PartSpeedMts.Value);
        Assert.Equal("CL46", mod.PartTimings.Value);
        Assert.Equal("decoded_from_part_number", mod.PartTimings.Note);
        Assert.Equal(F.Reasons.DriverRequired, mod.SpdProfiles.Reason);
    }

    [Fact]
    public async Task Undecodable_part_number_has_a_reason()
    {
        var report = new HardwareReport();
        var ctx = new Core.Collection.CollectorContext(report, new CollectorDiagnostics { Id = "memory" });
        await new MemoryCollector(new FakeWmi(), new FakeSmbios(SmbiosBuilder.Table(
            SmbiosBuilder.Type17("DIMM_A1", "BANK 0", 8 * 1024, part: "9905403-439.A00LF"))), new FakePlatform()).CollectAsync(ctx, CancellationToken.None);
        var mod = report.Memory.Modules[0];
        Assert.Equal("part_number_not_decoded", mod.PartSpeedMts.Reason);
        // DIMM_A1 → channel A, single channel 64 bit: DDR4-3200 × 8 bytes
        Assert.Equal(25_600_000_000L, report.Memory.TheoreticalBandwidthBytesPerSec.Value);
    }
}

public class MemoryBenchmarkTests
{
    private static MemoryBenchmark Small() => new(new MemoryBenchmarkOptions
    {
        AgentVersion = "0.0.0-test", Threads = 2, BufferBytes = 64L << 20, TestDuration = TimeSpan.FromMilliseconds(30),
        MinPasses = 1, MaxPasses = 3, LatencyBufferBytes = 16L << 20, LatencyPasses = 1,
    });

    [Fact]
    public async Task Measures_bandwidth_and_latency()
    {
        var hw = await Machines.ScanAsync(Machines.AmdLaptop());
        var progress = new List<string>();
        var r = await Small().RunAsync(hw.Memory, new SyncProgress(p => progress.Add(p.Test)));
        var b = r.MemoryBenchmark;

        foreach (var f in new[] { b.ReadBytesPerSec, b.WriteBytesPerSec, b.CopyBytesPerSec })
        {
            Assert.Equal(Confidence.Approximate, f.Confidence);
            Assert.True(f.Value > 100_000_000, $"implausible bandwidth {f.Value}");
        }
        Assert.Equal(Confidence.Approximate, b.LatencyNs.Confidence);
        Assert.InRange(b.LatencyNs.Value!.Value, 0.1, 10_000);
        Assert.Equal(2, b.Threads.Value);
        Assert.Equal(64L << 20, b.BufferBytes.Value);
        Assert.Equal(89_600_000_000L, b.TheoreticalBandwidthBytesPerSec.Value);
        Assert.True(b.ReadEfficiencyPercent.HasValue);
        Assert.Equal("DDR5", b.MemoryType.Value);
        Assert.Equal("jedec", b.Profile.Value);
        Assert.All(r.Diagnostics.Collectors, c => Assert.Equal("ok", c.Status));
        Assert.Equal(MemoryBenchmark.Tests, r.Diagnostics.Collectors.Select(c => c.Id));
        Assert.Equal(["write", "read", "copy", "latency", "done"], progress);

        var json = ReportJson.Serialize(r);
        Assert.Empty(ReportValidator.ValidateMemoryBenchmark(json));
        Assert.Equal("memory_benchmark", (string?)System.Text.Json.Nodes.JsonNode.Parse(json)!["kind"]);
        Assert.Equal(b.ReadBytesPerSec.Value, ReportJson.DeserializeMemoryBenchmark(json)!.MemoryBenchmark.ReadBytesPerSec.Value);
    }

    [Fact]
    public async Task Without_hardware_report_the_peak_is_not_collected()
    {
        var r = await Small().RunAsync(null);
        Assert.Equal(F.Reasons.NotCollected, r.MemoryBenchmark.TheoreticalBandwidthBytesPerSec.Reason);
        Assert.Equal(F.Reasons.NotCollected, r.MemoryBenchmark.ReadEfficiencyPercent.Reason);
        Assert.True(r.MemoryBenchmark.ReadBytesPerSec.HasValue);
    }

    [Fact]
    public async Task Cancellation_stops_the_run()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Small().RunAsync(null, null, cts.Token));
    }

    [Fact]
    public void Validator_rejects_a_foreign_document() =>
        Assert.NotEmpty(ReportValidator.ValidateMemoryBenchmark("""{"kind":"storage_health"}"""));

    private sealed class SyncProgress(Action<BenchmarkProgress> fn) : IProgress<BenchmarkProgress>
    {
        public void Report(BenchmarkProgress value) => fn(value);
    }
}
