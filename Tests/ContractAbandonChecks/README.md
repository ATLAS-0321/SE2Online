# ContractAbandonChecks

Automated verification harness for `ContractDeleteGuard.TryRemoveEndlessPrefix` (`acf457302153e244@0.18.26`, report `894579ed887a2af6012c52a1`).

## Verified Behavior
1. Without `ContractDeleteGuard`, invoking `ContractSessionComponent.TryRemoveEndlessContract(ContractId)` twice for the same endless contract while its 10-second removal timer is still pending posts an unhandled `ArgumentException` (`An item with the same key has already been added`) from the `async void` state machine to the active `SynchronizationContext`.
2. With `ContractDeleteGuard.Install(Harmony)`, the first `TryRemoveEndlessContract` call registers the pending removal timer in `_contractPendingRemoval`, a duplicate call for the same `ContractId` returns early without allocating a second timer or faulting `async void`, and a different `ContractId` still schedules normally.

## Run
```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/ContractAbandonChecks -- \
  "/media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
