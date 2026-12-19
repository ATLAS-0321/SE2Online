using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Multiplayer.Transport;
using Keen.VRage.Multiplayer.Transport.OutOfProcess;
using Keen.VRage.Multiplayer.Transport.OutOfProcess.Client;
using Keen.VRage.Multiplayer.Transport.OutOfProcess.Server;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Entity ids SE2 Online's messages share between host and players: the game's own network ids (its transport's
/// NetworkIdMapper). The server assigns one id per replicated entity and each player's game maps it to its copy, so no
/// id table travels for these messages. Read on the session thread that replicates (server tick / client session update).
/// </summary>
internal sealed class SessionIds(Session session, bool server)
{
	private NetworkIdMapper? Ids => ((OutOfProcessPeerTransportSessionComponent?)session.SessionComponents.TryGet<OutOfProcessServerPeerTransportSessionComponent>()
		?? session.SessionComponents.TryGet<OutOfProcessClientPeerTransportSessionComponent>())?.NetworkIdMapper;

	public bool IsServer => server;

	public Session Session => session;

	/// <summary>
	/// The entity's network id, registering one on the server when the entity lives in the scene so admin actions,
	/// distant subset-culled grids and newly spawned bodies have a stable id before any player replicates them.
	/// </summary>
	public uint GetOrAssign(Entity entity)
	{
		if (TryGet(entity, out uint id))
			return id;
		if (!server || SyncEngine.EngineCodec.IsDead(entity) || SyncEngine.EngineCodec.IsClosing(session, entity))
			return 0;
		if (session.SessionComponents.TryGet<OutOfProcessServerPeerTransportSessionComponent>() is not { NetworkIdMapper: not null } serverTransport)
			return 0;
		NetworkId nid = serverTransport.GetOrRegisterNetworkId(entity);
		return nid.Value > 0 && nid.Value <= uint.MaxValue ? (uint)nid.Value : 0;
	}

	public bool TryGet(Entity entity, out uint id)
	{
		id = Ids?.TryGetId(entity)?.TryGetAs<NetworkId>() is NetworkId nid && nid.Value <= uint.MaxValue ? (uint)nid.Value : 0;
		return id != 0;
	}

	public bool TryGet(uint id, out Entity entity)
	{
		entity = id == 0 ? null! : Ids?.TryGetObject((CustomNetworkId)new NetworkId(id)) as Entity ?? null!;
		return entity != null;
	}
}
