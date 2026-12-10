using System;
using System.Collections.Concurrent;
using System.Linq;

namespace Y51_SE2Online.Core;

/// <summary>Discord join secrets, the se2.online join link, LFG lobby secrets and the Comms usage count. No native calls, so the tests build it.</summary>
internal static class DiscordJoins
{
	public const uint SteamAppId = 1133870;
	public const ulong GuildId = 1343415063440130071;
	public const string LinkChannel = "se2-online-lfg";
	public const string SecretPrefix = "dedicated:";
	public const string WebJoin = "https://se2.online/join/";

	/// <summary>The canonical address (IPv4:port or [IPv6]:port) or null.</summary>
	public static string Address(string text)
	{
		try { return string.IsNullOrWhiteSpace(text) ? null : ServerEndpoint.Parse(text).ToString(); }
		catch (FormatException) { return null; }
	}

	public static string Secret(string address) => Address(address) is { } a ? SecretPrefix + a : null;

	/// <summary>The server a join secret or party id names; co-op and foreign secrets give null.</summary>
	public static string AddressOf(string secret) =>
		secret != null && secret.Length <= 128 && secret.StartsWith(SecretPrefix, StringComparison.Ordinal) ? Address(secret.Substring(SecretPrefix.Length)) : null;

	public static string WebLink(string address) => Address(address) is { } a ? WebJoin + Uri.EscapeDataString(a) : null;

	public static string LaunchArg(string address) => MpOptions.Prefix + "autojoin:" + address;

	/// <summary>The value of a -y51online:autojoin: launch option, if any.</summary>
	public static string AutojoinArg(string[] args) =>
		args?.FirstOrDefault(a => a != null && a.StartsWith(MpOptions.Prefix + "autojoin:", StringComparison.OrdinalIgnoreCase)) is { } arg ? arg.Substring((MpOptions.Prefix + "autojoin:").Length) : null;

	/// <summary>One shared lobby per region and playstyle keeps the lobby count inside the Comms cap.</summary>
	public static string LobbySecret(string region, string playstyle) => "se2o-lfg-" + Slug(region) + "-" + Slug(playstyle);

	private static string Slug(string text)
	{
		string slug = new((text ?? "").ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9').Take(24).ToArray());
		return slug.Length == 0 || slug == "all" ? "any" : slug;
	}

	public static string Failure(string what, int status, bool retryable, float retryAfter, string error)
	{
		if (status == 429 || retryable && retryAfter > 0)
			return $"Discord is limiting how often SE2 Online can {what} (the beta cap is 100 requests per 2 hours). Try again in {Math.Max(1, (int)Math.Ceiling(retryAfter))} s.";
		return $"Discord could not {what}: {CommunityClient.Clean(error, 200)}";
	}

	private static readonly ConcurrentDictionary<string, int> Usage = new();

	public static int Count(string feature) => Usage.AddOrUpdate(feature, 1, (_, n) => n + 1);

	public static string UsageText() => string.Join(", ", Usage.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + " " + p.Value));
}
