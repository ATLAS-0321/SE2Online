# ClientLifecycleGuardsChecks

Standalone real-assembly regression checks for `Y51_SE2Online.KeenNetcode.ClientLifecycleGuards` against SE2 4.1.1.97 assemblies.

## What it verifies

1. All 20 Harmony patch targets install cleanly via `KeenGuards.Install` (`39 of 39 installed` with `VRage.Render12.dll` loaded).
2. `CharacterComponent.PositionUpdate` & `EntityParentDataUpdate.PositionUpdate` (both direct methods and `*_InvocationStub` mixed DCS chunks with `withRb = false` and `true`):
   - Healthy elements update transforms while orphaned children are skipped without NRE and queued for deferred `EntityParentData` removal in `Session.Update(bool)` postfix (`DrainStaleParents`).
   - Re-parented children are preserved on drain.
3. Weather / planet replication lifecycle:
   - `WeatherEventComponent.OnBundleAddedToScene` and `OnBeforeRemovedFromScene` survive null/stub/detached planets without dereferencing `Planet.Scene.UserObject`.
   - `WeatherModifierRenderComponent.OnAddedToScene`, `SpawnEntity`, and `OnBeforeRemovedFromScene` defer cleanly when the planet is missing/stub/component-less, and `PlanetEnvironmentRenderComponent.OnAddedToScene` postfix recovers both deferred `WeatherEventComponent` (`_planet.IsActive -> true`) and deferred `WeatherModifierRenderComponent`.
   - `CameraWeatherEffectsComponent.UpdateActiveWeatherEvent` and `UpdateActiveWeatherEvent_InvocationStub` skip weather volumes whose planet is missing/stub without throwing on DCS worker threads.
   - `ClosestPlanetFinderComponent.OnFindClosestPlanet`, `OnFindClosestPlanet_InvocationStub`, and `OnBeforeRemovedFromScene` handle null `_planetsTrigger` and dead trigger entities safely.
4. Render12 shadow & environment streaming roots:
   - `RootEntityComponent.OnRemovedFromScene` postfix clears matching `LocalShadowsStreamingRoot` and `LocalEnvironmentRoot` on `SettingsManager._renderView` while preserving unrelated roots.
   - `ShadowPriorityUpdateContext.BeginWarp` read-only prefix returns `ShadowStreamingPosition == null` for a recycled `ParticleEffectEntityComponent` slot without throwing `InvalidCastException` and without mutating `SettingsManager._renderView` from a worker thread.
   - `SceneManager.Tick` prefix and `Cascade.ComputeCascadeView` prefix sanitize both `LocalShadowsStreamingRoot` and `LocalEnvironmentRoot` on the single render thread.
   - Valid `RootEntityComponent` entities in both `SceneManager._allEntities` and `SceneManager._stagedEntities` are preserved; missing/stale `RenderId`s are cleared cleanly.

## Running

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/ClientLifecycleGuardsChecks/ClientLifecycleGuardsChecks.csproj -- \
  "/path/to/SpaceEngineers2/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
