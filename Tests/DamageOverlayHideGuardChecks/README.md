# DamageOverlayHideGuardChecks

Regression checks for `DamageUIOverlaySessionComponent.Hide` guard against stale fade-out callbacks after `HideAll()` or null `ScreenView` handles.

## Run

```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/DamageOverlayHideGuardChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
