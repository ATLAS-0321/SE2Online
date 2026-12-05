using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Y51_SE2Online.Core;

public sealed class CommunityException(string message, int status = 0) : Exception(message)
{
	public int Status { get; } = status;
}

public sealed class CommunityDiscord { public bool Linked { get; set; } public string Name { get; set; } }

public sealed class CommunityProfile
{
	public string SteamId { get; set; } = "";
	public string Name { get; set; } = "";
	public string Avatar { get; set; } = "";
	public string Bio { get; set; } = "";
	public string Region { get; set; } = "";
	public string[] Playstyles { get; set; } = [];
	public CommunityDiscord Discord { get; set; }
	public long Joined { get; set; }
	public int Posts { get; set; }
	public int Recommendations { get; set; }
	public string[] Badges { get; set; } = [];
	public string Privacy { get; set; } = "public";
	public bool Hidden { get; set; }
	public bool? Online { get; set; }
	public long? Playtime { get; set; }
	public int? Followers { get; set; }
	public int? Following { get; set; }
	public int? Friends { get; set; }
	public int? Events { get; set; }
	public CommunityShowcase Showcase { get; set; }
	public CommunityRelation Relation { get; set; }
	public bool CanPost { get; set; }
	public bool Admin { get; set; }
}

public sealed class CommunityShowcase { public string Kind { get; set; } = ""; public string Id { get; set; } = ""; public string Title { get; set; } = ""; public string Url { get; set; } = ""; public string Image { get; set; } }
public sealed class CommunityRelation { public bool Following { get; set; } public bool FollowsYou { get; set; } public bool Muted { get; set; } }

public sealed class CommunityRef
{
	public string SteamId { get; set; } = "";
	public string Name { get; set; } = "";
	public string Avatar { get; set; } = "";
	public string[] Badges { get; set; } = [];
	public bool? Online { get; set; }
}

public sealed class CommunityMedia { public string Id { get; set; } = ""; public string Url { get; set; } = ""; public int Width { get; set; } public int Height { get; set; } }
public sealed class CommunityWorkshop { public string Id { get; set; } = ""; public string Title { get; set; } = ""; public string Preview { get; set; } = ""; }

public sealed class CommunityPost
{
	public string Id { get; set; } = "";
	public string Category { get; set; } = "";
	public string Title { get; set; } = "";
	public string Text { get; set; } = "";
	public CommunityRef Author { get; set; }
	public long Created { get; set; }
	public long? Edited { get; set; }
	public int Score { get; set; }
	public int MyVote { get; set; }
	public int Replies { get; set; }
	public bool Pinned { get; set; }
	public bool Locked { get; set; }
	public string CrewId { get; set; }
	public CommunityMedia[] Images { get; set; } = [];
	public CommunityWorkshop Workshop { get; set; }
}

public sealed class CommunityReply
{
	public string Id { get; set; } = "";
	public string PostId { get; set; } = "";
	public string Text { get; set; } = "";
	public CommunityRef Author { get; set; }
	public long Created { get; set; }
	public long? Edited { get; set; }
	public int Score { get; set; }
	public int MyVote { get; set; }
}

public sealed class CommunityNote { public CommunityRef Author { get; set; } public string Text { get; set; } = ""; public long Created { get; set; } }

public sealed class CommunityServer
{
	public string Key { get; set; } = "";
	public string Name { get; set; } = "";
	public string Address { get; set; } = "";
	public string ListingId { get; set; }
	public bool Online { get; set; }
	public int Players { get; set; }
	public int MaxPlayers { get; set; }
	public int Recommendations { get; set; }
	public bool Mine { get; set; }
	public CommunityNote[] Notes { get; set; } = [];
	public string[] Tags { get; set; } = [];
	public string Owner { get; set; }
	public double? Rating { get; set; }
	public int Reviews { get; set; }
}

public sealed class CommunityNotice { public string Id { get; set; } = ""; public string Kind { get; set; } = ""; public CommunityRef Actor { get; set; } public string Target { get; set; } = ""; public string Text { get; set; } = ""; public long Created { get; set; } public bool Read { get; set; } }
public sealed class CommunityNoticePage { public int Unread { get; set; } public CommunityNotice[] Notifications { get; set; } = []; public string Next { get; set; } }

public sealed class CommunityCrew
{
	public string Id { get; set; } = "";
	public string Name { get; set; } = "";
	public string Tag { get; set; } = "";
	public string Description { get; set; } = "";
	public string Region { get; set; } = "";
	public string[] Playstyles { get; set; } = [];
	public bool Recruiting { get; set; }
	public CommunityLfgServer Server { get; set; }
	public CommunityRef Owner { get; set; }
	public int Members { get; set; }
}

public sealed class CommunityCrewMember { public CommunityRef Profile { get; set; } public string Role { get; set; } = ""; public string Kind { get; set; } = ""; }
public sealed class CommunityCrewPage
{
	public CommunityCrew Crew { get; set; }
	public CommunityCrewMember[] Members { get; set; } = [];
	public CommunityCrewMember[] Requests { get; set; } = [];
	public string MyRole { get; set; }
	public string MyRequest { get; set; }
	public CommunityEvent[] Events { get; set; } = [];
	public CommunityPost[] Posts { get; set; } = [];
}

public sealed class CommunityEventCrew { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Tag { get; set; } = ""; }
public sealed class CommunityEvent
{
	public string Id { get; set; } = "";
	public string Title { get; set; } = "";
	public string Description { get; set; } = "";
	public long Starts { get; set; }
	public int Minutes { get; set; }
	public CommunityLfgServer Server { get; set; }
	public CommunityEventCrew Crew { get; set; }
	public CommunityRef Host { get; set; }
	public int Going { get; set; }
	public int Maybe { get; set; }
	public string Mine { get; set; }
}

public sealed class CommunityEventPage { public CommunityEvent Event { get; set; } public CommunityRef[] Going { get; set; } = []; public CommunityRef[] Maybe { get; set; } = []; }
public sealed class CommunityReviewReply { public string Text { get; set; } = ""; public long Created { get; set; } }
public sealed class CommunityReview { public CommunityRef Author { get; set; } public int Rating { get; set; } public string Text { get; set; } = ""; public long Created { get; set; } public CommunityReviewReply Reply { get; set; } }
public sealed class CommunityServerPage { public CommunityServer Server { get; set; } public CommunityRef Owner { get; set; } public CommunityReview[] Reviews { get; set; } = []; public CommunityReview Mine { get; set; } }
public sealed class CommunitySearch
{
	public CommunityPost[] Posts { get; set; } = [];
	public CommunityCrew[] Crews { get; set; } = [];
	public CommunityServer[] Servers { get; set; } = [];
	public CommunityEvent[] Events { get; set; } = [];
	public CommunityRef[] Players { get; set; } = [];
}

public sealed class CommunityLfgServer { public string Name { get; set; } = ""; public string Address { get; set; } = ""; }

public sealed class CommunityLfg
{
	public CommunityRef Author { get; set; }
	public string Region { get; set; } = "";
	public string[] Playstyles { get; set; } = [];
	public string Message { get; set; } = "";
	public CommunityLfgServer Server { get; set; }
	public long Created { get; set; }
	public long Expires { get; set; }
}

public sealed class CommunitySignIn { public string Token { get; set; } = ""; public long ExpiresAt { get; set; } public CommunityProfile Profile { get; set; } }
public sealed class CommunityPostPage { public CommunityPost[] Posts { get; set; } = []; public string Next { get; set; } }
public sealed class CommunityThread { public CommunityPost Post { get; set; } public CommunityReply[] Replies { get; set; } = []; }
public sealed class CommunityDiscordToken { public bool Linked { get; set; } public string AccessToken { get; set; } = ""; public string RefreshToken { get; set; } public long ExpiresIn { get; set; } }
public sealed class CommunityVote { public int Score { get; set; } public int MyVote { get; set; } }
public sealed class CommunityJoin { public bool Joined { get; set; } public bool Requested { get; set; } public bool Invited { get; set; } }

/// <summary>Client for the se2.online community API (G:\SE2OnlineSite\COMMUNITY-API.md). Every call throws <see cref="CommunityException"/> with text for the player.</summary>
public sealed class CommunityClient : IDisposable
{
	public const string Service = "https://se2.online/api/v1/community/";
	public static readonly string[] Categories = ["general", "lfg", "servers", "builds", "help", "news"];
	public static readonly string[] Sorts = ["hot", "new", "top"];
	public static readonly string[] Regions = ["NA", "EU", "SA", "AS", "OC", "AF"];
	public static readonly string[] Playstyles = ["survival", "creative", "pvp", "pve", "building", "mining", "roleplay"];

	private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
	private readonly HttpClient _http;
	private readonly Uri _base;

	/// <summary>Bearer token from sign-in; null browses read-only.</summary>
	public string Token { get; set; }

	public CommunityClient(string pluginVersion, string service = Service, HttpMessageHandler handler = null)
	{
		DirectoryClient.ValidateServiceUrl(service);
		_base = new Uri(service.TrimEnd('/') + "/");
		_http = handler == null ? new HttpClient() : new HttpClient(handler);
		_http.Timeout = TimeSpan.FromSeconds(10);
		_http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent(pluginVersion));
	}

	public Task<CommunitySignIn> SignInAsync(string ticketHex) => Send<CommunitySignIn>(HttpMethod.Post, "auth/steam", new { ticket = ticketHex });
	public Task<CommunityProfile> MeAsync() => Send<CommunityProfile>(HttpMethod.Get, "me");

	public Task<CommunityPostPage> PostsAsync(string category, string sort, string before = null, string crew = null) =>
		Send<CommunityPostPage>(HttpMethod.Get, "posts" + Query(("category", category), ("sort", sort), ("before", before), ("crew", crew), ("limit", "50")));

	public Task<CommunityThread> ThreadAsync(string id) => Send<CommunityThread>(HttpMethod.Get, "posts/" + Uri.EscapeDataString(id));
	public Task<CommunityPost> CreatePostAsync(string category, string title, string text, string crewId = null) => Send<CommunityPost>(HttpMethod.Post, "posts", new { category, title, text, crewId });
	public Task<CommunityPost> EditPostAsync(string id, string title, string text) => Send<CommunityPost>(HttpMethod.Patch, "posts/" + Uri.EscapeDataString(id), new { title, text });
	public Task DeletePostAsync(string id) => Send<JsonElement>(HttpMethod.Delete, "posts/" + Uri.EscapeDataString(id));
	public Task DeleteReplyAsync(string id) => Send<JsonElement>(HttpMethod.Delete, "replies/" + Uri.EscapeDataString(id));
	public Task<CommunityVote> ReplyVoteAsync(string id, int value) => Send<CommunityVote>(HttpMethod.Post, "replies/" + Uri.EscapeDataString(id) + "/vote", new { value = Math.Sign(value) });
	public Task ReportAsync(string kind, string id, string reason) => Send<JsonElement>(HttpMethod.Post, "report", new { kind, id, reason });

	public Task<CommunityProfile> UpdateMeAsync(string bio, string region, string[] playstyles, string privacy) => Send<CommunityProfile>(HttpMethod.Patch, "me", new { bio, region, playstyles, privacy });
	public Task<CommunityProfile> ProfileAsync(string steamId) => Send<CommunityProfile>(HttpMethod.Get, "profiles/" + Uri.EscapeDataString(steamId));
	public async Task<CommunityRef[]> FriendsAsync(string steamId = null) =>
		(await Send<FriendList>(HttpMethod.Get, steamId == null ? "me/friends" : "profiles/" + Uri.EscapeDataString(steamId) + "/friends").ConfigureAwait(false))?.Friends ?? [];
	public Task<CommunityRelation> FollowAsync(string steamId) => Send<CommunityRelation>(HttpMethod.Post, "follows", new { steamId });
	public Task UnfollowAsync(string steamId) => Send<JsonElement>(HttpMethod.Delete, "follows/" + Uri.EscapeDataString(steamId));
	public Task MuteAsync(string steamId) => Send<JsonElement>(HttpMethod.Post, "mutes", new { steamId });
	public Task UnmuteAsync(string steamId) => Send<JsonElement>(HttpMethod.Delete, "mutes/" + Uri.EscapeDataString(steamId));

	public Task<CommunityNoticePage> NoticesAsync(string before = null) => Send<CommunityNoticePage>(HttpMethod.Get, "notifications" + Query(("before", before)));
	public Task<CommunityNoticePage> ReadNoticesAsync(string[] ids = null) => Send<CommunityNoticePage>(HttpMethod.Post, "notifications/read", new { ids });

	public async Task<CommunityCrew[]> CrewsAsync(string q, bool recruiting) =>
		(await Send<CrewList>(HttpMethod.Get, "crews" + Query(("q", q), ("recruiting", recruiting ? "1" : null))).ConfigureAwait(false))?.Crews ?? [];
	public Task<CommunityCrewPage> CrewAsync(string id) => Send<CommunityCrewPage>(HttpMethod.Get, "crews/" + Uri.EscapeDataString(id));
	public Task<CommunityCrew> CreateCrewAsync(object fields) => Send<CommunityCrew>(HttpMethod.Post, "crews", fields);
	public Task<CommunityCrew> EditCrewAsync(string id, object fields) => Send<CommunityCrew>(HttpMethod.Patch, "crews/" + Uri.EscapeDataString(id), fields);
	public Task DeleteCrewAsync(string id) => Send<JsonElement>(HttpMethod.Delete, "crews/" + Uri.EscapeDataString(id));
	public Task<CommunityJoin> JoinCrewAsync(string id) => Send<CommunityJoin>(HttpMethod.Post, "crews/" + Uri.EscapeDataString(id) + "/join", new { });
	public Task<CommunityJoin> AddCrewMemberAsync(string id, string steamId) => Send<CommunityJoin>(HttpMethod.Post, "crews/" + Uri.EscapeDataString(id) + "/members", new { steamId });
	public Task DropCrewRequestAsync(string id, string steamId) => Send<JsonElement>(HttpMethod.Delete, "crews/" + Uri.EscapeDataString(id) + "/requests/" + Uri.EscapeDataString(steamId));
	public Task SetCrewRoleAsync(string id, string steamId, string role) => Send<JsonElement>(HttpMethod.Patch, "crews/" + Uri.EscapeDataString(id) + "/members/" + Uri.EscapeDataString(steamId), new { role });
	public Task RemoveCrewMemberAsync(string id, string steamId) => Send<JsonElement>(HttpMethod.Delete, "crews/" + Uri.EscapeDataString(id) + "/members/" + Uri.EscapeDataString(steamId));

	public async Task<CommunityEvent[]> EventsAsync(string scope, string crew = null) =>
		(await Send<EventList>(HttpMethod.Get, "events" + Query(("scope", scope), ("crew", crew))).ConfigureAwait(false))?.Events ?? [];
	public Task<CommunityEventPage> EventAsync(string id) => Send<CommunityEventPage>(HttpMethod.Get, "events/" + Uri.EscapeDataString(id));
	public Task<CommunityEvent> CreateEventAsync(string title, string description, long starts, int minutes, CommunityLfgServer server, string crewId) =>
		Send<CommunityEvent>(HttpMethod.Post, "events", new { title, description, starts, minutes, server, crewId });
	public Task DeleteEventAsync(string id) => Send<JsonElement>(HttpMethod.Delete, "events/" + Uri.EscapeDataString(id));
	public Task<CommunityEvent> RsvpAsync(string id, string status) => Send<CommunityEvent>(HttpMethod.Put, "events/" + Uri.EscapeDataString(id) + "/rsvp", new { status });

	public Task<CommunityServerPage> ServerPageAsync(string key) => Send<CommunityServerPage>(HttpMethod.Get, "servers/detail" + Query(("key", key)));
	public Task<CommunityReview> ReviewAsync(string key, int rating, string text) => Send<CommunityReview>(HttpMethod.Put, "servers/review", new { key, rating = Math.Clamp(rating, 1, 5), text });
	public Task DeleteReviewAsync(string key) => Send<JsonElement>(HttpMethod.Delete, "servers/review", new { key });
	public Task<CommunitySearch> SearchAsync(string q) => Send<CommunitySearch>(HttpMethod.Get, "search" + Query(("q", q)));

	/// <summary>The se2.online page that joins this address from a browser, for sharing.</summary>
	public string JoinLink(string address) => new Uri(_base, "/join/" + Uri.EscapeDataString(address)).AbsoluteUri;
	public string SiteLink(string path) => new Uri(_base, path).AbsoluteUri;

	public const int MediaLimit = 8 * 1024 * 1024;
	/// <summary>Downloads a post image (relative se2.online path) or a Steam Workshop preview; other hosts are refused.</summary>
	public async Task<byte[]> MediaAsync(string url)
	{
		if (!Uri.TryCreate(_base, url, out var uri)) throw new CommunityException("That image link is not valid.");
		bool site = uri.Scheme == _base.Scheme && uri.Host == _base.Host;
		bool steam = uri.Scheme == "https" && (uri.Host == "images.steamusercontent.com" || uri.Host == "steamuserimages-a.akamaihd.net");
		if (!site && !steam) throw new CommunityException("That image is not hosted on se2.online or Steam.");
		try
		{
			using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode) throw new CommunityException($"The image could not be downloaded ({(int)response.StatusCode}).");
			return await ReadBounded(response, MediaLimit).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException or InvalidDataException) { throw new CommunityException("The image could not be downloaded."); }
	}
	public Task<CommunityReply> ReplyAsync(string postId, string text) => Send<CommunityReply>(HttpMethod.Post, "posts/" + Uri.EscapeDataString(postId) + "/replies", new { text });
	public Task<CommunityVote> VoteAsync(string postId, int value) => Send<CommunityVote>(HttpMethod.Post, "posts/" + Uri.EscapeDataString(postId) + "/vote", new { value = Math.Sign(value) });

	public async Task<CommunityServer[]> RecommendedAsync() => (await Send<ServerList>(HttpMethod.Get, "servers/recommended?limit=50").ConfigureAwait(false))?.Servers ?? [];
	public Task RecommendAsync(string key, string name, string address, string note) => Send<JsonElement>(HttpMethod.Post, "servers/recommend", new { key, name, address, note = string.IsNullOrWhiteSpace(note) ? null : note });
	public Task UnrecommendAsync(string key) => Send<JsonElement>(HttpMethod.Delete, "servers/recommend", new { key });

	public async Task<CommunityLfg[]> LfgAsync(string region, string playstyle) =>
		(await Send<LfgList>(HttpMethod.Get, "lfg" + Query(("region", region), ("playstyle", playstyle))).ConfigureAwait(false))?.Entries ?? [];
	public Task<CommunityLfg> PutLfgAsync(string message, string region, string[] playstyles, CommunityLfgServer server, int hours) =>
		Send<CommunityLfg>(HttpMethod.Put, "lfg", new { message, region, playstyles, server, hours = Math.Clamp(hours, 1, 12) });
	public Task DeleteLfgAsync() => Send<JsonElement>(HttpMethod.Delete, "lfg");

	public Task<CommunityDiscordToken> DiscordTokenAsync() => Send<CommunityDiscordToken>(HttpMethod.Post, "discord/token", new { });
	public Task DiscordLobbyAdminAsync(string lobbyId) => Send<JsonElement>(HttpMethod.Post, "discord/lobby-admin", new { lobbyId });
	public Task DiscordReportAsync(string discordId, string name, string reason, string text) => Send<JsonElement>(HttpMethod.Post, "discord/report", new { discordId, name, reason, text });
	public Task<CommunityDiscord> DiscordLinkedAsync(string accessToken) => Send<CommunityDiscord>(HttpMethod.Post, "discord/linked", new { accessToken });

	/// <summary>Starts <paramref name="call"/> on the calling thread, so the arguments it reads (often control values) are read
	/// there; a throw comes back as a faulted task.</summary>
	public static Task<T> Begin<T>(CommunityClient client, Func<CommunityClient, Task<T>> call)
	{
		try { return call(client) ?? Task.FromResult<T>(default); }
		catch (Exception ex) { return Task.FromException<T>(ex); }
	}

	public static string UserAgent(string pluginVersion) => "Y51_SE2Online/" + new string((pluginVersion ?? "").TakeWhile(c => char.IsLetterOrDigit(c) || c is '.' or '-').ToArray());

	private sealed class ServerList { public CommunityServer[] Servers { get; set; } }
	private sealed class LfgList { public CommunityLfg[] Entries { get; set; } }
	private sealed class FriendList { public CommunityRef[] Friends { get; set; } }
	private sealed class CrewList { public CommunityCrew[] Crews { get; set; } }
	private sealed class EventList { public CommunityEvent[] Events { get; set; } }

	private static string Query(params (string Key, string Value)[] pairs)
	{
		string query = string.Join("&", pairs.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
		return query.Length == 0 ? "" : "?" + query;
	}

	private async Task<T> Send<T>(HttpMethod method, string path, object body = null)
	{
		using var request = new HttpRequestMessage(method, new Uri(_base, path));
		if (Token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
		if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
		try
		{
			using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
			byte[] bytes = await ReadBounded(response, 2 * 1024 * 1024).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode) throw new CommunityException(ErrorText(bytes) ?? $"se2.online answered {(int)response.StatusCode}.", (int)response.StatusCode);
			return bytes.Length == 0 ? default : JsonSerializer.Deserialize<T>(bytes, Json);
		}
		catch (CommunityException) { throw; }
		catch (TaskCanceledException) { throw new CommunityException("se2.online did not answer in time."); }
		catch (HttpRequestException) { throw new CommunityException("Could not reach se2.online."); }
		catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException) { throw new CommunityException("se2.online sent an answer this version cannot read."); }
	}

	private static string ErrorText(byte[] bytes)
	{
		try
		{
			using var doc = JsonDocument.Parse(bytes);
			return doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? Clean(e.GetString(), 200) : null;
		}
		catch (JsonException) { return null; }
	}

	private static async Task<byte[]> ReadBounded(HttpResponseMessage response, int limit)
	{
		if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException();
		await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
		using var buffer = new MemoryStream();
		var chunk = new byte[8192];
		int count;
		while ((count = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
		{
			if (buffer.Length + count > limit) throw new InvalidDataException();
			buffer.Write(chunk, 0, count);
		}
		return buffer.ToArray();
	}

	/// <summary>Server text for display: control characters dropped (newlines kept when asked), clamped to <paramref name="max"/> characters.</summary>
	public static string Clean(string text, int max, bool multiline = false)
	{
		if (string.IsNullOrEmpty(text)) return "";
		var sb = new StringBuilder(Math.Min(text.Length, max + 1));
		foreach (char c in text)
		{
			if (sb.Length > max) break;
			if (c == '\n' && multiline) sb.Append(c);
			else if (!char.IsControl(c) && c is not ('\u200B' or '\u202E' or '\u202D' or '\u2066' or '\u2067' or '\u2068' or '\u2069')) sb.Append(c);
		}
		return sb.Length > max ? sb.ToString(0, max - 3) + "..." : sb.ToString();
	}

	/// <summary>"3 h ago" style age for a unix-ms time.</summary>
	public static string Age(long unixMs, long nowMs)
	{
		long s = Math.Max(0, (nowMs - unixMs) / 1000);
		return s < 60 ? "just now" : s < 3600 ? s / 60 + " min ago" : s < 86400 ? s / 3600 + " h ago" : s / 86400 + " d ago";
	}

	public void Dispose() => _http.Dispose();
}
