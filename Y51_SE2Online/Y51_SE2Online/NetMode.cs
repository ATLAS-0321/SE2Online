namespace Y51_SE2Online;

internal enum SessionKind
{
	/// <summary>A player hosting from the game, or a player who joined through the game's invite or join code: the game's 4.2 co-op netcode.</summary>
	Coop,
	/// <summary>SE2 Online's dedicated server, on the game's own dedicated server netcode.</summary>
	Dedicated,
	/// <summary>A player who joined a dedicated server through SE2 Online's browser or an IP.</summary>
	DedicatedClient
}

/// <summary>What kind of session runs. Every kind rides the game's own netcode; SE2 Online's features ride its connection (KeenLink).</summary>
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
}
