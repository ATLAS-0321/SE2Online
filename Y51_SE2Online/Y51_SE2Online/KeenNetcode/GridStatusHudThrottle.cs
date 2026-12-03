using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.Game2.Simulation.StreamedUI;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Throttles the three linear <c>CubeBlockStorage.GetAllCubeBlocks()</c> scans inside
/// <see cref="GridStatusModelServer.Update"/> from 60 Hz (every server tick) to 4 Hz (250 ms) while keeping O(1)
/// cockpit indicators (power draw, dampeners, parking brake, mass, name) updated every tick.
/// On 200k+ PCU grids, Keen's unthrottled per-tick block scans otherwise burn ~4.5-5.0 ms/tick on the server main thread
/// per seated pilot. <c>-y51online:gridhud:all</c> restores Keen's 60 Hz full block scans.
/// </summary>
internal static class GridStatusHudThrottle
{
	private const long MinBlockScanIntervalMs = 250;
	private static readonly bool Off = (MpPlugin.LaunchArgs ?? System.Array.Empty<string>()).Contains(MpOptions.Prefix + "gridhud:all");

	private sealed class State
	{
		public long LastFullScanMs;
	}

	private static readonly ConditionalWeakTable<GridStatusModelServer, State> States = new();

	public static void Install(Harmony harmony)
	{
		if (Off) return;
		var update = AccessTools.Method(typeof(GridStatusModelServer), nameof(GridStatusModelServer.Update));
		if (update != null)
		{
			harmony.Patch(update, prefix: new HarmonyMethod(typeof(GridStatusHudThrottle), nameof(UpdatePrefix)));
		}
	}

	private static bool UpdatePrefix(GridStatusModelServer __instance)
	{
		if (__instance.Entity.Entity == null) return false;

		long now = MpClock.NowMs();
		var state = States.GetOrCreateValue(__instance);
		if (state.LastFullScanMs == 0 || now < state.LastFullScanMs || now - state.LastFullScanMs >= MinBlockScanIntervalMs)
		{
			state.LastFullScanMs = now;
			return true;
		}

		var grid = __instance._grid;
		if (grid != null)
		{
			var cfg = __instance._configuration;
			if (cfg != null)
			{
				// 4.2 reads usage from the distributor's stats instead of ResourceUsage/AvailableResourceUsage.
				var stats = (__instance._distributor?.TryGetResourceStats(cfg.EnergyResourceType.Name)).GetValueOrDefault();
				__instance.EnergyConsumed = (float)stats.ConsumedResources;
				__instance.EnergyConsumedMax = (float)stats.AvailableResources;
			}
			__instance.IsParkingBrakeEngaged = grid.HasActiveParkingBrake;
			__instance.DisplayName = grid.DisplayName;
			__instance.GridMass = grid.Entity?.TryGet<GridMassComputerComponent>()?.ComputedMass ?? 0f;
			__instance.DampenersEnabled = grid.Data.GetDampenerState() != DampenerState.Off;
		}
		return false;
	}
}
