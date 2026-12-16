using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DeviceCheck.Agent.Monitoring.Core;
using Microsoft.Win32.SafeHandles;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// Batteries through the battery class driver: SetupAPI enumerates GUID_DEVICE_BATTERY interfaces, then
/// IOCTL_BATTERY_QUERY_INFORMATION / IOCTL_BATTERY_QUERY_STATUS (read access only), as powercfg /batteryreport does.
/// Works for standard users, unlike root\wmi BatteryStaticData (the design capacity), which fails without admin.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BatterySource : IBatterySource
{
    private static readonly Guid GuidDeviceBattery = new("72631e54-78a4-11d0-bcf7-00aa00b7b32a");

    // CTL_CODE(FILE_DEVICE_BATTERY = 0x29, function, METHOD_BUFFERED, FILE_READ_ACCESS)
    private const uint IOCTL_BATTERY_QUERY_TAG = 0x294040;
    private const uint IOCTL_BATTERY_QUERY_INFORMATION = 0x294044;
    private const uint IOCTL_BATTERY_QUERY_STATUS = 0x29404C;

    // BATTERY_QUERY_INFORMATION_LEVEL
    private const int BatteryInformation = 0;
    private const int BatteryDeviceName = 4;
    private const int BatteryManufactureName = 6;

    private const uint BATTERY_CAPACITY_RELATIVE = 0x40000000;
    private const uint Unknown = 0xFFFFFFFF;

    public IReadOnlyList<BatteryData> Batteries()
    {
        var list = new List<BatteryData>();
        foreach (var path in DevicePaths())
        {
            using var h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
            if (h.IsInvalid) continue;
            var tagBuf = new byte[4];
            if (!Ioctl(h, IOCTL_BATTERY_QUERY_TAG, new byte[4], tagBuf, out _)) continue; // no battery in this slot
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(tagBuf);
            if (tag == 0) continue;

            var info = new byte[36];
            if (!Ioctl(h, IOCTL_BATTERY_QUERY_INFORMATION, InfoQuery(tag, BatteryInformation), info, out int got) || got < 36) continue;
            uint caps = BinaryPrimitives.ReadUInt32LittleEndian(info);
            string chemistry = System.Text.Encoding.ASCII.GetString(info, 8, 4).TrimEnd('\0', ' ');
            uint design = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(12));
            uint full = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(16));
            uint cycles = BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(32));

            // BATTERY_WAIT_STATUS with Timeout 0: return the current status at once.
            var wait = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(wait, tag);
            var status = new byte[16];
            bool hasStatus = Ioctl(h, IOCTL_BATTERY_QUERY_STATUS, wait, status, out int sgot) && sgot >= 16;
            uint power = BinaryPrimitives.ReadUInt32LittleEndian(status);
            uint capacity = BinaryPrimitives.ReadUInt32LittleEndian(status.AsSpan(4));
            uint voltage = BinaryPrimitives.ReadUInt32LittleEndian(status.AsSpan(8));
            int rate = BinaryPrimitives.ReadInt32LittleEndian(status.AsSpan(12));

            list.Add(new BatteryData(
                DevicePath: path,
                Name: QueryString(h, tag, BatteryDeviceName),
                Manufacturer: QueryString(h, tag, BatteryManufactureName),
                Chemistry: Chemistry(chemistry),
                DesignCapacityMwh: Known(design),
                FullChargeCapacityMwh: Known(full),
                CycleCount: cycles,
                RelativeCapacity: (caps & BATTERY_CAPACITY_RELATIVE) != 0,
                RemainingCapacityMwh: hasStatus ? Known(capacity) : null,
                RateMw: hasStatus && rate != int.MinValue ? rate : null,       // BATTERY_UNKNOWN_RATE
                VoltageMv: hasStatus ? Known(voltage) : null,
                PowerOnline: hasStatus ? (power & 1) != 0 : null,
                Charging: hasStatus ? (power & 4) != 0 : null,
                Discharging: hasStatus ? (power & 2) != 0 : null));
        }
        return list;
    }

    private static long? Known(uint v) => v == Unknown ? null : v;

    internal static string Chemistry(string raw) => raw.ToUpperInvariant() switch
    {
        "LION" or "LI-I" or "LIIO" or "LI I" or "LI" => "li_ion",
        "LIP" or "LIPO" or "LI-P" => "li_polymer",
        "NIMH" => "nimh",
        "NICD" => "nicd",
        "PBAC" => "lead_acid",
        "RAM" => "rechargeable_alkaline",
        "" => "unknown",
        _ => raw,
    };

    private static byte[] InfoQuery(uint tag, int level)
    {
        var q = new byte[12]; // BatteryTag, InformationLevel, AtRate
        BinaryPrimitives.WriteUInt32LittleEndian(q, tag);
        BinaryPrimitives.WriteInt32LittleEndian(q.AsSpan(4), level);
        return q;
    }

    private static string? QueryString(SafeFileHandle h, uint tag, int level)
    {
        var buf = new byte[512];
        if (!Ioctl(h, IOCTL_BATTERY_QUERY_INFORMATION, InfoQuery(tag, level), buf, out int got) || got < 2) return null;
        var s = System.Text.Encoding.Unicode.GetString(buf, 0, got & ~1);
        int nul = s.IndexOf('\0');
        s = (nul >= 0 ? s[..nul] : s).Trim();
        return s.Length == 0 ? null : s;
    }

    private static bool Ioctl(SafeFileHandle h, uint code, byte[] input, byte[] output, out int returned) =>
        DeviceIoControl(h, code, input, input.Length, output, output.Length, out returned, 0);

    private static List<string> DevicePaths()
    {
        var paths = new List<string>();
        var guid = GuidDeviceBattery;
        var set = SetupDiGetClassDevsW(ref guid, 0, 0, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == -1) return paths;
        try
        {
            for (uint i = 0; i < 16; i++)
            {
                var did = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, 0, ref guid, i, ref did)) break;
                SetupDiGetDeviceInterfaceDetailW(set, ref did, 0, 0, out int size, 0);
                if (size <= 0) continue;
                var detail = Marshal.AllocHGlobal(size);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize: 8 on 64-bit (DWORD + WCHAR[1], aligned), 6 on 32-bit.
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetailW(set, ref did, detail, size, out _, 0) && Marshal.PtrToStringUni(detail + 4) is { Length: > 0 } p)
                        paths.Add(p);
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return paths;
    }

    private const uint DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;
    private const uint GENERIC_READ = 0x80000000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public nint Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint SetupDiGetClassDevsW(ref Guid classGuid, nint enumerator, nint parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(nint set, nint devInfo, ref Guid guid, uint index, ref SP_DEVICE_INTERFACE_DATA data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(nint set, ref SP_DEVICE_INTERFACE_DATA data, nint detail, int detailSize, out int requiredSize, nint devInfo);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint set);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] inBuffer, int inSize, byte[] outBuffer, int outSize, out int returned, nint overlapped);
}
