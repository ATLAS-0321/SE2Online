# Octree Split Guards Checks

Verifies the `KeenGuards` octree split consistency and removal guards against real SE2 `Game2.Simulation.dll` `BlockOctreeComponent` instances:

- Single-block grids whose `OccupiedGridCellsGroups` span non-adjacent cells no longer self-split recursively into a `StackOverflowException`.
- Multi-part blocks spanning disconnected octree subtrees merge with their connected group instead of splitting off or duplicating across split batches.
- Genuine multi-piece splits remain intact and mutually disjoint.
- `SplitDisconnectedBlocks` deduplicates batches, rejects splits that remove all blocks, caps recursion depth, and unwinds depth cleanly on exceptions.
- `OctreeRemoveFinalizer` suppresses mismatched leaf `ArgumentOutOfRangeException` on `BlockOctreeComponent.Remove`, frees unreferenced `_cubeBlocks` slots, and preserves slots still referenced by live octree leaves.

## Run

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/OctreeSplitGuardsChecks/OctreeSplitGuardsChecks.csproj -- "<Game2 directory>" "<Y51_SE2Online.dll>"
```
