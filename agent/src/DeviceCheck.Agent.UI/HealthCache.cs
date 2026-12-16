using DeviceCheck.Agent.Monitoring.Core;

namespace DeviceCheck.Agent.UI;

/// <summary>
/// Health report for the local API and the tray watcher: one sample at a time, reused for <see cref="MaxAge"/> so
/// that page reloads never turn into frequent SMART queries. Kept in memory only.
/// </summary>
internal sealed class HealthCache<TReport>(IHealthMonitor<TReport> monitor, Func<TReport, string> serialize, TimeSpan maxAge)
    where TReport : class
{
    public TimeSpan MaxAge { get; } = maxAge;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, TReport Report, string Json)? _last;

    public async Task<(TReport Report, string Json)> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_last is { } l && DateTimeOffset.UtcNow - l.At < MaxAge) return (l.Report, l.Json);
            var report = await monitor.SampleAsync(SampleKind.Full, ct).ConfigureAwait(false);
            var json = serialize(report);
            _last = (DateTimeOffset.UtcNow, report, json);
            return (report, json);
        }
        finally { _gate.Release(); }
    }

    public async Task<string> GetJsonAsync(CancellationToken ct) => (await GetAsync(ct).ConfigureAwait(false)).Json;
}
