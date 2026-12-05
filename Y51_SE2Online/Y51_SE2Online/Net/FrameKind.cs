namespace Y51_SE2Online.Net;

public enum FrameKind : byte
{
	Hello = 1,
	Ping = 2,
	Pong = 3,
	Bye = 4,
	Ack = 5,
	/// <summary>Host's signature over the player's Hello challenge (BuildSeal).</summary>
	Proof = 6,
	Data = 16,
	Fragment = 17
}
