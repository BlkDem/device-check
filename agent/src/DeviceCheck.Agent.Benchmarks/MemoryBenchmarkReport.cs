using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Benchmarks;

// MemoryBenchmarkReport v1.0 — result of the memory bandwidth / latency test.
// Same building blocks as HardwareReport: Field<T>, ScanInfo, Limitation, per-test diagnostics. snake_case JSON.
// Bandwidth is in decimal bytes per second (1 GB/s = 10^9 B/s, as memory vendors and benchmarks quote it).

public static class MemoryBenchmarkSchema
{
    public const string Version = "1.0";
    public const string Kind = "memory_benchmark";
}

public sealed class MemoryBenchmarkReport
{
    public string SchemaVersion { get; init; } = MemoryBenchmarkSchema.Version;
    public string Kind { get; init; } = MemoryBenchmarkSchema.Kind;
    public DateTimeOffset CollectedAt { get; set; } = DateTimeOffset.UtcNow;
    public ScanInfo Scan { get; set; } = new();
    public MemoryBenchmarkSection MemoryBenchmark { get; set; } = new();
    public List<Limitation> Limitations { get; set; } = [];
    /// <summary>One entry per test: write, read, copy, latency.</summary>
    public ScanDiagnostics Diagnostics { get; set; } = new();
}

public sealed class MemoryBenchmarkSection
{
    /// <summary>Multi-threaded sequential read.</summary>
    public Field<long?> ReadBytesPerSec { get; set; } = F.None<long?>();
    /// <summary>Multi-threaded sequential write (non-temporal stores where the CPU has them).</summary>
    public Field<long?> WriteBytesPerSec { get; set; } = F.None<long?>();
    /// <summary>Multi-threaded copy; counts bytes read + bytes written (STREAM / AIDA64 convention).</summary>
    public Field<long?> CopyBytesPerSec { get; set; } = F.None<long?>();
    /// <summary>Single-thread random access latency (dependent loads), nanoseconds.</summary>
    public Field<double?> LatencyNs { get; set; } = F.None<double?>();
    /// <summary>Copied from the hardware report: speed_mts × bus_width_bits / 8.</summary>
    public Field<long?> TheoreticalBandwidthBytesPerSec { get; set; } = F.None<long?>();
    /// <summary>Read bandwidth as a percentage of the theoretical peak.</summary>
    public Field<double?> ReadEfficiencyPercent { get; set; } = F.None<double?>();
    public Field<int?> Threads { get; set; } = F.None<int?>();
    /// <summary>Total test buffer of the bandwidth tests.</summary>
    public Field<long?> BufferBytes { get; set; } = F.None<long?>();
    /// <summary>"AVX2" | "SSE2" | "NEON" | "scalar".</summary>
    public Field<string?> InstructionSet { get; set; } = F.None<string?>();

    // Memory configuration at test time (from the hardware report), so a saved result explains itself.
    public Field<string?> MemoryType { get; set; } = F.None<string?>();
    public Field<int?> SpeedMts { get; set; } = F.None<int?>();
    public Field<string?> Channels { get; set; } = F.None<string?>();
    public Field<string?> Profile { get; set; } = F.None<string?>();
}
