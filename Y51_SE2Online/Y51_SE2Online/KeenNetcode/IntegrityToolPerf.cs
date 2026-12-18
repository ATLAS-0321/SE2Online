using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Keen.Game2.Simulation.GameSystems.BlockPlacement;
using Keen.Game2.Simulation.GameSystems.BlockPlacement.Projections;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.Library.Mathematics;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Server-side fast paths for area welders and projection materialization:
/// 1. IntegrityToolComponent.TryWeld skips already-complete blocks (EffectiveBuildProgress >= 1f) instead of running
///    TransferEligibleItemsToPool on every intact block inside an area welder's sphere.
/// 2. GridProjectionsSessionComponent.TryPrepareMaterializationOB drops a dead item.CloneEOB() call whose return value
///    is immediately popped, avoiding a full-grid deep clone per projected block on standalone projections.
/// 3. GridProjectionsSessionComponent.CanMaterializeBlock skips PrepareForSpawn and collider queries for attached
///    projection blocks that have no face-adjacent block on the target grid to mount to.
/// -y51online:toolperf:off disables all three.
/// </summary>
internal static class IntegrityToolPerf
{
	private static readonly bool Off = System.Linq.Enumerable.Contains(MpPlugin.LaunchArgs, MpOptions.Prefix + "toolperf:off");
	private static bool _deadCloneRemoved;

	public static void Install(Harmony harmony)
	{
		if (Off) return;
		var tryWeld = AccessTools.Method(typeof(IntegrityToolComponent), "TryWeld");
		if (tryWeld != null)
			harmony.Patch(tryWeld, prefix: new HarmonyMethod(typeof(IntegrityToolPerf), nameof(TryWeldPrefix)));

		var prepare = AccessTools.Method(typeof(GridProjectionsSessionComponent), "TryPrepareMaterializationOB");
		if (prepare != null)
			harmony.Patch(prepare, transpiler: new HarmonyMethod(typeof(IntegrityToolPerf), nameof(RemoveDeadCloneTranspiler)));

		var canMaterialize = AccessTools.Method(typeof(GridProjectionsSessionComponent), nameof(GridProjectionsSessionComponent.CanMaterializeBlock));
		if (canMaterialize != null)
			harmony.Patch(canMaterialize, prefix: new HarmonyMethod(typeof(IntegrityToolPerf), nameof(CanMaterializePrefix)));
	}

	private static bool TryWeldPrefix(CubeBlockComponent block, ref ValueTuple<bool, bool> __result)
	{
		if (block == null || block.EffectiveBuildProgress < 1f) return true;
		__result = default;
		return false;
	}

	private static IEnumerable<CodeInstruction> RemoveDeadCloneTranspiler(IEnumerable<CodeInstruction> instructions)
	{
		var codes = new List<CodeInstruction>(instructions);
		int removed = 0;
		for (int i = 0; i + 1 < codes.Count; i++)
		{
			if ((codes[i].opcode == OpCodes.Call || codes[i].opcode == OpCodes.Callvirt)
				&& codes[i].operand is MethodInfo mi
				&& string.Equals(mi.Name, "CloneEOB", StringComparison.Ordinal)
				&& ((mi.IsStatic && mi.GetParameters().Length >= 1) || (!mi.IsStatic && mi.GetParameters().Length == 0))
				&& mi.ReturnType != typeof(void)
				&& codes[i + 1].opcode == OpCodes.Pop)
			{
				// Replace `call CloneEOB` with pops of all but its first argument (4.2 passes a cloning context too),
				// leaving the immediately following `pop` to discard the receiver.
				int extra = mi.IsStatic ? mi.GetParameters().Length - 1 : 0;
				codes[i].opcode = extra > 0 ? OpCodes.Pop : OpCodes.Nop;
				codes[i].operand = null;
				for (int k = 1; k < extra; k++) codes.Insert(i + 1, new CodeInstruction(OpCodes.Pop));
				removed++;
			}
		}
		if (removed > 0 && !_deadCloneRemoved)
		{
			_deadCloneRemoved = true;
			GameLog.Instance.Info($"tool perf: skipped {removed} dead CloneEOB() call(s) in GridProjectionsSessionComponent.TryPrepareMaterializationOB");
		}
		return codes;
	}

	private static bool CanMaterializePrefix(
		GridProjectionsSessionComponent __instance,
		ProjectionSourceComponent projection,
		ProjectionSourceComponent.ChildRef block,
		ref BuildResultEnum __result)
	{
		if (projection == null) return true;
		var grid = __instance.TryGetParentGrid(projection);
		if (grid == null || grid.CubeBlockStorage.CubeBlockCount == 0) return true;
		var ob = projection.TryGetOB(block);
		if (ob == null) return true;
		var childTransform = ob.TryGetOB<ChildTransformComponent, ChildTransformComponentObjectBuilder>();
		if (childTransform == null) return true;
		var def = ob.Definition.TryGetDefinition<CubeBlockComponent, CubeBlockDefinition>();
		if (def == null) return true;
		if (!HasAdjacentOrOccupyingBlock(grid, def, childTransform.Transform))
		{
			__result = BuildResultEnum.FailedMissingMountPoint;
			return false;
		}
		return true;
	}

	private static bool HasAdjacentOrOccupyingBlock(CubeGridComponent grid, CubeBlockDefinition def, RelativeTransform transform)
	{
		var enumerator = def.GetTransformedOccupiedCellGroups(transform);
		foreach (BoundingBoxI box in enumerator)
		{
			long sx = (long)box.Max.X - box.Min.X + 1;
			long sy = (long)box.Max.Y - box.Min.Y + 1;
			long sz = (long)box.Max.Z - box.Min.Z + 1;
			if (sx <= 0 || sy <= 0 || sz <= 0 || sx * sy * sz > 128) return true;

			// If the cell itself is already occupied, let Keen return FailedOccupiedGridCells cleanly.
			if (grid.GetBlock(box.Min) != null) return true;

			int minX = box.Min.X, maxX = box.Max.X;
			int minY = box.Min.Y, maxY = box.Max.Y;
			int minZ = box.Min.Z, maxZ = box.Max.Z;

			for (int y = minY; y <= maxY; y++)
			{
				for (int z = minZ; z <= maxZ; z++)
				{
					if (grid.GetBlock(new Vector3I(minX - 1, y, z)) != null || grid.GetBlock(new Vector3I(maxX + 1, y, z)) != null)
						return true;
				}
			}
			for (int x = minX; x <= maxX; x++)
			{
				for (int z = minZ; z <= maxZ; z++)
				{
					if (grid.GetBlock(new Vector3I(x, minY - 1, z)) != null || grid.GetBlock(new Vector3I(x, maxY + 1, z)) != null)
						return true;
				}
			}
			for (int x = minX; x <= maxX; x++)
			{
				for (int y = minY; y <= maxY; y++)
				{
					if (grid.GetBlock(new Vector3I(x, y, minZ - 1)) != null || grid.GetBlock(new Vector3I(x, y, maxZ + 1)) != null)
						return true;
				}
			}
		}
		return false;
	}
}
