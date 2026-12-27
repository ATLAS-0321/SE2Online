# RenderEntityHandlerGuardsChecks

Standalone regression checks against SE2 `4.1.1.97` (`VRage.Render12.dll` + `VRage.DCS.dll`) for `SceneManager` render entity command replay guards (crash report `f1ed4896`).

## Run

```bash
DOTNET_ReadyToRun=0 timeout 30 ~/.dotnet/dotnet run --project Tests/RenderEntityHandlerGuardsChecks -- \
  /media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2 \
  Y51_SE2Online/bin/Release/Y51_SE2Online.dll
```
