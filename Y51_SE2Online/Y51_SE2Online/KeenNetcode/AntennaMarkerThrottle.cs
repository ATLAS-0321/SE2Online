using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.Game2.Simulation.GameSystems.Antennas;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Throttles AntennaMarkersSessionComponent.SendMovedMarkerPositions from 60 Hz to 8 Hz (125 ms).
/// Keen sends a separate SyncMarkerPositions NetworkStory to every connected client on every simulation tick whenever
/// any antenna moves, generating 60 stories/s per player outbound and 60 story completions/s per player inbound.
/// Skipping intermediate ticks leaves MovedMarkerCount and each marker's HasMoved flag intact so the next due tick
/// delivers the latest positions of all moved markers with the current ActiveMarkers count.
/// -y51online:markers:all restores 60 Hz marker syncing.
/// </summary>
internal static class AntennaMarkerThrottle
{
	private const long MinIntervalMs = 125;
	private static readonly bool Off = System.Linq.Enumerable.Contains(MpPlugin.LaunchArgs, MpOptions.Prefix + "markers:all");

	private sealed class State { public long LastSentMs; }
	private static readonly ConditionalWeakTable<AntennaMarkersSessionComponent, State> States = new();

	public static void Install(Harmony harmony)
	{
		if (Off) return;
		var send = AccessTools.Method(typeof(AntennaMarkersSessionComponent), "SendMovedMarkerPositions");
		if (send != null)
			harmony.Patch(send, prefix: new HarmonyMethod(typeof(AntennaMarkerThrottle), nameof(SendPrefix)));
	}

	private static bool SendPrefix(AntennaMarkersSessionComponent __instance)
	{
		long now = MpClock.NowMs();
		var state = States.GetOrCreateValue(__instance);
		if (state.LastSentMs != 0 && now - state.LastSentMs < MinIntervalMs)
			return false;
		state.LastSentMs = now;
		return true;
	}
}
