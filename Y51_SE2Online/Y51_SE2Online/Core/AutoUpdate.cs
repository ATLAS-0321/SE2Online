#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Asn1;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Y51_SE2Online.Core;

/// <summary>One update payload as version.php lists it: a release ZIP served as a static file.</summary>
public sealed record UpdatePackage(string Version, string Url, long Size, string Sha256, string Signature);

/// <summary>version.php: the newest client version, plus the signed client and server ZIPs when the site has them.</summary>
public sealed record UpdateManifest(string Version, UpdatePackage? Client, UpdatePackage? Server)
{
    public static UpdateManifest Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return new UpdateManifest(Text(root, "version") ?? "", Package(root, "client"), Package(root, "server"));
    }

    private static UpdatePackage? Package(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.Object) return null;
        string? version = Text(p, "version"), url = Text(p, "url"), sha = Text(p, "sha256"), signature = Text(p, "signature");
        if (version == null || url == null || sha == null || signature == null || !p.TryGetProperty("size", out var size) || !size.TryGetInt64(out long bytes)) return null;
        return new UpdatePackage(version, url, bytes, sha, signature);
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// Auto-update plumbing shared by the client plugin and the dedicated server runner. Every payload is checked against
/// its SHA-256 and an ECDSA P-256 signature made with the release key (Sign-Update.ps1) before anything is unpacked,
/// and must contain a strictly newer version than the one running. Nothing in a payload is executed by the updater;
/// the replaced plugin or runner only runs on the next start.
/// </summary>
public static class AutoUpdate
{
    // 1.0.0 is a Playtest-only beta: its own feed, so stable 0.18.x players are never offered it.
    public const string VersionUrl = "https://se2.online/version.php?channel=beta";

    /// <summary>SubjectPublicKeyInfo of the release signing key. The private half lives outside every repo and package.</summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEd3WDb0i090jfItWxPg5ZtAtacH7TL0zeW/BM++2ugFdQeR4hKtKvGtDFsRs36jt+8+dEIEiLhU5UOVTxjSAemQ==";

    public const long MaxPayloadBytes = 512L * 1024 * 1024;

    /// <summary>HTTPS anywhere; plain HTTP only to this machine, for the local update test server.</summary>
    public static bool AllowedUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    private static HttpClient Http(string userAgent, TimeSpan timeout)
    {
        // No redirects: a redirect could leave HTTPS. The site serves the files directly.
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return http;
    }

    public static async Task<UpdateManifest> FetchAsync(string url, string userAgent, CancellationToken cancel = default)
    {
        if (!AllowedUrl(url)) throw new InvalidOperationException("update source must be HTTPS: " + url);
        using var http = Http(userAgent, TimeSpan.FromSeconds(10));
        return UpdateManifest.Parse(await http.GetStringAsync(url, cancel).ConfigureAwait(false));
    }

    /// <summary>Downloads the payload to <paramref name="path"/> and verifies it; null when it is good, else why not.</summary>
    public static async Task<string?> DownloadAsync(UpdatePackage package, string path, string userAgent, CancellationToken cancel = default)
    {
        if (!AllowedUrl(package.Url)) return "download URL is not HTTPS: " + package.Url;
        if (package.Size <= 0 || package.Size > MaxPayloadBytes) return "declared size " + package.Size + " is out of range";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using (var http = Http(userAgent, TimeSpan.FromMinutes(10)))
        using (var response = await http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
        {
            if (response.StatusCode != HttpStatusCode.OK) return "download answered HTTP " + (int)response.StatusCode;
            using var body = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
            using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, 0, buffer.Length, cancel).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > package.Size) return "download is larger than the declared " + package.Size + " bytes";
                await file.WriteAsync(buffer, 0, read, cancel).ConfigureAwait(false);
            }
        }
        return Verify(path, package);
    }

    /// <summary>Size, SHA-256 and signature of a downloaded payload; null when all match, else why not.</summary>
    public static string? Verify(string path, UpdatePackage package, string publicKey = PublicKey)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return "payload missing";
        if (info.Length != package.Size) return $"size {info.Length} does not match the declared {package.Size}";
        byte[] hash;
        using (var stream = File.OpenRead(path)) hash = SHA256.HashData(stream);
        if (!string.Equals(Convert.ToHexString(hash), package.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase)) return "SHA-256 mismatch";
        byte[] signature;
        try { signature = Convert.FromBase64String(package.Signature?.Trim() ?? ""); }
        catch (FormatException) { return "signature is not base64"; }
        byte[] keyBytes;
        try { keyBytes = Convert.FromBase64String(publicKey); }
        catch (FormatException) { return "public key is not base64"; }
        return P256Ecdsa.VerifySpki(keyBytes, hash, signature) ? null : "signature does not verify against the release key";
    }

    /// <summary>The payload's own version must be the one offered and strictly newer than the running one (no downgrades).</summary>
    public static string? CheckVersion(string offered, string? payloadVersion, string current)
    {
        if (string.IsNullOrEmpty(payloadVersion)) return "payload has no plugin version";
        if (VersionMismatch.Compare(payloadVersion, offered) != 0) return $"payload is {payloadVersion}, the site offered {offered}";
        return VersionMismatch.IsNewer(payloadVersion, current) ? null : $"payload {payloadVersion} is not newer than {current} (downgrade refused)";
    }

    /// <summary>Product (informational) version of a plugin DLL, read without loading it.</summary>
    public static string? FileVersion(string dll) => File.Exists(dll) ? FileVersionInfo.GetVersionInfo(dll).ProductVersion : null;

    /// <summary>Unpacks the entries <paramref name="allowed"/> accepts into <paramref name="directory"/>; returns their relative paths.</summary>
    public static List<string> Extract(string zip, string directory, Func<string, bool> allowed)
    {
        string root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        var files = new List<string>();
        using var archive = ZipFile.OpenRead(zip);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
            string relative = entry.FullName.Replace('\\', '/');
            if (!allowed(relative)) continue;
            string target = Path.GetFullPath(Path.Combine(root, relative));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) || relative.Split('/').Any(p => p is "" or "." or ".."))
                throw new InvalidDataException("payload entry escapes the update folder: " + entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, false);
            files.Add(relative);
        }
        return files;
    }

    /// <summary>
    /// Moves the staged files over the installed ones. A loaded DLL or running exe cannot be overwritten on Windows but
    /// can be renamed, so each current file becomes "*.old" first. All or nothing: a failure puts every file back.
    /// </summary>
    public static void Swap(string staged, string target, IEnumerable<string> relative)
    {
        var done = new List<(string Dest, string? Old)>();
        try
        {
            foreach (string rel in relative)
            {
                string source = Path.Combine(staged, rel), dest = Path.Combine(target, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                string? old = null;
                if (File.Exists(dest))
                {
                    old = FreeOldName(dest);
                    File.Move(dest, old);
                }
                done.Add((dest, old));
                File.Move(source, dest);
            }
        }
        catch
        {
            for (int i = done.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (done[i].Old == null) { if (File.Exists(done[i].Dest)) File.Delete(done[i].Dest); }
                    else { if (File.Exists(done[i].Dest)) File.Delete(done[i].Dest); File.Move(done[i].Old!, done[i].Dest); }
                }
                catch (Exception) { }
            }
            throw;
        }
    }

    // The previous update's .old can still be in use (a runner that is waiting on its replacement).
    private static string FreeOldName(string dest)
    {
        for (int n = 0; ; n++)
        {
            string old = dest + ".old" + (n == 0 ? "" : n.ToString());
            if (!File.Exists(old)) return old;
            try { File.Delete(old); return old; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Deletes the "*.old" files a previous update left in <paramref name="directory"/> and its Content folder.</summary>
    /// <summary>
    /// Moves temp over path. Antivirus opens every freshly written file, and a reader that doesn't share delete holds
    /// the target, each for a few ms ("Access to the path is denied"): the replace is retried before it fails.
    /// </summary>
    public static void ReplaceFile(string temp, string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { File.Move(temp, path, true); return; }
            catch (Exception ex) when (attempt < 5 && ex is UnauthorizedAccessException or IOException) { System.Threading.Thread.Sleep(20 * attempt); }
        }
    }

    public static int CleanOld(string directory)
    {
        int removed = 0;
        var files = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.old*").ToList() : new List<string>();
        string content = Path.Combine(directory, "Content");
        if (Directory.Exists(content)) files.AddRange(Directory.EnumerateFiles(content, "*.old*", SearchOption.AllDirectories));
        foreach (string file in files.Where(f => System.Text.RegularExpressions.Regex.IsMatch(f, @"\.old\d*$")))
        {
            try { File.Delete(file); removed++; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}

/// <summary>
/// NIST P-256 (secp256r1) ECDSA helper for IEEE P1363 (64-byte r||s) signatures.
/// Tries .NET's native ECDsa first (Windows CNG / Linux OpenSSL) and falls back to exact managed P-256 math
/// (RFC 6979 deterministic signing and Jacobian-coordinate verification) when CNG fails under Wine or Steam Proton
/// (NTE_NOT_SUPPORTED 0x80090029 / NTE_INVALID_PARAMETER 0x80090027). Kept alongside AutoUpdate so projects that
/// link Core/AutoUpdate.cs directly (Installer, DedicatedServer) need no extra project entries.
/// </summary>
internal static class P256Ecdsa
{
    private const string OidEcPublicKey = "1.2.840.10045.2.1";
    private const string OidNistP256 = "1.2.840.10045.3.1.7";

    private static readonly BigInteger P = Hex("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
    private static readonly BigInteger B = Hex("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
    private static readonly BigInteger N = Hex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");
    private static readonly BigInteger Gx = Hex("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296");
    private static readonly BigInteger Gy = Hex("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5");
    private static readonly BigInteger PMinus2 = P - 2;
    private static readonly BigInteger NMinus2 = N - 2;

    private readonly record struct JacPoint(BigInteger X, BigInteger Y, BigInteger Z)
    {
        public static readonly JacPoint Infinity = new(BigInteger.Zero, BigInteger.One, BigInteger.Zero);
        public bool IsInfinity => Z.IsZero;
    }

    /// <summary>Verifies an IEEE P1363 signature over a 32-byte SHA-256 hash against a DER SubjectPublicKeyInfo key.</summary>
    public static bool VerifySpki(byte[] spki, byte[] hash, byte[] signature)
    {
        if (spki.Length == 0 || hash.Length != 32 || signature.Length != 64) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out _);
            return key.VerifyHash(hash, signature);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return VerifySpkiManaged(spki, hash, signature);
        }
    }

    internal static bool VerifySpkiManaged(byte[] spki, byte[] hash, byte[] signature)
    {
        if (hash.Length != 32 || signature.Length != 64) return false;
        if (!TryParseSpki(spki, out var qx, out var qy)) return false;

        BigInteger r = ToUnsigned(signature.AsSpan(0, 32));
        BigInteger s = ToUnsigned(signature.AsSpan(32, 32));
        if (r.Sign <= 0 || r >= N || s.Sign <= 0 || s >= N) return false;

        BigInteger z = ToUnsigned(hash);
        BigInteger w = BigInteger.ModPow(s, NMinus2, N);
        BigInteger u1 = (z * w) % N;
        BigInteger u2 = (r * w) % N;

        var sum = Add(Multiply(new JacPoint(Gx, Gy, BigInteger.One), u1), Multiply(new JacPoint(qx, qy, BigInteger.One), u2));
        if (sum.IsInfinity) return false;

        BigInteger zInv = BigInteger.ModPow(sum.Z, PMinus2, P);
        BigInteger x = ModP(sum.X * ModP(zInv * zInv));
        return (x % N) == r;
    }

    /// <summary>Parses a DER PKCS#8 PrivateKeyInfo for NIST P-256 and derives its uncompressed public point Q = d*G.</summary>
    internal static bool TryParsePkcs8(byte[] pkcs8, out BigInteger d, out byte[] xBytes, out byte[] yBytes)
    {
        d = BigInteger.Zero;
        xBytes = Array.Empty<byte>();
        yBytes = Array.Empty<byte>();
        try
        {
            var outer = new AsnReader(pkcs8, AsnEncodingRules.DER);
            var seq = outer.ReadSequence();
            if (outer.HasData) return false;
            if (!seq.TryReadInt32(out int version) || version != 0) return false;

            var alg = seq.ReadSequence();
            if (alg.ReadObjectIdentifier() != OidEcPublicKey) return false;
            if (alg.ReadObjectIdentifier() != OidNistP256) return false;
            if (alg.HasData) return false;

            byte[] ecPrivDer = seq.ReadOctetString();
            try
            {
                // Optional PKCS#8 attributes [0] IMPLICIT Attributes
                if (seq.HasData)
                {
                    var tag = seq.PeekTag();
                    if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 0) seq.ReadEncodedValue();
                    if (seq.HasData) return false;
                }

                var ecOuter = new AsnReader(ecPrivDer, AsnEncodingRules.DER);
                var ecSeq = ecOuter.ReadSequence();
                if (ecOuter.HasData) return false;
                if (!ecSeq.TryReadInt32(out int ecVer) || ecVer != 1) return false;

                byte[] dRaw = ecSeq.ReadOctetString();
                try
                {
                    // Optional RFC 5915 [0] parameters and [1] publicKey
                    if (ecSeq.HasData && ecSeq.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                    {
                        var paramCtx = ecSeq.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
                        if (paramCtx.ReadObjectIdentifier() != OidNistP256 || paramCtx.HasData) return false;
                    }
                    if (ecSeq.HasData && ecSeq.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
                    {
                        ecSeq.ReadEncodedValue();
                    }
                    if (ecSeq.HasData) return false;

                    if (dRaw.Length is 0 or > 32) return false;
                    BigInteger parsedD = ToUnsigned(dRaw);
                    if (parsedD.Sign <= 0 || parsedD >= N) return false;

                    var q = Multiply(new JacPoint(Gx, Gy, BigInteger.One), parsedD);
                    if (q.IsInfinity) return false;
                    BigInteger zInv = BigInteger.ModPow(q.Z, PMinus2, P);
                    BigInteger zInv2 = ModP(zInv * zInv);
                    BigInteger zInv3 = ModP(zInv2 * zInv);
                    xBytes = ToFixed32(ModP(q.X * zInv2));
                    yBytes = ToFixed32(ModP(q.Y * zInv3));
                    d = parsedD;
                    return true;
                }
                finally { CryptographicOperations.ZeroMemory(dRaw); }
            }
            finally { CryptographicOperations.ZeroMemory(ecPrivDer); }
        }
        catch (AsnContentException) { return false; }
    }

    /// <summary>Produces a deterministic RFC 6979 NIST P-256 signature (64-byte IEEE P1363 r||s) over a 32-byte hash.</summary>
    internal static byte[] SignHash(BigInteger d, byte[] hash)
    {
        if (hash.Length != 32) throw new ArgumentException("P-256 requires a 32-byte hash.", nameof(hash));
        if (d.Sign <= 0 || d >= N) throw new ArgumentOutOfRangeException(nameof(d));

        BigInteger z = ToUnsigned(hash);
        byte[] x = ToFixed32(d);
        byte[] h1 = ToFixed32(z % N);
        byte[] v = new byte[32];
        byte[] kKey = new byte[32];
        Array.Fill(v, (byte)0x01);
        byte[] buf = new byte[32 + 1 + 32 + 32];
        byte[] retry = new byte[33];
        try
        {
            v.CopyTo(buf, 0); buf[32] = 0x00; x.CopyTo(buf, 33); h1.CopyTo(buf, 65);
            kKey = HMACSHA256.HashData(kKey, buf);
            v = HMACSHA256.HashData(kKey, v);

            v.CopyTo(buf, 0); buf[32] = 0x01; x.CopyTo(buf, 33); h1.CopyTo(buf, 65);
            kKey = HMACSHA256.HashData(kKey, buf);
            v = HMACSHA256.HashData(kKey, v);

            while (true)
            {
                v = HMACSHA256.HashData(kKey, v);
                BigInteger k = ToUnsigned(v);
                if (k.Sign > 0 && k < N)
                {
                    var pt = Multiply(new JacPoint(Gx, Gy, BigInteger.One), k);
                    if (!pt.IsInfinity)
                    {
                        BigInteger zInv = BigInteger.ModPow(pt.Z, PMinus2, P);
                        BigInteger r = ModP(pt.X * ModP(zInv * zInv)) % N;
                        if (r.Sign > 0)
                        {
                            BigInteger kInv = BigInteger.ModPow(k, NMinus2, N);
                            BigInteger s = (kInv * ((z + r * d) % N)) % N;
                            if (s.Sign > 0)
                            {
                                byte[] sig = new byte[64];
                                ToFixed32(r).CopyTo(sig, 0);
                                ToFixed32(s).CopyTo(sig, 32);
                                return sig;
                            }
                        }
                    }
                }
                v.CopyTo(retry, 0); retry[32] = 0x00;
                kKey = HMACSHA256.HashData(kKey, retry);
                v = HMACSHA256.HashData(kKey, v);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(x);
            CryptographicOperations.ZeroMemory(kKey);
            CryptographicOperations.ZeroMemory(v);
            CryptographicOperations.ZeroMemory(buf);
            CryptographicOperations.ZeroMemory(retry);
        }
    }

    internal static byte[] ToFixed32(BigInteger v)
    {
        byte[] raw = v.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length == 32) return raw;
        byte[] dst = new byte[32];
        Buffer.BlockCopy(raw, 0, dst, 32 - raw.Length, raw.Length);
        return dst;
    }

    private static bool TryParseSpki(byte[] spki, out BigInteger x, out BigInteger y)
    {
        x = y = BigInteger.Zero;
        try
        {
            var outer = new AsnReader(spki, AsnEncodingRules.DER);
            var seq = outer.ReadSequence();
            if (outer.HasData) return false;

            var alg = seq.ReadSequence();
            if (alg.ReadObjectIdentifier() != OidEcPublicKey) return false;
            if (alg.ReadObjectIdentifier() != OidNistP256) return false;
            if (alg.HasData) return false;

            byte[] bits = seq.ReadBitString(out int unusedBits);
            if (seq.HasData || unusedBits != 0 || bits.Length != 65 || bits[0] != 0x04) return false;

            BigInteger px = ToUnsigned(bits.AsSpan(1, 32));
            BigInteger py = ToUnsigned(bits.AsSpan(33, 32));
            if (px >= P || py >= P) return false;

            // Verify point lies on y^2 = x^3 - 3x + b (mod p).
            if (ModP(py * py) != ModP(ModP(px * px) * px - 3 * px + B)) return false;

            x = px;
            y = py;
            return true;
        }
        catch (AsnContentException) { return false; }
    }

    private static JacPoint Double(JacPoint pt)
    {
        if (pt.IsInfinity || pt.Y.IsZero) return JacPoint.Infinity;
        BigInteger z2 = ModP(pt.Z * pt.Z);
        BigInteger m = ModP(3 * ModP(pt.X - z2) * ModP(pt.X + z2));
        BigInteger y2 = ModP(pt.Y * pt.Y);
        BigInteger s = ModP(4 * pt.X * y2);
        BigInteger x3 = ModP(m * m - 2 * s);
        BigInteger y3 = ModP(m * (s - x3) - 8 * ModP(y2 * y2));
        BigInteger z3 = ModP(2 * pt.Y * pt.Z);
        return new JacPoint(x3, y3, z3);
    }

    private static JacPoint Add(JacPoint a, JacPoint b)
    {
        if (a.IsInfinity) return b;
        if (b.IsInfinity) return a;

        BigInteger az2 = ModP(a.Z * a.Z);
        BigInteger bz2 = ModP(b.Z * b.Z);
        BigInteger u1 = ModP(a.X * bz2);
        BigInteger u2 = ModP(b.X * az2);
        BigInteger s1 = ModP(a.Y * ModP(bz2 * b.Z));
        BigInteger s2 = ModP(b.Y * ModP(az2 * a.Z));

        BigInteger h = ModP(u2 - u1);
        BigInteger r = ModP(s2 - s1);
        if (h.IsZero) return r.IsZero ? Double(a) : JacPoint.Infinity;

        BigInteger h2 = ModP(h * h);
        BigInteger h3 = ModP(h2 * h);
        BigInteger u1h2 = ModP(u1 * h2);
        BigInteger x3 = ModP(r * r - h3 - 2 * u1h2);
        BigInteger y3 = ModP(r * (u1h2 - x3) - s1 * h3);
        BigInteger z3 = ModP(a.Z * b.Z * h);
        return new JacPoint(x3, y3, z3);
    }

    private static JacPoint Multiply(JacPoint basePt, BigInteger k)
    {
        var acc = JacPoint.Infinity;
        var addend = basePt;
        int bitLen = (int)k.GetBitLength();
        for (int i = 0; i < bitLen; i++)
        {
            if ((k & (BigInteger.One << i)) != 0) acc = Add(acc, addend);
            addend = Double(addend);
        }
        return acc;
    }

    private static BigInteger ModP(BigInteger v)
    {
        BigInteger r = v % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger ToUnsigned(ReadOnlySpan<byte> bigEndian) => new(bigEndian, isUnsigned: true, isBigEndian: true);

    private static BigInteger Hex(string hex) => new(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);
}
