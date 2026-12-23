using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using DeviceCheck.Agent.Core.Collection;
using DeviceCheck.Agent.LocalApi;
using DeviceCheck.Agent.Tests.Fixtures;

namespace DeviceCheck.Agent.Tests;

/// <summary>/api/sensors and /api/cpu/test behind the local API (with fakes: the real test is covered in CpuTestTests).</summary>
public sealed class StressApiTests : IAsyncLifetime
{
    private LocalApiServer _api = null!;
    private HttpClient _http = null!;
    private readonly FakeCpuTest _test = new();
    private int _sensorCalls, _enableCalls;

    public async Task InitializeAsync()
    {
        var scans = new ScanService(() => Machines.AmdLaptop(), new ScanOptions { AgentVersion = "0.8.0-test" });
        _api = await LocalApiServer.StartAsync(scans, new LocalApiOptions
        {
            PreferredPort = 0, AgentVersion = "0.8.0-test",
            Sensors = () => { _sensorCalls++; return """{"kind":"sensors"}"""; },
            EnableCpuSensors = _ => { _enableCalls++; return Task.FromResult("elevation_cancelled"); },
            CpuTest = _test,
        });
        _http = new HttpClient { BaseAddress = new Uri(_api.BaseUrl) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _api.DisposeAsync();
    }

    private Task<HttpResponseMessage> Send(HttpMethod m, string path, bool auth = true)
    {
        var r = new HttpRequestMessage(m, path);
        if (auth) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _api.Token);
        return _http.SendAsync(r);
    }

    private static async Task<JsonNode> Body(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    [Theory]
    [InlineData("GET", "/api/sensors")]
    [InlineData("POST", "/api/sensors/cpu")]
    [InlineData("GET", "/api/cpu/test")]
    [InlineData("POST", "/api/cpu/test")]
    [InlineData("POST", "/api/cpu/test/stop")]
    [InlineData("GET", "/api/cpu/test/image")]
    public async Task Need_the_token(string method, string path)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(new HttpMethod(method), path, auth: false)).StatusCode);
        Assert.Equal(0, _sensorCalls + _enableCalls + _test.Starts);
    }

    [Fact]
    public async Task Features_are_announced()
    {
        var s = await Body(await Send(HttpMethod.Get, "/api/status", auth: false));
        var f = s["features"]!.AsArray().Select(x => (string?)x).ToList();
        Assert.Contains("sensors", f);
        Assert.Contains("cpu_sensors", f);
        Assert.Contains("cpu_test", f);
    }

    [Fact]
    public async Task Sensors_and_cpu_sensor_helper()
    {
        var r = await Send(HttpMethod.Get, "/api/sensors");
        Assert.Equal("sensors", (string?)(await Body(r))["kind"]);
        var e = await Send(HttpMethod.Post, "/api/sensors/cpu");
        Assert.Equal(HttpStatusCode.OK, e.StatusCode);
        Assert.Equal("elevation_cancelled", (string?)(await Body(e))["status"]);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await Send(HttpMethod.Get, "/api/sensors/cpu")).StatusCode);
    }

    [Fact]
    public async Task Cpu_test_lifecycle()
    {
        Assert.Equal("no_test", (string?)(await Body(await Send(HttpMethod.Get, "/api/cpu/test")))["error"]);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/api/cpu/test/image")).StatusCode);

        var start = await Send(HttpMethod.Post, "/api/cpu/test?mode=stress&load=heat&seconds=600");
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Equal(("stress", "heat", "600"), _test.Last);

        var busy = await Send(HttpMethod.Post, "/api/cpu/test?mode=benchmark");
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Equal("already_running", (string?)(await Body(busy))["error"]);

        Assert.Equal("running", (string?)(await Body(await Send(HttpMethod.Get, "/api/cpu/test?since=7")))["state"]);
        Assert.Equal(7, _test.Since);

        var img = await Send(HttpMethod.Get, "/api/cpu/test/image");
        Assert.Equal("image/png", img.Content.Headers.ContentType?.MediaType);
        Assert.Equal(FakeCpuTest.Picture, await img.Content.ReadAsByteArrayAsync());

        Assert.Equal("stopped", (string?)(await Body(await Send(HttpMethod.Post, "/api/cpu/test/stop")))["state"]);
        var wrongMethod = await Send(HttpMethod.Get, "/api/cpu/test/stop");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);
        Assert.Equal("POST", wrongMethod.Content.Headers.Allow.Single());
    }

    [Fact]
    public async Task Bad_parameters_are_rejected()
    {
        var r = await Send(HttpMethod.Post, "/api/cpu/test?mode=turbo");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("bad_mode", (string?)(await Body(r))["error"]);
    }

    private sealed class FakeCpuTest : ICpuTestEndpoint
    {
        public static readonly byte[] Picture = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        private string _state = "none";
        public int Starts;
        public (string?, string?, string?) Last;
        public int Since = -1;

        public (string? Json, string? Error) Start(string? mode, string? load, string? seconds)
        {
            if (mode == "turbo") return (null, "bad_mode");
            if (_state == "running") return (null, "already_running");
            Starts++;
            Last = (mode, load, seconds);
            _state = "running";
            return ($$"""{"state":"{{_state}}"}""", null);
        }

        public string? Status(int since)
        {
            Since = since;
            return _state == "none" ? null : $$"""{"state":"{{_state}}"}""";
        }

        public string? Stop()
        {
            if (_state == "none") return null;
            _state = "stopped";
            return $$"""{"state":"{{_state}}"}""";
        }

        public byte[]? Png() => _state == "none" ? null : Picture;
    }
}
