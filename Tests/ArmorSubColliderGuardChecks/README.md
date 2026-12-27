# ArmorSubColliderGuardChecks

Regression checks for `GridPhysicsComponent.TryGetArmorBlockFromSubCollider` / `GetBlockForColliderIndex` when `SectorColliders` still contains destroyed `DEntity` entries before a remesh commits.

## Run

```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/ArmorSubColliderGuardChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
