using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DeviceCheck.Agent.Benchmarks.Cpu;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// Logical processors in Windows order (group, then number: the order of the performance counters) with the physical
/// core and efficiency class of each, from GetLogicalProcessorInformationEx; pinning through SetThreadGroupAffinity.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WindowsCpuTopology : ICpuTopology
{
    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity { public nuint Mask; public ushort Group; public ushort R0, R1, R2; }

    public IReadOnlyList<LogicalCpu> Processors()
    {
        uint len = 0;
        Native.GetLogicalProcessorInformationEx(0 /* RelationProcessorCore */, null, ref len);
        if (len == 0) return [];
        var buf = new byte[len];
        if (!Native.GetLogicalProcessorInformationEx(0, buf, ref len)) return [];

        var list = new List<(int Group, int Number, int Core, int Eff)>();
        int off = 0, core = 0;
        while (off + 8 <= len)
        {
            int size = BitConverter.ToInt32(buf, off + 4);
            if (size <= 0) break;
            int body = off + 8;
            // PROCESSOR_RELATIONSHIP: Flags(1) EfficiencyClass(1) Reserved(20) GroupCount(2) GroupMask[GroupCount](16 each)
            int eff = buf[body + 1];
            int groups = BitConverter.ToUInt16(buf, body + 22);
            for (int g = 0; g < groups; g++)
            {
                ulong mask = BitConverter.ToUInt64(buf, body + 24 + g * 16);
                int group = BitConverter.ToUInt16(buf, body + 24 + g * 16 + 8);
                while (mask != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(mask);
                    list.Add((group, bit, core, eff));
                    mask &= mask - 1;
                }
            }
            core++;
            off += size;
        }
        return list.OrderBy(x => x.Group).ThenBy(x => x.Number)
            .Select((x, i) => new LogicalCpu(i, x.Group, x.Number, x.Core, x.Eff)).ToList();
    }

    public void Pin(LogicalCpu cpu)
    {
        var a = new GroupAffinity { Mask = (nuint)(1UL << cpu.Number), Group = (ushort)cpu.Group };
        if (!SetThreadGroupAffinity(GetCurrentThread(), &a, null))
            throw new InvalidOperationException($"SetThreadGroupAffinity: {Marshal.GetLastPInvokeError()}");
    }

    public bool? OnBattery()
    {
        try { return GetSystemPowerStatus(out var s) ? s.AcLineStatus == 0 : null; }
        catch (Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus { public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadGroupAffinity(IntPtr thread, GroupAffinity* affinity, GroupAffinity* previous);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
