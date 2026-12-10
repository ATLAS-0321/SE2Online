#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Y51_SE2Online.Net;

namespace Y51_SE2Online.Core;

/// <summary>
/// Host tickets (0.18.19+). A host proves to se2.online that it holds a release-signed build key and gets a 24-hour
/// ticket bound to that key and its Steam ID, signed by the site's attestation key. Players reject 0.18.19+ hosts
/// without a fresh ticket, so se2.online can revoke a leaked build key or refuse a blacklisted host, and the effect
/// reaches every player within a day. Nothing earlier is trusted: the site re-checks the key, the proof of possession,
/// the revocation list and the blacklist on every request. Wire format matches worker/attest.ts on the site.
/// What is sent: plugin version, build public key and certificate, the host's Steam ID, a salted SHA-256 of this
/// machine's network adapter addresses and OS install id (never the raw values), and a signature over them.
/// </summary>
public static class BuildTicket
{
    /// <summary>Public half of se2.online's ATTEST_KEY.</summary>
    public const string AttestKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEGjwisgfpOvCW8nmGKL66OFEP76okugRB8MrrUDE6EMCzKjOYw/UoHgTm7dWWf1ExlHM/2tTgYynKma5HC/zFPQ==";
    private const string Url = "https://se2.online/api/v1/attest";
    private const long SkewSeconds = 600;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly object Gate = new();
    private static (ulong HostId, string Ticket, long Expires) _current;
    private static CancellationTokenSource? _run;

    public static string Message(string version, string publicKey, ulong hostId, long expires) => $"Y51_SE2Online host ticket v1\n{version}\n{publicKey}\n{hostId}\n{expires}";

    /// <summary>The ticket to show players, or empty while none is held for this Steam ID.</summary>
    public static (string Ticket, long Expires) Current(ulong hostId)
    {
        lock (Gate) return _current.HostId == hostId && _current.Expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? (_current.Ticket, _current.Expires) : ("", 0);
    }

    public static bool Valid(string version, string publicKey, ulong hostId, string ticket, long expires, string attestKey = AttestKey)
    {
        if (ticket.Length == 0 || expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds() - SkewSeconds) return false;
        try
        {
            return P256Ecdsa.VerifySpki(Convert.FromBase64String(attestKey), SHA256.HashData(Encoding.UTF8.GetBytes(Message(version, publicKey, hostId, expires))), Convert.FromBase64String(ticket));
        }
        catch (Exception ex) when (ex is FormatException || ex is CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Keeps a ticket for this host: fetched now, refreshed after 6 hours, retried every 5 minutes on failure.</summary>
    public static void Start(ulong hostId, string version, IMpLog log)
    {
        if (BuildSeal.Own == null || hostId == 0) return;
        CancellationTokenSource run;
        lock (Gate)
        {
            _run?.Cancel();
            _run = run = new CancellationTokenSource();
            _current = (hostId, "", 0);
        }
        _ = Task.Run(async () =>
        {
            while (!run.IsCancellationRequested)
            {
                TimeSpan wait = TimeSpan.FromMinutes(5);
                try
                {
                    var (ticket, expires) = await Request(hostId, version, run.Token).ConfigureAwait(false);
                    lock (Gate) if (!run.IsCancellationRequested) _current = (hostId, ticket, expires);
                    wait = TimeSpan.FromHours(6);
                }
                catch (OperationCanceledException) when (run.IsCancellationRequested) { return; }
                catch (Exception ex) { log.Warn("host ticket: " + ex.Message + "; retrying in 5 minutes"); }
                try { await Task.Delay(wait, run.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        });
    }

    public static void Stop()
    {
        lock (Gate) { _run?.Cancel(); _run = null; _current = default; }
    }

    private static async Task<(string, long)> Request(ulong hostId, string version, CancellationToken ct)
    {
        var own = BuildSeal.Own ?? throw new InvalidOperationException("no build seal");
        string hardware = Hardware();
        long time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string signature = BuildSeal.Sign(SHA256.HashData(Encoding.UTF8.GetBytes($"Y51_SE2Online attest v1\n{version}\n{own.PublicKey}\n{hostId}\n{hardware}\n{time}")));
        string body = JsonSerializer.Serialize(new { version, publicKey = own.PublicKey, certificate = own.Certificate, steamId = hostId.ToString(), hardware, time, signature });
        using var response = await Http.PostAsync(Url, new StringContent(body, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"se2.online answered {(int)response.StatusCode}");
        using var doc = JsonDocument.Parse(text);
        string ticket = doc.RootElement.GetProperty("ticket").GetString() ?? "";
        long expires = doc.RootElement.GetProperty("expires").GetInt64();
        if (!Valid(version, own.PublicKey, hostId, ticket, expires)) throw new InvalidOperationException("se2.online sent a ticket that does not verify");
        return (ticket, expires);
    }

    /// <summary>Salted SHA-256 of this machine's wired and wireless adapter addresses and its OS install id. Survives
    /// reinstalling the server; changes with the hardware or the OS install.</summary>
    public static string Hardware()
    {
        string macs = "";
        try
        {
            macs = string.Join(",", NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)
                .Select(n => n.GetPhysicalAddress().ToString())
                .Where(a => a.Length == 12 && a != "000000000000" && (Convert.ToByte(a[..2], 16) & 2) == 0) // skip locally administered (random/virtual) addresses
                .Distinct().OrderBy(a => a, StringComparer.Ordinal));
        }
        catch (NetworkInformationException) { }
        string machine = "";
        try
        {
            if (OperatingSystem.IsWindows())
                machine = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", "") as string ?? "";
            else if (File.Exists("/etc/machine-id"))
                machine = File.ReadAllText("/etc/machine-id").Trim();
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"Y51_SE2Online hardware v1\n{macs}\n{machine}"))).ToLowerInvariant();
    }
}
