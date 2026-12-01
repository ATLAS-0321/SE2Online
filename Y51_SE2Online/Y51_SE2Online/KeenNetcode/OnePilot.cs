using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Y51_SE2Online.Core;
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
			// Query only CockpitComponent entities (archetype-indexed, typically dozens world-wide) instead of
			// VisitAllBlocksWithComponent, which scans every block in the grid + subgrids (tens of thousands on large ships).
			HashSet<Entity> shipGrids = null;
			try
			{
				foreach (Entity block in session.GetEntitiesOfType<CockpitComponent>())
				{
					var seat = block.TryGet<SeatComponent>();
					var pilot = seat?.Pilot;
					if (pilot == null || PassengerSeats.IsPassengerSeat(block)) continue;
					Entity grid = block.TryGet<CubeBlockComponent>()?.Grid?.Entity;
					if (grid == null) continue;
					if (!ReferenceEquals(grid, root))
					{
						if (shipGrids == null)
						{
							if (root.TryGet<CubeGridComponent>() is not { } rootGrid) return 0;
							shipGrids = _shipGrids ??= new HashSet<Entity>(ReferenceEqualityComparer.Instance);
							shipGrids.Clear();
							foreach (Entity g in rootGrid.GetAllGridsInShip()) shipGrids.Add(g);
						}
						if (!shipGrids.Contains(grid)) continue;
					}
					var box = Seated.GetValue(seat, static _ => new StrongBox<(Entity, long)>((null, 0)));
					if (box.Value.Pilot != pilot) box.Value = (pilot, now);
					if (box.Value.Since < best) { best = box.Value.Since; owner = TeamPermissions.OwnerOf(pilot); }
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
}
