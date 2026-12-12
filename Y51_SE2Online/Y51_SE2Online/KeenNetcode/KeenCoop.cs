using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using HarmonyLib;
using Keen.Game2.Game.Networking;
using Keen.Game2.OutOfProcess;
using Keen.VRage.Core.Services.Data;
using Keen.VRage.Core.Services.Networking;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Co-op on SE2 4.2's own netcode (NetMode.Coop): hands the game's connection to <see cref="Net.KeenLink"/> so SE2 Online's
/// features ride it, and on the host parks every player's hello until SE2 Online's join check (password, bans, whitelist,
/// version, full) admits that Steam id. The game's networking runs on its network job; NetSession on its own thread, so
/// decisions cross over through concurrent queues and apply in the Poll postfixes. (0.16's KeenNet, on 4.2.)
/// </summary>
internal static class KeenCoop
{
	private static IMpLog _log = GameLog.Instance;
	/// <summary>The hosted co-op world's game join code (main thread writes, the sessions list reads); null until the game made one.</summary>
	internal static volatile string? HostJoinCode;

	/// <summary>The game service's invite dialog for this world's game session (the invite carries the world's lobby).</summary>
	internal static bool OpenInviteDialog(Keen.VRage.Core.Game.Systems.Session client)
	{
		if (client.ExternalServices?.TryGet<Keen.VRage.Core.Services.GameSessions.IGameSessionProvider>() is not { } provider
			|| !provider.GameSession.TryGetResult(out var session) || session is not Keen.VRage.Core.Services.GameSessions.IInvitableGameSession invitable) return false;
		invitable.OpenInviteDialog();
		return true;
	}

	// The game's GameSessionHostComponent sits on the core scene, not the server entity; it registers itself as a session service.
	internal static void ReadJoinCode(Keen.Game2.GameAppComponent app)
		=> HostJoinCode = app.ServerSession()?.ExternalServices?.TryGet<Keen.VRage.Core.Services.GameSessions.IHostedGameSessionProvider>() is { } provider
			&& provider.HostedGameSession.TryGetResult(out var hosted) ? hosted.JoinCode?.ToString() : null;

	private static GameServerNetworkingComponent? _server;

	private static GameClientNetworkingComponent? _client;

	// Steam id -> when SE2 Online admitted it. One admission lets one hello through, within AdmissionMs.
	private static readonly ConcurrentDictionary<ulong, long> Admitted = new();

	private const long AdmissionMs = 120000;

	private static readonly ConcurrentDictionary<ulong, string> Refused = new();

	// Hellos waiting for SE2 Online's join check: when each arrived, and the hello itself (build and transport tables).
	private static readonly Dictionary<GameServiceUser, (long Since, byte[] Hello)> Held = new();

	private static readonly ConcurrentQueue<(GameServiceUser User, string Why)> Kicks = new();

	private static readonly ConcurrentQueue<(GameServiceUser User, string Why)> HostGone = new();

	private static readonly ConcurrentQueue<(GameServiceUser User, string Why)> ClientGone = new();

	private static bool _inReplay;

	/// <summary>Set while an SE2 Online co-op host session runs; until then the game's hello waits (the session starts with the world).</summary>
	public static volatile bool HostingActive;

	public static IPeerToPeerSession? ServerComms { get; private set; }

	public static IPeerToPeerSession? ClientComms { get; private set; }

	public static GameServiceUser? ClientServer { get; private set; }

	/// <summary>Counts the game's client connections (a new one per join); the Steam session under them stays the same.</summary>
	public static int ClientJoin { get; private set; }

	public static void Install(Harmony harmony, IMpLog log)
	{
		_log = log;
		var server = typeof(GameServerNetworkingComponent);
		var client = typeof(GameClientNetworkingComponent);
		harmony.Patch(AccessTools.Method(server, "Poll"), postfix: Hook(nameof(ServerPollPostfix)));
		harmony.Patch(AccessTools.Method(server, "HandleClientHello"), prefix: Hook(nameof(HelloPrefix)));
		harmony.Patch(AccessTools.Method(server, "Destroy"), prefix: Hook(nameof(ServerDestroyPrefix)));
		harmony.Patch(AccessTools.Method(client, "Poll"), postfix: Hook(nameof(ClientPollPostfix)));
		harmony.Patch(AccessTools.Method(client, "Destroy"), prefix: Hook(nameof(ClientDestroyPrefix)));
		var users = typeof(Keen.Game2.Simulation.GameSystems.ConnectedUsers.ConnectedUsersServerSessionComponent);
		harmony.Patch(AccessTools.Method(users, "OnClientConnected"), postfix: Hook(nameof(ClientConnectedPostfix)));
		harmony.Patch(AccessTools.Method(users, "OnClientDisconnected"), postfix: Hook(nameof(ClientDisconnectedPostfix)));
	}

	// The game's ClientId of each connected player and its game user: admin and access checks find the Steam account
	// behind a request by it (ServerAccess.SteamOfCaller).
	private static readonly ConcurrentDictionary<int, GameServiceUser> UserOfClient = new();

	private static void ClientConnectedPostfix(Keen.VRage.Multiplayer.ClientId clientId, GameServiceUser user) => UserOfClient[clientId.Id] = user;

	private static void ClientDisconnectedPostfix(Keen.VRage.Multiplayer.ClientId clientId) => UserOfClient.TryRemove(clientId.Id, out _);

	public static ulong SteamOfClient(Keen.VRage.Multiplayer.ClientId client) => UserOfClient.TryGetValue(client.Id, out var user) && SteamIdOf(user) is ulong id ? id : 0;

	private static HarmonyMethod Hook(string name) => new(typeof(KeenCoop), name);

	public static ulong? SteamIdOf(GameServiceUser user) => SteamUsers.SteamIdOf(user);

	/// <summary>SE2 Online's join check passed: the player's parked hello goes on to the game's handshake.</summary>
	public static void Admit(ulong steamId)
	{
		Refused.TryRemove(steamId, out _);
		Admitted[steamId] = Environment.TickCount64;
	}

	private static bool IsAdmitted(ulong steamId) => Admitted.TryGetValue(steamId, out long since) && Environment.TickCount64 - since < AdmissionMs;

	private static bool TakeAdmission(ulong steamId) => Admitted.TryRemove(steamId, out long since) && Environment.TickCount64 - since < AdmissionMs;

	/// <summary>Drops admissions not yet used: a ban, whitelist or password change applies to players still joining.</summary>
	public static void ForgetAdmissions() => Admitted.Clear();

	/// <summary>SE2 Online refused the player: the game rejects its hello (after SE2 Online's reason was sent).</summary>
	public static void Refuse(ulong steamId, string why)
	{
		Admitted.TryRemove(steamId, out _);
		Refused[steamId] = why;
	}

	public static void Kick(GameServiceUser user, string why)
	{
		if (SteamIdOf(user) is ulong id) Admitted.TryRemove(id, out _);
		Kicks.Enqueue((user, why));
	}

	public static bool TryTakeDisconnect(bool host, out GameServiceUser user, out string why)
	{
		bool ok = (host ? HostGone : ClientGone).TryDequeue(out var item);
		(user, why) = item;
		return ok;
	}

	public static void ResetHost()
	{
		Admitted.Clear();
		Refused.Clear();
		lock (Held) Held.Clear();
	}

	private static bool HelloPrefix(GameServerNetworkingComponent __instance, GameServiceUser peer, ReadOnlySpan<byte> content)
	{
		if (_inReplay || __instance._validatedPeers.ContainsKey(peer)) return true;
		ulong? steamId = SteamIdOf(peer);
		if (steamId is ulong id && TakeAdmission(id)) return true;
		if (steamId == null)
		{
			_log.Warn($"co-op gate: refusing {peer} (no Steam id)");
			Reject(__instance, peer);
			return false;
		}
		// Same rule as the host's own Steam link: the allow list and friends-only setting refuse before any join check.
		ulong joiner = steamId.Value;
		if (MpPlugin.Controller?.Current is { Host: true } hosting && !((hosting.Allow.Count == 0 || hosting.Allow.Contains(joiner))
			&& (!hosting.FriendsOnly || Steamworks.SteamFriends.GetFriendRelationship(new Steamworks.CSteamID(joiner)) == Steamworks.EFriendRelationship.k_EFriendRelationshipFriend)))
		{
			_log.Info($"co-op gate: refusing {joiner}: not on the host's allow list or not a Steam friend (friends only)");
			Reject(__instance, peer);
			return false;
		}
		lock (Held)
		{
			if (!Held.ContainsKey(peer)) _log.Info($"co-op gate: holding {steamId} until SE2 Online admits it");
			Held[peer] = (Environment.TickCount64, content.ToArray());
		}
		return false;
	}

	private static void ServerPollPostfix(GameServerNetworkingComponent __instance)
	{
		// The game caps a co-op world at GameCoreConfiguration.MaxPlayers (4) with the host; SE2 Online's player limit applies.
		if (MpPlugin.Controller?.Current is { Host: true } hosting) __instance._maxRemotePlayers = Math.Max(1, hosting.MaxPlayers - 1);
		if (!ReferenceEquals(_server, __instance))
		{
			_server = __instance;
			// The publicizer exposes the event's backing field under the same name.
			typeof(GameServerNetworkingComponent).GetEvent("OnDisconnected")!.AddEventHandler(__instance, new Action<GameServiceUser, ConnectionFailureReason>((user, reason) =>
			{
				if (SteamIdOf(user) is ulong id) Admitted.TryRemove(id, out _);
				HostGone.Enqueue((user, "left the game (" + reason + ")"));
			}));
		}
		ServerComms = __instance._comms;
		if (ServerComms == null) return;
		while (Kicks.TryDequeue(out var kick))
		{
			_log.Info($"co-op gate: closing {kick.User}: {kick.Why}");
			lock (Held) Held.Remove(kick.User);
			Reject(__instance, kick.User);
			HostGone.Enqueue(kick);
		}
		List<(GameServiceUser User, byte[] Hello)>? release = null;
		lock (Held)
		{
			long now = Environment.TickCount64;
			foreach (var (user, (since, hello)) in Held)
			{
				ulong? id = SteamIdOf(user);
				if (id is ulong admitted && IsAdmitted(admitted) || id is ulong refused && Refused.ContainsKey(refused) || now - since > AdmissionMs)
					(release ??= new()).Add((user, hello));
				// The game drops a peer whose hello it has not handled in time; SE2 Online's check may wait for the world.
				else if (__instance._pendingPeers.ContainsKey(user)) __instance._pendingPeers[user] = now + 30000;
			}
			if (release != null) foreach (var (user, _) in release) Held.Remove(user);
		}
		if (release == null) return;
		foreach (var (user, hello) in release)
		{
			ulong? id = SteamIdOf(user);
			if (id is ulong ok && TakeAdmission(ok))
			{
				_log.Info($"co-op gate: {ok} admitted, continuing the game's handshake");
				_inReplay = true;
				try { __instance.HandleClientHello(user, hello); }
				finally { _inReplay = false; }
			}
			else
			{
				string why = id is ulong r && Refused.TryGetValue(r, out string? reason) ? reason : "no answer from SE2 Online in 2 minutes";
				_log.Info($"co-op gate: refusing {user}: {why}");
				Reject(__instance, user);
			}
		}
	}

	// The game's reject reason; SE2 Online's own reason already reached the player on its channel.
	private static void Reject(GameServerNetworkingComponent server, GameServiceUser peer)
		=> server.RejectPeer(peer, Keen.Game2.Game.Networking.ConnectionRejectReason.Unknown);

	private static void ServerDestroyPrefix(GameServerNetworkingComponent __instance)
	{
		if (!ReferenceEquals(_server, __instance)) return;
		_server = null;
		ServerComms = null;
		lock (Held) Held.Clear();
		UserOfClient.Clear();
	}

	private static long _clientSince;

	// The game can poll a client networking component once more after destroying it.
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameClientNetworkingComponent, object> DeadClients = new();

	private static void ClientPollPostfix(GameClientNetworkingComponent __instance)
	{
		if (DeadClients.TryGetValue(__instance, out _)) return;
		if (!ReferenceEquals(_client, __instance)) { _clientSince = Environment.TickCount64; ClientJoin++; }
		_client = __instance;
		// The game gives up on the server's hello after its timeout; the host's join check may wait for its world.
		if (!__instance._readyForSnapshotRequest.Task.IsCompleted && Environment.TickCount64 - _clientSince < Sync.RejoinPolicy.HandshakeHoldMs
			&& Sync.RejoinPolicy.HoldsHandshake(Y51_SE2Online.SyncEngine.ClientWorld.Progress.Stage))
			__instance._handshakeElapsedMs = 0;
		ClientComms = __instance._comms;
		ClientServer = __instance._server;
	}

	private static void ClientDestroyPrefix(GameClientNetworkingComponent __instance)
	{
		DeadClients.AddOrUpdate(__instance, true);
		if (!ReferenceEquals(_client, __instance)) return;
		if (ClientServer is { } server) ClientGone.Enqueue((server, "left the game"));
		_client = null;
		ClientComms = null;
		ClientServer = null;
	}
}
