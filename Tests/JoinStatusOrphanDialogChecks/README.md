# JoinStatusOrphanDialogChecks

Automated verification harness for preventing orphaned `"Joining ..."` modal dialogs when cancelling a join prompt (`Modified server` / `Download Workshop mods`) or resetting `ClientWorld`.

## Verified Behavior
1. While `OnlineSessionController` is actively `Joining` and `ClientSession.SealPrompt` is open, `JoinStatusUi.Apply` opens the `"Modified server"` dialog once.
2. As soon as `SealPrompt` is cancelled (`Result == false`) and while `OnlineSessionController.State` is `Stopping` (`Current.Join == true`), `JoinStatusUi.Apply` closes the active dialog and does not reopen a `"Joining ..."` progress dialog.
3. `ClientWorld.Reset()` invokes `JoinStatusUi.Close()`, disposing any active progress/download/prompt dialog so no orphaned `"Joining ..."` modal remains on screen after networking stops.

## Run
```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/JoinStatusOrphanDialogChecks -- \
  "/media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
