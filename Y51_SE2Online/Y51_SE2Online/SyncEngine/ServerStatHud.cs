using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Keen.Game2.Simulation.GameSystems.GameTimes;
using Y51_SE2Online.Core;
using Y51_SE2Online.Engine;
using Y51_SE2Online.KeenNetcode;
using Y51_SE2Online.Net;
using Y51_SE2Online.NetHost;
using Y51_SE2Online.Sync;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// Small, click-through top-right HUD overlay toggled by every player with "/s-stat" (or "/s-stat on|off").
/// Shows server simulation speed (from ClientClock's wall-clock samples on clients, or the local server session
/// when hosting) and client-server connection health (RTT, recent state loss, traffic rates, clock drift, queues).
/// Lives inside the always-open chat HUD so toggling never disturbs SE2's screen stack.
/// </summary>
internal static class ServerStatHud
{
	private const long SampleIntervalMs = 500;
	private const long ClockStallMs = 5000;
	private const long PongWarnMs = 2500, PongBadMs = 5000;
	private const int RateWindow = 5;   // ~2.0 s at 500 ms steps
	private const int LossWindow = 11;  // ~5.0 s at 500 ms steps
	private const int HostSimWindow = 5;

	internal enum Health : byte { Neutral, Good, Warn, Bad }

	internal sealed record Snapshot(
		string SimText, Health SimHealth,
		string LinkLabel, string LinkText, Health LinkHealth,
		string TrafficText,
		string ClockText, Health ClockHealth,
		string QueueText, Health QueueHealth,
		string BufText,
		Health Overall);

	private static volatile bool _enabled;
	private static volatile Snapshot _snapshot;
	private static long _nextSampleMs;
	private static NetSession _session;

	// Rolling sample rings (game thread only).
	private static readonly (long Ms, long Rx, long Tx)[] RateSamples = new (long, long, long)[RateWindow];
	private static int _rateCount, _rateHead;

	private static readonly (long Acked, long Lost)[] LossSamples = new (long, long)[LossWindow];
	private static int _lossCount, _lossHead;

	private static readonly (long Ms, double ServerS)[] HostSimSamples = new (long, double)[HostSimWindow];
	private static int _hostSimCount, _hostSimHead;

	public static bool Enabled => _enabled;

	/// <summary>"/s-stat", "/s-stat on" or "/s-stat off"; available to every player, never sent as chat.</summary>
	public static bool Command(string text)
	{
		if (!text.Equals("/s-stat", StringComparison.OrdinalIgnoreCase)
			&& !text.StartsWith("/s-stat ", StringComparison.OrdinalIgnoreCase))
			return false;
		string arg = text.Length > 7 ? text.Substring(7).Trim() : "";
		string reply;
		if (arg.Length == 0)
		{
			_enabled = !_enabled;
			reply = _enabled ? "Server status overlay on (/s-stat to hide)." : "Server status overlay off.";
		}
		else if (arg.Equals("on", StringComparison.OrdinalIgnoreCase))
		{
			_enabled = true;
			reply = "Server status overlay on (/s-stat to hide).";
		}
		else if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
		{
			_enabled = false;
			reply = "Server status overlay off.";
		}
		else
		{
			reply = "Usage: /s-stat [on|off]";
			PostLocal(reply);
			return true;
		}
		if (_enabled) _nextSampleMs = 0;
		else _snapshot = null;
		PostLocal(reply);
		return true;
	}

	private static void PostLocal(string reply)
		=> ChatLog.Add(new ChatLine("Stats", 0, reply, ChatKind.System, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), MpClock.NowMs());

	/// <summary>Game thread, called from MpMenu while running on a non-headless client.</summary>
	internal static void Tick(Keen.Game2.GameAppComponent app, bool inSession)
	{
		if (!inSession)
		{
			if (_session != null || _snapshot != null) ResetSampling();
			return;
		}
		if (!_enabled) return;
		var net = NetSession.Current;
		if (!ReferenceEquals(net, _session))
		{
			ResetSampling();
			_session = net;
		}
		long now = MpClock.NowMs();
		if (now < _nextSampleMs) return;
		_nextSampleMs = now + SampleIntervalMs;
		try
		{
			_snapshot = AdminAccess.Hosting ? SampleHost(app, net, now) : SampleClient(net, now);
		}
		catch (Exception ex)
		{
			GameLog.Instance.WarnOnce("server-stat-hud", $"ui: server status overlay sample failed ({ex.GetType().Name}: {ex.Message})");
		}
	}

	private static void ResetSampling()
	{
		_session = null;
		_snapshot = null;
		_nextSampleMs = 0;
		_rateCount = _rateHead = 0;
		_lossCount = _lossHead = 0;
		_hostSimCount = _hostSimHead = 0;
	}

	private static Snapshot SampleClient(NetSession net, long now)
	{
		double simSpeed = ClientClock.ServerSimSpeed;
		long sampleMs = ClientClock.LastSampleMs;
		long sampleAgeMs = sampleMs > 0 ? Math.Max(0, now - sampleMs) : 0;
		bool stalled = sampleMs > 0 && sampleAgeMs >= ClockStallMs;

		string simText;
		Health simHealth;
		if (simSpeed < 0)
		{
			simText = stalled ? FormattableString.Invariant($"-- | stall {sampleAgeMs / 1000} s") : "measuring...";
			simHealth = stalled ? Health.Bad : Health.Neutral;
		}
		else
		{
			simText = FormattableString.Invariant($"{simSpeed:0.00} ({simSpeed * 60.0:0.0} tps)");
			if (stalled) simText += FormattableString.Invariant($" | stall {sampleAgeMs / 1000} s");
			simHealth = stalled ? Health.Bad : GradeSim(simSpeed);
		}

		var client = AdminAccess.Client;
		var links = net?.LinkStats();
		PeerStats stats = links is { Count: > 0 } ? links[0].Stats : null;

		string linkText;
		Health linkHealth;
		double rxRate = 0, txRate = 0;
		long queueBytes = 0;

		if (client == null || client.CurrentPhase != ClientSession.Phase.Accepted)
		{
			linkText = client == null ? "no session" : client.CurrentPhase.ToString();
			linkHealth = Health.Bad;
		}
		else if (stats == null)
		{
			linkText = "connecting...";
			linkHealth = Health.Warn;
		}
		else
		{
			SumTraffic(stats, out long rxBytes, out long txBytes);
			(rxRate, txRate) = RecordRates(now, rxBytes, txBytes);
			double lossPct = RecordLoss(stats.StateAcked, stats.StateLost);
			queueBytes = stats.BulkQueuedBytes + stats.LinkPendingBytes;
			long pongAgeMs = stats.LastPongMs > 0 ? Math.Max(0, now - stats.LastPongMs) : 0;

			string rttPart = stats.LastRttMs >= 0 ? FormattableString.Invariant($"{stats.LastRttMs:0} ms") : "-- ms";
			linkText = FormattableString.Invariant($"{rttPart} | loss {lossPct:0.0}%");
			if (pongAgeMs >= PongWarnMs) linkText += FormattableString.Invariant($" | no pong {pongAgeMs / 1000} s");
			linkHealth = GradeLink(stats.LastRttMs, lossPct, pongAgeMs);
		}

		double clockErrMs = System.Threading.Volatile.Read(ref ClientClock.LastErrorMs);
		int framesWaiting = Y51Replication.Client?.FramesWaiting ?? 0;
		string trafficText = FormattableString.Invariant($"rx {FormatRate(rxRate)}  tx {FormatRate(txRate)}");
		string clockText = FormattableString.Invariant($"clk {clockErrMs:+0;-0;0} ms");
		Health clockHealth = GradeClock(clockErrMs);
		string queueText = queueBytes >= 1024 ? "q " + FormatBytes(queueBytes) : "";
		Health queueHealth = queueBytes >= 256 * 1024 ? Health.Warn : Health.Good;
		string bufText = framesWaiting > 0 ? FormattableString.Invariant($" | buf {framesWaiting}") : "";
		Health netHealth = Worst(clockHealth, queueHealth);

		Health overall = Worst(simHealth, Worst(linkHealth, netHealth));
		return new Snapshot(simText, simHealth, "LINK", linkText, linkHealth, trafficText, clockText, clockHealth, queueText, queueHealth, bufText, overall);
	}

	private static Snapshot SampleHost(Keen.Game2.GameAppComponent app, NetSession net, long now)
	{
		double simSpeed = SampleHostSim(app, now);
		var second = ServerProfiler.LastSecond;
		string simText;
		Health simHealth;
		if (simSpeed < 0)
		{
			simText = "measuring...";
			simHealth = Health.Neutral;
		}
		else
		{
			simText = FormattableString.Invariant($"{simSpeed:0.00} ({simSpeed * 60.0:0.0} tps)");
			if (second is { Frames: > 0 }) simText += FormattableString.Invariant($" | {second.Percentile(0.5):0.0} ms");
			simHealth = GradeSim(simSpeed);
		}

		var links = net?.LinkStats();
		int players = links?.Count ?? 0;
		double worstRtt = -1;
		long totalRx = 0, totalTx = 0, worstQueue = 0;
		if (links != null)
		{
			foreach (var (_, stats) in links)
			{
				if (stats.LastRttMs > worstRtt) worstRtt = stats.LastRttMs;
				SumTraffic(stats, out long rx, out long tx);
				totalRx += rx;
				totalTx += tx;
				long q = stats.BulkQueuedBytes + stats.LinkPendingBytes;
				if (q > worstQueue) worstQueue = q;
			}
		}
		var (rxRate, txRate) = RecordRates(now, totalRx, totalTx);

		string linkText = players == 0
			? "0 players"
			: worstRtt >= 0
				? FormattableString.Invariant($"{players} {(players == 1 ? "player" : "players")} | worst {worstRtt:0} ms")
				: FormattableString.Invariant($"{players} {(players == 1 ? "player" : "players")}");
		Health linkHealth = players == 0 ? Health.Good : GradeLink(worstRtt, 0, 0);

		string trafficText = FormattableString.Invariant($"rx {FormatRate(rxRate)}  tx {FormatRate(txRate)}");
		string queueText = worstQueue >= 1024 ? "q " + FormatBytes(worstQueue) : "";
		Health queueHealth = worstQueue >= 256 * 1024 ? Health.Warn : Health.Good;

		Health overall = Worst(simHealth, Worst(linkHealth, queueHealth));
		return new Snapshot(simText, simHealth, "HOST", linkText, linkHealth, trafficText, "", Health.Good, queueText, queueHealth, "", overall);
	}

	private static double SampleHostSim(Keen.Game2.GameAppComponent app, long now)
	{
		var clock = app.ServerSession()?.SessionComponents?.TryGet<GameTimeSessionComponent>();
		if (clock == null) return -1;
		double serverS = clock.FrameTime.TotalSeconds;
		if (_hostSimCount > 0)
		{
			var prev = HostSimSamples[(_hostSimHead + HostSimWindow - 1) % HostSimWindow];
			if (serverS < prev.ServerS || now <= prev.Ms) _hostSimCount = _hostSimHead = 0;
		}
		HostSimSamples[_hostSimHead] = (now, serverS);
		_hostSimHead = (_hostSimHead + 1) % HostSimWindow;
		if (_hostSimCount < HostSimWindow) _hostSimCount++;
		if (_hostSimCount < 2) return -1;
		var oldest = HostSimSamples[_hostSimCount < HostSimWindow ? 0 : _hostSimHead];
		double wallS = (now - oldest.Ms) / 1000.0;
		return wallS >= 0.4 ? Math.Clamp((serverS - oldest.ServerS) / wallS, 0.0, 2.0) : -1;
	}

	private static void SumTraffic(PeerStats stats, out long rxBytes, out long txBytes)
	{
		rxBytes = 0;
		txBytes = 0;
		if (stats.Channels == null) return;
		for (int i = 0; i < stats.Channels.Length; i++)
		{
			rxBytes += stats.Channels[i].BytesReceived;
			txBytes += stats.Channels[i].BytesSent;
		}
	}

	private static (double RxPerSec, double TxPerSec) RecordRates(long now, long rxBytes, long txBytes)
	{
		if (_rateCount > 0)
		{
			var prev = RateSamples[(_rateHead + RateWindow - 1) % RateWindow];
			if (rxBytes < prev.Rx || txBytes < prev.Tx || now <= prev.Ms) _rateCount = _rateHead = 0;
		}
		RateSamples[_rateHead] = (now, rxBytes, txBytes);
		_rateHead = (_rateHead + 1) % RateWindow;
		if (_rateCount < RateWindow) _rateCount++;
		if (_rateCount < 2) return (0, 0);
		var oldest = RateSamples[_rateCount < RateWindow ? 0 : _rateHead];
		double sec = (now - oldest.Ms) / 1000.0;
		return sec > 0 ? ((rxBytes - oldest.Rx) / sec, (txBytes - oldest.Tx) / sec) : (0, 0);
	}

	private static double RecordLoss(long acked, long lost)
	{
		if (_lossCount > 0)
		{
			var prev = LossSamples[(_lossHead + LossWindow - 1) % LossWindow];
			if (acked < prev.Acked || lost < prev.Lost) _lossCount = _lossHead = 0;
		}
		LossSamples[_lossHead] = (acked, lost);
		_lossHead = (_lossHead + 1) % LossWindow;
		if (_lossCount < LossWindow) _lossCount++;
		if (_lossCount < 2) return 0;
		var oldest = LossSamples[_lossCount < LossWindow ? 0 : _lossHead];
		long dAcked = acked - oldest.Acked;
		long dLost = lost - oldest.Lost;
		long total = dAcked + dLost;
		return total > 0 ? 100.0 * dLost / total : 0;
	}

	internal static Health GradeSim(double simSpeed) => simSpeed >= 0.90 ? Health.Good : simSpeed >= 0.70 ? Health.Warn : Health.Bad;

	internal static Health GradeLink(double rttMs, double lossPct, long pongAgeMs)
	{
		if (pongAgeMs >= PongBadMs || rttMs >= 180 || lossPct >= 5.0) return Health.Bad;
		if (pongAgeMs >= PongWarnMs || rttMs >= 80 || lossPct >= 2.0) return Health.Warn;
		return Health.Good;
	}

	internal static Health GradeClock(double errorMs)
	{
		double abs = Math.Abs(errorMs);
		return abs >= 1000 ? Health.Bad : abs >= 150 ? Health.Warn : Health.Good;
	}

	private static Health Worst(Health a, Health b) => (Health)Math.Max((byte)a, (byte)b);

	private static string FormatRate(double bytesPerSec) => bytesPerSec >= 1024 * 1024
		? FormattableString.Invariant($"{bytesPerSec / (1024 * 1024):0.0} MiB/s")
		: bytesPerSec >= 1024
			? FormattableString.Invariant($"{bytesPerSec / 1024:0.#} KiB/s")
			: FormattableString.Invariant($"{bytesPerSec:0} B/s");

	private static string FormatBytes(long bytes) => bytes >= 1024 * 1024
		? FormattableString.Invariant($"{bytes / (1024.0 * 1024.0):0.0} MiB")
		: FormattableString.Invariant($"{bytes / 1024.0:0.#} KiB");

	// --- UI layer (Avalonia UI thread only; constructed lazily in Layer() so game-thread Tick never creates Avalonia controls) ---

	private static ServerStatView _view;
	private static Snapshot _shown;

	/// <summary>A 1920x1080 click-through layer holding the shared status box in the top-right corner.</summary>
	internal static Control Layer()
	{
		_view ??= new ServerStatView();
		_shown = null;
		if (_view.Parent is Panel old) old.Children.Remove(_view);
		var frame = new Grid { Width = 1920, Height = 1080, IsHitTestVisible = false };
		frame.Children.Add(_view);
		return new Viewbox { Stretch = Stretch.Uniform, IsHitTestVisible = false, Child = frame };
	}

	/// <summary>UI thread, called from ChatHudScreen's periodic refresh.</summary>
	internal static void RefreshView()
	{
		if (_view == null) return;
		if (!_enabled)
		{
			if (_view.IsVisible) { _view.IsVisible = false; _shown = null; }
			return;
		}
		var snap = _snapshot;
		if (snap == null)
		{
			if (_view.IsVisible) { _view.IsVisible = false; _shown = null; }
			return;
		}
		if (ReferenceEquals(snap, _shown) && _view.IsVisible) return;
		_shown = snap;
		_view.Apply(snap);
		_view.IsVisible = true;
	}
}

internal sealed class ServerStatView : Grid
{
	private static readonly IBrush Backdrop = new SolidColorBrush(Color.FromArgb(0xA4, 0x0C, 0x10, 0x16));
	private static readonly IBrush LabelBrush = new SolidColorBrush(Color.FromRgb(165, 178, 195));
	private static readonly IBrush NeutralBrush = new SolidColorBrush(Color.FromRgb(215, 222, 232));
	private static readonly IBrush GoodBrush = new SolidColorBrush(Color.FromRgb(95, 220, 120));
	private static readonly IBrush WarnBrush = new SolidColorBrush(Color.FromRgb(255, 195, 55));
	private static readonly IBrush BadBrush = new SolidColorBrush(Color.FromRgb(255, 85, 75));

	private readonly Rectangle _accent = new() { Width = 4, VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Left, Fill = NeutralBrush };
	private readonly TextBlock _linkLabel;
	private readonly TextBlock _simValue, _linkValue;
	private readonly TextBlock _trafficValue, _clockSep, _clockValue, _queueSep, _queueValue, _bufValue;

	public ServerStatView()
	{
		IsHitTestVisible = false;
		IsVisible = false;
		// Top-right, clear of the top ping compass (ends at y 54), bottom-left chat/suit HUD, and top-left F11 stats.
		HorizontalAlignment = HorizontalAlignment.Right;
		VerticalAlignment = VerticalAlignment.Top;
		Margin = new Thickness(0, 60, 20, 0);

		var table = new Grid
		{
			ColumnDefinitions = new ColumnDefinitions("44,Auto"),
			RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
			Margin = new Thickness(12, 6, 12, 6)
		};

		var simLabel = Label("SIM", 0);
		_linkLabel = Label("LINK", 1);
		var netLabel = Label("NET", 2);

		_simValue = Value(0, bold: true);
		_linkValue = Value(1);

		_trafficValue = Segment();
		_clockSep = Segment(" | ");
		_clockValue = Segment();
		_queueSep = Segment(" | ");
		_queueValue = Segment();
		_bufValue = Segment();
		var netRow = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 1, 0, 1)
		};
		netRow.Children.Add(_trafficValue);
		netRow.Children.Add(_clockSep);
		netRow.Children.Add(_clockValue);
		netRow.Children.Add(_queueSep);
		netRow.Children.Add(_queueValue);
		netRow.Children.Add(_bufValue);
		Grid.SetRow(netRow, 2);
		Grid.SetColumn(netRow, 1);

		table.Children.Add(simLabel); table.Children.Add(_simValue);
		table.Children.Add(_linkLabel); table.Children.Add(_linkValue);
		table.Children.Add(netLabel); table.Children.Add(netRow);

		Children.Add(new Border { Background = Backdrop });
		Children.Add(_accent);
		Children.Add(table);
	}

	private static TextBlock Label(string text, int row)
	{
		var block = new TextBlock
		{
			Text = text,
			FontSize = 13,
			FontWeight = FontWeight.Bold,
			Foreground = LabelBrush,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 1, 6, 1)
		};
		Grid.SetRow(block, row);
		Grid.SetColumn(block, 0);
		return block;
	}

	private static TextBlock Value(int row, bool bold = false)
	{
		var block = new TextBlock
		{
			FontSize = 14,
			FontWeight = bold ? FontWeight.Bold : FontWeight.Normal,
			Foreground = NeutralBrush,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 1, 0, 1)
		};
		Grid.SetRow(block, row);
		Grid.SetColumn(block, 1);
		return block;
	}

	private static TextBlock Segment(string text = "") => new()
	{
		Text = text,
		FontSize = 14,
		FontWeight = FontWeight.Normal,
		Foreground = NeutralBrush,
		VerticalAlignment = VerticalAlignment.Center
	};

	internal void Apply(ServerStatHud.Snapshot snap)
	{
		_accent.Fill = BrushFor(snap.Overall);
		_simValue.Text = snap.SimText;
		_simValue.Foreground = BrushFor(snap.SimHealth);
		_linkLabel.Text = snap.LinkLabel;
		_linkValue.Text = snap.LinkText;
		_linkValue.Foreground = BrushFor(snap.LinkHealth);

		_trafficValue.Text = snap.TrafficText;

		bool hasClock = snap.ClockText.Length > 0;
		_clockSep.IsVisible = hasClock;
		_clockValue.IsVisible = hasClock;
		if (hasClock)
		{
			_clockValue.Text = snap.ClockText;
			_clockValue.Foreground = snap.ClockHealth == ServerStatHud.Health.Good ? NeutralBrush : BrushFor(snap.ClockHealth);
		}

		bool hasQueue = snap.QueueText.Length > 0;
		_queueSep.IsVisible = hasQueue;
		_queueValue.IsVisible = hasQueue;
		if (hasQueue)
		{
			_queueValue.Text = snap.QueueText;
			_queueValue.Foreground = snap.QueueHealth == ServerStatHud.Health.Good ? NeutralBrush : BrushFor(snap.QueueHealth);
		}

		bool hasBuf = snap.BufText.Length > 0;
		_bufValue.IsVisible = hasBuf;
		if (hasBuf) _bufValue.Text = snap.BufText;
	}

	private static IBrush BrushFor(ServerStatHud.Health health) => health switch
	{
		ServerStatHud.Health.Good => GoodBrush,
		ServerStatHud.Health.Warn => WarnBrush,
		ServerStatHud.Health.Bad => BadBrush,
		_ => NeutralBrush,
	};
}
