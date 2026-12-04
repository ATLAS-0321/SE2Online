using System;
using HarmonyLib;
using Keen.Game2.Simulation.GameSystems.Encounters;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Abandoning a failed contract crashed servers. The game deletes an abandoned contract from async void timers
/// (TryRemoveEndlessContract and the despawn wait), so any fault in DeleteContract goes to the crash handler; a contract
/// already deleted by the other path faults on its second delete. The guard skips a contract that is no longer
/// listed and logs any other fault instead of crashing.
/// </summary>
internal static class ContractDeleteGuard
{
	internal static void Install(Harmony harmony)
		=> harmony.Patch(AccessTools.Method(typeof(ContractSessionComponent), "DeleteContract"),
			prefix: new HarmonyMethod(typeof(ContractDeleteGuard), nameof(Prefix)), finalizer: new HarmonyMethod(typeof(ContractDeleteGuard), nameof(Finalizer)));

	private static bool Prefix(ContractSessionComponent __instance, ContractSessionComponent.LocalContract data)
		=> data != null && __instance._contracts.TryGetValue(data.Id, out var listed) && ReferenceEquals(listed, data);

	private static Exception? Finalizer(Exception? __exception)
	{
		if (__exception != null) GameLog.Instance.Warn("contracts: deleting a contract failed, skipped so the server keeps running: " + __exception);
		return null;
	}
}
