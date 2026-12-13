using System.Runtime.InteropServices;
using DeviceCheck.Agent.Core.Sources;
using Microsoft.Win32;

namespace DeviceCheck.Agent.Windows;

/// <summary>Why the PawnIO driver cannot be used: maps to the status codes of MemoryTimingsResult.</summary>
public sealed class PawnIoException(string code, string message) : Exception(message)
{
    /// <summary>pawnio_not_installed | requires_admin | failed</summary>
    public string Code { get; } = code;
}

/// <summary>
/// PawnIO executor (https://pawnio.eu/): a signed kernel driver that runs signed, sandboxed modules. The agent never
/// installs it; it is used only when present, from an elevated process the user started for that purpose.
/// PawnIOLib.dll is loaded from the driver's install folder by full path (Program Files: admin-writable only).
/// </summary>
public sealed class PawnIo : IDisposable
{
    private delegate int OpenFn(out IntPtr handle);
    private delegate int LoadFn(IntPtr handle, byte[] blob, nuint size);
    private delegate int ExecuteFn(IntPtr handle, [MarshalAs(UnmanagedType.LPStr)] string name,
        ulong[] input, nuint inSize, ulong[] output, nuint outSize, out nuint returned);
    private delegate int CloseFn(IntPtr handle);

    private readonly IntPtr _lib;
    private readonly ExecuteFn _execute;
    private readonly CloseFn _close;
    private IntPtr _handle;

    private PawnIo(IntPtr lib, IntPtr handle, ExecuteFn execute, CloseFn close)
    {
        _lib = lib;
        _handle = handle;
        _execute = execute;
        _close = close;
    }

    /// <summary>Install folder of the PawnIO driver, or null when it is not installed.</summary>
    public static string? InstallFolder()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (k?.GetValue("InstallLocation") is string dir && File.Exists(Path.Combine(dir, "PawnIOLib.dll"))) return dir;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO");
        return File.Exists(Path.Combine(fallback, "PawnIOLib.dll")) ? fallback : null;
    }

    public static bool IsInstalled => InstallFolder() is not null;

    /// <summary>Opens the driver and loads a signed module.</summary>
    public static PawnIo Open(byte[] module)
    {
        var dir = InstallFolder() ?? throw new PawnIoException("pawnio_not_installed", "PawnIO is not installed");
        IntPtr lib = NativeLibrary.Load(Path.Combine(dir, "PawnIOLib.dll"));
        try
        {
            T Fn<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, name));
            var open = Fn<OpenFn>("pawnio_open");
            var load = Fn<LoadFn>("pawnio_load");
            var close = Fn<CloseFn>("pawnio_close");
            int hr = open(out var handle);
            if (hr < 0)
                throw new PawnIoException(hr == unchecked((int)0x80070005) ? "requires_admin" : "failed", $"pawnio_open: 0x{hr:X8}");
            hr = load(handle, module, (nuint)module.Length);
            if (hr < 0)
            {
                close(handle);
                // A module refuses to load on CPUs it does not support (e.g. AMDFamily17 on Intel).
                throw new PawnIoException(hr == unchecked((int)0x80070032) ? "unsupported_platform" : "failed", $"pawnio_load: 0x{hr:X8}");
            }
            return new PawnIo(lib, handle, Fn<ExecuteFn>("pawnio_execute"), close);
        }
        catch
        {
            NativeLibrary.Free(lib);
            throw;
        }
    }

    public ulong[] Execute(string function, ulong[] input, int outputCount)
    {
        var output = new ulong[outputCount];
        int hr = _execute(_handle, function, input, (nuint)input.Length, output, (nuint)outputCount, out var returned);
        if (hr < 0) throw new PawnIoException("failed", $"{function}: 0x{hr:X8}");
        return returned < (nuint)outputCount ? output[..(int)returned] : output;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            _close(_handle);
            _handle = IntPtr.Zero;
            NativeLibrary.Free(_lib);
        }
    }

    /// <summary>Signed module embedded in this assembly (third_party/pawnio-modules).</summary>
    public static byte[] Module(string name)
    {
        using var s = typeof(PawnIo).Assembly.GetManifestResourceStream("pawnio." + name)
                      ?? throw new PawnIoException("failed", $"module {name} is not embedded");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}

/// <summary>
/// SMN reads through the PawnIO AMDFamily17 module (Zen 1 – Zen 5). Holds the "Access_PCI" mutex that monitoring
/// tools (HWiNFO, LibreHardwareMonitor, ZenTimings...) share for the PCI index/data pair, so reads never interleave.
/// </summary>
public sealed class PawnIoSmnReader : ISmnReader, IDisposable
{
    private readonly PawnIo _io;
    private readonly Mutex _pci;
    private bool _locked;

    private PawnIoSmnReader(PawnIo io, Mutex pci)
    {
        _io = io;
        _pci = pci;
    }

    public static PawnIoSmnReader Open()
    {
        var io = PawnIo.Open(PawnIo.Module("AMDFamily17.bin"));
        return new PawnIoSmnReader(io, new Mutex(false, @"Global\Access_PCI"));
    }

    public uint Read(uint address)
    {
        if (!_locked)
        {
            try { _locked = _pci.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { _locked = true; }
            if (!_locked) throw new PawnIoException("failed", "Access_PCI is held by another program");
        }
        return (uint)_io.Execute("ioctl_read_smn", [address], 1)[0];
    }

    public void Dispose()
    {
        if (_locked) _pci.ReleaseMutex();
        _pci.Dispose();
        _io.Dispose();
    }
}
