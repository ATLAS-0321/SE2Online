using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.DCS.Components;
using Keen.VRage.Multiplayer.Replications.FailureStrategies;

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
        harmony.Patch(AccessTools.Method(Panel, "OnGroupAdded"), new HarmonyMethod(typeof(NameSync), nameof(GroupAddedPrefix)));
        harmony.Patch(AccessTools.Method(Panel, "OnGroupRemoved"), new HarmonyMethod(typeof(NameSync), nameof(GroupRemovedPrefix)));
        harmony.Patch(AccessTools.Method(Panel, "OnGroupMoved"), new HarmonyMethod(typeof(NameSync), nameof(GroupMovedPrefix)));
        harmony.Patch(AccessTools.Method(Panel, "OnBlockAddedToGroup"), new HarmonyMethod(typeof(NameSync), nameof(BlockAddedPrefix)));
        harmony.Patch(AccessTools.Method(Panel, "OnBlockRemovedFromGroup"), new HarmonyMethod(typeof(NameSync), nameof(BlockRemovedPrefix)));
    }

    // The model whose own name already matches made the change and tells the grid once; the others follow it.
    private static bool GroupChangedPrefix(ControlPanelGroupModelServer __instance)
    {
        if (__instance.DisplayName == __instance._group.DisplayName) return true;
        __instance.DisplayName = __instance._group.DisplayName;
        return false;
    }

    internal readonly struct RepeatKey
    {
        public readonly string Op;
        public readonly object Grid;
        public readonly object Target;
        public readonly object Group;

        public RepeatKey(string op, object grid, object target, object group)
        {
            Op = op;
            Grid = grid;
            Target = target;
            Group = group;
        }

        // Compare by reference instead of boxed ValueTuple.Equals so R2R IEquatable<Entity> dispatch is never entered.
        public bool Matches(in RepeatKey other) =>
            string.Equals(Op, other.Op, StringComparison.Ordinal)
            && ReferenceEquals(Grid, other.Grid)
            && ReferenceEquals(Target, other.Target)
            && ReferenceEquals(Group, other.Group);
    }

    // The panel subscribes these handlers once per viewer, so one change calls them once per viewer: the first call
    // updates every viewer's model and the remaining calls of the same dispatch are skipped.
    // ponytail: duplicates are told apart by arguments within 50 ms; an identical second change inside that window is lost.
    [ThreadStatic] private static (RepeatKey Key, int Left, long At) _repeats;

    private static bool Repeat(in RepeatKey key)
    {
        var last = _repeats;
        if (last.Left <= 0 || !last.Key.Matches(in key) || Stopwatch.GetTimestamp() - last.At > Stopwatch.Frequency / 20) return false;
        _repeats.Left--;
        return true;
    }

    private static void ForEachViewer(StreamedControlPanelSessionComponent panel, Entity grid, in RepeatKey key, Action<ControlPanelListModel, ControlPanelGridModel> apply)
    {
        if (Repeat(in key)) return;
        int viewers = 0;
        foreach (var (list, grids) in panel._models)
        {
            if (!grids.TryGetValue(grid, out var gridModel)) continue;
            viewers++;
            apply(list, gridModel);
        }
        _repeats = (key, viewers - 1, Stopwatch.GetTimestamp());
    }

    private static bool GroupAddedPrefix(StreamedControlPanelSessionComponent __instance, Entity grid, GridGroup group)
    {
        ForEachViewer(__instance, grid, new RepeatKey("group+", grid, null, group), (list, gridModel) =>
        {
            var model = StreamedControlPanelSessionComponent.CreateEmptyGroupModel(group, gridModel);
            if (group.ParentGroup == null) gridModel.RootGroups.Add(model);
            else if (StreamedControlPanelSessionComponent.TryGetGroupModel(gridModel, m => m.Group == group.ParentGroup) is { } parent) parent.SubGroups.Add(model);
            else return;
            list.Groups.Add(model);
        });
        return false;
    }

    private static bool GroupRemovedPrefix(StreamedControlPanelSessionComponent __instance, Entity grid, GridGroup group)
    {
        ForEachViewer(__instance, grid, new RepeatKey("group-", grid, null, group), (list, gridModel) => __instance.TryRemoveGroupModel(gridModel, list, group));
        return false;
    }

    private static bool GroupMovedPrefix(StreamedControlPanelSessionComponent __instance, Entity grid, GridGroup group, GridGroup oldParent)
    {
        ForEachViewer(__instance, grid, new RepeatKey("group>", grid, oldParent, group), (_, gridModel) =>
        {
            var groupModel = StreamedControlPanelSessionComponent.TryGetGroupModel(gridModel, m => m.Group == group);
            if (groupModel == null) return;
            var from = oldParent == null ? gridModel.RootGroups : StreamedControlPanelSessionComponent.TryGetGroupModel(gridModel, m => m.Group == oldParent)?.SubGroups;
            var to = group.ParentGroup == null ? gridModel.RootGroups : StreamedControlPanelSessionComponent.TryGetGroupModel(gridModel, m => m.Group == group.ParentGroup)?.SubGroups;
            if (from == null || to == null) return;
            from.Remove(groupModel);
            to.Add(groupModel);
        });
        return false;
    }

    private static bool BlockAddedPrefix(StreamedControlPanelSessionComponent __instance, Entity grid, Entity block, GridGroup group)
    {
        ForEachViewer(__instance, grid, new RepeatKey("block+", grid, block, group), (list, gridModel) =>
        {
            var blockModel = __instance.TryGetBlockModel(block, list);
            var groupModel = StreamedControlPanelSessionComponent.TryGetGroupModel(gridModel, m => m.Group == group);
            if (blockModel == null || groupModel == null) return;
            blockModel.GroupModel = groupModel;
            groupModel.BlockIds.Add(blockModel.EntityId);
        });
        return false;
    }

    private static bool BlockRemovedPrefix(StreamedControlPanelSessionComponent __instance, Entity grid, SkipOnReplicationFail<Entity> block, GridGroup group)
    {
        Entity blockEntity = block.Value;
        if (blockEntity == null) return false;
        ForEachViewer(__instance, grid, new RepeatKey("block-", grid, blockEntity, group), (list, gridModel) =>
        {
            var blockModel = __instance.TryGetBlockModel(blockEntity, list);
            var groupModel = StreamedControlPanelSessionComponent.TryGetGroupModel(gridModel, m => m.Group == group);
            if (blockModel == null || groupModel == null) return;
            blockModel.GroupModel = group.ParentGroup == null ? null : StreamedControlPanelSessionComponent.TryGetGroupModel(gridModel, m => m.Group == group.ParentGroup);
            groupModel.BlockIds.Remove(blockModel.EntityId);
        });
        return false;
    }

}
