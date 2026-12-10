#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Keen.Game2.Simulation.GameSystems.AI;
using Keen.Game2.Simulation.GameSystems.Encounters;
using Keen.Game2.Simulation.GameSystems.Encounters.SpaceEncounters;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Respawn;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.WorldObjects.FloatingObjects;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Definitions;
using Keen.VRage.Core.Game.GameSystems.ManagedWorldAreas;
using Keen.VRage.Core.Game.GameSystems.ProceduralGeneration;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Internal;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Physics.Components;
using Keen.VRage.Physics.Data;
using Keen.VRage.Voxels.Components;
using Y51_SE2Online.Core;
using Y51_SE2Online.Dedicated;
using Y51_SE2Online.Sync;
using Y51_SE2Online.SyncEngine;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Prevents non-player dynamic bodies (floating items/loot containers, broken-off debris, NPC fragments, and unmanned
/// player ships far from any online player) from waking procedural space sectors, SpaceEncounters, SpaceContractEncounters,
/// and ManagedWorldAreas across deep space.
///
/// Keen's ProceduralGeneratorServerSessionComponent and SpaceContractsManagerSessionComponent subscribe to
/// ISpatialTriggerSystem with MustHave = [DynamicTag] and MustNotHave = [ProcedurallyGeneratedTag, ManagedByWorldAreaTag].
/// On a persistent server, split debris grids, FloatingContainers, and player grids detached from encounter trackers by
/// PlayerGridGuard carry DynamicTag without ProcedurallyGeneratedTag, so any drifting object wakes new 4096 m sectors and
/// encounters indefinitely even with zero players online.
///
/// ManagedWorldAreaSessionComponent already excludes IgnoredByWorldAreaTag (a transient 1-byte IDynamicSpatialTriggerData
/// tag tracked natively by SpatialTriggerSystemSessionComponent). Adding IgnoredByWorldAreaTag to the MustNotHave list of
/// ProceduralGeneratorSessionComponent and SpaceContractsManagerSessionComponent and keeping it on non-observer dynamic
/// entities lets Keen's broadphase ignore them in O(1) and cleanly unload abandoned sectors when players leave.
/// -y51online:sectortriggers:off disables this guard.
/// </summary>
internal static class SectorTriggerGuard
{
	private static readonly bool Off = MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "sectortriggers:off")
		|| Environment.GetEnvironmentVariable("Y51_SECTORTRIGGERS_OFF") == "1";

	// Player-owned unmanned grids within EnterRadiusMeters of an online observer may wake sectors/asteroids around them
	// (e.g. nearby drones, undocked ships, torpedoes); ExitRadiusMeters adds hysteresis so boundary grids never oscillate.
	internal const double EnterRadiusMeters = 5000.0;
	internal const double ExitRadiusMeters = 6000.0;
	private const double EnterRadiusSq = EnterRadiusMeters * EnterRadiusMeters;
	private const double ExitRadiusSq = ExitRadiusMeters * ExitRadiusMeters;
	private const long SweepIntervalMs = 1000;

	public static long TaggedOnAdd, SuppressedGridGroups, ActivePlayerGridGroups, PreservedWorldAreaCharacters, SweepCount, LastSweepTicks;

	private static WeakReference<Session>? _session;
	private static long _lastSweepMs;
	private static int _lastObserverCount = -1;
	private static bool _loggedFirstSweep;

	// Reusable server-thread buffers to keep the 1 Hz reconcile sweep allocation-free.
	private static readonly HashSet<long> OnlineIdentities = new();
	private static readonly HashSet<Entity> OnlineCharacters = new(ReferenceEqualityComparer.Instance);
	private static readonly HashSet<Entity> ProtectedGrids = new(ReferenceEqualityComparer.Instance);
	private static readonly List<Vector3D> ObserverPositions = new();
	private static readonly List<BoundingSphereD> ManagedAreaTriggers = new();
	private static readonly HashSet<Entity> SeenGrids = new(ReferenceEqualityComparer.Instance);
	private static readonly List<Entity> GroupBuf = new();
	private static readonly HashSet<Entity> GroupDedup = new(ReferenceEqualityComparer.Instance);

	public static void Install(Harmony harmony)
	{
		if (Off)
		{
			GameLog.Instance.Info("sector triggers: disabled via -y51online:sectortriggers:off");
			return;
		}
		int installed = 0;
		if (Patch(harmony, "procedural generator trigger filter",
			AccessTools.Method(typeof(ProceduralGeneratorSessionComponent), "GetMustNotHaveTriggerTypeIds"),
			postfix: nameof(AppendIgnoredTagPostfix)))
			installed++;
		if (Patch(harmony, "space contract trigger filter",
			AccessTools.Method(typeof(SpaceContractsManagerSessionComponent), "GetMustNotHaveTriggerTypeIds"),
			postfix: nameof(AppendIgnoredTagPostfix)))
			installed++;
		if (Patch(harmony, "entity scene entry trigger tag",
			AccessTools.Method(typeof(Session), "AddEntityToSceneCore", new[] { typeof(Entity) }),
			prefix: nameof(AddEntityToSceneCorePrefix)))
			installed++;
		GameLog.Instance.Info($"sector triggers: installed ({installed}/3 patches; active player grid radius {EnterRadiusMeters:0}..{ExitRadiusMeters:0} m)");
	}

	private static bool Patch(Harmony harmony, string what, System.Reflection.MethodBase? target, string? prefix = null, string? postfix = null)
	{
		try
		{
			if (target == null) throw new MissingMethodException(what);
			harmony.Patch(
				target,
				prefix: prefix == null ? null : new HarmonyMethod(typeof(SectorTriggerGuard), prefix),
				postfix: postfix == null ? null : new HarmonyMethod(typeof(SectorTriggerGuard), postfix));
			return true;
		}
		catch (Exception ex)
		{
			GameLog.Instance.Warn($"sector triggers: {what} not installed ({ex.GetType().Name}: {ex.Message})");
			return false;
		}
	}

	private static void AppendIgnoredTagPostfix(ref int[] __result)
	{
		if (__result == null) return;
		int id = TypeId<IgnoredByWorldAreaTag>.WithInitIfNeeded();
		for (int i = 0; i < __result.Length; i++)
			if (__result[i] == id) return;
		var extended = new int[__result.Length + 1];
		Array.Copy(__result, extended, __result.Length);
		extended[__result.Length] = id;
		__result = extended;
	}

	private static Session? CurrentServerSession()
	{
#pragma warning disable CA1416
		return MpPlugin.App?.ServerSession();
#pragma warning restore CA1416
	}

	private static bool IsHostingSession(Session? session)
	{
		if (Off || session == null) return false;
		if (!(DedicatedRuntime.Requested || MpPlugin.Controller?.Current?.Host == true) || AdminAccess.Joined) return false;
		var serverSession = CurrentServerSession();
		return serverSession == null || ReferenceEquals(session, serverSession);
	}

	// Runs right before Session.AddEntityToSceneCore removes StagingTag. Setting IgnoredByWorldAreaTag while StagingTag is
	// still present means SpatialTriggerSystemSessionComponent rejects the archetype on frame 0 without firing sector init.
	private static void AddEntityToSceneCorePrefix(Session __instance, Entity entity)
	{
		if (entity == null || !IsHostingSession(__instance) || __instance.IsUnloading) return;
		try
		{
			if (!entity.Data.Has<StagingTag>()) return;
			// Procedural asteroids and managed encounter/world-area entities are already excluded by Keen's own tags.
			if (entity.Data.Has<ProcedurallyGeneratedTag>() || entity.Data.Has<ManagedByWorldAreaTag>()) return;

			if (entity.TryGet<FloatingObjectComponent>() != null)
			{
				if (SetIgnored(entity, true)) TaggedOnAdd++;
				return;
			}

			if (entity.TryGet<CharacterLifeComponent>() is { } life)
			{
				bool keepActive = IsLivingHumanCharacter(entity, life)
					&& (!DedicatedRuntime.Requested
						|| ProtectedGrids.Contains(entity)
						|| (HostWorld.Current?.WorldReady == true && OnlineIdentities.Contains(TeamPermissions.OwnerOf(entity)))
						|| IsInsideManagedWorldArea(__instance, entity));
				if (!keepActive && SetIgnored(entity, true)) TaggedOnAdd++;
				return;
			}

			if (entity.TryGet<CubeGridComponent>() != null)
			{
				if (!ShouldStartActiveGrid(entity) && SetIgnored(entity, true)) TaggedOnAdd++;
				return;
			}

			// Standalone non-voxel physics bodies (e.g. non-grid fragments); child block entities carry ParentData and no own body.
			if (!entity.Data.Has<ParentData>()
				&& entity.TryGet<VoxelStorageComponentBase>() == null
				&& (entity.Data.Has<DynamicTag>() || entity.TryGet<RigidBodyComponent>() != null || entity.TryGet<SimpleRigidBodyComponent>() != null)
				&& !ProtectedGrids.Contains(entity))
			{
				if (SetIgnored(entity, true)) TaggedOnAdd++;
			}
		}
		catch (Exception ex)
		{
			GameLog.Instance.WarnOnce("sector-triggers-add", "sector triggers: scene-entry check failed: " + ex.Message);
		}
	}

	private static bool IsLivingHumanCharacter(Entity entity, CharacterLifeComponent life)
		=> life.IsAlive
			&& entity.TryGet<AIControllerComponent>() == null
			&& PlayerIdentities.IsHuman(TeamPermissions.OwnerOf(entity));

	// Living human characters standing inside a ManagedWorldArea (such as the Survival mission's starting character in the
	// FTUE Drop Pod or offline player bodies parked at an outpost) must keep that world area loaded so its floor and mission
	// triggers do not fail to load or unload out from under them while 0 players are connected.
	private static bool IsInsideManagedWorldArea(Session session, Entity entity)
	{
		if (!entity.Data.HasTransform()) return false;
		var areas = session.SessionComponents.TryGet<ManagedWorldAreaSessionComponent>();
		if (areas == null) return false;
		if (areas.LoadAll) return true;
		var def = areas.Definition;
		if (def == null) return false;
		Vector3D pos = entity.Data.GetWorldTransform().Position;
		foreach (var area in areas.Areas)
		{
			if (!area.IsInitialized) continue;
			def.GetTriggers(area.GetOverrideBounds(), out var blocking, out var asyncLoad, out var exit);
			double r = Math.Max(blocking.Radius, Math.Max(asyncLoad.Radius, exit.Radius));
			if (Vector3D.DistanceSquared(pos, exit.Center) <= r * r) return true;
		}
		return false;
	}

	private static void FillManagedAreaTriggers(Session session, List<BoundingSphereD> triggers, out bool loadAll)
	{
		triggers.Clear();
		loadAll = false;
		var areas = session.SessionComponents.TryGet<ManagedWorldAreaSessionComponent>();
		if (areas == null) return;
		if (areas.LoadAll)
		{
			loadAll = true;
			return;
		}
		var def = areas.Definition;
		if (def == null) return;
		foreach (var area in areas.Areas)
		{
			if (!area.IsInitialized) continue;
			def.GetTriggers(area.GetOverrideBounds(), out var blocking, out var asyncLoad, out var exit);
			double r = Math.Max(blocking.Radius, Math.Max(asyncLoad.Radius, exit.Radius));
			triggers.Add(new BoundingSphereD(in exit.Center, r));
		}
	}

	private static bool IsInsideAnyTrigger(Vector3D pos, List<BoundingSphereD> triggers)
	{
		for (int i = 0; i < triggers.Count; i++)
		{
			var s = triggers[i];
			if (Vector3D.DistanceSquared(pos, s.Center) <= s.Radius * s.Radius) return true;
		}
		return false;
	}

	private static bool ShouldStartActiveGrid(Entity grid)
	{
		if (ProtectedGrids.Contains(grid)) return true;
		// Co-op host loading a save while seated: keep the host's ship active before HostWorld's first tick runs.
		if (!DedicatedRuntime.Requested && HasLiveHumanPilot(grid, requireOnlineSet: false)) return true;
		if (OnlineCharacters.Count > 0 && HasLiveHumanPilot(grid, requireOnlineSet: true)) return true;
		if (ObserverPositions.Count == 0 || !PlayerGridGuard.IsPlayerGroup(grid)) return false;
		if (!grid.Data.HasTransform()) return false;
		Vector3D pos = grid.Data.GetWorldTransform().Position;
		for (int i = 0; i < ObserverPositions.Count; i++)
			if (Vector3D.DistanceSquared(pos, ObserverPositions[i]) <= EnterRadiusSq) return true;
		return false;
	}

	private static bool HasLiveHumanPilot(Entity grid, bool requireOnlineSet)
	{
		bool found = false;
		try
		{
			grid.Get<CubeGridComponent>().VisitAllBlocksWithComponent<SeatComponent>(s =>
			{
				if (found || !s.HasPilot) return;
				if (s.Pilot is { } pilot)
				{
					if (requireOnlineSet ? OnlineCharacters.Contains(pilot) : PlayerIdentities.IsHuman(TeamPermissions.OwnerOf(pilot)))
						found = true;
				}
				else if (!requireOnlineSet)
				{
					found = true;
				}
			}, includeSubgrids: false);
		}
		catch (Exception) { }
		return found;
	}

	/// <summary>
	/// Called right before stripping ProcedurallyGeneratedTag / ManagedByWorldAreaTag on a server grid: if no online
	/// observer keeps the grid active right now, apply IgnoredByWorldAreaTag first so SpatialTriggerSystem never sees an
	/// untagged 1-tick gap.
	/// </summary>
	public static void TagBeforeUnmanaging(Entity? grid)
	{
		if (Off || grid == null || EngineCodec.IsDead(grid) || !IsHostingSession(CurrentServerSession())) return;
		try
		{
			if (!ShouldStartActiveGrid(grid)) SetIgnored(grid, true);
		}
		catch (Exception) { }
	}

	/// <summary>Marks entities active immediately (e.g. a respawn ship or newly spawned player character).</summary>
	public static void MarkActive(Entity? entity)
	{
		if (Off || entity == null || EngineCodec.IsDead(entity)) return;
		try
		{
			ProtectedGrids.Add(entity);
			SetIgnored(entity, false);
		}
		catch (Exception) { }
	}

	public static void MarkActive(IEnumerable<Entity>? entities)
	{
		if (Off || entities == null) return;
		foreach (var e in entities) MarkActive(e);
	}

	/// <summary>Server thread: reconciles IgnoredByWorldAreaTag across characters, grid groups, and floating objects.</summary>
	public static void Tick(Session session, HostWorld world)
	{
#if !PULSAR
		TickSelfTest(session, world);
#endif
		if (Off || !IsHostingSession(session) || session.IsUnloading) return;
		if (_session == null || !_session.TryGetTarget(out var prev) || !ReferenceEquals(prev, session))
		{
			_session = new WeakReference<Session>(session);
			_lastSweepMs = 0;
			_lastObserverCount = -1;
			_loggedFirstSweep = false;
			OnlineIdentities.Clear();
			OnlineCharacters.Clear();
			ProtectedGrids.Clear();
			ObserverPositions.Clear();
			ManagedAreaTriggers.Clear();
		}

		int currentObservers = world.CountOnlineTriggerObservers();
		long now = MpClock.NowMs();
		if (currentObservers == _lastObserverCount && now - _lastSweepMs < SweepIntervalMs) return;
		_lastSweepMs = now;
		_lastObserverCount = currentObservers;

		long t0 = Stopwatch.GetTimestamp();
		try
		{
			OnlineIdentities.Clear();
			OnlineCharacters.Clear();
			ProtectedGrids.Clear();
			ObserverPositions.Clear();
			ManagedAreaTriggers.Clear();
			world.FillTriggerObservers(session, OnlineIdentities, OnlineCharacters, ProtectedGrids, ObserverPositions);

			long worldAreaChars = 0;
			bool areaTriggersLoaded = false;
			bool loadAllAreas = false;
			foreach (var character in session.GetEntitiesOfType<CharacterLifeComponent>())
			{
				if (EngineCodec.IsDead(character)) continue;
				var life = character.Get<CharacterLifeComponent>();
				bool livingHuman = IsLivingHumanCharacter(character, life);
				bool active = OnlineCharacters.Contains(character);
				if (!active && livingHuman && OnlineIdentities.Contains(TeamPermissions.OwnerOf(character)))
				{
					active = true;
					OnlineCharacters.Add(character);
					if (character.Data.HasTransform()) ObserverPositions.Add(character.Data.GetWorldTransform().Position);
				}

				bool keepTriggerActive = active;
				if (!keepTriggerActive && livingHuman && character.Data.HasTransform())
				{
					if (!areaTriggersLoaded)
					{
						FillManagedAreaTriggers(session, ManagedAreaTriggers, out loadAllAreas);
						areaTriggersLoaded = true;
					}
					if (loadAllAreas || IsInsideAnyTrigger(character.Data.GetWorldTransform().Position, ManagedAreaTriggers))
					{
						keepTriggerActive = true;
						worldAreaChars++;
					}
				}
				SetIgnored(character, !keepTriggerActive);
			}

			long activeGroups = 0, suppressedGroups = 0;
			SeenGrids.Clear();
			foreach (var grid in session.GetEntitiesOfType<CubeGridComponent>())
			{
				if (grid.Scene == null || EngineCodec.IsDead(grid) || SeenGrids.Contains(grid)) continue;
				PlayerGridGuard.FillGroup(grid, GroupBuf, GroupDedup);
				bool isPlayer = false;
				bool forceActive = false;
				bool anyCurrentlyActive = false;
				for (int i = 0; i < GroupBuf.Count; i++)
				{
					var g = GroupBuf[i];
					SeenGrids.Add(g);
					if (!anyCurrentlyActive && !g.Data.Has<IgnoredByWorldAreaTag>() && !g.Data.Has<ProcedurallyGeneratedTag>() && !g.Data.Has<ManagedByWorldAreaTag>())
						anyCurrentlyActive = true;
					if (!isPlayer && PlayerIdentities.IsHuman(TeamPermissions.OwnerOf(g)))
						isPlayer = true;
					if (!forceActive && (ProtectedGrids.Contains(g) || (OnlineCharacters.Count > 0 && HasLiveHumanPilot(g, requireOnlineSet: true))))
						forceActive = true;
				}

				bool keepActive = forceActive;
#if !PULSAR
				if (_selfTestObserverPos is { } simPos)
				{
					for (int i = 0; i < GroupBuf.Count && !keepActive; i++)
					{
						var g = GroupBuf[i];
						if (g.Data.HasTransform() && Vector3D.DistanceSquared(g.Data.GetWorldTransform().Position, simPos) <= EnterRadiusSq)
							keepActive = true;
					}
				}
#endif
				if (!keepActive && isPlayer && ObserverPositions.Count > 0)
				{
					double thresholdSq = anyCurrentlyActive ? ExitRadiusSq : EnterRadiusSq;
					for (int i = 0; i < GroupBuf.Count && !keepActive; i++)
					{
						var g = GroupBuf[i];
						if (!g.Data.HasTransform()) continue;
						Vector3D pos = g.Data.GetWorldTransform().Position;
						for (int j = 0; j < ObserverPositions.Count; j++)
						{
							if (Vector3D.DistanceSquared(pos, ObserverPositions[j]) <= thresholdSq)
							{
								keepActive = true;
								break;
							}
						}
					}
				}

				if (keepActive)
				{
					activeGroups++;
					for (int i = 0; i < GroupBuf.Count; i++) SetIgnored(GroupBuf[i], false);
				}
				else
				{
					suppressedGroups++;
					for (int i = 0; i < GroupBuf.Count; i++)
					{
						var g = GroupBuf[i];
						// Intact procedural/world-area NPC grids are already excluded by Keen's own tags; skip archetype churn.
						if (!isPlayer && (g.Data.Has<ProcedurallyGeneratedTag>() || g.Data.Has<ManagedByWorldAreaTag>())) continue;
						SetIgnored(g, true);
					}
				}
			}

			foreach (var item in session.GetEntitiesOfType<FloatingObjectComponent>())
			{
				if (EngineCodec.IsDead(item) || item.Data.Has<ProcedurallyGeneratedTag>() || item.Data.Has<ManagedByWorldAreaTag>()) continue;
				SetIgnored(item, true);
			}

			ActivePlayerGridGroups = activeGroups;
			SuppressedGridGroups = suppressedGroups;
			PreservedWorldAreaCharacters = worldAreaChars;
			SweepCount++;
			if (!_loggedFirstSweep)
			{
				_loggedFirstSweep = true;
				GameLog.Instance.Info($"sector triggers: first sweep complete ({ObserverPositions.Count} observer(s), {worldAreaChars} world-area character(s), {activeGroups} active player grid group(s), {suppressedGroups} non-observer grid group(s), {TaggedOnAdd} tagged on spawn)");
			}
		}
		catch (Exception ex)
		{
			GameLog.Instance.WarnOnce("sector-triggers-sweep", "sector triggers: reconcile sweep failed: " + ex.Message);
		}
		finally
		{
			ManagedAreaTriggers.Clear();
			SeenGrids.Clear();
			GroupBuf.Clear();
			GroupDedup.Clear();
			LastSweepTicks = Stopwatch.GetTimestamp() - t0;
		}
	}

	private static bool SetIgnored(Entity entity, bool ignore)
	{
		bool has = entity.Data.Has<IgnoredByWorldAreaTag>();
		if (ignore)
		{
			if (has) return false;
			entity.Data.Set(default(IgnoredByWorldAreaTag));
			return true;
		}
		if (!has) return false;
		return entity.Data.TryRemove<IgnoredByWorldAreaTag>();
	}

#if !PULSAR
	private static readonly bool SelfTestRequested = MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "selftest-sectortriggers")
		|| Environment.GetEnvironmentVariable("Y51_SELFTEST_SECTORTRIGGERS") == "1";
	private static int _stStep;
	private static long _stNextMs;
	private static bool _stSpawning;
	private static Entity[]? _stRoots;
	private static List<Entity>? _stGrids;
	private static Entity? _stShip;
	private static Vector3D _stAnchor;
	private static int _stBaseEntities, _stBaseEncounters, _stSweepIdx;
	private static int _stUnmannedEntities, _stUnmannedEncounters, _stActiveEntities, _stActiveEncounters;
	private static Vector3D? _selfTestObserverPos;

	// Deterministic server self-test (-y51online:selftest-sectortriggers or Y51_SELFTEST_SECTORTRIGGERS=1):
	// 1. Spawns a dynamic player-owned ship with 0 players online and sweeps it across 15 untouched 4096 m space sectors.
	// 2. Simulates an online observer next to the ship and sweeps 8 more sectors to confirm procedural generation wakes up.
	// 3. Clears the simulated observer and verifies sectors dematerialize cleanly when nobody is near.
	private static void TickSelfTest(Session session, HostWorld world)
	{
		if (!SelfTestRequested || !world.WorldReady || session.IsUnloading) return;
		long now = MpClock.NowMs();
		if (now < _stNextMs) return;
		var proc = session.SessionComponents.TryGet<ProceduralGeneratorSessionComponent>();
		if (proc == null) { GameLog.Instance.Warn("selftest: sectortriggers: no ProceduralGeneratorSessionComponent"); _stStep = 99; return; }

		switch (_stStep)
		{
			case 0:
				_stNextMs = now + 3000;
				_stStep = 1;
				return;
			case 1:
				if (_stSpawning) return;
				_stSpawning = true;
				_stBaseEntities = proc.Entities.Count;
				_stBaseEncounters = proc.Encounters.Count;
				var worldSpawn = session.SessionComponents.TryGet<RespawnSessionComponent>()?.WorldSpawn ?? WorldTransform.Identity;
				_stAnchor = worldSpawn.Position + new Vector3D(15_000, 2_000, -15_000);
				SpawnSelfTestShip(session, _stAnchor, worldSpawn.Orientation);
				_stStep = 2;
				return;
			case 2:
				if (_stRoots == null) return;
				if (!Off)
				{
					foreach (var spawner in EncounterHelper.EnumerateEntities<EncounterSpawnerComponent>(_stRoots, null))
						foreach (var e in spawner.SpawnedEntities)
							if (e != null && !EngineCodec.IsDead(e)) SetIgnored(e, true);
				}
				_stGrids = HostWorld.ReleaseEncounter(session, _stRoots).Where(e => !EngineCodec.IsDead(e) && e.TryGet<CubeGridComponent>() != null).ToList();
				foreach (var g in _stGrids)
				{
					if (g.TryGet<OwnershipComponent>() != null) WorldSocial.SetOwner(g, PlayerIdentities.HotfixIdentity);
					g.TryGet<GridPhysicsComponent>()?.SetGridMotion(false);
				}
				_stShip = _stGrids.FirstOrDefault();
				if (_stShip == null) { GameLog.Instance.Warn("selftest: sectortriggers: test ship has no grid"); _stStep = 99; return; }
				_lastSweepMs = 0; // Force immediate reconcile
				_stBaseEntities = proc.Entities.Count;
				_stBaseEncounters = proc.Encounters.Count;
				_stSweepIdx = 0;
				_stNextMs = now + 1500;
				_stStep = 3;
				GameLog.Instance.Info($"selftest: sectortriggers: baseline proc entities={_stBaseEntities}, encounters={_stBaseEncounters}, guardOff={Off}");
				return;
			case 3:
				if (_stShip == null || EngineCodec.IsDead(_stShip)) { _stStep = 99; return; }
				if (_stSweepIdx < 15)
				{
					_stSweepIdx++;
					// Sweep straight across sectors [20..35, -2..0, -5..-4] where real SpaceEncounters reside.
					var p = new Vector3D(80_000.0 + _stSweepIdx * 4096.0, -6144.0, -18432.0);
					_stShip.Data.Teleport(new WorldTransform(p, Quaternion.Identity));
					_stNextMs = now + 250;
					return;
				}
				_stNextMs = now + 3000;
				_stStep = 4;
				return;
			case 4:
				_stUnmannedEntities = proc.Entities.Count - _stBaseEntities;
				_stUnmannedEncounters = proc.Encounters.Count - _stBaseEncounters;
				bool ignoredNow = _stShip != null && !EngineCodec.IsDead(_stShip) && _stShip.Data.Has<IgnoredByWorldAreaTag>();
				GameLog.Instance.Info($"selftest: sectortriggers: phase1 (unmanned 61 km sweep, 0 players): ignoredTag={ignoredNow}, deltaEntities={_stUnmannedEntities}, deltaEncounters={_stUnmannedEncounters}");
				if (Off)
				{
					CleanupSelfTestShip(session);
					_stStep = 99;
					return;
				}
				// Phase 2: simulate an online observer right at sector [31, -2, -5] (129024, -6144, -18432).
				_stStep = 5;
				_stNextMs = now + 200;
				return;
			case 5:
				if (_stShip == null || EngineCodec.IsDead(_stShip)) { _stStep = 99; return; }
				var targetPos = new Vector3D(31 * 4096.0 + 2048.0, -2 * 4096.0 + 2048.0, -5 * 4096.0 + 2048.0);
				_stShip.Data.Teleport(new WorldTransform(targetPos, Quaternion.Identity));
				_selfTestObserverPos = targetPos;
				_lastSweepMs = 0;
				_stNextMs = now + 3500;
				_stStep = 6;
				return;
			case 6:
				_stActiveEntities = proc.Entities.Count - _stBaseEntities;
				_stActiveEncounters = proc.Encounters.Count - _stBaseEncounters;
				bool activeIgnored = _stShip != null && !EngineCodec.IsDead(_stShip) && _stShip.Data.Has<IgnoredByWorldAreaTag>();
				GameLog.Instance.Info($"selftest: sectortriggers: phase2 (observer active at [31,-2,-5]): ignoredTag={activeIgnored}, deltaEntities={_stActiveEntities}, deltaEncounters={_stActiveEncounters}");
				// Phase 3: observer leaves -> ship gets IgnoredByWorldAreaTag again -> sectors unload.
				_selfTestObserverPos = null;
				_lastSweepMs = 0;
				_stNextMs = now + 4000;
				_stStep = 7;
				return;
			case 7:
				int afterLeaveEntities = proc.Entities.Count - _stBaseEntities;
				int afterLeaveEncounters = proc.Encounters.Count - _stBaseEncounters;
				bool reIgnored = _stShip != null && !EngineCodec.IsDead(_stShip) && _stShip.Data.Has<IgnoredByWorldAreaTag>();
				bool pass = _stUnmannedEntities == 0 && _stUnmannedEncounters == 0
					&& (_stActiveEntities > 0 || _stActiveEncounters > 0)
					&& reIgnored && afterLeaveEntities == 0 && afterLeaveEncounters == 0;
				GameLog.Instance.Info($"selftest: sectortriggers: {(pass ? "PASS" : "FAIL")} (unmanned=+{_stUnmannedEntities}/+{_stUnmannedEncounters}, active=+{_stActiveEntities}/+{_stActiveEncounters}, afterLeave=+{afterLeaveEntities}/+{afterLeaveEncounters}, reIgnored={reIgnored})");
				CleanupSelfTestShip(session);
				_stStep = 99;
				return;
		}
	}

	private static void CleanupSelfTestShip(Session session)
	{
		_selfTestObserverPos = null;
		if (_stGrids == null) return;
		var spawner = session.Get<IEntitySpawner>();
		PlayerGridGuard.Allow(() =>
		{
			foreach (var g in _stGrids)
				if (g != null && !EngineCodec.IsDead(g)) spawner.DeleteEntity(g);
		});
		_stGrids = null;
		_stShip = null;
	}

	private static async void SpawnSelfTestShip(Session session, Vector3D pos, Quaternion rot)
	{
		try
		{
			var encounters = session.SessionComponents.TryGet<EncounterSessionComponent>();
			var ship = RespawnShips.Catalog.FirstOrDefault(s => s.Space);
#pragma warning disable CS8600
			if (encounters == null || ship == null || !Singleton<DefinitionManager>.Instance.TryGetDefinition<PrefabDefinition>(ship.Prefab, out var prefab) || prefab == null)
#pragma warning restore CS8600
			{
				GameLog.Instance.Warn("selftest: sectortriggers: no space ship prefab");
				_stStep = 99;
				return;
			}
			_stRoots = await HostWorld.SpawnEncounter(session, encounters, prefab, new WorldTransform(pos, rot), missions: true);
		}
		catch (Exception ex)
		{
			GameLog.Instance.Warn("selftest: sectortriggers: ship spawn failed: " + ex.Message);
			_stStep = 99;
		}
	}
#endif
}
