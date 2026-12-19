# ToolInteractionGuardsChecks

Automated verification harness for dead-`InteractedEntity` transform guards in `ToolReach` (`aa5f12bab127f96a@0.18.26`, report `1e3e91f970b56ca3e120a857`).

## Verified Behavior
1. Without `ToolReach.Install`, reading `InteractedEntityProviderComponent.InteractionPoint` or `AreaIntegrityToolEntityDetectorComponent.WorldTransform` when `InteractedEntity` (or its `ParentData` ancestor in `Scene`) has already been destroyed throws `NullReferenceException` inside `EntityTransformFunctions.GetWorldTransform`.
2. With `ToolReach.Install`:
   - Live root entities and live child entities parented to a live ancestor with `WorldTransform` return the exact transformed `InteractionPoint`, `InteractionNormal`, and `AreaIntegrityToolEntityDetectorComponent.WorldTransform`.
   - When the target `DEntity` or its parent `DEntity` is removed from `Scene`, `InteractionPoint` and `InteractionNormal` return `null` cleanly instead of throwing, `AreaIntegrityToolEntityDetectorComponent.WorldTransform` returns `WorldTransform.Identity` (or uses valid overtime cache without throwing), and `InteractedEntityProviderServerComponent.TrySetInteraction` ignores dead entities cleanly.

## Run
```bash
DOTNET_ReadyToRun=0 ~/.dotnet/dotnet run --project Tests/ToolInteractionGuardsChecks -- \
  "/media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
