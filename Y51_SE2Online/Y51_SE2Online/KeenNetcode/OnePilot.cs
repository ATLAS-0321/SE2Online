using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Y51_SE2Online.Core;
using Y51_SE2Online.Engine;
using Y51_SE2Online.SyncEngine;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// One pilot per ship on the server (2.4's PassengerGate). SE2 4.0 takes a ship's flight input (control, angular,
/// target, orientation and look data) from any client without asking who sends it, so a second player in another
/// cockpit of the same ship steered it too. With the host's one-pilot setting on, the player who sat down first in one
/// of the ship's control seats flies it; flight input any other client sends for that ship is dropped before it is
/// applied. Passenger seats (beds, toilets, seats) are never control seats.
/// </summary>
internal static class OnePilot
{
	private static readonly HashSet<Type> ControlTypes = new()
	{
		typeof(ControlData), typeof(AngularControlData), typeof(TargetControlData), typeof(ControlReferenceOrientation), typeof(LookOffsetData)
	};

	// When each seat's current pilot was first seen in it: the earliest still seated flies the ship.
	private static readonly ConditionalWeakTable<SeatComponent, StrongBox<(Entity? Pilot, long Since)>> Seated = new();

	public static long Dropped;

	/// <summary>The host's one-pilot setting is on in this hosted world.</summary>
	internal static bool Enabled => AdminAccess.Hosting && (HostWorld.Current?.OnePilot ?? true);

	/// <summary>Flight input: what only the ship's pilot may send.</summary>
	internal static bool IsFlightInput(Type type) => ControlTypes.Contains(type);

	internal static void NoteDropped(long sender, long pilot)
	{
		if (Dropped++ == 0) GameLog.Instance.Info($"one pilot: identity {sender}'s flight input for a ship identity {pilot} flies is ignored (further ones counted)");
	}

	// Reused per-thread set for subgrid membership checks (cleared before returning so no entities are retained).
	[ThreadStatic] private static HashSet<Entity> _shipGrids;

	/// <summary>Identity of the player who has sat longest in one of the ship's control seats, or 0.</summary>
	internal static long PilotOf(Entity root)
	{
		long now = MpClock.NowMs(), best = long.MaxValue, owner = 0;
		if (root.Scene?.UserObject is Session session)
		{
			// Check seated living player characters (only ~player count, already cached during Inbound in Y51Replication)
			// instead of scanning every CockpitComponent in the world and calling GetAllGridsInShip() for other ships.
			HashSet<Entity> shipGrids = null;
			CubeGridComponent rootGrid = null;
			bool checkedSubgrids = false, hasSubgrids = false;
			try
			{
				if (Y51Replication.TryGetPassCharacters(session) is { } byOwner)
				{
					foreach (var entry in byOwner)
					{
						var list = entry.Value;
						for (int i = 0; i < list.Count; i++)
							ConsiderCharacter(list[i], entry.Key, root, now, ref best, ref owner, ref rootGrid, ref checkedSubgrids, ref hasSubgrids, ref shipGrids);
					}
				}
				else
				{
					foreach (Entity character in session.GetEntitiesOfType<CharacterLifeComponent>())
					{
						if (character.TryGet<CharacterLifeComponent>() is not { IsAlive: true }) continue;
						long charOwner = TeamPermissions.OwnerOf(character);
						if (charOwner == 0) continue;
						ConsiderCharacter(character, charOwner, root, now, ref best, ref owner, ref rootGrid, ref checkedSubgrids, ref hasSubgrids, ref shipGrids);
					}
				}
			}
			finally
			{
				shipGrids?.Clear();
			}
			return owner;
		}
		root.Get<CubeGridComponent>().VisitAllBlocksWithComponent((SeatComponent seat) =>
		{
			var pilot = seat.Pilot;
			if (pilot == null || seat.Entity.TryGet<CockpitComponent>() == null || PassengerSeats.IsPassengerSeat(seat.Entity)) return;
			var box = Seated.GetValue(seat, _ => new StrongBox<(Entity?, long)>((null, 0)));
			if (box.Value.Pilot != pilot) box.Value = (pilot, now);
			if (box.Value.Since < best) { best = box.Value.Since; owner = TeamPermissions.OwnerOf(pilot); }
		});
		return owner;
	}

	private static void ConsiderCharacter(Entity pilot, long pilotOwner, Entity root, long now,
		ref long best, ref long owner, ref CubeGridComponent rootGrid, ref bool checkedSubgrids, ref bool hasSubgrids, ref HashSet<Entity> shipGrids)
	{
		if (pilot.Scene is not { } s || !s.IsEntityAlive(pilot.DEntity)) return;
		if (pilot.TryGet<CharacterLifeComponent>() is not { IsAlive: true }) return;
		if (pilot.AsInterface<ISeatable>()?.CurrentSeat is not SeatComponent seat) return;
		if (!ReferenceEquals(seat.Pilot, pilot)) return;
		Entity block = seat.Entity;
		if (block == null || block.TryGet<CockpitComponent>() == null || PassengerSeats.IsPassengerSeat(block)) return;
		Entity grid = block.TryGet<CubeBlockComponent>()?.Grid?.Entity;
		if (grid == null) return;
		if (!ReferenceEquals(grid, root))
		{
			if (!checkedSubgrids)
			{
				checkedSubgrids = true;
				rootGrid = root.TryGet<CubeGridComponent>();
				hasSubgrids = rootGrid?.GridGraphHandler?.HasAnyConnection(root) == true;
			}
			if (!hasSubgrids) return;
			if (grid.TryGet<CubeGridComponent>()?.GridGraphHandler?.HasAnyConnection(grid) != true) return;
			if (shipGrids == null)
			{
				shipGrids = _shipGrids ??= new HashSet<Entity>(ReferenceEqualityComparer.Instance);
				shipGrids.Clear();
				foreach (Entity g in rootGrid.GetAllGridsInShip()) shipGrids.Add(g);
			}
			if (!shipGrids.Contains(grid)) return;
		}
		var box = Seated.GetValue(seat, static _ => new StrongBox<(Entity, long)>((null, 0)));
		if (box.Value.Pilot != pilot) box.Value = (pilot, now);
		if (box.Value.Since < best) { best = box.Value.Since; owner = pilotOwner; }
	}
}
