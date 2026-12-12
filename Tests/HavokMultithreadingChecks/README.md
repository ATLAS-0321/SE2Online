# Havok multithreading checks

Requires .NET 9 and an installed Space Engineers 2 `Game2` directory. Verifies `HavokMultithreading` against the real `VRage.Physics.Native.dll` PE image/vtables, installs all Harmony hooks against the real `VRage.Physics.dll`, and runs `ResolveTotalThreads` low-RAM/low-commit unit tests.

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/HavokMultithreadingChecks -c Release -- "/path/to/SpaceEngineers2/Game2" "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
