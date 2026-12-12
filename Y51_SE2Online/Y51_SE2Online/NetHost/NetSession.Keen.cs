using System;
using System.Threading;
using Steamworks;
using Y51_SE2Online.Core;
using Y51_SE2Online.KeenNetcode;
using Y51_SE2Online.Net;
using Y51_SE2Online.Sync;
using Y51_SE2Online.SyncEngine;

namespace Y51_SE2Online.NetHost;

// SE2 4.2 co-op and dedicated: the game's own netcode carries the world, SE2 Online's sessions ride the game's
// connection (KeenLink) for everything else: join check, admin, chat, permissions, panel, cleanup, spawn menu.
internal sealed partial class NetSession
{
	private bool _keenJoinIssued;

	private void RunKeen()
	{
		if (_o.Host) { ResourceMultipliers.Current = _o.UsageMultipliers; InventoryMultipliers.Current = _o.InventorySizes; }
		// A dedicated server has no Steam client to wait for; its game server signs in below.
		if (!_o.Dedicated && !WaitForSteam())
		{
			_log.Info("net: stopped before Steam was ready (" + _stopReason + ")");
			return;
		}
		ulong localId;
		string name;
		try
		{
			if (_o.Dedicated)
			{
				// The game's own Steam game server signs in while the world loads (GameSessionDedicatedServerComponent).
				long until = MpClock.NowMs() + 60000;
				while (!_stop && !Y51_SE2Online.Steam.SteamDedicatedSession.HasAssignedAccount(SteamGameServer.GetSteamID().m_SteamID) && MpClock.NowMs() < until) Thread.Sleep(100);
				localId = SteamGameServer.GetSteamID().m_SteamID;
				if (!Y51_SE2Online.Steam.SteamDedicatedSession.HasAssignedAccount(localId)) throw new InvalidOperationException("the Steam game server did not sign in within 60 s");
				Y51_SE2Online.Steam.SteamDedicatedSession.MarkLive();
				name = _o.SessionName;
			}
			else
			{
				localId = SteamUser.GetSteamID().m_SteamID;
				name = SteamFriends.GetPersonaName();
			}
		}
		catch (InvalidOperationException ex)
		{
			_log.Error("net: Steam API not available (" + ex.Message + "); networking disabled");
			return;
		}
		if (_o.PlayerName != null) name = _o.PlayerName;
		_localIdentity = localId;
		_log.Info($"net: Steam '{name}' SteamID64={localId}; {(_o.Dedicated ? "dedicated" : NetMode.Kind == SessionKind.DedicatedClient ? "dedicated server player" : "co-op")}: SE2 Online rides the game's own connection");
		var link = new KeenLink(_o.Host, _log);
		MpTransport? transport = null;
		try
		{
			transport = new MpTransport(link, new TransportOptions
			{
				LocalId = localId,
				ResolveLocalId = _o.Dedicated ? Y51_SE2Online.Steam.SteamDedicatedSession.LiveSteamId : null,
				Role = !_o.Host ? (byte)1 : (byte)0,
				LocalName = name,
				PluginVersion = _pluginVersion,
				GameVersion = _gameVersion
			}, _log);
			var (host, client) = CreateSessions(transport, name, localId);
			_client = client;
			_host = host;
			_transport = transport;
			LoopKeen(transport, host);
		}
		finally
		{
			try
			{
				bool hadPeers = transport != null && transport.Peers.Count > 0;
				transport?.DisconnectAll(1004, _stopReason);
				transport?.Poll();
				if (hadPeers) Thread.Sleep(500);
			}
			catch (Exception ex) { _log.Warn("net: error while disconnecting: " + ex.Message); }
			link.Dispose();
			try { _directory?.StopAsync().GetAwaiter().GetResult(); } catch (Exception) { }
			if (_o.Host) { ResourceMultipliers.Current = ResourceMultipliers.Default; InventoryMultipliers.Current = InventoryMultipliers.Default; }
			_log.Info("net: stopped (" + _stopReason + ")");
		}
	}

	// The game finds a dedicated server's Steam id through a server query to the address it joins, then connects by that id;
	// SE2 Online's servers answer queries on game port + 1 (KeenDedicated), the game's own on the game port.
	private Keen.VRage.Core.Services.GameSessions.GameSessionID? AddressJoin()
	{
		if (_o.JoinIp is not { } ip) return null;
		if (ServerPinger.QueryEndpoint(ip) is not { } query)
		{
			ClientWorld.Current?.FailJoin($"{ip} does not answer server queries (is the server running, and its game port and game port + 1 open?)");
			_keenJoinIssued = true;
			return null;
		}
		_log.Info($"net: {ip} answers server queries on port {query.Port}");
		return new Keen.VRage.Core.Services.GameSessions.GameSessionIPEndpoint(query.Address.ToString(), query.Port);
	}

	private void LoopKeen(MpTransport transport, HostSession? host)
	{
		transport.PeerDisconnected += (_, info) => _lastLoss = DescribeLoss(info);
		long lastStatusMs = MpClock.NowMs();
		bool wasConnected = false;
		bool lossHandled = false;
		long nextAccessMs = 0;
		while (!_stop)
		{
			long now = MpClock.NowMs();
			if (_o.Dedicated && Y51_SE2Online.Steam.SteamDedicatedSession.LiveSteamId() is var liveId && liveId != 0 && liveId != _localIdentity)
			{
				_log.Info($"net: dedicated server SteamID64 updated from {_localIdentity} to {liveId}");
				_localIdentity = liveId;
			}
			ClientSession? client = _client;
			bool hasPeers = transport.Peers.Count > 0;
			wasConnected |= hasPeers;
			// The game joins the host itself (its invite, join code or a server's address); SE2 Online's session opens on that connection.
			if (_o.Join && !_keenJoinIssued && (_o.KeenSession ?? AddressJoin()) is { } target)
			{
				_keenJoinIssued = true;
				ClientWorld.Current?.Join(target);
			}
			if (_o.Join && wasConnected && !hasPeers && client != null && !lossHandled)
			{
				lossHandled = true;
				if (!client.LeftOnPurpose && client.CurrentPhase != ClientSession.Phase.Rejected)
				{
					_log.Warn("net: lost the host (" + _lastLoss + ")");
					ClientWorld.ConnectionLost(client, _lastLoss);
				}
			}
			transport.Poll();
			// Password and whitelist in the Steam server list (the game's own session publishes neither).
			if (_o.Dedicated && host != null && now >= nextAccessMs)
			{
				nextAccessMs = now + 5000;
				try { Y51_SE2Online.Steam.SteamDedicatedSession.PublishAccess(host.HasPassword, host.Access.WhitelistOnly); } catch (Exception) { }
			}
			host?.Tick();
			if (host != null) UpdateDirectory(now);
			client?.Tick();
			_names?.Tick();
			if (now - lastStatusMs >= LogFormat.StatusIntervalMs)
			{
				lastStatusMs = now;
				_log.Info($"net status: {(host != null ? $"{(_o.Dedicated ? "dedicated" : "co-op host")}, {transport.Peers.Count} connected" : $"{(NetMode.Kind == SessionKind.DedicatedClient ? "dedicated server player" : "co-op player")}: {ClientWorld.Progress.Stage}")}");
				if (host != null) _log.Info("net status: " + _profile.Status(now, transport, host, PeerNames));
			}
			if (host != null) _profile.Tick(now, transport, host, PeerNames);
			Thread.Sleep(1);
		}
	}
}
