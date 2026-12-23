using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Benchmarks.Cpu;

// CpuTestReport v1.0 — CPU benchmark / stress test: live state while it runs (GET /api/cpu/test) and the final result.
// Scores are points: rendered samples per second / 1000 (single thread and all threads), the same scene on every CPU.

public static class CpuTestSchema
{
    public const string Version = "1.0";
    public const string Kind = "cpu_test";
}

public static class CpuTestModes
{
    /// <summary>~30 s: all threads, then one thread; scores.</summary>
    public const string Benchmark = "benchmark";
    /// <summary>Sustained load until the time is up or the user stops it; checks every result.</summary>
    public const string Stress = "stress";
    public static readonly string[] All = [Benchmark, Stress];
}

public static class CpuTestLoads
{
    /// <summary>The benchmark scene on all threads: a realistic mix of maths, branches and caches.</summary>
    public const string Render = "render";
    /// <summary>Wide FMA chains on all threads (AVX-512 / AVX2): the most power and heat.</summary>
    public const string Heat = "heat";
    /// <summary>One core at a time with the render load at full boost clock: finds the core that fails (per-core tuning).</summary>
    public const string Cycle = "cycle";
    public static readonly string[] All = [Render, Heat, Cycle];
}

public static class CpuTestStates
{
    public const string Running = "running", Done = "done", Stopped = "stopped", Failed = "failed";
    public static readonly string[] All = [Running, Done, Stopped, Failed];
}

public static class CpuTestPhases
{
    public const string Reference = "reference", MultiThread = "multi_thread", SingleThread = "single_thread", Stress = "stress", Done = "done";
    public static readonly string[] All = [Reference, MultiThread, SingleThread, Stress, Done];
}

/// <summary>Why a test ended early: <c>stopped</c> by the user, <c>no_viewer</c> (the page stopped asking), <c>agent_exit</c>, <c>error</c>.</summary>
public static class CpuTestStopReasons
{
    public const string User = "user", NoViewer = "no_viewer", AgentExit = "agent_exit", Error = "error";
    public static readonly string[] All = [User, NoViewer, AgentExit, Error];
}

public sealed class CpuTestReport
{
    public string SchemaVersion { get; init; } = CpuTestSchema.Version;
    public string Kind { get; init; } = CpuTestSchema.Kind;
    public string Id { get; set; } = "";
    public string Mode { get; set; } = CpuTestModes.Benchmark;
    /// <summary>Stress load; null for the benchmark.</summary>
    public string? Load { get; set; }
    public string State { get; set; } = CpuTestStates.Running;
    public string Phase { get; set; } = CpuTestPhases.Reference;
    public string? StopReason { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public long ElapsedMs { get; set; }
    /// <summary>Requested stress duration in seconds; null = until stopped.</summary>
    public int? DurationS { get; set; }
    /// <summary>0..1; null for a stress test without a time limit.</summary>
    public double? Progress { get; set; }
    public int Threads { get; set; }
    /// <summary>Vector width of the heat load: AVX-512, AVX2+FMA, SSE2/NEON.</summary>
    public string InstructionSet { get; set; } = "";
    public string AgentVersion { get; set; } = "0.0.0";
    public string? CpuModel { get; set; }

    public CpuTestImage Image { get; set; } = new();
    public CpuBenchmarkResult? Benchmark { get; set; }
    public CpuStressState? Stress { get; set; }

    /// <summary>Results that differed from the reference (each one is a computation error).</summary>
    public long Errors { get; set; }
    public long? FirstErrorMs { get; set; }
    public List<CpuTestWorker> Workers { get; set; } = [];

    /// <summary>Sensor samples, about one per second; GET /api/cpu/test?since=N returns the ones from index N.</summary>
    public List<CpuTestSample> Timeline { get; set; } = [];
    public int TimelineFrom { get; set; }
    public int TimelineTotal { get; set; }
    public CpuTestSummary Summary { get; set; } = new();

    public List<Limitation> Limitations { get; set; } = [];
    /// <summary>Failure detail when State is "failed".</summary>
    public string? Error { get; set; }
}

public sealed class CpuTestImage
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int Tile { get; set; }
    public int TilesX { get; set; }
    public int TilesY { get; set; }
    /// <summary>Tiles of the picture rendered so far (the first, reference frame paints it).</summary>
    public int TilesDone { get; set; }
    /// <summary>Changes whenever the picture changes: the page reloads the PNG only then.</summary>
    public int Version { get; set; }
    /// <summary>Tiles being rendered right now (one per busy thread).</summary>
    public List<int> Active { get; set; } = [];
    /// <summary>Tiles whose result differed from the reference.</summary>
    public List<int> ErrorTiles { get; set; } = [];
}

public sealed class CpuBenchmarkResult
{
    public int? SingleThreadScore { get; set; }
    public int? MultiThreadScore { get; set; }
    /// <summary>Multi-thread / single-thread throughput.</summary>
    public double? Scaling { get; set; }
    public double? SingleThreadSamplesPerSec { get; set; }
    public double? MultiThreadSamplesPerSec { get; set; }
}

public sealed class CpuStressState
{
    /// <summary>Verified work units (tiles or heat units).</summary>
    public long Units { get; set; }
    /// <summary>Cycle load: the core under test (index in the topology), its position and the core count.</summary>
    public int? ActiveCore { get; set; }
    public int? CoreRound { get; set; }
    public int? Cores { get; set; }
}

public sealed class CpuTestWorker
{
    public int Index { get; set; }
    /// <summary>Logical processor (Windows order), as in the sensors' thread list.</summary>
    public int Cpu { get; set; }
    public int Core { get; set; }
    /// <summary>0 = efficiency core on hybrid CPUs, higher = faster class.</summary>
    public int EfficiencyClass { get; set; }
    public long Units { get; set; }
    public long Errors { get; set; }
    public bool Active { get; set; }
}

public sealed record CpuTestSample(long TMs, int? ClockMhz, int? MaxClockMhz, double? LoadPercent, double? TemperatureC, double? PowerW);

public sealed class CpuTestSummary
{
    public int? AvgClockMhz { get; set; }
    public int? MinClockMhz { get; set; }
    public int? MaxClockMhz { get; set; }
    public double? MaxTemperatureC { get; set; }
    public double? AvgPowerW { get; set; }
    public double? MaxPowerW { get; set; }
    /// <summary>Average clock of the last minute against the first one, under load: a drop means throttling.</summary>
    public double? ClockDropPercent { get; set; }
}

/// <summary>A logical processor and the physical core it belongs to.</summary>
public sealed record LogicalCpu(int Index, int Group, int Number, int Core, int EfficiencyClass);

/// <summary>Processor topology and thread pinning (Windows: GetLogicalProcessorInformationEx / SetThreadGroupAffinity).</summary>
public interface ICpuTopology
{
    IReadOnlyList<LogicalCpu> Processors();
    /// <summary>Binds the calling thread to one logical processor.</summary>
    void Pin(LogicalCpu cpu);
    bool? OnBattery();
}

/// <summary>Fallback without pinning: N logical processors, two per core.</summary>
public sealed class SimpleTopology(int count) : ICpuTopology
{
    public IReadOnlyList<LogicalCpu> Processors() => Enumerable.Range(0, count).Select(i => new LogicalCpu(i, 0, i, i / 2, 0)).ToList();
    public void Pin(LogicalCpu cpu) { }
    public bool? OnBattery() => null;
}
