using System;
using System.Linq;
using Keen.Game2.Simulation.GameSystems.ConnectedUsers;
using Keen.VRage.Core.Game.Systems;
using Y51_SE2Online.Core;
using Y51_SE2Online.Sync;

namespace Y51_SE2Online.SyncEngine;

// The game's own player list (Map > Players) names a player by asking Steam about its service user, and nothing in 4.0
// fills its ping. SE2 Online players are registered under generated users, so the list showed "GameServiceUser(guid)" and 0 ms.
internal sealed partial class HostWorld
{
	private const int ConnectedUsersIntervalMs = 2000;

	private long _nextConnectedUsersMs;

	private void UpdateConnectedUsers(Session session, HostSession host, long now)
	{
		if (now < _nextConnectedUsersMs) return;
		_nextConnectedUsersMs = now + ConnectedUsersIntervalMs;
		try
		{
			if (session.SessionComponents.TryGet<ConnectedUsersServerSessionComponent>()?.ConnectedUsers is not { } task || !task.TryGetResult(out var list)) return;
			var records = host.Players();
			var roster = host.AccessPlayers();
			foreach (var user in list.Users)
			{
				if (KeenNetcode.OwnNet.PeerOf(user.GameServiceUser) is not { } peer) continue;
				if (records.FirstOrDefault(r => r.Peer?.Value == peer)?.Name is { Length: > 0 } name && user.DisplayName != name) user.DisplayName = name;
				if (roster.FirstOrDefault(p => p.SteamId == peer) is { PingMs: >= 0 } player) user.PingMs = (ushort)Math.Min(player.PingMs, ushort.MaxValue);
			}
		}
		catch (Exception ex) { _log.WarnOnce("connected-users", "map player list: names and pings not filled: " + ex.Message); }
	}
}
