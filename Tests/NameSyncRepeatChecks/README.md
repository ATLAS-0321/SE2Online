# NameSyncRepeatChecks

Real-assembly regression check for `Y51_SE2Online.SyncEngine.NameSync` against SE2 4.1.1.97 assemblies (`VRage.DCS.dll`, `Game2.Simulation.dll`, `0Harmony.dll`).

## What it verifies

1. `NameSync.Install` cleanly patches `ControlPanelGroupModelServer.GroupOnPropertyChanged` and all 5 per-viewer handlers on `StreamedControlPanelSessionComponent` (`OnGroupAdded`, `OnGroupRemoved`, `OnGroupMoved`, `OnBlockAddedToGroup`, `OnBlockRemovedFromGroup`).
2. Multi-viewer dispatches (`viewers == 2`, `Left == 1`, invoking each handler twice back-to-back as `CubeGridGroupsComponent` signals do when two players have the control panel open on the same grid):
   - Zero `System.EntryPointNotFoundException` on `Entity` (`IEquatable<Entity>` R2R interface dispatch is never entered).
   - Both viewers' `ControlPanelListModel` and `ControlPanelGridModelServer` instances are updated exactly once on the first invocation, and the duplicate second invocation is suppressed cleanly for `OnGroupAdded`, `OnBlockAddedToGroup`, `OnBlockRemovedFromGroup`, `OnGroupMoved`, and `OnGroupRemoved`.
   - Distinct operations, blocks, or groups within the 50 ms window are not suppressed, and identical operations after >55 ms run normally.

## Running

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/NameSyncRepeatChecks -- "<Game2 directory>" "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
