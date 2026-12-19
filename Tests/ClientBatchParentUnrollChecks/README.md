# ClientBatchParentUnrollChecks

Automated verification harness for `Y51ClientTransport` orphan-parent pruning and unrolled-entity cleanup (`aa5f12bab127f96a@0.18.26`, reports `1075bb3ad7950c72ccb05133`, `963a7d53503f6a06553f3440`).

## Verified Behavior
1. **Orphan parent pruning (`PruneOrphanEntityChildren`):**
   - Child entries in `ServerToClientEntityReplicationData.EntityParents` whose parent is `null`, an unbuilt stub (`EntityAllocator.IsStub`), destroyed (`!Scene.IsEntityAlive`), marked leaving (`OwnIds.IsLeaving`), or missing `HierarchyComponent` are removed from `EntityBundle` (including nested `HierarchyComponentObjectBuilder.Children`), `EntitiesInBatch`, `EntityData`, and `EntityParents`, and their freshly allocated stubs are unpaired from `OwnIds`.
   - Valid root entities and child entities attached to live parents with `HierarchyComponent` remain intact in the same batch so they spawn without triggering `GameEntitySerializer.UnrollFailedSpawnIfNeeded()`.
2. **Unrolled dead-entity cleanup (`CleanupFreshObjects`):**
   - Entities destroyed by `GameEntitySerializer.UnrollFailedSpawnIfNeeded()` keep a non-null `CompositionData` (`EntityAllocator.IsStub == false`) while their `DEntity` is removed from `Scene` (`EngineCodec.IsDead == true`). `CleanupFreshObjects(fresh, stubsOnly: true)` now unpairs both unbuilt stubs and unrolled dead entities from `OwnIds` while preserving live entities.

## Run
```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/ClientBatchParentUnrollChecks -- \
  "/media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
