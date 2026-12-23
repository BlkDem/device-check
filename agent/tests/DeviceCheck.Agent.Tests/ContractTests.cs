using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DeviceCheck.Agent.Export;
using DeviceCheck.Agent.Tests.Fixtures;

namespace DeviceCheck.Agent.Tests;

/// <summary>
/// Compatibility with the web contract: reads web/lib/types.ts from the repository and checks that every key
/// the site declares is present in the agent JSON (except browser-only keys, listed explicitly).
/// </summary>
public partial class ContractTests
{
    // Keys that only a browser can produce. The agent omits them; the site must treat them as optional for source = "agent".
    private static readonly HashSet<string> BrowserOnly =
    [
        "SystemInfo.browser_name", "SystemInfo.browser_version", "GpuInfo.renderer_raw",
        "DisplayInfo.css_resolution", "DisplayInfo.pixel_ratio", "DisplayInfo.color_gamut", "DisplayInfo.color_depth", "DisplayInfo.extended",
    ];

    // TypeScript interface → where its object lives in the report.
    private static readonly (string Interface, Func<JsonNode, JsonNode?> Select)[] Map =
    [
        ("HardwareReport", r => r),
        ("ScanInfo", r => r["scan"]),
        ("SystemInfo", r => r["system"]),
        ("CpuInfo", r => r["cpu"]),
        ("MotherboardInfo", r => r["motherboard"]),
        ("MemoryInfo", r => r["memory"]),
        ("MemoryModule", r => r["memory"]?["modules"]?[0]),
        ("GpuInfo", r => r["gpu"]?[0]),
        ("StorageDevice", r => r["storage"]?[0]),
        ("Volume", r => r["volumes"]?[0]),
        ("DisplayInfo", r => r["displays"]?[1]),
        ("Field", r => r["cpu"]?["model"]),
        ("Limitation", r => r["limitations"]?[0]),
        ("Resolution", r => r["displays"]?[1]?["resolution"]?["value"]),
    ];

    private static string TypesTs()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "web", "lib", "types.ts");
            if (File.Exists(p)) return File.ReadAllText(p);
        }
        throw new FileNotFoundException("web/lib/types.ts not found above " + AppContext.BaseDirectory);
    }

    private static Dictionary<string, List<(string Key, bool Optional)>> Interfaces() =>
        InterfaceRx().Matches(TypesTs()).ToDictionary(
            m => m.Groups[1].Value,
            m => KeyRx().Matches(Regex.Replace(m.Groups[2].Value, @"/\*\*.*?\*/", "", RegexOptions.Singleline))
                .Select(k => (k.Groups[1].Value, k.Groups[2].Success)).ToList());

    [Fact]
    public async Task Agent_json_contains_every_web_contract_key()
    {
        var root = JsonNode.Parse(ReportJson.Serialize(await Machines.ScanAsync(Machines.AmdLaptop())))!;
        var interfaces = Interfaces();
        Assert.True(interfaces.Count >= 14, "failed to parse types.ts");

        var missing = new List<string>();
        foreach (var (name, select) in Map)
        {
            Assert.True(interfaces.ContainsKey(name), $"interface {name} not found in types.ts");
            var obj = select(root) as JsonObject;
            Assert.True(obj is not null, $"{name}: object not found in agent JSON");
            foreach (var (key, optional) in interfaces[name])
                if (!optional && !obj!.ContainsKey(key) && !BrowserOnly.Contains($"{name}.{key}"))
                    missing.Add($"{name}.{key}");
        }
        Assert.Empty(missing);
    }

    [Fact]
    public void Browser_only_list_is_not_stale()
    {
        var interfaces = Interfaces();
        foreach (var k in BrowserOnly)
        {
            var (iface, key) = (k.Split('.')[0], k.Split('.')[1]);
            Assert.Contains(interfaces[iface], x => x.Key == key);
        }
    }

    [Fact]
    public void Schema_version_matches_web()
    {
        Assert.Contains($"schema_version: '{Core.Model.SchemaInfo.Version}'", TypesTs());
    }

    [Fact]
    public void Confidence_values_match_web()
    {
        var m = Regex.Match(TypesTs(), @"type Confidence\s*=\s*([^\n]+)");
        var web = Regex.Matches(m.Groups[1].Value, "'(\\w+)'").Select(x => x.Groups[1].Value).Order();
        var agent = Enum.GetNames<Core.Model.Confidence>().Select(n => n.ToLowerInvariant()).Order();
        Assert.Equal(web, agent);
    }

    private static string WebFile(params string[] parts) =>
        File.ReadAllText(Path.Combine([Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(TypesTsPath())))!, .. parts]));

    private static string TypesTsPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "web", "lib", "types.ts");
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException("web/lib/types.ts");
    }

    [Fact]
    public async Task Every_agent_code_is_translated_on_the_site()
    {
        var codes = new HashSet<string>(typeof(Core.Model.F.Reasons).GetFields().Select(f => "reason." + (string)f.GetValue(null)!));
        foreach (var r in new[] { await Machines.ScanAsync(Machines.AmdLaptop()), new Core.Model.HardwareReport() })
        {
            void Walk(JsonNode? n)
            {
                if (n is JsonObject o)
                {
                    if (o.ContainsKey("confidence"))
                    {
                        if ((string?)o["reason"] is { } reason) codes.Add("reason." + reason);
                        if ((string?)o["note"] is { } note) codes.Add("note." + note);
                    }
                    foreach (var (k, v) in o) if (k != "diagnostics") Walk(v);
                }
                else if (n is JsonArray a) foreach (var v in a) Walk(v);
            }
            var root = JsonNode.Parse(ReportJson.Serialize(r))!;
            Walk(root);
            foreach (var l in root["limitations"]!.AsArray()) codes.Add("lim." + (string?)l!["code"]);
        }

        foreach (var lang in new[] { "en", "ru" })
        {
            var dict = WebFile("web", "i18n", $"{lang}.ts");
            var missing = codes.Where(c => !dict.Contains($"'{c}':")).Order().ToList();
            Assert.True(missing.Count == 0, $"{lang}.ts is missing: {string.Join(", ", missing)}");
        }
    }

    private sealed class OneBattery(params Monitoring.Core.BatteryData[] b) : Monitoring.Core.IBatterySource
    {
        public IReadOnlyList<Monitoring.Core.BatteryData> Batteries() => b;
    }

    [Fact]
    public async Task Every_health_code_is_translated_on_the_site()
    {
        var codes = new HashSet<string>();
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (o.ContainsKey("confidence"))
                {
                    if ((string?)o["reason"] is { } reason) codes.Add("reason." + reason);
                }
                // The health pages show notes only on the status (other notes are tooltips of raw values, not translated).
                if (o["status"] is JsonObject st && (string?)st["note"] is { } note) codes.Add("note." + note);
                foreach (var (k, v) in o) if (k is not ("diagnostics" or "attributes")) Walk(v);
            }
            else if (n is JsonArray a) foreach (var v in a) Walk(v);
        }
        void Add(string json)
        {
            var root = JsonNode.Parse(json)!;
            Walk(root);
            foreach (var l in root["limitations"]!.AsArray()) codes.Add("lim." + (string?)l!["code"]);
        }

        var denied = Fixtures.StorageMachines.Wmi()
            .Throw("MSStorageDriver_ATAPISmartData", new Core.Sources.WmiException("q", "denied", null, "AccessDenied"))
            .Throw("MSFT_StorageReliabilityCounter", new Core.Sources.WmiException("q", "denied", null, "AccessDenied"));
        foreach (var (m, kind) in new[]
        {
            (Fixtures.StorageMachines.Monitor(), Monitoring.Core.SampleKind.Full),
            (Fixtures.StorageMachines.Monitor(), Monitoring.Core.SampleKind.Quick),
            (Fixtures.StorageMachines.Monitor(denied, platform: Fixtures.StorageMachines.Platform(elevated: false)), Monitoring.Core.SampleKind.Full),
        })
            Add(ReportJson.Serialize(await m.SampleAsync(kind)));

        Monitoring.Core.BatteryData Bat(long? design, bool relative) =>
            new("p", "BAT", "M", "li_ion", design, 50_000, 0, relative, 30_000, -5_000, 12_000, false, false, true);
        foreach (var src in new[] { new OneBattery(), new OneBattery(Bat(60_000, false)), new OneBattery(Bat(null, false)), new OneBattery(Bat(100, true)) })
            Add(ReportJson.Serialize(new Monitoring.Battery.BatteryHealthMonitor(src).Sample()));

        foreach (var x in Monitoring.Health.HealthEngine.Statuses) codes.Add("hs." + x);
        foreach (var x in Monitoring.Health.HealthEngine.Severities) codes.Add("alert.sev." + x);
        foreach (var x in Monitoring.Health.HealthEngine.AlertReasons) codes.Add("alert.reason." + x);
        foreach (var x in Monitoring.Health.HealthEngine.AlertTypes) { codes.Add("alert." + x); codes.Add("alert.rec." + x); }

        foreach (var lang in new[] { "en", "ru" })
        {
            var dict = WebFile("web", "i18n", $"{lang}.ts");
            var missing = codes.Where(c => !dict.Contains($"'{c}':")).Order().ToList();
            Assert.True(missing.Count == 0, $"{lang}.ts is missing: {string.Join(", ", missing)}");
        }
    }

    [Fact]
    public void Every_stress_test_code_is_translated_on_the_site()
    {
        var codes = new HashSet<string>();
        foreach (var x in Benchmarks.Cpu.CpuTestModes.All) codes.Add("cpu.mode." + x);
        foreach (var x in Benchmarks.Cpu.CpuTestLoads.All) { codes.Add("cpu.load." + x); codes.Add("cpu.load_hint." + x); }
        foreach (var x in Benchmarks.Cpu.CpuTestStates.All) codes.Add("cpu.state." + x);
        foreach (var x in Benchmarks.Cpu.CpuTestPhases.All) codes.Add("cpu.phase." + x);
        foreach (var x in Benchmarks.Cpu.CpuTestStopReasons.All) codes.Add("cpu.stop." + x);
        // POST /api/sensors/cpu statuses and POST /api/cpu/test errors the page shows.
        foreach (var x in new[] { "ok", "elevation_cancelled", "pawnio_not_installed", "unsupported_platform", "elevation_unavailable", "failed" }) codes.Add("cpu.sensor." + x);
        foreach (var x in new[] { "already_running", "bad_mode", "bad_load", "bad_duration" }) codes.Add("cpu.err." + x);

        // Sensor fields: every reason the CPU temperature can carry, and every note.
        var cpu = new Monitoring.Sensors.CpuSample(10, 90, [new Monitoring.Sensors.CpuThreadSample(0, 0, 0, 10, 90, 3800)]);
        var gpu = new Monitoring.Sensors.GpuSample(1, "GPU", 0x1002, 50, 60, null, 2000, 2500, 2800, 2800, 900, 40, 1200, 1, 1);
        foreach (var reason in new[] { "requires_admin", "pawnio_not_installed", "unsupported_platform", "sensor_stopped", "elevation_unavailable" })
            AddFieldCodes(codes, ReportJson.Serialize(Monitoring.Sensors.SensorHub.Build(cpu, [gpu], null, reason, DateTimeOffset.UnixEpoch)));
        AddFieldCodes(codes, ReportJson.Serialize(Monitoring.Sensors.SensorHub.Build(null, [], new Monitoring.Sensors.CpuPowerSample(DateTimeOffset.UnixEpoch, 60, 30, "PawnIO"), "x", DateTimeOffset.UnixEpoch)));

        foreach (var l in new Benchmarks.Cpu.CpuTest(new Benchmarks.Cpu.CpuTestOptions(), new OnBatteryTopology()).Snapshot().Limitations) codes.Add("lim." + l.Code);

        foreach (var lang in new[] { "en", "ru" })
        {
            var dict = WebFile("web", "i18n", $"{lang}.ts");
            var missing = codes.Where(c => !dict.Contains($"'{c}':")).Order().ToList();
            Assert.True(missing.Count == 0, $"{lang}.ts is missing: {string.Join(", ", missing)}");
        }
    }

    [Fact]
    public void Every_disk_test_code_is_translated_on_the_site()
    {
        var codes = new HashSet<string>();
        foreach (var x in Benchmarks.Disk.DiskTestModes.All) codes.Add("disk.mode." + x);
        foreach (var x in Benchmarks.Disk.DiskTestStates.All) codes.Add("disk.state." + x);
        foreach (var x in Benchmarks.Disk.DiskTestPhases.All) codes.Add("disk.phase." + x);
        foreach (var x in Benchmarks.Disk.DiskTestStopReasons.All) codes.Add("disk.stop." + x);
        foreach (var t in Benchmarks.Disk.DiskSpeedTests.All) codes.Add("disk.test." + t.Id);
        foreach (var x in Benchmarks.Disk.DiskSpeedTests.Ops) codes.Add("disk.op." + x);
        foreach (var x in new[] { "already_running", "bad_mode", "bad_volume", "bad_size", "volume_not_ready", "unsupported_volume", "not_enough_space", "volume_not_writable", "disk_full" })
            codes.Add("disk.err." + x);
        foreach (var x in new[] { "disk_background_io", "ssd_low_free_space", "volume_spans_disks" }) codes.Add("lim." + x);

        foreach (var lang in new[] { "en", "ru" })
        {
            var dict = WebFile("web", "i18n", $"{lang}.ts");
            var missing = codes.Where(c => !dict.Contains($"'{c}':")).Order().ToList();
            Assert.True(missing.Count == 0, $"{lang}.ts is missing: {string.Join(", ", missing)}");
        }
    }

    private static void AddFieldCodes(HashSet<string> codes, string json)
    {
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (o.ContainsKey("confidence"))
                {
                    if ((string?)o["reason"] is { } reason) codes.Add("reason." + reason);
                    if ((string?)o["note"] is { } note) codes.Add("note." + note);
                }
                foreach (var (_, v) in o) Walk(v);
            }
            else if (n is JsonArray a) foreach (var v in a) Walk(v);
        }
        Walk(JsonNode.Parse(json));
    }

    private sealed class OnBatteryTopology : Benchmarks.Cpu.ICpuTopology
    {
        public IReadOnlyList<Benchmarks.Cpu.LogicalCpu> Processors() => new Benchmarks.Cpu.SimpleTopology(2).Processors();
        public void Pin(Benchmarks.Cpu.LogicalCpu cpu) { }
        public bool? OnBattery() => true;
    }

    [GeneratedRegex(@"export interface (\w+)(?:<[^>]*>)?\s*\{(.*?)\n\}", RegexOptions.Singleline)]
    private static partial Regex InterfaceRx();

    [GeneratedRegex(@"^\s*(\w+)(\?)?\s*:", RegexOptions.Multiline)]
    private static partial Regex KeyRx();
}
