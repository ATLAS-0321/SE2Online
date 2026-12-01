using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.DCS.Components;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// Names in the control panel for every viewer. SE2's server keeps one control panel model per player who has it
/// open, but its group handlers only ever updated the first viewer's model (once per viewer subscription), and a group
/// renamed through one model was pushed back to the old name by every other viewer's model. On the client, an open
/// panel copied block and grid names once, so someone else's rename never showed until the panel was reopened.
/// </summary>
internal static class NameSync
{
    private static readonly Type Panel = typeof(StreamedControlPanelSessionComponent);

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ControlPanelGroupModelServer), "GroupOnPropertyChanged"), new HarmonyMethod(typeof(NameSync), nameof(GroupChangedPrefix)));
    }

    // The model whose own name already matches made the change and tells the grid once; the others follow it.
    private static bool GroupChangedPrefix(ControlPanelGroupModelServer __instance)
    {
        if (__instance.DisplayName == __instance._group.DisplayName) return true;
        __instance.DisplayName = __instance._group.DisplayName;
        return false;
    }
}
