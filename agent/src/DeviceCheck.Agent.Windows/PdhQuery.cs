using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// Performance counters (PDH) by their English names, so the paths work on any Windows display language.
/// Wildcard instances are expanded on every collection: processes that start using the GPU later are counted too.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class PdhQuery : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_FMT_NOCAP100 = 0x00008000;
    private const int PDH_MORE_DATA = unchecked((int)0x800007D2);
    private const uint PDH_CSTATUS_VALID_DATA = 0, PDH_CSTATUS_NEW_DATA = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct FmtCounterValueItem
    {
        public IntPtr Name;
        public uint CStatus;
        public double Value; // the union of PDH_FMT_COUNTERVALUE, read as a double (PDH_FMT_DOUBLE)
    }

    private IntPtr _query;
    private readonly Dictionary<string, IntPtr> _counters = [];

    public PdhQuery()
    {
        int s = PdhOpenQueryW(null, IntPtr.Zero, out _query);
        if (s != 0) throw new InvalidOperationException($"PdhOpenQuery: 0x{s:X8}");
    }

    /// <summary>Adds a counter; false when this Windows does not have it (e.g. no GPU counters on old builds).</summary>
    public bool TryAdd(string key, string englishPath)
    {
        if (PdhAddEnglishCounterW(_query, englishPath, IntPtr.Zero, out var counter) != 0) return false;
        _counters[key] = counter;
        return true;
    }

    public bool Has(string key) => _counters.ContainsKey(key);

    public bool Collect() => PdhCollectQueryData(_query) == 0;

    /// <summary>Instance name → value of the last collection; empty when the counter has no valid data yet.</summary>
    public List<(string Instance, double Value)> Values(string key)
    {
        var list = new List<(string, double)>();
        if (!_counters.TryGetValue(key, out var counter)) return list;
        uint size = 0;
        int s = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out uint count, IntPtr.Zero);
        if (s != PDH_MORE_DATA || size == 0) return list;
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            s = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out count, buf);
            if (s != 0) return list;
            var items = (FmtCounterValueItem*)buf;
            for (int i = 0; i < count; i++)
            {
                if (items[i].CStatus is not (PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA)) continue;
                var name = Marshal.PtrToStringUni(items[i].Name);
                if (name is not null && double.IsFinite(items[i].Value)) list.Add((name, items[i].Value));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    public void Dispose()
    {
        if (_query == IntPtr.Zero) return;
        PdhCloseQuery(_query);
        _query = IntPtr.Zero;
        _counters.Clear();
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(IntPtr query);
}
