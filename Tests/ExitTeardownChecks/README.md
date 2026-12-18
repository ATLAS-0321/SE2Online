# ExitTeardownChecks

Standalone verification for exit teardown hygiene (`VoiceChat` and `NetSession`):

1. Verifies `NetSession.Stop(reason, timeoutMs)` still joins a running `Y51_SE2Online-Net` thread when a prior non-blocking `Stop(..., 0)` already set `_stop`, while preserving the original stop reason and checking `NetSession.IsWine` resolution.
2. Verifies `VoiceChat.LeaveSession()` (called on world exit) and `VoiceChat.Shutdown()` (called on game exit, Steam shutdown, and plugin disposal) immediately detach native FMOD `SOUND_PCMREAD_CALLBACK` entries, drain queued voice packets, and output silence on any trailing native audio thread read.

## Run

```bash
DOTNET_ReadyToRun=0 dotnet run --project Tests/ExitTeardownChecks -- "<Game2 directory>" "Y51_SE2Online/bin/Release/Y51_SE2Online.dll"
```
