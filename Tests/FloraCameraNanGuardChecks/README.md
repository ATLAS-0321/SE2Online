# FloraCameraNanGuardChecks

Regression checks for `FloraSectorEntityComponent` / `InstanceSparseOctree` guards against NaN camera/relative transforms (`ArithmeticException` in `Vector3I.Sign` on the render thread) and unloaded render root transforms.

## Run

```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/FloraCameraNanGuardChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
