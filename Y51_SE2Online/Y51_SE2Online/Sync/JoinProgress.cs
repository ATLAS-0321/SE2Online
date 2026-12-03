using System;
using System.Globalization;
using System.Text;

namespace Y51_SE2Online.Sync;

public readonly record struct JoinModProgress(
	string Summary,
	int Index,
	int Count,
	string Name,
	ulong ItemReceived,
	ulong ItemTotal,
	double OverallFraction,
	double BytesPerSecond);

public readonly record struct JoinMenuView(
	string Server,
	string World,
	JoinStage Stage,
	bool HasModProgress,
	JoinModProgress Mod,
	int QueuePosition,
	int QueueTotal,
	long QueueElapsedMs,
	long StageElapsedMs,
	string TipKey,
	string TipText);

public sealed class JoinProgress
{
	public const int PlayingToastSeconds = 8;

	private readonly object _sync = new();

	private JoinStage _stage;

	private long _stageSinceMs;

	private long _loadingSinceMs;

	private string _host = "the host";

	private string? _world;

	private string? _detail;

	private string? _mods;
	private double _modsFraction = -1;
	private bool _hasModInfo;
	private JoinModProgress _modInfo;

	private int _queuePos;
	private int _queueTotal;
	private long _queuedSinceMs;

	private int _attempt;

	private int _maxAttempts;

	private int _partsReceived;

	private int _partsTotal;

	private int _partsBuilt;

	private int _joinNo = 1;

	private int _flavourSeed = System.Random.Shared.Next();

	private long _received;

	private long _expected;

	private long _receivedBase = -1L;

	private bool _rejoinKey = true;

	private bool _autoRejoin = true;

	private bool _inGame;

	private long _receivingSinceMs;

	private int _entitiesBuilt;

	private int _entitiesTotal;

	private readonly DownloadMeter _download = new();

	private static readonly string[] Tips =
	{
		"Press Enter to chat with everyone on the server",
		"F3 shows who is online, their role and ping",
		"Admins open their panel with Ctrl+F10, from the F3 players screen or with /admin",
		"New grids are private; share them in Grid ownership",
		"Faction tags appear before names, like [TAG] Name",
		"F11 shows the Space Engineers 2 Online connection stats page",
		"Rebind chat, players and admin keys in Multiplayer > Settings"
	};

	public const int LoadingMax = 32;

	public const int ToastMax = 56;

	public const int WorldNameMax = 28;

	public JoinStage Stage
	{
		get
		{
			lock (_sync)
			{
				return _stage;
			}
		}
	}

	public int JoinNumber
	{
		get
		{
			lock (_sync)
			{
				return _joinNo;
			}
		}
	}

	public void Set(JoinStage stage, long now, string? detail = null)
	{
		lock (_sync)
		{
			if (stage != _stage)
			{
				_stage = stage;
				_stageSinceMs = now;
				if (stage == JoinStage.Loading)
				{
					_loadingSinceMs = now;
				}
				if (stage == JoinStage.Receiving)
				{
					_receivingSinceMs = now;
				}
			}
			_detail = detail;
		}
	}

	/// <summary>The Workshop download line shown while loading, or null once the host's mods are in.</summary>
	public void SetMods(string? line, double fraction)
	{
		lock (_sync)
		{
			_mods = line;
			_modsFraction = fraction;
			_hasModInfo = line != null;
			_modInfo = line == null ? default : new JoinModProgress(line, 0, 0, line, 0, 0, fraction, 0);
		}
	}

	/// <summary>Structured Workshop mod download progress, or null once the host's mods are in.</summary>
	public void SetModProgress(JoinModProgress? mod)
	{
		lock (_sync)
		{
			if (mod is { } m)
			{
				_mods = m.Summary;
				_modsFraction = m.OverallFraction;
				_hasModInfo = true;
				_modInfo = m;
			}
			else
			{
				_mods = null;
				_modsFraction = -1;
				_hasModInfo = false;
				_modInfo = default;
			}
		}
	}

	/// <summary>Updates the server-reported join queue position (0 = slot opened).</summary>
	public void SetQueue(int position, int total, long now)
	{
		lock (_sync)
		{
			int prev = _queuePos;
			_queuePos = Math.Max(0, position);
			_queueTotal = _queuePos > 0 ? Math.Max(_queuePos, total) : 0;
			if (_queuePos > 0 && prev == 0) _queuedSinceMs = now;
			else if (_queuePos == 0) _queuedSinceMs = 0;
		}
	}

	public void ClearQueue()
	{
		lock (_sync)
		{
			_queuePos = 0;
			_queueTotal = 0;
			_queuedSinceMs = 0;
		}
	}

	public int QueuePosition
	{
		get
		{
			lock (_sync) return _queuePos;
		}
	}

	/// <summary>Snapshot for the unified menu modal (Workshop mods and join queue) while still at the menu.</summary>
	public JoinMenuView? MenuView(long now)
	{
		lock (_sync)
		{
			bool showMods = _hasModInfo && _stage is >= JoinStage.Connecting and <= JoinStage.Receiving;
			bool showQueue = _stage == JoinStage.Queued;
			if (!showMods && !showQueue) return null;
			var tip = LoadScreenLayout.Tip(_flavourSeed, now);
			long queueElapsed = _queuedSinceMs > 0 ? Math.Max(0L, now - _queuedSinceMs) : Math.Max(0L, now - _stageSinceMs);
			long stageElapsed = Math.Max(0L, now - _stageSinceMs);
			return new JoinMenuView(
				Cut(_host, 48),
				_world == null ? "" : Cut(_world, 48),
				_stage,
				showMods,
				showMods ? _modInfo : default,
				_queuePos,
				_queueTotal,
				queueElapsed,
				stageElapsed,
				tip.Key,
				tip.Title + ": " + tip.Text);
		}
	}

	/// <summary>Whether the host's Workshop mods are being fetched or asked about, when the join can still be called off.</summary>
	public bool ModsActive
	{
		get
		{
			lock (_sync)
			{
				return _mods != null;
			}
		}
	}

	public bool Advance(JoinStage from, JoinStage to, long now, string? detail = null)
	{
		lock (_sync)
		{
			if (_stage != from)
			{
				return false;
			}
			Set(to, now, detail);
			return true;
		}
	}

	public void SetHost(string label)
	{
		if (string.IsNullOrWhiteSpace(label))
		{
			return;
		}
		lock (_sync)
		{
			_host = label.Trim();
		}
	}

	public void SetAttempt(int attempt, int max)
	{
		lock (_sync)
		{
			_attempt = attempt;
			_maxAttempts = max;
		}
	}

	public void Accepted(string world, long expectedBytes, int parts, long now, long? bulkBase = null)
	{
		lock (_sync)
		{
			_world = world;
			_expected = Math.Max(0L, expectedBytes);
			_partsTotal = Math.Max(0, parts);
			_partsReceived = _partsBuilt = 0;
			_entitiesBuilt = 0;
			_received = 0L;
			_receivedBase = bulkBase ?? -1;
			_download.Reset();
			if (_stage <= JoinStage.WaitingForHostWorld)
			{
				Set(JoinStage.Receiving, now);
			}
		}
	}

	/// <summary>Network thread: the join's download from the server (<see cref="DownloadMeter.Sample"/>); it also feeds the
	/// received and expected sizes the join texts show.</summary>
	public void Download(long now, long receivedTotal, long inFlightReceived, long inFlightTotal)
	{
		lock (_sync)
		{
			_download.Sample(now, receivedTotal, inFlightReceived, inFlightTotal);
		}
	}

	/// <summary>"12.4 / 52.0 MiB · 4.1 MiB/s · 0:09 left" while this join has received anything, else null.</summary>
	public string? DownloadLine()
	{
		lock (_sync)
		{
			return _download.Started && _download.Received > 0 ? _download.Describe() : null;
		}
	}

	public void BulkBytes(long total)
	{
		lock (_sync)
		{
			if (_receivedBase < 0)
			{
				_receivedBase = total;
			}
			_received = Math.Max(0L, total - _receivedBase);
		}
	}

	/// <summary>SE2 4.0: bytes of the game's own traffic received since this join started.</summary>
	public void ReceivedSinceJoin(long bytes)
	{
		lock (_sync)
		{
			_received = Math.Max(0L, bytes);
		}
	}

	public void PartReceived()
	{
		lock (_sync)
		{
			_partsReceived++;
		}
	}

	public void PartBuilt(int entities = 0)
	{
		lock (_sync)
		{
			_partsBuilt++;
			_entitiesBuilt += Math.Max(0, entities);
		}
	}

	public void SetWorldEntities(int total)
	{
		lock (_sync)
		{
			_entitiesTotal = Math.Max(0, total);
		}
	}

	public void SetInGame(bool inGame)
	{
		lock (_sync)
		{
			_inGame = inGame;
		}
	}

	public void SetRejoin(bool key, bool auto)
	{
		lock (_sync)
		{
			_rejoinKey = key;
			_autoRejoin = auto;
		}
	}

	public void NewJoin(long now, string? detail = null)
	{
		lock (_sync)
		{
			_joinNo++;
			_flavourSeed = System.Random.Shared.Next();
			_world = null;
			_attempt = _maxAttempts = _partsReceived = _partsTotal = _partsBuilt = 0;
			_received = _expected = 0L;
			_receivedBase = -1L;
			_download.Reset();
			_entitiesBuilt = _entitiesTotal = 0;
			_mods = null;
			_modsFraction = -1;
			_hasModInfo = false;
			_modInfo = default;
			_queuePos = _queueTotal = 0;
			_queuedSinceMs = 0;
			_inGame = false;
			_stage = JoinStage.Connecting;
			_stageSinceMs = now;
			_detail = detail;
		}
	}

	public override string ToString()
	{
		JoinText text = Describe(2305843009213693951L);
		return text.Toast ?? text.Loading ?? $"({Stage})";
	}

	public JoinText Describe(long now)
	{
		lock (_sync)
		{
			try
			{
				return DescribeLocked(now);
			}
			catch (Exception)
			{
				return JoinText.None;
			}
		}
	}

	private JoinText DescribeLocked(long now)
	{
		// Steam names are at most 32 characters (64 UTF-16 units with emoji): a player hosting is never cut.
		string host = Cut(_host, 64);
		string retryHint = " Open Multiplayer to retry.";
		// SE2 Online's own join announces no size (_expected 0): the meter's wire bytes, with the size while a big part is in flight.
		string progress = _expected > 0 ? Mib(Math.Min(_received, _expected)) + "/" + Mib(_expected) + " MiB" : _download.Started ? _download.Describe() : Mib(_received) + " MiB";
		bool allReceived = _expected > 0 && _received >= _expected;
		string detail = string.IsNullOrWhiteSpace(_detail) ? null : _detail.Trim();
		switch (_stage)
		{
		case JoinStage.Idle:
			return JoinText.None;
		case JoinStage.WaitingForSteam:
			return Toast("Waiting for Steam to start...");
		case JoinStage.LookingForHost:
			return Toast(detail ?? "Looking for a friend who is hosting...");
		case JoinStage.Connecting:
		{
			string attempt = _attempt > 1 ? $" ({_attempt}{(_maxAttempts > 0 ? $"/{_maxAttempts}" : "")})" : "";
			return Toast(detail != null ? $"Connecting to {host} ({Cut(detail, 18)})..." : "Connecting to " + host + attempt + "...");
		}
		case JoinStage.WaitingForHostWorld:
			return Toast("Connected; " + host + " is not in a world yet.");
		case JoinStage.Queued:
			return Toast(_queuePos > 0 ? $"Waiting in join queue (#{_queuePos} of {_queueTotal})..." : "Waiting for world transfer slot...");
		case JoinStage.Receiving:
			return new JoinText(Cut("Joining: receiving " + progress, 56), Detailed(now), 0);
		case JoinStage.Loading:
		{
			string elapsed = Clock(now - _loadingSinceMs);
			bool slow = now - _loadingSinceMs > 45000;
			string toast;
			if (slow)
			{
				toast = "Loading (" + elapsed + "). A first join can take minutes.";
			}
			else
			{
				toast = allReceived ? "Loading the game (" + elapsed + ")..." : "Loading the game (" + elapsed + "), " + progress;
			}
			string line;
			if (slow)
			{
				line = "Loading " + elapsed + ", please wait";
			}
			else
			{
				line = allReceived ? "Loading " + elapsed : "Loading " + elapsed + ", " + progress;
			}
			return new JoinText(Cut(toast, 56), Detailed(now), 0);
		}
		case JoinStage.Building:
		{
			int parts = Math.Max(_partsTotal, 1);
			string part = $"part {Math.Min(_partsBuilt + 1, parts)} of {parts}";
			return new JoinText(Cut("Joining: " + part + (_partsReceived < _partsTotal && !allReceived ? " (" + progress + ")" : "") + "...", 56), _inGame ? null : Detailed(now), 0);
		}
		case JoinStage.WaitingForCharacter:
			return new JoinText("World ready. Waiting for your character...", _inGame ? null : Detailed(now), 0);
		case JoinStage.Playing:
		{
			string world = _world != null ? "'" + Cut(_world, 28) + "'" : host + "'s world";
			if (now - _stageSinceMs > 8000)
			{
				return JoinText.None;
			}
			return new JoinText(Cut("Joined " + world + "." + (detail != null ? " " + detail : ""), 56), null, 8);
		}
		case JoinStage.Left:
			return Toast("You left the game." + retryHint);
		case JoinStage.Lost:
		{
			string next;
			if (_autoRejoin)
			{
				next = _inGame ? " Back to the menu, then rejoining." : " Rejoining in a moment...";
			}
			else
			{
				next = retryHint;
			}
			return Toast("Connection lost." + next);
		}
		case JoinStage.Rejected:
			return Toast("Refused: " + Cut((detail ?? "no reason given").TrimEnd('.'), 45) + ".");
		case JoinStage.GaveUp:
			return Toast("No answer from " + host + "." + retryHint);
		case JoinStage.Failed:
			return Toast("Load failed" + (detail != null ? " (" + Cut(detail, 18) + ")" : "") + "." + retryHint);
		default:
			return JoinText.None;
		}

		static JoinText Both(string s, string s2) => new JoinText(Cut(s, 56), Cut(s2, 32), 0);

		static JoinText Toast(string s) => new JoinText(Cut(s, 56), null, 0);
	}

	/// <summary>One-line summary for logs.</summary>
	private string Detailed(long now)
	{
		var view = LoadingScreen(now);
		return view == null ? _stage.ToString() : view.Value.Status + " " + view.Value.Detail.Split('\n')[0];
	}

	/// <summary>
	/// What the native loading screen shows while joining: the world name in its large title, the step with a
	/// progress bar and details in the centre (where the game's own tip sits), and the percentage beside the spinner.
	/// </summary>
	public (string Title, string Detail, string Status)? LoadingScreen(long now)
	{
		lock (_sync)
		{
			if (_stage < JoinStage.Receiving || _stage > JoinStage.WaitingForCharacter) return null;
			string world = _world == null ? Cut(_host, 40) : Cut(_world, 40);
			var (percent, what) = MeasureLocked(now);
			int filled = (int)Math.Round(Math.Clamp(percent, 0, 100) / 5);
			string tip = Tips[(int)(Math.Max(0, now) / 6000 % Tips.Length)];
			string flavour = LoadingFlavour.Line(_stage, _flavourSeed, now);
			string detail = $"{flavour}...\n[{new string('|', filled)}{new string('.', 20 - filled)}]   {(int)percent}%\n{what}\n\nTip: {tip}";
			return (world, detail, $"{(int)percent}%");
		}
	}

	/// <summary>SE2 Online's own loading screen: the server, the world, how far the game's load is (0..100) and its line.</summary>
	public (string Server, string World, double Percent, string What, int Seed) LoadInfo(long now)
	{
		lock (_sync)
		{
			var (percent, what) = _stage is >= JoinStage.Receiving and <= JoinStage.WaitingForCharacter ? MeasureLocked(now) : (100.0, "");
			return (Cut(_host, 48), _world == null ? "" : Cut(_world, 48), percent, what, _flavourSeed);
		}
	}

	private (double Percent, string What) MeasureLocked(long now)
	{
		string what;
		double percent;
		switch (_stage)
		{
		case JoinStage.Receiving:
		{
			double seconds = Math.Max(0.5, (now - _receivingSinceMs) / 1000.0);
			double rate = _download.BytesPerSecond > 0 ? _download.BytesPerSecond : _received / seconds;
			// SE2 4.0 does not say how big the world is: without a size the bar eases towards 40% as data comes in.
			double got = _expected > 0 ? Math.Min(1.0, (double)_received / _expected)
				: _download.Total > 0 ? Math.Min(1.0, (double)_download.Received / _download.Total)
				: 1 - Math.Exp(-Math.Max(_received, _download.Received) / (16.0 * 1024 * 1024));
			percent = got * 40;
			string eta = _expected > 0 && rate > 1024 && _received < _expected ? "  /  " + Clock((long)((_expected - _received) / rate * 1000)) + " left" : "";
			what = _expected > 0
				? $"{Mib(Math.Min(_received, Math.Max(_expected, _received)))} of {Mib(_expected)} MiB from {Cut(_host, 32)}  /  {Mib((long)rate)} MiB/s{eta}"
				: _download.Started ? $"{_download.Describe()} from {Cut(_host, 32)}"
				: $"{Mib(_received)} MiB from {Cut(_host, 32)}  /  {Mib((long)rate)} MiB/s";
			if (_mods != null) what += "\n" + _mods;
			if (_mods != null && _modsFraction >= 0) percent = _modsFraction * 100;
			break;
		}
		case JoinStage.Loading:
			percent = 40 + 55 * (1 - Math.Exp(-(now - _loadingSinceMs) / 15000.0));
			what = _mods ?? (_download.Received > 0 || _received > 0 ? $"Building the world, {(_download.Started ? _download.Describe() : Mib(_received) + " MiB")} received  /  {Clock(now - _loadingSinceMs)}" : $"Terrain, planets and physics  /  {Clock(now - _loadingSinceMs)}");
			if (_mods != null && _modsFraction >= 0) percent = _modsFraction * 100;
			break;
		case JoinStage.Building:
		{
			int parts = Math.Max(_partsTotal, 1);
			double built = _entitiesTotal > 0 ? Math.Min(1.0, (double)_entitiesBuilt / _entitiesTotal) : Math.Min(1.0, (double)_partsBuilt / parts);
			percent = 60 + built * 35;
			string entities = _entitiesTotal > 0 ? $"{_entitiesBuilt:N0} of {_entitiesTotal:N0} grids, characters and objects" : $"{_entitiesBuilt:N0} objects";
			what = entities;
			break;
		}
		default:
			percent = 97;
			what = "World ready";
			break;
		}
		return (percent, what);
	}

	public enum DialogKind { None, Progress, Notice, Retry, Download }

	/// <summary>The native dialog to show at the menu for this stage: a cancellable progress dialog or a one-time notice.</summary>
	public (DialogKind Kind, string Title, string Text, string Key) Dialog(long now)
	{
		lock (_sync)
		{
			string host = Cut(_host, 40);
			string key = _joinNo + ":" + _stage;
			string detail = string.IsNullOrWhiteSpace(_detail) ? null : _detail.Trim();
			string attempt = _attempt > 1 ? $" (attempt {_attempt}{(_maxAttempts > 0 ? " of " + _maxAttempts : "")})" : "";
			switch (_stage)
			{
			case JoinStage.WaitingForSteam: return (DialogKind.Progress, "Joining", "Waiting for Steam to start...", key);
			case JoinStage.LookingForHost: return (DialogKind.Progress, "Joining", detail ?? "Looking for a friend who is hosting...", key);
			case JoinStage.Connecting: return (DialogKind.Progress, "Joining " + host, "Connecting" + attempt + "..." + (detail != null ? "\n" + detail : ""), key);
			case JoinStage.WaitingForHostWorld: return (DialogKind.Progress, "Joining " + host, "Connected. Waiting for the host to open a world...", key);
			case JoinStage.Queued:
			{
				long waited = _queuedSinceMs > 0 ? Math.Max(0L, now - _queuedSinceMs) : Math.Max(0L, now - _stageSinceMs);
				string title = "Joining " + (_world != null ? Cut(_world, 40) : host);
				string tip = Tips[(int)(Math.Max(0, now) / 6000 % Tips.Length)];
				if (_queuePos > 0)
				{
					int ahead = _queuePos - 1;
					string aheadText = ahead == 0 ? "Next up" : ahead == 1 ? "1 player ahead" : $"{ahead} players ahead";
					int span = 16;
					int step = (int)(Math.Max(0L, now) / 140 % (span * 2));
					int idx = step <= span ? step : span * 2 - step;
					string bar = $"[{new string('.', idx)}===={new string('.', span - idx)}]   #{_queuePos} / {_queueTotal}";
					return (DialogKind.Download, title, $"Waiting in join queue...\n{bar}\n{aheadText}  /  Server transfers one world at a time  /  {Clock(waited)}\n\nTip: {tip}", _joinNo + ":queued");
				}
				return (DialogKind.Download, title, $"Waiting for world transfer slot...\nWaited {Clock(waited)}\n\nTip: {tip}", _joinNo + ":queued");
			}
			// The game's own reconnect prompt handles a loss SE2 Online does not rejoin (a join the game started itself).
			case JoinStage.Lost when !_rejoinKey: return (DialogKind.None, "", "", key);
			case JoinStage.Lost when _autoRejoin: return (DialogKind.Progress, "Connection lost", "Lost the connection to " + host + "." + (detail != null ? "\n" + detail : "") + "\n" + (_inGame ? "Returning to the main menu, then rejoining..." : "Rejoining..."), key);
			case JoinStage.Lost: return (DialogKind.Retry, "Connection lost", "Lost the connection to " + host + "." + (detail != null ? "\n\n" + detail : ""), key);
			// Past the handshake there is nothing to cancel back to: the world arrives or the join fails. It ends once the
			// world is built: a first spawn then waits on the spawn menu, which this modal dialog would cover.
			case >= JoinStage.Receiving and < JoinStage.WaitingForCharacter when LoadingScreen(now) is { } view:
				return (DialogKind.Download, "Joining " + view.Title, view.Detail, _joinNo + ":download");
			case JoinStage.GaveUp: return (DialogKind.Retry, "Could not connect", "No answer from " + host + ".\n\nCheck the address and that the server is running.", key);
			case JoinStage.Failed: return (DialogKind.Retry, "Join failed", "The multiplayer world could not be loaded" + (detail != null ? ":\n" + detail : "."), key);
			default: return (DialogKind.None, "", "", key);
			}
		}
	}

	public static string Cut(string s, int max)
	{
		if (s.Length > max)
		{
			return s.Substring(0, Math.Max(1, max - 3)).TrimEnd() + "...";
		}
		return s;
	}

	private static string Sentence(string s)
	{
		s = s.Trim().TrimEnd('.');
		if (s.Length != 0)
		{
			return char.ToUpperInvariant(s[0]) + s.Substring(1) + ".";
		}
		return "";
	}

	private static string Mib(long bytes) => (bytes / 1048576.0).ToString(bytes < 10485760 ? "0.0" : "0", CultureInfo.InvariantCulture);

	private static string Clock(long ms)
	{
		long seconds = Math.Max(0L, ms) / 1000;
		return $"{seconds / 60}:{seconds % 60:00}";
	}

	public static string Sanitize(string? s, int max = 400)
	{
		if (string.IsNullOrEmpty(s))
		{
			return "";
		}
		var sb = new StringBuilder(Math.Min(s.Length, max));
		foreach (char c in s)
		{
			if (sb.Length >= max)
			{
				break;
			}
			sb.Append(c switch
			{
				'{' => '(',
				'}' => ')',
				_ => c == '\n' || !char.IsControl(c) ? c : ' ',
			});
		}
		return sb.ToString();
	}
}
