# Facing under jitter

Requires .NET 9 and a built `Y51_SE2Online\bin\Release\Y51_SE2Online.dll`. It uses only `Sync.OwnInputBuffer`, `Sync.OwnCorrection` and `Sync.OwnInput`, so no game assembly is loaded.

```powershell
dotnet run --project Tests/FacingJitterChecks -c Release
```

The check plays 60 s of seeded mouse turning on the ground. The inputs go through the server's input buffer (adaptive and paced, as the server builds it). The answers go through the player's soft facing correction. Each scenario combines a network (steady, jittery with stalls of 0.15–1.2 s, a single long stall, packet loss) with a server rate (60 or 54 ticks/s). Every scenario runs twice: once with acks of guessed ticks sent as before, and once with them held (`-y51online:guessacks`).

What to expect:
- The steady and slow-server scenarios show no easing at all.
- Every scenario shows `server drift` 0.00. A non-zero value means the server applied an input's turn twice, or lost one.
- Held acks remove the easing for stalls up to the 60-tick hold.
- `ack gap ms` stays well under the player's 1500 ms fallback.

`FACING_TRACE=<run number>` prints that run every 250 ms, plus each change in the server drift. `FACING_EVENTS_FROM=<seq>` adds the input packets and server ticks around that input.

This check doesn't model Keen's physics (yaw only), a player's game skipping a tick when the server asks, or the server waiting for input while it catches up. A real stall on a live server is still the final check.
