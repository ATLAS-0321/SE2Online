namespace Y51_SE2Online.Core;

internal enum SessionKind
{
	/// <summary>A player hosting from the game, or a player who joined through the game's invite or join code: the game's 4.2 co-op netcode.</summary>
	Coop,
	/// <summary>SE2 Online's dedicated server: SE2 Online's own netcode.</summary>
	Dedicated,
	/// <summary>A player who joined a dedicated server through SE2 Online's browser or an IP: SE2 Online's own netcode.</summary>
	DedicatedClient
}

/// <summary>Which netcode the running session uses (user decision 2026-12-01): picked by how the player joined, one DLL for both.</summary>
internal static class NetMode
{
	private static volatile int _kind;

	public static SessionKind Kind
	{
		get => (SessionKind)_kind;
		set
		{
			if ((int)value == _kind) return;
			GameLog.Instance.Info($"netcode: {(SessionKind)_kind} -> {value}");
			_kind = (int)value;
		}
	}

	/// <summary>SE2 Online's own netcode runs this session; the game's networking stays off (KeenOff).</summary>
	public static bool Own => Kind != SessionKind.Coop;
}
