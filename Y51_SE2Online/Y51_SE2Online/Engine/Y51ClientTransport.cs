using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.Library.Threading;
using Keen.VRage.Library.UI;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer;
using Keen.VRage.Multiplayer.NetworkStories;
using Keen.VRage.Multiplayer.Replications;
using Keen.VRage.Multiplayer.Replications.InProcess;
using Keen.VRage.Multiplayer.Transport;
using Y51_SE2Online.Core;
using Y51_SE2Online.Sync;
using KTask = Keen.VRage.Library.Threading.Task;

namespace Y51_SE2Online.Engine;

/// <summary>A joined player's side: SE2 Online's transport to the server in the game's replication.</summary>
[WithLifetimeAdapter(typeof(DefaultLifetimeAdapter))]
internal sealed class Y51ClientTransport : Y51PeerTransport, IClientPeerTransport
{
	private readonly ReplicationClientSessionComponent _client;
	private readonly Func<byte[], bool> _send;

	public long Creations, Destructions, Acks, SendFailures, BatchesUnreadable;

	// What a join's loading screen waits for (KeenNetcode/LoadReadiness.cs): batches still being built, entity batches built,
	// frames left waiting after an inbound job, and built entities the server still holds staged.
	private int _building;
	public long EntityBatchesBuilt;
	private readonly HashSet<Entity> _staged = new();
	// Serialize Entity create/destroy batches in arrival order so later Entity batches never build against uninitialized
	// stubs from an earlier Entity batch (non-Entity batches such as blobs stay concurrent so RequiredReplicationTasks
	// can finish without deadlocking).
	private bool _hasLastEntityOp;
	private KTask _lastEntityOp;

	public int Building => System.Threading.Volatile.Read(ref _building);

	public int FramesWaiting => FramesLeftAfterTake;

	/// <summary>Built entities still held staged by the server (StagingTag), after dropping the ones it released or removed.</summary>
	public int StagedWaiting()
	{
		lock (_staged)
		{
			_staged.RemoveWhere(e => SyncEngine.EngineCodec.IsDead(e) || !e.Data.Has<Keen.VRage.DCS.CoreData.StagingTag>());
			return _staged.Count;
		}
	}

	public event IClientPeerTransport.ReplicationCallback? AfterObjectsReplicated;

	public event IClientPeerTransport.ReplicationCallback? AfterObjectsDestroyed;

	public Y51ClientTransport(OwnHost host, Func<byte[], bool> send)
		: base(host, ClientId.Server, "client")
	{
		_client = (ReplicationClientSessionComponent)host.Replication;
		_send = send;
	}

	protected override SyncMsg UpstreamKind => SyncMsg.EngineUp;

	protected override void Send(byte[] message, bool state)
	{
		// A player's sampled data is rare (the server samples); it rides the reliable lane with everything else.
		if (state) return;
		if (!_send(message)) System.Threading.Interlocked.Increment(ref SendFailures);
	}

	private static readonly ConcurrentDictionary<(Type, Type), MethodInfo> Creators = new();
	private static readonly ConcurrentDictionary<Type, MethodInfo> Destroyers = new();

	private static readonly MethodInfo CreateDef = typeof(Y51ClientTransport).GetMethod(nameof(Create), BindingFlags.Instance | BindingFlags.NonPublic)!;
	private static readonly MethodInfo DestroyDef = typeof(Y51ClientTransport).GetMethod(nameof(Destroy), BindingFlags.Instance | BindingFlags.NonPublic)!;

	protected override void HandleReplication(byte[] unit)
	{
		switch (OwnUnits.OpOf(unit))
		{
		case OwnUnits.Op.Batch:
		{
			var header = OwnUnits.ReadBatchHeader(unit);
			var create = Creators.GetOrAdd((header.Object, header.Payload), k => CreateDef.MakeGenericMethod(k.Item1, k.Item2));
			try { create.Invoke(this, new object[] { header.Batch, header.Stubs, unit, header.ArchiveAt }); }
			catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
			break;
		}
		case OwnUnits.Op.Destroy:
		{
			var (batch, objectType, ids) = OwnUnits.ReadDestroy(unit);
			try { Destroyers.GetOrAdd(objectType, t => DestroyDef.MakeGenericMethod(t)).Invoke(this, new object[] { batch, ids }); }
			catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
			break;
		}
		default:
			GameLog.Instance.WarnOnce("engine-client-msg-" + Name, $"engine {Name}: the server sent an acknowledgement, which only players send; ignored");
			break;
		}
	}

	private void Create<TObject, TPayload>(ulong batch, OwnUnits.Stub[] stubs, byte[] unit, int archiveAt) where TObject : class
	{
		bool isEntityBatch = typeof(TObject) == typeof(Entity);
		var objects = new TObject[stubs.Length];
		var fresh = new List<(object Instance, NetworkId Id)>();
		for (int i = 0; i < stubs.Length; i++)
		{
			var id = new NetworkId(stubs[i].Id);
			// Destroyed earlier in this job and sent again (streamed out and back in): a new object, not the leaving one.
			Host.Ids.FinishLeaving(id);
			if (Host.Ids.TryGetObject(id) is { } known)
			{
				objects[i] = known as TObject ?? throw new InvalidOperationException($"object #{id.Value} is a {known.GetType().Name} here, not a {typeof(TObject).Name}");
				continue;
			}
			object stub = AllocateStub(stubs[i]);
			objects[i] = (TObject)stub;
			Host.Ids.Add(stub, id);
			Host.MapToReplay(stub);
			fresh.Add((stub, id));
		}
		if (!TryReadPayload<TObject, TPayload>(batch, stubs.Length, unit, archiveAt, fresh, out TPayload? payload)) return;
		if (isEntityBatch && _hasLastEntityOp && !_lastEntityOp.IsCompleted)
		{
			System.Threading.Interlocked.Increment(ref _building);
			KTask previous = _lastEntityOp;
			KTask chained = ConfirmCreateAfterAsync(previous, batch, objects, payload!, fresh);
			_lastEntityOp = chained;
			_hasLastEntityOp = true;
			chained.SkipWait();
			return;
		}
		Creations++;
		System.Threading.Interlocked.Increment(ref _building);
		KTask operation;
		try { operation = StartInitializeObjects(batch, objects, payload!, fresh); }
		catch (Exception ex) when (ex is not OperationCanceledException && ex.CanHandle())
		{
			operation = KTask.FromException(ex);
		}
		catch
		{
			System.Threading.Interlocked.Decrement(ref _building);
			throw;
		}
		KTask confirmTask = Confirm(operation, batch, objects as Entity[], fresh, typeof(TObject).Name);
		confirmTask.SkipWait();
		if (isEntityBatch) TrackEntityOp(confirmTask);
	}

	private bool TryReadPayload<TObject, TPayload>(ulong batch, int stubCount, byte[] unit, int archiveAt,
		List<(object Instance, NetworkId Id)> fresh, out TPayload? payload) where TObject : class
	{
		try
		{
			object? raw = OwnUnits.ReadPayload(unit, archiveAt, Contexts());
			if (raw is not TPayload typed)
				throw new InvalidOperationException($"the payload read as {raw?.GetType().Name ?? "nothing"}, not {typeof(TPayload).Name}");
			payload = typed;
			return true;
		}
		catch (Exception ex) when (ex.CanHandle())
		{
			// Nothing of the batch is built: its objects stay unknown here (references to them fail cleanly instead of
			// landing on empty stubs), and the server is told so it does not hold staged spawns for this player.
			CleanupFreshObjects(fresh, stubsOnly: false);
			BatchesUnreadable++;
			KeenNetcode.UnitFailureLog.NoteError("object batch unreadable", typeof(TObject).Name + " batch", ex);
			GameLog.Instance.Warn($"engine {Name}: object batch #{batch} ({stubCount} {typeof(TObject).Name}) could not be read ({OwnArchive.Innermost(ex)}); those objects are missing in this game until it rejoins");
			Acknowledge(batch);
			payload = default;
			return false;
		}
	}

	private void CleanupFreshObjects(List<(object Instance, NetworkId Id)> fresh, bool stubsOnly)
	{
		if (fresh == null) return;
		foreach (var (instance, id) in fresh)
		{
			// EntityAllocator.DestroyEntity leaves CompositionData non-null on entities destroyed by
			// GameEntitySerializer.UnrollFailedSpawnIfNeeded(), so EntityAllocator.IsStub returns false on them even though
			// their DEntity was already removed from the Scene. EngineCodec.IsDead covers both unbuilt stubs and unrolled dead entities.
			if (stubsOnly && (instance is not Entity entity || !SyncEngine.EngineCodec.IsDead(entity))) continue;
			if (Host.Ids.TryGetObject(id) is { } current && ReferenceEquals(current, instance))
				Host.Ids.Remove(id);
			Host.UnmapFromReplay(instance);
		}
	}

	private KTask StartInitializeObjects<TObject, TPayload>(ulong batch, TObject[] objects, TPayload payload,
		List<(object Instance, NetworkId Id)> fresh) where TObject : class
	{
		if (payload is ServerToClientEntityReplicationData entityData)
		{
			int pruned = PruneOrphanEntityChildren(entityData, fresh);
			if (pruned > 0)
			{
				KeenNetcode.UnitFailureLog.Note("orphan child skipped", "Entity batch",
					$"{pruned} child entity/entities in batch #{batch} had a missing, unbuilt, or destroyed parent");
				GameLog.Instance.WarnOnce("engine-client-orphan-parent",
					$"engine {Name}: skipped {pruned} child entity/entities in batch #{batch} whose parent is missing or no longer in the scene");
			}
		}
		return _client.GetHandler<TObject, TPayload>().InitializeObjectsAsync(objects, payload);
	}

	private bool IsUsableEntityParent(Entity parent)
		=> parent != null
			&& !EntityAllocator.IsStub(parent)
			&& !SyncEngine.EngineCodec.IsDead(parent)
			&& !Host.Ids.IsLeaving(parent)
			&& parent.TryGet<HierarchyComponent>() != null;

	internal int PruneOrphanEntityChildren(ServerToClientEntityReplicationData data, List<(object Instance, NetworkId Id)> fresh)
	{
		if (data?.EntityParents is not { Count: > 0 } parents) return 0;
		List<Entity> orphans = null;
		foreach (var kv in parents)
		{
			if (!IsUsableEntityParent(kv.Value))
				(orphans ??= new List<Entity>()).Add(kv.Key);
		}
		if (orphans == null) return 0;

		var bundle = data.EntityBundle;
		List<EntityObjectBuilder> subtree = null;
		int pruned = 0;

		foreach (Entity orphan in orphans)
		{
			parents.Remove(orphan);
			EntityObjectBuilder rootOb = bundle?.TryGetOB(orphan);
			if (rootOb != null)
			{
				(subtree ??= new List<EntityObjectBuilder>()).Clear();
				CollectBuilderSubtree(rootOb, subtree);
				for (int i = subtree.Count - 1; i >= 0; i--)
				{
					int idx = bundle.IndexOf(subtree[i]);
					if (idx < 0) continue;
					Entity paired = bundle.Entities[idx];
					bundle.RemoveAt(idx);
					pruned++;
					if (paired != null)
					{
						data.EntitiesInBatch?.Remove(paired);
						data.EntityData?.Remove(paired);
						parents.Remove(paired);
						UnpairFreshInstance(fresh, paired);
					}
				}
			}
			else
			{
				pruned++;
			}

			data.EntitiesInBatch?.Remove(orphan);
			data.EntityData?.Remove(orphan);
			UnpairFreshInstance(fresh, orphan);
		}

		if (bundle != null && bundle.Roots == 0 && bundle.Entities.Count > 0)
		{
			for (int i = 0; i < bundle.Entities.Count; i++)
			{
				Entity extra = bundle.Entities[i];
				if (extra == null) continue;
				data.EntitiesInBatch?.Remove(extra);
				data.EntityData?.Remove(extra);
				parents.Remove(extra);
				UnpairFreshInstance(fresh, extra);
			}
			bundle.Clear();
		}

		return pruned;
	}

	private static void CollectBuilderSubtree(EntityObjectBuilder builder, List<EntityObjectBuilder> output)
	{
		output.Add(builder);
		var obs = builder.ObjectBuilders;
		if (obs == null) return;
		foreach (object componentOb in obs)
		{
			if (componentOb is HierarchyComponentObjectBuilder hierarchyOb && hierarchyOb.Children != null)
			{
				for (int i = 0; i < hierarchyOb.Children.Count; i++)
					CollectBuilderSubtree(hierarchyOb.Children[i], output);
				break;
			}
		}
	}

	private void UnpairFreshInstance(List<(object Instance, NetworkId Id)> fresh, Entity instance)
	{
		if (fresh == null || instance == null) return;
		for (int i = fresh.Count - 1; i >= 0; i--)
		{
			if (!ReferenceEquals(fresh[i].Instance, instance)) continue;
			NetworkId id = fresh[i].Id;
			if (Host.Ids.TryGetObject(id) is { } current && ReferenceEquals(current, instance))
				Host.Ids.Remove(id);
			Host.UnmapFromReplay(instance);
			fresh.RemoveAt(i);
		}
	}

	private void TrackEntityOp(KTask task)
	{
		if (task.IsCompleted)
		{
			_lastEntityOp = default;
			_hasLastEntityOp = false;
		}
		else
		{
			_lastEntityOp = task;
			_hasLastEntityOp = true;
		}
	}

	private object AllocateStub(OwnUnits.Stub stub)
	{
		switch (stub.Kind)
		{
		case OwnUnits.StubKind.Entity:
			return _client.GetHandler<Entity>().AllocateStub(typeof(Entity));
		case OwnUnits.StubKind.Observable:
		{
			Type? type = stub.ObservableType == null ? null : OwnUnits.Find(stub.ObservableType);
			if (type == null || !typeof(ObservableObject).IsAssignableFrom(type) || type.IsAbstract)
				throw new InvalidOperationException($"observable model {stub.ObservableType} is not known here");
			return _client.GetHandler<ObservableObject>().AllocateStub(type);
		}
		case OwnUnits.StubKind.Collection:
			return _client.GetHandler<IObservedCollection>().AllocateStub(typeof(IObservedCollection));
		default:
			throw new InvalidOperationException("unknown object kind " + stub.Kind);
		}
	}

	// -y51online:idretire:now: a destroyed object's id stops resolving at once (0.18.1), not at the end of the inbound job.
	private static readonly bool RetireAtOnce = MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "idretire:now");

	private void Destroy<TObject>(ulong batch, ulong[] ids) where TObject : class
	{
		bool isEntityDestroy = typeof(TObject) == typeof(Entity);
		var objects = new List<TObject>(ids.Length);
		foreach (ulong raw in ids)
		{
			// 0 is the session itself; an id this side never had (its batch could not be read) has nothing to destroy.
			if (raw == 0) continue;
			var id = new NetworkId(raw);
			if (Host.Ids.BeginDestroy<TObject>(id, RetireAtOnce) is { } instance) objects.Add(instance);
			ForgetHeld(raw);
		}
		if (isEntityDestroy && _hasLastEntityOp && !_lastEntityOp.IsCompleted)
		{
			System.Threading.Interlocked.Increment(ref _building);
			KTask previous = _lastEntityOp;
			KTask chained = ConfirmDestroyAfterAsync(previous, batch, objects);
			_lastEntityOp = chained;
			_hasLastEntityOp = true;
			chained.SkipWait();
			return;
		}
		Destructions++;
		System.Threading.Interlocked.Increment(ref _building);
		KTask operation;
		try { operation = StartDestroyObjects(objects); }
		catch (Exception ex) when (ex is not OperationCanceledException && ex.CanHandle())
		{
			operation = KTask.FromException(ex);
		}
		catch
		{
			System.Threading.Interlocked.Decrement(ref _building);
			throw;
		}
		KTask confirmTask = Confirm(operation, batch, null, null, typeof(TObject).Name);
		confirmTask.SkipWait();
		if (isEntityDestroy) TrackEntityOp(confirmTask);
	}

	private KTask StartDestroyObjects<TObject>(List<TObject> objects) where TObject : class
	{
		if (typeof(TObject) == typeof(Entity) && objects.Count > 0)
			objects.RemoveAll(o => o is Entity e && EntityAllocator.IsStub(e));
		return objects.Count > 0 ? _client.GetHandler<TObject>().DestroyObjectsAsync(objects.ToArray()) : default;
	}

	private async KTask ConfirmCreateAfterAsync<TObject, TPayload>(KTask previous, ulong batch, TObject[] objects,
		TPayload payload, List<(object Instance, NetworkId Id)> fresh) where TObject : class
	{
		try
		{
			await KTask.SetLifetime(_client);
			try { await previous; }
			catch (Exception ex) when (ex is not OperationCanceledException && ex.CanHandle())
			{
				// Predecessor failure was already logged by ConfirmCore; continue with subsequent batches.
			}
			Creations++;
			KTask operation;
			try { operation = StartInitializeObjects(batch, objects, payload, fresh); }
			catch (Exception ex) when (ex is not OperationCanceledException && ex.CanHandle())
			{
				operation = KTask.FromException(ex);
			}
			await ConfirmCore(operation, batch, objects as Entity[], fresh, typeof(TObject).Name);
		}
		finally
		{
			System.Threading.Interlocked.Decrement(ref _building);
		}
	}

	private async KTask ConfirmDestroyAfterAsync<TObject>(KTask previous, ulong batch, List<TObject> objects) where TObject : class
	{
		try
		{
			await KTask.SetLifetime(_client);
			try { await previous; }
			catch (Exception ex) when (ex is not OperationCanceledException && ex.CanHandle())
			{
				// Predecessor failure was already logged by ConfirmCore; continue with subsequent batches.
			}
			Destructions++;
			KTask operation;
			try { operation = StartDestroyObjects(objects); }
			catch (Exception ex) when (ex is not OperationCanceledException && ex.CanHandle())
			{
				operation = KTask.FromException(ex);
			}
			await ConfirmCore(operation, batch, null, null, typeof(TObject).Name);
		}
		finally
		{
			System.Threading.Interlocked.Decrement(ref _building);
		}
	}

	private async KTask Confirm(KTask operation, ulong batch, Entity[]? entities,
		List<(object Instance, NetworkId Id)>? fresh, string batchKind)
	{
		try
		{
			await KTask.SetLifetime(_client);
			await ConfirmCore(operation, batch, entities, fresh, batchKind);
		}
		finally { System.Threading.Interlocked.Decrement(ref _building); }
	}

	private async KTask ConfirmCore(KTask operation, ulong batch, Entity[]? entities,
		List<(object Instance, NetworkId Id)>? fresh, string batchKind)
	{
		await KTask.SetLifetime(_client);
		// Confirmed even when building it failed: the server holds staged spawns (world areas, a fast travel destination)
		// until every player confirms, and an unconfirmed batch held them for everyone.
		bool faulted = false;
		try { await operation; }
		catch (Exception ex) when (Keen.VRage.Library.Utils.ExceptionUnrollHelper.CanHandle(ex))
		{
			faulted = true;
			CleanupFreshObjects(fresh, stubsOnly: true);
			KeenNetcode.UnitFailureLog.NoteError("object batch build failed", batchKind + " batch", ex);
			GameLog.Instance.Warn($"engine {Name}: building object batch #{batch} failed ({ex.GetType().Name}: {ex.Message}); confirmed anyway so the server does not wait for it; those objects are missing in this game until it rejoins");
		}
		if (!faulted && entities != null)
		{
			EntityBatchesBuilt++;
			lock (_staged)
				foreach (var e in entities)
					if (e != null && !SyncEngine.EngineCodec.IsDead(e) && e.Data.Has<Keen.VRage.DCS.CoreData.StagingTag>()) _staged.Add(e);
		}
		// The batch's entities are in the scene now: their motion that came while they were built applies in this frame.
		if (!faulted) ApplyParked();
		Acknowledge(batch);
	}

	private void Acknowledge(ulong batch)
	{
		Acks++;
		EnqueueReplicationPacket(OwnUnits.WriteAck(batch));
	}

	// This player's own predicted character keeps its own control flags, physics state and predicted states
	// (KeenNetcode/OwnMotion.cs): the server's copy comes back a round trip late and would undo a key let go of since.
	protected override bool AcceptData(int typeId, Entity target, bool removal) => !KeenNetcode.OwnMotion.KeepsOwn(typeId, target, removal);

	protected override void OnDesync(byte[] bytes)
	{
		if (OwnDesync.Answer(bytes, Host.Ids) is { } report) EnqueueDesync(report);
	}
}
