using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeviceCheck.Agent.UI.Updates;

/// <summary>latest.json, published by the release workflow next to the downloads (agent/build/publish.ps1).</summary>
internal sealed class UpdateManifest
{
    [JsonPropertyName("schema_version")] public string? SchemaVersion { get; init; }
    [JsonPropertyName("version")] public string Version { get; init; } = "";
    [JsonPropertyName("released_at")] public string? ReleasedAt { get; init; }
    [JsonPropertyName("runtime")] public string? Runtime { get; init; }
    [JsonPropertyName("release_url")] public string? ReleaseUrl { get; init; }
    [JsonPropertyName("files")] public List<ManifestFile> Files { get; init; } = [];

    public ManifestFile? Installer => Files.FirstOrDefault(f => f.Kind == "installer");

    public static UpdateManifest Parse(byte[] json) =>
        JsonSerializer.Deserialize<UpdateManifest>(json) ?? throw new InvalidDataException("empty manifest");
}

internal sealed class ManifestFile
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("size_bytes")] public long SizeBytes { get; init; }
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
}

/// <summary>
/// Signature of latest.json: ECDSA P-256 / SHA-256 over the exact file bytes, IEEE P1363 (r‖s), base64, in latest.json.sig.
/// The public key ships inside the agent (agent/build/manifest-public-key.txt, embedded resource), so a compromised
/// download server cannot make the agent install anything: it can only withhold updates.
/// </summary>
internal static class ManifestSignature
{
    private static readonly Lazy<IReadOnlyList<string>> Embedded = new(LoadEmbedded);

    /// <summary>Trusted public keys (SPKI, base64). More than one only while a key is being rotated.</summary>
    public static IReadOnlyList<string> TrustedKeys => Embedded.Value;

    public static bool Verify(byte[] data, string? signatureBase64, IReadOnlyList<string> publicKeys)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64) || publicKeys.Count == 0) return false;
        byte[] signature;
        try { signature = Convert.FromBase64String(signatureBase64.Trim()); }
        catch (FormatException) { return false; }
        if (signature.Length != 64) return false;

        foreach (var k in publicKeys)
        {
            try
            {
                using var ec = ECDsa.Create();
                ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(k), out _);
                if (ec.KeySize == 256 && ec.VerifyData(data, signature, HashAlgorithmName.SHA256)) return true;
            }
            catch (Exception e) when (e is CryptographicException or FormatException)
            {
                // a malformed trusted key never verifies anything
            }
        }
        return false;
    }

    private static IReadOnlyList<string> LoadEmbedded()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("manifest-public-key.txt");
        if (s is null) return [];
        using var r = new StreamReader(s);
        return r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith('#')).ToList();
    }
}

/// <summary>Release versions "X.Y.Z" with an optional "-prerelease" suffix (lower than the release itself).</summary>
internal static class ReleaseVersion
{
    public static bool TryParse(string? s, out (Version Core, string? Pre) v)
    {
        v = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        var text = s.Trim().TrimStart('v', 'V').Split('+')[0];
        var dash = text.IndexOf('-');
        var core = dash < 0 ? text : text[..dash];
        if (core.Count(c => c == '.') != 2 || !Version.TryParse(core, out var parsed)) return false;
        v = (parsed, dash < 0 ? null : text[(dash + 1)..]);
        return true;
    }

    /// <summary>True when <paramref name="candidate"/> is a newer release than <paramref name="current"/>.</summary>
    public static bool IsNewer(string? candidate, string? current)
    {
        if (!TryParse(candidate, out var c) || !TryParse(current, out var cur)) return false;
        int cmp = c.Core.CompareTo(cur.Core);
        if (cmp != 0) return cmp > 0;
        // same core: a release beats its prereleases; prereleases are not offered over each other
        return c.Pre is null && cur.Pre is not null;
    }
}
