using System.IO.Compression;
using System.Runtime.InteropServices;
using DeviceCheck.Agent.Benchmarks.Cpu;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Monitoring.Sensors;
using DeviceCheck.Agent.UI;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.Tests;

public sealed class CpuTestTests
{
    private static CpuTestOptions Small(string mode = CpuTestModes.Benchmark, string load = CpuTestLoads.Render, TimeSpan? duration = null) => new()
    {
        Mode = mode, Load = load, Duration = duration, Threads = 4,
        Width = 160, Height = 90, TileSize = 40, // 4 × 3 tiles, the last row partial
        MultiThreadTime = TimeSpan.FromMilliseconds(300), SingleThreadTime = TimeSpan.FromMilliseconds(200),
        SingleThreadTileStride = 2, MinCycleCoreTime = TimeSpan.FromMilliseconds(150), CycleCoreTime = TimeSpan.FromMilliseconds(150),
    };

    [Fact]
    public void Scene_tiles_cover_the_frame()
    {
        var s = new CpuScene(160, 90, 40);
        Assert.Equal(12, s.TileCount);
        Assert.Equal((120, 80, 40, 10), s.TileRect(11));
        Assert.Equal(160L * 90 * CpuScene.SamplesPerPixel, Enumerable.Range(0, s.TileCount).Sum(s.TileSamples));
    }

    [Fact]
    public void Same_tile_renders_to_the_same_bits()
    {
        var s = new CpuScene(160, 90, 40);
        var frame = new byte[160 * 90 * 3];
        ulong a = s.RenderTile(5, frame), b = s.RenderTile(5, null), c = s.RenderTile(6, null);
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.Contains(frame, x => x != 0); // painted
        // On another thread (another core, most likely): still identical.
        ulong d = 0;
        var t = new Thread(() => d = s.RenderTile(5, null));
        t.Start();
        t.Join();
        Assert.Equal(a, d);
    }

    [Fact]
    public void Heat_unit_is_deterministic_and_sensitive()
    {
        Assert.Equal(HeatKernel.Unit(3, 20_000), HeatKernel.Unit(3, 20_000));
        Assert.NotEqual(HeatKernel.Unit(3, 20_000), HeatKernel.Unit(4, 20_000));
        // One more iteration changes the result: the orbit does not settle into a fixed point.
        Assert.NotEqual(HeatKernel.Unit(3, 20_000), HeatKernel.Unit(3, 20_001));
        Assert.NotEmpty(HeatKernel.InstructionSet);
    }

    [Fact]
    public void Disagreement_is_settled_by_a_third_run()
    {
        var errors = new List<(int Item, int Worker)>();
        ulong[] first = [1, 2, 3, 4], second = [1, 9, 3, 8];
        // item 1: the third run agrees with the first → worker of the second run (2 % 4 + 1 = 2) is wrong
        // item 3: the third run agrees with nobody → no reference, both workers counted
        var r = CpuTest.Resolve(4, 4, first, second, i => i == 1 ? 2UL : 77UL, (i, w) => errors.Add((i, w)));
        Assert.Equal([1UL, 2UL, 3UL, null], r);
        Assert.Equal([(1, 2), (3, 3), (3, 0)], errors);
    }

    [Fact]
    public async Task Benchmark_scores_with_no_errors()
    {
        var test = new CpuTest(Small(), new SimpleTopology(4));
        var r = await test.RunAsync();
        Assert.Equal(CpuTestStates.Done, r.State);
        Assert.Equal(CpuTestPhases.Done, r.Phase);
        Assert.Equal(0, r.Errors);
        Assert.Equal(1, r.Progress);
        Assert.Null(r.StopReason);
        Assert.True(r.Benchmark!.MultiThreadScore > 0);
        Assert.True(r.Benchmark.SingleThreadScore > 0);
        Assert.True(r.Benchmark.Scaling > 0);
        Assert.Equal(12, r.Image.TilesDone);
        Assert.Equal(4, r.Workers.Count);
        Assert.Empty(r.Image.Active);
        Assert.Contains(r.Limitations, l => l.Code == "cpu_background_load");
        var json = ReportJson.Serialize(r);
        Assert.Contains("\"multi_thread_score\"", json);
        Assert.Equal(r.Id, ReportJson.DeserializeCpuTest(json)!.Id);
    }

    [Theory]
    [InlineData(CpuTestLoads.Render)]
    [InlineData(CpuTestLoads.Heat)]
    [InlineData(CpuTestLoads.Cycle)]
    public async Task Stress_runs_for_its_duration(string load)
    {
        var test = new CpuTest(Small(CpuTestModes.Stress, load, TimeSpan.FromSeconds(1)), new SimpleTopology(4));
        var r = await test.RunAsync();
        Assert.Equal(CpuTestStates.Done, r.State);
        Assert.Equal(0, r.Errors);
        Assert.Equal(load, r.Load);
        Assert.Equal(1, r.DurationS);
        Assert.True(r.Stress!.Units > 0);
        Assert.InRange(r.ElapsedMs, 900, 30_000);
        if (load == CpuTestLoads.Cycle)
        {
            Assert.Equal(2, r.Stress.Cores); // SimpleTopology: two threads per core
            Assert.Null(r.Stress.ActiveCore);
            Assert.True(r.Stress.CoreRound >= 1);
        }
    }

    [Fact]
    public async Task Stress_without_duration_stops_on_request()
    {
        var test = new CpuTest(Small(CpuTestModes.Stress, CpuTestLoads.Heat), new SimpleTopology(2));
        var run = test.RunAsync();
        await Task.Delay(400);
        Assert.True(test.IsRunning);
        Assert.Null(test.Snapshot().Progress); // no time limit
        test.Stop(CpuTestStopReasons.User);
        var r = await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(CpuTestStates.Stopped, r.State);
        Assert.Equal(CpuTestStopReasons.User, r.StopReason);
        test.Stop(CpuTestStopReasons.NoViewer); // after the end: ignored
        Assert.Equal(CpuTestStopReasons.User, test.Snapshot().StopReason);
    }

    [Fact]
    public void Timeline_is_returned_from_an_index()
    {
        var test = new CpuTest(Small(), new SimpleTopology(1));
        for (int i = 0; i < 5; i++) test.AddSample(new CpuTestSample(i * 1000, 3000 + i, 3100, 100, 60 + i, 25));
        var r = test.Snapshot(3);
        Assert.Equal(3, r.TimelineFrom);
        Assert.Equal(5, r.TimelineTotal);
        Assert.Equal([3003, 3004], r.Timeline.Select(x => x.ClockMhz!.Value));
        Assert.Equal(64, r.Summary.MaxTemperatureC);
        Assert.Equal(3002, r.Summary.AvgClockMhz);
        Assert.Null(r.Summary.ClockDropPercent); // too short
    }

    [Fact]
    public void Clock_drop_compares_first_and_last_minute()
    {
        // 4 minutes at 1 Hz: 4000 MHz at first, 3000 MHz at the end.
        var s = Enumerable.Range(0, 240).Select(i => new CpuTestSample(i * 1000L, i < 120 ? 4000 : 3000, 4200, 100, null, null)).ToList();
        var sum = CpuTest.Summarize(s);
        Assert.Equal(25, sum.ClockDropPercent);
        Assert.Equal(3000, sum.MinClockMhz);
        Assert.Equal(4200, sum.MaxClockMhz);
        Assert.Null(sum.MaxTemperatureC);
    }

    [Fact]
    public void Png_has_the_picture()
    {
        var rgb = Enumerable.Range(0, 4 * 3 * 3).Select(i => (byte)(i * 7)).ToArray();
        var png = PngWriter.Encode(4, 3, rgb);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png[..4]);
        int idat = IndexOf(png, "IDAT"u8.ToArray());
        int len = (png[idat - 4] << 24) | (png[idat - 3] << 16) | (png[idat - 2] << 8) | png[idat - 1];
        using var z = new ZLibStream(new MemoryStream(png, idat + 4, len), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var rows = raw.ToArray();
        Assert.Equal((4 * 3 + 1) * 3, rows.Length);
        // Undo the Sub filter of row 1 and compare.
        var row = rows.AsSpan(13, 13);
        Assert.Equal(1, row[0]);
        for (int i = 1; i < 13; i++) row[i] = (byte)(row[i] + (i > 3 ? row[i - 3] : 0));
        Assert.Equal(rgb.AsSpan(12, 12).ToArray(), row[1..].ToArray());
        Assert.True(IndexOf(png, "IEND"u8.ToArray()) > 0);
    }

    private static int IndexOf(byte[] a, byte[] b)
    {
        for (int i = 0; i + b.Length <= a.Length; i++)
            if (a.AsSpan(i, b.Length).SequenceEqual(b)) return i;
        return -1;
    }

    // ---------------------------------------------------------------- service

    private static CpuTestService Service(TimeSpan? viewerTimeout = null) =>
        new(o => new CpuTest(Small(o.Mode, o.Load, o.Duration), new SimpleTopology(2)), null, "0.8.0-test", () => "Test CPU", viewerTimeout);

    [Theory]
    [InlineData("turbo", null, null, "bad_mode")]
    [InlineData("stress", "warp", null, "bad_load")]
    [InlineData("stress", "heat", "5", "bad_duration")]
    [InlineData("stress", "heat", "abc", "bad_duration")]
    [InlineData("stress", "heat", "999999", "bad_duration")]
    public void Service_rejects_bad_parameters(string mode, string? load, string? seconds, string error)
    {
        using var svc = Service();
        Assert.Equal((null, error), svc.Start(mode, load, seconds));
        Assert.Null(svc.Status(0));
    }

    [Fact]
    public async Task Service_runs_one_test_at_a_time()
    {
        using var svc = Service();
        var (json, error) = svc.Start("stress", "heat", null);
        Assert.Null(error);
        Assert.Equal("running", (string?)System.Text.Json.Nodes.JsonNode.Parse(json!)!["state"]);
        Assert.Equal((null, "already_running"), svc.Start("benchmark", null, null));
        Assert.NotNull(svc.Png());
        var stopped = svc.Stop();
        Assert.NotNull(stopped);
        await WaitUntil(() => !svc.IsRunning);
        var final = System.Text.Json.Nodes.JsonNode.Parse(svc.Status(0)!)!;
        Assert.Equal("stopped", (string?)final["state"]);
        Assert.Equal("user", (string?)final["stop_reason"]);
        // A new test may start now.
        Assert.Null(svc.Start("benchmark", null, null).Error);
        await WaitUntil(() => !svc.IsRunning);
    }

    [Fact]
    public async Task Service_stops_a_test_nobody_watches()
    {
        using var svc = Service(viewerTimeout: TimeSpan.FromMilliseconds(500));
        Assert.Null(svc.Start("stress", "render", null).Error);
        await WaitUntil(() => !svc.IsRunning, TimeSpan.FromSeconds(20));
        var final = System.Text.Json.Nodes.JsonNode.Parse(svc.Status(0)!)!;
        Assert.Equal("no_viewer", (string?)final["stop_reason"]);
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(50);
        }
    }
}

public sealed class SensorTests
{
    [Fact]
    public void Cpu_counters_map_to_load_and_effective_clock()
    {
        var cpu = new CpuSample(57.3, 80, [new CpuThreadSample(0, 0, 0, 101, 120, 3800), new CpuThreadSample(1, 0, 1, 14.26, 50, 3800)]);
        var s = SensorHub.Build(cpu, [], null, "requires_admin", DateTimeOffset.UnixEpoch);
        Assert.Equal(57.3, s.Cpu.LoadPercent.Value);
        Assert.Equal(3040, s.Cpu.ClockMhz.Value); // 80 % of 3800
        Assert.Equal(4560, s.Cpu.MaxClockMhz.Value);
        Assert.Equal(3800, s.Cpu.BaseClockMhz.Value);
        Assert.Equal([100, 14.3], s.Cpu.Threads.Select(t => t.LoadPercent)); // capped, rounded
        Assert.Equal([4560, 1900], s.Cpu.Threads.Select(t => t.ClockMhz));
        Assert.Equal("requires_admin", s.Cpu.TemperatureC.Reason);
        Assert.Equal("requires_admin", s.Cpu.PackagePowerW.Reason);
    }

    [Fact]
    public void Cpu_power_reading_when_the_helper_runs()
    {
        var s = SensorHub.Build(null, [], new CpuPowerSample(DateTimeOffset.UnixEpoch, 71.26, 34.04, "PawnIO AMDFamily17"), "x", DateTimeOffset.UnixEpoch);
        Assert.Equal(71.3, s.Cpu.TemperatureC.Value);
        Assert.Equal(34, s.Cpu.PackagePowerW.Value);
        Assert.Equal("not_exposed", s.Cpu.LoadPercent.Reason);
    }

    [Fact]
    public void Gpu_zeros_mean_not_reported()
    {
        var g = new GpuSample(0x24C4D0EFUL, "AMD Radeon 780M Graphics", 0x1002, 97.6, 0, null, 2700, 2700, 2800, 2800, 0, 0, null, 512L << 20, 3L << 30);
        var s = SensorHub.Build(null, [g], null, "requires_admin", DateTimeOffset.UnixEpoch).Gpus.Single();
        Assert.Equal("gpu:0000000024C4D0EF", s.Id);
        Assert.Equal("0x1002", s.VendorId.Value);
        Assert.Equal(97.6, s.LoadPercent.Value);
        Assert.Equal("not_reported", s.TemperatureC.Reason);
        Assert.Equal("not_reported", s.VoltageMv.Reason);
        Assert.Equal("not_reported", s.PowerPercent.Reason);
        Assert.Equal("not_reported", s.FanRpm.Reason);
        Assert.Equal(2700, s.CoreClockMhz.Value);
        Assert.Equal(512L << 20, s.DedicatedUsedBytes.Value);
    }

    [Fact]
    public void Processor_instances_are_parsed()
    {
        var (total, threads) = CpuSensorSource.Parse([("0,0", 10), ("0,1", 20), ("1,3", 30), ("0,_Total", 99), ("_Total", 15)]);
        Assert.Equal(15, total);
        Assert.Equal(3, threads.Count);
        Assert.Equal(30, threads[(1, 3)]);
    }

    [Fact]
    public void Gpu_load_is_the_busiest_engine_summed_over_processes()
    {
        var load = GpuSensorSource.EngineLoad([
            ("pid_100_luid_0x00000000_0x24C4D0EF_phys_0_eng_0_engtype_3D", 40),
            ("pid_200_luid_0x00000000_0x24C4D0EF_phys_0_eng_0_engtype_3D", 35),
            ("pid_200_luid_0x00000000_0x24C4D0EF_phys_0_eng_2_engtype_Copy", 90),
            ("pid_300_luid_0x00000001_0x00000002_phys_0_eng_0_engtype_3D", 70),
            ("pid_300_luid_0x00000001_0x00000002_phys_0_eng_0_engtype_3D", 60),
            ("garbage", 5),
        ]);
        Assert.Equal(90, load[0x24C4D0EFUL]);
        Assert.Equal(100, load[0x0000000100000002UL]); // capped
        var mem = GpuSensorSource.MemoryUse([("luid_0x00000000_0x24C4D0EF_phys_0", 1024), ("luid_0x00000000_0x24C4D0EF_phys_1", 1024)]);
        Assert.Equal(2048, mem[0x24C4D0EFUL]);
    }

    [Fact]
    public void Wddm_perf_structs_have_the_kernel_layout()
    {
        // The kernel checks the size: a wrong layout returns STATUS_INVALID_PARAMETER and no data.
        Assert.Equal(64, Marshal.SizeOf<GpuSensorSource.AdapterPerfData>());
        Assert.Equal(40, Marshal.SizeOf<GpuSensorSource.AdapterPerfDataCaps>());
        Assert.Equal(56, Marshal.SizeOf<GpuSensorSource.NodePerfData>());
    }

    [Theory]
    [InlineData(60.0, false, 60.0)]
    [InlineData(109.0, true, 60.0)] // range select: −49 °C
    public void Tctl_is_decoded_like_k10temp(double raw, bool rangeSelect, double expected)
    {
        uint reg = ((uint)(raw * 8) << 21) | (rangeSelect ? 1u << 19 : 0);
        Assert.Equal(expected, AmdCpuSensors.DecodeTctl(reg));
        Assert.Equal(20, AmdCpuSensors.TctlOffset("AMD Ryzen 7 1800X Eight-Core Processor"));
        Assert.Equal(0, AmdCpuSensors.TctlOffset("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics"));
    }

    [Fact]
    public void Rapl_energy_counter_wraps()
    {
        double unit = Math.Pow(0.5, 16);
        Assert.Equal(10.0, AmdCpuSensors.PowerWatts(0, (uint)(10 / unit), unit, 1.0)!.Value, 3);
        Assert.Equal(10.0, AmdCpuSensors.PowerWatts(uint.MaxValue - 1000, (uint)(10 / unit) - 1001, unit, 1.0)!.Value, 3);
        Assert.Null(AmdCpuSensors.PowerWatts(0, 5, unit, 0));
    }

    [Fact]
    public void Sensor_hub_samples_on_demand_and_shares_close_requests()
    {
        int opened = 0, sampled = 0;
        using var hub = new SensorHub(() => { opened++; return new FakeCpu(() => sampled++); }, () => new FakeGpu(),
            options: new SensorHubOptions { MinInterval = TimeSpan.FromSeconds(30), Warmup = TimeSpan.Zero });
        var a = hub.Sample();
        var b = hub.Sample();
        Assert.Same(a, b);
        Assert.Equal(1, opened);
        Assert.Equal(2, sampled); // the first sample is taken twice (rates need an interval)
        Assert.Equal(4560, a.Cpu.MaxClockMhz.Value);
        Assert.Equal("AMD Radeon 780M Graphics", a.Gpus.Single().Name.Value);
        var json = ReportJson.Serialize(a);
        Assert.Contains("\"max_clock_mhz\"", json);
        Assert.Equal(4560, ReportJson.DeserializeSensors(json)!.Cpu.MaxClockMhz.Value);
    }

    private sealed class FakeCpu(Action onSample) : ICpuSensorSource
    {
        public CpuSample? Sample()
        {
            onSample();
            return new CpuSample(50, 100, [new CpuThreadSample(0, 0, 0, 100, 120, 3800)]);
        }
        public void Dispose() { }
    }

    private sealed class FakeGpu : IGpuSensorSource
    {
        public IReadOnlyList<GpuSample> Sample() =>
            [new GpuSample(1, "AMD Radeon 780M Graphics", 0x1002, 50, 61, null, 2600, 2700, 2800, 2800, 900, 40, null, null, null)];
        public void Dispose() { }
    }
}
