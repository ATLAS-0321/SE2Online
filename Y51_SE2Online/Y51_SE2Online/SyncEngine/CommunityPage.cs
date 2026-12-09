using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Keen.VRage.UI.AvaloniaInterface.Utilities;
using Steamworks;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.SyncEngine;

/// <summary>The Community tab: se2.online board, recommended servers and the find-players list. Browsing works signed out.</summary>
internal sealed partial class CommunityPage : UserControl
{
    public const string ProfilePage = "https://se2.online/settings/profile";
    private const string AllChoice = "All";

    private static CommunityClient _client;
    private static CommunityProfile _profile;
    private static readonly HttpClient AvatarHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    private readonly TextBlock _status = OnlineUi.Text("", "SubtleNotice", 20);
    private readonly ContentControl _tab = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Button[] _tabButtons;
    private readonly Control[] _tabs;
    private readonly bool[] _loaded = new bool[10];

    private readonly Image _avatar = new() { Width = 64, Height = 64, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _who = OnlineUi.Text("", "SubTitle", 28);
    private readonly TextBlock _whoDetail = OnlineUi.Text("", "SubtleNotice", 19);
    private readonly ProgressBar _busy = new() { IsIndeterminate = true, Height = 4, IsVisible = false, Margin = new Thickness(0, 0, 0, 8) };
    private int _pending;
    /// <summary>The signed-in profile and the account buttons, for the Community screen's header row.</summary>
    internal readonly Control Header;
    private readonly Button _signIn, _signOut, _editProfile, _linkDiscord;

    private readonly ComboBox _category = Combo([AllChoice, .. CommunityClient.Categories]);
    private readonly ComboBox _sort = Combo(CommunityClient.Sorts);
    private readonly ListBox _posts = OnlineUi.TableList("CommunityPosts");
    private readonly ContentControl _postDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Button _morePosts;
    private string _nextPosts;
    private CommunityPost[] _postRows = [];

    private readonly ListBox _servers = OnlineUi.TableList("CommunityServers");
    private readonly ContentControl _serverDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Button _recommendHere;

    private readonly ComboBox _region = Combo([AllChoice, .. CommunityClient.Regions]);
    private readonly ComboBox _playstyle = Combo([AllChoice, .. CommunityClient.Playstyles]);
    private readonly ListBox _lfg = OnlineUi.TableList("CommunityLfg");
    private readonly ContentControl _lfgDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    private const string PostColumns = "*,130,200,80,90,130";
    private const string ServerColumns = "*,110,110,90";
    private const string LfgColumns = "200,70,*,200,120";

    // Shared with DiscordPresence on the game thread, so the first caller's instance wins.
    internal static CommunityClient Client => System.Threading.LazyInitializer.EnsureInitialized(ref _client, () => new CommunityClient(MpPlugin.Version) { Token = CommunityToken.Load() });

    public CommunityPage()
    {
        _signIn = OnlineUi.Button("Sign in with Steam", SignIn, "CommunitySignIn");
        _signOut = OnlineUi.Button("Sign out", SignOut, "CommunitySignOut");
        _editProfile = OnlineUi.Button("Edit profile", EditProfile, "CommunityEditProfile");
        _linkDiscord = OnlineUi.Button("Link Discord", LinkDiscord, "CommunityLinkDiscord");
        _avatar.Margin = new Thickness(0, 0, 16, 0);
        var names = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _who, _whoDetail } };
        var who = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { _avatar, names } };
        var account = OnlineUi.Row(_signIn, _linkDiscord, _editProfile, _signOut);
        account.VerticalAlignment = VerticalAlignment.Center;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(who);
        Grid.SetColumn(account, 1);
        header.Children.Add(account);
        Header = header;

        _morePosts = OnlineUi.Button("Load more", () => LoadPosts(true), "CommunityMorePosts");
        _recommendHere = OnlineUi.Button("Recommend this server", RecommendHere, "CommunityRecommendHere");
        _tabs = [BuildBoard(), BuildServers(), BuildLfg(), BuildFriends(), BuildLobbies(), BuildNotices(), BuildSiteFriends(), BuildCrews(), BuildEvents(), BuildSearch()];
        // The ids keep the automation names from the Online screen tab strip; the labels are what the player reads.
        string[] ids = ["Board", "Recommended servers", "Find players", "Friends", "Lobbies", "Notifications", "SE2 friends", "Crews", "Events", "Search"];
        string[] labels = ["Board", "Servers", "Find players", "Discord friends", "Lobbies", "Notifications", "Friends", "Crews", "Events", "Search"];
        _tabButtons = ids.Select((n, i) => OnlineUi.Button(labels[i], () => SelectTab(i), "Community" + n.Replace(" ", ""))).ToArray();
        var sections = new StackPanel { Spacing = 6 };
        foreach (int i in new[] { 0, 1, 2, 6, 3, 4, 7, 8, 5, 9 })
        {
            Button b = _tabButtons[i];
            b.Classes.Add("OnlineNavigation");
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            b.HorizontalContentAlignment = HorizontalAlignment.Left;
            b.FontSize = 22;
            b.MinHeight = 54;
            sections.Children.Add(b);
        }
        Styles.Add(new Style(s => s.OfType<Button>().Class("OnlineNavigation").Class("Selected")) { Setters = { new Setter(Button.BorderThicknessProperty, new Thickness(3)), new Setter(Button.BorderBrushProperty, new VRageDynamicResource("Primary")), new Setter(Button.FontWeightProperty, FontWeight.Bold) } });
        // A gap between rows so each list entry reads as its own card.
        Styles.Add(new Style(s => s.OfType<ListBoxItem>()) { Setters = { new Setter(Layoutable.MarginProperty, new Thickness(0, 0, 0, 6)) } });
        AttachedToVisualTree += (_, _) => { DiscordPresence.Changed += OnDiscordChanged; DiscordPresence.Note += OnDiscordNote; ShowDiscord(); };
        DetachedFromVisualTree += (_, _) => { DiscordPresence.Changed -= OnDiscordChanged; DiscordPresence.Note -= OnDiscordNote; };

        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        _status.Margin = new Thickness(0, 0, 0, 8);
        right.Children.Add(_status);
        Grid.SetRow(_busy, 1);
        right.Children.Add(_busy);
        Grid.SetRow(_tab, 2);
        right.Children.Add(_tab);
        Content = OnlineUi.Columns(OnlineUi.Panel(OnlineUi.Scroll(sections), new Thickness(14)), right, "290,24,*");
        AttachedToVisualTree += (_, _) => { NoticesChanged += ShowUnread; ShowUnread(); };
        DetachedFromVisualTree += (_, _) => NoticesChanged -= ShowUnread;
        AttachedToVisualTree += (_, _) => { ShowAccount(); if (_profile == null && Client.Token != null) Run(c => c.MeAsync(), p => { _profile = p; ShowAccount(); }); if (_tab.Content == null) SelectTab(0); };
    }

    private void SelectTab(int index)
    {
        _tab.Content = _tabs[index];
        for (int i = 0; i < _tabButtons.Length; i++)
            if (i == index) _tabButtons[i].Classes.Add("Selected"); else _tabButtons[i].Classes.Remove("Selected");
        if (_loaded[index]) return;
        _loaded[index] = true;
        switch (index)
        {
            case 0: LoadPosts(false); break;
            case 1: LoadServers(); break;
            case 2: LoadLfg(); break;
            case 3: case 4: ShowDiscord(); break;
            case 5: LoadNotices(false); break;
            case 6: LoadSiteFriends(); break;
            case 7: LoadCrews(); break;
            case 8: LoadEvents(); break;
        }
    }

    // ── account ──

    private void ShowAccount()
    {
        bool signedIn = Client.Token != null;
        _signIn.IsVisible = !signedIn;
        _signOut.IsVisible = _editProfile.IsVisible = signedIn;
        // The site may know the link from another PC; this PC still needs its own Discord sign-in (the saved refresh token).
        _linkDiscord.IsVisible = signedIn && MpMenu.Settings.DiscordPresence && DiscordToken.Load() == null;
        _signIn.IsEnabled = MpPlugin.SteamAvailable;
        _tabButtons[4].IsVisible = MpMenu.Settings.DiscordBeta;
        _tabButtons[5].IsVisible = _tabButtons[6].IsVisible = signedIn;
        _who.Text = signedIn ? CommunityClient.Clean(_profile?.Name, 64) is { Length: > 0 } n ? n : "Signed in" : "Not signed in";
        string[] badges = _profile?.Badges?.Where(b => b is "admin" or "supporter" or "tester" or "creator").Take(4).Select(b => char.ToUpperInvariant(b[0]) + b[1..]).ToArray() ?? [];
        _whoDetail.Text = !signedIn ? "Browsing read-only. Sign in with Steam to post, vote and recommend."
            : badges.Length > 0 ? string.Join(", ", badges) : _profile?.Discord?.Linked == true ? "Signed in through Steam, Discord linked" : "Signed in through Steam";
        _avatar.IsVisible = signedIn && _avatar.Source != null;
        if (signedIn && _avatar.Source == null && _profile != null && _avatarTried != _profile.Avatar) LoadAvatar(_avatarTried = _profile.Avatar);
    }

    private string _avatarTried;

    private async void SignIn()
    {
        if (!MpPlugin.SteamAvailable) { _status.Text = "Start the game through Steam to sign in."; return; }
        _status.Text = "Signing in with Steam...";
        _signIn.IsEnabled = false;
        try
        {
            var (ticket, handle) = await SteamWebTicket();
            if (ticket == null) { _status.Text = "Steam did not issue a sign-in ticket. Try again."; ShowAccount(); return; }
            Run(c => c.SignInAsync(ticket), r =>
            {
                SteamUser.CancelAuthTicket(handle);
                if (string.IsNullOrEmpty(r?.Token) || r.Token.Length > 512) { _status.Text = "se2.online sent an invalid sign-in."; ShowAccount(); return; }
                Client.Token = r.Token;
                _profile = r.Profile;
                CommunityToken.Save(r.Token, r.ExpiresAt);
                _status.Text = "Signed in.";
                ShowAccount();
            }, "Signing in...", () => SteamUser.CancelAuthTicket(handle));
        }
        catch (Exception ex) { GameLog.Instance.Warn("community sign-in: " + ex.Message); _status.Text = "Sign-in failed."; ShowAccount(); }
    }

    private static async Task<(string Ticket, HAuthTicket Handle)> SteamWebTicket()
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = HAuthTicket.Invalid;
        using var answered = Callback<GetTicketForWebApiResponse_t>.Create(r =>
        {
            if (r.m_hAuthTicket != handle) return;
            done.TrySetResult(r.m_eResult == EResult.k_EResultOK && r.m_cubTicket > 0 && r.m_cubTicket <= r.m_rgubTicket.Length ? Convert.ToHexString(r.m_rgubTicket, 0, r.m_cubTicket) : null);
        });
        handle = SteamUser.GetAuthTicketForWebApi("se2online");
        if (handle == HAuthTicket.Invalid) return (null, handle);
        var first = await Task.WhenAny(done.Task, Task.Delay(10_000));
        if (first != done.Task || done.Task.Result == null) { SteamUser.CancelAuthTicket(handle); return (null, handle); }
        return (done.Task.Result, handle);
    }

    private void SignOut()
    {
        Client.Token = null;
        _profile = null;
        _avatar.Source = null;
        CommunityToken.Delete();
        DiscordToken.Delete();
        _status.Text = "Signed out.";
        ShowAccount();
    }

    private void LinkDiscord()
    {
#if PULSAR
        HubNotice.ShowDiscord();
        return;
#endif
        _status.Text = "Linking Discord: approve it in Discord or the browser...";
        DiscordPresence.Link(text => Dispatcher.UIThread.Post(() =>
        {
            Run(c => c.MeAsync(), p => { _profile = p; ShowAccount(); _status.Text = text; });
        }));
    }

    private void LoadAvatar(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !(uri.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase))) return;
        Task.Run(async () =>
        {
            try
            {
                using var response = await AvatarHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 512 * 1024) return;
                byte[] bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length > 512 * 1024) return;
                Dispatcher.UIThread.Post(() =>
                {
                    try { _avatar.Source = Bitmap.DecodeToWidth(new MemoryStream(bytes), 48); _avatar.IsVisible = Client.Token != null; }
                    catch (Exception) { }
                });
            }
            catch (Exception) { }
        });
    }

    private static void OpenPage(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { MpMenu.Report("Could not open the browser: " + ex.Message); }
    }

    private bool NeedSignIn()
    {
        if (Client.Token != null) return false;
        _status.Text = "Sign in with Steam to do that.";
        return true;
    }

    /// <summary>Starts an API call on the UI thread, so every control value it reads is read there, waits for it in the
    /// background and hands the result back on the UI thread; failures land in the status line.</summary>
    private void Run<T>(Func<CommunityClient, Task<T>> call, Action<T> done, string busy = "Loading...", Action failed = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            GameLog.Instance.Warn("community: a request was started off the UI thread and moved onto it:\n" + new StackTrace(1, true));
            Dispatcher.UIThread.Post(() => Run(call, done, busy, failed));
            return;
        }
        _status.Text = busy;
        _busy.IsVisible = ++_pending > 0;
        var client = Client;
        Task<T> request = CommunityClient.Begin(client, call);
        Task.Run(async () =>
        {
            try
            {
                T result = await request.ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    Settle();
                    try { _status.Text = ""; done(result); }
                    catch (Exception ex) { GameLog.Instance.Warn("community: " + ex); _status.Text = "Could not show the answer from se2.online."; }
                });
            }
            catch (Exception ex)
            {
                if (ex is not CommunityException) GameLog.Instance.Warn("community: " + ex);
                Dispatcher.UIThread.Post(() =>
                {
                    Settle();
                    failed?.Invoke();
                    if (ex is CommunityException { Status: 401 } && client.Token != null) { SignOut(); _status.Text = "Your sign-in expired. Sign in again."; return; }
                    _status.Text = ex is CommunityException ? ex.Message : "Community request failed.";
                    ShowAccount();
                });
            }
        });
    }

    private void Settle() => _busy.IsVisible = --_pending > 0;

    private void Run(Func<CommunityClient, Task> call, Action done, string busy) => Run(async c => { await call(c).ConfigureAwait(false); return true; }, _ => done(), busy);

    // ── board ──

    private Control BuildBoard()
    {
        _sort.SelectedIndex = 0;
        _category.SelectedIndex = 0;
        _category.SelectionChanged += (_, _) => { if (_loaded[0]) LoadPosts(false); };
        _sort.SelectionChanged += (_, _) => { if (_loaded[0]) LoadPosts(false); };
        _posts.ItemTemplate = new FuncDataTemplate<CommunityPost>((p, _) => p == null ? null : Card(
            (p.Pinned ? "[Pinned] " : "") + (p.Locked ? "[Locked] " : "") + (p.Images?.Length > 0 ? "[Image] " : "") + CommunityClient.Clean(p.Title, 120),
            $"{CommunityClient.Clean(p.Category, 20)}  |  {AuthorName(p.Author)}  |  {CommunityClient.Age(p.Created, Now)}",
            $"{p.Score} score  |  {p.Replies} replies"));
        _posts.SelectionChanged += (_, _) => { if (_posts.SelectedItem is CommunityPost p) OpenPost(p.Id); };
        var toolbar = OnlineUi.Row(_category, _sort, OnlineUi.Button("Refresh", () => LoadPosts(false), "CommunityRefreshPosts"), OnlineUi.Button("New post", NewPost, "CommunityNewPost"));
        Control headers = null;
        _postDetail.Content = OnlineUi.EmptyState("No post selected", "Pick a post to read it and its replies.");
        return Split(toolbar, headers, _posts, _morePosts, _postDetail);
    }

    private void LoadPosts(bool more)
    {
        string category = _category.SelectedItem as string is { } c && c != AllChoice ? c : null;
        Run(cl => cl.PostsAsync(category, _sort.SelectedItem as string ?? "hot", more ? _nextPosts : null), page =>
        {
            var rows = page?.Posts?.Where(p => p != null).ToArray() ?? [];
            _postRows = more ? [.. _postRows, .. rows] : rows;
            if (_postRows.Length > 500) _postRows = _postRows[^500..];
            _nextPosts = page?.Next;
            _posts.ItemsSource = _postRows;
            _morePosts.IsVisible = !string.IsNullOrEmpty(_nextPosts);
            if (_postRows.Length == 0) _postDetail.Content = OnlineUi.EmptyState("No posts yet", Client.Token != null ? "Start the conversation with New post." : "Sign in with Steam to write the first one.");
        });
    }

    private void OpenPost(string id, ContentControl panel = null)
    {
        panel ??= _postDetail;
        Run(c => c.ThreadAsync(id), t => { if (t?.Post != null) panel.Content = Thread(t, panel); });
    }

    private Control Thread(CommunityThread t, ContentControl panel)
    {
        var p = t.Post;
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(Wrap(OnlineUi.Text(CommunityClient.Clean(p.Title, 120), "SubTitle", 26)));
        stack.Children.Add(Wrap(OnlineUi.Text($"{AuthorName(p.Author)} in {CommunityClient.Clean(p.Category, 20)}, {CommunityClient.Age(p.Created, Now)}{(p.Edited != null ? " (edited)" : "")}", "SubtleNotice", 19)));
        stack.Children.Add(OnlineUi.Value(CommunityClient.Clean(p.Text, 4000, true), 21));
        PostExtras(stack, p, panel);
        var score = OnlineUi.Text($"Score {p.Score}", size: 20);
        Button Vote(string label, int value) => OnlineUi.SmallButton(label, () =>
        {
            if (NeedSignIn()) return;
            int v = p.MyVote == value ? 0 : value;
            Run(c => c.VoteAsync(p.Id, v), r => { if (r == null) return; p.Score = r.Score; p.MyVote = r.MyVote; score.Text = $"Score {r.Score}" + (r.MyVote > 0 ? " (you voted up)" : r.MyVote < 0 ? " (you voted down)" : ""); }, "Voting...");
        });
        stack.Children.Add(OnlineUi.Row(score, Vote("Up", 1), Vote("Down", -1)));
        stack.Children.Add(OnlineUi.Heading($"REPLIES ({t.Replies?.Length ?? 0})"));
        foreach (var r in (t.Replies ?? []).Where(r => r != null).Take(500))
        {
            stack.Children.Add(Wrap(OnlineUi.Text($"{AuthorName(r.Author)}, {CommunityClient.Age(r.Created, Now)}", "SubtleNotice", 18)));
            stack.Children.Add(OnlineUi.Value(CommunityClient.Clean(r.Text, 2000, true), 20));
            stack.Children.Add(ReplyActions(r, p, panel));
        }
        if (p.Locked) { stack.Children.Add(OnlineUi.Text("This post is locked.", "SubtleNotice", 19)); return OnlineUi.Scroll(stack); }
        var reply = new TextBox { Watermark = "Write a reply", MaxLength = 2000, FontSize = 22, MinHeight = 90, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        stack.Children.Add(reply);
        stack.Children.Add(OnlineUi.Button("Reply", () =>
        {
            string text = reply.Text?.Trim() ?? "";
            if (NeedSignIn() || text.Length == 0) return;
            Run(c => c.ReplyAsync(p.Id, text), _ => OpenPost(p.Id, panel), "Sending reply...");
        }, "CommunityReply"));
        return OnlineUi.Scroll(stack);
    }

    private void NewPost()
    {
        if (NeedSignIn()) return;
        var category = Combo(CommunityClient.Categories.Where(c => c != "news" || _profile?.Admin == true).ToArray());
        category.SelectedIndex = 0;
        var title = OnlineUi.Input("Title (3-120 characters)", 120);
        var text = new TextBox { Watermark = "Your post (plain text)", MaxLength = 4000, FontSize = 22, MinHeight = 220, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var post = OnlineUi.Button("Post", () =>
        {
            string t = title.Text?.Trim() ?? "", body = text.Text?.Trim() ?? "";
            if (t.Length < 3 || body.Length == 0) { _status.Text = "A post needs a title of 3 or more characters and some text."; return; }
            Run(c => c.CreatePostAsync(category.SelectedItem as string ?? "general", t, body), p => { LoadPosts(false); if (p != null) OpenPost(p.Id); }, "Posting...");
        }, "CommunityPost");
        _postDetail.Content = OnlineUi.Scroll(OnlineUi.Stack(OnlineUi.Text("New post", "SubTitle", 26), category, title, text, post));
    }

    // ── recommended servers ──

    private Control BuildServers()
    {
        _servers.ItemTemplate = new FuncDataTemplate<CommunityServer>((s, _) => s == null ? null : Card(CommunityClient.Clean(s.Name, 100),
            (s.Online ? $"Online  |  {s.Players}/{s.MaxPlayers} players" : "Offline") + (s.Mine ? "  |  You recommend it" : ""),
            s.Recommendations == 1 ? "1 recommendation" : $"{s.Recommendations} recommendations"));
        _servers.SelectionChanged += (_, _) => { if (_servers.SelectedItem is CommunityServer s) _serverDetail.Content = ServerDetail(s); };
        var toolbar = OnlineUi.Row(OnlineUi.Button("Refresh", LoadServers, "CommunityRefreshServers"), _recommendHere);
        Control headers = null;
        _serverDetail.Content = OnlineUi.EmptyState("No server selected", "Servers players recommend, most recommended first.");
        return Split(toolbar, headers, _servers, null, _serverDetail);
    }

    private void LoadServers()
    {
        _recommendHere.IsEnabled = LastServer() != null;
        Run(c => c.RecommendedAsync(), rows =>
        {
            _servers.ItemsSource = rows.Where(s => s != null).Take(200).ToArray();
            if (rows.Length == 0) _serverDetail.Content = OnlineUi.EmptyState("No recommendations yet", "Join a server you like and recommend it here.");
        });
    }

    private Control ServerDetail(CommunityServer s, CommunityServerPage page = null)
    {
        string address = CommunityClient.Clean(s.Address, 300);
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(Wrap(OnlineUi.Text(CommunityClient.Clean(s.Name, 100), "SubTitle", 26)));
        stack.Children.Add(OnlineUi.Facts(("Address", OnlineUi.Value(address)), ("Status", OnlineUi.Value(s.Online ? $"Online, {s.Players}/{s.MaxPlayers} players" : "Offline")),
            ("Recommended by", OnlineUi.Value(s.Recommendations + (s.Recommendations == 1 ? " player" : " players")))));
        stack.Children.Add(OnlineUi.Heading("NOTES"));
        foreach (var n in (s.Notes ?? []).Where(n => n != null).Take(100))
            stack.Children.Add(OnlineUi.Value($"{AuthorName(n.Author)}: {CommunityClient.Clean(n.Text, 280)}", 20));
        var join = OnlineUi.Button("Join", () => MpMenu.JoinAddress(address), "CommunityJoinServer");
        join.IsEnabled = address.Length > 0;
        var note = OnlineUi.Input("Optional note (280 characters)", 280);
        var recommend = OnlineUi.Button(s.Mine ? "Remove my recommendation" : "Recommend", () =>
        {
            if (NeedSignIn()) return;
            if (s.Mine) Run(c => c.UnrecommendAsync(s.Key), LoadServers, "Removing...");
            else Run(c => c.RecommendAsync(s.Key, s.Name, s.Address, note.Text?.Trim()), LoadServers, "Recommending...");
        }, "CommunityRecommend");
        if (!s.Mine) stack.Children.Add(note);
        ServerExtras(stack, s, page);
        return OnlineUi.DetailPanel(stack, join, recommend);
    }

    internal static DirectoryListing CurrentListing()
    {
        var current = MpPlugin.Controller?.Current;
        return current?.JoinIp == null ? null : MpMenu.Servers.FirstOrDefault(l => l.Kind == "dedicated" && MpMenu.SameEndpoint(current.JoinIp, l.Address));
    }

    private void RecommendHere()
    {
        if (NeedSignIn()) return;
        var listing = LastServer();
        if (listing == null) { _status.Text = "Join a listed dedicated server first."; return; }
        var note = OnlineUi.Input("Optional note (280 characters)", 280);
        var send = OnlineUi.Button("Recommend", () => Run(c => c.RecommendAsync(listing.FavoriteKey, listing.Name, listing.Address, note.Text?.Trim()), LoadServers, "Recommending..."), "CommunityRecommendCurrent");
        _serverDetail.Content = OnlineUi.DetailPanel(OnlineUi.Stack(Wrap(OnlineUi.Text(CommunityClient.Clean(listing.Name, 100), "SubTitle", 26)), OnlineUi.Value(listing.Address), note), send);
    }

    // ── find players ──

    private Control BuildLfg()
    {
        _region.SelectedIndex = _playstyle.SelectedIndex = 0;
        _region.SelectionChanged += (_, _) => { if (_loaded[2]) LoadLfg(); };
        _playstyle.SelectionChanged += (_, _) => { if (_loaded[2]) LoadLfg(); };
        _lfg.ItemTemplate = new FuncDataTemplate<CommunityLfg>((e, _) => e == null ? null : Card(AuthorName(e.Author), CommunityClient.Clean(e.Message, 280),
            string.Join("  |  ", new[] { CommunityClient.Clean(e.Region, 4), CommunityClient.Clean(e.Server?.Name, 40) }.Where(t => t.Length > 0))));
        _lfg.SelectionChanged += (_, _) => { if (_lfg.SelectedItem is CommunityLfg e) _lfgDetail.Content = LfgDetail(e); };
        var toolbar = OnlineUi.Row(_region, _playstyle, OnlineUi.Button("Refresh", LoadLfg, "CommunityRefreshLfg"), OnlineUi.Button("My entry", MyEntry, "CommunityMyEntry"));
        Control headers = null;
        _lfgDetail.Content = OnlineUi.EmptyState("No player selected", "Players looking for a group. Add yours with My entry.");
        return Split(toolbar, headers, _lfg, null, _lfgDetail);
    }

    private void LoadLfg()
    {
        string region = _region.SelectedItem as string is { } r && r != AllChoice ? r : null;
        string style = _playstyle.SelectedItem as string is { } p && p != AllChoice ? p : null;
        Run(c => c.LfgAsync(region, style), rows =>
        {
            _lfg.ItemsSource = rows.Where(e => e != null).Take(500).ToArray();
            if (rows.Length == 0) _lfgDetail.Content = OnlineUi.EmptyState("Nobody listed", "Nobody matches these filters right now.");
        });
    }

    private Control LfgDetail(CommunityLfg e)
    {
        string address = CommunityClient.Clean(e.Server?.Address, 300);
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(Wrap(OnlineUi.Text(AuthorName(e.Author), "SubTitle", 26)));
        stack.Children.Add(OnlineUi.Value(CommunityClient.Clean(e.Message, 280)));
        stack.Children.Add(OnlineUi.Facts(("Region", OnlineUi.Value(CommunityClient.Clean(e.Region, 4))),
            ("Playstyles", OnlineUi.Value(CommunityClient.Clean(string.Join(", ", e.Playstyles ?? []), 100))),
            ("Server", e.Server == null ? null : OnlineUi.Value(CommunityClient.Clean(e.Server.Name, 100) + (address.Length > 0 ? " (" + address + ")" : ""))),
            ("Listed until", OnlineUi.Value(DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(e.Expires, 0, 253402300799999)).ToLocalTime().ToString("t")))));
        var join = OnlineUi.Button("Join their server", () => MpMenu.JoinAddress(address), "CommunityJoinLfg");
        join.IsVisible = address.Length > 0;
        return OnlineUi.DetailPanel(stack, join);
    }

    private void MyEntry()
    {
        if (NeedSignIn()) return;
        var message = OnlineUi.Input("What are you looking for? (280 characters)", 280);
        var region = Combo(CommunityClient.Regions);
        region.SelectedIndex = Math.Max(0, Array.IndexOf(CommunityClient.Regions, _profile?.Region));
        var styles = CommunityClient.Playstyles.Select(s => (Key: s, Box: OnlineUi.Check(s))).ToArray();
        foreach (var (key, box) in styles) box.IsChecked = _profile?.Playstyles?.Contains(key) == true;
        var listing = CurrentListing();
        var withServer = OnlineUi.Check(listing == null ? "Not on a listed server" : "Include my server: " + CommunityClient.Clean(listing.Name, 60));
        withServer.IsEnabled = listing != null;
        var (hours, hoursRow) = OnlineUi.Slider(1, 12, 1, v => v + " h");
        hours.Value = 3;
        var post = OnlineUi.Button("Post my entry", () =>
        {
            string text = message.Text?.Trim() ?? "";
            var server = withServer.IsChecked == true && listing != null ? new CommunityLfgServer { Name = listing.Name, Address = listing.Address } : null;
            Run(c => c.PutLfgAsync(text, region.SelectedItem as string, styles.Where(s => s.Box.IsChecked == true).Select(s => s.Key).ToArray(), server, (int)Math.Round(hours.Value)),
                _ => { _status.Text = "Your entry is listed."; LoadLfg(); }, "Posting...");
        }, "CommunityPutLfg");
        var clear = OnlineUi.Button("Clear my entry", () => Run(c => c.DeleteLfgAsync(), LoadLfg, "Clearing..."), "CommunityClearLfg");
        _lfgDetail.Content = OnlineUi.DetailPanel(OnlineUi.Stack(OnlineUi.Text("My entry", "SubTitle", 26), message, region,
            OnlineUi.Row(styles.Select(s => (Control)s.Box).ToArray()), withServer, OnlineUi.Field("Listed for", hoursRow, inputWidth: 340)), post, clear);
    }

    // ── shared ──

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string AuthorName(CommunityRef author)
    {
        string name = CommunityClient.Clean(author?.Name, 64);
        if (name.Length == 0) name = "Unknown";
        var badges = author?.Badges?.Where(b => b is "admin" or "supporter" or "tester" or "creator").Take(4).ToArray() ?? [];
        return badges.Length == 0 ? name : name + " [" + string.Join(", ", badges) + "]";
    }

    private static TextBlock Wrap(TextBlock text)
    {
        text.HorizontalAlignment = HorizontalAlignment.Left;
        text.TextAlignment = Avalonia.Media.TextAlignment.Left;
        return text;
    }

    private static ComboBox Combo(string[] items) => new()
    {
        MinHeight = 48, MinWidth = 200, FontSize = 22, ItemsSource = items,
        ItemTemplate = new FuncDataTemplate<string>((t, _) => t == null ? null : OnlineUi.Text(t, size: 22, inheritForeground: true)),
    };

    private static Control Split(Control toolbar, Control headers, ListBox list, Control below, ContentControl detail)
    {
        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        left.Children.Add(toolbar);
        if (headers != null) { Grid.SetRow(headers, 1); left.Children.Add(headers); }
        Grid.SetRow(list, 2); left.Children.Add(list);
        if (below != null) { below.IsVisible = false; Grid.SetRow(below, 3); left.Children.Add(below); }
        return OnlineUi.Columns(OnlineUi.Panel(left), OnlineUi.Panel(detail, OnlineUi.DetailPadding), "*,24,560");
    }

    /// <summary>One list entry: a bright title, a quieter detail line under it and a short tag on the right.</summary>
    private static Control Card(string title, string meta, string side = null, bool dim = false)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), MinHeight = 72, Margin = new Thickness(12, 8) };
        grid.Children.Add(Line(title, dim ? null : "Bright", 22));
        if (!string.IsNullOrEmpty(meta)) { var sub = Line(meta, "SubtleNotice", 18); Grid.SetRow(sub, 1); grid.Children.Add(sub); }
        if (!string.IsNullOrEmpty(side)) { var tag = Line(side, "SubTitle", 18); tag.Margin = new Thickness(16, 0, 4, 0); Grid.SetColumn(tag, 1); Grid.SetRowSpan(tag, 2); grid.Children.Add(tag); }
        return grid;

        static TextBlock Line(string text, string style, double size)
        {
            var line = OnlineUi.Text(text, style, size, true);
            line.TextWrapping = TextWrapping.NoWrap;
            line.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(line, text);
            return line;
        }
    }
}

/// <summary>The se2.online community token, encrypted for the Windows user (DPAPI) in the plugin data folder. Sign-out deletes it.</summary>
internal static class CommunityToken
{
    private static string FilePath => PluginPaths.AccountData("Y51_SE2Online.community.bin");

    public static string Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            byte[] plain = Dpapi(File.ReadAllBytes(FilePath), false);
            string[] parts = plain == null ? [] : Encoding.UTF8.GetString(plain).Split('\n');
            if (parts.Length != 2 || !long.TryParse(parts[0], out long expires) || parts[1].Length == 0) return null;
            if (expires > 0 && expires < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { Delete(); return null; }
            return parts[1];
        }
        catch (Exception ex) { GameLog.Instance.Warn("community: sign-in not loaded: " + ex.Message); return null; }
    }

    public static void Save(string token, long expiresAt)
    {
        try
        {
            byte[] secret = Dpapi(Encoding.UTF8.GetBytes(expiresAt + "\n" + token), true);
            if (secret != null) File.WriteAllBytes(FilePath, secret);
        }
        catch (Exception ex) { GameLog.Instance.Warn("community: sign-in not saved: " + ex.Message); }
    }

    public static void Delete()
    {
        try { File.Delete(FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GameLog.Instance.Warn("community: sign-in file not deleted: " + ex.Message); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>DPAPI for the current user; null when it fails, so the token then lives for this session only.</summary>
    internal static byte[] Dpapi(byte[] data, bool protect)
    {
        const int UiForbidden = 1;
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = pin.AddrOfPinnedObject() };
            Blob output;
            bool ok = protect
                ? CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) return null;
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally { pin.Free(); }
    }
}
