# HavokAndSaveWaitGuardsChecks

Real-assembly verification for `KeenGuards` disposed Havok collider query guards and `WorldSessionComponent.WaitForSavingToFinish` caller-thread continuation hopping against SE2 4.1.1.97 assemblies.

## What it verifies

1. `KeenGuards.Install` installs 100% of registered guards (`installed == total`) with zero warnings.
2. All 19 Havok collider query Harmony prefixes (`6` on `HavokShape`, `6` on `LargeColliderBase`, and `7` on `HkColliderQueryDispatcher`):
   - Disposed `HavokShape` (`Handle == 0`) and disposed `LargeColliderBase` (`_referenceCount <= 0`) short-circuit `CastRay`, `CastCollider`, `QueryAabb`, `QueryPoint`, `QueryCollider`, and `AppendGeometry` cleanly without calling into `VRage.Physics.Native.dll`.
   - Alive target colliders queried against a disposed `args.Collider` in `CastCollider` and `QueryCollider` also short-circuit cleanly.
   - Direct `HkColliderQueryDispatcher` calls (`CastRay`, `CastShape`, `QueryAabb`, `QueryGeometry`, `QueryLeaves`, `NearestPointsToPoint`, `NearestPointsToCollider`) with a zeroed native shape handle short-circuit before the P/Invoke boundary.
3. `WorldSessionComponent.WaitForSavingToFinish` caller-queue hop:
   - When `WaitForSavingToFinish()` is initiated on a thread owning a `Keen.VRage.Library.Threading.SynchronizationContext` (`Main Thread`) and `_isSavingCompletionSource` completes on a background `In-Process Server Thread`, the returned `Keen.VRage.Library.Threading.Task` does not resume UI continuations inline on the server thread; instead it queues onto the caller's `ContinuationQueue` and resumes (or rethrows faults) on the caller thread.

## Running

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/HavokAndSaveWaitGuardsChecks -- "<Game2 directory>" "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
