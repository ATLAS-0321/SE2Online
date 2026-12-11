using System;
using System.Collections.Generic;
using System.Linq;
using Keen.Game2.Simulation.GameSystems.ConnectedUsers;
using Keen.Game2.Simulation.Replication;
using Keen.Game2.Simulation.RuntimeSystems.WorldSettings;
using Keen.VRage.Core.Game.Components;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// SE2 4.2's own multiplayer for SE2 Online's Players screen (main thread): who the game sees connected, the persistent
/// world's members who are away, its join code and whether friends can join. One roster instead of two screens.
/// </summary>
internal static class KeenSession
{
	public readonly record struct Player(ulong SteamId, string Name, bool Connected, bool Host, int PingMs);

	/// <summary>What the Players screen shows, taken on the main thread once a second (the screen runs on the UI thread).</summary>
	public sealed record State(bool Hosting, bool Persistent, string? JoinCode, bool FriendsCanJoin, IReadOnlyList<Player> Players);

	public static volatile State Current = new(false, false, null, false, Array.Empty<Player>());
	private static long _nextTick;

	public static void Tick(long now)
	{
		if (now < _nextTick) return;
		_nextTick = now + 1000;
		try { Current = new State(Hosting, Persistent, JoinCode, FriendsCanJoin, Players(now)); }
		catch (Exception ex) { GameLog.Instance.WarnOnce("keen-session", "players: reading the game's session failed: " + ex.Message); }
	}

	private const long MembersRefreshMs = 30000;
	private static List<(ulong SteamId, string Name)> _members = new();
	private static long _membersAt = long.MinValue;
	private static bool _membersLoading;

	private static Keen.VRage.Core.Game.Systems.Session? Client => MpPlugin.App?.ClientSession();
	private static IGameHost? Host => Client is { } session ? GameEntityExtensions.TryGet<IGameHost>(session) : null;

	/// <summary>This PC hosts the world it plays (the game's co-op host).</summary>
	public static bool Hosting => Host != null;
	public static string? JoinCode => KeenCoop.HostJoinCode;
	public static bool Persistent => CloudWorldAccess.WorldKey(Client) != null;

	public static bool FriendsCanJoin => MpPlugin.App?.ServerSession()?.SessionComponents.TryGet<WorldSettingsSessionComponent>()?.FriendsCanJoin == true;

	public static void SetFriendsCanJoin(bool on) => Host?.SetFriendsCanJoin(on);

	/// <summary>The game's own Players screen shows SE2 Online's group (admin, moderator...) next to each name, like F3 does.</summary>
	public static void Install(HarmonyLib.Harmony harmony)
		=> harmony.Patch(HarmonyLib.AccessTools.PropertyGetter(typeof(Keen.Game2.Client.UI.TerminalScreen.Multiplayer.PlayerViewModel), "Name"),
			postfix: new HarmonyLib.HarmonyMethod(typeof(KeenSession), nameof(NamePostfix)));

	private static void NamePostfix(Keen.Game2.Client.UI.TerminalScreen.Multiplayer.PlayerViewModel __instance, ref string __result)
	{
		if (SteamUsers.SteamIdOf(__instance.User) is not ulong id || SyncEngine.AdminAccess.State.Players.FirstOrDefault(p => p.SteamId == id) is not { } player) return;
		if (player.Role == Sync.OnlineRole.Admin || (player.Group != null && player.Group != Sync.PermissionSet.DefaultGroup))
			__result += "  [" + (player.Group ?? "Admin") + "]";
	}

	/// <summary>The game service's invite dialog for this world (the invite carries the world's lobby).</summary>
	public static bool OpenInviteDialog() => Client is { } session && KeenCoop.OpenInviteDialog(session);

	public static async void RegenerateJoinCode()
	{
		if (Host is not { } host || MpPlugin.App is not { } app) return;
		try
		{
			await host.RegenerateJoinCode();
			KeenCoop.ReadJoinCode(app);
		}
		catch (Exception ex) { GameLog.Instance.Warn("players: a new join code failed: " + ex.Message); }
	}

	/// <summary>Players the game sees connected, then the persistent world's members who are away (host only).</summary>
	public static IReadOnlyList<Player> Players(long now)
	{
		var players = new List<Player>();
		// On SE2 Online's own netcode the game's connected users are SE2 Online's players again (a second "Game only" row).
		if (NetMode.Own) return players;
		if (Client?.SessionComponents.TryGet<ConnectedUsersSessionComponent>()?.ConnectedUsers is { } task && task.TryGetResult(out var list) && list.Users is { } users)
			foreach (var user in users)
				if (SteamUsers.SteamIdOf(user.GameServiceUser) is ulong id)
					players.Add(new Player(id, string.IsNullOrEmpty(user.DisplayName) ? id.ToString() : user.DisplayName, true, user.IsHost, (int)user.Ping.TotalMilliseconds));
		if (!Persistent) return players;
		RefreshMembers(now);
		foreach (var (id, name) in _members)
			if (players.All(p => p.SteamId != id)) players.Add(new Player(id, name, false, false, -1));
		return players;
	}

	public static void RemoveMember(ulong steamId)
	{
		CloudWorldAccess.RemoveMember(steamId);
		_members.RemoveAll(m => m.SteamId == steamId);
	}

	private static async void RefreshMembers(long now)
	{
		if (_membersLoading || now - _membersAt < MembersRefreshMs || !CloudWorldAccess.TryHost(out var service, out var world)) return;
		_membersLoading = true;
		_membersAt = now;
		try
		{
			var members = await service.GetWorldMembersAsync(world);
			_members = members.Select(m => SteamUsers.SteamIdOf(m.User) is ulong id ? (id, SteamName(id)) : (0UL, "")).Where(m => m.Item1 != 0).ToList();
		}
		catch (Exception ex) { GameLog.Instance.WarnOnce("cloud-members", "players: listing the persistent world's members failed: " + ex.Message); }
		finally { _membersLoading = false; }
	}

	private static string SteamName(ulong id)
	{
		try
		{
			string name = Steamworks.SteamFriends.GetFriendPersonaName(new Steamworks.CSteamID(id));
			return string.IsNullOrWhiteSpace(name) || name == "[unknown]" ? id.ToString() : name;
		}
		catch (InvalidOperationException) { return id.ToString(); }
	}
}
