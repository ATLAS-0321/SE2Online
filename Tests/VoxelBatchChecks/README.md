# Voxel batch ordering and render guard checks

Requires .NET 9 and an installed Space Engineers 2 `Game2` directory. Exercises `KeenGuards` (dynamic voxel stub anchor + null `_clipmap` and DCS `_InvocationStub` guards) and `Y51ClientTransport` (`Entity` batch serialization, non-blocking `BlobReplicationData.Stub` concurrency, failed stub cleanup, and stub filtering on `Destroy<Entity>`) directly against the compiled game assemblies and `Y51_SE2Online.dll`.

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/VoxelBatchChecks -c Release -- "/path/to/SpaceEngineers2/Game2" "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
