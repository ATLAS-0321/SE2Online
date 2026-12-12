# PR 2 stability guard checks

Requires .NET 9 and an installed Space Engineers 2 `Game2` directory. Verifies Harmony patch installation against real SE2 `4.1.1.97` assemblies and exercises unit/behavioral checks for:

- Fix A: `MotionSmoothing.ResetHost()`, scene mismatch guards in `HostPlay` and `HostTick`, and `HostWorld.Reset()` / `WorldGone()` hooks.
- Fix B: `KeenRespawn` tracked `_timer.Delay` cleanup and clean exit on `ClientRespawnSessionComponent.OnBeforeSessionUnloaded`.
- Fix C: `SteamDedicatedSession.HasAssignedAccount`, `LiveSteamId()`, and dynamic `TransportOptions.ResolveLocalId` over `LoopbackLink`.
- Fix D: `KeenGuards.OctreeMismatchFinalizer` on `BlockOctreeComponent.LogOperationDataMismatch`.

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/Pr2StabilityChecks -c Release -- "/path/to/SpaceEngineers2/Game2" "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
