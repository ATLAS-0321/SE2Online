using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Y51_SE2Online.Core;
using Y51_SE2Online.Core.DiscordSdk;

namespace Y51_SE2Online.SyncEngine;

/// <summary>A Discord friend, a game friend (provisional account) or a pending request either way.</summary>
internal sealed record DiscordFriend(ulong Id, string Name, string Username, int Relation, bool Game, string Status, bool InGame, string Playing, string JoinAddress, bool Unread);

/// <summary>A game invite waiting for an answer. Handle is the SDK's invite, owned here until it is answered.</summary>
internal sealed record DiscordInvite(ulong From, string Name, IntPtr Handle);

/// <summary>Friends, friend requests, game invites and Discord joins. The UI queues actions; they run on the game thread after RunCallbacks.</summary>
internal static unsafe partial class DiscordPresence
{
	private static readonly ConcurrentQueue<Action> _social = new();
	private static readonly List<DiscordInvite> _invites = [];
	private static bool _friendsDirty = true;
	private static long _friendsAt;
	private static string _secret;

	/// <summary>Game thread: friends, invites, the lobby or voice changed.</summary>
	public static event Action Changed;
	/// <summary>An outcome for the player (any thread).</summary>
	public static event Action<string> Note;

	public static DiscordFriend[] Friends { get; private set; } = [];
	public static DiscordInvite[] Invites { get; private set; } = [];
	public static bool Connected => _ready;
	/// <summary>Invites carry the join secret, which only a listed dedicated server has.</summary>
	public static bool CanInvite => _ready && _secret != null;

	private static readonly string[] Verbs = ["send the invite", "send the friend request", "accept the friend request", "decline the friend request", "cancel the friend request", "remove the friend", "block the user", "unblock the user"];
	private static readonly string[] Done = ["Invite sent.", "Friend request sent.", "Friend request accepted.", "Friend request declined.", "Friend request cancelled.", "Friend removed.", "Blocked.", "Unblocked."];

	private static void AttachSocial()
	{
		Native.Discord_Client_RegisterLaunchSteamApplication(_client, Native.ApplicationId, DiscordJoins.SteamAppId);
		// Registered before Connect: Discord drops a cold-launch join that arrives before this callback exists.
		Native.Discord_Client_SetActivityJoinCallback(_client, &OnJoin, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Client_SetActivityInviteCreatedCallback(_client, &OnInvite, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Client_SetRelationshipCreatedCallback(_client, &OnRelationship, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Client_SetRelationshipDeletedCallback(_client, &OnRelationship, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Client_SetUserUpdatedCallback(_client, &OnUser, IntPtr.Zero, IntPtr.Zero);
		AttachComms();
	}

	private static void SocialStep()
	{
		if (!_ready) return;
		while (_social.TryDequeue(out var action)) action();
		long now = Environment.TickCount64;
		if (_friendsDirty && now - _friendsAt >= 1000)
		{
			_friendsDirty = false;
			_friendsAt = now;
			Friends = ReadFriends();
			Changed?.Invoke();
		}
		CommsStep();
	}

	private static void StopSocial()
	{
		StopComms();
		foreach (var invite in _invites) DropInvite(invite);
		_invites.Clear();
		Invites = [];
		Friends = [];
		_secret = null;
		_friendsDirty = true;
		while (_social.TryDequeue(out _)) { }
		Changed?.Invoke();
	}

	internal static void Say(string text)
	{
		if (text == null) return;
		GameLog.Instance.Info("discord: " + text);
		Note?.Invoke(text);
	}

	private static void Queue(Action action)
	{
		if (!_ready) { Say("Discord is not connected. Sign in to the Community and turn on \"Show what I'm playing on Discord\"."); return; }
		_social.Enqueue(action);
	}

	/// <summary>Joins from the menu now, or once the main menu is up when Discord launched the game for this join.</summary>
	public static void Join(string address)
	{
		if (MpMenu.HasWorld) MpMenu.JoinAddress(address);
		else MpPlugin.QueueJoin(address);
	}

	private static void JoinSecret(string secret, string from)
	{
		if (DiscordJoins.AddressOf(secret) is not { } address) { Say("That Discord invite is not for a listed dedicated server."); return; }
		GameLog.Instance.Info($"discord: joining {address} ({from})");
		Join(address);
	}

	public static void SendFriendRequest(string username)
	{
		username = username?.Trim() ?? "";
		if (username.Length is < 2 or > 37 || username.Any(char.IsControl)) { Say("Enter a Discord username (2-37 characters)."); return; }
		Queue(() =>
		{
			using var name = new Native.Utf8(username);
			Native.Discord_Client_SendDiscordFriendRequest(_client, name.Value, &OnDone, IntPtr.Zero, 1);
		});
	}

	public static void Invite(ulong userId) => Queue(() =>
	{
		if (_secret == null) { Say("Invites work while you play on a listed dedicated server."); return; }
		using var text = new Native.Utf8("Join me in SE2 Online");
		Native.Discord_Client_SendActivityInvite(_client, userId, text.Value, &OnDone, IntPtr.Zero, 0);
	});

	public static void Accept(DiscordFriend f) => Queue(() =>
	{
		if (f.Game) Native.Discord_Client_AcceptGameFriendRequest(_client, f.Id, &OnDone, IntPtr.Zero, 2);
		else Native.Discord_Client_AcceptDiscordFriendRequest(_client, f.Id, &OnDone, IntPtr.Zero, 2);
	});

	public static void Decline(DiscordFriend f) => Queue(() =>
	{
		if (f.Game) Native.Discord_Client_RejectGameFriendRequest(_client, f.Id, &OnDone, IntPtr.Zero, 3);
		else Native.Discord_Client_RejectDiscordFriendRequest(_client, f.Id, &OnDone, IntPtr.Zero, 3);
	});

	public static void Cancel(DiscordFriend f) => Queue(() =>
	{
		if (f.Game) Native.Discord_Client_RemoveDiscordAndGameFriend(_client, f.Id, &OnDone, IntPtr.Zero, 4);
		else Native.Discord_Client_CancelDiscordFriendRequest(_client, f.Id, &OnDone, IntPtr.Zero, 4);
	});

	public static void Remove(ulong userId) => Queue(() => Native.Discord_Client_RemoveDiscordAndGameFriend(_client, userId, &OnDone, IntPtr.Zero, 5));
	public static void Block(ulong userId) => Queue(() => Native.Discord_Client_BlockUser(_client, userId, &OnDone, IntPtr.Zero, 6));
	public static void Unblock(ulong userId) => Queue(() => Native.Discord_Client_UnblockUser(_client, userId, &OnDone, IntPtr.Zero, 7));

	public static void Answer(DiscordInvite invite, bool accept) => Queue(() =>
	{
		if (!_invites.Remove(invite)) return;
		IntPtr handle = invite.Handle;
		if (accept) Native.Discord_Client_AcceptActivityInvite(_client, &handle, &OnAccepted, IntPtr.Zero, IntPtr.Zero);
		DropInvite(invite);
		Invites = _invites.ToArray();
		Changed?.Invoke();
	});

	private static void DropInvite(DiscordInvite invite)
	{
		IntPtr handle = invite.Handle;
		Native.Discord_ActivityInvite_Drop(&handle);
	}

	private static DiscordFriend[] ReadFriends()
	{
		var list = new List<DiscordFriend>();
		Native.Span span = default;
		Native.Discord_Client_GetRelationships(_client, &span);
		for (nuint i = 0; i < span.Size; i++)
		{
			IntPtr* r = &span.Ptr[i];
			int discord = Native.Discord_RelationshipHandle_DiscordRelationshipType(r), game = Native.Discord_RelationshipHandle_GameRelationshipType(r);
			int relation = discord is >= Native.RelationFriend and <= Native.RelationOutgoing ? discord
				: game is Native.RelationFriend or Native.RelationIncoming or Native.RelationOutgoing ? game : Native.RelationNone;
			if (relation != Native.RelationNone) list.Add(ReadFriend(Native.Discord_RelationshipHandle_Id(r), r, relation, relation != discord));
			Native.Discord_RelationshipHandle_Drop(r);
		}
		Native.Discord_Free(span.Ptr);
		return list.OrderBy(f => f.Relation switch { Native.RelationIncoming => 0, Native.RelationBlocked => 3, Native.RelationOutgoing => 2, _ => 1 })
			.ThenBy(f => !f.InGame).ThenBy(f => f.Status == "Offline").ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private static DiscordFriend ReadFriend(ulong id, IntPtr* relationship, int relation, bool game)
	{
		string name = "A Discord user", username = "", status = "Offline", playing = "", join = null;
		bool inGame = false;
		IntPtr user;
		if (Native.Discord_RelationshipHandle_User(relationship, &user))
		{
			(name, username) = Names(&user);
			status = Native.Discord_UserHandle_Status(&user) switch
			{
				Native.StatusOnline => "Online", Native.StatusIdle => "Idle", Native.StatusDnd => "Do not disturb", Native.StatusStreaming => "Streaming", _ => "Offline",
			};
			IntPtr activity;
			if (Native.Discord_UserHandle_GameActivity(&user, &activity))
			{
				ulong app = 0;
				inGame = Native.Discord_Activity_ApplicationId(&activity, &app) && app == Native.ApplicationId;
				Native.DString text = default;
				string details = Native.Discord_Activity_Details(&activity, &text) ? Native.Take(text) : "";
				string state = Native.Discord_Activity_State(&activity, &text) ? Native.Take(text) : "";
				if (!inGame)
				{
					Native.Discord_Activity_Name(&activity, &text);
					details = "Playing " + Native.Take(text);
					state = "";
				}
				playing = CommunityClient.Clean(state.Length > 0 ? details + " (" + state + ")" : details, 120);
				IntPtr party;
				if (inGame && Native.Discord_Activity_Party(&activity, &party))
				{
					Native.Discord_ActivityParty_Id(&party, &text);
					join = DiscordJoins.AddressOf(Native.Take(text));
					Native.Discord_ActivityParty_Drop(&party);
				}
				Native.Discord_Activity_Drop(&activity);
			}
			Native.Discord_UserHandle_Drop(&user);
		}
		return new DiscordFriend(id, name, username, relation, game, status, inGame, playing, join, _unread.Contains(id));
	}

	private static (string Name, string Username) Names(IntPtr* user)
	{
		Native.DString text = default;
		Native.Discord_UserHandle_DisplayName(user, &text);
		string name = CommunityClient.Clean(Native.Take(text), 64);
		Native.Discord_UserHandle_Username(user, &text);
		string username = CommunityClient.Clean(Native.Take(text), 64);
		return (name.Length > 0 ? name : username.Length > 0 ? username : "A Discord user", username);
	}

	private static string UserName(ulong id)
	{
		IntPtr user;
		if (!Native.Discord_Client_GetUser(_client, id, &user)) return "A Discord user";
		string name = Names(&user).Name;
		Native.Discord_UserHandle_Drop(&user);
		return name;
	}

	// Callbacks run inside RunCallbacks on the game thread; an exception escaping one would end the process.

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnJoin(Native.DString secret, IntPtr userData)
	{
		try { JoinSecret(Native.Take(secret), "Join on Discord"); }
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnInvite(IntPtr* invite, IntPtr userData)
	{
		try
		{
			if (Native.Discord_ActivityInvite_Type(invite) != Native.InviteJoin) { Native.Discord_ActivityInvite_Drop(invite); return; }
			ulong from = Native.Discord_ActivityInvite_SenderId(invite);
			foreach (var old in _invites.Where(i => i.From == from).ToArray()) { DropInvite(old); _invites.Remove(old); }
			var entry = new DiscordInvite(from, UserName(from), *invite);
			_invites.Add(entry);
			if (_invites.Count > 20) { DropInvite(_invites[0]); _invites.RemoveAt(0); }
			Invites = _invites.ToArray();
			Changed?.Invoke();
			MpMenu.Report(entry.Name + " invited you to play on Discord. Answer in Multiplayer, Community, Friends.");
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnAccepted(IntPtr* result, Native.DString secret, IntPtr userData)
	{
		try
		{
			string text = Native.Take(secret);
			if (Native.TakeFailure(result, "accept the invite") is { } error) Say(error);
			else JoinSecret(text, "Discord invite");
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnDone(IntPtr* result, IntPtr userData)
	{
		try
		{
			int verb = (int)userData;
			Say(Native.TakeFailure(result, Verbs[verb]) ?? Done[verb]);
			_friendsDirty = true;
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnRelationship(ulong userId, byte discord, IntPtr userData) => _friendsDirty = true;

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnUser(ulong userId, IntPtr userData) => _friendsDirty = true;
}
