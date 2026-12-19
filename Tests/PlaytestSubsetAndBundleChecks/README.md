# PlaytestSubsetAndBundleChecks

Automated verification harness for SE2 Playtest `4.2.0.1565` (`1.0.0-beta9`) join crash fix (`aa5f12bab127f96a@1.0.0-beta9`, reports `7fd48dd07222f7a8ab5ef9e9`, `d433a1905dcf7017c436bde6`, `bf7d1e592e89b92c0ad3ae3f`).

## Verified Behavior
1. **Guard & streaming installation on SE2 `4.2.0.1565`:**
   - Every `KeenGuards.Install` guard (including `in-process replay data dead entity`, `scene command buffer dead entity`, and `bundle orphan entity parents`) and `Streaming.Install` patch cleanly against SE2 `4.2.0.1565`.
2. **Server scene subset enforcement (`Streaming.Tick`):**
   - `Streaming.Tick` updates `SceneSubsetServerSessionComponent.EnforcementEnabled` alongside `_configuration.EnforceSceneSubset` before `AdoptLoadedWorld` runs.
   - `ReplicationServerSessionComponent.SubsetEnforced` becomes `true`, `AdoptLoadedWorld` removes pre-loaded subset-managed grids from `_replicatedEntities` and marks them with `UnobservedTag`, and `IsSubsetManagedForReplication` returns `true` for child blocks on pre-loaded grids so they are no longer broadcast without their parent grid.
3. **Client orphan-parent pruning & unbuilt-stub safety (`KeenGuards`):**
   - `LegacyClientSessionComponent.InitializeObjectsAsync(ServerToClientEntityReplicationData)` and `GameEntitySerializer.BuildFromBundleAsync` prune child entries whose parent is `null`, an unbuilt stub, dead, or missing `HierarchyComponent` (including nested `HierarchyComponentObjectBuilder.Children`), queue pruned stubs for `OutOfProcessClientPeerTransportSessionComponent.RemoveMapping`, and preserve valid roots and children with live parents.
   - `LegacyClientSessionComponent.CollectPairedSubtree` and `Session.MarkEntityForClose` safely skip unbuilt `Entity` stubs without throwing `NullReferenceException`.
4. **Deferred command buffer replay safety (`KeenGuards`):**
   - `Scene.CommandBuffer.Replay` and `DataCommandBuffer.ReplayClient` / `ReplayServer` drop dead-entity commands in-place while replaying live-entity commands.
5. **Server `SessionIds.GetOrAssign` for subset-culled distant entities (`SessionIds`):**
   - Allocates and resolves a stable server `NetworkId` via `OutOfProcessServerPeerTransportSessionComponent.GetOrRegisterNetworkId` on live un-replicated server entities (so Admin `Everywhere` actions such as `Teleport to` work on 100+ km distant grids), reuses that `NetworkId` on subsequent replication, and ignores dead/stub/client entities.

## Run
```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/PlaytestSubsetAndBundleChecks -- \
  "/media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2Playtest/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
