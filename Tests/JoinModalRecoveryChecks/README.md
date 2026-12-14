# JoinModalRecoveryChecks

Standalone regression checks for the stuck non-cancellable `"Joining ..."` modal fix in `ClientWorld.MainTick` and `RejoinPolicy`.

## What it verifies

1. `RejoinPolicy` state-machine helpers (`IsPrePlayJoinStage`, `AfterLoadCompleted`, `IsOrphanedPrePlayLoad`, `PreClientTimeoutMs`):
   - `_loading` completing without throwing while `hasClient == false` faults out of active pre-play stages (and mid-load `Lost` on initial player joins where `rejoins == 0`) instead of advancing into `JoinStage.Loading`.
   - Terminal stages (`Failed`, `Rejected`, `Left`, `GaveUp`, `Idle`, `Playing`), auto-rejoin `Lost` (`rejoins > 0`), and `_left == true` are never overwritten.
   - Normal success (`hasClient == true`) preserves `AdvanceToLoading` and `AfterLateLoad` (`LateLoadResume`, `LateLoadLost`).
   - `PreClientTimeoutMs` returns 60 s before server accept, 210 s (> `OwnNet.SnapshotWaitMs` = 180 s) after accept while `hasClient == false`, and `null` once `hasClient == true`.
2. Real `ClientWorld.MainTick(GameAppComponent)` execution with bound `ClientSession` (`Accept != null`) and `JoinStatusUi.Holding` checks against the built `Y51_SE2Online.dll` and SE2 4.1.1.97 assemblies:
   - Completed `_loading` task with `app.Client == null` from `Connecting` and `Receiving` moves to `Failed` (player join) or `Lost` (auto-rejoin), flips `JoinStatusUi.Holding` from `true` to `false`, and turns `JoinProgress.Dialog` from non-cancellable `DialogKind.Download` into `DialogKind.Retry` / `DialogKind.Progress`.
   - Mid-load `Lost` on an initial player join (`rejoins == 0`) faults cleanly to `Failed` when `_loading` completes with `app.Client == null`, matching the throwing path, while auto-rejoin (`rejoins > 0`) preserves `Lost`.
   - `_backToMenu` calls `app.Disconnect()` when `app.Scene.MainMenu == null` and skips calling `Disconnect()` when already on the main menu (`app.Scene.MainMenu != null`).
   - Premature `Connecting -> Receiving` advance does NOT occur while `_preparing` / pre-load steps are pending (`_loadStarted == false`) even when `_session.Accept != null`, preventing a non-cancellable `DialogKind.Download` modal at the main menu.
   - Completed `_loading` task with `app.Client != null` advances normally to `Loading`, supports late-load recovery, and transitions `Loading -> Playing` cleanly while clearing `_loadStarted` and `_connectingSinceMs`.
   - Orphaned pre-play load recovery (`_loadStarted == true`, `_loading == null`, `!_isTransitioning`, `app.Client == null`) exits `Loading`/`Receiving`/`Building`/`WaitingForCharacter`, waits while `_isTransitioning` or `_loading` is active, and does not fire after reaching `Playing`.
   - Post-accept pre-client watchdog with bound `ClientSession` (`Accept != null`) does NOT falsely abort a valid world snapshot wait at 70 s, DOES time out a hung pre-client load past 210 s, and NEVER times out once `app.Client != null`.

## Running

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/JoinModalRecoveryChecks/JoinModalRecoveryChecks.csproj -- \
  "/path/to/SpaceEngineers2/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
