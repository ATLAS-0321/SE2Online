# PreviewHostClientPrefabChecks

Regression checks for `ReplicationStrategy.GetClientPrefab` and `PreviewHostComponent.AllocatePreview` / `CollectSubparts` when a projected/pasted block composite has no server-to-client prefab pairing.

## Run

```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/PreviewHostClientPrefabChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
