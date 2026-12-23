using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using DeviceCheck.Agent.Monitoring.Sensors;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// GPU temperature, clocks, voltage, fan and power through the WDDM kernel thunks (D3DKMTQueryAdapterInfo with
/// ADAPTERPERFDATA / NODEPERFDATA, WDDM 2.4+: the source of Task Manager's GPU temperature), load and memory use from
/// the GPU performance counters. No administrator rights, no vendor libraries. A driver that does not report a value
/// leaves it at zero, which is shown as "not reported".
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class GpuSensorSource : IGpuSensorSource
{
    private const int KMTQAITYPE_NODEPERFDATA = 61, KMTQAITYPE_ADAPTERPERFDATA = 62, KMTQAITYPE_ADAPTERPERFDATA_CAPS = 63;

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterPerfData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PCIEBandwidth;
        public uint FanRPM;
        /// <summary>Tenths of a percent.</summary>
        public uint Power;
        /// <summary>Tenths of a degree Celsius.</summary>
        public uint Temperature;
        public byte PowerStateOverride;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterPerfDataCaps
    {
        public uint PhysicalAdapterIndex;
        public ulong MaxMemoryBandwidth, MaxPCIEBandwidth;
        public uint MaxFanRPM, TemperatureMax, TemperatureWarning;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NodePerfData
    {
        public uint NodeOrdinal, PhysicalAdapterIndex;
        public ulong Frequency, MaxFrequency, MaxFrequencyOC;
        public uint Voltage, VoltageMax, VoltageMaxOC;
        public ulong MaxTransitionLatency;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo { public uint hAdapter; public int Type; public void* pPrivateDriverData; public uint PrivateDriverDataSize; }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapterFromLuid { public uint LowPart; public int HighPart; public uint hAdapter; }

    private sealed record Adapter(ulong Luid, string Name, uint VendorId, uint Handle, AdapterPerfDataCaps Caps, int Node);

    private readonly List<Adapter> _adapters = [];
    private readonly PdhQuery? _pdh;

    public GpuSensorSource()
    {
        foreach (var (name, vendor, luid) in GraphicsSource.HardwareAdapters())
        {
            var open = new OpenAdapterFromLuid { LowPart = (uint)luid, HighPart = (int)(luid >> 32) };
            if (D3DKMTOpenAdapterFromLuid(&open) != 0) continue;
            var caps = new AdapterPerfDataCaps();
            if (Query(open.hAdapter, KMTQAITYPE_ADAPTERPERFDATA_CAPS, &caps, sizeof(AdapterPerfDataCaps)) != 0) caps = default;
            _adapters.Add(new Adapter(luid, name, vendor, open.hAdapter, caps, ClockNode(open.hAdapter)));
        }
        try
        {
            _pdh = new PdhQuery();
            _pdh.TryAdd("engine", @"\GPU Engine(*)\Utilization Percentage");
            _pdh.TryAdd("dedicated", @"\GPU Adapter Memory(*)\Dedicated Usage");
            _pdh.TryAdd("shared", @"\GPU Adapter Memory(*)\Shared Usage");
            _pdh.Collect();
        }
        catch (InvalidOperationException) { _pdh = null; }
    }

    /// <summary>The first engine node that reports a clock (the 3D engine on the drivers seen so far).</summary>
    private static int ClockNode(uint handle)
    {
        for (int n = 0; n < 16; n++)
        {
            var np = new NodePerfData { NodeOrdinal = (uint)n };
            if (Query(handle, KMTQAITYPE_NODEPERFDATA, &np, sizeof(NodePerfData)) != 0) break;
            if (np.MaxFrequency > 0 || np.Frequency > 0) return n;
        }
        return -1;
    }

    public IReadOnlyList<GpuSample> Sample()
    {
        Dictionary<ulong, double> load = [];
        Dictionary<ulong, long> dedicated = [], shared = [];
        if (_pdh?.Collect() == true)
        {
            load = EngineLoad(_pdh.Values("engine"));
            dedicated = MemoryUse(_pdh.Values("dedicated"));
            shared = MemoryUse(_pdh.Values("shared"));
        }

        var list = new List<GpuSample>();
        foreach (var a in _adapters)
        {
            var pd = new AdapterPerfData();
            bool perf = Query(a.Handle, KMTQAITYPE_ADAPTERPERFDATA, &pd, sizeof(AdapterPerfData)) == 0;
            var np = new NodePerfData { NodeOrdinal = (uint)Math.Max(a.Node, 0) };
            bool node = a.Node >= 0 && Query(a.Handle, KMTQAITYPE_NODEPERFDATA, &np, sizeof(NodePerfData)) == 0;
            list.Add(new GpuSample(
                a.Luid, a.Name, a.VendorId,
                load.TryGetValue(a.Luid, out var l) ? l : _pdh?.Has("engine") == true ? 0 : null,
                perf ? pd.Temperature / 10.0 : null,
                a.Caps.TemperatureMax > 0 ? a.Caps.TemperatureMax / 10.0 : null,
                node ? Mhz(np.Frequency) : null,
                node ? Mhz(np.MaxFrequency) : null,
                perf ? Mhz(pd.MemoryFrequency) : null,
                perf ? Mhz(pd.MaxMemoryFrequency) : null,
                node && np.Voltage > 0 ? (int)np.Voltage : null,
                perf ? pd.Power / 10.0 : null,
                // An adapter without a fan (integrated) reports 0 and no maximum; 0 with a known maximum is a stopped fan.
                perf && (pd.FanRPM > 0 || a.Caps.MaxFanRPM > 0) ? (int)pd.FanRPM : null,
                dedicated.TryGetValue(a.Luid, out var d) ? d : null,
                shared.TryGetValue(a.Luid, out var s) ? s : null));
        }
        return list;
    }

    private static int? Mhz(ulong hz) => hz > 0 ? (int)Math.Round(hz / 1e6) : null;

    /// <summary>Task Manager's GPU load: per engine, the sum over processes; per adapter, the busiest engine.</summary>
    internal static Dictionary<ulong, double> EngineLoad(IEnumerable<(string Instance, double Value)> values)
    {
        var perEngine = new Dictionary<(ulong Luid, int Phys, int Eng), double>();
        foreach (var (inst, v) in values)
        {
            var m = EngineRx().Match(inst);
            if (!m.Success) continue;
            var key = (Luid(m), int.Parse(m.Groups["phys"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["eng"].Value, CultureInfo.InvariantCulture));
            perEngine[key] = perEngine.GetValueOrDefault(key) + v;
        }
        return perEngine.GroupBy(e => e.Key.Luid).ToDictionary(g => g.Key, g => Math.Min(100, g.Max(e => e.Value)));
    }

    /// <summary>Bytes in use per adapter (summed over physical adapters of a linked adapter).</summary>
    internal static Dictionary<ulong, long> MemoryUse(IEnumerable<(string Instance, double Value)> values)
    {
        var map = new Dictionary<ulong, long>();
        foreach (var (inst, v) in values)
        {
            var m = AdapterRx().Match(inst);
            if (m.Success) map[Luid(m)] = map.GetValueOrDefault(Luid(m)) + (long)v;
        }
        return map;
    }

    private static ulong Luid(Match m) =>
        (ulong.Parse(m.Groups["hi"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) << 32)
        | ulong.Parse(m.Groups["lo"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"luid_0x(?<hi>[0-9A-Fa-f]{8})_0x(?<lo>[0-9A-Fa-f]{8})_phys_(?<phys>\d+)_eng_(?<eng>\d+)_engtype_", RegexOptions.CultureInvariant)]
    private static partial Regex EngineRx();

    [GeneratedRegex(@"luid_0x(?<hi>[0-9A-Fa-f]{8})_0x(?<lo>[0-9A-Fa-f]{8})_phys_\d+", RegexOptions.CultureInvariant)]
    private static partial Regex AdapterRx();

    private static int Query(uint handle, int type, void* data, int size)
    {
        var q = new QueryAdapterInfo { hAdapter = handle, Type = type, pPrivateDriverData = data, PrivateDriverDataSize = (uint)size };
        try { return D3DKMTQueryAdapterInfo(&q); }
        catch (EntryPointNotFoundException) { return -1; }
    }

    public void Dispose()
    {
        foreach (var a in _adapters)
        {
            uint h = a.Handle;
            D3DKMTCloseAdapter(&h);
        }
        _adapters.Clear();
        _pdh?.Dispose();
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTOpenAdapterFromLuid(OpenAdapterFromLuid* open);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(QueryAdapterInfo* query);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(uint* close);
}
