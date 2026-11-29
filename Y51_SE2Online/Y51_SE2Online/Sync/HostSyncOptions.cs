using System;
using System.Threading;

namespace Y51_SE2Online.Sync;

public sealed class HostSyncOptions
{
	public volatile int MaxPlayers = 8;
	public bool HostCountsAsPlayer = true;
	public string PluginVersion = "";

	public string GameVersion = "";

	public int StateBudgetBytesPerSec = 1048576;

	public RateCapPolicy Caps = new RateCapPolicy();

	public int StatusIntervalMs = Y51_SE2Online.Core.LogFormat.StatusIntervalMs;

	public int StateEmitIntervalMs = 8;

	public Func<string, (int TypeId, int Size)?>? ResolveType;

	// Which announced type names a client may write as input Data; null refuses all.
	public Func<string, bool>? IsClientInput;

	public Func<SignalKeyDef, string?>? CheckSignal;

	private byte _settingsPacked = new HostSettings(Identities: false, GridPermissionMode.Team, ResearchMode.Shared).Pack();

	public HostSettings Settings
	{
		get => HostSettings.Unpack(Volatile.Read(ref _settingsPacked));
		set => Volatile.Write(ref _settingsPacked, value.Pack());
	}

	public string HostName = "Host";

	public bool LookTotals = true;

	public AccessList Access = new AccessList();

	public volatile string Password = "";

	public volatile string SessionName = "";

	/// <summary>Configured message of the day; the access list's runtime choice overrides it.</summary>
	public volatile string Motd = "";

	public volatile string MotdTitle = "";

	public bool Dedicated;

	public ulong HostSteamId;

	public long HostIdentity;

	public Func<long, string?>? FactionTagOf;

	public Func<SafeZoneInfo[]>? SafeZones;

	public bool Pvp = true;

	public bool OfflineRaidProtection = true;

	/// <summary>Per-player PCU limit: null keeps the world's value, 0 is unlimited.</summary>
	public int? PcuLimit;

	private double _streamingRadiusMeters;

	/// <summary>Joiners only receive what is within this many metres of them; 0 sends the whole world.</summary>
	public double StreamingRadiusMeters
	{
		get => Volatile.Read(ref _streamingRadiusMeters);
		set => Volatile.Write(ref _streamingRadiusMeters, value);
	}

	private double _voiceRadiusMeters;

	/// <summary>Players hear each other within this many metres; 0 turns voice off.</summary>
	public double VoiceRadiusMeters
	{
		get => Volatile.Read(ref _voiceRadiusMeters);
		set => Volatile.Write(ref _voiceRadiusMeters, value);
	}

	public volatile PingSettings Pings = PingSettings.Default;

	public volatile MarkerDefaults MarkerDefaults = new();

	public int PcuInForce;

	/// <summary>Sun settings from the host or server config: null keeps the world's own.</summary>
	public bool? SunRotation;

	public double? SunPeriodMinutes;

	public (bool Rotation, double PeriodMinutes) SunInForce;

	public Action<bool>? OfflineRaidChanged;

	public Action<bool>? PvpChanged;

	/// <summary>Permissions in force; null builds the 0.17 rights from <see cref="Access"/> in memory.</summary>
	public PermissionSet? Permissions;

	/// <summary>Where the group files and players.json are, for perms reload; null when there are none.</summary>
	public string? PermissionsFolder, PlayersFile;

	/// <summary>server.json OwnerSteamIds: players who are owners like the console (dedicated servers).</summary>
	public ulong[]? OwnerSteamIds;

	/// <summary>Whether an identity's own creative tools and god mode are on (the world, read every 2 s).</summary>
	public Func<long, (bool Creative, bool Invulnerable)>? ModeOf;

	/// <summary>The cleanup's state line for the console and the panel.</summary>
	public Func<string>? CleanupStatus;

	/// <summary>The cleanup settings in force, as JSON.</summary>
	public Func<string>? CleanupConfig;

	/// <summary>Runs a world admin action now and returns its answer (game thread only: console, RCON and chat commands).</summary>
	public Func<Y51_SE2Online.Net.PeerId?, ushort, AdminRequest, string?>? RunWorldAdmin;

}
