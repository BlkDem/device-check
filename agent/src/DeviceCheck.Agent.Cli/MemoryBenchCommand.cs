using System.Globalization;
using System.Reflection;
using DeviceCheck.Agent.Benchmarks;
using DeviceCheck.Agent.Collectors;
using DeviceCheck.Agent.Core.Collection;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.Cli;

/// <summary><c>memory-bench</c>: memory bandwidth (read / write / copy) and latency test.</summary>
internal static class MemoryBenchCommand
{
    private const string Usage = """
        Memory bandwidth and latency test. Takes about 10 seconds and loads every CPU core.
        Close heavy applications and plug in the charger for representative numbers.

        Usage: DeviceCheck.Agent.Cli memory-bench [options]
          --json             Print the MemoryBenchmarkReport JSON instead of the summary
          --out <file|dir>   Save the JSON (a directory gets device-check-memory-benchmark-YYYY-MM-DD-HH-mm.json)
          --threads <n>      Worker threads (default: all logical processors)
          --buffer-mib <n>   Total buffer of the bandwidth tests, MiB (default: 1/8 of RAM, 256–1024)
          --seconds <s>      Time per bandwidth test, default 1.5
          --quiet            No progress output
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        string? outPath = null;
        bool json = false, quiet = false;
        int? threads = null;
        long? buffer = null;
        double seconds = 1.5;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                case "--json": json = true; break;
                case "--quiet": quiet = true; break;
                case "--threads" when i + 1 < args.Length && int.TryParse(args[i + 1], out var t) && t > 0: threads = t; i++; break;
                case "--buffer-mib" when i + 1 < args.Length && long.TryParse(args[i + 1], out var b) && b >= 64: buffer = b << 20; i++; break;
                case "--seconds" when i + 1 < args.Length && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0: seconds = s; i++; break;
                case "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
                default: Console.Error.WriteLine($"Unknown option: {args[i]}\n\n{Usage}"); return 2;
            }
        }

        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var log = json ? Console.Error : Console.Out;
        if (!quiet) log.WriteLine($"Device Check Agent {version} — memory benchmark…");

        MemoryBenchmarkReport report;
        try
        {
            // Memory configuration (speed, channels) for the theoretical peak: only the memory collector runs.
            var platform = new PlatformSource();
            var hw = await new ScanOrchestrator([new MemoryCollector(new WmiClient(TimeSpan.FromSeconds(10)), new SmbiosSource(), platform)],
                new ScanOptions { AgentVersion = version }).RunAsync(null, cts.Token);
            var bench = new MemoryBenchmark(new MemoryBenchmarkOptions
            {
                AgentVersion = version, Threads = threads, BufferBytes = buffer, TestDuration = TimeSpan.FromSeconds(seconds),
            });
            var progress = new Progress<BenchmarkProgress>(p => { if (!quiet && p.Test != "done") log.WriteLine($"  [{p.Completed}/{p.Total}] {p.Test}"); });
            report = await bench.RunAsync(hw.Memory, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        await Task.Delay(50); // let Progress<T> flush

        if (json) Console.WriteLine(ReportJson.Serialize(report));
        else Print(report);

        if (outPath is not null)
        {
            try
            {
                log.WriteLine($"\nSaved: {await ReportJson.WriteAsync(report, outPath, cts.Token)}");
            }
            catch (ReportValidationException e)
            {
                Console.Error.WriteLine(e.Message);
                return 3;
            }
        }
        return report.Diagnostics.Collectors.Any(c => c.Status is "failed") ? 1 : 0;
    }

    private static string Gbs(Field<long?> f) => f.Value is long v ? $"{v / 1e9:0.0} GB/s" : $"— ({f.Reason})";

    private static void Print(MemoryBenchmarkReport r)
    {
        var b = r.MemoryBenchmark;
        string V<T>(Field<T> f) => f.HasValue ? Convert.ToString(f.Value, CultureInfo.InvariantCulture) ?? "" : $"— ({f.Reason})";
        Console.WriteLine();
        Console.WriteLine($"Memory     {V(b.MemoryType)} @ {V(b.SpeedMts)} MT/s, channels {V(b.Channels)}, profile {V(b.Profile)}");
        Console.WriteLine($"Test       {V(b.Threads)} threads, {V(b.InstructionSet)}, buffer {(b.BufferBytes.Value ?? 0) >> 20} MiB");
        Console.WriteLine($"Read       {Gbs(b.ReadBytesPerSec)}");
        Console.WriteLine($"Write      {Gbs(b.WriteBytesPerSec)}");
        Console.WriteLine($"Copy       {Gbs(b.CopyBytesPerSec)}");
        Console.WriteLine($"Latency    {(b.LatencyNs.Value is double ns ? $"{ns.ToString("0.0", CultureInfo.InvariantCulture)} ns" : $"— ({b.LatencyNs.Reason})")}");
        Console.WriteLine($"Peak       {Gbs(b.TheoreticalBandwidthBytesPerSec)} theoretical, read efficiency {V(b.ReadEfficiencyPercent)} %");
        Console.WriteLine($"\nTests ({r.Diagnostics.DurationMs} ms):");
        foreach (var c in r.Diagnostics.Collectors)
        {
            Console.WriteLine($"  {c.Id,-8} {c.Status,-8} {c.DurationMs,6} ms  {string.Join(", ", c.Sources)}");
            foreach (var e in c.Errors) Console.WriteLine($"      error: {e}");
        }
        if (r.Limitations.Count > 0) Console.WriteLine("Limitations: " + string.Join(", ", r.Limitations.Select(l => $"{l.Section}:{l.Code}")));
    }
}
