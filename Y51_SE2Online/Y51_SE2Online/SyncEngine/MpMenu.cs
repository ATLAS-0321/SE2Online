using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using HarmonyLib;
using Keen.Game2.Client.UI.Library;
using Keen.Game2.Client.UI.Library.Dialogs.TwoOptionsDialog;
using Keen.Game2.Client.UI.Menu;
using Keen.Game2.Client.UI.Menu.MainMenu;
using Keen.Game2.Client.UI.Menu.InGameMenu;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Utils;
using Keen.VRage.UI.Screens;
using Keen.VRage.UI.Shared.Helpers;
using Steamworks;
using Y51_SE2Online.Core;
using Y51_SE2Online.Net;
using Y51_SE2Online.NetHost;
using Y51_SE2Online.Steam;

namespace Y51_SE2Online.SyncEngine;

internal static class MpMenu
{
    private static readonly ConcurrentQueue<Action> Commands = new();
    private static readonly string SettingsPath = PluginPaths.Data("Y51_SE2Online.settings.json");
    private static IObservableDisposable _screen;
    private static long _nextDirectory;
    private static readonly string FavoritesPath = PluginPaths.Data("Y51_SE2Online.favorites.json");
    private static readonly HashSet<string> Favorites = LoadFavorites();
    private static readonly string BrowserFiltersPath = PluginPaths.Data("Y51_SE2Online.browser.json");
    public static readonly BrowserFilterFile Filters = BrowserFilterFile.Load(BrowserFiltersPath);
    public static DirectoryListing[] Servers { get; private set; } = Array.Empty<DirectoryListing>();
    public static DirectoryListing[] Sessions { get; private set; } = Array.Empty<DirectoryListing>();
    public static bool DirectoryBusy { get; private set; }
    public static string DirectoryError { get; private set; } = "";
    public static string GameVersion => MpPlugin.CurrentGameVersion;
    private static SharedUIComponent _shared;
    private static MainMenuScreenViewModel _mainMenu;
    private static FriendFinder _finder;
    private static long _nextScan;
    private static ServerPinger _pinger;
    private static long _nextPing;
    private static bool _chatDown, _playersDown, _adminDown;
    private static long _nextSharedFind;
    private static IObservableDisposable _adminScreen, _communityScreen;
    private static Button _communityButton;
    public static OnlineSettings Settings { get; private set; } = LoadSettings();
    public static string Message { get; private set; } = "";
    public static FriendHost[] Hosts { get; private set; } = Array.Empty<FriendHost>();
    public static FriendHost[] Friends { get; private set; } = Array.Empty<FriendHost>();
    public static bool HasWorld => MpPlugin.App?.Client() != null || MpPlugin.App?.Server() != null;
    public static bool Busy => MpPlugin.Controller?.Busy == true;

    public static void Install(Harmony harmony)
    {
        SocialUi.Install(harmony);
        CommunityPage.NoticesChanged += ShowCommunityCount;
        AdminAccess.Install(harmony);
        harmony.Patch(AccessTools.Method(typeof(GameMenu), "UpdateButtons"), postfix: new HarmonyMethod(typeof(MpMenu), nameof(MenuButtonsPostfix)));
        var returnToMenu = AccessTools.GetDeclaredMethods(typeof(InGameMenuScreenViewModel))
            .Single(m => m.Name.Contains("g__RequestReturnToMainMenu|", StringComparison.Ordinal));
        harmony.Patch(returnToMenu, prefix: new HarmonyMethod(typeof(MpMenu), nameof(WorldExitPrefix)));
        harmony.Patch(AccessTools.Method(typeof(Keen.Game2.GameAppComponent), "ExitGame"), prefix: new HarmonyMethod(typeof(MpMenu), nameof(ApplicationExitPrefix)));
        foreach (string hostOnly in new[] { nameof(InGameMenuScreenViewModel.Save), nameof(InGameMenuScreenViewModel.SaveAs), nameof(InGameMenuScreenViewModel.Publish), nameof(InGameMenuScreenViewModel.Load) })
            harmony.Patch(AccessTools.Method(typeof(InGameMenuScreenViewModel), hostOnly), prefix: new HarmonyMethod(typeof(MpMenu), nameof(HostOnlyPrefix)));
    }

    /// <summary>Playing in someone else's world: a dedicated server or another player's session.</summary>
    public static bool Joined => MpPlugin.Controller?.Current?.Join == true && HasWorld;
    private static bool HostOnlyPrefix() => !Joined;

    private static void WorldExitPrefix()
    {
        ClientWorld.PlayerLeft();
        MpPlugin.Controller?.WorldExiting(MpClock.NowMs());
    }
    private static void ApplicationExitPrefix()
    {
        NetSession.Current?.Stop("game exiting");
        WorldExitPrefix();
    }

    public static void MenuButtonsPostfix(GameMenu __instance, StackPanel ____buttonsPanel)
    {
        try { MenuButtons(__instance, ____buttonsPanel); }
        catch (Exception ex) { GameLog.Instance.WarnOnce("menu-buttons", "menu: SE2 Online's menu buttons failed (" + ex + ")"); }
    }

    private static void MenuButtons(GameMenu __instance, StackPanel ____buttonsPanel)
    {
        if (____buttonsPanel == null) return;
        if (__instance.DataContext is MainMenuScreenViewModel main) _mainMenu = main;
        if (__instance.DataContext is not MainMenuScreenViewModel && __instance.DataContext is not InGameMenuScreenViewModel) return;
        if (__instance.DataContext is InGameMenuScreenViewModel && Joined)
        {
            // The world belongs to the host. GameMenu names its buttons after their text ids; HostOnlyPrefix blocks the actions too.
            foreach (var hostOnly in ____buttonsPanel.Children.OfType<Button>().Where(b => b.Name is "MenuSave" or "MenuSaveAs" or "MenuPublish" or "MenuLoad"))
                hostOnly.IsEnabled = false;
        }
        var button = ____buttonsPanel.Children.OfType<Button>().FirstOrDefault(b => b.Name == "MenuMultiplayer");
        if (button == null)
        {
            button = __instance.CreateButton(OnlineUi.Raw("MenuMultiplayer"), (Action)Open);
            button.Name = "MenuMultiplayer";
            ____buttonsPanel.Children.Insert(1, button);
        }
        button.IsEnabled = true;
        button.Command = SimpleCommand.Create((Action)Open);
        // Community sits right under Multiplayer and above Workshop, as one of the game's own menu buttons.
        if (__instance.DataContext is MainMenuScreenViewModel && !____buttonsPanel.Children.OfType<Button>().Any(b => b.Name == "MenuCommunity"))
        {
            _communityButton = __instance.CreateButton(OnlineUi.Raw("Community"), (Action)OpenCommunity);
            _communityButton.Name = "MenuCommunity";
            ____buttonsPanel.Children.Insert(____buttonsPanel.Children.IndexOf(button) + 1, _communityButton);
            ShowCommunityCount();
        }
        if (__instance.DataContext is InGameMenuScreenViewModel && !____buttonsPanel.Children.OfType<Button>().Any(b => b.Name == "OnlinePlayers"))
        {
            var players = __instance.CreateButton(OnlineUi.Raw("Players"), (Action)OpenPlayers);
            players.Name = "OnlinePlayers";
            ____buttonsPanel.Children.Insert(2, players);
        }
        if (__instance.DataContext is InGameMenuScreenViewModel)
        {
            Add("OnlineFactions", "Factions", SocialUi.OpenFactions);
            Add("OnlineOwnership", "Grid ownership", SocialUi.OpenGrids);
        }
        if (____buttonsPanel.Parent is Grid parent)
        {
            int index = parent.Children.IndexOf(____buttonsPanel);
            parent.Children.RemoveAt(index);
            var fit = new Viewbox { Name = "OnlineMenuFit", Child = ____buttonsPanel, Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
            // SE2's template reserves 193 for the logo, 20 clearance and 40 below the buttons.
            fit.Bind(Layoutable.MaxHeightProperty, new Binding(nameof(GameMenu.Bounds)) { Source = __instance,
                Converter = new FuncValueConverter<Rect, double>(bounds => Math.Max(1, bounds.Height - 253)) });
            parent.Children.Insert(index, fit);
        }
        void Add(string name, string label, Action action)
        {
            if (____buttonsPanel.Children.OfType<Button>().Any(b => b.Name == name)) return;
            var extra = __instance.CreateButton(OnlineUi.Raw(label), action); extra.Name = name;
            ____buttonsPanel.Children.Insert(Math.Min(3, ____buttonsPanel.Children.Count), extra);
        }
    }

    public static void Queue(Action action) => Commands.Enqueue(action);
    public static void Open() => Queue(OpenNow);

    public static void OpenCommunity() => Queue(() =>
    {
        if (_communityScreen != null) return;
        var shared = JoinStatusUi.FindShared(MpPlugin.App);
        if (shared == null) return;
        _communityScreen = shared.CreateScreen<CommunityScreen>(new OnlineScreenViewModel(), showCursor: true, ScreenLayer.Top);
        _communityScreen.OnDisposed += _ => _communityScreen = null;
    });

    private static void ShowCommunityCount()
    {
        if (_communityButton != null) _communityButton.Content = CommunityPage.Unread > 0 ? $"Community ({CommunityPage.Unread})" : "Community";
    }
    /// <summary>The game's Players screen (terminal, Multiplayer > Players), which carries SE2 Online's players panel.</summary>
    public static void OpenPlayers() => Queue(() =>
    {
        if (MpPlugin.App?.ClientSession() is not { } session) { Message = "Join or load a world to see its players."; return; }
        var ui = session.ExternalServices?.TryGet<Keen.Game2.Client.UI.InGame.InGameUI>();
        var controller = session.SessionComponents.TryGet<Keen.Game2.Client.GameSystems.PlayerControl.ClientPlayersSessionComponent>()?.LocalPlayerController;
        if (ui == null || controller == null) { Message = "Press F3 for the players."; return; }
        ui.OpenTerminalScreen(new Keen.Game2.Simulation.StreamedUI.Terminal.InteractionInfo { InteractorEntity = controller.GetTopObservableEntity() },
            Keen.Game2.Client.UI.TerminalScreen.TerminalScreenId.From(Keen.Game2.Client.UI.TerminalScreen.MultiplayerScreenMode.Players));
    });
    public static void JoinAddress(string address) => Activate(Settings.JoinAddressOptions(address));

    public static void JoinCode(string code)
    {
        // A 4.2 join code is the game's own: the game's co-op join carries it and SE2 Online rides that connection.
        if (!Keen.VRage.Core.Services.GameSessions.SessionJoinCode.TryParse(code?.Trim(), out var parsed)) { Report("A join code is 8 letters and digits, like ABCD-1234."); return; }
        MpPlugin.RequestKeenJoin(new Keen.VRage.Core.Services.GameSessions.GameSessionJoinCode(parsed));
    }

    internal static bool SameEndpoint(System.Net.IPEndPoint current, string address)
    {
        try { return ServerEndpoint.Parse(address).Equals(current); }
        catch (FormatException) { return false; }
    }
    public static void JoinListing(DirectoryListing listing)
    {
        listing.Validate();
        if (!listing.MatchesBuild(MpPlugin.Version, GameVersion)) { Report(listing.PluginVersion != MpPlugin.Version ? VersionMismatch.Explain(listing.PluginVersion, MpPlugin.Version) : "This host runs SE2 " + listing.GameVersion + "; you have " + GameVersion + "."); return; }
        if (listing.Players >= listing.MaxPlayers) { Report("The session is full."); return; }
        if (listing.JoinCode() is { } code && Keen.VRage.Core.Services.GameSessions.SessionJoinCode.TryParse(code, out var parsed))
            MpPlugin.RequestKeenJoin(new Keen.VRage.Core.Services.GameSessions.GameSessionJoinCode(parsed));
        else if (listing.Kind == "dedicated")
        {
            if (string.IsNullOrWhiteSpace(listing.Address)) { Report("This dedicated server has not published its IP address and port."); return; }
            JoinAddress(listing.Address);
        }
        else if (ulong.TryParse(listing.SteamId, out ulong id) && id != 0) Activate(Settings.JoinOptions(id, false, listing.VirtualPort));
        else JoinAddress(listing.Address);
    }
    /// <summary>A match on any key adds the listing's current keys, so the favorite follows the server across restarts.</summary>
    public static bool IsFavorite(DirectoryListing listing)
    {
        var keys = listing.FavoriteKeys;
        lock (Favorites)
        {
            if (!keys.Any(Favorites.Contains)) return false;
            // A name alone can be copied by any listing, so only an address or Steam id match may save new keys.
            if (keys.Any(k => !k.StartsWith("dedicated:name:", StringComparison.Ordinal) && Favorites.Contains(k)) && keys.Count(Favorites.Add) > 0)
                try { SaveFavorites(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GameLog.Instance.Warn("server browser: favorites not saved: " + ex.Message); }
            return true;
        }
    }
    public static void ToggleFavorite(DirectoryListing listing)
    {
        listing.Validate();
        lock (Favorites)
        {
            var keys = listing.FavoriteKeys;
            if (keys.Count(Favorites.Remove) == 0) Favorites.UnionWith(keys);
            SaveFavorites();
        }
    }

    private static void SaveFavorites()
    {
        var tmp = FavoritesPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Favorites));
        File.Move(tmp, FavoritesPath, true);
    }
    public static void SaveBrowserFilters()
    {
        try { Filters.Save(BrowserFiltersPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GameLog.Instance.Warn("server browser: filters not saved: " + ex.Message); }
    }
    private static HashSet<string> LoadFavorites()
    {
        try { return File.Exists(FavoritesPath) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(FavoritesPath)) ?? new() : new(); }
        catch { return new(); }
    }
    public static void RefreshDirectory() => Queue(() =>
    {
        if (DirectoryBusy) return;
        DirectoryBusy = true;
        _nextDirectory = MpClock.NowMs() + 30000;
        string servers = Settings.ServersDirectory, sessions = Settings.SessionsDirectory;
        _ = Task.Run(async () =>
        {
            var errors = new List<string>();
            using var serverClient = new DirectoryClient(servers);
            using var sessionClient = new DirectoryClient(sessions);
            Task<DirectoryListing[]> Fetch(DirectoryClient client, string kind) => client.BrowseAsync(kind);
            var serverFetch = Fetch(serverClient, "dedicated");
            var sessionFetch = Fetch(sessionClient, "session");
            DirectoryListing[] serverRows = null, sessionRows = null;
            try { serverRows = await serverFetch.ConfigureAwait(false); } catch { errors.Add("Servers directory unavailable."); }
            try { sessionRows = await sessionFetch.ConfigureAwait(false); } catch { errors.Add("Sessions directory unavailable."); }
            Queue(() =>
            {
                if (serverRows != null) Servers = serverRows;
                if (sessionRows != null) Sessions = sessionRows;
                DirectoryError = string.Join(" ", errors);
                DirectoryBusy = false;
            });
        });
    });

    private static void OpenNow()
    {
        if (_screen != null) return;
        _shared = JoinStatusUi.FindShared(MpPlugin.App);
        if (_shared == null) { Message = "The game's menu is still loading."; return; }
        _screen = _shared.CreateScreen<OnlineScreen>(new OnlineScreenViewModel(), showCursor: true, ScreenLayer.Top);
        _screen.OnDisposed += _ => { _screen = null; _pinger?.Dispose(); _pinger = null; };
        _nextScan = 0;
        if (MpPlugin.SteamAvailable) SteamPing.Start();
        RefreshDirectory();
    }

    public static void Tick(Keen.Game2.GameAppComponent app)
    {
        KeyboardTextInput.Tick();
        // The bearer-token poll marks the player online on se2.online, so it only runs while the main menu is up.
        if (_communityButton != null && !HasWorld) CommunityPage.PollNotices();
        while (Commands.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception ex) { Message = ex.Message; GameLog.Instance.Error("multiplayer UI: " + ex); }
        }
        Hotkeys(app);
        BlockSizeFilter.Sync(Joined);
        RespawnScreen.Tick();
        TradeUi.Tick();
        MotdUi.Tick();
        PlayerInteraction.Tick();
        PassengerSeats.Tick();
        AudioWatchdog.Tick();
        FactionPopups.Tick();
        JoinPresence.Tick(Joined && ClientWorld.Progress.Stage == Sync.JoinStage.Playing);
        if (Joined && ClientWorld.Progress.Stage == Sync.JoinStage.Playing) TrackJoinedServer();
        if (MpPlugin.SteamAvailable && _finder == null) { _finder = new FriendFinder(GameLog.Instance); _finder.Start(); }
        if (_finder != null)
        {
            if (_finder.TakePresenceChanged()) _nextScan = 0;
            while (_finder.TryTakeJoinRequest(out _, out var connect))
            {
                // A join from Steam while on another server switches servers (Activate asks before leaving); the same server is a no-op.
                var current = MpPlugin.Controller?.Current;
                if (Busy) continue;
                if (ConnectString.TryParse(connect, out var id, out var port))
                {
                    if (current?.Join == true && current.JoinSteamId == id) continue;
                    Activate(Settings.JoinOptions(id, false, port ?? MpOptions.DefaultVirtualPort));
                }
                else if (ConnectString.TryParseAddress(connect, out var address))
                {
                    if (current?.Join == true && current.JoinIp != null && SameEndpoint(current.JoinIp, address)) continue;
                    JoinAddress(address);
                }
            }
        }
        long now = MpClock.NowMs();
        if (_screen != null && now >= _nextDirectory && !DirectoryBusy) RefreshDirectory();
        if (_screen != null && now >= _nextPing)
        {
            _nextPing = now + 3000;
            try
            {
                _pinger ??= new ServerPinger();
                _pinger.Ping(Servers.Where(e => e.Kind == "dedicated" && !string.IsNullOrEmpty(e.Address)).Select(e => e.Address).Distinct().Take(256));
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException) { GameLog.Instance.WarnOnce("server-ping", "server browser: live ping is off: " + ex.Message); _nextPing = long.MaxValue; }
        }
        if ((_screen == null && PlayersPanel.OpenCount == 0) || now < _nextScan) return;
        _nextScan = now + 3000;
        try
        {
            if (!MpPlugin.SteamAvailable) { Message = "Start the game through Steam to use online multiplayer."; return; }
            if (_finder == null) { _finder = new FriendFinder(GameLog.Instance); _finder.Start(); }
            Hosts = _finder.Scan(now, out _, out _).Where(f => f.Hosting).OrderBy(f => f.Name).ToArray();
            var friends = new List<FriendHost>();
            for (int i = 0, count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate); i < count; i++)
            {
                var id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                if (SteamFriends.GetFriendPersonaState(id) == EPersonaState.k_EPersonaStateOffline) continue;
                friends.Add(new FriendHost(id.m_SteamID, SteamFriends.GetFriendPersonaName(id), null));
            }
            Friends = friends.OrderBy(f => f.Name).ToArray();
        }
        catch (Exception ex) { Message = "Could not refresh Steam friends: " + ex.Message; }
    }

    private static SharedUIComponent Shared(Keen.Game2.GameAppComponent app)
    {
        if (_shared == null && MpClock.NowMs() >= _nextSharedFind) { _nextSharedFind = MpClock.NowMs() + 2000; _shared = JoinStatusUi.FindShared(app); }
        return _shared;
    }

    private static bool Pressed(string binding, ref bool down)
    {
        bool now = KeyBinding.TryParse(binding, out var key) && key.IsDown(GameKeys.IsDown) && GameKeys.OwnWindowInFront();
        bool edge = now && !down;
        down = now;
        return edge;
    }

    private static void Hotkeys(Keen.Game2.GameAppComponent app)
    {
        var shared = Shared(app);
        KeyHook.Want(AdminAccess.InSession || KeyBindButton.Listening);
        KeyHook.Claim(Settings);
        bool chat = Pressed(Settings.ChatKey, ref _chatDown), players = Pressed(Settings.PlayersKey, ref _playersDown), admin = Pressed(Settings.AdminKey, ref _adminDown), broadcast = Pressed(Settings.BroadcastKey, ref _broadcastDown);
        bool inWorld = app.Client() != null && !app.IsTransitioning() && shared != null;
        ChatUi.TickHud(shared, inWorld && AdminAccess.InSession);
        ServerStatHud.Tick(app, inWorld && AdminAccess.InSession);
        AdminAccess.Tick(shared);
        BrokenMods.Tick(app, shared);
        UpdatePrompt.Tick(shared, _mainMenu != null && app.Client() == null && app.Server() == null && !app.IsTransitioning());
        VoiceChat.Tick(inWorld && AdminAccess.InSession, inWorld && shared.TryGetTopScreenNeedingInput() == null);
        BuildGhosts.Tick(inWorld && AdminAccess.InSession);
        if (!inWorld) return;
        bool free = shared.TryGetTopScreenNeedingInput() == null;
        FightLock.Tick();
        if (AdminAccess.InSession) HackUi.Tick(app, shared, free);
        EmoteMenu.Tick(AdminAccess.InSession && !ChatUi.InputOpen && (free || EmoteMenu.IsOpen));
        if (chat && free && AdminAccess.InSession && !ChatUi.InputOpen) ChatUi.OpenInput(shared);
        if (AdminAccess.InSession) SuitBroadcast(app, broadcast && free && !ChatUi.InputOpen);
        // F3 opens the game's own Players screen, which carries SE2 Online's (KeenPlayersPanel); another bound key opens it too.
        if (players && free && !string.Equals(Settings.PlayersKey, "F3", StringComparison.OrdinalIgnoreCase)) OpenPlayers();
        if (admin)
        {
            if (_adminScreen != null) _adminScreen.Dispose();
            else ShowAdmin(shared, free, "key " + Settings.AdminKey);
        }
    }

    /// <summary>The admin panel without the hotkey: overlays (NVIDIA's instant replay is Alt+F10) can swallow it.</summary>
    public static void OpenAdmin(string via) => Queue(() =>
    {
        var shared = JoinStatusUi.FindShared(MpPlugin.App);
        if (shared != null && _adminScreen == null) ShowAdmin(shared, true, via);
    });

    private static void ShowAdmin(SharedUIComponent shared, bool free, string via)
    {
        var role = AdminAccess.LocalRole;
        var state = AdminAccess.State;
        string refusal = Sync.AdminPanel.Refusal(AdminAccess.InSession, state, AdminAccess.ServerName);
        GameLog.Instance.Info($"admin panel ({via}): role {role}, group {state.Group}{(AdminAccess.InSession ? "" : ", no session")}: "
            + (!free ? "not opened, another screen has the input (" + shared.TryGetTopScreenNeedingInput()?.GetType().Name + ")" : refusal != null ? "refused" : "opened"));
        if (!free) return;
        if (refusal != null) { AdminAccess.Notice(shared, "Admin panel", refusal); return; }
        _adminScreen = shared.CreateScreen<AdminScreen>(new AdminScreenViewModel(), showCursor: true, ScreenLayer.Top);
        _adminScreen.OnDisposed += _ => _adminScreen = null;
    }

    private static bool _broadcastDown;
    private static long _nextBroadcastSend;

    /// <summary>Toggles the suit broadcast and keeps the host told: the state is resent every few seconds, so a
    /// rejoin, a host restart or a rate-limited request all settle without extra bookkeeping.</summary>
    private static void SuitBroadcast(Keen.Game2.GameAppComponent app, bool toggle)
    {
        long now = MpClock.NowMs();
        if (toggle)
        {
            var settings = Settings;
            settings.SuitBroadcast = !settings.SuitBroadcast;
            try { File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true })); }
            catch (IOException ex) { GameLog.Instance.Warn("suit broadcast: saving the setting failed: " + ex.Message); }
            try
            {
                app.ClientSession()?.SessionComponents.TryGet<Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent>()?.ShowNotification(
                    Keen.Game2.Client.UI.HUD.Notifications.HudNotification.CreateTextNotification(default, OnlineUi.Raw(settings.SuitBroadcast ? "Broadcast on: name visible" : "Broadcast off: name hidden")));
            }
            catch (Exception ex) { GameLog.Instance.WarnOnce("suit-broadcast-toast", "suit broadcast: the HUD notice failed: " + ex.Message); }
            _nextBroadcastSend = 0;
        }
        if (now < _nextBroadcastSend) return;
        _nextBroadcastSend = now + 5000;
        SocialUi.Send(new Sync.SocialRequest(Sync.SocialAction.Broadcast, Offset: Settings.SuitBroadcast ? 1 : 0));
    }

    public static void Report(string message) => Queue(() => Message = message);

    /// <summary>An SE2 dialog with one OK button, shown on the game thread from any thread.</summary>
    public static void Notice(string title, string text) => Queue(() =>
    {
        var shared = JoinStatusUi.FindShared(MpPlugin.App);
        if (shared != null) AdminAccess.Notice(shared, title, text);
    });

    /// <summary>
    /// Round trip to a listed server for the browser: measured for dedicated servers that answer Steam's server query,
    /// otherwise Steam's estimate from the host's published ping location (shown with ~). "" when neither is known.
    /// </summary>
    public static string Ping(DirectoryListing e)
    {
        int ms = e.Kind == "dedicated" ? _pinger?.Get(e.Address) ?? -1 : -1;
        if (ms >= 0) return ms + " ms";
        return Estimate(e.PingLocation);
    }

    public static string Ping(FriendHost friend) => Estimate(friend.PingLocation);

    /// <summary>Milliseconds for sorting; unknown pings sort last.</summary>
    public static int PingSort(DirectoryListing e)
    {
        int ms = e.Kind == "dedicated" ? _pinger?.Get(e.Address) ?? -1 : -1;
        if (ms < 0 && MpPlugin.SteamAvailable) ms = SteamPing.Estimate(e.PingLocation, MpClock.NowMs());
        return ms < 0 ? int.MaxValue : ms;
    }

    private static string Estimate(string location)
    {
        int ms = MpPlugin.SteamAvailable ? SteamPing.Estimate(location, MpClock.NowMs()) : -1;
        return ms >= 0 ? "~" + ms + " ms" : "";
    }

    public static void RefreshFriends() => Queue(() => _nextScan = 0);

    /// <summary>A world's Multiplayer Enabled/Disabled button (on by default): every world loaded is opened to players and
    /// listed with the host settings. Disabled, a world still runs SE2 Online for the game's invites, unlisted.</summary>
    public static volatile bool HostingWanted = true;

    // SE2 4.2 hosts every world a player loads (a hidden Steam session) on its own co-op netcode; SE2 Online rides it.
    // SE2 Online's own host runs only on the dedicated runner (NetMode).
    private static void HostCoop()
    {
        HostingWanted = true;
        NetMode.Kind = SessionKind.Coop;
        GameLog.Instance.Info("menu: hosting on the game's co-op netcode");
        // With no world yet, MpPlugin.CoopHostTick starts hosting when one loads: the host's admins and bans are per world.
        if (!OpenHostedWorld()) { Report("Hosting is on. Load or create a world and players can join it."); return; }
        if (MpPlugin.Controller is { State: OnlineSessionState.Offline } controller) controller.Request(Settings.HostOptions(false), MpClock.NowMs());
        else NetSession.Current?.SetAdvertise(Settings.Advertise);
        Report("Your world is open to players. Its join code is on the game's Multiplayer screen.");
    }

    /// <summary>A world's "Host with SE2 Online" switch (load and new game details): on arms hosting for the world it starts.</summary>
    public static void WantHosting(bool on) => Queue(() =>
    {
        if (!on) { HostingWanted = false; NetSession.Current?.SetAdvertise(false); return; }
        if (Settings != null) Activate(Settings.HostOptions(false));
    });

    /// <summary>The world details' Multiplayer Settings button: SE2 Online's Host page (with Settings and Rules beside it).</summary>
    public static void OpenHostSettings()
    {
        OnlineScreen.StartPage = OnlineScreen.HostPageIndex;
        Open();
    }

    /// <summary>Opens the loaded world to Steam friends and its join code; false when no world is loaded.</summary>
    internal static bool OpenHostedWorld()
    {
        if ((MpPlugin.App?.ClientSession() is { } session ? Keen.VRage.Core.Game.Components.GameEntityExtensions.TryGet<Keen.Game2.Simulation.Replication.IGameHost>(session) : null) is not { } host)
            return false;
        host.SetFriendsCanJoin(true);
        return true;
    }

    public static void Activate(MpOptions options)
    {
        Queue(() =>
        {
            if (Busy) return;
            if (options.Host && !Dedicated.DedicatedRuntime.Requested) { HostCoop(); return; }
            if (options.Join && HasWorld)
            {
                _shared = JoinStatusUi.FindShared(MpPlugin.App);
                _shared.ShowDialog(new TwoOptionsDialogViewModel(new TwoOptionsDialogDefinition
                {
                    Title = OnlineUi.Raw("Join multiplayer"),
                    Content = OnlineUi.Raw("Joining leaves the current world and returns to the main menu first. Save your world before continuing."),
                    ConfirmOption = OnlineUi.Raw("Leave and join"),
                    CancelOption = OnlineUi.Raw("Cancel")
                }) { ConfirmAction = () => Queue(() => Request(options)) });
                return;
            }
            Request(options);
        });
    }

    private static void Request(MpOptions options)
    {
        Message = "";
        MpPlugin.Controller.Request(options, MpClock.NowMs());
    }

    public static void Leave() => Queue(() => { if (!Busy) Request(null); });
    /// <summary>Joins the last server again.</summary>
    public static void Retry() => RetryThen(null);

    /// <summary>Like <see cref="Retry()"/>; <paramref name="going"/> runs only when that rejoin really starts.</summary>
    public static void RetryThen(Action? going) => Queue(() =>
    {
        var options = MpPlugin.Controller?.Current;
        if (!Busy && options?.Join == true && ClientWorld.Current?.IdleAfterJoin == true)
        {
            // A join the game started and SE2 Online rode along with never dials by itself (NetSession: _keenJoinIssued):
            // Retry is SE2 Online's own join to that host. A copy: the old world still holds these options.
            if (options.KeenAttached)
            {
                options = options.Copy();
                options.KeenAttached = false;
            }
            Request(options);
            going?.Invoke();
        }
    });
    public static void Admin(Sync.AdminRequest request) => Queue(() => AdminAccess.Send(request));

    public static void ChooseWorld(bool create)
    {
        Queue(() =>
        {
            if (HasWorld || Busy) { Message = "A world is already open. Use the game's Load or New Game menu to change worlds."; return; }
            if (_mainMenu == null) { Message = "Wait for the main menu to finish loading."; return; }
            _screen?.Dispose();
            if (create) _mainMenu.OpenNewGameScreen(); else _mainMenu.OpenSavesScreen();
        });
    }

    /// <summary>Steam's invite window for the game's session lobby.</summary>
    public static void InviteFriends() => Queue(() =>
    {
        // No game lobby: Steam invites carry SE2 Online's join line (the host's rich presence).
        SteamFriends.ActivateGameOverlay("Friends");
        Message = "Right-click a friend in Steam and choose Invite to Game.";
    });

    public static void Invite(ulong id) => Queue(() =>
    {
        // The game's lobby is private and its invites join nothing; the invite carries SE2 Online's connect line.
        if (NetSession.Current?.IsHost != true || MpPlugin.Controller.Current?.HostIp != null) return;
        // A co-op world is joined through the game's lobby: its own invite carries it.
        if (!NetMode.Own) { if (!KeenNetcode.KeenSession.OpenInviteDialog()) Message = "Use the join code on the Players screen (F3)."; return; }
        var hostId = NetSession.Current.LocalIdentity;
        bool sent = SteamFriends.InviteUserToGame(new CSteamID(id), ConnectString.Build(hostId, MpPlugin.Controller.Current.VirtualPort));
        Message = sent ? "Invitation sent." : "Steam could not send the invitation.";
    });

    public static void SaveSettings(OnlineSettings settings)
    {
        Queue(() =>
        {
            string error = settings.Validate();
            if (error != null) { Message = error; return; }
            var temporary = SettingsPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, SettingsPath, true);
            var current = MpPlugin.Controller.Current;
            var before = Settings;
            Settings = settings;
            Message = "Settings saved.";
            KeenNetcode.HavokMultithreading.ApplySettings(settings.HavokMultithreading, settings.HavokThreads);
            if (NametagRange.Set(settings.NametagRange)) GameLog.Instance.Info($"nametags: range now {settings.NametagRange:0} m");
            if (current?.Host != true || current.Dedicated || Busy) return;
            // Restarting hosting drops every player (0.14.4 restarted on every save, which players saw as the world dying);
            // only a change to the listen socket needs it, and the host is asked first.
            var change = HostSettingsChange.Compare(before, settings);
            NetSession.Current?.ApplyHostSettings(before, settings, change.Live);
            if (change.NextSession.Count > 0) Message = "Settings saved. " + string.Join(", ", change.NextSession) + " apply the next time you start hosting.";
            if (change.Restart)
            {
                bool local = current.HostIp != null;
                SocialUi.Confirm("Restart hosting", "Changing the listen address, port or direct IP connections restarts hosting. Connected players reconnect automatically. Restart now?",
                    () => { if (MpPlugin.Controller.Current?.Host == true && !Busy) Request(Settings.HostOptions(local)); });
                Message = "Settings saved. The listen address and port change when hosting restarts.";
            }
        });
    }

    /// <summary>"Skip this version" in the update dialog; written directly so it doesn't touch the session or the status line.</summary>
    public static void RememberSkippedUpdate(string version) => Queue(() =>
    {
        Settings.SkippedUpdate = version;
        WriteSettingsFile();
    });

    private static void WriteSettingsFile()
    {
        var temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, SettingsPath, true);
    }

    private static MpOptions _trackedJoin;
    /// <summary>Game thread, once per session: remembers the listed dedicated server for the Community tab's "Recommend" and reviews.</summary>
    private static void TrackJoinedServer()
    {
        var current = MpPlugin.Controller?.Current;
        if (current == null || ReferenceEquals(current, _trackedJoin)) return;
        _trackedJoin = current;
        var listing = CommunityPage.CurrentListing();
        if (listing == null) return;
        string key = listing.FavoriteKey;
        Settings.LastServerKey = key;
        Settings.LastServerName = listing.Name ?? "";
        Settings.LastServerAddress = listing.Address ?? "";
        var joined = Settings.JoinedServers ??= new();
        joined.Remove(key);
        joined.Add(key);
        if (joined.Count > OnlineSettings.MaxJoinedServers) joined.RemoveRange(0, joined.Count - OnlineSettings.MaxJoinedServers);
        try { WriteSettingsFile(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GameLog.Instance.Warn("community: last server not saved: " + ex.Message); }
    }

    private static OnlineSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<OnlineSettings>(File.ReadAllText(SettingsPath));
                // 256 KiB/s was the default before 0.13.3; nobody picked it, so move saved settings to the new default.
                if (settings != null && settings.StateBudgetKiB == 256) settings.StateBudgetKiB = 1024;
                // Before 0.14 listing was on by default; nobody chose it, so it starts off until the host turns it on.
                if (settings != null && !settings.AdvertiseChosen) settings.Advertise = false;
                // 0.15.1 saved hacking as on by default; nobody chose it, so it stays off until the host turns it on.
                if (settings != null && !settings.HackingChosen) settings.Hacking = settings.AllowHackingPlayerGrids = false;
                if (settings != null && settings.Validate() == null) return settings;
            }
        }
        catch (Exception ex) { GameLog.Instance.Warn("Could not load multiplayer settings: " + ex.Message); }
        return new OnlineSettings();
    }

    public static void Dispose()
    {
        _finder?.Dispose();
        _finder = null;
        _screen?.Dispose();
        _screen = null;
        _adminScreen?.Dispose();
        _adminScreen = null;
        _communityScreen?.Dispose();
        _communityScreen = null;
        ChatUi.Close();
        KeyHook.Want(false);
    }
}
