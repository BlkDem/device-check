using System.Diagnostics;
using System.Runtime.InteropServices;
using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Benchmarks;

public sealed class MemoryBenchmarkOptions
{
    public string AgentVersion { get; init; } = "0.0.0";
    /// <summary>Worker threads of the bandwidth tests. Default: every logical processor.</summary>
    public int? Threads { get; init; }
    /// <summary>Total buffer of the bandwidth tests. Default: 1/8 of physical memory, between 256 MiB and 1 GiB.</summary>
    public long? BufferBytes { get; init; }
    /// <summary>Time spent repeating each bandwidth test; the best pass is reported.</summary>
    public TimeSpan TestDuration { get; init; } = TimeSpan.FromSeconds(1.5);
    public int MinPasses { get; init; } = 3;
    public int MaxPasses { get; init; } = 60;
    /// <summary>Buffer of the latency test. Must be far larger than the last-level cache.</summary>
    public long LatencyBufferBytes { get; init; } = 256L << 20;
    public int LatencyPasses { get; init; } = 3;
}

public sealed record BenchmarkProgress(string Test, int Completed, int Total);

/// <summary>
/// Memory bandwidth and latency test. Read-only towards the system: it only allocates and touches its own buffers,
/// which are freed at the end. Runs for a few seconds and loads every core during the bandwidth tests.
/// <list type="bullet">
/// <item>Bandwidth: one thread per logical processor, each on its own buffer (allocated and first touched by that
/// thread, so it lands on the local NUMA node). All threads start together; a pass ends when the slowest finishes.
/// Bytes of all threads / pass time; best pass of several.</item>
/// <item>Latency: one thread follows a random chain of pointers through a buffer far larger than the cache. The order is
/// random inside 1 MiB windows (windows in random order too), which defeats prefetchers while keeping TLB misses
/// rare with ordinary 4 KiB pages.</item>
/// </list>
/// </summary>
public sealed class MemoryBenchmark(MemoryBenchmarkOptions options)
{
    public static readonly string[] Tests = ["write", "read", "copy", "latency"];

    private const long MiB = 1L << 20;
    private const int Page = 4096;
    private const int LatencyStride = 256;
    private const long LatencyWindow = MiB;

    public Task<MemoryBenchmarkReport> RunAsync(MemorySection? memory, IProgress<BenchmarkProgress>? progress = null, CancellationToken ct = default) =>
        Task.Factory.StartNew(() => Run(memory, progress, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private MemoryBenchmarkReport Run(MemorySection? memory, IProgress<BenchmarkProgress>? progress, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        var report = new MemoryBenchmarkReport();
        report.Scan.AgentVersion = options.AgentVersion;
        report.Scan.Collector.Version = options.AgentVersion;
        var b = report.MemoryBenchmark;
        var diags = Tests.Select(t => new CollectorDiagnostics { Id = t }).ToDictionary(d => d.Id);
        report.Diagnostics.Collectors.AddRange(diags.Values);

        int threads = Math.Clamp(options.Threads ?? Environment.ProcessorCount, 1, 256);
        string isa = Kernels.InstructionSet;
        b.InstructionSet = F.Exact<string?>(isa, "System.Runtime.Intrinsics");
        b.Threads = F.Exact<int?>(threads, "Environment.ProcessorCount");

        CopyConfig(b, memory);
        report.Limitations.Add(new Limitation("memory_benchmark", "results_depend_on_load"));
        if (OnBattery() == true) report.Limitations.Add(new Limitation("memory_benchmark", "on_battery"));

        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        thread.Priority = ThreadPriority.AboveNormal;
        try
        {
            int done = 0;
            void Step(string id) => progress?.Report(new BenchmarkProgress(id, done, Tests.Length));

            // ---- bandwidth
            Step("write");
            Workers? workers = null;
            try
            {
                workers = Workers.Start(threads, options.BufferBytes ?? DefaultBuffer());
                b.BufferBytes = F.Exact<long?>(workers.TotalBytes, "allocated");
                string src = $"{threads} threads, {isa}, {workers.TotalBytes / MiB} MiB";

                b.WriteBytesPerSec = Bandwidth(workers, Op.Write, diags["write"], ct, src + ", sequential write",
                    Kernels.NonTemporalStores ? "non_temporal_stores" : "best_of_passes");
                done++; Step("read");
                b.ReadBytesPerSec = Bandwidth(workers, Op.Read, diags["read"], ct, src + ", sequential read", "best_of_passes");
                done++; Step("copy");
                b.CopyBytesPerSec = Bandwidth(workers, Op.Copy, diags["copy"], ct, src + ", copy", "read_plus_write");
                done++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                foreach (var id in new[] { "write", "read", "copy" })
                {
                    diags[id].Status = "failed";
                    diags[id].Errors.Add($"{e.GetType().Name}: {e.Message}");
                }
                b.WriteBytesPerSec = b.ReadBytesPerSec = b.CopyBytesPerSec = F.Unavailable<long?>("bandwidth test", F.Reasons.Error);
                done = 3;
            }
            finally
            {
                workers?.Dispose();
            }

            // ---- latency
            Step("latency");
            b.LatencyNs = Latency(diags["latency"], ct);
            done++;
            Step("done");
        }
        finally
        {
            thread.Priority = priority;
        }

        var peak = b.TheoreticalBandwidthBytesPerSec;
        b.ReadEfficiencyPercent = b.ReadBytesPerSec.Value is long read && peak.Value is long p and > 0
            ? F.Approx<double?>(Math.Round(read * 100.0 / p, 1), "read_bytes_per_sec / theoretical_bandwidth_bytes_per_sec", "read_vs_theoretical")
            : F.Unavailable<double?>("read_bytes_per_sec / theoretical_bandwidth_bytes_per_sec", peak.HasValue ? F.Reasons.Error : peak.Reason ?? F.Reasons.NotCollected);

        report.CollectedAt = DateTimeOffset.UtcNow;
        report.Diagnostics.DurationMs = total.ElapsedMilliseconds;
        return report;
    }

    private static void CopyConfig(MemoryBenchmarkSection b, MemorySection? memory)
    {
        if (memory is null)
        {
            b.TheoreticalBandwidthBytesPerSec = F.Unavailable<long?>("hardware report", F.Reasons.NotCollected);
            return;
        }
        b.MemoryType = memory.MemoryType;
        b.SpeedMts = memory.SpeedMts;
        b.Channels = memory.Channels;
        b.Profile = memory.Profile;
        b.TheoreticalBandwidthBytesPerSec = memory.TheoreticalBandwidthBytesPerSec;
    }

    private static long DefaultBuffer()
    {
        long physical = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return Math.Clamp(physical / 8, 256 * MiB, 1024 * MiB);
    }

    private Field<long?> Bandwidth(Workers w, Op op, CollectorDiagnostics diag, CancellationToken ct, string source, string note)
    {
        var sw = Stopwatch.StartNew();
        double best = 0;
        int passes = 0;
        try
        {
            w.Pass(op); // warm-up: not counted
            while (passes < options.MaxPasses && (passes < options.MinPasses || sw.Elapsed < options.TestDuration))
            {
                ct.ThrowIfCancellationRequested();
                double seconds = w.Pass(op);
                passes++;
                if (seconds > 0) best = Math.Max(best, w.TotalBytes / seconds);
            }
            diag.Status = "ok";
            diag.Sources.Add($"{passes} passes");
            return F.Approx<long?>((long)best, source, note);
        }
        catch (OperationCanceledException) { diag.Status = "cancelled"; throw; }
        catch (Exception e)
        {
            diag.Status = "failed";
            diag.Errors.Add($"{e.GetType().Name}: {e.Message}");
            return F.Unavailable<long?>(source, F.Reasons.Error);
        }
        finally { diag.DurationMs = sw.ElapsedMilliseconds; }
    }

    private unsafe Field<double?> Latency(CollectorDiagnostics diag, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long size = Math.Max(LatencyWindow, options.LatencyBufferBytes / LatencyWindow * LatencyWindow);
        string source = $"single thread, random pointer chase, {size / MiB} MiB";
        byte* buf = null;
        try
        {
            buf = (byte*)NativeMemory.AlignedAlloc((nuint)size, Page);
            long slots = size / LatencyStride;
            int perWindow = (int)(LatencyWindow / LatencyStride);
            int windows = (int)(size / LatencyWindow);

            // Visiting order: windows shuffled, slots shuffled inside each window. Fixed seed: same chain every run.
            var rng = new Random(0x5EED);
            var windowOrder = Enumerable.Range(0, windows).ToArray();
            rng.Shuffle(windowOrder);
            var inner = Enumerable.Range(0, perWindow).ToArray();
            var order = new long[slots];
            long k = 0;
            foreach (var win in windowOrder)
            {
                rng.Shuffle(inner);
                foreach (var s in inner) order[k++] = (long)win * perWindow + s;
            }
            for (long i = 0; i < slots; i++)
                *(nuint*)(buf + order[i] * LatencyStride) = (nuint)(buf + order[(i + 1) % slots] * LatencyStride);
            var start = (nuint*)(buf + order[0] * LatencyStride);

            Kernels.Chase(start, slots); // warm-up (page faults, TLB)
            double best = double.MaxValue;
            for (int pass = 0; pass < Math.Max(1, options.LatencyPasses); pass++)
            {
                ct.ThrowIfCancellationRequested();
                long t0 = Stopwatch.GetTimestamp();
                var end = Kernels.Chase(start, slots);
                long t1 = Stopwatch.GetTimestamp();
                GC.KeepAlive(end);
                best = Math.Min(best, (t1 - t0) * 1e9 / Stopwatch.Frequency / slots);
            }
            diag.Status = "ok";
            diag.Sources.Add($"{Math.Max(1, options.LatencyPasses)} passes × {slots} loads");
            return F.Approx<double?>(Math.Round(best, 1), source, "random_access_4k_pages");
        }
        catch (OperationCanceledException) { diag.Status = "cancelled"; throw; }
        catch (Exception e)
        {
            diag.Status = "failed";
            diag.Errors.Add($"{e.GetType().Name}: {e.Message}");
            return F.Unavailable<double?>(source, F.Reasons.Error);
        }
        finally
        {
            if (buf is not null) NativeMemory.AlignedFree(buf);
            diag.DurationMs = sw.ElapsedMilliseconds;
        }
    }

    internal enum Op { Write, Read, Copy, Stop }

    /// <summary>Worker threads, each owning one buffer, released together for every pass.</summary>
    internal sealed unsafe class Workers : IDisposable
    {
        private readonly Thread[] _threads;
        private readonly byte*[] _buffers;
        private readonly Barrier _start, _end;
        private readonly nuint _chunk;
        // Per-thread timestamps of the current pass. The pass time is measured by the workers themselves
        // (earliest start → latest end): the coordinating thread may be descheduled when every core is busy.
        private readonly long[] _t0, _t1;
        private volatile Op _op;
        private Exception? _error;
        private ulong _sink;

        public long TotalBytes { get; }

        private Workers(int count, nuint chunk)
        {
            _chunk = chunk;
            TotalBytes = (long)chunk * count;
            _buffers = new byte*[count];
            _t0 = new long[count];
            _t1 = new long[count];
            _threads = new Thread[count];
            _start = new Barrier(count + 1);
            _end = new Barrier(count + 1);
            using var ready = new CountdownEvent(count);
            for (int i = 0; i < count; i++)
            {
                int index = i;
                _threads[i] = new Thread(() => Loop(index, ready), 256 * 1024)
                {
                    IsBackground = true,
                    Name = $"memory-benchmark-{i}",
                    Priority = ThreadPriority.AboveNormal,
                };
                _threads[i].Start();
            }
            ready.Wait();
        }

        /// <summary>Allocates per-thread buffers; halves the size while allocation fails (down to 64 MiB in total).</summary>
        public static Workers Start(int threads, long totalBytes)
        {
            while (true)
            {
                nuint chunk = (nuint)Math.Max(MiB, totalBytes / threads / Page * Page);
                var w = new Workers(threads, chunk);
                if (w._error is null) return w;
                var e = w._error;
                w.Dispose();
                if (e is not OutOfMemoryException || totalBytes / 2 < 64 * MiB) throw e;
                totalBytes /= 2;
            }
        }

        private void Loop(int index, CountdownEvent ready)
        {
            try
            {
                var p = (byte*)NativeMemory.AlignedAlloc(_chunk, Page);
                _buffers[index] = p;
                Kernels.Write(p, _chunk, 0x11); // first touch by the owning thread: pages are committed before timing
            }
            catch (Exception e)
            {
                Interlocked.CompareExchange(ref _error, e, null);
            }
            finally
            {
                ready.Signal();
            }

            ulong sink = 0;
            while (true)
            {
                _start.SignalAndWait();
                var op = _op;
                if (op == Op.Stop) break;
                var p = _buffers[index];
                _t0[index] = Stopwatch.GetTimestamp();
                try
                {
                    if (p is not null)
                    {
                        switch (op)
                        {
                            case Op.Read: sink ^= Kernels.Read(p, _chunk); break;
                            case Op.Write: Kernels.Write(p, _chunk, (byte)index); break;
                            case Op.Copy: Kernels.Copy(p, p + _chunk / 2, _chunk / 2); break;
                        }
                    }
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref _error, e, null);
                }
                _t1[index] = Stopwatch.GetTimestamp();
                _end.SignalAndWait();
            }
            Interlocked.Add(ref _sink, sink);
        }

        /// <summary>Runs one pass on every thread; returns its wall time in seconds.</summary>
        public double Pass(Op op)
        {
            _op = op;
            _start.SignalAndWait();
            _end.SignalAndWait();
            if (_error is { } e) throw new InvalidOperationException("memory benchmark worker failed", e);
            return (_t1.Max() - _t0.Min()) / (double)Stopwatch.Frequency;
        }

        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _op = Op.Stop;
            _start.SignalAndWait();
            foreach (var t in _threads) t.Join();
            for (int i = 0; i < _buffers.Length; i++)
            {
                if (_buffers[i] is not null) NativeMemory.AlignedFree(_buffers[i]);
                _buffers[i] = null;
            }
            _start.Dispose();
            _end.Dispose();
            GC.KeepAlive(_sink);
        }
    }

    // ---- power source (Windows): results on battery are usually limited by the power plan

    private static bool? OnBattery()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return GetSystemPowerStatus(out var s) ? s.AcLineStatus == 0 : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
