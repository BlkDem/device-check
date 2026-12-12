using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DeviceCheck.Agent.UI.Updates;

/// <summary>A newer release found in the manifest.</summary>
/// <param name="Verified">The manifest signature checked out: only then may its installer be run.</param>
internal sealed record UpdateInfo(string Version, string? ReleaseUrl, ManifestFile? Installer, bool Verified, Uri ManifestUrl);

internal sealed class UpdateException(string code, string message) : Exception(message)
{
    /// <summary>no_update | not_installable | not_verified | download_failed | hash_mismatch | size_mismatch</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Update check and download. The only network traffic of the agent: GET latest.json and latest.json.sig from the
/// download server (no identifiers, no report data), at most once per <see cref="Interval"/>; the installer is
/// downloaded only when the user asks to update. Nothing is installed unless the manifest signature verifies against
/// the embedded key and the file matches the signed SHA-256 and size.
/// </summary>
internal sealed partial class UpdateService(HttpClient http, Uri manifestUrl, string currentVersion, InstallKind kind,
    IReadOnlyList<string> trustedKeys, string downloadRoot) : IDisposable
{
    public static readonly Uri DefaultManifestUrl = new("https://device-check.umolab.ru/downloads/agent/latest.json");
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(5);
    private const int MaxManifestBytes = 64 * 1024;
    private const long MaxInstallerBytes = 512L * 1024 * 1024;

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _download = new(1, 1);
    private volatile UpdateInfo? _available;

    public InstallKind Kind => kind;
    public UpdateInfo? Available => _available;

    /// <summary>The update can be installed by the agent itself (installer build, signed manifest with an installer).</summary>
    public bool CanInstall => kind == InstallKind.Installer && _available is { Verified: true, Installer: not null };

    /// <summary>Raised once per newly found version (on a thread-pool thread).</summary>
    public event Action<UpdateInfo>? Found;

    public static HttpClient CreateHttpClient(string version, HttpMessageHandler? handler = null)
    {
        var h = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        // Generic product token only: no machine, user or install identifiers.
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeviceCheckAgent", version));
        return h;
    }

    /// <summary>Checks now and then every <see cref="Interval"/> until disposed. Failures are silent (offline is normal).</summary>
    public void StartPeriodicChecks()
    {
        if (kind == InstallKind.Store || Volatile.Read(ref _disposed) == 1) return;
        var stop = _stop.Token; // captured once: the source is cancelled (never disposed) on Dispose
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(FirstCheckDelay, stop).ConfigureAwait(false);
                while (!stop.IsCancellationRequested)
                {
                    try { await CheckAsync(stop).ConfigureAwait(false); }
                    catch (Exception e) when (e is not OperationCanceledException) { /* offline, server down, bad manifest */ }
                    await Task.Delay(Interval, stop).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>Fetches the manifest and its signature. Returns the newer release, or null when up to date.</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        if (kind == InstallKind.Store) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var json = await GetSmallAsync(manifestUrl, timeout.Token).ConfigureAwait(false)
                   ?? throw new HttpRequestException("manifest not found");
        var sig = await GetSmallAsync(new Uri(manifestUrl.AbsoluteUri + ".sig"), timeout.Token).ConfigureAwait(false);
        bool verified = sig is not null && ManifestSignature.Verify(json, System.Text.Encoding.ASCII.GetString(sig), trustedKeys);

        var m = UpdateManifest.Parse(json);
        if (!ReleaseVersion.IsNewer(m.Version, currentVersion))
        {
            _available = null;
            return null;
        }
        var installer = m.Installer is { } f && SafeName(f.Name) && IsSha256(f.Sha256) && f.SizeBytes is > 0 and <= MaxInstallerBytes ? f : null;
        var info = new UpdateInfo(m.Version, SafeReleaseUrl(m.ReleaseUrl), installer, verified, manifestUrl);
        var previous = _available;
        _available = info;
        if (previous?.Version != info.Version) Found?.Invoke(info);
        return info;
    }

    /// <summary>Downloads the installer of <see cref="Available"/> into the download folder and checks size and SHA-256.</summary>
    public async Task<string> DownloadInstallerAsync(CancellationToken ct)
    {
        var info = _available ?? throw new UpdateException("no_update", "no update available");
        if (kind != InstallKind.Installer || info.Installer is null) throw new UpdateException("not_installable", "this copy cannot update itself");
        if (!info.Verified) throw new UpdateException("not_verified", "the update manifest signature did not verify");
        var file = info.Installer;

        await _download.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(downloadRoot)) Directory.Delete(downloadRoot, recursive: true);
            Directory.CreateDirectory(downloadRoot);
            var target = Path.Combine(downloadRoot, file.Name);
            var part = target + ".part";

            var url = new Uri(info.ManifestUrl, file.Name);
            if (url.Scheme != info.ManifestUrl.Scheme || url.Host != info.ManifestUrl.Host)
                throw new UpdateException("not_installable", "installer is not on the manifest server");

            using (var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!res.IsSuccessStatusCode) throw new UpdateException("download_failed", $"HTTP {(int)res.StatusCode}");
                if (res.Content.Headers.ContentLength is long len && len != file.SizeBytes)
                    throw new UpdateException("size_mismatch", $"server sends {len} bytes, manifest says {file.SizeBytes}");

                await using var src = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 16];
                long total = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > file.SizeBytes) throw new UpdateException("size_mismatch", "download is larger than the manifest says");
                    sha.AppendData(buffer, 0, n);
                    await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                if (total != file.SizeBytes) throw new UpdateException("size_mismatch", $"downloaded {total} bytes, manifest says {file.SizeBytes}");
                var hash = Convert.ToHexStringLower(sha.GetHashAndReset());
                if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("hash_mismatch", "SHA-256 of the download does not match the signed manifest");
            }
            File.Move(part, target, overwrite: true);
            return target;
        }
        catch
        {
            TryDelete(downloadRoot);
            throw;
        }
        finally { _download.Release(); }
    }

    /// <summary>Command line for the downloaded installer: silent, same folder, relaunch the agent afterwards.</summary>
    public static string InstallerArguments => "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH=1";

    private async Task<byte[]?> GetSmallAsync(Uri url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        if (res.Content.Headers.ContentLength > MaxManifestBytes) throw new InvalidDataException("manifest too large");
        await using var s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > MaxManifestBytes) throw new InvalidDataException("manifest too large");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    internal static bool SafeName(string? name) => name is not null && InstallerNameRx().IsMatch(name);
    private static bool IsSha256(string? s) => s is { Length: 64 } && s.All(Uri.IsHexDigit);

    private static string? SafeReleaseUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? u.AbsoluteUri : null;

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"^device-check-agent-[0-9A-Za-z.\-]+-setup\.exe$")]
    private static partial Regex InstallerNameRx();

    private int _disposed;

    /// <summary>Idempotent: the tray app may be disposed more than once on exit.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stop.Cancel();
    }
}
