# WindTurbineIndicatorGuardChecks

Regression checks for `WindTurbineIndicatorComponent.UpdateState()` when `WindTurbinePlacementData` is present on a client entity before `WindTurbineDynamicData` arrives.

## Run

```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/WindTurbineIndicatorGuardChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
