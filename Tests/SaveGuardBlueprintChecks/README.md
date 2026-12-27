# SaveGuardBlueprintChecks

Regression checks for `SaveGuard.Install` patching `EntityContainerSerializer<BlueprintMetadata>.ThrowInvalidEntities` (alongside `WorldSessionSaveGameMetaData`, `ManagedWorldAreaMetadata`, and `EncounterMetadata`).

## Run

```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/SaveGuardBlueprintChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
