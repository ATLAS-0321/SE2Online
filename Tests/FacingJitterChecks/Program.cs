using System.Numerics;
using System.Runtime.CompilerServices;
using Y51_SE2Online.Sync;

// Facing under jitter: plays 60 s of seeded mouse turning on the ground through SE2 Online's own server input buffer
// (Sync.OwnInputBuffer, adaptive, paced, as the server builds it) and the player's facing correction
// (Sync.OwnCorrection, soft, as the player's game builds it), over a network and a server rate per scenario, each run
// twice: acks of guessed ticks sent (as before) and held for up to 1 s (-y51online:guessacks, as OwnMotion.ServerTick).
// Ground yaw is applied as Keen's CharacterMovementComponent.ApplyControlData does (orientation *= rotation about Up by
// -ControlData.Rotation.Y), on both sides.
// Columns: ease ticks / eased deg (the player's view eased toward the server's facing), flutters (an easing followed by
// one the other way within 0.5 s), max/mean off (the view against where the mouse put it), server drift (the server's
// facing against the mouse's total at the end: turn lost or applied twice), ack gap (the longest the player's game went
// without an ack; its fallback starts at 1500 ms), stuck ms / fallbacks (the longest time inputs kept arriving but none
// was applied as real, and how often that passed the server's 1 s watchdog, which hands the player to Keen's movement).
// Not modelled: Keen's physics (yaw only), the player's game skipping a tick when the server asks (Freeze/Thaw), and
// the server waiting for input while it catches up.
// Usage: dotnet run --project Tests/FacingJitterChecks -c Release
//   FACING_TRACE=<run number> prints that run every 250 ms and each change of the server drift;
//   FACING_EVENTS_FROM=<seq> adds the input packets and server ticks around that input.

var mouse = MouseScript.Seeded(7, seconds: 60);
var scenarios = new (string Name, Func<Link> Up, Func<Link> Down, double ServerHz)[]
{
	("steady 30 ms ping, server 60 ticks/s", () => Link.Steady(15), () => Link.Steady(15), 60),
	("jittery (stalls 0.15-1.2 s), server 60 ticks/s", () => Link.Jittery(15, seed: 11), () => Link.Jittery(15, seed: 12), 60),
	("steady 30 ms ping, server 54 ticks/s", () => Link.Steady(15), () => Link.Steady(15), 54),
	("jittery, server 54 ticks/s", () => Link.Jittery(15, seed: 11), () => Link.Jittery(15, seed: 12), 54),
	("jittery but in order, server 60 ticks/s", () => Link.Jittery(15, seed: 11).InOrder(), () => Link.Jittery(15, seed: 12).InOrder(), 60),
	("one 1.4 s upstream stall, server 60 ticks/s", () => Link.OneStall(15, 1400), () => Link.Steady(15), 60),
	("one 2.5 s upstream stall, server 60 ticks/s", () => Link.OneStall(15, 2500), () => Link.Steady(15), 60),
	("one 2.5 s upstream stall, server 40 ticks/s", () => Link.OneStall(15, 2500), () => Link.Steady(15), 40),
	("same network, server 60.05 ticks/s", () => Link.Steady(0.5), () => Link.Steady(0.5), 60.05),
	("same network, server 60.2 ticks/s", () => Link.Steady(0.5), () => Link.Steady(0.5), 60.2),
	("same network, jitter, server 60.05 ticks/s", () => Link.Jittery(0.5, seed: 11), () => Link.Jittery(0.5, seed: 12), 60.05),
	("10% packet loss both ways, server 60 ticks/s", () => Link.Steady(15).Lossy(0.10), () => Link.Steady(15).Lossy(0.10), 60),
	("30% packet loss both ways, server 60 ticks/s", () => Link.Steady(15).Lossy(0.30), () => Link.Steady(15).Lossy(0.30), 60),
};

Console.WriteLine($"{"run",-48} {"guessed",7} {"late",5} {"rewound",7} {"merged",6} | {"ease ticks",10} {"eased deg",9} {"flutters",8} {"max off",7} {"mean off",8} {"server drift",12} {"ack gap ms",10} {"stuck ms",8} {"fallbacks",9}");
int traced = int.TryParse(Environment.GetEnvironmentVariable("FACING_TRACE"), out int n) ? n : 0, run = 0;
foreach (var s in scenarios)
foreach (bool hold in new[] { false, true })
{
	var sim = new TurnSimulation(mouse, s.Up(), s.Down(), s.ServerHz) { Trace = ++run == traced, HoldGuessAcks = hold };
	var r = sim.Run();
	string name = hold ? $"  + guessed acks held ({r.Held} held)" : s.Name;
	Console.WriteLine($"{name,-48} {r.Guessed,7} {r.Late,5} {r.Rewound,7} {r.Merged,6} | {r.EaseTicks,10} {r.EasedDegrees,9:0.0} {r.Flutters,8} {r.MaxOffDegrees,7:0.00} {r.MeanOffDegrees,8:0.000} {r.ServerDriftDegrees,12:0.00} {r.MaxAckGapMs,10:0} {r.MaxStuckMs,8:0} {r.Fallbacks,9}");
}

/// <summary>Per client tick, the mouse yaw delta in radians: turns of varying speed and pauses.</summary>
internal sealed class MouseScript
{
	public readonly float[] Yaw;

	private MouseScript(float[] yaw) => Yaw = yaw;

	public static MouseScript Seeded(int seed, int seconds)
	{
		var rng = new Random(seed);
		var yaw = new float[seconds * 60];
		int i = 0;
		while (i < yaw.Length)
		{
			bool still = rng.NextDouble() < 0.35;
			int ticks = still ? rng.Next(5, 30) : rng.Next(8, 40);
			// 0.5-6 degrees a tick: a slow look around up to a quick flick (30-360 degrees a second).
			float rate = still ? 0 : (float)((rng.NextDouble() * 5.5 + 0.5) * (rng.Next(2) == 0 ? -1 : 1) * Math.PI / 180);
			for (int k = 0; k < ticks && i < yaw.Length; k++) yaw[i++] = rate;
		}
		return new MouseScript(yaw);
	}
}

/// <summary>One direction of the connection: when a packet sent at a time arrives, and whether it is lost.</summary>
internal sealed class Link
{
	private readonly double _oneWayMs;
	private readonly Random? _jitter;
	private readonly Random _loss = new(99);
	private readonly List<(double Start, double End)> _stalls = new();
	private double _lossShare, _lastArrival;
	private bool _inOrder;

	private Link(double oneWayMs, Random? jitter)
	{
		_oneWayMs = oneWayMs;
		_jitter = jitter;
	}

	public static Link Steady(double oneWayMs) => new(oneWayMs, null);

	/// <summary>Steady, with one stall of <paramref name="stallMs"/> at 10 s.</summary>
	public static Link OneStall(double oneWayMs, double stallMs)
	{
		var link = new Link(oneWayMs, null);
		link._stalls.Add((10000, 10000 + stallMs));
		return link;
	}

	/// <summary>A few ms of jitter per packet, and every 4-8 s a stall: everything sent during it arrives together when it
	/// ends (0.15, 0.25, 0.4 s, and one in eight 1.2 s, as the 1194 ms round trip in the player's log).</summary>
	public static Link Jittery(double oneWayMs, int seed)
	{
		var link = new Link(oneWayMs, new Random(seed));
		double[] lengths = { 150, 250, 400, 150, 250, 400, 250, 1200 };
		for (double t = 2000; t < 60000;)
		{
			double length = lengths[link._jitter!.Next(lengths.Length)];
			link._stalls.Add((t, t + length));
			t += length + 4000 + link._jitter.NextDouble() * 4000;
		}
		return link;
	}

	/// <summary>Packets never overtake each other (a later one arrives no earlier than the one before it).</summary>
	public Link InOrder() { _inOrder = true; return this; }

	/// <summary>Drops this share of packets.</summary>
	public Link Lossy(double share) { _lossShare = share; return this; }

	public bool Lost() => _lossShare > 0 && _loss.NextDouble() < _lossShare;

	public double Arrival(double sentMs)
	{
		double at = sentMs;
		foreach (var (start, end) in _stalls)
			if (sentMs >= start && sentMs < end) at = end;
		at += _oneWayMs + (_jitter == null ? 0 : _jitter.NextDouble() * 8);
		if (_inOrder) at = _lastArrival = Math.Max(at, _lastArrival);
		return at;
	}
}

internal sealed record TurnResult(long Guessed, long Late, long Rewound, long Merged, int Held, int EaseTicks, double EasedDegrees,
	int Flutters, double MaxOffDegrees, double MeanOffDegrees, double ServerDriftDegrees, double MaxAckGapMs, double MaxStuckMs, int Fallbacks);

/// <summary>The player's game and the server, ticking on one clock, with the links between them.</summary>
internal sealed class TurnSimulation
{
	private const double ClientMs = 1000.0 / 60, FlutterMs = 500;
	private const double HoldMs = 1000;
	private static readonly uint EventsFrom = uint.TryParse(Environment.GetEnvironmentVariable("FACING_EVENTS_FROM"), out uint from) ? from : 0;

	/// <summary>Print this run (FACING_TRACE).</summary>
	public bool Trace;

	/// <summary>The server holds acks of ticks resting on a guess, for up to <see cref="HoldMs"/> at a time (the fix).</summary>
	public bool HoldGuessAcks;

	private readonly MouseScript _mouse;
	private readonly Link _up, _down;
	private readonly double _serverMs;

	// Player's game.
	private readonly OwnCorrection _correction = new(soft: true);
	private readonly List<OwnInput> _recent = new();
	private Quaternion _view = Quaternion.Identity, _mouseOnly = Quaternion.Identity;
	private uint _seq;

	// Server.
	private readonly OwnInputBuffer _buffer = new(adaptive: true);
	private Quaternion _serverYaw = Quaternion.Identity;
	private bool _holding;
	private double _holdingSinceMs;
	private int _heldTotal;

	private readonly List<(double At, uint Newest, OwnInput[] NewestFirst)> _toServer = new();
	private readonly List<(double At, uint Ack, Quaternion Yaw)> _toPlayer = new();

	// Measurements (degrees about Up for the totals).
	private readonly Dictionary<uint, double> _mouseAtSeq = new();
	private int _easeTicks, _flutters, _offSamples, _lastEaseSign;
	private double _eased, _maxOff, _offSum, _lastEaseMs = double.NegativeInfinity;
	private double _mouseDeg, _viewDeg, _serverDeg, _serverDrift, _nextTraceMs, _lastAckMs = -1, _maxAckGapMs;
	// The server's own watchdog (OwnMotion.ServerTick, NoRealInputMs): inputs arriving but none applied as real for 1 s.
	private long _realSeen = -1;
	private double _realMs, _lastInputMs = double.NegativeInfinity, _maxStuckMs;
	private int _fallbacks;
	private bool _fellBack;

	public TurnSimulation(MouseScript mouse, Link up, Link down, double serverHz)
	{
		_mouse = mouse;
		_up = up;
		_down = down;
		_serverMs = 1000.0 / serverHz;
	}

	public TurnResult Run()
	{
		double nextClient = 0, nextServer = 5;
		int tick = 0;
		while (tick < _mouse.Yaw.Length)
		{
			if (nextClient <= nextServer)
			{
				PlayerTick(nextClient, _mouse.Yaw[tick++]);
				nextClient += ClientMs;
			}
			else
			{
				ServerTick(nextServer);
				nextServer += _serverMs;
			}
		}
		return new TurnResult(_buffer.Guessed, _buffer.Late, _buffer.Rewound, _buffer.Merged, _heldTotal, _easeTicks, _eased, _flutters, _maxOff,
			_offSamples == 0 ? 0 : _offSum / _offSamples, _serverDrift, _maxAckGapMs, _maxStuckMs, _fallbacks);
	}

	// As OwnMotion.ClientTick: the tick's input already turned the body; acks are measured, the prediction recorded, the
	// facing eased, the input sent.
	private void PlayerTick(double now, float mouseYaw)
	{
		var turnByMouse = Yaw(mouseYaw);
		_view *= turnByMouse;
		_mouseOnly *= turnByMouse;
		_mouseDeg -= mouseYaw * 180 / Math.PI;
		_viewDeg -= mouseYaw * 180 / Math.PI;
		var arrived = Due(_toPlayer, now);
		if (arrived.Count > 0)
		{
			if (_lastAckMs >= 0) _maxAckGapMs = Math.Max(_maxAckGapMs, now - _lastAckMs);
			_lastAckMs = now;
		}
		foreach (var ack in arrived)
			_correction.Measure(ack.Ack, 0, default, default, ack.Yaw, standing: false, steady: mouseYaw == 0);
		_correction.Record(++_seq, 0, default, default, _view);
		_mouseAtSeq[_seq] = _mouseDeg;
		var ease = _correction.StepTurn();
		if (!ease.IsIdentity)
		{
			_view = Quaternion.Normalize(ease * _view);
			double signed = SignedYawDegrees(ease);
			int sign = Math.Sign(signed);
			if (sign != 0 && _lastEaseSign != 0 && sign != _lastEaseSign && now - _lastEaseMs <= FlutterMs) _flutters++;
			if (sign != 0) { _lastEaseSign = sign; _lastEaseMs = now; }
			_easeTicks++;
			_eased += Math.Abs(signed);
			_viewDeg += signed;
		}
		double off = Math.Abs(SignedYawDegrees(Quaternion.Normalize(_view * Quaternion.Conjugate(_mouseOnly))));
		_maxOff = Math.Max(_maxOff, off);
		_offSum += off;
		_offSamples++;
		if (Trace && now >= _nextTraceMs)
		{
			_nextTraceMs = now + 250;
			Console.WriteLine($"  t={now / 1000,6:0.00}s seq={_seq,5} ack={_correction.NewestAck,5} mouse={_mouseDeg,9:0.0} view={_viewDeg,9:0.0} server={_serverDeg,9:0.0} view-mouse={_viewDeg - _mouseDeg,7:0.0} depth={_buffer.Depth,3}");
		}
		_recent.Insert(0, new OwnInput(Vector3.Zero, new Vector3(0, mouseYaw, 0), false, false, false));
		if (_recent.Count > OwnInputs.Redundancy) _recent.RemoveAt(_recent.Count - 1);
		if (!_up.Lost()) _toServer.Add((_up.Arrival(now), _seq, _recent.ToArray()));
	}

	// As OwnMotion.ServerTick for a walking player whose game is paced.
	private void ServerTick(double now)
	{
		bool events = Trace && EventsFrom != 0;
		foreach (var packet in Due(_toServer, now))
		{
			if (events && packet.Newest >= EventsFrom && packet.Newest - 5 <= EventsFrom + 25)
				Console.WriteLine($"    t={now / 1000:0.000} packet {packet.Newest - 5}..{packet.Newest} arrives; late {_buffer.Late} rewound {_buffer.Rewound}");
			for (int i = packet.NewestFirst.Length - 1; i >= 0; i--) _buffer.Offer(packet.Newest - (uint)i, packet.NewestFirst[i]);
			_lastInputMs = now;
		}
		if (_buffer.Real != _realSeen) { _realSeen = _buffer.Real; _realMs = now; _fellBack = false; }
		else if (now - _lastInputMs < 250)
		{
			_maxStuckMs = Math.Max(_maxStuckMs, now - _realMs);
			if (now - _realMs > 1000 && !_fellBack) { _fallbacks++; _fellBack = true; }
		}
		long guessedBefore = _buffer.Guessed;
		if (_buffer.Take(resting: false, speed: 4, paced: true) is not { } take) return;
		bool provisional = _buffer.Provisional;
		if (events && take.Ack >= EventsFrom && take.Ack <= EventsFrom + 25)
			Console.WriteLine($"    t={now / 1000:0.000} server applies ack {take.Ack}: turn {-take.Input.Rotation.Y * 180 / Math.PI:0.00} deg{(_buffer.Guessed > guessedBefore ? " (GUESS)" : "")}, depth {_buffer.Depth}");
		_serverYaw = Quaternion.Normalize(_serverYaw * Yaw(take.Input.Rotation.Y));
		_serverDeg -= take.Input.Rotation.Y * 180 / Math.PI;
		// The server's facing after an input against the mouse's total after the same input: equal unless turn was lost.
		if (_mouseAtSeq.TryGetValue(take.Ack, out double mouseThen))
		{
			double drift = _serverDeg - mouseThen;
			if (Trace && Math.Abs(drift - _serverDrift) > 0.01)
				Console.WriteLine($"  DRIFT t={now / 1000,6:0.00}s ack={take.Ack} server-mouse {_serverDrift:0.00} -> {drift:0.00} (guessed {_buffer.Guessed} late {_buffer.Late} rewound {_buffer.Rewound} merged {_buffer.Merged} depth {_buffer.Depth})");
			_serverDrift = drift;
		}
		// As the server's ack (OwnMotion.ServerTick): held while the pose rests on an unsettled guess, for up to HoldMs.
		if (HoldGuessAcks && provisional && (!_holding || now - _holdingSinceMs < HoldMs))
		{
			if (!_holding) { _holding = true; _holdingSinceMs = now; }
			_heldTotal++;
			return;
		}
		if (!provisional) _holding = false;
		if (!_down.Lost()) _toPlayer.Add((_down.Arrival(now), take.Ack, _serverYaw));
	}

	private static Quaternion Yaw(float rotationY) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, -rotationY);

	private static List<T> Due<T>(List<T> queue, double now) where T : struct, ITuple
	{
		var due = queue.Where(e => (double)e[0]! <= now).OrderBy(e => (double)e[0]!).ToList();
		queue.RemoveAll(e => (double)e[0]! <= now);
		return due;
	}

	private static double SignedYawDegrees(Quaternion q)
	{
		if (q.W < 0) q = Quaternion.Negate(q);
		return 2 * Math.Atan2(q.Y, q.W) * 180 / Math.PI;
	}
}
