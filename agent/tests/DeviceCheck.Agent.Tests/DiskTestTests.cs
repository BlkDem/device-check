using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using DeviceCheck.Agent.Benchmarks.Disk;
using DeviceCheck.Agent.Core.Collection;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.LocalApi;
using DeviceCheck.Agent.Tests.Fixtures;
using DeviceCheck.Agent.UI;

namespace DeviceCheck.Agent.Tests;

public sealed class DiskTestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-disk-test-" + Guid.NewGuid().ToString("N"));

    public DiskTestTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private DiskTestOptions Small(string mode, long total = 24L << 20) => new()
    {
        Mode = mode, Folder = _dir, FileBytes = 16L << 20, TotalBytes = total, ChunkFileBytes = 8L << 20,
        MeasureTime = TimeSpan.FromMilliseconds(150), WarmupTime = TimeSpan.FromMilliseconds(30), PauseTime = TimeSpan.FromMilliseconds(5),
        SampleInterval = TimeSpan.FromMilliseconds(50),
        Target = new DiskTestTarget { Volume = "T:", TotalBytes = 1000L << 30, FreeBytes = 500L << 30, MediaType = "ssd" },
        Link = PcieLinkInfo.Of(4, 4, 4, 4),
    };

    private bool LeftoverFiles() => Directory.EnumerateFiles(_dir, DiskTest.FilePrefix + "*").Any();

    [Fact]
    public void Pattern_blocks_differ_and_verify()
    {
        using var p = new DataPattern(7);
        var a = new byte[DataPattern.Block];
        var b = new byte[DataPattern.Block];
        p.Fill(10, a);
        p.Fill(14, b); // same pool slice (10 % 4 == 14 % 4), different key
        Assert.False(a.AsSpan().SequenceEqual(b));
        Assert.True(p.Verify(10, a));
        Assert.False(p.Verify(11, a));
        a[123_457] ^= 1;
        Assert.False(p.Verify(10, a));
    }

    private static List<DiskSample> Series(params double[] mbps)
    {
        long bytes = 0;
        return mbps.Select((m, i) => new DiskSample(i * 500, DiskTestPhases.Write, bytes += (long)(m * 1e6 / 2), m, null)).ToList();
    }

    [Fact]
    public void Cache_end_is_found_even_after_a_few_fast_samples()
    {
        // 2.5 s at ~1.5 GB/s, then ~70 MB/s for 15 s (an almost full QLC drive).
        var s = Series([900, 1500, 1520, 1480, 1500, .. Enumerable.Repeat(70.0, 30)]);
        var c = DiskTest.EstimateCache(s);
        Assert.True(c.Exhausted);
        Assert.Equal(s[4].Bytes, c.CacheBytes);
        Assert.InRange(c.BeforeMbps!.Value, 1400, 1600);
        Assert.Equal(70, c.AfterMbps);
    }

    [Fact]
    public void Steady_speed_is_not_a_cache_end()
    {
        var steady = DiskTest.EstimateCache(Series(Enumerable.Range(0, 40).Select(i => 2000.0 + (i % 3 - 1) * 90).ToArray()));
        Assert.False(steady.Exhausted);
        Assert.Null(steady.CacheBytes);
        Assert.InRange(steady.BeforeMbps!.Value, 1900, 2100);
        Assert.False(DiskTest.EstimateCache(Series(1000, 50)).Exhausted); // too short to tell
        // A dip shorter than 3 s is not the end of the cache.
        Assert.False(DiskTest.EstimateCache(Series([1500, 1500, 1500, 1500, 300, 300, 300, .. Enumerable.Repeat(1500.0, 20)])).Exhausted);
    }

    [Fact]
    public void Pcie_link_bandwidth_and_downgrade()
    {
        var l = PcieLinkInfo.Of(4, 4, 4, 4);
        Assert.Equal(7877, l.CurrentMbps);
        Assert.False(l.Downgraded);
        Assert.True(PcieLinkInfo.Of(3, 4, 4, 4).Downgraded);
        Assert.True(PcieLinkInfo.Of(4, 2, 4, 4).Downgraded);
        Assert.Equal(3938, PcieLinkInfo.Of(3, 4, null, null).CurrentMbps);
        Assert.Null(PcieLinkInfo.Of(null, 4, null, null).CurrentMbps);
    }

    [Fact]
    public async Task Speed_test_measures_eight_results_and_leaves_no_files()
    {
        var r = await new DiskTest(Small(DiskTestModes.Speed)).RunAsync();
        Assert.Equal(DiskTestStates.Done, r.State);
        Assert.Null(r.Error);
        Assert.Equal(8, r.Results.Count);
        Assert.Equal(new[] { "read", "read", "read", "read", "write", "write", "write", "write" }, r.Results.Select(x => x.Op));
        Assert.All(r.Results, x => { Assert.True(x.Mbps > 0); Assert.True(x.Iops > 0); Assert.True(x.LatencyUs > 0); });
        Assert.Equal(1, r.Progress);
        Assert.NotEmpty(r.Timeline);
        Assert.NotNull(r.Summary.SeqReadPercentOfLink);
        Assert.False(LeftoverFiles());
        var json = ReportJson.Serialize(r);
        Assert.Contains("\"latency_us\"", json);
        Assert.Equal(8, ReportJson.DeserializeDiskTest(json)!.Results.Count);
    }

    [Fact]
    public async Task Sustained_write_is_read_back_and_verified()
    {
        var r = await new DiskTest(Small(DiskTestModes.Sustained)).RunAsync();
        Assert.Equal(DiskTestStates.Done, r.State);
        Assert.Equal(24L << 20, r.WrittenBytes);
        Assert.Equal(24L << 20, r.VerifiedBytes);
        Assert.Equal(0, r.VerifyErrors);
        Assert.NotNull(r.Cache);
        Assert.NotNull(r.Summary.AvgWriteMbps);
        Assert.False(LeftoverFiles());
    }

    [Fact]
    public async Task Stop_ends_the_test_and_removes_the_files()
    {
        var test = new DiskTest(Small(DiskTestModes.Sustained, total: 8L << 30));
        var run = test.RunAsync();
        await Task.Delay(300);
        test.Stop(DiskTestStopReasons.User);
        var r = await run.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(DiskTestStates.Stopped, r.State);
        Assert.Equal(DiskTestStopReasons.User, r.StopReason);
        Assert.True(r.WrittenBytes < 8L << 30);
        Assert.False(LeftoverFiles());
    }

    [Fact]
    public void Almost_full_ssd_is_flagged()
    {
        var o = Small(DiskTestModes.Speed);
        var full = new DiskTest(new DiskTestOptions { Folder = _dir, Target = new DiskTestTarget { TotalBytes = 1000, FreeBytes = 58, MediaType = "ssd" } });
        Assert.Contains(full.Snapshot().Limitations, l => l.Code == "ssd_low_free_space");
        Assert.DoesNotContain(new DiskTest(o).Snapshot().Limitations, l => l.Code == "ssd_low_free_space");
    }

    [Fact]
    public void Leftovers_from_a_crash_are_removed()
    {
        Directory.CreateDirectory(DiskTestFolders.TempFolder);
        var stale = Path.Combine(DiskTestFolders.TempFolder, $"{DiskTest.FilePrefix}{Guid.NewGuid():N}.tmp");
        File.WriteAllText(stale, "x");
        Assert.True(DiskTestFolders.CleanLeftovers() >= 1);
        Assert.False(File.Exists(stale));
    }

    // ---------------------------------------------------------------- service

    private DiskTestService Service() => new(
        _ => Task.FromResult<Monitoring.Core.StorageHealthReport?>(null), _ => [0], _ => null, _ => 41.5, "0.9.0-test",
        tune: o => new DiskTestOptions
        {
            Mode = o.Mode, Folder = o.Folder, FileBytes = 16L << 20, TotalBytes = 16L << 20, ChunkFileBytes = 8L << 20, Target = o.Target, Link = o.Link,
            MeasureTime = TimeSpan.FromMilliseconds(100), WarmupTime = TimeSpan.FromMilliseconds(20), PauseTime = TimeSpan.Zero,
        });

    private static string TempLetter => Path.GetPathRoot(Path.GetTempPath())![..1];

    [Theory]
    [InlineData("C", "turbo", null, null, "bad_mode")]
    [InlineData("CC", "speed", null, null, "bad_volume")]
    [InlineData("", "speed", null, null, "bad_volume")]
    [InlineData("C", "speed", "10", null, "bad_size")]
    [InlineData("C", "speed", "abc", null, "bad_size")]
    [InlineData("C", "sustained", null, "5000", "bad_size")]
    public async Task Service_rejects_bad_parameters(string volume, string mode, string? size, string? total, string error)
    {
        using var svc = Service();
        Assert.Equal((null, error), await svc.StartAsync(volume, mode, size, total, CancellationToken.None));
        Assert.Null(svc.Status(0));
    }

    [Fact]
    public async Task Service_runs_one_test_with_the_drive_temperature()
    {
        using var svc = Service();
        var (json, error) = await svc.StartAsync(TempLetter, "speed", "64", null, CancellationToken.None);
        Assert.Null(error);
        Assert.Equal($"{TempLetter}:", (string?)JsonNode.Parse(json!)!["target"]!["volume"]);
        Assert.Equal((null, "already_running"), await svc.StartAsync(TempLetter, "speed", null, null, CancellationToken.None));
        var until = DateTime.UtcNow.AddSeconds(60);
        while (svc.IsRunning && DateTime.UtcNow < until) await Task.Delay(50);
        var final = JsonNode.Parse(svc.Status(0)!)!;
        Assert.Equal("done", (string?)final["state"]);
        Assert.Equal(8, final["results"]!.AsArray().Count);
        Assert.Contains(final["timeline"]!.AsArray(), s => (double?)s!["temperature_c"] == 41.5);
    }
}

/// <summary>/api/disk/test behind the local API (fake endpoint: status codes, parameters, Allow).</summary>
public sealed class DiskApiTests : IAsyncLifetime
{
    private LocalApiServer _api = null!;
    private HttpClient _http = null!;
    private readonly FakeDiskTest _test = new();

    public async Task InitializeAsync()
    {
        var scans = new ScanService(() => Machines.AmdLaptop(), new ScanOptions { AgentVersion = "0.9.0-test" });
        _api = await LocalApiServer.StartAsync(scans, new LocalApiOptions { PreferredPort = 0, AgentVersion = "0.9.0-test", DiskTest = _test });
        _http = new HttpClient { BaseAddress = new Uri(_api.BaseUrl) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _api.DisposeAsync();
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string path, bool auth = true)
    {
        var r = new HttpRequestMessage(m, path);
        if (auth) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _api.Token);
        return _http.SendAsync(r);
    }

    [Fact]
    public async Task Disk_test_endpoints()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, "/api/disk/test?volume=C", auth: false)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/api/disk/test")).StatusCode);
        var status = JsonNode.Parse(await (await Send(HttpMethod.Get, "/api/status", auth: false)).Content.ReadAsStringAsync())!;
        Assert.Contains("disk_test", status["features"]!.AsArray().Select(x => (string?)x));

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/disk/test?volume=D&mode=sustained&total_gb=50")).StatusCode);
        Assert.Equal("D|sustained||50", $"{_test.Last.Item1}|{_test.Last.Item2}|{_test.Last.Item3}|{_test.Last.Item4}");
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/api/disk/test?volume=D")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/disk/test?volume=DD")).StatusCode);
        _test.Next = "not_enough_space";
        var full = await Send(HttpMethod.Post, "/api/disk/test?volume=E");
        Assert.Equal((HttpStatusCode)422, full.StatusCode);
        Assert.Contains("not_enough_space", await full.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/disk/test?since=3")).StatusCode);
        Assert.Equal(3, _test.Since);
        Assert.Contains("stopped", await (await Send(HttpMethod.Post, "/api/disk/test/stop")).Content.ReadAsStringAsync());
        var wrong = await Send(HttpMethod.Get, "/api/disk/test/stop");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrong.StatusCode);
        Assert.Equal("POST", wrong.Content.Headers.Allow.Single());
    }

    private sealed class FakeDiskTest : IDiskTestEndpoint
    {
        private string _state = "none";
        public (string?, string?, string?, string?) Last;
        public string? Next;
        public int Since = -1;

        public Task<(string? Json, string? Error)> StartAsync(string? volume, string? mode, string? sizeMb, string? totalGb, CancellationToken ct)
        {
            if (volume is { Length: > 1 }) return Task.FromResult<(string?, string?)>((null, "bad_volume"));
            if (Next is { } e) return Task.FromResult<(string?, string?)>((null, e));
            if (_state == "running") return Task.FromResult<(string?, string?)>((null, "already_running"));
            Last = (volume, mode, sizeMb, totalGb);
            _state = "running";
            return Task.FromResult<(string?, string?)>(("""{"state":"running"}""", null));
        }

        public string? Status(int since)
        {
            Since = since;
            return _state == "none" ? null : $$"""{"state":"{{_state}}"}""";
        }

        public string? Stop()
        {
            _state = "stopped";
            return """{"state":"stopped"}""";
        }
    }
}
