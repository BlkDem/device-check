using DeviceCheck.Agent.UI;
using DeviceCheck.Agent.Tests.Fixtures;

namespace DeviceCheck.Agent.Tests;

public class TraySettingsTests
{
    [Fact]
    public void Defaults_point_to_the_production_site_over_http_and_https()
    {
        var s = AgentSettings.Load(null, []);
        Assert.Equal("https://device-check.umolab.ru", s.SiteUrl);
        Assert.Equal(47615, s.Port);
        Assert.True(s.OpenSiteOnStart);
        Assert.Equal(new[] { "http://device-check.umolab.ru", "https://device-check.umolab.ru" }, s.AllowedOrigins);
        Assert.Empty(s.Warnings);
    }

    [Fact]
    public void Local_site_is_allowed_under_both_host_names()
    {
        var s = AgentSettings.Load(null, ["--site", "http://localhost:3000"]);
        Assert.Equal(new[] { "http://127.0.0.1:3000", "http://localhost:3000" }, s.AllowedOrigins);
    }

    [Fact]
    public void File_and_command_line()
    {
        var dir = Directory.CreateTempSubdirectory("dc-agent-settings-");
        try
        {
            var path = Path.Combine(dir.FullName, AgentSettings.FileName);
            File.WriteAllText(path, """{ "site_url": "https://check.example/app/", "allowed_origins": ["https://staging.check.example/"], "open_site_on_start": false }""");

            var s = AgentSettings.Load(path, ["--port", "50000"]);
            Assert.Equal("https://check.example/app/", s.SiteUrl);
            Assert.Equal(50000, s.Port);
            Assert.False(s.OpenSiteOnStart);
            Assert.Equal(new[] { "http://check.example", "https://check.example", "https://staging.check.example" }, s.AllowedOrigins);

            Assert.Equal("http://localhost:4000", AgentSettings.Load(path, ["--site", "http://localhost:4000"]).SiteUrl);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Broken_settings_fall_back_with_warning()
    {
        var dir = Directory.CreateTempSubdirectory("dc-agent-settings-");
        try
        {
            var path = Path.Combine(dir.FullName, AgentSettings.FileName);
            File.WriteAllText(path, "{ not json");
            Assert.Single(AgentSettings.Load(path, []).Warnings);

            var s = AgentSettings.Load(null, ["--site", "file:///C:/Windows"]);
            Assert.Equal(AgentSettings.DefaultSite, s.SiteUrl);
            Assert.Single(s.Warnings);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Site_link_carries_port_and_token_in_fragment()
    {
        var s = AgentSettings.Load(null, ["--site", "https://check.example/app"]);
        var link = new Uri(s.SiteLink(47615, "abc_DEF-123"));
        Assert.Equal("/app", link.AbsolutePath);
        Assert.Equal("", link.Query); // the token never goes to the server
        Assert.Equal("#agent=47615&token=abc_DEF-123", link.Fragment);
    }

    [Fact]
    public async Task Tray_summary()
    {
        var r = await Machines.ScanAsync(Machines.AmdLaptop());
        Assert.Equal("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics · 64 GiB DDR5-5600 · AMD Radeon 780M Graphics · NVIDIA GeForce RTX 4060 Laptop GPU",
            TrayApp.Summary(r));
    }
}

public class TrayHealthTests
{
    [Fact]
    public void Health_notifications_are_on_by_default_and_can_be_turned_off()
    {
        Assert.True(AgentSettings.Load(null, []).HealthNotifications);
        Assert.False(AgentSettings.Load(null, ["--no-health-notifications"]).HealthNotifications);
    }

    [Fact]
    public void Notification_opens_the_health_tab()
    {
        Assert.Equal("http://127.0.0.1:47615/#agent=47615&token=abc&tab=health", AgentSettings.LocalLink("http://127.0.0.1:47615", 47615, "abc", "health"));
        var s = AgentSettings.Load(null, []);
        Assert.EndsWith("#agent=47615&token=abc&tab=health", s.SiteLink(47615, "abc", "health"));
    }

    [Fact]
    public async Task Alert_subject_and_text()
    {
        var r = await StorageMachines.Monitor().SampleAsync(Monitoring.Core.SampleKind.Full);
        var space = r.StorageHealth.Alerts.First(a => a.Type == "critical_disk_space");
        Assert.Equal("E:", TrayApp.Subject(r, space));
        var hdd = r.StorageHealth.Alerts.First(a => a.Type == "smart_warning");
        Assert.Equal("WDC WD40EZRZ-00GXCB0", TrayApp.Subject(r, hdd));

        // Every alert type has its own tray text (not the generic fallback with the raw code).
        foreach (var type in Monitoring.Health.HealthEngine.AlertTypes)
        {
            var text = Strings.Alert(new Monitoring.Core.HealthAlert { Type = type, Value = 12.5 }, "X:");
            Assert.DoesNotContain(type, text);
            Assert.True(text.Length is > 10 and < 200, text);
        }
    }
}
