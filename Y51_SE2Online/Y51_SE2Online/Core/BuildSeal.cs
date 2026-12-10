#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Y51_SE2Online.Core;

/// <summary>
/// Tells players whether a server runs a DLL that yellow51 shipped. Each release has its own build key; its public half
/// and the plugin version are signed by the offline release key, and its private half lives only in the native signer
/// (y51seal.dll / liby51seal.so, built by New-SealNative.ps1), locked to the hash of the official plugin DLL. The source
/// and hub builds have no signer. At connect the player sends a challenge and the server signs it, bound to both Steam
/// identities, and shows a fresh host ticket from se2.online (BuildTicket). Real attestation is impossible in software:
/// this raises the cost of faking a server, and the host-side checks stay the real defense.
/// </summary>
public static class BuildSeal
{
    private delegate int SignFn(byte[] hash, byte[] signature);
    private delegate IntPtr TextFn();

    private static readonly object LoadLock = new();
    private static bool _loaded;
    private static SignFn? _sign;
    private static (string PublicKey, string Certificate)? _own;

    /// <summary>This build's public key and its release certificate, or null without the native signer.</summary>
    public static (string PublicKey, string Certificate)? Own
    {
        get
        {
            lock (LoadLock)
            {
                if (!_loaded) { _loaded = true; Load(); }
                return _own;
            }
        }
    }

    private static void Load()
    {
        // Hub builds compile in memory and have no file location, and no signer either.
        string dll = typeof(BuildSeal).Assembly.Location;
        if (string.IsNullOrEmpty(dll)) return;
        string path = Path.Combine(Path.GetDirectoryName(dll)!, OperatingSystem.IsWindows() ? "y51seal.dll" : "liby51seal.so");
        if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out IntPtr lib)) return;
        try
        {
            string Text(string name) => Marshal.PtrToStringAnsi(Marshal.GetDelegateForFunctionPointer<TextFn>(NativeLibrary.GetExport(lib, name))()) ?? "";
            _sign = Marshal.GetDelegateForFunctionPointer<SignFn>(NativeLibrary.GetExport(lib, "y51s_sign"));
            _own = (Text("y51s_public"), Text("y51s_certificate"));
        }
        catch (EntryPointNotFoundException) { _sign = null; _own = null; }
    }

    // Another plugin patching this assembly with Harmony is the easy way around the seal; it gets proofs that silently
    // fail. No log line and no crash, so there is nothing to tell the patcher which check tripped.
    private static bool Hooked()
    {
        try
        {
            var own = typeof(BuildSeal).Assembly;
            foreach (var method in HarmonyLib.Harmony.GetAllPatchedMethods())
                // Harmony keeps an empty entry after an unpatch; only methods with live patch owners count.
                if (method.DeclaringType?.Assembly == own && HarmonyLib.Harmony.GetPatchInfo(method)?.Owners.Count > 0) return true;
        }
        catch (Exception) { }
        return false;
    }

    /// <summary>Signs a 32-byte hash with this build's key; empty without a signer.</summary>
    internal static string Sign(byte[] hash)
    {
        if (Own == null || _sign == null) return "";
        if (Hooked()) hash = RandomNumberGenerator.GetBytes(32);
        var signature = new byte[64];
        return _sign(hash, signature) == 1 ? Convert.ToBase64String(signature) : "";
    }

    /// <summary>Marks a challenge whose proof must be bound to both Steam identities (0.18.19+). Without the binding a
    /// modified host could pass a player's challenge to an official host and replay its answer.</summary>
    public const string BoundPrefix = "2.";

    public static string NewChallenge() => BoundPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

    /// <summary>The server's answer to a player's challenge; empty for builds without a signer.</summary>
    public static string Prove(string challenge, ulong hostId, ulong playerId)
    {
        if (challenge.Length == 0) return "";
        // Players before 0.18.19 send a bare challenge and check the unbound v1 hash.
        return Sign(challenge.StartsWith(BoundPrefix, StringComparison.Ordinal) ? BoundProofHash(challenge, hostId, playerId) : ProofHash(challenge));
    }

    /// <summary>Hosts before 0.18.19 have no bound proof and no host ticket.</summary>
    public static bool Legacy(string version) => System.Version.TryParse(version, out var v) && v < new System.Version(0, 18, 19);

    /// <summary>Checks a host's proof. Hosts before 0.18.19 can only answer with the unbound v1 hash, so that is accepted
    /// for those versions alone.</summary>
    public static bool Valid(string version, string challenge, ulong hostId, ulong playerId, string publicKey, string certificate, string signature, string releaseKey = AutoUpdate.PublicKey)
    {
        if (challenge.Length == 0) return false;
        if (Valid(version, BoundProofHash(challenge, hostId, playerId), publicKey, certificate, signature, releaseKey)) return true;
        // shortcut: unbound proofs from claimed pre-0.18.19 hosts can still be relayed; drop this once those servers are gone.
        return Legacy(version) && Valid(version, ProofHash(challenge), publicKey, certificate, signature, releaseKey);
    }

    private static bool Valid(string version, byte[] proofHash, string publicKey, string certificate, string signature, string releaseKey)
    {
        if (publicKey.Length == 0 || certificate.Length == 0 || signature.Length == 0) return false;
        try
        {
            if (!P256Ecdsa.VerifySpki(Convert.FromBase64String(releaseKey), CertificateHash(version, publicKey), Convert.FromBase64String(certificate))) return false;
            return P256Ecdsa.VerifySpki(Convert.FromBase64String(publicKey), proofHash, Convert.FromBase64String(signature));
        }
        catch (Exception ex) when (ex is FormatException || ex is CryptographicException)
        {
            return false;
        }
    }

    public static byte[] CertificateHash(string version, string publicKey) => SHA256.HashData(Encoding.UTF8.GetBytes("Y51_SE2Online build key v1\n" + version + "\n" + publicKey));

    public static byte[] ProofHash(string challenge) => SHA256.HashData(Encoding.UTF8.GetBytes("Y51_SE2Online join proof v1\n" + challenge));

    public static byte[] BoundProofHash(string challenge, ulong hostId, ulong playerId) => SHA256.HashData(Encoding.UTF8.GetBytes($"Y51_SE2Online join proof v2\n{challenge}\n{hostId}\n{playerId}"));
}
