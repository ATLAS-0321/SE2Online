using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;
using Keen.Game2.Simulation.GameSystems.BlockPlacement.Projections;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.PCU;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Y51_SE2Online.Core;
using Y51_SE2Online.Sync;

namespace Y51_SE2Online.SyncEngine;

internal static class TeamPermissions
{
	public static long Overrides;

	public static IMpLog? Log;

	internal static Func<Entity?, long>? OwnerOverride;

	internal static long OwnerOf(Entity? e)
	{
		if (OwnerOverride != null)
		{
			return OwnerOverride(e);
		}
		// The nearest ownership up the hierarchy (a block's grid, a subgrid's parent grid).
		for (int depth = 0; e != null && depth < 64; depth++)
		{
			OwnershipComponent ownership = e.TryGet<OwnershipComponent>();
			if (ownership != null)
			{
				return ownership.Owner;
			}
			e = e.TryGet<HierarchyComponent>()?.Parent;
		}
		return 0L;
	}

	// Where SE2 Online has no answer (NPC and unowned grids, "everyone may use" blocks, characters) the game's own rule
	// stands. Up to 0.18.0-pre4 team grids gave every player the owner's rights there: IsOwner said yes for another
	// player's character, and an "everyone may use" block opened its control panel to everyone.
	public static void IsOwnerPostfix(Entity entity, IdentityId owner, ref bool __result) => ApplyAccess(entity, owner, ref __result);

	public static void CanPlaceBlockPostfix(Entity target, IdentityId identity, ref bool __result) => ApplyAccess(target, identity, ref __result);

	public static void CanUseBlockActionPostfix(Entity block, Entity grid, IdentityId identity, ref bool __result) => ApplyAccess(block, identity, ref __result);

	public static void CanLinkGridsPostfix(Entity firstGrid, Entity secondGrid, ref bool __result) => ApplyLink(firstGrid, secondGrid, false, ref __result);

	public static void CanMergeGridsPostfix(Entity firstGrid, Entity secondGrid, ref bool __result) => ApplyLink(firstGrid, secondGrid, true, ref __result);

	private static bool ApplyAccess(Entity target, long actor, ref bool result)
	{
		if (AccessBypass.IsOn(actor)) { result = true; return true; }
		bool? access = WorldSocial.Access(target, actor);
		if (!access.HasValue) return false;
		if (access.Value && !result) Interlocked.Increment(ref Overrides);
		result = access.Value;
		return true;
	}

	private static bool ApplyLink(Entity first, Entity second, bool merge, ref bool result)
	{
		bool? firstAccess = WorldSocial.Access(first, OwnerOf(second));
		bool? secondAccess = WorldSocial.Access(second, OwnerOf(first));
		if (!firstAccess.HasValue || !secondAccess.HasValue) return false;
		result = first == second ? !merge : firstAccess.Value && secondAccess.Value;
		return true;
	}

	public static void IsFriendlyPostfix(IdentityId source, Entity target, ref bool __result)
	{
		long owner = OwnerOf(target);
		if (!PlayerIdentities.IsHuman(owner) || !PlayerIdentities.IsHuman(source)) return;
		__result = owner == (long)source || SameOnlineFaction(owner, (long)source);
	}

	/// <summary>Both identities are members of one SE2 Online faction (this game's view: the host's state, or a client's snapshot).</summary>
	internal static bool SameOnlineFaction(long a, long b)
	{
		if (ClientWorld.Current?.BoundSession is { } client)
			return client.Social?.Factions.Any(f => f.Members.Contains(a) && f.Members.Contains(b)) ?? false;
		if (HostWorld.Current?.Social is { } social)
			lock (social.Sync) return social.State.Factions.Any(f => f.Members.Contains(a) && f.Members.Contains(b));
		return false;
	}

	/// <summary>The SE2 Online faction of an identity, as this game sees it (like <see cref="SameOnlineFaction"/>); null without one.</summary>
	internal static (string Id, long[] Members)? OnlineFactionOf(long identity)
	{
		if (ClientWorld.Current?.BoundSession is { } client)
			return client.Social?.Factions.FirstOrDefault(f => f.Members.Contains(identity)) is { } mine ? (mine.Id, mine.Members.ToArray()) : null;
		if (HostWorld.Current?.Social is { } social)
			lock (social.Sync) return social.State.FactionOf(identity) is { } own ? (own.Id, own.Members.ToArray()) : null;
		return null;
	}

	// SE2 4.0 puts every player into one default faction, and its permission rule gives a faction member the owner's
	// access: every player owned every grid, was friendly to every turret and filled one shared PCU pool. In an SE2
	// Online session the faction is the player's SE2 Online faction. Research keeps the default faction: 4.0 stores
	// unlocks on it, and SE2 Online's shared/own research setting decides who gets them.
	public static bool InSameFactionPrefix(IdentityId playerA, IdentityId playerB, ref bool __result)
	{
		if (!AdminAccess.InSession) return true;
		__result = (long)playerA == (long)playerB || SameOnlineFaction((long)playerA, (long)playerB);
		return false;
	}

	private static WeakReference<PCUSessionComponent> _syncedPcu;

	public static bool PcuPoolPrefix(PCUSessionComponent __instance, IdentityId owner, ref IdentityId __result)
	{
		if (!AdminAccess.InSession && !Dedicated.DedicatedRuntime.Requested) return true;
		if (AdminAccess.InSession && __instance != null) EnsurePerPlayerPcuPools(__instance);
		__result = owner;
		return false;
	}

	// On dedicated servers and co-op hosts the savegame loads before hosting starts (when PcuPoolPrefix is not active yet),
	// so Keen accumulates all existing blocks into the default faction's pool instead of each owner's pool. Once per-player
	// pooling turns on, every player starts at 0 PCU and removing pre-existing grids drives their PCU negative. Rebuild the
	// server's _pcu table once per session from live grids and projections so per-player PCU limits stay accurate.
	private static void EnsurePerPlayerPcuPools(PCUSessionComponent pcu)
	{
		if (_syncedPcu != null && _syncedPcu.TryGetTarget(out PCUSessionComponent synced) && ReferenceEquals(synced, pcu)) return;
		Session session = pcu.Entity?.GetSession();
		if (session == null || session.SessionComponents.TryGet<PCUTrackerSessionComponent>() == null) return;
		_syncedPcu = new WeakReference<PCUSessionComponent>(pcu);
		try
		{
			Dictionary<IdentityId, int> pools = pcu._pcu;
			pools.Clear();
			long total = 0;
			foreach (Entity entity in session.GetEntitiesOfType<CubeGridComponent>())
			{
				OwnershipComponent own = entity.TryGet<OwnershipComponent>();
				if (own == null) continue;
				int gridPcu = PCUExtensions.GetPCU(entity.Get<CubeGridComponent>());
				if (gridPcu <= 0) continue;
				pools[own.Owner] = pools.TryGetValue(own.Owner, out int cur) ? cur + gridPcu : gridPcu;
				total += gridPcu;
			}
			foreach (Entity entity in session.GetEntitiesOfType<ProjectionPCUComponent>())
			{
				ProjectionPCUComponent proj = entity.Get<ProjectionPCUComponent>();
				int projPcu = proj.TotalPCU;
				if (projPcu <= 0) continue;
				IdentityId projOwner;
				if (proj._recordedOwner.HasValue) projOwner = proj._recordedOwner.Value;
				else if (entity.TryGet<OwnershipComponent>() is { } own) projOwner = own.Owner;
				else continue;
				pools[projOwner] = pools.TryGetValue(projOwner, out int cur) ? cur + projPcu : projPcu;
				total += projPcu;
			}
			// Subtract any not-yet-applied tick deltas because those entities are already reflected in the scene scan above.
			foreach (KeyValuePair<IdentityId, int> pending in pcu._pendingPcuChanges)
			{
				int next = (pools.TryGetValue(pending.Key, out int cur) ? cur : 0) - pending.Value;
				pools[pending.Key] = next;
			}
			foreach (var entry in pcu._streamedModels)
				entry.Value.Model.PCU = pools.TryGetValue(entry.Key, out int val) ? val : 0;
			Log?.Info($"team permissions: rebuilt per-player PCU pools ({pools.Count} owner(s), {total} PCU)");
		}
		catch (Exception ex)
		{
			Log?.WarnOnce("pcu-pool-rebuild", "team permissions: could not rebuild per-player PCU pools: " + ex.Message);
		}
	}
}
