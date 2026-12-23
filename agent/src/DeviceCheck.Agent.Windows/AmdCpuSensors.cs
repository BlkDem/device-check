using System.Diagnostics;
using System.Runtime.Versioning;
using DeviceCheck.Agent.Monitoring.Sensors;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// CPU temperature and package power of AMD Zen (family 17h – 1Ah) through the PawnIO AMDFamily17 module:
/// Tctl from the SMN register THM_TCON_CUR_TMP (as Linux k10temp reads it), package power from the RAPL energy
/// counter (MSR PKG_ENERGY_STAT). The driver serves administrators only, so this runs in the elevated helper.
/// The "Access_PCI" mutex is taken for each SMN read and released at once: monitoring tools share that index/data pair.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AmdCpuSensors : IDisposable
{
    public const string Source = "PawnIO AMDFamily17";
    private const uint ThmTconCurTmp = 0x00059800;
    private const uint MsrPwrUnit = 0xC0010299, MsrPkgEnergyStat = 0xC001029B;

    private readonly PawnIo _io;
    private readonly Mutex _pci = new(false, @"Global\Access_PCI");
    private readonly double _offset;
    private readonly double? _energyUnit;
    private (uint Energy, long Ticks)? _last;

    private AmdCpuSensors(PawnIo io, double offset)
    {
        _io = io;
        _offset = offset;
        try
        {
            var unit = _io.Execute("ioctl_read_msr", [MsrPwrUnit], 1)[0];
            _energyUnit = Math.Pow(0.5, (unit >> 8) & 0x1F);
        }
        catch (PawnIoException) { _energyUnit = null; }
    }

    /// <summary>Why this machine cannot be read (unsupported_platform, pawnio_not_installed) or null.</summary>
    public static string? Precheck()
    {
        var id = new ProcessorSource().GetCpuid();
        if (id is null || id.Vendor != "AuthenticAMD" || id.Family is < 0x17 or > 0x1A) return "unsupported_platform";
        return PawnIo.IsInstalled ? null : "pawnio_not_installed";
    }

    public static AmdCpuSensors Open()
    {
        if (Precheck() is { } code) throw new PawnIoException(code, code);
        var brand = new ProcessorSource().GetCpuid()?.Brand;
        return new AmdCpuSensors(PawnIo.Open(PawnIo.Module("AMDFamily17.bin")), TctlOffset(brand));
    }

    public CpuPowerSample Read()
    {
        double? temp = null;
        bool locked = false;
        try
        {
            try { locked = _pci.WaitOne(TimeSpan.FromMilliseconds(200)); }
            catch (AbandonedMutexException) { locked = true; }
            if (locked) temp = DecodeTctl((uint)_io.Execute("ioctl_read_smn", [ThmTconCurTmp], 1)[0]) - _offset;
        }
        finally { if (locked) _pci.ReleaseMutex(); }

        double? watts = null;
        if (_energyUnit is double unit)
        {
            uint energy = (uint)_io.Execute("ioctl_read_msr", [MsrPkgEnergyStat], 1)[0];
            long now = Stopwatch.GetTimestamp();
            if (_last is { } last && now > last.Ticks)
                watts = PowerWatts(last.Energy, energy, unit, (now - last.Ticks) / (double)Stopwatch.Frequency);
            _last = (energy, now);
        }
        return new CpuPowerSample(DateTimeOffset.UtcNow, temp is double t && t is > -40 and < 150 ? t : null, watts, Source);
    }

    /// <summary>THM_TCON_CUR_TMP: bits 31:21 in 1/8 °C; the "range select" bit (or Tj select = 3) shifts by −49 °C.</summary>
    internal static double DecodeTctl(uint reg)
    {
        double t = ((reg >> 21) & 0x7FF) * 0.125;
        if ((reg & (1u << 19)) != 0 || (reg & 0x30000) == 0x30000) t -= 49;
        return t;
    }

    /// <summary>Energy counter delta (32-bit, wraps) → watts.</summary>
    internal static double? PowerWatts(uint before, uint after, double unitJoules, double seconds)
    {
        if (seconds <= 0) return null;
        double w = unchecked(after - before) * unitJoules / seconds;
        return w is >= 0 and < 2000 ? w : null;
    }

    /// <summary>Tctl is reported above the die temperature on a few early models (Linux k10temp's table).</summary>
    internal static double TctlOffset(string? brand)
    {
        if (brand is null) return 0;
        foreach (var (prefix, offset) in new[]
        {
            ("AMD Ryzen 5 1600X", 20.0), ("AMD Ryzen 7 1700X", 20.0), ("AMD Ryzen 7 1800X", 20.0), ("AMD Ryzen 7 2700X", 10.0),
            ("AMD Ryzen Threadripper 19", 27.0), ("AMD Ryzen Threadripper 29", 27.0),
        })
            if (brand.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return offset;
        return 0;
    }

    public void Dispose()
    {
        _io.Dispose();
        _pci.Dispose();
    }
}
