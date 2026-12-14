using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Keen.Game2.Simulation.GameSystems.GameTimes;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.ResourceDistribution.Conveyors;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools.Voxels;
using Keen.Game2.Simulation.WorldObjects.Tools.Voxels.TerrainBrushes;
using Keen.VRage.Core;
using Keen.VRage.DCS.Annotations.Signals;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.DCS.Signals;
using Keen.VRage.Library.Collections;
using Keen.VRage.Library.Collections.Readers;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Definitions;
using Keen.VRage.Voxels.Storage;
using Keen.VRage.Voxels.Storage.Streamables;
using Y51_SE2Online.Core;
using Y51_SE2Online.Dedicated;
using Y51_SE2Online.SyncEngine;
using VoxelTask = Keen.VRage.Library.Threading.Task<Keen.VRage.Library.Collections.Readers.DictionaryReader<Keen.VRage.Voxels.Definitions.VoxelMaterialDefinition, int>>;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Server-side voxel and drilling performance fixes that leave gameplay values, yield, and precision unchanged:
/// 1. Pins each planet's top-most cubemap mip tiles (MaxMipLevel, all 6 faces) via Keen's own PinTopMostRequest on
///    headless dedicated servers. Graphical clients/hosts already do this in VoxelClipmapPredictionComponent, whereas
///    headless servers omit VRage.Voxels.Client, causing first-cut MaterializeProviderChildren writes to hit unpinned
///    adjacent cubemap faces ("Use of unrequested tile" / AssertUnloaded + ~64 ms main-thread stall).
/// 2. Reuses unchanged DrillComponent.Detect octree volume scans between actual mining cuts when the drill tip has
///    not moved relative to the target voxel storage (< 2 cm, < 0.5 deg; catches both drill and rolling boulder motion),
///    is not starting or within 2 ticks of a Mine() cut, and no voxel cut on that storage overlapped the drill brush
///    since the last scan. Eliminates redundant 60 Hz OperationRead worker storms on multi-drill ships while keeping
///    material detection, drill timing, yield, and HUD scanners identical.
/// 3. Avoids redundant full-conveyor inventory scans in DrillComponent.GetTotalAmountOfItem:
///    - Skips the scan completely for conveyor-connected ship/station drills when nothing subscribes to
///      InventoryComponent.ItemTransferSignal on that drill entity (e.g. unmanned mining rigs / no seated pilot).
///    - When a subscriber IS present (pilot seated in cockpit -> StreamedInventoryFullnessSessionComponent), caches
///      the flat connected inventory list per ConveyorSystemComponent for the current simulation tick via a weak table
///      so multi-drill ships traverse the conveyor graph once per tick instead of (Drills x OreTypes) times while
///      keeping exact HUD totals and holding zero static references to unloaded grids or sessions.
/// -y51online:voxelperf:off disables all three.
/// </summary>
internal static class VoxelPerf
{
	private static readonly bool Off = MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "voxelperf:off");

	// #1: Planet top-most cubemap pins (headless dedicated server only)
	private static readonly object PinLock = new();
	private static readonly Dictionary<VoxelStorageComponentBase, Disposable.PooledToken> PlanetPins = new();

	// #2: Drill octree scan cache + spatial per-storage cut invalidation ring
	private const double PosToleranceSq = 0.02 * 0.02; // 2 cm relative to storage
	private const float RotDotThreshold = 0.99996f;    // ~0.5 deg relative to storage
	private const float MinCooldownToReuse = 0.04f;    // Always scan fresh within 2 ticks of Mine()
	private const long MaxDrillingAgeTicks = TimeSpan.TicksPerSecond / 5;  // 200 ms (~12 ticks)
	private const long MaxIdleScanAgeTicks = TimeSpan.TicksPerSecond / 15; // ~66 ms (~4 ticks, 15 Hz HUD)

	private sealed class StorageCutRing
	{
		private const int Capacity = 64;
		private readonly object _lock = new();
		private readonly BoundingBoxI[] _boxes = new BoundingBoxI[Capacity];
		private long _seq;

		public long CurrentSeq
		{
			get { lock (_lock) return _seq; }
		}

		public void Record(Vector3I min, Vector3I max)
		{
			lock (_lock)
			{
				_boxes[_seq & (Capacity - 1)] = new BoundingBoxI(min, max);
				_seq++;
			}
		}

		public bool HasOverlappingCutSince(long sinceSeq, Vector3I voxelPos, int pad)
		{
			lock (_lock)
			{
				long delta = _seq - sinceSeq;
				if (delta <= 0) return false;
				if (delta > Capacity) return true;
				long px = voxelPos.X, py = voxelPos.Y, pz = voxelPos.Z, p = pad;
				for (long s = sinceSeq; s < _seq; s++)
				{
					ref readonly BoundingBoxI box = ref _boxes[s & (Capacity - 1)];
					// Use 64-bit bounds math so extreme boxes (e.g. int.MinValue / int.MaxValue resets) never overflow.
					if (px >= (long)box.Min.X - p && px <= (long)box.Max.X + p
						&& py >= (long)box.Min.Y - p && py <= (long)box.Max.Y + p
						&& pz >= (long)box.Min.Z - p && pz <= (long)box.Max.Z + p)
						return true;
				}
				return false;
			}
		}
	}

	private sealed class DrillScanState
	{
		public bool HasResult;
		public bool Primary;
		public VoxelStorageComponentBase Storage;
		public Vector3D RelBrushPosition;
		public Quaternion RelBrushOrientation;
		public Vector3I BrushVoxelPos;
		public int BrushVoxelPad;
		public long CutSeq;
		public long ScanGameTicks;
		public DictionaryReader<VoxelMaterialDefinition, int> Result;

		public bool PendingValid;
		public bool PendingPrimary;
		public VoxelStorageComponentBase PendingStorage;
		public Vector3D PendingRelBrushPosition;
		public Quaternion PendingRelBrushOrientation;
		public Vector3I PendingBrushVoxelPos;
		public int PendingBrushVoxelPad;
		public long PendingCutSeq;
		public long PendingGameTicks;
		public bool ReusedThisTick;
	}

	private sealed class ConveyorTickEntry
	{
		public readonly object Sync = new();
		public long GameTicks = long.MinValue;
		public readonly List<InventoryComponent> Related = new(16);
	}

	private static readonly ConditionalWeakTable<VoxelStorageComponentBase, StorageCutRing> StorageCuts = new();
	private static readonly ConditionalWeakTable<DrillComponent, DrillScanState> DrillScans = new();
	private static readonly ConditionalWeakTable<ConveyorSystemComponent, ConveyorTickEntry> ConveyorCache = new();
	private static readonly ConditionalWeakTable<object, GameTimeSessionComponent> SessionClocks = new();
	private static Func<DrillComponent, bool, ValueTuple<ShapeDefinition, WorldTransform>> _getShapeArgs;
	private static int _itemTransferSignalSlot = -1;

	private static long _reusedDetectScans;
	private static long _skippedUnobservedScans;
	private static long _cachedConveyorHits;
	private static long _lastStatLogMs;

	public static void Install(Harmony harmony)
	{
		if (Off)
		{
			GameLog.Instance.Info("voxel perf: disabled (-y51online:voxelperf:off)");
			return;
		}

		// #1: Pin top-most planet cubemap mip tiles on headless dedicated servers.
		// Patch the explicit IInSceneListener methods that Scene dispatches through the interface vtable
		// (matching ProceduralVoxelHandoff), because the 2-line protected virtual OnAddedToScene can be inlined in R2R.
		var onAdded = AccessTools.Method(typeof(VoxelStorageComponentBase), "Keen.VRage.Core.Game.Systems.IInSceneListener.OnAddedToScene")
			?? AccessTools.Method(typeof(VoxelStorageComponentBase), "OnAddedToScene");
		if (onAdded != null)
			harmony.Patch(onAdded, postfix: new HarmonyMethod(typeof(VoxelPerf), nameof(StorageAddedPostfix)));

		var onRemoving = AccessTools.Method(typeof(VoxelStorageComponentBase), "Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene")
			?? AccessTools.Method(typeof(VoxelStorageComponentBase), "OnBeforeRemovedFromScene");
		if (onRemoving != null)
			harmony.Patch(onRemoving, prefix: new HarmonyMethod(typeof(VoxelPerf), nameof(StorageRemovedPrefix)));

		var destroy = AccessTools.Method(typeof(VoxelStorageComponentBase), "Destroy");
		if (destroy != null)
			harmony.Patch(destroy, prefix: new HarmonyMethod(typeof(VoxelPerf), nameof(StorageRemovedPrefix)));

		// #2: Drill octree scan cache + spatial invalidation on storage changes.
		var rangeChanged = AccessTools.Method(typeof(VoxelStorageComponentBase), "OnStorageRangeChanged");
		var detect = AccessTools.Method(typeof(DrillComponent), "Detect", new[] { typeof(bool) });
		var oreScan = AccessTools.Method(typeof(DrillComponent), "OreScanJob");
		var getShapeArgsMi = AccessTools.Method(typeof(DrillComponent), "GetShapeArgs", new[] { typeof(bool) });
		bool drillScanOk = rangeChanged != null && detect != null && oreScan != null && getShapeArgsMi != null;
		if (drillScanOk)
		{
			_getShapeArgs = (Func<DrillComponent, bool, ValueTuple<ShapeDefinition, WorldTransform>>)Delegate.CreateDelegate(
				typeof(Func<DrillComponent, bool, ValueTuple<ShapeDefinition, WorldTransform>>), getShapeArgsMi);
			harmony.Patch(rangeChanged, postfix: new HarmonyMethod(typeof(VoxelPerf), nameof(StorageRangeChangedPostfix)));
			harmony.Patch(detect, prefix: new HarmonyMethod(typeof(VoxelPerf), nameof(DetectPrefix)));
			harmony.Patch(oreScan, postfix: new HarmonyMethod(typeof(VoxelPerf), nameof(OreScanJobPostfix)));
		}

		// #3: Drill conveyor inventory scan fast paths (resolve ItemTransferSignal local slot dynamically from metadata).
		_itemTransferSignalSlot = ResolveItemTransferSignalSlot();
		var getTotal = _itemTransferSignalSlot >= 0
			? AccessTools.Method(typeof(DrillComponent), "GetTotalAmountOfItem", new[] { typeof(ItemDefinition) })
			: null;
		if (getTotal != null)
			harmony.Patch(getTotal, prefix: new HarmonyMethod(typeof(VoxelPerf), nameof(GetTotalAmountPrefix)));

		GameLog.Instance.Info($"voxel perf: installed (planetPins={onAdded != null && onRemoving != null}, drillScan={drillScanOk}, drillInv={getTotal != null}, signalSlot={_itemTransferSignalSlot})");
	}

	private static int ResolveItemTransferSignalSlot()
	{
		var notifyMi = AccessTools.Method(typeof(InventoryComponent), nameof(InventoryComponent.NotifyItemTransfer));
		if (notifyMi == null) return -1;
		foreach (var attr in notifyMi.GetCustomAttributes<SignalTriggerAttribute>(inherit: false))
		{
			if (attr.Type == typeof(InventoryComponent.ItemTransferSignal))
				return attr.ComponentLocalSignalIndex;
		}
		return -1;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool IsActiveMultiplayerServerEntity(Entity entity)
	{
		Scene scene = entity?.Scene;
		if (scene == null) return false;
		if (DedicatedRuntime.Headless) return true;
		return AdminAccess.Hosting && string.Equals(scene.DebugName, "Server", StringComparison.Ordinal);
	}

	private static long GetCurrentGameTicks()
	{
#pragma warning disable CA1416
		var session = MpPlugin.App?.ServerSession();
#pragma warning restore CA1416
		if (session?.SessionComponents == null) return long.MinValue;
		if (!SessionClocks.TryGetValue(session, out var clock))
		{
			clock = session.SessionComponents.TryGet<GameTimeSessionComponent>();
			if (clock == null) return long.MinValue;
			SessionClocks.AddOrUpdate(session, clock);
		}
		return clock.CurrentGameTime.Ticks;
	}

	private static void StorageAddedPostfix(VoxelStorageComponentBase __instance)
	{
		// Graphical clients and P2P hosts already pin top-most planet tiles via VoxelClipmapPredictionComponent.
		if (!DedicatedRuntime.Headless) return;
		if (__instance is not VoxelPlanetComponent planet) return;
		if (planet.Storage == null || planet.Storage.Shared || planet.Storage is not IStreamableVoxelResource streamable) return;

		try
		{
			int pinCount;
			lock (PinLock)
			{
				if (PlanetPins.ContainsKey(planet)) return;
				var pin = Disposable.CreateCollector(out PooledList<IDisposable> disposables);
				try
				{
					streamable.PerformRequest(PinTopMostRequest.ForStorage(planet.Storage, disposables, null));
					pinCount = disposables.Count;
				}
				catch
				{
					pin.Dispose();
					throw;
				}
				PlanetPins[planet] = pin;
			}
			GameLog.Instance.Info($"voxel perf: pinned top-most cubemap tiles for planet {planet.Name} ({pinCount} tile pins)");
		}
		catch (Exception ex)
		{
			GameLog.Instance.WarnOnce("voxel-perf-pin", $"voxel perf: failed to pin top-most tiles for planet {planet.Name}: {ex.GetType().Name}: {ex.Message}");
		}
	}

	private static void StorageRemovedPrefix(VoxelStorageComponentBase __instance)
	{
		if (__instance == null) return;
		Disposable.PooledToken pin;
		lock (PinLock)
		{
			if (!PlanetPins.Remove(__instance, out pin)) return;
		}
		try { pin.Dispose(); }
		catch (Exception ex)
		{
			GameLog.Instance.WarnOnce("voxel-perf-unpin", $"voxel perf: failed to release top-most tile pins: {ex.GetType().Name}: {ex.Message}");
		}
	}

	private static void StorageRangeChangedPostfix(VoxelStorageComponentBase __instance, Vector3I min, Vector3I max, StorageDataTypeFlags flags, StorageChangeSignalSource source)
	{
		if (__instance == null || !IsActiveMultiplayerServerEntity(__instance.Entity)) return;
		StorageCuts.GetOrCreateValue(__instance).Record(min, max);
	}

	private static bool DetectPrefix(DrillComponent __instance, bool primary, ref VoxelTask __result)
	{
		if (!IsActiveMultiplayerServerEntity(__instance?.Entity)) return true;

		// When secondary action (RMB) runs simultaneously with an attached HUD ore scanner, DetectContentJob
		// calls both Detect(true) and Detect(false) in one tick; leave the primary HUD call untouched so
		// OreScanJob's final _detectedDrillingContent unambiguously belongs to the active action without
		// touching pooled Task<T> state twice.
		if (primary && __instance.CurrentAction == DrillComponent.ToolAction.Secondary) return true;

		var state = DrillScans.GetOrCreateValue(__instance);
		state.PendingValid = false;
		state.ReusedThisTick = false;

		var primaryStorage = __instance.CurrentVoxelStorage;
		if (primaryStorage == null) return true; // Vanilla already returns Empty synchronously.

		long gameTicks = GetCurrentGameTicks();
		if (gameTicks == long.MinValue) return true;

		// Multi-storage overlaps (e.g. boulder + planet surface) always scan fresh.
		if (__instance._affectedStorages.Count != 1 || !ReferenceEquals(__instance._affectedStorages[0], primaryStorage))
		{
			state.HasResult = false;
			return true;
		}

		var (shapeDef, brushTransform) = _getShapeArgs(__instance, primary);
		WorldTransform storageTransform = primaryStorage.ComputeCenteredTransform();
		Vector3D relPos = WorldTransform.TransformInv(brushTransform.Position, storageTransform);
		Quaternion relRot = Quaternion.Normalize(Quaternion.Conjugate(storageTransform.Orientation) * brushTransform.Orientation);
		var ring = StorageCuts.GetOrCreateValue(primaryStorage);

		bool isActiveDrilling = __instance.CurrentAction != DrillComponent.ToolAction.None;
		long maxAge = isActiveDrilling ? MaxDrillingAgeTicks : MaxIdleScanAgeTicks;
		// Never reuse right as drilling starts (<= 0) or within 2 ticks of Mine() (<= 0.04s).
		bool timingAllowsReuse = !isActiveDrilling || __instance._timeToNextDrillChange > MinCooldownToReuse;

		if (state.HasResult
			&& timingAllowsReuse
			&& state.Primary == primary
			&& ReferenceEquals(state.Storage, primaryStorage)
			&& (gameTicks - state.ScanGameTicks) >= 0
			&& (gameTicks - state.ScanGameTicks) <= maxAge
			// An actively drilling ship that moves still reuses the scan between cuts: the result is only consumed by Mine(),
			// which always gets a fresh scan (timingAllowsReuse is false within 2 ticks of it), so the per-tick rescans of a
			// moving mining ship were pure waste (Keen's DetectContentJob holds the tick on every drill's OperationRead).
			&& ((isActiveDrilling && timingAllowsReuse)
				|| (Vector3D.DistanceSquared(relPos, state.RelBrushPosition) < PosToleranceSq
					&& MathF.Abs(Quaternion.Dot(relRot, state.RelBrushOrientation)) > RotDotThreshold))
			&& !ring.HasOverlappingCutSince(state.CutSeq, state.BrushVoxelPos, state.BrushVoxelPad))
		{
			state.ReusedThisTick = true;
			__result = new VoxelTask(state.Result);
			Interlocked.Increment(ref _reusedDetectScans);
			MaybeLogStats();
			return false;
		}

		// Cache miss: record metadata before vanilla's async Detect runs; OreScanJobPostfix commits the result.
		float radius = DrillComponent.GetBrushBoundingRadius(shapeDef);
		float voxelSize = primaryStorage.VoxelSize > 0.01f ? primaryStorage.VoxelSize : 1f;
		state.PendingValid = true;
		state.PendingPrimary = primary;
		state.PendingStorage = primaryStorage;
		state.PendingRelBrushPosition = relPos;
		state.PendingRelBrushOrientation = relRot;
		state.PendingBrushVoxelPos = primaryStorage.WorldToStoragePosition(brushTransform.Position);
		state.PendingBrushVoxelPad = Math.Max(4, (int)MathF.Ceiling(radius / voxelSize) + 2);
		state.PendingCutSeq = ring.CurrentSeq;
		state.PendingGameTicks = gameTicks;
		return true;
	}

	private static void OreScanJobPostfix(DrillComponent __instance)
	{
		if (!IsActiveMultiplayerServerEntity(__instance?.Entity)) return;
		if (!DrillScans.TryGetValue(__instance, out var state)) return;
		if (!state.PendingValid || state.ReusedThisTick) return;

		state.PendingValid = false;
		state.Primary = state.PendingPrimary;
		state.Storage = state.PendingStorage;
		state.RelBrushPosition = state.PendingRelBrushPosition;
		state.RelBrushOrientation = state.PendingRelBrushOrientation;
		state.BrushVoxelPos = state.PendingBrushVoxelPos;
		state.BrushVoxelPad = state.PendingBrushVoxelPad;
		state.CutSeq = state.PendingCutSeq;
		state.ScanGameTicks = state.PendingGameTicks;
		state.Result = __instance._detectedDrillingContent;
		state.HasResult = true;
	}

	private static bool GetTotalAmountPrefix(DrillComponent __instance, ItemDefinition item, ref FixedPoint __result)
	{
		if (!IsActiveMultiplayerServerEntity(__instance?.Entity)) return true;
		var inv = __instance._inventory?.Inventory;
		// Hand drills / standalone inventories have no conveyor network (O(1) single inventory), leave untouched.
		if (inv == null || inv.ConveyorSystem == null) return true;

		var entity = inv.Entity;
		if (entity == null || entity.Scene == null) return true;

		if (!HasItemTransferListener(entity, inv))
		{
			__result = 0;
			Interlocked.Increment(ref _skippedUnobservedScans);
			MaybeLogStats();
			return false;
		}

		// A listener (e.g. seated pilot's StreamedInventoryFullnessSessionComponent) is attached.
		// Cache the connected inventory list per ConveyorSystemComponent for the current simulation tick
		// in a ConditionalWeakTable so multi-drill ships walk the conveyor graph once per tick without
		// retaining unloaded grids or sessions.
		long tick = GetCurrentGameTicks();
		if (tick == long.MinValue) return true;

		var conveyor = inv.ConveyorSystem;
		var entry = ConveyorCache.GetOrCreateValue(conveyor);
		FixedPoint total = 0;
		bool cacheHit = false;
		lock (entry.Sync)
		{
			if (entry.GameTicks != tick)
			{
				entry.Related.Clear();
				foreach (var relatedInv in inv.GetAllRelatedInventories())
				{
					if (relatedInv != null) entry.Related.Add(relatedInv);
				}
				entry.GameTicks = tick;
			}
			else
			{
				cacheHit = true;
			}

			for (int i = 0; i < entry.Related.Count; i++)
			{
				total += entry.Related[i].CountItem(item);
			}
		}

		if (cacheHit)
		{
			Interlocked.Increment(ref _cachedConveyorHits);
			MaybeLogStats();
		}

		__result = total;
		return false;
	}

	private static bool HasItemTransferListener(Entity entity, InventoryComponent inv)
	{
		if (EntityInternalSignalsApi.TryGetInvocationToken(entity, typeof(InventoryComponent.ItemTransferSignal), out var token))
		{
			using (token.Value)
			{
				if (token.Value.Handlers.Count > 0) return true;
			}
		}

		int localSlot = _itemTransferSignalSlot;
		if (localSlot >= 0)
		{
			int signalIndex = inv.__signalTableOffset + localSlot;
			ref var signals = ref entity.CompositionData.Signals;
			if ((uint)signalIndex < (uint)signals.SignalIndex.Length)
			{
				var range = signals.SignalIndex[signalIndex];
				if (range.Item2 > range.Item1) return true;
			}
		}

		return false;
	}

	private static void MaybeLogStats()
	{
		long now = MpClock.NowMs();
		long prev = Volatile.Read(ref _lastStatLogMs);
		if (prev != 0 && now - prev < 60_000) return;
		long reused = Interlocked.Read(ref _reusedDetectScans);
		long skipped = Interlocked.Read(ref _skippedUnobservedScans);
		long hits = Interlocked.Read(ref _cachedConveyorHits);
		if (reused == 0 && skipped == 0 && hits == 0) return;
		if (Interlocked.CompareExchange(ref _lastStatLogMs, now, prev) != prev) return;
		GameLog.Instance.Info($"voxel perf: detect scans reused={reused}, drill inventory scans skipped={skipped}, conveyor graph cache hits={hits}");
	}
}
