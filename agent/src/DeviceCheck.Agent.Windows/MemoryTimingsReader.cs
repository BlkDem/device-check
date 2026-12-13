using System.Runtime.Intrinsics.X86;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Core.Normalization;
using DeviceCheck.Agent.Core.Parsing;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// Reads the current memory timings of this machine through PawnIO. Needs administrator rights (the driver refuses
/// other callers), so it runs in a short-lived elevated helper, never in the tray app itself.
/// Supported now: AMD family 19h (Zen 4) with DDR5. Everything else returns "unsupported_platform".
/// </summary>
public static class MemoryTimingsReader
{
    /// <summary>
    /// What can be decided without administrator rights: unsupported platform or missing driver. Null = reading is
    /// possible, ask for elevation.
    /// </summary>
    public static MemoryTimingsResult? Precheck()
    {
        var (type, _) = MemoryFromSmbios();
        var (vendor, family) = Cpu();
        if (vendor != "AuthenticAMD" || family != 0x19 || type != "DDR5")
            return new MemoryTimingsResult
            {
                Status = "unsupported_platform",
                Detail = $"{vendor} family 0x{family:X2}, {type ?? "unknown memory"}: only AMD Zen 4 with DDR5 is supported so far",
            };
        return PawnIo.IsInstalled ? null : new MemoryTimingsResult { Status = "pawnio_not_installed" };
    }

    public static MemoryTimingsResult ReadThisMachine()
    {
        if (Precheck() is { } refused) return refused;
        var (_, mts) = MemoryFromSmbios();
        var result = new MemoryTimingsResult();
        try
        {
            using var smn = PawnIoSmnReader.Open();
            return AmdUmcTimings.ReadDdr5(smn, mts);
        }
        catch (PawnIoException e)
        {
            result.Status = e.Code;
            result.Detail = e.Message;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            result.Status = "pawnio_not_installed";
            result.Detail = e.Message;
        }
        return result;
    }

    private static (string? Type, int? Mts) MemoryFromSmbios()
    {
        try
        {
            var table = new SmbiosSource().Read();
            if (table is null) return (null, null);
            var dev = SmbiosReader.MemoryDevices(SmbiosParser.Parse(table.Data)).FirstOrDefault(d => d.SizeBytes is > 0);
            return dev is null ? (null, null) : (MemoryTypes.FromSmbios(dev.MemoryType), dev.ConfiguredSpeedMts);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    private static (string Vendor, int Family) Cpu()
    {
        if (!X86Base.IsSupported) return ("non-x86", 0);
        var (_, ebx, ecx, edx) = X86Base.CpuId(0, 0);
        Span<byte> v = stackalloc byte[12];
        BitConverter.TryWriteBytes(v[..4], ebx);
        BitConverter.TryWriteBytes(v[4..8], edx);
        BitConverter.TryWriteBytes(v[8..], ecx);
        int eax = X86Base.CpuId(1, 0).Eax;
        int baseFamily = (eax >> 8) & 0xF;
        int family = baseFamily == 0xF ? baseFamily + ((eax >> 20) & 0xFF) : baseFamily;
        return (System.Text.Encoding.ASCII.GetString(v), family);
    }
}
