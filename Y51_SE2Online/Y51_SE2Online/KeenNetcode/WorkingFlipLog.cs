using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.Core;
using Keen.VRage.DCS.Components;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Logs blocks whose working state keeps switching (lights flickering online, not in singleplayer). A light follows the
/// server's Working value; the log shows whether the server flips it (power) or only the player's game does (replication).
/// </summary>
internal static class WorkingFlipLog
{
	private const int WindowMs = 60_000, ReportAt = 10;
	private static readonly Dictionary<Entity, int> Flips = new();
	private static long _windowStart;

	internal static void Install(Harmony harmony)
		=> harmony.Patch(AccessTools.Method(typeof(FunctionalBlockComponent), "OnWorkingChanged"), postfix: new HarmonyMethod(typeof(WorkingFlipLog), nameof(Postfix)));

	private static void Postfix(FunctionalBlockComponent __instance)
	{
		if (!MpPlugin.Online) return;
		long now = MpClock.NowMs();
		string? report = null;
		lock (Flips)
		{
			Flips[__instance.Entity] = Flips.GetValueOrDefault(__instance.Entity) + 1;
			if (now - _windowStart < WindowMs) return;
			var top = Flips.Where(f => f.Value >= ReportAt).OrderByDescending(f => f.Value).Take(5).ToList();
			if (top.Count > 0) report = string.Join(", ", top.Select(f => $"{f.Key.GetComposition()?.DebugNameShort ?? "block"} {f.Value}x"));
			Flips.Clear();
			_windowStart = now;
		}
		if (report != null) GameLog.Instance.Info($"blocks: working state switched often in the last minute on the {(SyncEngine.AdminAccess.Hosting ? "server" : "player's game")}: {report}");
	}
}
