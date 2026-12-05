using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Y51_SE2Online.Core;
using Y51_SE2Online.Core.DiscordSdk;

namespace Y51_SE2Online.SyncEngine;

internal sealed record DiscordMember(ulong Id, string Name, string Server, bool Speaking, int Volume);

internal sealed record DiscordLine(ulong Id, ulong Author, string Name, string Text, bool Mine);

/// <summary>The se2.online calls of the Discord features. Kept out of DiscordPresence because C# 13 allows no await in unsafe code.</summary>
internal static class DiscordWeb
{
	private static string Why(Exception ex) => ex is CommunityException ? ex.Message : "se2.online did not answer.";

	/// <summary>The bot grants this account CanLinkLobby on the lobby (admins only); Discord then wants Manage Channels on the account.</summary>
	public static async void Link(ulong lobby)
	{
		try
		{
			await CommunityPage.Client.DiscordLobbyAdminAsync(lobby.ToString()).ConfigureAwait(false);
			DiscordPresence.Post(() => DiscordPresence.FindChannel(lobby));
		}
		catch (Exception ex) { DiscordPresence.Say("Lobby mirroring is off: " + Why(ex)); }
	}

	public static async void Krisp()
	{
		try { if (await NativeLoader.KrispAsync().ConfigureAwait(false)) DiscordPresence.Post(DiscordPresence.EnableKrisp); }
		catch (Exception ex) { GameLog.Instance.Warn("discord: noise suppression: " + ex.Message); }
	}

	/// <summary>Reports go to the SE2 Online admins through se2.online: the SDK has no report call.</summary>
	public static async void Report(ulong user, string name, string reason, string text)
	{
		try
		{
			await CommunityPage.Client.DiscordReportAsync(user.ToString(), name, CommunityClient.Clean(reason, 280), CommunityClient.Clean(text, 500)).ConfigureAwait(false);
			DiscordPresence.Say("Report sent to the SE2 Online admins.");
		}
		catch (Exception ex) { DiscordPresence.Say("The report was not sent: " + Why(ex)); }
	}
}

/// <summary>The beta Comms features: one LFG lobby per region and playstyle, its chat and voice, DMs between Discord friends,
/// channel linking and reports. Discord caps them per app until it grants Comms Access, so every request is counted.</summary>
internal static unsafe partial class DiscordPresence
{
	private const int MaxLines = 200;
	private static ulong _lobby, _me, _dmPeer, _linkTried;
	private static bool _lobbyWanted, _membersDirty, _muted, _deafened, _ptt;
	private static Native.Call* _call;
	private static readonly List<DiscordLine> _lobbyChat = [], _dm = [];
	private static readonly HashSet<ulong> _unread = [], _speaking = [];
	private static readonly Dictionary<ulong, int> _volumes = [];

	public static string LobbyName { get; private set; }
	public static string LinkedChannel { get; private set; }
	public static bool InLobby => _lobby != 0;
	public static DiscordMember[] Members { get; private set; } = [];
	public static DiscordLine[] LobbyChat { get; private set; } = [];
	public static DiscordLine[] Dm { get; private set; } = [];
	public static ulong DmPeer => _dmPeer;
	public static bool InVoice => _call != null;
	public static bool Muted => _muted;
	public static bool Deafened => _deafened;

	public static string VoiceState => _call == null ? "Voice off"
		: _deafened ? "Voice: deafened" : _muted ? "Voice: muted"
		: MpMenu.Settings.VoiceOpenMic ? "Voice: open mic" : _ptt ? "Voice: talking" : "Voice: hold " + MpMenu.Settings.VoiceKey + " to talk";

	private static void AttachComms()
	{
		Native.Discord_Client_SetMessageCreatedCallback(_client, &OnMessage, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Client_SetMessageUpdatedCallback(_client, &OnMessageUpdated, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Client_SetLobbyMemberAddedCallback(_client, &OnMember, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Client_SetLobbyMemberRemovedCallback(_client, &OnMember, IntPtr.Zero, IntPtr.Zero);
	}

	private static void CommsStep()
	{
		if (!MpMenu.Settings.DiscordBeta && (_lobby != 0 || _lobbyWanted)) { LeaveLobbyNow(); Changed?.Invoke(); }
		bool changed = false;
		if (_membersDirty) { _membersDirty = false; ReadMembers(); changed = true; }
		if (_call != null && !MpMenu.Settings.VoiceOpenMic)
		{
			bool held = !_muted && !ChatUi.InputOpen && VoiceChat.PushToTalkHeld(MpMenu.Settings.VoiceKey);
			if (held != _ptt) { _ptt = held; Native.Discord_Call_SetPTTActive(_call, held); changed = true; }
		}
		if (changed) Changed?.Invoke();
	}

	private static void StopComms()
	{
		LeaveLobbyNow();
		_dmPeer = 0;
		_dm.Clear();
		Dm = [];
		_unread.Clear();
		_me = 0;
		if (DiscordJoins.UsageText() is { Length: > 0 } usage) GameLog.Instance.Info("discord: Comms requests this run: " + usage);
	}

	private static bool Beta()
	{
		if (MpMenu.Settings.DiscordBeta) return true;
		Say("Turn on \"Discord lobbies and voice (beta)\" in the Multiplayer settings first.");
		return false;
	}

	private static void Use(string feature)
	{
		int n = DiscordJoins.Count(feature);
		if (n % 10 == 0) GameLog.Instance.Info($"discord: {n} {feature} requests this run ({DiscordJoins.UsageText()})");
	}

	private static ulong Me()
	{
		if (_me != 0) return _me;
		IntPtr user;
		if (!Native.Discord_Client_GetCurrentUserV2(_client, &user)) return 0;
		_me = Native.Discord_UserHandle_Id(&user);
		Native.Discord_UserHandle_Drop(&user);
		return _me;
	}

	// ── lobby ──

	public static void JoinLobby(string region, string playstyle)
	{
		if (!Beta()) return;
		Queue(() =>
		{
			LeaveLobbyNow();
			_lobbyWanted = true;
			LobbyName = (region ?? "All") + " / " + (playstyle ?? "All");
			Use("lobby");
			CreateLobby(DiscordJoins.LobbySecret(region, playstyle), CommunityPage.CurrentListing()?.Address);
			Changed?.Invoke();
		});
	}

	public static void LeaveLobby() => Queue(() => { LeaveLobbyNow(); Changed?.Invoke(); });

	private static void CreateLobby(string secret, string server)
	{
		using var secretText = new Native.Utf8(secret);
		using var key = new Native.Utf8("server");
		using var value = new Native.Utf8(server ?? "");
		Native.DString* keys = stackalloc Native.DString[1];
		Native.DString* values = stackalloc Native.DString[1];
		keys[0] = key.Value;
		values[0] = value.Value;
		var member = new Native.Properties { Size = 1, Keys = keys, Values = values };
		Native.Discord_Client_CreateOrJoinLobbyWithMetadata(_client, secretText.Value, default, member, &OnLobbyJoined, IntPtr.Zero, IntPtr.Zero);
	}

	private static void LeaveLobbyNow()
	{
		EndVoice();
		if (_lobby != 0 && _client != null) Native.Discord_Client_LeaveLobby(_client, _lobby, &OnLeft, IntPtr.Zero, IntPtr.Zero);
		_lobby = 0;
		_lobbyWanted = false;
		LobbyName = LinkedChannel = null;
		_lobbyChat.Clear();
		LobbyChat = [];
		Members = [];
	}

	private static void ReadMembers()
	{
		IntPtr lobby;
		if (_lobby == 0 || !Native.Discord_Client_GetLobbyHandle(_client, _lobby, &lobby)) { Members = []; return; }
		IntPtr channel;
		if (Native.Discord_LobbyHandle_LinkedChannel(&lobby, &channel))
		{
			Native.DString name = default;
			Native.Discord_LinkedChannel_Name(&channel, &name);
			LinkedChannel = CommunityClient.Clean(Native.Take(name), 100);
			Native.Discord_LinkedChannel_Drop(&channel);
		}
		else LinkedChannel = null;
		Native.U64Span ids = default;
		Native.Discord_LobbyHandle_LobbyMemberIds(&lobby, &ids);
		var list = new List<DiscordMember>();
		for (nuint i = 0; i < ids.Size && list.Count < 100; i++)
		{
			ulong id = ids.Ptr[i];
			IntPtr member, user;
			if (!Native.Discord_LobbyHandle_GetLobbyMemberHandle(&lobby, id, &member)) continue;
			string name = "A Discord user";
			if (Native.Discord_LobbyMemberHandle_User(&member, &user)) { name = Names(&user).Name; Native.Discord_UserHandle_Drop(&user); }
			Native.Properties props = default;
			Native.Discord_LobbyMemberHandle_Metadata(&member, &props);
			string server = DiscordJoins.Address(Native.TakeProperty(props, "server"));
			Native.Discord_LobbyMemberHandle_Drop(&member);
			list.Add(new DiscordMember(id, name, server, _speaking.Contains(id), _volumes.GetValueOrDefault(id, 100)));
		}
		Native.Discord_Free(ids.Ptr);
		Native.Discord_LobbyHandle_Drop(&lobby);
		Members = list.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToArray();
		MaybeLink();
	}

	// ── chat and DMs ──

	public static void SendLobby(string text)
	{
		text = text?.Trim() ?? "";
		if (!Beta() || text.Length == 0) return;
		if (text.Length > 2000) text = text.Substring(0, 2000);
		Queue(() =>
		{
			if (_lobby == 0) { Say("Join a lobby first."); return; }
			Use("message");
			using var content = new Native.Utf8(text);
			Native.Discord_Client_SendLobbyMessage(_client, _lobby, content.Value, &OnSent, IntPtr.Zero, IntPtr.Zero);
		});
	}

	public static void OpenDm(ulong peer)
	{
		if (!Beta()) return;
		Queue(() =>
		{
			if (_dmPeer == peer) return;
			_dmPeer = peer;
			_dm.Clear();
			Dm = [];
			_unread.Remove(peer);
			_friendsDirty = true;
			Use("dm history");
			Native.Discord_Client_GetUserMessagesWithLimit(_client, peer, 50, &OnDmHistory, IntPtr.Zero, (IntPtr)(long)peer);
		});
	}

	public static void SendDm(ulong peer, string text)
	{
		text = text?.Trim() ?? "";
		if (!Beta() || text.Length == 0) return;
		if (text.Length > 2000) text = text.Substring(0, 2000);
		Queue(() =>
		{
			Use("dm");
			using var content = new Native.Utf8(text);
			Native.Discord_Client_SendUserMessage(_client, peer, content.Value, &OnSent, IntPtr.Zero, IntPtr.Zero);
		});
	}

	private static DiscordLine ReadLine(IntPtr* message)
	{
		ulong author = Native.Discord_MessageHandle_AuthorId(message);
		Native.DString content = default;
		Native.Discord_MessageHandle_Content(message, &content);
		string text = CommunityClient.Clean(Native.Take(content), 500);
		return new DiscordLine(Native.Discord_MessageHandle_Id(message), author, author == Me() ? "You" : UserName(author), text, author == Me());
	}

	private static bool Blocked(ulong user) => Friends.Any(f => f.Id == user && f.Relation == Native.RelationBlocked);

	private static void Add(List<DiscordLine> lines, DiscordLine line)
	{
		if (lines.Any(l => l.Id == line.Id)) return;
		lines.Add(line);
		if (lines.Count > MaxLines) lines.RemoveRange(0, lines.Count - MaxLines);
	}

	private static DiscordLine[] ReadHistory(Native.Span span)
	{
		var lines = new List<(ulong At, DiscordLine Line)>();
		for (nuint i = 0; i < span.Size; i++)
		{
			IntPtr* m = &span.Ptr[i];
			var line = ReadLine(m);
			if (!Blocked(line.Author)) lines.Add((Native.Discord_MessageHandle_SentTimestamp(m), line));
			Native.Discord_MessageHandle_Drop(m);
		}
		Native.Discord_Free(span.Ptr);
		return lines.OrderBy(l => l.At).Select(l => l.Line).ToArray();
	}

	// ── linked channel ──

	private static void MaybeLink()
	{
		if (!MpMenu.Settings.DiscordLinkLobbies || _lobby == 0 || LinkedChannel != null || _linkTried == _lobby) return;
		ulong lobby = _linkTried = _lobby;
		DiscordWeb.Link(lobby);
	}

	internal static void Post(Action action) => _social.Enqueue(action);

	internal static void FindChannel(ulong lobby)
	{
		if (_lobby != lobby) return;
		Use("link");
		Native.Discord_Client_GetGuildChannels(_client, DiscordJoins.GuildId, &OnChannels, IntPtr.Zero, (IntPtr)(long)lobby);
	}

	internal static void EnableKrisp() => Native.Discord_Client_SetNoiseCancellation(_client, true);

	// ── voice ──

	public static void StartVoice()
	{
		if (!Beta()) return;
		Queue(() =>
		{
			if (_lobby == 0) { Say("Join a lobby first."); return; }
			if (_call != null) return;
			Use("call");
			var call = (Native.Call*)NativeMemory.AllocZeroed((nuint)sizeof(Native.Call));
			if (!Native.Discord_Client_StartCall(_client, _lobby, call)) { NativeMemory.Free(call); Say("Discord did not start the lobby voice call."); return; }
			_call = call;
			Native.Discord_Call_SetAudioMode(_call, MpMenu.Settings.VoiceOpenMic ? Native.AudioVad : Native.AudioPtt);
			Native.Discord_Call_SetSpeakingStatusChangedCallback(_call, &OnSpeaking, IntPtr.Zero, IntPtr.Zero);
			Native.Discord_Client_SetSelfMuteAll(_client, _muted);
			Native.Discord_Client_SetSelfDeafAll(_client, _deafened);
			foreach (var (user, volume) in _volumes) Native.Discord_Call_SetParticipantVolume(_call, user, volume);
			if (MpMenu.Settings.DiscordNoiseCancellation)
				DiscordWeb.Krisp();
			Changed?.Invoke();
		});
	}

	public static void StopVoice() => Queue(() => { EndVoice(); Changed?.Invoke(); });

	private static void EndVoice()
	{
		if (_call == null) return;
		if (_client != null && _lobby != 0) Native.Discord_Client_EndCall(_client, _lobby, &OnCallEnded, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Call_Drop(_call);
		NativeMemory.Free(_call);
		_call = null;
		_ptt = false;
		_speaking.Clear();
	}

	public static void ToggleMute() => Queue(() => { _muted = !_muted; Native.Discord_Client_SetSelfMuteAll(_client, _muted); Changed?.Invoke(); });
	public static void ToggleDeafen() => Queue(() => { _deafened = !_deafened; Native.Discord_Client_SetSelfDeafAll(_client, _deafened); Changed?.Invoke(); });

	public static void SetVolume(ulong user, int volume) => Queue(() =>
	{
		_volumes[user] = Math.Clamp(volume, 0, 200);
		if (_call != null) Native.Discord_Call_SetParticipantVolume(_call, user, _volumes[user]);
		Members = Members.Select(m => m.Id == user ? m with { Volume = _volumes[user] } : m).ToArray();
		Changed?.Invoke();
	});

	// ── moderation ──

	/// <summary>Sends a report to the SE2 Online admins through se2.online (the SDK has no report call).</summary>
	public static void Report(ulong user, string name, string reason, string text) => DiscordWeb.Report(user, name, reason, text);

	// ── callbacks ──

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnLobbyJoined(IntPtr* result, ulong lobbyId, IntPtr userData)
	{
		try
		{
			if (Native.TakeFailure(result, "join the lobby") is { } error) { _lobbyWanted = false; LobbyName = null; Say(error); Changed?.Invoke(); return; }
			if (!_lobbyWanted || !MpMenu.Settings.DiscordBeta) { Native.Discord_Client_LeaveLobby(_client, lobbyId, &OnLeft, IntPtr.Zero, IntPtr.Zero); return; }
			_lobby = lobbyId;
			_membersDirty = true;
			Use("lobby history");
			Native.Discord_Client_GetLobbyMessagesWithLimit(_client, lobbyId, 50, &OnLobbyHistory, IntPtr.Zero, (IntPtr)(long)lobbyId);
			Say("Joined the " + LobbyName + " lobby.");
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnLeft(IntPtr* result, IntPtr userData)
	{
		try { if (Native.TakeFailure(result, "leave the lobby") is { } error) GameLog.Instance.Warn("discord: " + error); }
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnLobbyHistory(IntPtr* result, Native.Span span, IntPtr userData)
	{
		try
		{
			if (Native.TakeFailure(result, "load the lobby chat") is { } error) { Say(error); return; }
			var lines = ReadHistory(span);
			if ((ulong)(long)userData != _lobby) return;
			foreach (var line in lines) Add(_lobbyChat, line);
			LobbyChat = _lobbyChat.ToArray();
			Changed?.Invoke();
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnDmHistory(IntPtr* result, Native.Span span, IntPtr userData)
	{
		try
		{
			if (Native.TakeFailure(result, "load the messages") is { } error) { Say(error); return; }
			var lines = ReadHistory(span);
			if ((ulong)(long)userData != _dmPeer) return;
			foreach (var line in lines) Add(_dm, line);
			Dm = _dm.ToArray();
			Changed?.Invoke();
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnSent(IntPtr* result, ulong messageId, IntPtr userData)
	{
		try { Say(Native.TakeFailure(result, "send the message")); }
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnMessage(ulong messageId, IntPtr userData)
	{
		try
		{
			IntPtr m;
			if (!Native.Discord_Client_GetMessageHandle(_client, messageId, &m)) return;
			try
			{
				ulong channel = Native.Discord_MessageHandle_ChannelId(&m), recipient = Native.Discord_MessageHandle_RecipientId(&m), author = Native.Discord_MessageHandle_AuthorId(&m);
				if (Blocked(author)) return;
				if (_lobby != 0 && channel == _lobby) { Add(_lobbyChat, ReadLine(&m)); LobbyChat = _lobbyChat.ToArray(); Changed?.Invoke(); return; }
				if (recipient == 0) return;
				ulong peer = author == Me() ? recipient : author;
				if (peer == _dmPeer) { Add(_dm, ReadLine(&m)); Dm = _dm.ToArray(); Changed?.Invoke(); }
				else if (author != Me() && _unread.Add(peer)) { _friendsDirty = true; Say("New Discord message from " + UserName(peer) + "."); }
			}
			finally { Native.Discord_MessageHandle_Drop(&m); }
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	/// <summary>Admins hide a message by writing moderation metadata "hidden": "true" on it (bot HTTP API).</summary>
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnMessageUpdated(ulong messageId, IntPtr userData)
	{
		try
		{
			IntPtr m;
			if (!Native.Discord_Client_GetMessageHandle(_client, messageId, &m)) return;
			Native.Properties props = default;
			Native.Discord_MessageHandle_ModerationMetadata(&m, &props);
			Native.Discord_MessageHandle_Drop(&m);
			if (Native.TakeProperty(props, "hidden") != "true") return;
			if (_lobbyChat.RemoveAll(l => l.Id == messageId) + _dm.RemoveAll(l => l.Id == messageId) == 0) return;
			LobbyChat = _lobbyChat.ToArray();
			Dm = _dm.ToArray();
			Changed?.Invoke();
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnMember(ulong lobbyId, ulong memberId, IntPtr userData)
	{
		if (lobbyId == _lobby) _membersDirty = true;
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnChannels(IntPtr* result, Native.Span span, IntPtr userData)
	{
		try
		{
			string error = Native.TakeFailure(result, "list the SE2 Online Discord channels");
			ulong found = 0;
			for (nuint i = 0; i < span.Size; i++)
			{
				IntPtr* c = &span.Ptr[i];
				Native.DString name = default;
				Native.Discord_GuildChannel_Name(c, &name);
				if (Native.Take(name) == DiscordJoins.LinkChannel && Native.Discord_GuildChannel_IsLinkable(c)) found = Native.Discord_GuildChannel_Id(c);
				Native.Discord_GuildChannel_Drop(c);
			}
			Native.Discord_Free(span.Ptr);
			if (error != null) { Say(error); return; }
			if (found == 0) { Say("#" + DiscordJoins.LinkChannel + " cannot be linked from this account (it needs Manage Channels there)."); return; }
			Native.Discord_Client_LinkChannelToLobby(_client, (ulong)(long)userData, found, &OnLinked, IntPtr.Zero, IntPtr.Zero);
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnLinked(IntPtr* result, IntPtr userData)
	{
		try
		{
			Say(Native.TakeFailure(result, "link the lobby") ?? "Lobby chat now mirrors to #" + DiscordJoins.LinkChannel + ".");
			_membersDirty = true;
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnCallEnded(IntPtr userData) { }

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnSpeaking(ulong userId, byte playing, IntPtr userData)
	{
		try
		{
			if (playing != 0) _speaking.Add(userId); else _speaking.Remove(userId);
			Members = Members.Select(m => m.Id == userId ? m with { Speaking = playing != 0 } : m).ToArray();
			Changed?.Invoke();
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}
}
