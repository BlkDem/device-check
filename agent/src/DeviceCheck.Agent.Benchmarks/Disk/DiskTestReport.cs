using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Benchmarks.Disk;

// DiskTestReport v1.0 — drive speed test (CrystalDiskMark-style) and sustained write with read-back verification.
// Speeds are decimal MB/s (10^6 bytes/s), as drive makers and CrystalDiskMark quote them.

public static class DiskTestSchema
{
    public const string Version = "1.0";
    public const string Kind = "disk_test";
}

public static class DiskTestModes
{
    /// <summary>SEQ1M Q8T1, SEQ1M Q1T1, RND4K Q32T1, RND4K Q1T1 — read and write, ~45 s.</summary>
    public const string Speed = "speed";
    /// <summary>One long sequential write (SLC cache, heat), then read back and verify every block.</summary>
    public const string Sustained = "sustained";
    public static readonly string[] All = [Speed, Sustained];
}

public static class DiskTestStates
{
    public const string Running = "running", Done = "done", Stopped = "stopped", Failed = "failed";
    public static readonly string[] All = [Running, Done, Stopped, Failed];
}

public static class DiskTestPhases
{
    /// <summary>Speed mode: the test file is written once, so every later test works on real data.</summary>
    public const string Prepare = "prepare";
    public const string Measure = "measure";
    public const string Write = "write";
    public const string Verify = "verify";
    public const string Done = "done";
    public static readonly string[] All = [Prepare, Measure, Write, Verify, Done];
}

public static class DiskTestStopReasons
{
    public const string User = "user", NoViewer = "no_viewer", AgentExit = "agent_exit", Error = "error";
    public static readonly string[] All = [User, NoViewer, AgentExit, Error];
}

/// <summary>One CrystalDiskMark-style measurement.</summary>
public sealed record DiskSpeedTest(string Id, int BlockBytes, int QueueDepth, bool Sequential);

public static class DiskSpeedTests
{
    public static readonly DiskSpeedTest[] All =
    [
        new("seq1m_q8t1", 1 << 20, 8, true),
        new("seq1m_q1t1", 1 << 20, 1, true),
        new("rnd4k_q32t1", 4096, 32, false),
        new("rnd4k_q1t1", 4096, 1, false),
    ];
    public static readonly string[] Ops = ["read", "write"];
}

public sealed class DiskTestReport
{
    public string SchemaVersion { get; init; } = DiskTestSchema.Version;
    public string Kind { get; init; } = DiskTestSchema.Kind;
    public string Id { get; set; } = "";
    public string Mode { get; set; } = DiskTestModes.Speed;
    public string State { get; set; } = DiskTestStates.Running;
    public string Phase { get; set; } = DiskTestPhases.Prepare;
    public string? StopReason { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public long ElapsedMs { get; set; }
    public double? Progress { get; set; }
    public string AgentVersion { get; set; } = "0.0.0";

    public DiskTestTarget Target { get; set; } = new();
    public PcieLinkInfo? Link { get; set; }
    /// <summary>Speed mode: size of the test file. Sustained mode: bytes to write.</summary>
    public long FileBytes { get; set; }
    /// <summary>Running measurement, "seq1m_q8t1:read"; null between tests.</summary>
    public string? Current { get; set; }
    public List<DiskSpeedResult> Results { get; set; } = [];

    // sustained mode
    public long WrittenBytes { get; set; }
    public long VerifiedBytes { get; set; }
    /// <summary>1 MiB blocks whose content read back differed from what was written.</summary>
    public long VerifyErrors { get; set; }
    public SlcCacheEstimate? Cache { get; set; }

    /// <summary>Throughput (and drive temperature) twice a second; GET ?since=N returns the samples from index N.</summary>
    public List<DiskSample> Timeline { get; set; } = [];
    public int TimelineFrom { get; set; }
    public int TimelineTotal { get; set; }
    public DiskTestSummary Summary { get; set; } = new();
    public List<Limitation> Limitations { get; set; } = [];
    public string? Error { get; set; }
}

public sealed class DiskTestTarget
{
    /// <summary>"C:".</summary>
    public string Volume { get; set; } = "";
    public string? Label { get; set; }
    public string? Filesystem { get; set; }
    /// <summary>fixed | removable.</summary>
    public string? DriveType { get; set; }
    public long? TotalBytes { get; set; }
    public long? FreeBytes { get; set; }
    public int? DiskNumber { get; set; }
    public string? Model { get; set; }
    /// <summary>nvme | sata | usb | sas | raid… (storage health report codes).</summary>
    public string? BusType { get; set; }
    /// <summary>ssd | hdd | unspecified.</summary>
    public string? MediaType { get; set; }
}

/// <summary>PCIe link of an NVMe drive's controller: generation 1–6 and lane count, now and at most.</summary>
public sealed class PcieLinkInfo
{
    public int? CurrentGen { get; set; }
    public int? CurrentWidth { get; set; }
    public int? MaxGen { get; set; }
    public int? MaxWidth { get; set; }
    /// <summary>Usable bandwidth of the current link (after line encoding), MB/s.</summary>
    public double? CurrentMbps { get; set; }
    public double? MaxMbps { get; set; }
    /// <summary>The link runs slower or narrower than the drive supports (slot, chipset lanes, BIOS setting).</summary>
    public bool Downgraded { get; set; }

    /// <summary>Usable MB/s per lane: 8b/10b for gen 1–2, 128b/130b from gen 3.</summary>
    public static double? LaneMbps(int? gen) => gen switch
    {
        1 => 250, 2 => 500, 3 => 984.6, 4 => 1969.2, 5 => 3938.5, 6 => 7563, _ => null,
    };

    public static PcieLinkInfo Of(int? currentGen, int? currentWidth, int? maxGen, int? maxWidth)
    {
        var l = new PcieLinkInfo { CurrentGen = currentGen, CurrentWidth = currentWidth, MaxGen = maxGen, MaxWidth = maxWidth };
        l.CurrentMbps = LaneMbps(currentGen) is double c && currentWidth is > 0 ? Math.Round(c * currentWidth.Value) : null;
        l.MaxMbps = LaneMbps(maxGen) is double m && maxWidth is > 0 ? Math.Round(m * maxWidth.Value) : null;
        l.Downgraded = (currentGen < maxGen) || (currentWidth < maxWidth);
        return l;
    }
}

public sealed class DiskSpeedResult
{
    public string Test { get; set; } = "";
    /// <summary>read | write.</summary>
    public string Op { get; set; } = "";
    public double Mbps { get; set; }
    public double Iops { get; set; }
    /// <summary>Average time per request (meaningful for queue depth 1).</summary>
    public double LatencyUs { get; set; }
    public long Bytes { get; set; }
    public long Ms { get; set; }
}

public sealed class SlcCacheEstimate
{
    /// <summary>The write speed fell well below its starting level during the run.</summary>
    public bool Exhausted { get; set; }
    /// <summary>Bytes written when it fell (the fast cache size), or null when it never did.</summary>
    public long? CacheBytes { get; set; }
    public double? BeforeMbps { get; set; }
    public double? AfterMbps { get; set; }
}

public sealed record DiskSample(long TMs, string Phase, long Bytes, double Mbps, double? TemperatureC);

public sealed class DiskTestSummary
{
    public double? MaxTemperatureC { get; set; }
    /// <summary>Sequential read (Q8) as a share of the PCIe link bandwidth.</summary>
    public double? SeqReadPercentOfLink { get; set; }
    public double? AvgWriteMbps { get; set; }
    public double? AvgReadMbps { get; set; }
}
