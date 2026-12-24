# SharedMotionDeadEdgeChecks

Verification harness for the `HavokSharedMotionConstraintManager` and `MultiEntitySharedMotionSessionComponent` dead-entity guards in `KeenGuards.cs` against the real Space Engineers 2 `VRage.Physics.dll` and `VRage.DCS.dll` assemblies.

## What it checks
1. All `KeenGuards` install cleanly and Harmony patches are attached to `HavokSharedMotionConstraintManager.ReconcileEdge`, `MultiEntitySharedMotionSessionComponent.ResolveStaticAnchor`, and `MultiEntitySharedMotionSessionComponent.RemoveFromGroup`.
2. Reproduces the exact `b3c5f1bf` crash (`NullReferenceException` in `ReconcileEdge -> AreOnSameWorld -> GetContext(b).TryGet<BodyProxy>()` when a body migrates while `_connections` still references a destroyed peer) and verifies `OnBodyBecameSimulated` purges the dead edge, clears pending anchors, and releases the alive peer from its forced-static group.
3. Verifies a dead anchor in `_pendingAnchors` is stripped directly without calling `ResolveStaticAnchor` on the dead entity.
4. Verifies healthy same-world shared-motion grouping/ungrouping and the existing `SharedMotionFinalizer` continue working normally.
5. Verifies direct `ResolveStaticAnchor(dead)`, `RemoveFromGroup(dead)`, and `ProcessRemoval(dead, alive)` clean up `_groups` and detach lone alive peers without throwing `NullReferenceException`.

## Usage
```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/SharedMotionDeadEdgeChecks/SharedMotionDeadEdgeChecks.csproj -- "<path/to/SpaceEngineers2/Game2>" "<path/to/Y51_SE2Online.dll>"
```
