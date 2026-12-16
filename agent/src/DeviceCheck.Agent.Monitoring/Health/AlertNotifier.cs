using DeviceCheck.Agent.Monitoring.Core;

namespace DeviceCheck.Agent.Monitoring.Health;

/// <summary>
/// Decides which alerts are worth a tray notification, once each. Only what needs action soon: critical and
/// emergency alerts, and warnings about the drive itself (they rarely change and mean data is at risk).
/// Low space and warm temperature warnings stay on the dashboard; a recurring nag would teach people to ignore it.
/// An alert is announced again only when it gets more severe. Not thread-safe: call from one place.
/// </summary>
public sealed class AlertNotifier
{
    private static readonly HashSet<string> DriveHealthTypes = ["smart_critical", "smart_warning", "media_errors", "ssd_wear"];

    private readonly Dictionary<string, int> _announced = new(StringComparer.Ordinal);

    public static bool Worth(HealthAlert a) => a.Severity switch
    {
        "emergency" or "critical" => true,
        "warning" => DriveHealthTypes.Contains(a.Type),
        _ => false,
    };

    /// <summary>Alerts to announce now, most severe first.</summary>
    public IReadOnlyList<HealthAlert> Next(IEnumerable<HealthAlert> alerts)
    {
        var fresh = new List<HealthAlert>();
        foreach (var a in alerts.Where(Worth).OrderBy(a => HealthEngine.Rank(a.Severity)))
        {
            int rank = HealthEngine.Rank(a.Severity);
            if (_announced.TryGetValue(a.Id, out int seen) && seen <= rank) continue;
            _announced[a.Id] = rank;
            fresh.Add(a);
        }
        return fresh;
    }
}
