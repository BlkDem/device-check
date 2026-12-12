// Signs the update manifest (latest.json) for the agent's updater.
//   dotnet run agent/build/ManifestSign.cs -- <latest.json> <manifest-public-key.txt>
// Private key: PEM (PKCS#8, ECDSA P-256) in the MANIFEST_SIGNING_KEY environment variable (GitHub secret).
// Writes <latest.json>.sig = base64 of the IEEE P1363 signature (r‖s) over the exact file bytes, then verifies it
// with the public key that is embedded in the agent, so a release can never ship a signature the agent rejects.
using System.Security.Cryptography;
using System.Text;

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: ManifestSign.cs <latest.json> <manifest-public-key.txt>");
    return 2;
}
var pem = Environment.GetEnvironmentVariable("MANIFEST_SIGNING_KEY");
if (string.IsNullOrWhiteSpace(pem))
{
    Console.Error.WriteLine("MANIFEST_SIGNING_KEY is not set");
    return 3;
}

var data = File.ReadAllBytes(args[0]);
byte[] signature;
using (var key = ECDsa.Create())
{
    key.ImportFromPem(pem);
    if (key.KeySize != 256) { Console.Error.WriteLine("expected a P-256 key"); return 3; }
    signature = key.SignData(data, HashAlgorithmName.SHA256);
}

using (var pub = ECDsa.Create())
{
    pub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(File.ReadAllText(args[1]).Trim()), out _);
    if (!pub.VerifyData(data, signature, HashAlgorithmName.SHA256))
    {
        Console.Error.WriteLine("signature does not verify with the embedded public key: wrong MANIFEST_SIGNING_KEY?");
        return 4;
    }
}

File.WriteAllText(args[0] + ".sig", Convert.ToBase64String(signature), new UTF8Encoding(false));
Console.WriteLine($"signed: {Path.GetFileName(args[0])}.sig");
return 0;
