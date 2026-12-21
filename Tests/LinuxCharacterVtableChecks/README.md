# LinuxCharacterVtableChecks

Automated verification harness for the Linux Dedicated Server `VrCharacterController` `getBodyInfo` vtable guard on Space Engineers 2 Playtest `4.2.0.1565` (`1.0.0-beta`).

## Verified Behavior
1. **Harmony installation on SE2 `4.2.0.1565`:**
   - `LinuxCharacterVtableFix.Install` resolves and patches both `VrCharacterController.ReadBodyInfo` and `VrCharacterController.GetBodyInfo` in `VRage.Physics.dll` on Linux.
2. **PE export table resolution:**
   - `LinuxCharacterVtableFix.TryResolveExportRva` resolves `??_7vrRigidBodyCharacterController@@6B@` from the mapped PE image of `VRage.Physics.Native.dll` and rejects unknown symbols and truncated buffers.
3. **Vtable swap and exception-safe restore:**
   - `SwapVtablePrefix` and `RestoreVtableFinalizer` swap the instance vtable pointer to the Windows PE native vtable before calling `getBodyInfo`, stay idempotent when already native, and restore the Linux bridge vtable on return or exception.

## Run
```bash
DOTNET_ReadyToRun=0 DOTNET_ROLL_FORWARD=Major ~/.dotnet/dotnet run --project Tests/LinuxCharacterVtableChecks -- \
  "/media/atlas/Volume3/SteamLibrary/steamapps/common/SpaceEngineers2Playtest/Game2" \
  "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
