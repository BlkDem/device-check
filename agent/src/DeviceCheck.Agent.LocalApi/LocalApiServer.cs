using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceCheck.Agent.Core.Collection;
using DeviceCheck.Agent.Core.Model;
using DeviceCheck.Agent.Export;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceCheck.Agent.LocalApi;

public sealed class LocalApiOptions
{
    /// <summary>Fixed port so the site can find the agent; a random free port is used if it is busy.</summary>
    public int PreferredPort { get; init; } = 47615;

    /// <summary>Exact origins allowed to call the API from a browser, e.g. "https://devicecheck.example".</summary>
    public IReadOnlyCollection<string> AllowedOrigins { get; init; } = [];

    public string AgentVersion { get; init; } = "0.0.0";

    /// <summary>The API takes no request bodies; anything larger than this is rejected.</summary>
    public long MaxRequestBodyBytes { get; init; } = 1024;

    /// <summary>Storage health provider (StorageHealthReport JSON). Null = endpoint disabled.</summary>
    public Func<CancellationToken, Task<string>>? StorageHealth { get; init; }

    /// <summary>Battery health provider (BatteryHealthReport JSON). Null = endpoint disabled.</summary>
    public Func<CancellationToken, Task<string>>? BatteryHealth { get; init; }

    /// <summary>
    /// Memory benchmark: runs one (or joins the running one) and returns MemoryBenchmarkReport JSON. Null = endpoint disabled.
    /// </summary>
    public Func<CancellationToken, Task<string>>? MemoryBenchmark { get; init; }

    /// <summary>
    /// Reads current memory timings (may show a UAC prompt on the desktop) and returns MemoryTimingsResult JSON.
    /// Null = endpoint disabled.
    /// </summary>
    public Func<CancellationToken, Task<string>>? MemoryTimings { get; init; }

    /// <summary>Last memory benchmark result of this run (JSON), or null.</summary>
    public Func<string?>? LatestMemoryBenchmark { get; init; }

    /// <summary>Available update for /api/status (null = up to date / not checked). Null provider = updates disabled.</summary>
    public Func<object?>? Update { get; init; }

    /// <summary>
    /// Installs the available update: downloads and verifies it, then the agent restarts through the installer.
    /// Returns "installing" or an error code (no_update, not_installable, not_verified, download_failed...).
    /// </summary>
    public Func<CancellationToken, Task<string>>? InstallUpdate { get; init; }

    /// <summary>Dashboard served by the agent itself at "/" (same origin as the API: no browser local-network prompt).</summary>
    public IStaticSite? Site { get; init; }
}

/// <summary>
/// Optional localhost API for the Device Check site.
/// Security model: loopback-only socket, Host header check (DNS rebinding), exact-match Origin allow-list with
/// restricted CORS, a random per-run bearer token for everything except status/version, fixed set of read-only
/// endpoints (no commands, no file system access), tiny request size limits.
/// </summary>
public sealed class LocalApiServer : IAsyncDisposable
{
    public const string ApiVersion = "1";

    private readonly ScanService _scans;
    private readonly LocalApiOptions _options;
    private readonly HashSet<string> _origins;
    private readonly byte[] _token;
    private readonly CancellationTokenSource _lifetime = new();
    private WebApplication? _app;

    /// <summary>Random per-run token (base64url, 256 bit). Handed to the site only via the tray menu link.</summary>
    public string Token { get; }
    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    private LocalApiServer(ScanService scans, LocalApiOptions options)
    {
        _scans = scans;
        _options = options;
        _origins = new HashSet<string>(options.AllowedOrigins.Select(o => o.TrimEnd('/')), StringComparer.Ordinal);
        Token = Base64Url(RandomNumberGenerator.GetBytes(32));
        _token = Encoding.ASCII.GetBytes(Token);
    }

    public static async Task<LocalApiServer> StartAsync(ScanService scans, LocalApiOptions options, CancellationToken ct = default)
    {
        var server = new LocalApiServer(scans, options);
        try
        {
            await server.StartOnAsync(options.PreferredPort, ct).ConfigureAwait(false);
        }
        catch (IOException) when (options.PreferredPort != 0)
        {
            await server.StartOnAsync(0, ct).ConfigureAwait(false); // preferred port is busy
        }
        return server;
    }

    private async Task StartOnAsync(int port, CancellationToken ct)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, port);
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = _options.MaxRequestBodyBytes;
            k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            k.Limits.MaxRequestLineSize = 2048;
            k.Limits.MaxConcurrentConnections = 32;
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        });
        var app = builder.Build();
        app.Run(HandleAsync);
        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Port = new Uri(address).Port;
        _app = app;
    }

    private async Task HandleAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.CacheControl = "no-store";
        res.Headers.XContentTypeOptions = "nosniff";

        // Defence in depth: the socket is loopback-only anyway.
        if (ctx.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip))
        {
            await Error(res, 403, "loopback_only");
            return;
        }
        // DNS rebinding: a foreign host name resolving to 127.0.0.1 must not reach the API.
        if (req.Host.Host is not ("127.0.0.1" or "localhost") || req.Host.Port != Port)
        {
            await Error(res, 403, "bad_host");
            return;
        }

        var origin = req.Headers.Origin.ToString();
        if (origin.Length > 0)
        {
            if (!_origins.Contains(origin) && origin != BaseUrl && origin != $"http://localhost:{Port}")
            {
                await Error(res, 403, "origin_not_allowed");
                return;
            }
            res.Headers.AccessControlAllowOrigin = origin;
            res.Headers.Vary = "Origin";
        }

        if (HttpMethods.IsOptions(req.Method))
        {
            if (origin.Length == 0) { res.StatusCode = 400; return; }
            res.Headers.AccessControlAllowMethods = "GET, POST";
            res.Headers.AccessControlAllowHeaders = "Authorization";
            res.Headers.AccessControlMaxAge = "600";
            // Chrome Private Network Access: a public site calling 127.0.0.1 asks for this explicitly.
            if (req.Headers["Access-Control-Request-Private-Network"] == "true")
                res.Headers["Access-Control-Allow-Private-Network"] = "true";
            res.StatusCode = 204;
            return;
        }

        if (req.ContentLength > _options.MaxRequestBodyBytes)
        {
            await Error(res, 413, "request_too_large");
            return;
        }

        bool get = HttpMethods.IsGet(req.Method), post = HttpMethods.IsPost(req.Method);
        var raw = req.Path.Value ?? "/";
        if (!raw.StartsWith("/api/", StringComparison.Ordinal) && raw != "/api")
        {
            await StaticAsync(res, raw, get || HttpMethods.IsHead(req.Method));
            return;
        }

        var path = raw.TrimEnd('/');
        switch (path)
        {
            case "/api/status" when get:
                await Json(res, Status());
                return;
            case "/api/version" when get:
                await Json(res, new { _options.AgentVersion, SchemaVersion = SchemaInfo.Version, ApiVersion });
                return;
            case "/api/status" or "/api/version" or "/api/scan" or "/api/report" or "/api/storage" or "/api/battery" or "/api/memory/benchmark" or "/api/update/install" or "/api/memory/timings":
            case var p when p.StartsWith("/api/report/", StringComparison.Ordinal):
                break;
            default:
                await Error(res, 404, "not_found");
                return;
        }

        if (!Authorized(req))
        {
            await Error(res, 401, "unauthorized");
            return;
        }

        if (path == "/api/scan" && post)
        {
            var r = await _scans.ScanAsync(_lifetime.Token);
            await Json(res, new { r.Scan.Id, r.Scan.CreatedAt });
        }
        else if (path == "/api/report" && get)
        {
            await Report(res, _scans.Latest);
        }
        else if (path == "/api/storage" && get)
        {
            if (_options.StorageHealth is null) { await Error(res, 404, "not_available"); return; }
            string json;
            try { json = await _options.StorageHealth(_lifetime.Token); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await Error(res, 500, "storage_failed");
                return;
            }
            res.ContentType = "application/json; charset=utf-8";
            await res.WriteAsync(json, Encoding.UTF8);
        }
        else if (path == "/api/battery" && get)
        {
            if (_options.BatteryHealth is null) { await Error(res, 404, "not_available"); return; }
            string json;
            try { json = await _options.BatteryHealth(_lifetime.Token); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await Error(res, 500, "battery_failed");
                return;
            }
            res.ContentType = "application/json; charset=utf-8";
            await res.WriteAsync(json, Encoding.UTF8);
        }
        else if (path == "/api/memory/benchmark" && (get || post))
        {
            if (_options.MemoryBenchmark is null) { await Error(res, 404, "not_available"); return; }
            string? json;
            if (get) json = _options.LatestMemoryBenchmark?.Invoke();
            else
            {
                try { json = await _options.MemoryBenchmark(_lifetime.Token); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    await Error(res, 500, "benchmark_failed");
                    return;
                }
            }
            if (json is null) { await Error(res, 404, "no_result"); return; }
            res.ContentType = "application/json; charset=utf-8";
            await res.WriteAsync(json, Encoding.UTF8);
        }
        else if (path == "/api/memory/timings" && post)
        {
            if (_options.MemoryTimings is null) { await Error(res, 404, "not_available"); return; }
            string json;
            try { json = await _options.MemoryTimings(_lifetime.Token); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await Error(res, 500, "timings_failed");
                return;
            }
            res.ContentType = "application/json; charset=utf-8";
            await res.WriteAsync(json, Encoding.UTF8);
        }
        else if (path == "/api/update/install" && post)
        {
            if (_options.InstallUpdate is null) { await Error(res, 404, "not_available"); return; }
            string code;
            try { code = await _options.InstallUpdate(_lifetime.Token); }
            catch (Exception e) when (e is not OperationCanceledException) { code = "download_failed"; }
            if (code == "installing") await Json(res, new { Status = code });
            else await Error(res, code is "no_update" ? 409 : code is "not_installable" or "not_verified" ? 422 : 502, code);
        }
        else if (path.StartsWith("/api/report/", StringComparison.Ordinal) && get)
        {
            var id = path["/api/report/".Length..];
            if (!Guid.TryParse(id, out _)) await Error(res, 400, "bad_id");
            else await Report(res, _scans.Get(id));
        }
        else
        {
            res.Headers.Allow = path switch { "/api/scan" or "/api/update/install" or "/api/memory/timings" => "POST", "/api/memory/benchmark" => "GET, POST", _ => "GET" };
            await Error(res, 405, "method_not_allowed");
        }
    }

    // The dashboard is public content (the same files as the website): no token, read-only, strict headers.
    private async Task StaticAsync(HttpResponse res, string path, bool read)
    {
        if (_options.Site is null) { await Error(res, 404, "not_found"); return; }
        if (!read) { res.Headers.Allow = "GET"; await Error(res, 405, "method_not_allowed"); return; }
        res.Headers["X-Frame-Options"] = "DENY";
        res.Headers["Referrer-Policy"] = "no-referrer";
        res.Headers.ContentSecurityPolicy =
            "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
            "connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'none'";
        var file = _options.Site.Get(path);
        if (file is null)
        {
            res.StatusCode = 404;
            file = _options.Site.Get("/404.html");
            if (file is null) return;
        }
        // Hashed build assets never change; pages must always be revalidated.
        res.Headers.CacheControl = file.Path.StartsWith("/_nuxt/", StringComparison.Ordinal) ? "public, max-age=31536000, immutable" : "no-cache";
        res.ContentType = file.ContentType;
        res.ContentLength = file.Content.Length;
        await res.Body.WriteAsync(file.Content);
    }

    private object Status()
    {
        var last = _scans.Latest;
        return new
        {
            Status = _scans.IsScanning ? "scanning" : last is null ? "idle" : "ready",
            Agent = "device-check-agent-windows",
            _options.AgentVersion,
            SchemaVersion = SchemaInfo.Version,
            LastScan = last is null ? null : new { last.Scan.Id, last.Scan.CreatedAt },
            Features = Features(),
            Update = _options.Update?.Invoke(),
        };
    }

    private string[] Features()
    {
        var f = new List<string> { "hardware" };
        if (_options.StorageHealth is not null) f.Add("storage_health");
        if (_options.BatteryHealth is not null) f.Add("battery_health");
        if (_options.MemoryBenchmark is not null) f.Add("memory_benchmark");
        if (_options.Update is not null) f.Add("update");
        if (_options.MemoryTimings is not null) f.Add("memory_timings");
        return [.. f];
    }

    private bool Authorized(HttpRequest req)
    {
        var h = req.Headers.Authorization.ToString();
        if (!h.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(h[7..].Trim()), _token);
    }

    private static Task Report(HttpResponse res, HardwareReport? r)
    {
        if (r is null) return Error(res, 404, "no_report");
        res.ContentType = "application/json; charset=utf-8";
        return res.WriteAsync(ReportJson.Serialize(r, indented: false), Encoding.UTF8);
    }

    private static Task Json(HttpResponse res, object body, int status = 200)
    {
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        return res.WriteAsync(JsonSerializer.Serialize(body, ReportJson.CompactOptions), Encoding.UTF8);
    }

    private static Task Error(HttpResponse res, int status, string code) => Json(res, new { Error = code }, status);

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _lifetime.Cancel();
        if (_app is not null)
        {
            using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                await _app.StopAsync(stop.Token).ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
            _app = null;
        }
        _lifetime.Dispose();
    }
}
