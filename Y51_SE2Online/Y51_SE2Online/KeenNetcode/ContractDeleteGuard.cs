using System;
using HarmonyLib;
using Keen.Game2.Simulation.GameSystems.Encounters;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Abandoning a failed or endless contract crashed servers. The game deletes an abandoned contract from async void
/// timers (TryRemoveEndlessContract and the despawn wait), so any fault goes straight to the crash handler:
/// 1. DeleteContract faults when a contract was already deleted by the other path; skipped when no longer listed.
/// 2. TryRemoveEndlessContract unconditionally calls _contractPendingRemoval.Add(contract, cancellation), throwing
///    ArgumentException inside async void when an endless contract is abandoned or completed a second time within the
///    10-second removal delay; skipped when removal is already pending for that contract.
/// </summary>
internal static class ContractDeleteGuard
{
	internal static void Install(Harmony harmony)
	{
		harmony.Patch(AccessTools.Method(typeof(ContractSessionComponent), "DeleteContract"),
			prefix: new HarmonyMethod(typeof(ContractDeleteGuard), nameof(Prefix)), finalizer: new HarmonyMethod(typeof(ContractDeleteGuard), nameof(Finalizer)));
		var tryRemoveEndless = AccessTools.Method(typeof(ContractSessionComponent), "TryRemoveEndlessContract", new[] { typeof(ContractId) });
		if (tryRemoveEndless != null)
			harmony.Patch(tryRemoveEndless, prefix: new HarmonyMethod(typeof(ContractDeleteGuard), nameof(TryRemoveEndlessPrefix)));
	}

	private static bool Prefix(ContractSessionComponent __instance, ContractSessionComponent.LocalContract data)
		=> data != null && __instance._contracts.TryGetValue(data.Id, out var listed) && ReferenceEquals(listed, data);

	private static bool TryRemoveEndlessPrefix(ContractSessionComponent __instance, ContractId contract)
		=> __instance != null && __instance._contractPendingRemoval != null && !__instance._contractPendingRemoval.ContainsKey(contract);

	private static Exception Finalizer(Exception __exception)
	{
		if (__exception != null) GameLog.Instance.Warn("contracts: deleting a contract failed, skipped so the server keeps running: " + __exception);
		return null;
	}
}
