using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Y51_SE2Online.Engine;

/// <summary>
/// One peer's outbound entity data for the engine transport. The game re-sends many data types every server frame
/// whether they changed or not (wind, thrust limits, physics state): the newest value per entity and type within a
/// dispatch is all that goes, a value equal to the last one this peer got is not sent again, and types the
/// <see cref="Rates"/> list as cosmetic go at most at their rate with the newest value always delivered in the end.
/// Removals keep their place: a value set after a removal in the same frame is sent after it.
/// </summary>
internal sealed class DataLane
{
	public enum Kind : byte { Set, Remove, SampledSet, SampledRemove, Dropped }

	public struct Op
	{
		public Kind Kind;
		public uint NetId;
		public ushort Key;
		public byte[]? Bytes;
	}

	private struct Entry
	{
		public byte[] LastSent;
		public byte[] DeferredBytes;
		public long NextAllowed;
		public long DeferredDueMs;
		public int Rate;
		// 1-based index into _ops (0 = none), so default(Entry) starts without a pending op.
		public int PendingIndex;
		public bool PendingRemoved;
		public bool DeferredSampled;
		public bool HasDeferred;
	}

	private readonly List<Op> _ops = new();
	private readonly Dictionary<ulong, Entry> _entries = new();
	private readonly HashSet<ulong> _deferredKeys = new();
	private readonly List<ulong> _dueDeferred = new();
	private readonly List<ulong> _touchedKeys = new();
	// The keys each entity has had a value of, so forgetting one entity touches only its own entries.
	private readonly Dictionary<uint, HashSet<ushort>> _keysOf = new();

	/// <summary>Minimum milliseconds between values of one entity for a type key; absent = every dispatch.</summary>
	public readonly Dictionary<ushort, int> Rates = new();

	public long Coalesced, Unchanged, Deferred;

	/// <summary>Test rig (-y51online:lane:raw): every value goes as the game hands it over, for before/after measurements.</summary>
	public bool Raw;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static ulong Pack(uint netId, ushort key) => ((ulong)netId << 16) | key;

	private void TrackKey(uint netId, ushort key)
	{
		if (!_keysOf.TryGetValue(netId, out var keys)) _keysOf[netId] = keys = new HashSet<ushort>();
		keys.Add(key);
	}

	/// <param name="rateMs">Minimum milliseconds since this entity's last value of this type, overriding <see cref="Rates"/>
	/// (0: every dispatch); -1 uses <see cref="Rates"/>.</param>
	public void Set(uint netId, ushort key, ReadOnlySpan<byte> bytes, bool sampled, long now, int rateMs = -1, bool exact = false)
	{
		if (Raw || exact)
		{
			_ops.Add(new Op { Kind = sampled ? Kind.SampledSet : Kind.Set, NetId = netId, Key = key, Bytes = bytes.ToArray() });
			return;
		}
		int rate = rateMs >= 0 ? rateMs : Rates.GetValueOrDefault(key);
		ulong id = Pack(netId, key);
		ref Entry e = ref CollectionsMarshal.GetValueRefOrAddDefault(_entries, id, out bool exists);
		if (!exists) TrackKey(netId, key);
		e.Rate = rate;
		// Fast path: unchanged values that have no pending set, removal or deferred update skip heap allocation entirely.
		if (e.PendingIndex == 0 && !e.HasDeferred && !e.PendingRemoved
			&& e.LastSent != null && e.LastSent.AsSpan().SequenceEqual(bytes))
		{
			Unchanged++;
			return;
		}
		if (rate > 0 && e.NextAllowed > 0 && now < e.NextAllowed)
		{
			if (e.HasDeferred)
			{
				Coalesced++;
				if (e.DeferredBytes != null && e.DeferredBytes.Length == bytes.Length) bytes.CopyTo(e.DeferredBytes);
				else e.DeferredBytes = bytes.ToArray();
				e.DeferredSampled = sampled;
				e.DeferredDueMs = e.NextAllowed;
			}
			else
			{
				Deferred++;
				e.HasDeferred = true;
				e.DeferredSampled = sampled;
				e.DeferredDueMs = e.NextAllowed;
				if (e.DeferredBytes != null && e.DeferredBytes.Length == bytes.Length) bytes.CopyTo(e.DeferredBytes);
				else e.DeferredBytes = bytes.ToArray();
				_deferredKeys.Add(id);
			}
			return;
		}
		// An older value still waiting must not follow this one.
		if (e.HasDeferred)
		{
			e.HasDeferred = false;
			_deferredKeys.Remove(id);
		}
		Enqueue(ref e, id, netId, key, bytes, sampled);
	}

	private void Enqueue(ref Entry e, ulong id, uint netId, ushort key, ReadOnlySpan<byte> bytes, bool sampled)
	{
		Kind kind = sampled ? Kind.SampledSet : Kind.Set;
		if (e.PendingIndex > 0 && _ops[e.PendingIndex - 1].Kind == kind)
		{
			int at = e.PendingIndex - 1;
			var op = _ops[at];
			if (op.Bytes != null && op.Bytes.Length == bytes.Length) bytes.CopyTo(op.Bytes);
			else op.Bytes = bytes.ToArray();
			_ops[at] = op;
			Coalesced++;
			return;
		}
		if (e.PendingIndex == 0 && !e.PendingRemoved) _touchedKeys.Add(id);
		e.PendingIndex = _ops.Count + 1;
		_ops.Add(new Op { Kind = kind, NetId = netId, Key = key, Bytes = bytes.ToArray() });
	}

	private void EnqueueOwned(ref Entry e, ulong id, uint netId, ushort key, byte[] bytes, bool sampled)
	{
		Kind kind = sampled ? Kind.SampledSet : Kind.Set;
		if (e.PendingIndex > 0 && _ops[e.PendingIndex - 1].Kind == kind)
		{
			int at = e.PendingIndex - 1;
			var op = _ops[at];
			op.Bytes = bytes;
			_ops[at] = op;
			Coalesced++;
			return;
		}
		if (e.PendingIndex == 0 && !e.PendingRemoved) _touchedKeys.Add(id);
		e.PendingIndex = _ops.Count + 1;
		_ops.Add(new Op { Kind = kind, NetId = netId, Key = key, Bytes = bytes });
	}

	public void Remove(uint netId, ushort key, bool sampled)
	{
		ulong id = Pack(netId, key);
		ref Entry e = ref CollectionsMarshal.GetValueRefOrAddDefault(_entries, id, out bool exists);
		if (!exists) TrackKey(netId, key);
		// A value set earlier in this dispatch and removed again never needs to go.
		if (e.PendingIndex > 0)
		{
			int at = e.PendingIndex - 1;
			var dropped = _ops[at];
			dropped.Kind = Kind.Dropped;
			_ops[at] = dropped;
			e.PendingIndex = 0;
		}
		else if (!e.PendingRemoved)
		{
			_touchedKeys.Add(id);
		}
		if (e.HasDeferred)
		{
			e.HasDeferred = false;
			_deferredKeys.Remove(id);
		}
		e.PendingRemoved = true;
		_ops.Add(new Op { Kind = sampled ? Kind.SampledRemove : Kind.Remove, NetId = netId, Key = key });
	}

	/// <summary>This dispatch's operations in order, after due deferred values, skipping values the peer already has.</summary>
	public void Drain(long now, List<Op> output)
	{
		if (_deferredKeys.Count > 0)
		{
			_dueDeferred.Clear();
			foreach (ulong id in _deferredKeys)
			{
				ref Entry de = ref CollectionsMarshal.GetValueRefOrNullRef(_entries, id);
				if (!Unsafe.IsNullRef(ref de) && de.HasDeferred && now >= de.DeferredDueMs) _dueDeferred.Add(id);
			}
			foreach (ulong id in _dueDeferred)
			{
				_deferredKeys.Remove(id);
				ref Entry de = ref CollectionsMarshal.GetValueRefOrNullRef(_entries, id);
				if (Unsafe.IsNullRef(ref de) || !de.HasDeferred) continue;
				de.HasDeferred = false;
				byte[] bytes = de.DeferredBytes;
				de.DeferredBytes = null;
				if (bytes != null) EnqueueOwned(ref de, id, (uint)(id >> 16), (ushort)id, bytes, de.DeferredSampled);
			}
		}
		foreach (var op in _ops)
		{
			if (op.Kind == Kind.Dropped) continue;
			if (Raw) { output.Add(op); continue; }
			ulong id = Pack(op.NetId, op.Key);
			ref Entry e = ref CollectionsMarshal.GetValueRefOrAddDefault(_entries, id, out bool exists);
			if (!exists) TrackKey(op.NetId, op.Key);
			if (op.Kind is Kind.Set or Kind.SampledSet)
			{
				if (e.LastSent != null && e.LastSent.AsSpan().SequenceEqual(op.Bytes)) { Unchanged++; continue; }
				e.LastSent = op.Bytes;
				e.NextAllowed = e.Rate > 0 ? now + e.Rate : 0;
			}
			else
			{
				e.LastSent = null;
				e.NextAllowed = 0;
			}
			output.Add(op);
		}
		for (int i = 0; i < _touchedKeys.Count; i++)
		{
			ref Entry e = ref CollectionsMarshal.GetValueRefOrNullRef(_entries, _touchedKeys[i]);
			if (!Unsafe.IsNullRef(ref e))
			{
				e.PendingIndex = 0;
				e.PendingRemoved = false;
			}
		}
		_touchedKeys.Clear();
		_ops.Clear();
	}

	/// <summary>An entity this peer no longer has: forget what it was sent.</summary>
	public void Forget(uint netId)
	{
		if (!_keysOf.Remove(netId, out var keys)) return;
		foreach (ushort key in keys)
		{
			ulong id = Pack(netId, key);
			_entries.Remove(id);
			_deferredKeys.Remove(id);
		}
	}
}
