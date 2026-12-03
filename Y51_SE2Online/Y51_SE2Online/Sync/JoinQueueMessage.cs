using System;
using System.Buffers.Binary;

namespace Y51_SE2Online.Sync;

/// <summary>
/// Two-way lightweight join queue reservation message:
/// - Client -> Server: 1-byte request ([SyncMsg.JoinQueue]) sent after mod prep while still at the menu.
/// - Server -> Client: 5-byte status ([SyncMsg.JoinQueue, pos_u16, total_u16]); Position 0 means the slot is granted.
/// </summary>
public static class JoinQueueMessage
{
	public const int WireSize = 5;

	public static byte[] Request() => new[] { (byte)SyncMsg.JoinQueue };

	public static bool IsRequest(ReadOnlySpan<byte> data) => data.Length == 1 && data[0] == (byte)SyncMsg.JoinQueue;

	public static byte[] Encode(int position, int total)
	{
		byte[] buf = new byte[WireSize];
		buf[0] = (byte)SyncMsg.JoinQueue;
		BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(1, 2), (ushort)Math.Clamp(position, 0, ushort.MaxValue));
		BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(3, 2), (ushort)Math.Clamp(total, 0, ushort.MaxValue));
		return buf;
	}

	public static (int Position, int Total) Decode(ReadOnlySpan<byte> data)
	{
		if (data.Length < WireSize || data[0] != (byte)SyncMsg.JoinQueue)
			throw new ArgumentOutOfRangeException(nameof(data), "malformed JoinQueue message");
		return (BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(1, 2)), BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(3, 2)));
	}
}
