using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DeviceCheck.Agent.Monitoring.Sensors;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// Per-processor load and effective clock without administrator rights: "% Processor Time" (busy time — 100 % when
/// every thread is busy, unlike "% Processor Utility", which also scales by the clock) and "% Processor Performance"
/// (actual vs nominal clock, from the APERF/MPERF counters Windows reads itself) times the nominal clock from the power
/// manager, as Task Manager computes its "Speed".
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CpuSensorSource : ICpuSensorSource
{
    private readonly PdhQuery _pdh = new();
    private readonly int[] _nominal;

    public CpuSensorSource()
    {
        if (!_pdh.TryAdd("load", @"\Processor Information(*)\% Processor Time")
            | !_pdh.TryAdd("perf", @"\Processor Information(*)\% Processor Performance"))
        {
            _pdh.Dispose();
            throw new InvalidOperationException("processor performance counters are not available");
        }
        _nominal = NominalMhz();
        _pdh.Collect();
    }

    public CpuSample? Sample()
    {
        if (!_pdh.Collect()) return null;
        var load = Parse(_pdh.Values("load"));
        var perf = Parse(_pdh.Values("perf"));
        if (perf.Threads.Count == 0) return null;

        var order = perf.Threads.Keys.Order().ToList();
        int fallback = _nominal.Length > 0 ? _nominal.Max() : 0;
        var threads = order.Select((k, i) => new CpuThreadSample(i, k.Group, k.Number,
            load.Threads.GetValueOrDefault(k), perf.Threads[k], i < _nominal.Length && _nominal[i] > 0 ? _nominal[i] : fallback)).ToList();
        return new CpuSample(load.Total, perf.Total, threads);
    }

    /// <summary>"0,5" → (group 0, number 5); "0,_Total" and "_Total" → total.</summary>
    internal static (double? Total, Dictionary<(int Group, int Number), double> Threads) Parse(IEnumerable<(string Instance, double Value)> values)
    {
        double? total = null;
        var threads = new Dictionary<(int, int), double>();
        foreach (var (inst, v) in values)
        {
            if (inst == "_Total") { total = v; continue; }
            var comma = inst.IndexOf(',');
            if (comma <= 0) continue;
            if (!int.TryParse(inst.AsSpan(0, comma), NumberStyles.None, CultureInfo.InvariantCulture, out int g)) continue;
            if (!int.TryParse(inst.AsSpan(comma + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int n)) continue; // "0,_Total"
            threads[(g, n)] = v;
        }
        return (total, threads);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation { public uint Number, MaxMhz, CurrentMhz, MhzLimit, MaxIdleState, CurrentIdleState; }

    /// <summary>Nominal clock of every logical processor (ProcessorInformation.MaxMhz), in Windows processor order.</summary>
    private static int[] NominalMhz()
    {
        int n = Environment.ProcessorCount;
        var info = new ProcessorPowerInformation[n];
        try
        {
            if (CallNtPowerInformation(11 /* ProcessorInformation */, IntPtr.Zero, 0, info, (uint)(n * Marshal.SizeOf<ProcessorPowerInformation>())) != 0) return [];
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return []; }
        return info.Select(i => (int)i.MaxMhz).ToArray();
    }

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(int level, IntPtr input, uint inputLength, [Out] ProcessorPowerInformation[] output, uint outputLength);

    public void Dispose() => _pdh.Dispose();
}
