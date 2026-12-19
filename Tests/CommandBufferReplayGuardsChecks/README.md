# CommandBufferReplayGuardsChecks

Automated verification harness for `KeenGuards` command buffer replay guards:
- `DataCommandBuffer.ReplayServer` and `DataCommandBuffer.ReplayClient` (`96ee6d64b76c7858@0.18.26`, report `a7f2496abeb186b65a253469`)
- `Scene.CommandBuffer.Replay` (`aa5f12bab127f96a@0.18.26`, reports `1075bb3ad7950c72ccb05133`, `963a7d53503f6a06553f3440`)

## Verified Behavior
1. **Pre-fix reproductions:**
   - `Scene.CommandBuffer.Replay(Scene)` throws `NullReferenceException` in `Scene.TryGetDataPointer` -> `Scene.Archetype.TypeIndex` when a `DEntity` with recorded deferred `AddData`/`RemoveData` commands is destroyed before `Replay` runs.
   - `DataCommandBuffer.ReplayClient(Scene)` and `DataCommandBuffer.ReplayServer(ReplicationTranslationCloningContext, Scene)` throw `NullReferenceException` in `Scene.GetDataPointer` when a buffered command targets an `Entity` whose `DEntity` was already removed from `Scene`.
2. **Post-fix verification:**
   - `KeenGuards.Install` installs all guards with 0 failures (`52 of 52 installed`).
   - Mixed command buffers containing `[dead entity command, live entity command, dead entity removal]` skip only the dead entity records in-place and still apply the live entity's `WorldTransform` write cleanly in `Scene.CommandBuffer.Replay`, `DataCommandBuffer.ReplayClient`, and `DataCommandBuffer.ReplayServer`.

## Run
```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/CommandBufferReplayGuardsChecks -- \
  "/media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
