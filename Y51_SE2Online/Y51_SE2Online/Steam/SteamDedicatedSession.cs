using System;
using System.Threading;
using Y51_SE2Online.Core;
using Steamworks;

namespace Y51_SE2Online.Steam;

internal sealed class SteamDedicatedSession : IDisposable
{
    private static readonly object ParkGate = new();
    private static SteamDedicatedSession _parked;

    private bool _initialized;
    public ulong SteamId { get; private set; }

    /// <summary>True when <paramref name="steamId"/> is a valid Steam ID with a non-zero AccountID (excludes blank AnonGameServer IDs such as 90071992547409920).</summary>
    internal static bool HasAssignedAccount(ulong steamId)
    {
        if (steamId == 0) return false;
        var id = new CSteamID(steamId);
        return id.IsValid() && id.GetAccountID().m_AccountID != 0;
    }

    /// <summary>Current assigned SteamID64 of the live dedicated game server, or 0 when unavailable.</summary>
    internal static ulong LiveSteamId()
    {
        if (!_live) return 0;
        try
        {
            if (!SteamGameServer.BLoggedOn()) return 0;
            ulong id = SteamGameServer.GetSteamID().m_SteamID;
            return HasAssignedAccount(id) ? id : 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return 0;
        }
    }

    /// <summary>Keeps an already signed-in session open for the host link to adopt without calling GameServer.Shutdown() in between (which crashes steamclient64.dll under Wine after Workshop UGC init).</summary>
    public static void Park(SteamDedicatedSession session)
    {
        if (session == null || !session._initialized) return;
        SteamDedicatedSession previous;
        lock (ParkGate)
        {
            previous = _parked;
            _parked = session;
        }
        previous?.Dispose();
    }

    public void Initialize(MpOptions options, string gameVersion, Func<bool> stopping)
    {
        SteamDedicatedSession parked;
        lock (ParkGate)
        {
            parked = _parked;
            _parked = null;
        }
        if (parked != null && parked._initialized && HasAssignedAccount(parked.SteamId))
        {
            parked._initialized = false;
            _initialized = true;
            SteamId = parked.SteamId;
            _live = true;
            SteamGameServer.SetServerName(options.SessionName);
            SteamGameServer.SetMaxPlayerCount(Math.Min(options.MaxPlayers, byte.MaxValue));
            SteamGameServer.SetAdvertiseServerActive(true);
            return;
        }
        parked?.Dispose();
        ushort gamePort = (ushort)(options.SteamListenIp?.Port ?? MpOptions.DefaultIpPort);
        ushort queryPort = (ushort)(gamePort == 65535 ? 65534 : gamePort + 1);
        if (!GameServer.Init(0, gamePort, queryPort, EServerMode.eServerModeAuthenticationAndSecure, gameVersion)) throw new InvalidOperationException("Steam game-server initialization failed. Check Steam and the game/query ports.");
        _initialized = true;
        SteamGameServer.SetProduct("SpaceEngineers2");
        SteamGameServer.SetModDir("SpaceEngineers2");
        SteamGameServer.SetGameDescription("Space Engineers 2 Online");
        SteamGameServer.SetDedicatedServer(true);
        SteamGameServer.SetServerName(options.SessionName);
        // A2S_INFO carries the limit in one byte; above 255 Steam's browser would show it wrapped.
        SteamGameServer.SetMaxPlayerCount(Math.Min(options.MaxPlayers, byte.MaxValue));
        SteamGameServer.SetAdvertiseServerActive(true);
        // A login token gives a persistent game-server Steam ID, so blocks and host tickets follow the server.
        if (options.SteamLoginToken.Length > 0) SteamGameServer.LogOn(options.SteamLoginToken);
        else SteamGameServer.LogOnAnonymous();
        SteamGameServerNetworkingUtils.InitRelayNetworkAccess();
        long started = MpClock.NowMs();
        while (!stopping())
        {
            GameServer.RunCallbacks();
            ulong id = SteamGameServer.GetSteamID().m_SteamID;
            if (SteamGameServer.BLoggedOn() && HasAssignedAccount(id)) { SteamId = id; _live = true; return; }
            if (MpClock.NowMs() - started > 60000) throw new InvalidOperationException("Steam could not sign in the dedicated server within 60 seconds.");
            Thread.Sleep(100);
        }
        throw new OperationCanceledException("Dedicated-server startup was stopped.");
    }
    private static int _publishedAccess = -1;
    private static volatile bool _live;

    /// <summary>The game's own dedicated session signed the Steam game server in (keennet: no session of ours does).</summary>
    public static void MarkLive() => _live = true;

    /// <summary>The game server's public IPv4 address as Steam sees it; null before sign-in or while Steam does not know it.</summary>
    public static System.Net.IPAddress PublicIp()
    {
        if (!_live) return null;
        try
        {
            // IPv4 only: the game port a dedicated server binds by default (0.0.0.0) is IPv4.
            var ip = SteamGameServer.GetPublicIP();
            return ip.IsSet() && ip.GetIPType() == ESteamIPType.k_ESteamIPTypeIPv4 ? ip.ToIPAddress() : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Password and whitelist in the Steam server list: the lock flag plus rules "password" and "whitelist" ("1"/"0").
    /// Servers before 0.17.5 publish no such rules, which readers take as unknown. Only changes reach Steam.
    /// </summary>
    public static void PublishAccess(bool password, bool whitelist)
    {
        int access = (password ? 1 : 0) | (whitelist ? 2 : 0);
        if (access == _publishedAccess) return;
        SteamGameServer.SetPasswordProtected(password);
        SteamGameServer.SetKeyValue("password", password ? "1" : "0");
        SteamGameServer.SetKeyValue("whitelist", whitelist ? "1" : "0");
        _publishedAccess = access;
    }

    public void Dispose()
    {
        _publishedAccess = -1;
        _live = false;
        if (!_initialized) return;
        SteamGameServer.LogOff();
        GameServer.Shutdown();
        _initialized = false;
    }
}
