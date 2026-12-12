using System.Collections.Generic;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Y51_SE2Online.NetHost;

namespace Y51_SE2Online.KeenNetcode;

internal static class LocalPlayer
{
	/// <summary>This game's player identity: the one the host assigned, else the game's local player.</summary>
	internal static long LocalIdentity(Session? session)
	{
		if (NetSession.Current?.Client?.IdentityId is long assigned and not 0) return assigned;
		return session?.SessionComponents.TryGet<ClientPlayersSessionComponent>() is { } players ? (long)players.LocalPlayerIdentity : 0;
	}

	internal static IEnumerable<Entity> GridsAround(Session session, Entity character, double pad)
	{
		var at = character.Data.GetWorldTransform().Position;
		foreach (Entity grid in session.GetEntitiesOfType<Keen.Game2.Simulation.WorldObjects.CubeGrids.CubeGridComponent>())
			if (BoundingBoxData.TryGetWorldOriented(grid.Data) is { } box && box.Inflate(pad).Contains(in at)) yield return grid;
	}
}
