using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DeviceCheck.Agent.Benchmarks.Disk;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// PCIe link of a drive's controller: from the disk's device instance up the device tree to the first PCI device
/// (the NVMe controller), then its DEVPKEY_PciDevice_Current/MaxLinkSpeed/Width properties (what Device Manager shows
/// under "Details"). No administrator rights needed. Null when there is no PCI parent or the properties are missing.
/// </summary>
[SupportedOSPlatform("windows")]
public static unsafe class PcieLinkReader
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey { public Guid Fmtid; public uint Pid; }

    private static readonly Guid PciDevice = new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");
    private const uint CurrentLinkSpeed = 9, CurrentLinkWidth = 10, MaxLinkSpeed = 11, MaxLinkWidth = 12;

    /// <param name="instanceId">Device instance id of the disk, e.g. Win32_DiskDrive.PNPDeviceID.</param>
    public static PcieLinkInfo? ForDiskInstance(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out uint node, instanceId, 0) != 0) return null;
            for (int depth = 0; depth < 6; depth++)
            {
                if (CM_Get_Parent(out uint parent, node, 0) != 0) return null;
                node = parent;
                if (!(DeviceId(node)?.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ?? false)) continue;
                int? curSpeed = UInt(node, CurrentLinkSpeed), curWidth = UInt(node, CurrentLinkWidth);
                int? maxSpeed = UInt(node, MaxLinkSpeed), maxWidth = UInt(node, MaxLinkWidth);
                if (curSpeed is null && curWidth is null) return null;
                return PcieLinkInfo.Of(curSpeed, curWidth, maxSpeed, maxWidth);
            }
            return null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private static string? DeviceId(uint node)
    {
        var buf = new char[512];
        fixed (char* p = buf)
            return CM_Get_Device_IDW(node, p, (uint)buf.Length, 0) == 0 ? new string(p) : null;
    }

    private static int? UInt(uint node, uint pid)
    {
        var key = new DevPropKey { Fmtid = PciDevice, Pid = pid };
        uint value = 0, size = 4;
        return CM_Get_DevNode_PropertyW(node, &key, out uint type, (byte*)&value, ref size, 0) == 0 && type == 7 /* DEVPROP_TYPE_UINT32 */ && size == 4
            ? (int)value : null;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint node, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parent, uint node, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint node, char* buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint node, DevPropKey* key, out uint type, byte* buffer, ref uint size, uint flags);
}
