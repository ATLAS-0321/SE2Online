namespace Y51_SE2Online.Net;

public readonly record struct PeerId(ulong Value)
{
	public override string ToString() => Value.ToString();
}
