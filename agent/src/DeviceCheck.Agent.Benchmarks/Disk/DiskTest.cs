using System.Diagnostics;
using DeviceCheck.Agent.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace DeviceCheck.Agent.Benchmarks.Disk;

public sealed class DiskTestOptions
{
    public string AgentVersion { get; init; } = "0.0.0";
    public string Mode { get; init; } = DiskTestModes.Speed;
    /// <summary>Existing folder on the tested volume for the test files.</summary>
    public string Folder { get; init; } = "";
    /// <summary>Speed mode: size of the test file (a multiple of 8 MiB).</summary>
    public long FileBytes { get; init; } = 1L << 30;
    /// <summary>Sustained mode: bytes to write (rounded down to whole MiB).</summary>
    public long TotalBytes { get; init; } = 10_000_000_000;
    /// <summary>Sustained data goes into files of this size (FAT32 cannot hold 4 GiB in one file).</summary>
    public long ChunkFileBytes { get; init; } = 1L << 30;
    public TimeSpan MeasureTime { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan WarmupTime { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan PauseTime { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public DiskTestTarget Target { get; init; } = new();
    public PcieLinkInfo? Link { get; init; }
    public IReadOnlyList<Limitation> Limitations { get; init; } = [];
}

/// <summary>
/// Drive test on a file of its own: never the raw disk, never anything else on the volume. The files are unbuffered
/// (the drive, not RAM, is measured), opened for overlapped I/O, and deleted by Windows when their handles close.
/// Each request in flight has a thread of its own doing positional ReadFile / WriteFile with a reused OVERLAPPED and
/// event and waiting in the kernel (the DiskSpd model): the .NET async path would add tens of microseconds per request
/// to the latency-bound queue-depth-1 results, and RandomAccess's synchronous calls about ten.
/// <list type="bullet">
/// <item>Speed: the test file is written in full first (reading unwritten blocks of an SSD measures nothing), then
/// SEQ1M Q8T1, SEQ1M Q1T1, RND4K Q32T1 and RND4K Q1T1 read and write, each 0.5 s warm-up + 5 s measured, with Q
/// requests in flight.</item>
/// <item>Sustained: one long sequential write in 8 MiB requests (writes that grow a file run one at a time on NTFS, so
/// growing it in order is the honest way), throughput sampled twice a second to find where the fast cache ends; then
/// every 1 MiB block is read back and compared with what was written.</item>
/// </list>
/// </summary>
public sealed class DiskTest
{
    public const string FilePrefix = "disk-test-";
    private const int GrowBlock = 8 << 20;
    private const int VerifyQueue = 8;

    private readonly DiskTestOptions _o;
    private readonly object _lock = new();
    private readonly Stopwatch _clock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly DiskTestReport _r;
    private readonly List<DiskSample> _timeline = [];
    private long _phaseBytes, _sampledBytes, _phaseSeq, _sampledSeq, _lastSampleTicks;
    private double? _temperature;
    private double _progressFrom, _progressTo;
    private Func<double>? _phaseProgress;
    private Timer? _sampler;

    public DiskTest(DiskTestOptions options)
    {
        _o = options;
        _r = new DiskTestReport
        {
            Id = Guid.NewGuid().ToString(),
            Mode = options.Mode == DiskTestModes.Sustained ? DiskTestModes.Sustained : DiskTestModes.Speed,
            AgentVersion = options.AgentVersion,
            Target = options.Target,
            Link = options.Link,
            Limitations = [.. options.Limitations],
        };
        _r.FileBytes = _r.Mode == DiskTestModes.Speed ? options.FileBytes / GrowBlock * GrowBlock : options.TotalBytes / DataPattern.Block * DataPattern.Block;
        _r.Limitations.Add(new Limitation("disk_test", "disk_background_io"));
        // SSDs keep their fast (SLC) write cache in free space: an almost full drive writes much slower than its specs.
        if (options.Target is { FreeBytes: long free, TotalBytes: long total } && total > 0 && free < total * 0.15 && options.Target.MediaType is null or "ssd")
            _r.Limitations.Add(new Limitation("disk_test", "ssd_low_free_space"));
    }

    public string Id => _r.Id;
    public bool IsRunning { get { lock (_lock) return _r.State == DiskTestStates.Running; } }
    public TimeSpan Elapsed => _clock.Elapsed;

    public void Stop(string reason)
    {
        lock (_lock)
        {
            if (_r.State != DiskTestStates.Running) return;
            _r.StopReason ??= reason;
        }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>A better reading of the PCIe link (it can idle at a lower speed and come up under load).</summary>
    public void UpdateLink(PcieLinkInfo link)
    {
        lock (_lock) _r.Link = link;
    }

    /// <summary>Drive temperature from the agent (about once a second); stored with the next samples.</summary>
    public void SetTemperature(double? celsius)
    {
        lock (_lock) _temperature = celsius;
    }

    public Task<DiskTestReport> RunAsync(CancellationToken ct = default) =>
        Task.Factory.StartNew(() => Run(ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private DiskTestReport Run(CancellationToken external)
    {
        using var reg = external.Register(() => Stop(DiskTestStopReasons.AgentExit));
        var ct = _stop.Token;
        _clock.Start();
        _lastSampleTicks = _clock.ElapsedTicks;
        _sampler = new Timer(_ => Sample(), null, _o.SampleInterval, _o.SampleInterval);
        try
        {
            if (_r.Mode == DiskTestModes.Speed) Speed(ct);
            else Sustained(ct);
            lock (_lock) _r.State = ct.IsCancellationRequested ? DiskTestStates.Stopped : DiskTestStates.Done;
        }
        catch (OperationCanceledException)
        {
            lock (_lock) _r.State = DiskTestStates.Stopped;
        }
        catch (Exception e)
        {
            lock (_lock)
            {
                _r.State = DiskTestStates.Failed;
                _r.StopReason ??= DiskTestStopReasons.Error;
                _r.Error = e is IOException { HResult: var hr } && (hr & 0xFFFF) is 112 or 39 ? "disk_full" : $"{e.GetType().Name}: {e.Message}";
            }
        }
        finally
        {
            _sampler.Dispose();
            Sample();
            _clock.Stop();
            lock (_lock)
            {
                _r.Phase = DiskTestPhases.Done;
                _r.Current = null;
                _r.FinishedAt = DateTimeOffset.UtcNow;
                if (_r.State == DiskTestStates.Done) _r.Progress = 1;
            }
            _stop.Dispose();
        }
        return Snapshot(0);
    }

    private void SetPhase(string phase, double from, double to, Func<double>? progress = null)
    {
        lock (_lock)
        {
            _r.Phase = phase;
            _progressFrom = from;
            _progressTo = to;
            _phaseProgress = progress;
            _phaseSeq++;
            Interlocked.Exchange(ref _phaseBytes, 0);
        }
    }

    private string NewPath() => Path.Combine(_o.Folder, $"{FilePrefix}{Guid.NewGuid():N}.tmp");

    // ================================================================== speed

    private void Speed(CancellationToken ct)
    {
        long size = _r.FileBytes;
        using var pattern = new DataPattern(0x5EED);
        using var file = UnbufferedFile.Create(NewPath());

        long prepared = 0;
        SetPhase(DiskTestPhases.Prepare, 0, 0.1, () => prepared / (double)size);
        using (var buf = new AlignedBuffer(GrowBlock))
        using (var io = new OverlappedIo(file))
        {
            pattern.Random(GrowBlock / 2).CopyTo(buf.GetSpan());
            pattern.Random(GrowBlock / 2).CopyTo(buf.GetSpan()[(GrowBlock / 2)..]);
            for (long off = 0; off < size; off += GrowBlock)
            {
                ct.ThrowIfCancellationRequested();
                io.Write(buf.GetSpan(), off);
                prepared = off + GrowBlock;
                Interlocked.Add(ref _phaseBytes, GrowBlock);
            }
        }

        // All reads first, then all writes (as CrystalDiskMark 8 does): an SSD keeps folding its write cache in the
        // background after heavy writes, which would slow the reads that follow.
        var steps = DiskSpeedTests.Ops.SelectMany(op => DiskSpeedTests.All.Select(t => (Test: t, Op: op))).ToArray();
        long stepStart = 0;
        int index = 0;
        long stepLength = (long)((_o.WarmupTime + _o.MeasureTime).TotalSeconds * Stopwatch.Frequency);
        SetPhase(DiskTestPhases.Measure, 0.1, 1.0,
            () => (Volatile.Read(ref index) + Math.Min(1, (Stopwatch.GetTimestamp() - Volatile.Read(ref stepStart)) / (double)stepLength)) / steps.Length);
        for (; index < steps.Length; index++)
        {
            var (test, op) = steps[index];
            lock (_lock) _r.Current = $"{test.Id}:{op}";
            Volatile.Write(ref stepStart, Stopwatch.GetTimestamp());
            var result = Measure(file, size, test, op, pattern, ct);
            lock (_lock)
            {
                _r.Results.Add(result);
                _r.Current = null;
            }
            if (index < steps.Length - 1 && ct.WaitHandle.WaitOne(_o.PauseTime)) ct.ThrowIfCancellationRequested();
        }
    }

    private DiskSpeedResult Measure(SafeFileHandle file, long size, DiskSpeedTest test, string op, DataPattern pattern, CancellationToken ct)
    {
        bool write = op == "write";
        long blocks = size / test.BlockBytes;
        long freq = Stopwatch.Frequency;
        long from = Stopwatch.GetTimestamp() + (long)(_o.WarmupTime.TotalSeconds * freq);
        long end = from + (long)(_o.MeasureTime.TotalSeconds * freq);
        long next = 0;
        var lanes = new (long Ops, long Bytes, long Latency, long Last)[test.QueueDepth];
        Exception? error = null;
        var threads = Enumerable.Range(0, test.QueueDepth).Select(lane => new Thread(() =>
        {
            try
            {
                using var buf = new AlignedBuffer(test.BlockBytes);
                using var io = new OverlappedIo(file);
                var span = buf.GetSpan();
                if (write) pattern.Random(test.BlockBytes).CopyTo(span);
                var rnd = new Random(HashCode.Combine(test.Id, op, lane));
                long ops = 0, bytes = 0, latency = 0, last = 0;
                while (!ct.IsCancellationRequested)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    if (t0 >= end) break;
                    long block = test.Sequential ? (Interlocked.Increment(ref next) - 1) % blocks : rnd.NextInt64(blocks);
                    if (write) io.Write(span, block * test.BlockBytes);
                    else io.Read(span, block * test.BlockBytes);
                    long t1 = Stopwatch.GetTimestamp();
                    Interlocked.Add(ref _phaseBytes, test.BlockBytes);
                    if (t0 < from) continue; // warm-up
                    ops++;
                    bytes += test.BlockBytes;
                    latency += t1 - t0;
                    last = t1;
                }
                lanes[lane] = (ops, bytes, latency, last);
            }
            catch (Exception e) { Interlocked.CompareExchange(ref error, e, null); }
        }, 256 * 1024) { IsBackground = true, Name = $"disk-test-{lane}" }).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        ct.ThrowIfCancellationRequested();
        if (error is not null) throw new IOException($"{test.Id} {op}: {error.Message}", error);

        long totalOps = lanes.Sum(l => l.Ops), totalBytes = lanes.Sum(l => l.Bytes);
        double seconds = Math.Max(1, lanes.Max(l => l.Last) - from) / (double)freq;
        return new DiskSpeedResult
        {
            Test = test.Id, Op = op, Bytes = totalBytes, Ms = (long)(seconds * 1000),
            Mbps = Math.Round(totalBytes / seconds / 1e6, 2),
            Iops = Math.Round(totalOps / seconds, 1),
            LatencyUs = totalOps > 0 ? Math.Round(lanes.Sum(l => l.Latency) / (double)totalOps / freq * 1e6, 1) : 0,
        };
    }

    // ================================================================== sustained

    private void Sustained(CancellationToken ct)
    {
        long total = _r.FileBytes;
        var files = new List<(SafeFileHandle Handle, long Bytes)>();
        using var pattern = new DataPattern(0x5EED);
        try
        {
            long written = 0;
            long writeStart = Stopwatch.GetTimestamp();
            SetPhase(DiskTestPhases.Write, 0, 0.6, () => written / (double)total);
            using (var buf = new AlignedBuffer(GrowBlock))
            {
                long block = 0;
                while (written < total)
                {
                    long fileBytes = Math.Min(_o.ChunkFileBytes, total - written);
                    var h = UnbufferedFile.Create(NewPath());
                    files.Add((h, fileBytes));
                    using var io = new OverlappedIo(h);
                    for (long off = 0; off < fileBytes; off += GrowBlock)
                    {
                        ct.ThrowIfCancellationRequested();
                        int len = (int)Math.Min(GrowBlock, fileBytes - off);
                        for (int b = 0; b < len / DataPattern.Block; b++) pattern.Fill(block + b, buf.GetSpan().Slice(b * DataPattern.Block, DataPattern.Block));
                        io.Write(buf.GetSpan()[..len], off);
                        block += len / DataPattern.Block;
                        written += len;
                        Interlocked.Add(ref _phaseBytes, len);
                        lock (_lock) _r.WrittenBytes = written;
                    }
                }
            }
            double writeSeconds = (Stopwatch.GetTimestamp() - writeStart) / (double)Stopwatch.Frequency;
            Sample();
            lock (_lock)
            {
                _r.Cache = EstimateCache(_timeline.Where(s => s.Phase == DiskTestPhases.Write).ToList());
                _r.Summary.AvgWriteMbps = Math.Round(written / writeSeconds / 1e6, 1);
            }

            long verified = 0, errors = 0;
            long readStart = Stopwatch.GetTimestamp();
            SetPhase(DiskTestPhases.Verify, 0.6, 1.0, () => Interlocked.Read(ref verified) / (double)total);
            long firstBlock = 0;
            foreach (var (h, bytes) in files)
            {
                long blocks = bytes / DataPattern.Block, next = 0, baseBlock = firstBlock;
                Exception? error = null;
                var readers = Enumerable.Range(0, VerifyQueue).Select(i => new Thread(() =>
                {
                    try
                    {
                        using var buf = new AlignedBuffer(DataPattern.Block);
                        using var io = new OverlappedIo(h);
                        var span = buf.GetSpan();
                        while (!ct.IsCancellationRequested)
                        {
                            long b = Interlocked.Increment(ref next) - 1;
                            if (b >= blocks) break;
                            int n = io.Read(span, b * DataPattern.Block);
                            if (n != DataPattern.Block || !pattern.Verify(baseBlock + b, span)) Interlocked.Increment(ref errors);
                            Interlocked.Add(ref verified, DataPattern.Block);
                            Interlocked.Add(ref _phaseBytes, DataPattern.Block);
                        }
                    }
                    catch (Exception e) { Interlocked.CompareExchange(ref error, e, null); }
                }, 256 * 1024) { IsBackground = true, Name = $"disk-verify-{i}" }).ToArray();
                foreach (var t in readers) t.Start();
                foreach (var t in readers) t.Join();
                ct.ThrowIfCancellationRequested();
                if (error is not null) throw new IOException($"verify: {error.Message}", error);
                firstBlock += blocks;
                lock (_lock)
                {
                    _r.VerifiedBytes = Interlocked.Read(ref verified);
                    _r.VerifyErrors = Interlocked.Read(ref errors);
                }
            }
            double readSeconds = (Stopwatch.GetTimestamp() - readStart) / (double)Stopwatch.Frequency;
            lock (_lock) _r.Summary.AvgReadMbps = Math.Round(verified / readSeconds / 1e6, 1);
        }
        finally
        {
            foreach (var (h, _) in files) h.Dispose(); // the files are deleted on close
        }
    }

    /// <summary>
    /// Where the write speed fell to less than half of its starting level for good (3 s and more): the end of the
    /// fast (SLC) cache. The starting level is the highest 3-sample median of the first quarter of the run (the cache
    /// phase can be over within a few samples on a nearly full drive, so no average of the start would do).
    /// </summary>
    internal static SlcCacheEstimate EstimateCache(IReadOnlyList<DiskSample> writes)
    {
        var s = writes.Where(x => x.Mbps > 0).ToList();
        if (s.Count < 4) return new SlcCacheEstimate { BeforeMbps = s.Count > 0 ? Math.Round(Median(s.Select(x => x.Mbps)), 1) : null };
        var smooth = s.Select((_, i) => Median(s.Skip(Math.Max(0, i - 1)).Take(3).Select(x => x.Mbps))).ToList();
        int head = Math.Max(3, s.Count / 4);
        double peak = smooth.Take(head).Max();
        int from = smooth.IndexOf(peak) + 1;
        const int hold = 6;
        for (int i = from; i + hold <= s.Count; i++)
        {
            if (!Enumerable.Range(i, hold).All(k => smooth[k] < peak * 0.5)) continue;
            return new SlcCacheEstimate
            {
                Exhausted = true,
                CacheBytes = s[i - 1].Bytes,
                BeforeMbps = Math.Round(Median(s.Take(i).Select(x => x.Mbps)), 1),
                AfterMbps = Math.Round(Median(s.Skip(i).Select(x => x.Mbps)), 1),
            };
        }
        return new SlcCacheEstimate { Exhausted = false, BeforeMbps = Math.Round(Median(s.Select(x => x.Mbps)), 1) };
    }

    private static double Median(IEnumerable<double> values)
    {
        var v = values.Order().ToArray();
        if (v.Length == 0) return 0;
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    // ================================================================== samples and status

    private void Sample()
    {
        lock (_lock)
        {
            long now = _clock.ElapsedTicks;
            long bytes = Interlocked.Read(ref _phaseBytes);
            if (_sampledSeq != _phaseSeq)
            {
                _sampledSeq = _phaseSeq;
                _sampledBytes = 0;
            }
            double seconds = (now - _lastSampleTicks) / (double)Stopwatch.Frequency;
            if (seconds < 0.05) return;
            double mbps = Math.Max(0, bytes - _sampledBytes) / seconds / 1e6;
            _sampledBytes = bytes;
            _lastSampleTicks = now;
            if (_r.Phase == DiskTestPhases.Done) return;
            _timeline.Add(new DiskSample((long)_clock.Elapsed.TotalMilliseconds, _r.Phase, bytes, Math.Round(mbps, 1), _temperature));
        }
    }

    /// <summary>Thread-safe copy of the current state; the timeline from index <paramref name="since"/>.</summary>
    public DiskTestReport Snapshot(int since = 0)
    {
        lock (_lock)
        {
            var r = new DiskTestReport
            {
                Id = _r.Id, Mode = _r.Mode, State = _r.State, Phase = _r.Phase, StopReason = _r.StopReason,
                StartedAt = _r.StartedAt, FinishedAt = _r.FinishedAt, ElapsedMs = (long)_clock.Elapsed.TotalMilliseconds,
                AgentVersion = _r.AgentVersion, Target = _r.Target, Link = _r.Link, FileBytes = _r.FileBytes, Current = _r.Current,
                Results = [.. _r.Results], WrittenBytes = _r.WrittenBytes, VerifiedBytes = _r.VerifiedBytes, VerifyErrors = _r.VerifyErrors,
                Cache = _r.Cache, Limitations = [.. _r.Limitations], Error = _r.Error,
            };
            r.Progress = _r.State == DiskTestStates.Running
                ? Math.Round(_progressFrom + (_progressTo - _progressFrom) * Math.Clamp(_phaseProgress?.Invoke() ?? 0, 0, 1), 3)
                : _r.Progress;
            since = Math.Clamp(since, 0, _timeline.Count);
            r.Timeline = _timeline.GetRange(since, _timeline.Count - since);
            r.TimelineFrom = since;
            r.TimelineTotal = _timeline.Count;
            var temps = _timeline.Where(x => x.TemperatureC is not null).Select(x => x.TemperatureC!.Value).ToList();
            r.Summary = new DiskTestSummary
            {
                MaxTemperatureC = temps.Count > 0 ? temps.Max() : null,
                AvgWriteMbps = _r.Summary.AvgWriteMbps,
                AvgReadMbps = _r.Summary.AvgReadMbps,
                SeqReadPercentOfLink = _r.Results.FirstOrDefault(x => x.Test == "seq1m_q8t1" && x.Op == "read") is { } seq && _r.Link?.CurrentMbps is > 0
                    ? Math.Round(seq.Mbps / _r.Link.CurrentMbps.Value * 100, 1) : null,
            };
            return r;
        }
    }
}
