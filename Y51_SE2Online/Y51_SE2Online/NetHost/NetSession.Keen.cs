using System;
using System.Threading;
using Steamworks;
using Y51_SE2Online.Core;
using Y51_SE2Online.KeenNetcode;
using Y51_SE2Online.Net;
using Y51_SE2Online.Sync;
using Y51_SE2Online.SyncEngine;

namespace Y51_SE2Online.NetHost;

// SE2 4.2 co-op (NetMode.Coop): the game's own netcode carries the world, SE2 Online's sessions ride the game's
// connection (KeenLink) for everything else: join check, admin, chat, permissions, panel, cleanup, spawn menu.
internal sealed partial class NetSession
{
	private bool _keenJoinIssued;

	private void RunKeen()
	{
		if (_o.Host) { ResourceMultipliers.Current = _o.UsageMultipliers; InventoryMultipliers.Current = _o.InventorySizes; }
		if (!WaitForSteam())
		{
			_log.Info("net: stopped before Steam was ready (" + _stopReason + ")");
			return;
		}
		ulong localId;
		string name;
		try
		{
			localId = SteamUser.GetSteamID().m_SteamID;
			name = SteamFriends.GetPersonaName();
		}
		catch (InvalidOperationException ex)
		{
			_log.Error("net: Steam API not available (" + ex.Message + "); networking disabled");
			return;
		}
		if (_o.PlayerName != null) name = _o.PlayerName;
		_localIdentity = localId;
		_log.Info($"net: Steam '{name}' SteamID64={localId}; co-op: SE2 Online rides the game's own connection");
		var link = new KeenLink(_o.Host, _log);
		MpTransport? transport = null;
		try
		{
			transport = new MpTransport(link, new TransportOptions
			{
				LocalId = localId,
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

	private void LoopKeen(MpTransport transport, HostSession? host)
	{
		transport.PeerDisconnected += (_, info) => _lastLoss = DescribeLoss(info);
		long lastStatusMs = MpClock.NowMs();
		bool wasConnected = false;
		bool lossHandled = false;
		while (!_stop)
		{
			long now = MpClock.NowMs();
			ClientSession? client = _client;
			bool hasPeers = transport.Peers.Count > 0;
			wasConnected |= hasPeers;
			// The game joins the host itself (its invite or join code); SE2 Online's session opens on that connection.
			if (_o.Join && !_keenJoinIssued && _o.KeenSession is { } target)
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
			host?.Tick();
			if (host != null) UpdateDirectory(now);
			client?.Tick();
			_names?.Tick();
			if (now - lastStatusMs >= LogFormat.StatusIntervalMs)
			{
				lastStatusMs = now;
				_log.Info($"net status: {(host != null ? $"co-op host, {transport.Peers.Count} connected" : $"co-op player: {ClientWorld.Progress.Stage}")}");
				if (host != null) _log.Info("net status: " + _profile.Status(now, transport, host, PeerNames));
			}
			if (host != null) _profile.Tick(now, transport, host, PeerNames);
			Thread.Sleep(1);
		}
	}
}
