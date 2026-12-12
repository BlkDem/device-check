using System.Net;
using System.Security.Cryptography;
using System.Text;
using DeviceCheck.Agent.UI;
using DeviceCheck.Agent.UI.Updates;

namespace DeviceCheck.Agent.Tests;

public class ReleaseVersionTests
{
    [Theory]
    [InlineData("0.5.0", "0.4.0", true)]
    [InlineData("0.4.1", "0.4.0", true)]
    [InlineData("1.0.0", "0.9.9", true)]
    [InlineData("0.10.0", "0.9.0", true)]   // numeric, not string comparison
    [InlineData("v0.5.0", "0.4.0", true)]
    [InlineData("0.4.0", "0.4.0-beta.1", true)]
    [InlineData("0.4.0", "0.4.0", false)]
    [InlineData("0.3.9", "0.4.0", false)]
    [InlineData("0.4.0-beta.2", "0.4.0-beta.1", false)]
    [InlineData("0.5.0-beta.1", "0.4.0", true)]
    [InlineData("garbage", "0.4.0", false)]
    [InlineData("0.5", "0.4.0", false)]
    [InlineData(null, "0.4.0", false)]
    public void Newer(string? candidate, string current, bool expected) =>
        Assert.Equal(expected, ReleaseVersion.IsNewer(candidate, current));
}

public class ManifestSignatureTests
{
    internal static (string Pem, string Spki) NewKey()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (ec.ExportPkcs8PrivateKeyPem(), Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()));
    }

    internal static string Sign(byte[] data, string pem)
    {
        using var ec = ECDsa.Create();
        ec.ImportFromPem(pem);
        return Convert.ToBase64String(ec.SignData(data, HashAlgorithmName.SHA256));
    }

    [Fact]
    public void Valid_signature_verifies_and_any_change_breaks_it()
    {
        var (pem, spki) = NewKey();
        var data = Encoding.UTF8.GetBytes("""{"version":"0.5.0"}""");
        var sig = Sign(data, pem);

        Assert.True(ManifestSignature.Verify(data, sig, [spki]));
        Assert.False(ManifestSignature.Verify(Encoding.UTF8.GetBytes("""{"version":"9.5.0"}"""), sig, [spki]));
        Assert.False(ManifestSignature.Verify(data, sig, [NewKey().Spki]));         // other key
        Assert.True(ManifestSignature.Verify(data, sig, [NewKey().Spki, spki]));    // key rotation: any trusted key
        Assert.False(ManifestSignature.Verify(data, null, [spki]));
        Assert.False(ManifestSignature.Verify(data, "not base64!", [spki]));
        Assert.False(ManifestSignature.Verify(data, Convert.ToBase64String(new byte[64]), [spki]));
        Assert.False(ManifestSignature.Verify(data, sig, []));
        Assert.False(ManifestSignature.Verify(data, sig, ["AAAA"]));                // malformed trusted key
    }

    [Fact]
    public void Embedded_key_is_the_release_key_file()
    {
        var keys = ManifestSignature.TrustedKeys;
        Assert.NotEmpty(keys);
        using var ec = ECDsa.Create();
        ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(keys[0]), out _);
        Assert.Equal(256, ec.KeySize);

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "agent", "build", "manifest-public-key.txt");
            if (!File.Exists(file)) continue;
            Assert.Equal(File.ReadAllText(file).Trim(), keys[0]);
            return;
        }
        Assert.Fail("agent/build/manifest-public-key.txt not found");
    }
}

public sealed class UpdateServiceTests : IDisposable
{
    private static readonly Uri ManifestUrl = new("https://updates.test/downloads/agent/latest.json");
    private readonly (string Pem, string Spki) _key = ManifestSignatureTests.NewKey();
    private readonly string _downloads = Path.Combine(Path.GetTempPath(), "dc-update-test-" + Guid.NewGuid().ToString("n")[..8]);
    private readonly FakeServer _server = new();
    private readonly byte[] _installer = RandomNumberGenerator.GetBytes(300_000);

    public void Dispose()
    {
        if (Directory.Exists(_downloads)) Directory.Delete(_downloads, true);
    }

    private byte[] Manifest(string version, string? name = null, string? sha = null, long? size = null) => Encoding.UTF8.GetBytes($$"""
        {
          "schema_version": "1.0", "version": "{{version}}", "released_at": "2026-12-20T10:00:00Z", "runtime": "win-x64",
          "release_url": "https://github.com/BlkDem/device-check/releases/tag/v{{version}}",
          "files": [
            { "kind": "installer", "name": "{{name ?? $"device-check-agent-{version}-setup.exe"}}", "size_bytes": {{size ?? _installer.Length}},
              "sha256": "{{sha ?? Convert.ToHexStringLower(SHA256.HashData(_installer))}}" },
            { "kind": "portable", "name": "device-check-agent-{{version}}-win-x64-portable.zip", "size_bytes": 1, "sha256": "{{new string('0', 64)}}" }
          ]
        }
        """);

    private void Publish(byte[] manifest, bool sign = true, string? installerName = null)
    {
        _server.Files["/downloads/agent/latest.json"] = manifest;
        if (sign) _server.Files["/downloads/agent/latest.json.sig"] = Encoding.ASCII.GetBytes(ManifestSignatureTests.Sign(manifest, _key.Pem));
        else _server.Files.Remove("/downloads/agent/latest.json.sig");
        _server.Files["/downloads/agent/" + (installerName ?? "device-check-agent-0.5.0-setup.exe")] = _installer;
    }

    private UpdateService Service(InstallKind kind = InstallKind.Installer, string current = "0.4.0") =>
        new(UpdateService.CreateHttpClient(current, _server), ManifestUrl, current, kind, [_key.Spki], _downloads);

    [Fact]
    public async Task Signed_newer_release_can_be_installed()
    {
        Publish(Manifest("0.5.0"));
        using var s = Service();
        var found = new List<string>();
        s.Found += u => found.Add(u.Version);

        var u = await s.CheckAsync(default);
        Assert.NotNull(u);
        Assert.Equal("0.5.0", u!.Version);
        Assert.True(u.Verified);
        Assert.True(s.CanInstall);
        Assert.Equal("https://github.com/BlkDem/device-check/releases/tag/v0.5.0", u.ReleaseUrl);

        await s.CheckAsync(default);
        Assert.Equal(["0.5.0"], found); // announced once per version

        var path = await s.DownloadInstallerAsync(default);
        Assert.Equal("device-check-agent-0.5.0-setup.exe", Path.GetFileName(path));
        Assert.Equal(_installer, await File.ReadAllBytesAsync(path));
        Assert.False(File.Exists(path + ".part"));
        // no identifiers in requests: only the product token
        Assert.All(_server.UserAgents, ua => Assert.StartsWith("DeviceCheckAgent/", ua));
    }

    [Fact]
    public async Task Unsigned_or_forged_manifest_is_shown_but_never_installed()
    {
        Publish(Manifest("0.5.0"), sign: false);
        using var s = Service();
        var u = await s.CheckAsync(default);
        Assert.False(u!.Verified);
        Assert.False(s.CanInstall);
        var e = await Assert.ThrowsAsync<UpdateException>(() => s.DownloadInstallerAsync(default));
        Assert.Equal("not_verified", e.Code);

        // signature of another manifest
        var genuine = Manifest("0.5.0");
        Publish(genuine);
        _server.Files["/downloads/agent/latest.json"] = Manifest("0.5.0", sha: new string('a', 64));
        Assert.False((await s.CheckAsync(default))!.Verified);
        Assert.Equal(0, _server.Requests.Count(r => r.EndsWith(".exe")));
    }

    [Fact]
    public async Task Tampered_download_is_rejected_and_removed()
    {
        Publish(Manifest("0.5.0", sha: Convert.ToHexStringLower(SHA256.HashData([1, 2, 3]))));
        using var s = Service();
        await s.CheckAsync(default);
        var e = await Assert.ThrowsAsync<UpdateException>(() => s.DownloadInstallerAsync(default));
        Assert.Equal("hash_mismatch", e.Code);
        Assert.False(Directory.Exists(_downloads));

        Publish(Manifest("0.5.1", size: _installer.Length - 1), installerName: "device-check-agent-0.5.1-setup.exe");
        await s.CheckAsync(default);
        Assert.Equal("size_mismatch", (await Assert.ThrowsAsync<UpdateException>(() => s.DownloadInstallerAsync(default))).Code);
    }

    [Theory]
    [InlineData("..\\evil.exe")]
    [InlineData("../device-check-agent-0.5.0-setup.exe")]
    [InlineData("https://evil.example/device-check-agent-0.5.0-setup.exe")]
    [InlineData("device-check-agent-0.5.0-setup.msi")]
    [InlineData("other-0.5.0-setup.exe")]
    public async Task Unsafe_installer_names_are_ignored(string name)
    {
        Publish(Manifest("0.5.0", name: name.Replace("\\", "\\\\")));
        using var s = Service();
        var u = await s.CheckAsync(default);
        Assert.Null(u!.Installer);
        Assert.False(s.CanInstall);
    }

    [Fact]
    public async Task Up_to_date_portable_and_store()
    {
        Publish(Manifest("0.4.0"));
        using (var s = Service()) Assert.Null(await s.CheckAsync(default));

        Publish(Manifest("0.5.0"));
        using (var portable = Service(InstallKind.Portable))
        {
            Assert.NotNull(await portable.CheckAsync(default));
            Assert.False(portable.CanInstall); // only the download page
            Assert.Equal("not_installable", (await Assert.ThrowsAsync<UpdateException>(() => portable.DownloadInstallerAsync(default))).Code);
        }

        _server.Requests.Clear();
        using (var store = Service(InstallKind.Store)) Assert.Null(await store.CheckAsync(default));
        Assert.Empty(_server.Requests); // the Store updates it: no network at all
    }

    [Fact]
    public async Task Offline_check_throws_and_keeps_no_update()
    {
        using var s = new UpdateService(new HttpClient(new FakeServer { Offline = true }), ManifestUrl, "0.4.0", InstallKind.Installer, [_key.Spki], _downloads);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => s.CheckAsync(default));
        Assert.Null(s.Available);
    }

    [Fact]
    public void Dispose_is_idempotent_and_stops_checks()
    {
        var s = Service();
        s.StartPeriodicChecks();
        s.Dispose();
        s.Dispose();
        s.StartPeriodicChecks(); // no-op after dispose
    }

    [Fact]
    public void Installer_arguments_relaunch_the_agent_silently() =>
        Assert.Equal("/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH=1", UpdateService.InstallerArguments);

    [Fact]
    public void Install_kind_by_uninstaller_presence()
    {
        var dir = Directory.CreateTempSubdirectory("dc-kind-");
        try
        {
            Assert.Equal(InstallKind.Portable, InstallKindDetector.Detect(dir.FullName));
            File.WriteAllText(Path.Combine(dir.FullName, "unins000.exe"), "");
            Assert.Equal(InstallKind.Installer, InstallKindDetector.Detect(dir.FullName));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Update_check_can_be_turned_off()
    {
        Assert.True(AgentSettings.Load(null, []).CheckUpdates);
        Assert.False(AgentSettings.Load(null, ["--no-update-check"]).CheckUpdates);
        var dir = Directory.CreateTempSubdirectory("dc-settings-");
        try
        {
            var path = Path.Combine(dir.FullName, AgentSettings.FileName);
            File.WriteAllText(path, """{ "check_updates": false }""");
            Assert.False(AgentSettings.Load(path, []).CheckUpdates);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("https://mirror.example/agent/latest.json", true)]
    [InlineData("http://127.0.0.1:8765/latest.json", true)]
    [InlineData("http://mirror.example/latest.json", false)]   // plain http only on loopback
    [InlineData("file:///C:/latest.json", false)]
    [InlineData("not a url", false)]
    public void Update_url_must_be_https_or_loopback(string url, bool accepted)
    {
        var dir = Directory.CreateTempSubdirectory("dc-settings-");
        try
        {
            var path = Path.Combine(dir.FullName, AgentSettings.FileName);
            File.WriteAllText(path, $$"""{ "update_url": "{{url}}" }""");
            var s = AgentSettings.Load(path, []);
            Assert.Equal(accepted ? new Uri(url) : UpdateService.DefaultManifestUrl, s.UpdateManifestUrl);
            Assert.Equal(accepted, s.Warnings.Count == 0);
        }
        finally { dir.Delete(true); }
        Assert.Equal(UpdateService.DefaultManifestUrl, AgentSettings.Load(null, []).UpdateManifestUrl);
        var now = AgentSettings.Load(null, ["--update"]);
        Assert.True(now.UpdateNow);
        Assert.False(now.OpenSiteOnStart);
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        public List<string> Requests { get; } = [];
        public List<string> UserAgents { get; } = [];
        public bool Offline { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Offline) throw new HttpRequestException("no network");
            lock (Requests) Requests.Add(request.RequestUri!.AbsolutePath);
            UserAgents.Add(request.Headers.UserAgent.ToString());
            if (request.RequestUri!.Host != "updates.test" || !Files.TryGetValue(request.RequestUri.AbsolutePath, out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }
}
