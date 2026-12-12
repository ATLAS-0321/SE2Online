using System;
using System.Collections.Generic;
using Keen.VRage.Core.Services.Data;
using Keen.VRage.Core.Services.Networking;
using Y51_SE2Online.Core;
using Y51_SE2Online.KeenNetcode;

namespace Y51_SE2Online.Net;

/// <summary>
/// SE2 Online's protocol on Keen's own game connection (SE2 4.2 co-op): the same Steam networking session the game
/// replicates over, on channels of its own. Keen uses channel 0 (handshake) and 1 (replication).
/// </summary>
public sealed class KeenLink : IPacketLink
{
	public const byte FirstChannel = 120;

	private readonly bool _host;

	private readonly IMpLog _log;

	private readonly Dictionary<GameServiceUser, uint> _connOf = new();

	private readonly Dictionary<uint, GameServiceUser> _userOf = new();

	private readonly HashSet<uint> _closed = new();

	// Host: the game instance whose Hello opened each connection (1 when an older build sent none).
	private readonly Dictionary<uint, ulong> _instanceOf = new();

	private uint _nextConn = 1;

	private int _join;

	private IPeerToPeerSession? _comms;

	public string Name => _host ? "keen-host" : "keen-client";

	// Steam's reliable message limit; MpTransport fragments above it.
	public int MaxMessageSize => 524288;

	public bool AuthenticatesPeers => true;

	public KeenLink(bool host, IMpLog log)
	{
		_host = host;
		_log = log;
	}

	public void Pump(List<LinkEvent> events, List<LinkMessage> messages)
	{
		IPeerToPeerSession? comms = _host ? KeenCoop.ServerComms : KeenCoop.ClientComms;
		if (!ReferenceEquals(comms, _comms) || (!_host && KeenCoop.ClientJoin != _join))
		{
			_join = KeenCoop.ClientJoin;
			// A new world (or none) replaced the game's session: every connection on the old one is gone.
			foreach (uint conn in _userOf.Keys)
			{
				if (_closed.Add(conn)) events.Add(new LinkEvent(LinkEventKind.Disconnected, conn, SteamIdOf(_userOf[conn]), DisconnectCodes.Shutdown, "the game's network session ended", byPeer: true));
			}
			_connOf.Clear();
			_userOf.Clear();
			_instanceOf.Clear();
			// Disconnects queued before this point belong to the old session (a leave just before a rejoin): taken later
			// they would close the new session's link to the same server.
			while (KeenCoop.TryTakeDisconnect(_host, out _, out _)) { }
			_comms = comms;
		}
		if (comms == null) return;
		// One link per server per join: after a leave the game's connection lingers a moment, and a second Hello from this
		// instance would open a connection on the host that nothing closes.
		if (!_host && KeenCoop.ClientServer is { } server && server != GameServiceUser.Invalid && !_userOf.ContainsValue(server))
		{
			Open(server, events);
		}
		while (KeenCoop.TryTakeDisconnect(_host, out GameServiceUser gone, out string why))
		{
			if (_connOf.TryGetValue(gone, out uint conn) && _closed.Add(conn))
			{
				events.Add(new LinkEvent(LinkEventKind.Disconnected, conn, SteamIdOf(gone), DisconnectCodes.Shutdown, why, byPeer: true));
				_connOf.Remove(gone);
			}
		}
		for (byte lane = 0; lane < 3; lane++)
		{
			while (comms.TryReadNextMessage((byte)(FirstChannel + lane), out IPeerToPeerSession.Message message))
			{
				using (message)
				{
					GameServiceUser from = message.RemotePeer;
					ulong instance = _host && Frame.TryRead(message.GetContents(), out FrameHeader header, out ReadOnlySpan<byte> payload, out _) && header.Kind == FrameKind.Hello
						? Math.Max(1, MpTransport.HelloInstance(payload)) : 0;
					// Every game instance of one Steam account is the same user to Keen: a Hello from another instance means
					// the old one is gone (crashed or killed without a goodbye), and its connection state must not carry over.
					if (instance > 1 && _connOf.TryGetValue(from, out uint old) && _instanceOf.TryGetValue(old, out ulong was) && was > 1 && was != instance)
					{
						if (_closed.Add(old)) events.Add(new LinkEvent(LinkEventKind.Disconnected, old, SteamIdOf(from), DisconnectCodes.Shutdown, "replaced by a new game instance of this player", byPeer: true));
						_connOf.Remove(from);
					}
					if (!_connOf.TryGetValue(from, out uint conn))
					{
						// The host learns of a player from its Hello; a client only talks to its server. Anything else from
						// an unknown player is a leftover of a connection that just closed (frames still in flight when
						// it left): opening a connection for it looped through "frames before Hello" and timeouts.
						if (instance == 0) continue;
						conn = Open(from, events);
						_instanceOf[conn] = instance;
					}
					messages.Add(new LinkMessage(conn, message.GetContents().ToArray()));
				}
			}
		}
	}

	private uint Open(GameServiceUser user, List<LinkEvent> events)
	{
		uint conn = _nextConn++;
		_connOf[user] = conn;
		_userOf[conn] = user;
		events.Add(new LinkEvent(LinkEventKind.Connected, conn, SteamIdOf(user)));
		return conn;
	}

	private ulong SteamIdOf(GameServiceUser user) => KeenCoop.SteamIdOf(user) ?? (ulong)user.Id.GetHashCode();

	public LinkSendResult Send(uint conn, Channel channel, bool reliable, ReadOnlySpan<byte> frame)
	{
		IPeerToPeerSession? comms = _comms;
		if (comms == null || _closed.Contains(conn) || !_userOf.TryGetValue(conn, out GameServiceUser user)) return LinkSendResult.Failed;
		if (frame.Length > MaxMessageSize) return LinkSendResult.Failed;
		bool ok = comms.SendMessage(user, frame, (byte)(FirstChannel + (byte)channel), reliable ? MessageReliability.Reliable : MessageReliability.Unreliable) == SendMessageResult.Success;
		return ok ? LinkSendResult.Ok : LinkSendResult.Busy;
	}

	public int GetPendingReliableBytes(uint conn)
	{
		if (!_userOf.TryGetValue(conn, out GameServiceUser user)) return int.MaxValue;
		return 0;
	}

	// Our pings share Keen's one reliable Steam stream per player: behind a world still streaming to a slow link they
	// arrive late, while Steam's own keepalives say the player is there.
	public bool IsSessionAlive(uint conn) => _userOf.ContainsKey(conn) && _comms != null;

	public void Close(uint conn, int code, string reason, bool linger)
	{
		if (!_userOf.TryGetValue(conn, out GameServiceUser user) || !_closed.Add(conn)) return;
		_connOf.Remove(user);
		_log.Info($"keen link: closing {user} ({code}: {reason})");
		// Kicks, bans and refused joins end the game connection too; the host's Keen layer closes it after its reject.
		if (_host) KeenCoop.Kick(user, reason);
	}

	public void Dispose()
	{
		_connOf.Clear();
		_userOf.Clear();
		_instanceOf.Clear();
		_comms = null;
	}
}
