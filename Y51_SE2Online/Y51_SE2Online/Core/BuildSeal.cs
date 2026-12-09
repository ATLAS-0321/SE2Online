#nullable enable
using System;
using System.Numerics;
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
    private static readonly object LoadLock = new();
    private static (ECDsa? Key, string PublicKey, string Certificate)? _own;
    private static BigInteger _managedPrivateD;

    public static (ECDsa? Key, string PublicKey, string Certificate) Own
    {
        get
        {
            if (_own is { } cached) return cached;
            lock (LoadLock) return _own ??= Load();
        }
    }

    static partial void Embedded(ref byte[]? pkcs8, ref string publicKey, ref string certificate);

    private static (ECDsa?, string, string) Load()
    {
        byte[]? pkcs8 = null;
        string publicKey = "", certificate = "";
        Embedded(ref pkcs8, ref publicKey, ref certificate);
        if (pkcs8 == null) return (null, "", "");
        try
        {
            // Native path first (Windows CNG / Linux OpenSSL). Probe SignHash once so Wine/Proton builds that
            // reject P-256 signing fall back cleanly here instead of failing during a player's Hello handshake.
            ECDsa? nativeKey = null;
            try
            {
                nativeKey = ECDsa.Create();
                nativeKey.ImportPkcs8PrivateKey(pkcs8, out _);
                _ = nativeKey.SignHash(new byte[32]);
                return (nativeKey, publicKey, certificate);
            }
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
            {
                nativeKey?.Dispose();
                nativeKey = null;
            }

            // Fallback for Wine (ImportPkcs8PrivateKey throws 0x80090027) and Steam Proton (CNG throws 0x80090029).
            if (!P256Ecdsa.TryParsePkcs8(pkcs8, out BigInteger d, out byte[] xBytes, out byte[] yBytes))
                return (null, "", "");

            byte[] dBytes = P256Ecdsa.ToFixed32(d);
            try
            {
                nativeKey = ECDsa.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    D = dBytes,
                    Q = new ECPoint { X = xBytes, Y = yBytes }
                });
                _ = nativeKey.SignHash(new byte[32]);
                return (nativeKey, publicKey, certificate);
            }
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
            {
                nativeKey?.Dispose();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dBytes);
            }

            _managedPrivateD = d;
            return (null, publicKey, certificate);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    /// <summary>Marks a challenge whose proof must be bound to both Steam identities (0.18.19+). Without the binding a
    /// modified host could pass a player's challenge to an official host and replay its answer.</summary>
    public const string BoundPrefix = "2.";

    public static string NewChallenge() => BoundPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

    /// <summary>The server's answer to a player's challenge; empty for builds without a key.</summary>
    public static string Prove(string challenge, ulong hostId, ulong playerId)
    {
        if (challenge.Length == 0) return "";
        var own = Own;
        // Players before 0.18.19 send a bare challenge and check the unbound v1 hash.
        byte[] hash = challenge.StartsWith(BoundPrefix, StringComparison.Ordinal) ? BoundProofHash(challenge, hostId, playerId) : ProofHash(challenge);
        if (own.Key is { } key)
        {
            try { return Convert.ToBase64String(key.SignHash(hash)); }
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException) { }
        }
        return _managedPrivateD.Sign > 0 ? Convert.ToBase64String(P256Ecdsa.SignHash(_managedPrivateD, hash)) : "";
    }

    /// <summary>Checks a host's proof. Hosts before 0.18.19 can only answer with the unbound v1 hash, so that is accepted
    /// for those versions alone.</summary>
    public static bool Valid(string version, string challenge, ulong hostId, ulong playerId, string publicKey, string certificate, string signature, string releaseKey = AutoUpdate.PublicKey)
    {
        if (challenge.Length == 0) return false;
        if (Valid(version, BoundProofHash(challenge, hostId, playerId), publicKey, certificate, signature, releaseKey)) return true;
        // shortcut: unbound proofs from claimed pre-0.18.19 hosts can still be relayed; drop this once those servers are gone.
        return System.Version.TryParse(version, out var v) && v < new System.Version(0, 18, 19)
            && Valid(version, ProofHash(challenge), publicKey, certificate, signature, releaseKey);
    }

    private static bool Valid(string version, byte[] proofHash, string publicKey, string certificate, string signature, string releaseKey)
    {
        if (publicKey.Length == 0 || certificate.Length == 0 || signature.Length == 0) return false;
        try
        {
            if (!P256Ecdsa.VerifySpki(Convert.FromBase64String(releaseKey), CertificateHash(version, publicKey), Convert.FromBase64String(certificate))) return false;
            return P256Ecdsa.VerifySpki(Convert.FromBase64String(publicKey), proofHash, Convert.FromBase64String(signature));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }

    public static byte[] CertificateHash(string version, string publicKey) => SHA256.HashData(Encoding.UTF8.GetBytes("Y51_SE2Online build key v1\n" + version + "\n" + publicKey));

    public static byte[] ProofHash(string challenge) => SHA256.HashData(Encoding.UTF8.GetBytes("Y51_SE2Online join proof v1\n" + challenge));

    public static byte[] BoundProofHash(string challenge, ulong hostId, ulong playerId) => SHA256.HashData(Encoding.UTF8.GetBytes($"Y51_SE2Online join proof v2\n{challenge}\n{hostId}\n{playerId}"));
}
