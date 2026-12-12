using DeviceCheck.Agent.Benchmarks;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;

namespace DeviceCheck.Agent.UI;

/// <summary>
/// Memory benchmark for the local API: one run at a time (concurrent requests join it), last result kept in memory.
/// The memory configuration for the theoretical peak comes from the latest hardware report.
/// </summary>
internal sealed class MemoryBenchmarkService(Func<MemorySection?> memory, Func<MemoryBenchmark> create)
{
    private readonly object _lock = new();
    private Task<string>? _running;
    private string? _last;

    public string? Latest { get { lock (_lock) return _last; } }

    public Task<string> RunJsonAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_running is { IsCompleted: false }) return _running.WaitAsync(ct);
            _running = RunAsync(ct);
            return _running;
        }
    }

    private async Task<string> RunAsync(CancellationToken ct)
    {
        var report = await create().RunAsync(memory(), null, ct).ConfigureAwait(false);
        var json = ReportJson.Serialize(report, indented: false);
        lock (_lock) _last = json;
        return json;
    }
}
