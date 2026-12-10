using System;
using System.Globalization;
using System.Linq;
using Y51_SE2Online.Sync;

namespace Y51_SE2Online.Core;

public sealed class DirectoryListing
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "session";
    public string Name { get; set; } = "";
    public string WorldName { get; set; } = "";
    public string Description { get; set; } = "";
    public string SteamId { get; set; } = "0";
    public string Address { get; set; } = "";
    /// <summary>Publishing only: asks the directory to list the IP it sees the announce come from, with this port (0: list Address as sent).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int AutoAddressPort { get; set; }
    public int VirtualPort { get; set; } = MpOptions.DefaultVirtualPort;
    public int Players { get; set; }
    public int MaxPlayers { get; set; }
    public string PluginVersion { get; set; } = "";
    public string GameVersion { get; set; } = "";
    public int SyncVersion { get; set; }
    public bool FriendsOnly { get; set; }
    /// <summary>2-letter country code: configured by the host, or located by the directory from its IP; "" when unknown.</summary>
    public string Country { get; set; } = "";
    /// <summary>The host's Steam ping location (SteamNetworkingUtils string form), so players can estimate their ping without contacting it; "" when unknown.</summary>
    public string PingLocation { get; set; } = "";
    public ListingMod[] Mods { get; set; } = Array.Empty<ListingMod>();
    public string[] Tags { get; set; } = Array.Empty<string>();
    /// <summary>A co-op world (SE2 4.2) lists its game join code as a tag: the directory keeps only the fields it knows.</summary>
    public const string JoinCodeTag = "Join code ";
    public string? JoinCode() => Tags?.FirstOrDefault(t => t.StartsWith(JoinCodeTag, StringComparison.Ordinal))?.Substring(JoinCodeTag.Length);
    public DateTimeOffset UpdatedAt { get; set; }
    public string FavoriteKey => Kind + ":" + (Kind == "dedicated" && !string.IsNullOrEmpty(Address) ? Address : SteamId != "0" ? SteamId : Address);

    /// <summary>Every key a saved favorite may match. A dedicated server logs in to Steam anonymously, so its Steam id
    /// changes on each restart, and its listed address can change too (IPv4 or IPv6, a new IP); its name stays.</summary>
    public string[] FavoriteKeys => Kind != "dedicated" ? new[] { FavoriteKey }
        : new[] { Kind + ":" + Address, Kind + ":" + SteamId, Kind + ":name:" + Name }.Where(k => !k.EndsWith(':') && !k.EndsWith(":0")).Distinct().ToArray();
    /// <summary>"PvP" or "PvE" for a mode tag (0.15.3 and older published "PvP on" / "PvP off"); null for any other tag.</summary>
    public static string ModeOf(string tag) => tag switch { "PvP" or "PvP on" => "PvP", "PvE" or "PvP off" => "PvE", _ => null };
    /// <summary>The listing's mode, "-" when it doesn't say.</summary>
    public static string Mode(string[] tags) => tags?.Select(ModeOf).FirstOrDefault(m => m != null) ?? "-";
    /// <summary>Whether the host requires a password: from its "Password" tag, which hosts publish since 0.15.0; null for older listings.</summary>
    public bool? PasswordRequired() => AccessPublished() ? Tags?.Contains("Password") == true : null;
    /// <summary>Whether the host admits whitelisted players only ("Whitelist" tag, 0.15.0 and later); null for older listings.</summary>
    public bool? WhitelistOnly() => AccessPublished() ? Tags?.Contains("Whitelist") == true : null;
    private static readonly System.Text.RegularExpressions.Regex VersionPrefix = new(@"^(\d{1,6})\.(\d{1,6})\.(\d{1,6})", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private bool AccessPublished()
    {
        var m = VersionPrefix.Match(PluginVersion ?? "");
        return m.Success && new Version(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)) >= new Version(0, 15, 0);
    }
    public bool MatchesBuild(string pluginVersion, string gameVersion) => PluginVersion == pluginVersion && GameVersion == gameVersion && SyncVersion == SyncProtocol.Version;

    public void Validate()
    {
        if (Kind is not ("session" or "dedicated") || Id == null || Id.Length > 128 || string.IsNullOrWhiteSpace(Name) || Name.Length > 100 || WorldName == null || WorldName.Length > 120 || Description == null || Description.Length > 1000) throw new FormatException("The listing contains invalid server information.");
        if (!ulong.TryParse(SteamId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) || (id == 0 && (Kind != "dedicated" || string.IsNullOrEmpty(Address)))) throw new FormatException("The listing has no valid Steam identity.");
        if (!string.IsNullOrEmpty(Address))
        {
            try { ServerEndpoint.Parse(Address); }
            catch (FormatException) when (id != 0 && ValidHostAddress(Address)) { }
        }
        if (VirtualPort < 0 || VirtualPort > 65535 || AutoAddressPort < 0 || AutoAddressPort > 65535 || Players < 0 || MaxPlayers < 1 || MaxPlayers > 1024 || Players > MaxPlayers || Tags == null || Tags.Length > 8 || PluginVersion == null || PluginVersion.Length > 100 || GameVersion == null || GameVersion.Length > 100 || SyncVersion < 1 || (Country ??= "").Length > 8) throw new FormatException("The listing contains invalid player or version information.");
        if ((PingLocation ??= "").Length > MaxPingLocation) throw new FormatException("The listing contains an invalid ping location.");
        Mods ??= Array.Empty<ListingMod>();
        if (Mods.Length > WorldMods.MaxMods || Mods.Any(m => m == null || !ulong.TryParse(m.Id, NumberStyles.None, CultureInfo.InvariantCulture, out _) || (m.Name ?? "").Length > 120 || m.Size < 0))
            throw new FormatException("The listing contains an invalid mod list.");
    }

    public const int MaxPingLocation = 1024;

    private static bool ValidHostAddress(string address)
    {
        int split = address.LastIndexOf(':');
        return address.Length <= 253 && split > 0 && int.TryParse(address.Substring(split + 1), out int port) && port is >= 1 and <= 65535
            && Uri.CheckHostName(address.Substring(0, split)) == UriHostNameType.Dns;
    }
}

/// <summary>A mod the listed world runs, as its host reports it: Workshop item id ("0" for a local mod), title and size on disk (0 when unknown).</summary>
public sealed record ListingMod(string Id, string Name, long Size)
{
    public string Describe() => (Id == "0" ? "Local mod (not on the Workshop)" : "Workshop ID " + Id) + (Size > 0 ? ", " + ModDownloads.Size((ulong)Size) : "");

    public static string Total(ListingMod[] mods) => mods == null || mods.Length == 0 ? "None"
        : mods.Length + (mods.Length == 1 ? " mod" : " mods") + (mods.Any(m => m.Size > 0) ? ", " + ModDownloads.Size((ulong)mods.Sum(m => m.Size)) : "");
}
