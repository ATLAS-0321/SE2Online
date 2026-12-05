#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;

namespace Y51_SE2Online.Core;

/// <summary>
/// Tells players whether a server runs a DLL that yellow51 shipped. New-BuildKey.ps1 makes a key pair for each release, signs its
/// public half and the plugin version with the release key, and compiles the private half, encrypted, into the release DLL only;
/// the source has none. At connect the player's game sends a random challenge and the server signs it with that key.
/// Someone who pulls the key out of a release DLL can pass until the next release, so the host-side checks stay the real defense.
/// </summary>
public static partial class BuildSeal
{
    private static (ECDsa? Key, string PublicKey, string Certificate)? _own;

    public static (ECDsa? Key, string PublicKey, string Certificate) Own => _own ??= Load();

    static partial void Embedded(ref byte[]? pkcs8, ref string publicKey, ref string certificate);

    private static (ECDsa?, string, string) Load()
    {
        byte[]? pkcs8 = null;
        string publicKey = "", certificate = "";
        Embedded(ref pkcs8, ref publicKey, ref certificate);
        if (pkcs8 == null) return (null, "", "");
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        CryptographicOperations.ZeroMemory(pkcs8);
        return (key, publicKey, certificate);
    }

    public static string NewChallenge() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

    /// <summary>The server's answer to a player's challenge; empty for builds without a key.</summary>
    public static string Prove(string challenge) => Own.Key is { } key && challenge.Length > 0 ? Convert.ToBase64String(key.SignHash(ProofHash(challenge))) : "";

    public static bool Valid(string version, string challenge, string publicKey, string certificate, string signature, string releaseKey = AutoUpdate.PublicKey)
    {
        if (challenge.Length == 0 || publicKey.Length == 0 || certificate.Length == 0 || signature.Length == 0) return false;
        try
        {
            using var release = ECDsa.Create();
            release.ImportSubjectPublicKeyInfo(Convert.FromBase64String(releaseKey), out _);
            if (!release.VerifyHash(CertificateHash(version, publicKey), Convert.FromBase64String(certificate))) return false;
            using var build = ECDsa.Create();
            build.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return build.VerifyHash(ProofHash(challenge), Convert.FromBase64String(signature));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    public static byte[] CertificateHash(string version, string publicKey) => SHA256.HashData(Encoding.UTF8.GetBytes("Y51_SE2Online build key v1\n" + version + "\n" + publicKey));

    public static byte[] ProofHash(string challenge) => SHA256.HashData(Encoding.UTF8.GetBytes("Y51_SE2Online join proof v1\n" + challenge));
}
