# PhysicsConstraintBodyGuardChecks

Verification harness for the `PhysicsConstraintBaseComponent.TryAddConstraint` guard in `KeenGuards.cs` against the real Space Engineers 2 `VRage.Physics.dll` and `VRage.DCS.dll` assemblies.

## What it checks
1. All `KeenGuards` install cleanly and the Harmony prefix is attached to `PhysicsConstraintBaseComponent.TryAddConstraint`.
2. Reproduces the exact `67214cd2` crash (`Cannot add a constraint between two static bodies.` in `HavokLargeWorldManager.AllocateConstraint`) when a magnetic plate tries to lock onto an entity without a physics body, and verifies the guarded `TryAddConstraint` returns `false` without mutating `_constrained`.
3. Verifies empty, dead, missing-Entity, missing-`RigidBodyComponent`, and bodyless-self cases are rejected cleanly.
4. Verifies `HavokLargeWorldManager.AllocateConstraint` failure conditions (non-dynamic pair without both `StaticData`, null resolved Havok world, cross-cluster dynamic-dynamic pair) are rejected cleanly.
5. Verifies valid pairs (Static+Static, same-cluster Dynamic+Dynamic, Static+Dynamic) still pass through the guard and allocate constraints normally.

## Usage
```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/PhysicsConstraintBodyGuardChecks/PhysicsConstraintBodyGuardChecks.csproj -- "<path/to/SpaceEngineers2/Game2>" "<path/to/Y51_SE2Online.dll>"
```
