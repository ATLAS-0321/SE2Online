using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using Y51_SE2Online.Core;
using Y51_SE2Online.Core.DiscordSdk;

namespace Y51_SE2Online.SyncEngine;

/// <summary>The Friends and Lobbies tabs. Everything shown from Discord is plain text, already clamped by DiscordPresence.</summary>
internal sealed partial class CommunityPage
{
	private const string FriendColumns = "*,170,*";
	private const string MemberColumns = "*,*,90";
	private readonly ListBox _friends = OnlineUi.TableList("CommunityFriends");
	private readonly ContentControl _friendDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
	private readonly TextBox _friendName = OnlineUi.Input("Discord username", 37);
	private readonly TextBox _dmBox = new() { Watermark = "Message (plain text)", MaxLength = 2000, FontSize = 22, MinHeight = 50 };
	private readonly ListBox _members = OnlineUi.TableList("CommunityLobbyMembers");
	private readonly ContentControl _memberDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
	private readonly ComboBox _lobbyRegion = Combo([AllChoice, .. CommunityClient.Regions]);
	private readonly ComboBox _lobbyStyle = Combo([AllChoice, .. CommunityClient.Playstyles]);
	private readonly TextBlock _lobbyState = OnlineUi.Text("", "SubtleNotice", 20);
	private readonly StackPanel _lobbyLines = new() { Spacing = 4 };
	private readonly TextBox _lobbyInput = new() { Watermark = "Message the lobby (plain text)", MaxLength = 2000, FontSize = 22, MinHeight = 50, Width = 520 };
	private Button _joinLobby, _leaveLobby, _voice, _mute, _deafen;

	private void OnDiscordChanged() => Dispatcher.UIThread.Post(ShowDiscord);
	private void OnDiscordNote(string text) => Dispatcher.UIThread.Post(() => _status.Text = text);

	private void ShowDiscord()
	{
		ShowFriends();
		ShowLobby();
	}

	// ── friends ──

	private Control BuildFriends()
	{
		_friends.ItemTemplate = new FuncDataTemplate<object>((o, _) => o switch
		{
			DiscordInvite i => Card(i.Name, "Game invite", "Invites you"),
			DiscordFriend f => Card(f.Name + (f.Unread ? " [new message]" : ""), f.Playing, RelationText(f)),
			_ => OnlineUi.Text(""),
		});
		_friends.SelectionChanged += (_, _) => ShowFriend(_friends.SelectedItem);
		var add = OnlineUi.Button("Add friend", () => { DiscordPresence.SendFriendRequest(_friendName.Text); _friendName.Text = ""; }, "CommunityAddFriend");
		var toolbar = OnlineUi.Row(_friendName, add, OnlineUi.Button("Refresh", ShowDiscord, "CommunityRefreshFriends"));
		Control headers = null;
		return Split(toolbar, headers, _friends, null, _friendDetail);
	}

	private static string RelationText(DiscordFriend f) => f.Relation switch
	{
		Native.RelationIncoming => "Wants to be friends",
		Native.RelationOutgoing => "Request sent",
		Native.RelationBlocked => "Blocked",
		_ => f.InGame ? "In SE2 Online" : f.Status,
	};

	private void ShowFriends()
	{
		object selected = _friends.SelectedItem;
		object[] rows = [.. DiscordPresence.Invites, .. DiscordPresence.Friends];
		_friends.ItemsSource = rows;
		_friends.SelectedItem = rows.FirstOrDefault(r => (r, selected) switch
		{
			(DiscordFriend a, DiscordFriend b) => a.Id == b.Id,
			(DiscordInvite a, DiscordInvite b) => a.From == b.From,
			_ => false,
		});
		if (_friends.SelectedItem != null) return;
		_friendKey = null;
		_friendDetail.Content = !DiscordPresence.Connected
			? OnlineUi.EmptyState("Discord is not connected", "Sign in with Steam and keep \"Show what I'm playing on Discord\" on. Link Discord to see your Discord friends.")
			: OnlineUi.EmptyState("No friend selected", "Discord friends and SE2 Online game friends. Add a friend by Discord username.");
	}

	// Redraws only when the shown row or its messages changed, so a half-typed report or message survives presence updates.
	private object _friendKey, _memberKey;

	private void ShowFriend(object item)
	{
		if (item == null || Equals((item, DiscordPresence.Dm), _friendKey)) return;
		_friendKey = (item, DiscordPresence.Dm);
		if (item is DiscordInvite invite)
		{
			_friendDetail.Content = OnlineUi.DetailPanel(OnlineUi.Stack(Wrap(OnlineUi.Text(invite.Name, "SubTitle", 26)), Wrap(OnlineUi.Text("Invited you to play on their server.", "SubtleNotice", 19))),
				OnlineUi.Button("Accept", () => DiscordPresence.Answer(invite, true), "CommunityAcceptInvite"),
				OnlineUi.Button("Decline", () => DiscordPresence.Answer(invite, false), "CommunityDeclineInvite"));
			return;
		}
		if (item is not DiscordFriend f) return;
		var stack = new StackPanel { Spacing = 8 };
		stack.Children.Add(Wrap(OnlineUi.Text(f.Name, "SubTitle", 26)));
		stack.Children.Add(OnlineUi.Facts(
			("Discord", OnlineUi.Value(f.Game ? "Game friend (no Discord account linked)" : "@" + f.Username)),
			("Status", OnlineUi.Value(RelationText(f))),
			("Playing", OnlineUi.Value(f.Playing.Length > 0 ? f.Playing : "Nothing right now"))));
		var buttons = new List<Button>();
		if (f.JoinAddress != null) buttons.Add(OnlineUi.Button("Join their server", () => MpMenu.JoinAddress(f.JoinAddress), "CommunityJoinFriend"));
		switch (f.Relation)
		{
			case Native.RelationFriend:
				var invite2 = OnlineUi.Button("Invite to my server", () => DiscordPresence.Invite(f.Id), "CommunityInviteFriend");
				invite2.IsEnabled = DiscordPresence.CanInvite;
				buttons.Add(invite2);
				buttons.Add(OnlineUi.Button("Remove friend", () => DiscordPresence.Remove(f.Id), "CommunityRemoveFriend"));
				break;
			case Native.RelationIncoming:
				buttons.Add(OnlineUi.Button("Accept", () => DiscordPresence.Accept(f), "CommunityAcceptFriend"));
				buttons.Add(OnlineUi.Button("Decline", () => DiscordPresence.Decline(f), "CommunityDeclineFriend"));
				break;
			case Native.RelationOutgoing:
				buttons.Add(OnlineUi.Button("Cancel request", () => DiscordPresence.Cancel(f), "CommunityCancelFriend"));
				break;
		}
		buttons.Add(f.Relation == Native.RelationBlocked
			? OnlineUi.Button("Unblock", () => DiscordPresence.Unblock(f.Id), "CommunityUnblock")
			: OnlineUi.Button("Block", () => DiscordPresence.Block(f.Id), "CommunityBlock"));
		buttons.Add(OnlineUi.Button("Report", () => ReportForm(_friendDetail, f.Id, f.Name, null), "CommunityReport"));
		if (MpMenu.Settings.DiscordBeta && f.Relation == Native.RelationFriend && !f.Game)
		{
			DiscordPresence.OpenDm(f.Id);
			stack.Children.Add(OnlineUi.Heading("MESSAGES"));
			if (DiscordPresence.DmPeer == f.Id)
				foreach (var line in DiscordPresence.Dm) stack.Children.Add(LineText(line));
			(_dmBox.Parent as Panel)?.Children.Remove(_dmBox);
			stack.Children.Add(_dmBox);
			stack.Children.Add(OnlineUi.Button("Send", () => { DiscordPresence.SendDm(f.Id, _dmBox.Text); _dmBox.Text = ""; }, "CommunitySendDm"));
		}
		_friendDetail.Content = OnlineUi.DetailPanel(stack, buttons.ToArray());
	}

	private static TextBlock LineText(DiscordLine line) => Wrap(OnlineUi.Text(line.Name + ": " + line.Text, line.Mine ? "SubtleNotice" : null, 19));

	private void ReportForm(ContentControl panel, ulong user, string name, string text)
	{
		var reason = OnlineUi.Input("What happened? (280 characters)", 280);
		var send = OnlineUi.Button("Send report", () =>
		{
			if (string.IsNullOrWhiteSpace(reason.Text)) { _status.Text = "Say what happened first."; return; }
			DiscordPresence.Report(user, name, reason.Text.Trim(), text);
			_friendKey = _memberKey = null;
			panel.Content = OnlineUi.EmptyState("Report sent", "The SE2 Online admins read every report. Block stops them reaching you on Discord.");
		}, "CommunitySendReport");
		panel.Content = OnlineUi.DetailPanel(OnlineUi.Stack(Wrap(OnlineUi.Text("Report " + name, "SubTitle", 26)), reason), send);
	}

	// ── lobbies (beta) ──

	private Control BuildLobbies()
	{
		_lobbyRegion.SelectedIndex = _lobbyStyle.SelectedIndex = 0;
		_joinLobby = OnlineUi.Button("Join lobby", () => DiscordPresence.JoinLobby(Pick(_lobbyRegion), Pick(_lobbyStyle)), "CommunityJoinLobby");
		_leaveLobby = OnlineUi.Button("Leave", DiscordPresence.LeaveLobby, "CommunityLeaveLobby");
		_voice = OnlineUi.Button("Join voice", () => { if (DiscordPresence.InVoice) DiscordPresence.StopVoice(); else DiscordPresence.StartVoice(); }, "CommunityLobbyVoice");
		_mute = OnlineUi.Button("Mute", DiscordPresence.ToggleMute, "CommunityLobbyMute");
		_deafen = OnlineUi.Button("Deafen", DiscordPresence.ToggleDeafen, "CommunityLobbyDeafen");
		_members.ItemTemplate = new FuncDataTemplate<DiscordMember>((m, _) => m == null ? OnlineUi.Text("") :
			OnlineUi.TableRow(MemberColumns, OnlineUi.Cell(m.Name, true, true), OnlineUi.Cell(m.Server ?? "Not on a listed server", true), OnlineUi.Cell(m.Speaking ? "Talking" : "")));
		_members.SelectionChanged += (_, _) => { if (_members.SelectedItem is DiscordMember m) ShowMember(m); };
		var toolbar = OnlineUi.Row(_lobbyRegion, _lobbyStyle, _joinLobby, _leaveLobby, _voice, _mute, _deafen);
		var headers = OnlineUi.TableHeader(MemberColumns, OnlineUi.HeaderLabel("PLAYER", true), OnlineUi.HeaderLabel("SERVER", true), OnlineUi.HeaderLabel("VOICE"));
		var send = OnlineUi.Button("Send", () => { DiscordPresence.SendLobby(_lobbyInput.Text); _lobbyInput.Text = ""; }, "CommunityLobbySend");
		var chat = OnlineUi.Stack(_lobbyState, new ScrollViewer { Content = _lobbyLines, Height = 260 }, OnlineUi.Row(_lobbyInput, send));
		var split = Split(toolbar, headers, _members, chat, _memberDetail);
		chat.IsVisible = true;
		return split;
	}

	private static string Pick(ComboBox box) => box.SelectedItem is string s && s != AllChoice ? s : null;

	private void ShowLobby()
	{
		if (_joinLobby == null) return;
		bool inLobby = DiscordPresence.InLobby, voice = DiscordPresence.InVoice;
		_joinLobby.IsEnabled = DiscordPresence.Connected && MpMenu.Settings.DiscordBeta;
		_leaveLobby.IsVisible = _voice.IsVisible = inLobby;
		_mute.IsVisible = _deafen.IsVisible = voice;
		_voice.Content = voice ? "Leave voice" : "Join voice";
		_mute.Content = DiscordPresence.Muted ? "Unmute" : "Mute";
		_deafen.Content = DiscordPresence.Deafened ? "Undeafen" : "Deafen";
		_lobbyState.Text = !inLobby ? (DiscordPresence.LobbyName != null ? "Joining the " + DiscordPresence.LobbyName + " lobby..." : "Not in a lobby.")
			: "Lobby " + DiscordPresence.LobbyName + (DiscordPresence.LinkedChannel != null ? ", mirrored to #" + DiscordPresence.LinkedChannel : "") + ". " + DiscordPresence.VoiceState + ".";
		_lobbyLines.Children.Clear();
		foreach (var line in DiscordPresence.LobbyChat.TakeLast(100)) _lobbyLines.Children.Add(LineText(line));
		var selected = _members.SelectedItem as DiscordMember;
		var members = DiscordPresence.Members;
		_members.ItemsSource = members;
		_members.SelectedItem = members.FirstOrDefault(m => m.Id == selected?.Id);
		if (_members.SelectedItem != null) return;
		_memberKey = null;
		_memberDetail.Content = inLobby ? OnlineUi.EmptyState("No player selected", "Pick a player to join their server, set their voice volume or report them.")
				: OnlineUi.EmptyState("Not in a lobby", "Pick a region and playstyle and join its Discord lobby to chat, talk and find a server together.");
	}

	private void ShowMember(DiscordMember m)
	{
		if (Equals(m with { Volume = 0 }, _memberKey)) return;
		_memberKey = m with { Volume = 0 };
		var stack = new StackPanel { Spacing = 8 };
		stack.Children.Add(Wrap(OnlineUi.Text(m.Name, "SubTitle", 26)));
		stack.Children.Add(OnlineUi.Facts(("Server", OnlineUi.Value(m.Server ?? "Not on a listed server")), ("Voice", OnlineUi.Value(m.Speaking ? "Talking" : "Quiet"))));
		var (volume, volumeRow) = OnlineUi.Slider(0, 200, 10, v => v + "%");
		volume.Value = m.Volume;
		volume.PropertyChanged += (_, e) => { if (e.Property.Name == "Value" && (int)volume.Value != m.Volume) DiscordPresence.SetVolume(m.Id, (int)volume.Value); };
		stack.Children.Add(OnlineUi.Field("Voice volume", volumeRow));
		var buttons = new List<Button>();
		if (m.Server != null) buttons.Add(OnlineUi.Button("Join their server", () => MpMenu.JoinAddress(m.Server), "CommunityJoinMember"));
		buttons.Add(OnlineUi.Button("Block", () => DiscordPresence.Block(m.Id), "CommunityBlockMember"));
		buttons.Add(OnlineUi.Button("Report", () => ReportForm(_memberDetail, m.Id, m.Name, string.Join("\n", DiscordPresence.LobbyChat.Where(l => l.Author == m.Id).TakeLast(5).Select(l => l.Text))), "CommunityReportMember"));
		_memberDetail.Content = OnlineUi.DetailPanel(stack, buttons.ToArray());
	}
}
