using System.Text.Json;
using DeviceCheck.Agent.Export;

namespace DeviceCheck.Agent.UI;

/// <summary>
/// Optional settings: DeviceCheck.Agent.json next to the EXE (portable, never written by the app) and command line.
/// <code>{ "site_url": "https://…", "allowed_origins": ["https://…"], "port": 47615, "open_site_on_start": true, "check_updates": true, "health_notifications": true }</code>
/// </summary>
internal sealed class AgentSettings
{
    public const string FileName = "DeviceCheck.Agent.json";
    public const string DefaultSite = "https://device-check.umolab.ru";

    public string SiteUrl { get; set; } = DefaultSite;
    public List<string> AllowedOrigins { get; set; } = [];
    public int Port { get; set; } = 47615;
    public bool OpenSiteOnStart { get; set; } = true;

    /// <summary>Tray notifications about serious health alerts (failing drive, almost no space…). Off: "health_notifications": false or --no-health-notifications.</summary>
    public bool HealthNotifications { get; set; } = true;

    /// <summary>Daily check of latest.json on the download server (the agent's only network request). Off: "check_updates": false or --no-update-check.</summary>
    public bool CheckUpdates { get; set; } = true;

    /// <summary>
    /// Manifest location (a mirror, or a local server for testing): https, or http on the loopback address only.
    /// Whatever the source, the manifest must carry a signature made with the key embedded in the agent.
    /// </summary>
    public string? UpdateUrl { get; set; }

    /// <summary>--update: check right away and install the update if there is one (installer builds).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UpdateNow { get; set; }

    /// <summary>Validated manifest URL.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Uri UpdateManifestUrl { get; private set; } = Updates.UpdateService.DefaultManifestUrl;

    /// <summary>
    /// "local": the dashboard embedded in the agent at http://127.0.0.1:port/ (default; the browser never calls
    /// localhost from a public site, so there is no local-network permission prompt). "site": the public site.
    /// </summary>
    public string Dashboard { get; set; } = "local";

    /// <summary>Problems found while loading (shown in the tray, never fatal).</summary>
    public List<string> Warnings { get; } = [];

    public static AgentSettings Load(string? path, IReadOnlyList<string> args)
    {
        var s = new AgentSettings();
        if (path is not null && File.Exists(path))
        {
            try
            {
                var file = JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(path), ReportJson.Options);
                if (file is not null) s = file;
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                s.Warnings.Add($"{FileName}: {e.Message}");
            }
        }

        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--site" when i + 1 < args.Count: s.SiteUrl = args[++i]; s.Dashboard = "site"; break;
                case "--port" when i + 1 < args.Count && int.TryParse(args[i + 1], out var p): s.Port = p; i++; break;
                case "--no-open": s.OpenSiteOnStart = false; break;
                case "--no-update-check": s.CheckUpdates = false; break;
                case "--no-health-notifications": s.HealthNotifications = false; break;
                case "--update": s.UpdateNow = true; s.OpenSiteOnStart = false; break;
            }
        }

        if (!Uri.TryCreate(s.SiteUrl, UriKind.Absolute, out var site) || site.Scheme is not ("http" or "https"))
        {
            s.Warnings.Add($"site_url is not an http(s) URL: {s.SiteUrl}");
            s.SiteUrl = DefaultSite;
            site = new Uri(DefaultSite);
        }
        if (s.Port is < 0 or > 65535) s.Port = 47615;
        if (s.UpdateUrl is not null)
        {
            if (Uri.TryCreate(s.UpdateUrl, UriKind.Absolute, out var u) && (u.Scheme == "https" || (u.Scheme == "http" && u.IsLoopback)))
                s.UpdateManifestUrl = u;
            else s.Warnings.Add($"update_url must be https (or http on 127.0.0.1): {s.UpdateUrl}");
        }
        if (s.Dashboard is not ("local" or "site")) s.Dashboard = "local";

        // The site itself is always allowed, over http and https (the server answers on both);
        // for a local site both host spellings are.
        var origins = new HashSet<string>(s.AllowedOrigins.Select(o => o.TrimEnd('/')), StringComparer.Ordinal) { Origin(site) };
        if (site.IsLoopback)
        {
            origins.Add(Origin(new UriBuilder(site) { Host = "localhost" }.Uri));
            origins.Add(Origin(new UriBuilder(site) { Host = "127.0.0.1" }.Uri));
        }
        else
        {
            origins.Add(Origin(new UriBuilder(site) { Scheme = "https", Port = -1 }.Uri));
            origins.Add(Origin(new UriBuilder(site) { Scheme = "http", Port = -1 }.Uri));
        }
        s.AllowedOrigins = origins.Order(StringComparer.Ordinal).ToList();
        return s;
    }

    /// <summary>Embedded dashboard link (same origin as the API).</summary>
    public static string LocalLink(string baseUrl, int port, string token, string? tab = null) =>
        $"{baseUrl}/#agent={port}&token={token}" + (tab is null ? "" : $"&tab={tab}");

    /// <summary>Site link that hands the agent address and token to the page. The fragment is never sent to any server.</summary>
    public string SiteLink(int port, string token, string? tab = null) =>
        new UriBuilder(SiteUrl) { Fragment = $"agent={port}&token={token}" + (tab is null ? "" : $"&tab={tab}") }.Uri.AbsoluteUri;

    internal static string Origin(Uri u) => u.GetLeftPart(UriPartial.Authority);
}
