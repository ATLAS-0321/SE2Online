# HavokMigrateBodiesOriginChecks

Regression checks for `KeenGuards` cluster-migration origin validation (`HavokLargeWorldManager.MigrateBodies`, `ReorderClusters`, `UpdateAddedEntityCluster`, `UpdateStaticEntityCluster`, and `MultiEntitySharedMotionSessionComponent.CollectGroupMembers`).

## Run

```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/HavokMigrateBodiesOriginChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
