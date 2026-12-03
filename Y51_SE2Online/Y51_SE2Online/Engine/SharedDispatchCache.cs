using System;
using System.Collections.Generic;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Multiplayer;
using Keen.VRage.Multiplayer.Replications;
using Keen.VRage.Multiplayer.Replications.DataOffloading;
using Keen.VRage.Multiplayer.Replications.FailureStrategies;

namespace Y51_SE2Online.Engine;

/// <summary>
/// Per-tick server cache for serialized per-peer state-signal chunks and story moves.
/// When several peers receive the exact same state signals (after SignalDedupe) or the exact same story move
/// (such as SyncMarkerPositions, ReplicateMemberChanged, or ReplicateCollectionChanged) in one tick, the archive is
/// serialized once and its bytes plus any recorded blobs (SharedBlobs) are replayed to every matching peer.
/// Cleared at the end of every tick in Y51PeerTransport.EndSharedFrame(). Scene thread only.
/// </summary>
internal static class SharedDispatchCache
{
	public const int MaxStateSignals = 256;
	private const int MaxStateEntries = 8;
	private const int MaxStoryEntries = 64;

	private readonly struct StateEntry(OwnSignal[] signals, byte[] bytes, List<(ReplicatedDataOffloadingServerSessionComponent, Blob)> blobs)
	{
		public readonly OwnSignal[] Signals = signals;
		public readonly byte[] Bytes = bytes;
		public readonly List<(ReplicatedDataOffloadingServerSessionComponent, Blob)> Blobs = blobs;
	}

	private readonly struct StoryEntry(OwnStoryMove move, byte[] bytes, List<(ReplicatedDataOffloadingServerSessionComponent, Blob)> blobs)
	{
		public readonly OwnStoryMove Move = move;
		public readonly byte[] Bytes = bytes;
		public readonly List<(ReplicatedDataOffloadingServerSessionComponent, Blob)> Blobs = blobs;
	}

	private static readonly List<StateEntry> StateEntries = new(MaxStateEntries);
	private static readonly List<StoryEntry> StoryEntries = new(MaxStoryEntries);

	public static long StateHits, StoryHits;

	public static void Clear()
	{
		if (StateEntries.Count > 0) StateEntries.Clear();
		if (StoryEntries.Count > 0) StoryEntries.Clear();
	}

	public static byte[] TryGetState(List<OwnSignal> units, ClientId client)
	{
		int count = units.Count;
		if (count == 0 || count > MaxStateSignals) return null;
		for (int i = 0; i < StateEntries.Count; i++)
		{
			var cached = StateEntries[i].Signals;
			if (cached.Length != count) continue;
			bool match = true;
			for (int j = 0; j < count; j++)
			{
				if (!ReferenceEquals(cached[j], units[j])) { match = false; break; }
			}
			if (!match) continue;
			SharedBlobs.Replay(StateEntries[i].Blobs, client);
			StateHits++;
			return StateEntries[i].Bytes;
		}
		return null;
	}

	public static void StoreState(List<OwnSignal> units, byte[] bytes, List<(ReplicatedDataOffloadingServerSessionComponent, Blob)> blobs)
	{
		if (units.Count == 0 || units.Count > MaxStateSignals || StateEntries.Count >= MaxStateEntries) return;
		StateEntries.Add(new StateEntry(units.ToArray(), bytes, blobs));
	}

	public static byte[] TryGetStory(OwnStoryMove move, ClientId client)
	{
		for (int i = 0; i < StoryEntries.Count; i++)
		{
			if (!MovesMatch(StoryEntries[i].Move, move)) continue;
			SharedBlobs.Replay(StoryEntries[i].Blobs, client);
			StoryHits++;
			return StoryEntries[i].Bytes;
		}
		return null;
	}

	public static void StoreStory(OwnStoryMove move, byte[] bytes, List<(ReplicatedDataOffloadingServerSessionComponent, Blob)> blobs)
	{
		if (StoryEntries.Count >= MaxStoryEntries) return;
		StoryEntries.Add(new StoryEntry(move, bytes, blobs));
	}

	private static bool MovesMatch(OwnStoryMove a, OwnStoryMove b)
	{
		if (a.State != b.State || a.Fields.Count != b.Fields.Count) return false;
		if (!ReferenceEquals(a.TypeName, b.TypeName) && !string.Equals(a.TypeName, b.TypeName, StringComparison.Ordinal)) return false;
		var fa = a.Fields;
		var fb = b.Fields;
		for (int i = 0; i < fa.Count; i++)
		{
			var xa = fa[i];
			var xb = fb[i];
			if (xa.Index != xb.Index || xa.Declared != xb.Declared || !ValuesEqual(xa.Value, xb.Value))
				return false;
		}
		return true;
	}

	private static bool ValuesEqual(object a, object b)
	{
		if (ReferenceEquals(a, b)) return true;
		if (a == null || b == null) return false;
		Type ta = a.GetType();
		if (ta != b.GetType()) return false;
		if (a is string sa) return string.Equals(sa, (string)b, StringComparison.Ordinal);
		if (ta.IsPrimitive || ta.IsEnum) return a.Equals(b);
		if (a is ReplicatedObjectRef ra) return ReferenceEquals(ra.Value, ((ReplicatedObjectRef)b).Value);
		if (a is ReplicatedCollectionRef rca) return ReferenceEquals(rca.Value, ((ReplicatedCollectionRef)b).Value);
		if (a is ReplicatedValue rva) return ValuesEqual(rva.Value, ((ReplicatedValue)b).Value);
		if (a is IReplicationFailureStrategy)
		{
			// 4.2 dropped ReplicationFailureStrategyHelpers; every wrapper still has IReplicationFailureStrategy<,>.Value.
			var value = ta.GetProperty("Value");
			return value != null && ValuesEqual(value.GetValue(a), value.GetValue(b));
		}
		return false;
	}
}
