using System.ComponentModel;
using System.Diagnostics;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Windows;

namespace DeviceCheck.Agent.UI;

/// <summary>
/// Current memory timings for the dashboard. The tray app never runs elevated: on request it starts itself with
/// <c>--read-memory-timings</c> through UAC, the helper reads the memory controller via PawnIO, writes the result to
/// this user's temp folder and exits. The last good result is applied to every hardware report of this run.
/// </summary>
internal sealed class MemoryTimingsService
{
    public const string HelperArgument = "--read-memory-timings";
    private const int ErrorCancelled = 1223; // the user declined the UAC prompt

    private readonly SemaphoreSlim _gate = new(1, 1);
    private MemoryTimingsResult? _last;

    public MemoryTimingsResult? Last => _last;

    public static string ResultFolder => Path.Combine(Path.GetTempPath(), "DeviceCheckAgent");

    public async Task<MemoryTimingsResult> ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_last is { Status: "ok" } ok) return ok;
            var result = MemoryTimingsReader.Precheck() ?? await RunHelperAsync(ct).ConfigureAwait(false);
            if (result.Status == "ok") _last = result;
            return result;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Puts the last good timings into a report (each new scan starts with "driver_required").</summary>
    public void Apply(HardwareReport? report)
    {
        if (report is not null && _last is { Status: "ok" } r) report.Memory.Timings = r.Timings;
    }

    private static async Task<MemoryTimingsResult> RunHelperAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(ResultFolder);
        var path = Path.Combine(ResultFolder, $"timings-{Guid.NewGuid():N}.json");
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{HelperArgument} \"{path}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (p is null) return new MemoryTimingsResult { Status = "failed", Detail = "helper did not start" };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (!File.Exists(path)) return new MemoryTimingsResult { Status = "failed", Detail = $"helper exit code {p.ExitCode}" };
            return ReportJson.DeserializeMemoryTimings(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false))
                   ?? new MemoryTimingsResult { Status = "failed", Detail = "empty result" };
        }
        catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
        {
            return new MemoryTimingsResult { Status = "elevation_cancelled" };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new MemoryTimingsResult { Status = "failed", Detail = "helper timed out" };
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The elevated side: reads the timings and writes them to <paramref name="outFile"/>, which must be a
    /// timings-*.json file directly in this user's agent temp folder (an elevated process never writes elsewhere).
    /// </summary>
    public static int RunHelper(string outFile)
    {
        var full = Path.GetFullPath(outFile);
        var name = Path.GetFileName(full);
        if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(ResultFolder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            || !name.StartsWith("timings-", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal))
            return 2;
        var result = MemoryTimingsReader.ReadThisMachine();
        File.WriteAllText(full, ReportJson.Serialize(result, indented: false), new System.Text.UTF8Encoding(false));
        return 0;
    }
}
