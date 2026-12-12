using System.Net;
using HarmonyLib;
using Keen.Game2.Game.Networking;
using Keen.Game2.Game.RuntimeSystems.GameSessions;
using Keen.Game2.OutOfProcess;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Multiplayer.Transport;
using Keen.VRage.DCS.Builders;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.Transport.OutOfProcess.Server;
using Steamworks;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.Dedicated;

/// <summary>
/// SE2 Online's dedicated server runs on the game's own dedicated server netcode (Steam game server + replication). Keen's
/// builder listens on any address, port 27015, as "Dedicated server"; server.json's address and name go in here instead.
/// </summary>
internal static class KeenDedicated
{
	public static void Install(Harmony harmony)
	{
		harmony.Patch(AccessTools.Method(typeof(GameSessionDedicatedServerComponent), "Init"), prefix: new HarmonyMethod(typeof(KeenDedicated), nameof(InitPrefix)));
		harmony.Patch(AccessTools.Method(typeof(GameServer), nameof(GameServer.Init)), prefix: new HarmonyMethod(typeof(KeenDedicated), nameof(QueryPortPrefix)));
		harmony.Patch(AccessTools.Method(typeof(SteamGameServer), nameof(SteamGameServer.LogOnAnonymous)), prefix: new HarmonyMethod(typeof(KeenDedicated), nameof(LogOnPrefix)));
	}

	private static IPEndPoint Listen(MpOptions options) => options.SteamListenIp ?? new IPEndPoint(IPAddress.Any, MpOptions.DefaultIpPort);

	private static void InitPrefix(GameSessionDedicatedServerComponentObjectBuilder ob)
	{
		if (DedicatedRuntime.Config is not { } config) return;
		var options = config.Network.HostOptions(false);
		ob.ListenEndpoint = Listen(options);
		ob.ServerName = options.SessionName;
		GameLog.Instance.Info($"dedicated: Steam game server on {ob.ListenEndpoint} as '{ob.ServerName}'");
	}

	// Keen shares the query port with the game socket (0xFFFF); on a remote server nothing answered server queries there,
	// and the game's IP join pings that port for the server's Steam id first. Steam answers on game port + 1 (0.16.1).
	private static void QueryPortPrefix(ushort __1, ref ushort __2)
	{
		if (!DedicatedRuntime.Requested || __2 != ushort.MaxValue || __1 == ushort.MaxValue) return;
		__2 = (ushort)(__1 + 1);
		GameLog.Instance.Info($"dedicated: server queries on port {__2}");
	}

	// A login token gives the server a persistent Steam id (blocks and host tickets follow it); the game always signs in anonymously.
	private static bool LogOnPrefix()
	{
		if (!DedicatedRuntime.Requested || DedicatedRuntime.Config?.SteamLoginToken?.Trim() is not { Length: > 0 } token) return true;
		SteamGameServer.LogOn(token);
		GameLog.Instance.Info("dedicated: Steam game server signs in with SteamLoginToken");
		return false;
	}

	/// <summary>A headless server's world: the game's server networking components, as its own dedicated builder adds them.</summary>
	public static void AddServerNetworking(ref EntityBuilder server)
	{
		server.WithComponent<GameSessionDedicatedServerComponent>(new GameSessionDedicatedServerComponentObjectBuilder
		{
			ListenEndpoint = new IPEndPoint(IPAddress.Any, 27015),
			ServerName = "Dedicated server"
		}, StringId.Get("IGameSessionProvider"), StringId.Get("IServerGameSessionProvider"));
		server.WithComponent<GameServerNetworkingComponent>(new GameServerNetworkingComponentObjectBuilder());
		server.WithComponent<OutOfProcessServerTransportCoreComponent>();
		server.WithComponent<LoggingIncidentReportingCoreComponent>();
	}

	/// <summary>A headless server's core scene: the server networking component's job.</summary>
	public static void AddServerNetworkingJobs(SceneBuilder builder) => builder.AddJobsFromType(typeof(GameServerNetworkingComponent));
}
