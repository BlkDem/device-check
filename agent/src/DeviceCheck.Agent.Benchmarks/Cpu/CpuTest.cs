using System.Diagnostics;
using DeviceCheck.Agent.Core.Model;

namespace DeviceCheck.Agent.Benchmarks.Cpu;

public sealed class CpuTestOptions
{
    public string AgentVersion { get; init; } = "0.0.0";
    public string? CpuModel { get; init; }
    public string Mode { get; init; } = CpuTestModes.Benchmark;
    /// <summary>Stress load (render | heat | cycle); ignored by the benchmark.</summary>
    public string Load { get; init; } = CpuTestLoads.Render;
    /// <summary>Stress duration; null = until stopped.</summary>
    public TimeSpan? Duration { get; init; }
    /// <summary>Worker threads; default: every logical processor.</summary>
    public int? Threads { get; init; }
    public TimeSpan MultiThreadTime { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan SingleThreadTime { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>Cycle load without a duration: time on each core before moving to the next one.</summary>
    public TimeSpan CycleCoreTime { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MinCycleCoreTime { get; init; } = TimeSpan.FromSeconds(10);
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public int TileSize { get; init; } = 40;
    /// <summary>Single-thread phase: every n-th tile of the frame.</summary>
    public int SingleThreadTileStride { get; init; } = 16;
}

/// <summary>
/// CPU benchmark and stress test. One worker thread per logical processor, pinned to it, so every result can be traced
/// to the core that computed it.
/// <list type="bullet">
/// <item>Reference: every tile (or heat unit) is computed twice on two different cores; when the two disagree, a
/// third core decides and the odd one is counted as an error. Later results are checked against this reference.</item>
/// <item>Benchmark: all threads render tiles from a shared queue for a fixed time (score = samples/s ÷ 1000), then one
/// unpinned thread (the OS puts it on its fastest core) renders a fixed subset.</item>
/// <item>Stress: the same queue until the time is up (render), wide FMA units (heat), or one core at a time (cycle).</item>
/// </list>
/// Read-only towards the system: only its own memory, nothing written to disk.
/// </summary>
public sealed class CpuTest
{
    /// <summary>Points = rendered samples per second / this.</summary>
    public const double ScoreDivisor = 1000;
    private const int HeatSeeds = 16;

    private readonly CpuTestOptions _o;
    private readonly ICpuTopology _topology;
    private readonly LogicalCpu[] _cpus;
    private readonly CpuScene _scene;
    private readonly byte[] _frame;
    private readonly int[] _order;
    private readonly object _lock = new();
    private readonly Stopwatch _clock = new();
    private readonly CancellationTokenSource _stop = new();

    // worker counters (written by the worker, read by Snapshot)
    private readonly long[] _units, _errors;
    private readonly int[] _current;
    private readonly bool[] _active;
    private volatile int _stCurrent = -1;

    private ulong?[] _tileRef = [];
    private readonly ulong?[] _heatRef = new ulong?[HeatSeeds];
    private int _painted, _frameVersion;
    private long _firstErrorMs = -1;
    private readonly HashSet<int> _errorTiles = [];
    private readonly List<CpuTestSample> _timeline = [];
    private readonly CpuTestReport _r;
    private double _phaseFrom, _phaseTo;
    private long _phaseStartMs, _phaseLengthMs;

    // workers
    private Thread[] _threads = [];
    private Barrier? _start, _end;
    private Action<int>? _body;
    private volatile bool _exit;
    private Exception? _workerError;

    public CpuTest(CpuTestOptions options, ICpuTopology topology)
    {
        _o = options;
        _topology = topology;
        var all = topology.Processors();
        if (all.Count == 0) all = new SimpleTopology(Environment.ProcessorCount).Processors();
        _cpus = all.Take(Math.Clamp(options.Threads ?? all.Count, 1, all.Count)).ToArray();
        _scene = new CpuScene(options.Width, options.Height, options.TileSize);
        _frame = Blueprint(_scene);
        _order = Shuffled(_scene.TileCount, 0x5EED);
        int n = _cpus.Length;
        _units = new long[n];
        _errors = new long[n];
        _current = Enumerable.Repeat(-1, n).ToArray();
        _active = new bool[n];
        bool stress = options.Mode == CpuTestModes.Stress;
        _r = new CpuTestReport
        {
            Id = Guid.NewGuid().ToString(),
            Mode = stress ? CpuTestModes.Stress : CpuTestModes.Benchmark,
            Load = stress ? options.Load : null,
            DurationS = stress && options.Duration is { } d ? (int)d.TotalSeconds : null,
            Threads = n,
            InstructionSet = HeatKernel.InstructionSet,
            AgentVersion = options.AgentVersion,
            CpuModel = options.CpuModel,
            Benchmark = stress ? null : new CpuBenchmarkResult(),
            Stress = stress ? new CpuStressState() : null,
        };
        _r.Image = new CpuTestImage { Width = _scene.Width, Height = _scene.Height, Tile = _scene.TileSize, TilesX = _scene.TilesX, TilesY = _scene.TilesY };
        _r.Limitations.Add(new Limitation("cpu_test", "cpu_background_load"));
        if (topology.OnBattery() == true) _r.Limitations.Add(new Limitation("cpu_test", "cpu_on_battery"));
    }

    public string Id => _r.Id;
    public CpuScene Scene => _scene;
    /// <summary>The picture, 3 bytes per pixel (RGB), row-major.</summary>
    public byte[] Frame => _frame;
    public int FrameVersion => Volatile.Read(ref _frameVersion);
    public bool IsRunning { get { lock (_lock) return _r.State == CpuTestStates.Running; } }
    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>Ends the test early (the result keeps what was measured so far).</summary>
    public void Stop(string reason)
    {
        lock (_lock)
        {
            if (_r.State != CpuTestStates.Running) return;
            _r.StopReason ??= reason;
        }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>A sensor reading taken while the test runs (the agent samples about once a second).</summary>
    public void AddSample(CpuTestSample s)
    {
        lock (_lock) _timeline.Add(s);
    }

    public Task<CpuTestReport> RunAsync(CancellationToken ct = default) =>
        Task.Factory.StartNew(() => Run(ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // ================================================================== orchestration

    private CpuTestReport Run(CancellationToken external)
    {
        using var reg = external.Register(() => Stop(CpuTestStopReasons.AgentExit));
        var ct = _stop.Token;
        _clock.Start();
        try
        {
            StartWorkers(_r.Mode == CpuTestModes.Stress ? ThreadPriority.BelowNormal : ThreadPriority.Normal);
            if (_r.Mode == CpuTestModes.Benchmark) Benchmark(ct);
            else if (_r.Load == CpuTestLoads.Heat) { HeatReference(ct); StressHeat(ct); }
            else
            {
                Reference(ct, 0, 0.1);
                if (_r.Load == CpuTestLoads.Cycle) StressCycle(ct);
                else StressRender(ct);
            }
            lock (_lock) _r.State = ct.IsCancellationRequested ? CpuTestStates.Stopped : CpuTestStates.Done;
        }
        catch (OperationCanceledException)
        {
            lock (_lock) _r.State = CpuTestStates.Stopped;
        }
        catch (Exception e)
        {
            lock (_lock)
            {
                _r.State = CpuTestStates.Failed;
                _r.StopReason ??= CpuTestStopReasons.Error;
                _r.Error = $"{e.GetType().Name}: {e.Message}";
            }
        }
        finally
        {
            StopWorkers();
            _clock.Stop();
            lock (_lock)
            {
                _r.Phase = CpuTestPhases.Done;
                _r.FinishedAt = DateTimeOffset.UtcNow;
                if (_r.State == CpuTestStates.Done) _r.Progress = 1;
            }
            _stop.Dispose();
        }
        return Snapshot(0);
    }

    private void SetPhase(string phase, double from, double to, TimeSpan? length = null)
    {
        lock (_lock)
        {
            _r.Phase = phase;
            _phaseFrom = from;
            _phaseTo = to;
            _phaseStartMs = _clock.ElapsedMilliseconds;
            _phaseLengthMs = (long)(length?.TotalMilliseconds ?? 0);
        }
    }

    // ---------------------------------------------------------------- benchmark

    private void Benchmark(CancellationToken ct)
    {
        Reference(ct, 0, 0.25);

        // All threads: a shared queue of tiles for a fixed time.
        SetPhase(CpuTestPhases.MultiThread, 0.25, 0.65, _o.MultiThreadTime);
        var (samples, seconds) = Stream(ct, _o.MultiThreadTime);
        double mt = seconds > 0 ? samples / seconds : 0;
        lock (_lock)
        {
            _r.Benchmark!.MultiThreadSamplesPerSec = Math.Round(mt);
            _r.Benchmark.MultiThreadScore = (int)Math.Round(mt / ScoreDivisor);
        }
        ct.ThrowIfCancellationRequested();

        // One thread, not pinned: the scheduler runs it on its preferred (fastest) core.
        SetPhase(CpuTestPhases.SingleThread, 0.65, 1.0, _o.SingleThreadTime);
        var tiles = Enumerable.Range(0, _scene.TileCount).Where(t => t % Math.Max(1, _o.SingleThreadTileStride) == 0).ToArray();
        var sw = Stopwatch.StartNew();
        long st = 0;
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        thread.Priority = ThreadPriority.AboveNormal;
        try
        {
            for (int i = 0; sw.Elapsed < _o.SingleThreadTime || i < tiles.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                int t = tiles[i % tiles.Length];
                _stCurrent = t;
                ulong h = _scene.RenderTile(t, null);
                _stCurrent = -1;
                if (_tileRef[t] is ulong r && r != h) RecordError(-1, t);
                st += _scene.TileSamples(t);
            }
        }
        finally
        {
            thread.Priority = priority;
            _stCurrent = -1;
        }
        double str = st / sw.Elapsed.TotalSeconds;
        lock (_lock)
        {
            var b = _r.Benchmark!;
            b.SingleThreadSamplesPerSec = Math.Round(str);
            b.SingleThreadScore = (int)Math.Round(str / ScoreDivisor);
            b.Scaling = str > 0 ? Math.Round(mt / str, 1) : null;
        }
    }

    // ---------------------------------------------------------------- reference

    /// <summary>Frames 0 and 1 on different cores (frame 0 paints the picture); disputed tiles get a third opinion.</summary>
    private void Reference(CancellationToken ct, double from, double to)
    {
        SetPhase(CpuTestPhases.Reference, from, to);
        int n = _cpus.Length, tiles = _scene.TileCount;
        var h0 = new ulong[tiles];
        var h1 = new ulong[tiles];
        RunPhase(w =>
        {
            for (int t = w; t < tiles && !ct.IsCancellationRequested; t += n)
            {
                _current[w] = t;
                h0[t] = _scene.RenderTile(t, _frame);
                _current[w] = -1;
                Interlocked.Increment(ref _units[w]);
                Interlocked.Increment(ref _painted);
                Interlocked.Increment(ref _frameVersion);
            }
        });
        ct.ThrowIfCancellationRequested();
        RunPhase(w =>
        {
            for (int t = (w - 1 + n) % n; t < tiles && !ct.IsCancellationRequested; t += n)
            {
                _current[w] = t;
                h1[t] = _scene.RenderTile(t, null);
                _current[w] = -1;
                Interlocked.Increment(ref _units[w]);
            }
        });
        ct.ThrowIfCancellationRequested();
        _tileRef = Resolve(tiles, n, h0, h1, t => _scene.RenderTile(t, null), (t, w) => RecordError(w, t));
    }

    private void HeatReference(CancellationToken ct)
    {
        SetPhase(CpuTestPhases.Reference, 0, 0);
        int n = _cpus.Length;
        var a = new ulong[HeatSeeds];
        var b = new ulong[HeatSeeds];
        RunPhase(w =>
        {
            for (int s = w; s < HeatSeeds && !ct.IsCancellationRequested; s += n) { a[s] = HeatKernel.Unit(s); Interlocked.Increment(ref _units[w]); }
        });
        RunPhase(w =>
        {
            for (int s = (w - 1 + n) % n; s < HeatSeeds && !ct.IsCancellationRequested; s += n) { b[s] = HeatKernel.Unit(s); Interlocked.Increment(ref _units[w]); }
        });
        ct.ThrowIfCancellationRequested();
        var r = Resolve(HeatSeeds, n, a, b, s => HeatKernel.Unit(s), (_, w) => RecordError(w, null));
        Array.Copy(r, _heatRef, HeatSeeds);
    }

    /// <summary>
    /// Item i was computed by worker i % n, then by (i % n + 1) % n. Agreement = reference. Otherwise a third run on
    /// the coordinating thread decides and the worker that disagrees gets the error; three different answers leave
    /// the item without a reference (and count an error for both workers).
    /// </summary>
    internal static ulong?[] Resolve(int count, int n, ulong[] first, ulong[] second, Func<int, ulong> third, Action<int, int> error)
    {
        var r = new ulong?[count];
        for (int i = 0; i < count; i++)
        {
            if (first[i] == second[i]) { r[i] = first[i]; continue; }
            int w0 = i % n, w1 = (w0 + 1) % n;
            ulong h = third(i);
            if (h == first[i]) { r[i] = h; error(i, w1); }
            else if (h == second[i]) { r[i] = h; error(i, w0); }
            else { error(i, w0); error(i, w1); }
        }
        return r;
    }

    // ---------------------------------------------------------------- loads

    /// <summary>All workers take tiles from a shared queue until the deadline; returns samples and wall time.</summary>
    private (long Samples, double Seconds) Stream(CancellationToken ct, TimeSpan length, int onlyWorker = -1)
    {
        long next = 0, samples = 0;
        long t0 = Stopwatch.GetTimestamp();
        long deadline = t0 + (long)(length.TotalSeconds * Stopwatch.Frequency);
        long end = t0;
        RunPhase(w =>
        {
            if (onlyWorker >= 0 && w != onlyWorker) return;
            long mine = 0;
            while (!ct.IsCancellationRequested && Stopwatch.GetTimestamp() < deadline)
            {
                long j = Interlocked.Increment(ref next) - 1;
                int t = _order[j % _order.Length];
                _current[w] = t;
                ulong h = _scene.RenderTile(t, null);
                _current[w] = -1;
                if (_tileRef[t] is ulong r && r != h) RecordError(w, t);
                Interlocked.Increment(ref _units[w]);
                mine += _scene.TileSamples(t);
            }
            Interlocked.Add(ref samples, mine);
            long now = Stopwatch.GetTimestamp();
            long seen;
            while ((seen = Interlocked.Read(ref end)) < now && Interlocked.CompareExchange(ref end, now, seen) != seen) { }
        });
        return (samples, (Interlocked.Read(ref end) - t0) / (double)Stopwatch.Frequency);
    }

    private TimeSpan Remaining => _o.Duration is { } d ? d - _clock.Elapsed : TimeSpan.MaxValue;

    private void StressRender(CancellationToken ct)
    {
        SetPhase(CpuTestPhases.Stress, 0.1, 1, _o.Duration is { } d ? d - _clock.Elapsed : null);
        // In slices, so a stop request or the end of the duration is seen within a minute even on a slow CPU.
        while (!ct.IsCancellationRequested && Remaining > TimeSpan.Zero)
            Stream(ct, Min(Remaining, TimeSpan.FromMinutes(1)));
    }

    private void StressHeat(CancellationToken ct)
    {
        SetPhase(CpuTestPhases.Stress, 0, 1, _o.Duration);
        while (!ct.IsCancellationRequested && Remaining > TimeSpan.Zero)
        {
            long deadline = Stopwatch.GetTimestamp() + (long)(Min(Remaining, TimeSpan.FromMinutes(1)).TotalSeconds * Stopwatch.Frequency);
            long next = 0;
            RunPhase(w =>
            {
                while (!ct.IsCancellationRequested && Stopwatch.GetTimestamp() < deadline)
                {
                    int seed = (int)((Interlocked.Increment(ref next) - 1) % HeatSeeds);
                    ulong h = HeatKernel.Unit(seed);
                    if (_heatRef[seed] is ulong r && r != h) RecordError(w, null);
                    Interlocked.Increment(ref _units[w]);
                }
            });
        }
    }

    /// <summary>One core at a time (its first logical processor), round after round.</summary>
    private void StressCycle(CancellationToken ct)
    {
        var cores = _cpus.Select((c, i) => (c.Core, Worker: i)).GroupBy(x => x.Core).Select(g => g.First()).ToList();
        var perCore = _o.Duration is { } d
            ? TimeSpan.FromTicks(Math.Max(_o.MinCycleCoreTime.Ticks, (d - _clock.Elapsed).Ticks / Math.Max(1, cores.Count)))
            : _o.CycleCoreTime;
        SetPhase(CpuTestPhases.Stress, 0.1, 1, _o.Duration is { } dd ? dd - _clock.Elapsed : null);
        lock (_lock) _r.Stress!.Cores = cores.Count;
        for (int round = 0; !ct.IsCancellationRequested && Remaining > TimeSpan.Zero; round++)
        {
            for (int k = 0; k < cores.Count && !ct.IsCancellationRequested && Remaining > TimeSpan.Zero; k++)
            {
                lock (_lock)
                {
                    _r.Stress!.ActiveCore = cores[k].Core;
                    _r.Stress.CoreRound = round * cores.Count + k + 1;
                }
                var left = Min(perCore, Remaining);
                while (left > TimeSpan.Zero && !ct.IsCancellationRequested)
                {
                    var slice = Min(left, TimeSpan.FromMinutes(1));
                    Stream(ct, slice, cores[k].Worker);
                    left -= slice;
                }
            }
        }
        lock (_lock) _r.Stress!.ActiveCore = null;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private void RecordError(int worker, int? tile)
    {
        if (worker >= 0) Interlocked.Increment(ref _errors[worker]);
        lock (_lock)
        {
            if (worker < 0) _stErrors++;
            if (tile is int t) _errorTiles.Add(t);
            if (_firstErrorMs < 0) _firstErrorMs = _clock.ElapsedMilliseconds;
        }
    }

    private long _stErrors;

    // ================================================================== workers

    private void StartWorkers(ThreadPriority priority)
    {
        int n = _cpus.Length;
        _start = new Barrier(n + 1);
        _end = new Barrier(n + 1);
        _threads = new Thread[n];
        for (int i = 0; i < n; i++)
        {
            int index = i;
            _threads[i] = new Thread(() => WorkerLoop(index), 1024 * 1024) { IsBackground = true, Name = $"cpu-test-{i}", Priority = priority };
            _threads[i].Start();
        }
    }

    private void WorkerLoop(int index)
    {
        try { _topology.Pin(_cpus[index]); }
        catch (Exception) { } // unpinned still works; errors are then attributed to the thread, not the core
        while (true)
        {
            _start!.SignalAndWait();
            if (_exit) return;
            _active[index] = true;
            try { _body!(index); }
            catch (Exception e) { Interlocked.CompareExchange(ref _workerError, e, null); }
            finally
            {
                _active[index] = false;
                _current[index] = -1;
            }
            _end!.SignalAndWait();
        }
    }

    private void RunPhase(Action<int> body)
    {
        _body = body;
        _start!.SignalAndWait();
        _end!.SignalAndWait();
        if (_workerError is { } e) throw new InvalidOperationException("CPU test worker failed", e);
    }

    private void StopWorkers()
    {
        if (_start is null) return;
        _exit = true;
        try { _start.SignalAndWait(TimeSpan.FromSeconds(30)); } catch (Exception) { }
        foreach (var t in _threads) t.Join(TimeSpan.FromSeconds(30));
        _start.Dispose();
        _end!.Dispose();
        _start = null;
    }

    // ================================================================== status

    /// <summary>Thread-safe copy of the current state; the timeline from index <paramref name="since"/>.</summary>
    public CpuTestReport Snapshot(int since = 0)
    {
        lock (_lock)
        {
            long elapsed = _clock.ElapsedMilliseconds;
            var r = new CpuTestReport
            {
                Id = _r.Id, Mode = _r.Mode, Load = _r.Load, State = _r.State, Phase = _r.Phase, StopReason = _r.StopReason,
                StartedAt = _r.StartedAt, FinishedAt = _r.FinishedAt, ElapsedMs = elapsed, DurationS = _r.DurationS,
                Threads = _r.Threads, InstructionSet = _r.InstructionSet, AgentVersion = _r.AgentVersion, CpuModel = _r.CpuModel,
                Limitations = [.. _r.Limitations], Error = _r.Error,
                Benchmark = _r.Benchmark is { } b ? new CpuBenchmarkResult
                {
                    SingleThreadScore = b.SingleThreadScore, MultiThreadScore = b.MultiThreadScore, Scaling = b.Scaling,
                    SingleThreadSamplesPerSec = b.SingleThreadSamplesPerSec, MultiThreadSamplesPerSec = b.MultiThreadSamplesPerSec,
                } : null,
                Stress = _r.Stress is { } s ? new CpuStressState { ActiveCore = s.ActiveCore, CoreRound = s.CoreRound, Cores = s.Cores } : null,
                FirstErrorMs = _firstErrorMs >= 0 ? _firstErrorMs : null,
            };
            r.Progress = _r.State == CpuTestStates.Running ? Progress(elapsed) : _r.Progress;

            long units = 0, errors = _stErrors;
            for (int i = 0; i < _cpus.Length; i++)
            {
                long u = Interlocked.Read(ref _units[i]), e = Interlocked.Read(ref _errors[i]);
                units += u;
                errors += e;
                var c = _cpus[i];
                r.Workers.Add(new CpuTestWorker { Index = i, Cpu = c.Index, Core = c.Core, EfficiencyClass = c.EfficiencyClass, Units = u, Errors = e, Active = _active[i] });
            }
            r.Errors = errors;
            if (r.Stress is not null) r.Stress.Units = units;

            var img = _r.Image;
            r.Image = new CpuTestImage
            {
                Width = img.Width, Height = img.Height, Tile = img.Tile, TilesX = img.TilesX, TilesY = img.TilesY,
                TilesDone = Math.Min(Volatile.Read(ref _painted), _scene.TileCount), Version = Volatile.Read(ref _frameVersion),
                Active = [.. _current.Where(t => t >= 0)], ErrorTiles = [.. _errorTiles.Order()],
            };
            if (_stCurrent >= 0) r.Image.Active.Add(_stCurrent);

            since = Math.Clamp(since, 0, _timeline.Count);
            r.Timeline = _timeline.GetRange(since, _timeline.Count - since);
            r.TimelineFrom = since;
            r.TimelineTotal = _timeline.Count;
            r.Summary = Summarize(_timeline);
            return r;
        }
    }

    private double? Progress(long elapsedMs)
    {
        if (_r.Mode == CpuTestModes.Stress && _o.Duration is null) return null;
        if (_r.Phase == CpuTestPhases.Reference && _phaseLengthMs == 0)
        {
            // Two reference frames: progress by tiles.
            long done = _units.Sum(), total = 2L * _scene.TileCount;
            return Math.Round(_phaseFrom + (_phaseTo - _phaseFrom) * Math.Min(1, done / (double)total), 3);
        }
        if (_r.Mode == CpuTestModes.Stress) return Math.Round(Math.Min(1, elapsedMs / _o.Duration!.Value.TotalMilliseconds), 3);
        double k = _phaseLengthMs > 0 ? Math.Min(1, (elapsedMs - _phaseStartMs) / (double)_phaseLengthMs) : 0;
        return Math.Round(_phaseFrom + (_phaseTo - _phaseFrom) * k, 3);
    }

    /// <summary>Averages over the samples; the clock drop compares the first and the last minute of a long run.</summary>
    internal static CpuTestSummary Summarize(IReadOnlyList<CpuTestSample> s)
    {
        var sum = new CpuTestSummary();
        var clocks = s.Where(x => x.ClockMhz is > 0).Select(x => x.ClockMhz!.Value).ToList();
        if (clocks.Count > 0)
        {
            sum.AvgClockMhz = (int)Math.Round(clocks.Average());
            sum.MinClockMhz = clocks.Min();
        }
        var maxClocks = s.Where(x => x.MaxClockMhz is > 0).Select(x => x.MaxClockMhz!.Value).ToList();
        if (maxClocks.Count > 0) sum.MaxClockMhz = maxClocks.Max();
        var temps = s.Where(x => x.TemperatureC is not null).Select(x => x.TemperatureC!.Value).ToList();
        if (temps.Count > 0) sum.MaxTemperatureC = Math.Round(temps.Max(), 1);
        var power = s.Where(x => x.PowerW is not null).Select(x => x.PowerW!.Value).ToList();
        if (power.Count > 0)
        {
            sum.AvgPowerW = Math.Round(power.Average(), 1);
            sum.MaxPowerW = Math.Round(power.Max(), 1);
        }
        // Throttling: needs at least three minutes; the first 15 s (boost before the heat builds up) are skipped.
        var loaded = s.Where(x => x.ClockMhz is > 0 && x.TMs >= 15_000).ToList();
        if (loaded.Count > 0 && loaded[^1].TMs - loaded[0].TMs >= 150_000)
        {
            long first = loaded[0].TMs, last = loaded[^1].TMs;
            var head = loaded.Where(x => x.TMs < first + 60_000).Average(x => x.ClockMhz!.Value);
            var tail = loaded.Where(x => x.TMs > last - 60_000).Average(x => x.ClockMhz!.Value);
            sum.ClockDropPercent = head > 0 ? Math.Round(Math.Max(0, (head - tail) / head * 100), 1) : null;
        }
        return sum;
    }

    // ================================================================== helpers

    /// <summary>Dark "blueprint" background with the tile grid: shows where the picture has not been painted yet.</summary>
    private static byte[] Blueprint(CpuScene s)
    {
        var f = new byte[s.Width * s.Height * 3];
        for (int y = 0; y < s.Height; y++)
            for (int x = 0; x < s.Width; x++)
            {
                bool line = x % s.TileSize == 0 || y % s.TileSize == 0;
                int i = (y * s.Width + x) * 3;
                f[i] = (byte)(line ? 22 : 7);
                f[i + 1] = (byte)(line ? 40 : 11);
                f[i + 2] = (byte)(line ? 58 : 18);
            }
        return f;
    }

    private static int[] Shuffled(int n, int seed)
    {
        var a = Enumerable.Range(0, n).ToArray();
        new Random(seed).Shuffle(a);
        return a;
    }
}
