using System.Linq;
using HarmonyLib;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// The SE2 Playtest blocks a hosted world behind the "Multiplayer Needed" screen until another player connects.
/// SE2 Online worlds are played alone or with others as the host likes, so the screen's session component is never added.
/// </summary>
internal static class MultiplayerNeededSkip
{
	public static void Install(Harmony harmony)
	{
		var core = AccessTools.TypeByName("Keen.Game2.Client.UI.MultiplayerNeeded.MultiplayerNeededClientCoreComponent");
		if (core == null) return;
		harmony.Patch(AccessTools.GetDeclaredMethods(core).First(m => m.Name.EndsWith("ConfigureSession")),
			prefix: new HarmonyMethod(typeof(MultiplayerNeededSkip), nameof(Never)));
	}

	private static bool Never() => false;
}
