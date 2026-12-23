using System.Runtime.Versioning;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Monitoring.Sensors;

namespace DeviceCheck.Agent.Windows;

/// <summary>
/// CPU temperature and package power read in this process: only when it already runs as administrator (the console
/// started elevated, or the elevated sensor helper itself). Readings are taken at most twice a second.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LocalCpuPowerProvider : ICpuPowerProvider, IDisposable
{
    private readonly object _lock = new();
    private readonly AmdCpuSensors? _sensors;
    private CpuPowerSample? _last;

    public string UnavailableReason { get; } = F.Reasons.RequiresAdmin;

    public LocalCpuPowerProvider()
    {
        if (AmdCpuSensors.Precheck() is { } code) { UnavailableReason = code; return; }
        if (!Environment.IsPrivilegedProcess) return;
        try
        {
            _sensors = AmdCpuSensors.Open();
            _sensors.Read(); // starts the energy interval
        }
        catch (PawnIoException e) { UnavailableReason = e.Code == "failed" ? F.Reasons.Error : e.Code; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { UnavailableReason = "pawnio_not_installed"; }
    }

    public CpuPowerSample? Latest
    {
        get
        {
            if (_sensors is null) return null;
            lock (_lock)
            {
                if (_last is null || DateTimeOffset.UtcNow - _last.At > TimeSpan.FromMilliseconds(500))
                {
                    try { _last = _sensors.Read(); }
                    catch (PawnIoException) { return null; }
                }
                return _last;
            }
        }
    }

    public void Dispose() => _sensors?.Dispose();
}
