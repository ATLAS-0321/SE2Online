using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.SyncEngine;

/// <summary>Community phase 2: notifications, se2.online friends and profiles, post and reply actions, server reviews and search.</summary>
internal sealed partial class CommunityPage
{
    private const string NoticeColumns = "*,140,90";
    private const string SearchColumns = "100,*";
    private static readonly string[] RegionChoices = ["Any", .. CommunityClient.Regions];

    // ── notifications ──

    internal static int Unread { get; private set; }
    internal static event Action NoticesChanged;
    private static long _nextPoll;
    private static bool _polling;

    /// <summary>UI thread, from the Online screen's refresh: polls the unread count every minute while the screen is open.
    /// The bearer-token poll is what marks the player online on se2.online, so it never runs while the menu is closed.</summary>
    internal static void PollNotices()
    {
        if (Client.Token == null) { if (Unread != 0) SetUnread(0); return; }
        long now = Environment.TickCount64;
        if (_polling || now < _nextPoll) return;
        _polling = true;
        _nextPoll = now + 60_000;
        var client = Client;
        Task.Run(async () =>
        {
            int? unread = null;
            try { unread = (await client.NoticesAsync().ConfigureAwait(false))?.Unread; }
            catch (Exception ex) { GameLog.Instance.WarnOnce("community-notices", "community: notifications: " + ex.Message); }
            Dispatcher.UIThread.Post(() => { _polling = false; if (unread is int n && n != Unread) SetUnread(n); });
        });
    }

    private static void SetUnread(int count) { Unread = Math.Max(0, count); NoticesChanged?.Invoke(); }

    private void ShowUnread() => _tabButtons[5].Content = Unread > 0 ? $"Notifications ({Unread})" : "Notifications";

    private readonly ListBox _notices = OnlineUi.TableList("CommunityNotices");
    private readonly ContentControl _noticeDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private Button _moreNotices;
    private string _nextNotices;
    private CommunityNotice[] _noticeRows = [];

    private Control BuildNotices()
    {
        _notices.ItemTemplate = new FuncDataTemplate<CommunityNotice>((n, _) => n == null ? null : Card((n.Read ? "" : "[New] ") + NoticeText(n),
            CommunityClient.Clean(n.Kind, 20).Replace('_', ' ') + "  |  " + CommunityClient.Age(n.Created, Now), null, n.Read));
        _notices.SelectionChanged += (_, _) => { if (_notices.SelectedItem is CommunityNotice n) OpenNotice(n); };
        _moreNotices = OnlineUi.Button("Load more", () => LoadNotices(true), "CommunityMoreNotices");
        var toolbar = OnlineUi.Row(OnlineUi.Button("Refresh", () => LoadNotices(false), "CommunityRefreshNotices"),
            OnlineUi.Button("Mark all read", () => Run(c => c.ReadNoticesAsync(), r => { SetUnread(r?.Unread ?? 0); LoadNotices(false); }, "Marking read..."), "CommunityReadNotices"));
        Control headers = null;
        _noticeDetail.Content = OnlineUi.EmptyState("No notification selected", "Replies, mentions, follows, crew news and event reminders land here.");
        return Split(toolbar, headers, _notices, _moreNotices, _noticeDetail);
    }

    private static string NoticeText(CommunityNotice n) =>
        (n.Actor != null ? AuthorName(n.Actor) + ": " : "") + CommunityClient.Clean(n.Text, 120);

    private void LoadNotices(bool more)
    {
        if (NeedSignIn()) return;
        Run(c => c.NoticesAsync(more ? _nextNotices : null), page =>
        {
            var rows = page?.Notifications?.Where(n => n != null).ToArray() ?? [];
            _noticeRows = more ? [.. _noticeRows, .. rows] : rows;
            if (_noticeRows.Length > 500) _noticeRows = _noticeRows[^500..];
            _nextNotices = page?.Next;
            _notices.ItemsSource = _noticeRows;
            _moreNotices.IsVisible = !string.IsNullOrEmpty(_nextNotices);
            if (page != null) SetUnread(page.Unread);
            if (_noticeRows.Length == 0) _noticeDetail.Content = OnlineUi.EmptyState("No notifications", "Nothing new yet.");
        });
    }

    private void OpenNotice(CommunityNotice n)
    {
        if (!n.Read) Run(c => c.ReadNoticesAsync([n.Id]), r => { n.Read = true; if (r != null) SetUnread(r.Unread); }, "Marking read...");
        string target = n.Target ?? "";
        switch (n.Kind)
        {
            case "reply": case "mention": OpenPost(target, _noticeDetail); break;
            case "follow": case "friend": if (n.Actor != null) ShowProfile(_noticeDetail, n.Actor.SteamId); break;
            case "event": OpenEvent(target, _noticeDetail); break;
            case "review_reply": OpenServerPage(target, _noticeDetail); break;
            default: if (n.Kind?.StartsWith("crew", StringComparison.Ordinal) == true) OpenCrew(target, _noticeDetail); break;
        }
    }

    // ── se2.online friends (kept apart from the Discord friends tab) ──

    private readonly ListBox _siteFriends = OnlineUi.TableList("CommunitySiteFriends");
    private readonly ContentControl _siteFriendDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    private Control BuildSiteFriends()
    {
        _siteFriends.ItemTemplate = new FuncDataTemplate<CommunityRef>((f, _) => f == null ? null : Card(AuthorName(f), null,
            f.Online == true ? "Online" : f.Online == false ? "Offline" : "Hidden"));
        _siteFriends.SelectionChanged += (_, _) => { if (_siteFriends.SelectedItem is CommunityRef f) ShowProfile(_siteFriendDetail, f.SteamId); };
        var toolbar = OnlineUi.Row(OnlineUi.Button("Refresh", LoadSiteFriends, "CommunityRefreshSiteFriends"));
        Control headers = null;
        _siteFriendDetail.Content = OnlineUi.EmptyState("No friend selected", "Friends are players who follow each other on se2.online. Follow someone from their profile.");
        return Split(toolbar, headers, _siteFriends, null, _siteFriendDetail);
    }

    private void LoadSiteFriends()
    {
        if (NeedSignIn()) return;
        Run(c => c.FriendsAsync(), rows =>
        {
            _siteFriends.ItemsSource = rows.Where(f => f != null).Take(500).ToArray();
            if (rows.Length == 0) _siteFriendDetail.Content = OnlineUi.EmptyState("No friends yet", "Follow players from their profile; when they follow back you are friends.");
        });
    }

    // ── profiles ──

    private void ShowProfile(ContentControl panel, string steamId)
    {
        if (string.IsNullOrEmpty(steamId)) return;
        Run(c => c.ProfileAsync(steamId), p => { if (p != null) panel.Content = ProfileView(panel, p); });
    }

    private Control ProfileView(ContentControl panel, CommunityProfile p)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(Wrap(OnlineUi.Text(AuthorName(new CommunityRef { Name = p.Name, Badges = p.Badges }), "SubTitle", 26)));
        if (p.Hidden) stack.Children.Add(OnlineUi.Text("This player keeps their profile details private.", "SubtleNotice", 19));
        var rel = p.Relation;
        stack.Children.Add(OnlineUi.Facts(
            ("Status", p.Online == null ? null : OnlineUi.Value(p.Online == true ? "Online" : "Offline")),
            ("Region", string.IsNullOrEmpty(p.Region) ? null : OnlineUi.Value(CommunityClient.Clean(p.Region, 4))),
            ("Playstyles", p.Playstyles?.Length > 0 ? OnlineUi.Value(CommunityClient.Clean(string.Join(", ", p.Playstyles), 100)) : null),
            ("Playtime", p.Playtime == null ? null : OnlineUi.Value($"{p.Playtime / 60} hours in Space Engineers 2")),
            ("Joined", OnlineUi.Value(LocalDate(p.Joined, "d"))),
            ("Activity", OnlineUi.Value($"{p.Posts} posts, {p.Recommendations} recommendations" + (p.Events != null ? $", {p.Events} events attended" : ""))),
            ("Social", p.Followers == null ? null : OnlineUi.Value($"{p.Followers} followers, {p.Following} following, {p.Friends} friends")),
            ("You", rel == null ? null : OnlineUi.Value(rel.Following && rel.FollowsYou ? "Friends" : rel.Following ? "Following" : rel.FollowsYou ? "Follows you" : "Not following"))));
        if (!string.IsNullOrEmpty(p.Bio)) stack.Children.Add(OnlineUi.Value(CommunityClient.Clean(p.Bio, 500, true)));
        if (p.Showcase is { } sc) stack.Children.Add(OnlineUi.Button("Showcase: " + CommunityClient.Clean(sc.Title, 80), () => OpenShowcase(sc, panel), "CommunityShowcase"));
        var buttons = new List<Button>();
        if (Client.Token != null && rel != null && p.SteamId != _profile?.SteamId)
        {
            buttons.Add(OnlineUi.Button(rel.Following ? "Unfollow" : "Follow",
                () => Run(c => rel.Following ? c.UnfollowAsync(p.SteamId) : c.FollowAsync(p.SteamId), () => ShowProfile(panel, p.SteamId), "Saving..."), "CommunityFollow"));
            buttons.Add(OnlineUi.Button(rel.Muted ? "Unmute" : "Mute",
                () => Run(c => rel.Muted ? c.UnmuteAsync(p.SteamId) : c.MuteAsync(p.SteamId), () => ShowProfile(panel, p.SteamId), "Saving..."), "CommunityMute"));
            buttons.Add(OnlineUi.Button("Report", () => ReportSite(panel, "profile", p.SteamId, p.Name), "CommunityReportProfile"));
        }
        if (!p.Hidden)
        {
            var friends = new WrapPanel();
            stack.Children.Add(friends);
            buttons.Add(OnlineUi.Button("Show friends", () => Run(c => c.FriendsAsync(p.SteamId), rows =>
            {
                friends.Children.Clear();
                foreach (var f in rows.Where(f => f != null).Take(200)) friends.Children.Add(OnlineUi.SmallButton(AuthorName(f), () => ShowProfile(panel, f.SteamId)));
                if (rows.Length == 0) friends.Children.Add(OnlineUi.Text("No friends yet.", "SubtleNotice", 19));
            }), "CommunityProfileFriends"));
        }
        buttons.Add(OnlineUi.Button("Open on se2.online", () => OpenPage(Client.SiteLink("/u/" + Uri.EscapeDataString(p.SteamId))), "CommunityOpenProfile"));
        return OnlineUi.DetailPanel(stack, buttons.ToArray());
    }

    private void OpenShowcase(CommunityShowcase sc, ContentControl panel)
    {
        if (sc.Kind == "build") OpenPost(sc.Id, panel);
        else if (sc.Kind == "crew") OpenCrew(sc.Id, panel);
        else if (sc.Kind == "server") OpenServerPage(sc.Id, panel);
    }

    private void EditProfile()
    {
        if (NeedSignIn()) return;
        var me = _profile;
        var bio = new TextBox { Watermark = "Bio (500 characters, plain text)", MaxLength = 500, FontSize = 22, MinHeight = 140, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = me?.Bio ?? "" };
        var region = RegionCombo(me?.Region);
        var styles = PlaystyleChecks(me?.Playstyles);
        string[] privacy = ["public", "friends", "private"];
        var who = Combo(["Everyone", "Friends only", "Only me"]);
        who.SelectedIndex = Math.Max(0, Array.IndexOf(privacy, me?.Privacy));
        var save = OnlineUi.Button("Save profile", () => Run(c => c.UpdateMeAsync(bio.Text?.Trim() ?? "", RegionValue(region), Checked(styles), privacy[Math.Max(0, who.SelectedIndex)]),
            p => { if (p != null) _profile = p; ShowAccount(); _status.Text = "Profile saved."; }, "Saving profile..."), "CommunitySaveProfile");
        var web = OnlineUi.Button("Showcase on se2.online", () => OpenPage(ProfilePage), "CommunityEditProfileWeb");
        foreach (var b in _tabButtons) b.Classes.Remove("Selected");
        _tab.Content = OnlineUi.DetailPanel(OnlineUi.Stack(Wrap(OnlineUi.Text("Your profile", "SubTitle", 26)), bio, OnlineUi.Field("Region", region), StyleRow(styles),
            OnlineUi.Field("Who sees bio, region, playstyles, playtime and online status", who)), save, web);
    }

    private void ReportSite(ContentControl panel, string kind, string id, string name)
    {
        if (NeedSignIn()) return;
        var reason = OnlineUi.Input("What is wrong? (500 characters)", 500);
        var send = OnlineUi.Button("Send report", () =>
        {
            string text = reason.Text?.Trim() ?? "";
            if (text.Length == 0) { _status.Text = "Say what is wrong first."; return; }
            Run(c => c.ReportAsync(kind, id, text), () => panel.Content = OnlineUi.EmptyState("Report sent", "The se2.online admins read every report."), "Reporting...");
        }, "CommunitySendSiteReport");
        panel.Content = OnlineUi.DetailPanel(OnlineUi.Stack(Wrap(OnlineUi.Text("Report " + CommunityClient.Clean(name, 100), "SubTitle", 26)), reason), send);
    }

    // ── posts and replies ──

    private bool IsMe(CommunityRef who) => _profile != null && who?.SteamId == _profile.SteamId;

    private void PostExtras(StackPanel stack, CommunityPost p, ContentControl panel)
    {
        foreach (var m in (p.Images ?? []).Where(m => m != null).Take(4)) stack.Children.Add(PostImage(m.Url));
        if (p.Workshop is { } w)
        {
            stack.Children.Add(OnlineUi.Button("Steam Workshop: " + CommunityClient.Clean(w.Title, 120),
                () => OpenPage("https://steamcommunity.com/sharedfiles/filedetails/?id=" + Uri.EscapeDataString(w.Id)), "CommunityWorkshop"));
            if (!string.IsNullOrEmpty(w.Preview)) stack.Children.Add(PostImage(w.Preview));
        }
        bool mine = IsMe(p.Author), admin = _profile?.Admin == true;
        var actions = new List<Control>();
        if (p.Author != null) actions.Add(OnlineUi.SmallButton("Profile", () => ShowProfile(panel, p.Author.SteamId)));
        if (mine) actions.Add(OnlineUi.SmallButton("Edit", () => EditPost(p, panel)));
        if (mine || admin) actions.Add(Confirm("Delete", () => Run(c => c.DeletePostAsync(p.Id), () =>
        {
            panel.Content = OnlineUi.EmptyState("Post deleted", "");
            if (_loaded[0]) LoadPosts(false);
        }, "Deleting...")));
        if (Client.Token != null && !mine) actions.Add(OnlineUi.SmallButton("Report", () => ReportSite(panel, "post", p.Id, p.Title)));
        stack.Children.Add(OnlineUi.Row(actions.ToArray()));
    }

    private Control ReplyActions(CommunityReply r, CommunityPost p, ContentControl panel)
    {
        static string ScoreText(int score, int mine) => $"Score {score}" + (mine > 0 ? " (up)" : mine < 0 ? " (down)" : "");
        var score = OnlineUi.Text(ScoreText(r.Score, r.MyVote), "SubtleNotice", 18);
        Button Vote(string label, int value) => OnlineUi.SmallButton(label, () =>
        {
            if (NeedSignIn()) return;
            int v = r.MyVote == value ? 0 : value;
            Run(c => c.ReplyVoteAsync(r.Id, v), res => { if (res == null) return; r.Score = res.Score; r.MyVote = res.MyVote; score.Text = ScoreText(res.Score, res.MyVote); }, "Voting...");
        });
        var actions = new List<Control> { score };
        bool mine = IsMe(r.Author);
        if (!mine) { actions.Add(Vote("Up", 1)); actions.Add(Vote("Down", -1)); }
        if (r.Author != null) actions.Add(OnlineUi.SmallButton("Profile", () => ShowProfile(panel, r.Author.SteamId)));
        if (mine || _profile?.Admin == true) actions.Add(Confirm("Delete", () => Run(c => c.DeleteReplyAsync(r.Id), () => OpenPost(p.Id, panel), "Deleting...")));
        if (Client.Token != null && !mine) actions.Add(OnlineUi.SmallButton("Report", () => ReportSite(panel, "reply", r.Id, "reply by " + AuthorName(r.Author))));
        return OnlineUi.Row(actions.ToArray());
    }

    private void EditPost(CommunityPost p, ContentControl panel)
    {
        var title = OnlineUi.Input("Title (3-120 characters)", 120);
        title.Text = p.Title;
        var text = new TextBox { Watermark = "Your post (plain text)", MaxLength = 4000, FontSize = 22, MinHeight = 220, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = p.Text };
        var save = OnlineUi.Button("Save post", () =>
        {
            string t = title.Text?.Trim() ?? "", body = text.Text?.Trim() ?? "";
            if (t.Length < 3 || body.Length == 0) { _status.Text = "A post needs a title of 3 or more characters and some text."; return; }
            Run(c => c.EditPostAsync(p.Id, t, body), _ => { OpenPost(p.Id, panel); if (_loaded[0]) LoadPosts(false); }, "Saving post...");
        }, "CommunitySavePost");
        panel.Content = OnlineUi.Scroll(OnlineUi.Stack(OnlineUi.Text("Edit post", "SubTitle", 26), title, text, OnlineUi.Row(save, OnlineUi.Button("Cancel", () => OpenPost(p.Id, panel), "CommunityCancelEdit"))));
    }

    private static Control PostImage(string url)
    {
        var image = new Image { MaxWidth = CommunityImages.Width, MaxHeight = CommunityImages.Width, Stretch = Avalonia.Media.Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        CommunityImages.Load(url, bitmap => image.Source = bitmap);
        return image;
    }

    // ── server pages ──

    private void OpenServerPage(string key, ContentControl panel) =>
        Run(c => c.ServerPageAsync(key), page => panel.Content = page?.Server != null ? ServerDetail(page.Server, page) : OnlineUi.EmptyState("Server not found", "Nobody recommends this server any more."));

    private void ServerExtras(StackPanel stack, CommunityServer s, CommunityServerPage page)
    {
        stack.Children.Add(OnlineUi.Facts(
            ("Rating", s.Rating == null ? null : OnlineUi.Value($"{s.Rating:0.0} of 5 from {s.Reviews} reviews")),
            ("Tags", s.Tags?.Length > 0 ? OnlineUi.Value(CommunityClient.Clean(string.Join(", ", s.Tags), 200)) : null)));
        string address = CommunityClient.Clean(s.Address, 300);
        if (address.Length > 0)
        {
            string link = Client.JoinLink(address);
            stack.Children.Add(OnlineUi.Heading("SHARE"));
            stack.Children.Add(OnlineUi.Value(link, 18));
            stack.Children.Add(OnlineUi.Row(OnlineUi.SmallButton("Copy link", () => CopyText(link)), OnlineUi.SmallButton("Open join page", () => OpenPage(link))));
        }
        var reviews = new StackPanel { Spacing = 6 };
        stack.Children.Add(OnlineUi.Heading("REVIEWS"));
        stack.Children.Add(reviews);
        if (page != null) FillReviews(reviews, s, page);
        else Run(c => c.ServerPageAsync(s.Key), p => FillReviews(reviews, s, p), "Loading reviews...");
    }

    private void FillReviews(StackPanel reviews, CommunityServer s, CommunityServerPage page)
    {
        reviews.Children.Clear();
        if (page == null) return;
        if (page.Owner != null) reviews.Children.Add(Wrap(OnlineUi.Text("Verified owner: " + AuthorName(page.Owner), "SubtleNotice", 18)));
        foreach (var r in (page.Reviews ?? []).Where(r => r != null).Take(100))
        {
            reviews.Children.Add(Wrap(OnlineUi.Text($"{Math.Clamp(r.Rating, 1, 5)}/5 from {AuthorName(r.Author)}, {CommunityClient.Age(r.Created, Now)}", "SubtleNotice", 18)));
            if (!string.IsNullOrEmpty(r.Text)) reviews.Children.Add(OnlineUi.Value(CommunityClient.Clean(r.Text, 1000, true), 20));
            if (r.Reply != null) reviews.Children.Add(OnlineUi.Value("Owner reply: " + CommunityClient.Clean(r.Reply.Text, 1000, true), 19));
        }
        if (page.Reviews == null || page.Reviews.Length == 0) reviews.Children.Add(OnlineUi.Text("No reviews yet.", "SubtleNotice", 19));
        if (Client.Token == null || MpMenu.Settings.JoinedServers?.Contains(s.Key) != true)
        {
            reviews.Children.Add(OnlineUi.Text(Client.Token == null ? "Sign in to review servers you joined." : "Join this server to review it.", "SubtleNotice", 18));
            return;
        }
        void Reload() => Run(c => c.ServerPageAsync(s.Key), p => FillReviews(reviews, s, p), "Loading reviews...");
        var rating = Combo(["5 - Great", "4 - Good", "3 - OK", "2 - Poor", "1 - Bad"]);
        rating.SelectedIndex = page.Mine == null ? 0 : 5 - Math.Clamp(page.Mine.Rating, 1, 5);
        var text = new TextBox { Watermark = "Your review (1000 characters, plain text)", MaxLength = 1000, FontSize = 22, MinHeight = 100, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = page.Mine?.Text ?? "" };
        var controls = new List<Control> { OnlineUi.Button(page.Mine == null ? "Post review" : "Update review",
            () => Run(c => c.ReviewAsync(s.Key, 5 - Math.Max(0, rating.SelectedIndex), text.Text?.Trim() ?? ""), _ => Reload(), "Saving review..."), "CommunityReview") };
        if (page.Mine != null) controls.Add(Confirm("Delete review", () => Run(c => c.DeleteReviewAsync(s.Key), Reload, "Deleting...")));
        reviews.Children.Add(OnlineUi.Field("Your rating", rating));
        reviews.Children.Add(text);
        reviews.Children.Add(OnlineUi.Row(controls.ToArray()));
    }

    private void CopyText(string text)
    {
        TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text);
        _status.Text = "Link copied.";
    }

    // ── search ──

    private readonly TextBox _query = OnlineUi.Input("Search posts, crews, servers, events and players", 60);
    private readonly ListBox _results = OnlineUi.TableList("CommunitySearchResults");
    private readonly ContentControl _resultDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    private Control BuildSearch()
    {
        _query.Width = 520;
        _results.ItemTemplate = new FuncDataTemplate<object>((o, _) => o switch
        {
            CommunityPost p => OnlineUi.TableRow(SearchColumns, OnlineUi.Cell("Post"), OnlineUi.Cell(CommunityClient.Clean(p.Title, 120), true, true)),
            CommunityCrew c => OnlineUi.TableRow(SearchColumns, OnlineUi.Cell("Crew"), OnlineUi.Cell($"[{CommunityClient.Clean(c.Tag, 5)}] {CommunityClient.Clean(c.Name, 32)}", true, true)),
            CommunityServer s => OnlineUi.TableRow(SearchColumns, OnlineUi.Cell("Server"), OnlineUi.Cell(CommunityClient.Clean(s.Name, 100), true, true)),
            CommunityEvent e => OnlineUi.TableRow(SearchColumns, OnlineUi.Cell("Event"), OnlineUi.Cell(CommunityClient.Clean(e.Title, 100) + ", " + When(e), true, true)),
            CommunityRef r => OnlineUi.TableRow(SearchColumns, OnlineUi.Cell("Player"), OnlineUi.Cell(AuthorName(r), true, true)),
            _ => OnlineUi.Text(""),
        });
        _results.SelectionChanged += (_, _) =>
        {
            switch (_results.SelectedItem)
            {
                case CommunityPost p: OpenPost(p.Id, _resultDetail); break;
                case CommunityCrew c: OpenCrew(c.Id, _resultDetail); break;
                case CommunityServer s: OpenServerPage(s.Key, _resultDetail); break;
                case CommunityEvent e: OpenEvent(e.Id, _resultDetail); break;
                case CommunityRef r: ShowProfile(_resultDetail, r.SteamId); break;
            }
        };
        var toolbar = OnlineUi.Row(_query, OnlineUi.Button("Search", Search, "CommunitySearch"));
        var headers = OnlineUi.TableHeader(SearchColumns, OnlineUi.HeaderLabel("KIND"), OnlineUi.HeaderLabel("RESULT", true));
        _resultDetail.Content = OnlineUi.EmptyState("Search se2.online", "Type at least 2 characters. Crew boards are not searched.");
        return Split(toolbar, headers, _results, null, _resultDetail);
    }

    private void Search()
    {
        string q = _query.Text?.Trim() ?? "";
        if (q.Length < 2) { _status.Text = "Type at least 2 characters."; return; }
        Run(c => c.SearchAsync(q), r =>
        {
            r ??= new CommunitySearch();
            object[] rows = [.. r.Posts ?? [], .. r.Crews ?? [], .. r.Servers ?? [], .. r.Events ?? [], .. r.Players ?? []];
            _results.ItemsSource = rows.Where(o => o != null).ToArray();
            if (rows.Length == 0) _resultDetail.Content = OnlineUi.EmptyState("Nothing found", "Try another word.");
        }, "Searching...");
    }

    // ── shared ──

    private sealed record JoinedServer(string FavoriteKey, string Name, string Address);

    /// <summary>The listed dedicated server this session is on, else the last one joined (saved in the settings).</summary>
    private static JoinedServer LastServer()
    {
        if (CurrentListing() is { } l) return new(l.FavoriteKey, l.Name, l.Address);
        var s = MpMenu.Settings;
        return string.IsNullOrEmpty(s.LastServerKey) ? null : new(s.LastServerKey, s.LastServerName, s.LastServerAddress);
    }

    private static string LocalDate(long unixMs, string format) =>
        DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(unixMs, 0, 253402300799999)).ToLocalTime().ToString(format);

    private static ComboBox RegionCombo(string selected)
    {
        var box = Combo(RegionChoices);
        box.SelectedIndex = Math.Max(0, Array.IndexOf(RegionChoices, selected));
        return box;
    }

    private static string RegionValue(ComboBox box) => box.SelectedIndex > 0 ? RegionChoices[box.SelectedIndex] : "";

    private static (string Key, CheckBox Box)[] PlaystyleChecks(string[] selected)
    {
        var styles = CommunityClient.Playstyles.Select(s => (Key: s, Box: OnlineUi.Check(s))).ToArray();
        foreach (var (key, box) in styles) box.IsChecked = selected?.Contains(key) == true;
        return styles;
    }

    private static string[] Checked((string Key, CheckBox Box)[] styles) => styles.Where(s => s.Box.IsChecked == true).Select(s => s.Key).ToArray();

    private static Control StyleRow((string Key, CheckBox Box)[] styles) => OnlineUi.Row(styles.Select(s => (Control)s.Box).ToArray());

    /// <summary>A button that only acts on its second click, for deletes.</summary>
    private static Button Confirm(string label, Action action)
    {
        Button button = null;
        button = OnlineUi.SmallButton(label, () =>
        {
            if (button.Tag is true) { action(); return; }
            button.Tag = true;
            button.Content = "Click again to confirm";
        });
        return button;
    }
}

/// <summary>Post images and Workshop previews: downloaded through CommunityClient (8 MB cap, se2.online and Steam hosts only),
/// cached in the plugin data folder (64 MB, least recently shown dropped first) and decoded off the UI thread to 540 px wide.</summary>
internal static class CommunityImages
{
    public const int Width = 540;
    private const long CacheLimit = 64L * 1024 * 1024;

    public static void Load(string url, Action<Bitmap> done)
    {
        if (string.IsNullOrEmpty(url)) return;
        var client = CommunityPage.Client;
        Task.Run(async () =>
        {
            try
            {
                string folder = Directory.CreateDirectory(PluginPaths.Data("community-images")).FullName;
                string path = Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))) + ".img");
                byte[] bytes;
                if (File.Exists(path) && new FileInfo(path).Length <= CommunityClient.MediaLimit)
                {
                    bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                }
                else
                {
                    bytes = await client.MediaAsync(url).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
                    Prune(folder);
                }
                Bitmap bitmap;
                using (var stream = new MemoryStream(bytes)) bitmap = Bitmap.DecodeToWidth(stream, Width);
                Dispatcher.UIThread.Post(() => done(bitmap));
            }
            catch (Exception ex) { GameLog.Instance.Warn("community: image not shown: " + ex.Message); }
        });
    }

    private static void Prune(string folder)
    {
        long total = 0;
        foreach (var file in new DirectoryInfo(folder).GetFiles("*.img").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            total += file.Length;
            if (total > CacheLimit) file.Delete();
        }
    }
}
