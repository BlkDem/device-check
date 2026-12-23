using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace DeviceCheck.Agent.Windows;

/// <summary>Physical disks under a drive letter (IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS on a query-only handle).</summary>
[SupportedOSPlatform("windows")]
public static class VolumeDisks
{
    public static IReadOnlyList<int> DiskNumbers(char letter)
    {
        const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        using var h = CreateFileW($@"\\.\{char.ToUpperInvariant(letter)}:", 0, 3 /* share read | write */, 0, 3 /* OPEN_EXISTING */, 0, 0);
        if (h.IsInvalid) return [];
        // VOLUME_DISK_EXTENTS: NumberOfDiskExtents (DWORD) + padding, then DISK_EXTENT[] { DiskNumber (DWORD) + padding, StartingOffset, ExtentLength } = 24 bytes each.
        var buf = new byte[8 + 24 * 16];
        if (!DeviceIoControl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, 0, 0, buf, buf.Length, out int returned, 0) || returned < 8) return [];
        int count = BitConverter.ToInt32(buf, 0);
        return Enumerable.Range(0, Math.Min(count, 16)).Select(i => BitConverter.ToInt32(buf, 8 + i * 24)).Distinct().ToList();
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint inBuffer, int inSize, byte[] outBuffer, int outSize, out int returned, nint overlapped);
}
