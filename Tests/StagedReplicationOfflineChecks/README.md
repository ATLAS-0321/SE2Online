# StagedReplicationOfflineChecks

Regression checks for `StagedReplication.ClientCompletePrefix` filtering destroyed/unstaged entities from `InProcess.ClientSceneContext.AddPendingStagedEntitiesToScene` in both online and offline sessions.

## Run

```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/StagedReplicationOfflineChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
