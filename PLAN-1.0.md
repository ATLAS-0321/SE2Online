# SE2 Online 1.0.0 on SE2 4.2

Worktree `D:\SE2Online-port\wt-190`, branch `dev-1.0.0` (from 0.18.8, e4c4019). Target game is the playtest install
`G:\SteamLibrary\steamapps\common\SpaceEngineers2Playtest\Game2` (SpaceEngineers2.dll 4.2.0.1334). Decompiled reference is
`C:\Users\Albin\.se2-dev\game-code` at 4.2.0.1326 (HEAD). Diffs against 4.0 come from `git diff a291b0479 HEAD`. Game paths below
are relative to its `Decompiled/` folder.

## Scope (user, 2026-12-01)

1. Dedicated server stays SE2 Online's own netcode, transport, replication, HeadlessEngine and runner. It only gets ported to 4.2.
2. Co-op means a player hosting from the game client. It moves onto Keen's 4.2 co-op netcode, with SE2 Online's features
   layered on top. Keen's own 4.2 co-op features (cloud worlds, join codes, invites, prediction) keep working.
3. Both paths ship in one DLL. The switch is the session type at runtime, never a compile symbol, for anything the
   dedicated server uses.

Players joining an SE2 Online dedicated server still run our client netcode. Only co-op sessions run Keen's.

## What Keen ships in 4.2

### Co-op

Co-op is always on, because `GameFeatureConfig.MultiplayerEnabled` no longer exists. Every local game hosts a hidden
Steam lobby. `LocalGameBuilderServerProviderComponent` adds `GameSessionHostComponent` with `SessionType = Hidden`
(`GameSessionHostComponent.cs:50`, then `SteamGameSessionsEngineComponent.cs:39`). Players join in three ways:

- by invite, through `IGameSessionsService.JoinSessionRequested` and then `TransitionToNetworkGame`
- by join code (`MultiplayerScreenViewModel.JoinViaCode`)
- through a cloud world

The `FriendsCanJoin` world setting flips the lobby between Hidden and Public (`JoinableTypeHostSessionComponent.cs:47`).

On the wire, `SteamSocketsPeerToPeerSession` carries messages of up to 524,287 bytes on 256 channels. Channel 255
carries loss reports and channel 254 carries auth tickets. `BufferedPeerToPeerSession` fragments larger messages.
Replication to remote peers is OutOfProcess. The host's own client pairs InProcess with the server objects.
`CustomNetworkId` (`VRage.Multiplayer/.../Transport/CustomNetworkId.cs:30`) wraps a `NetworkId` or a key that clients
predict for procedural space, planet and flora objects.

Client prediction is now real. The parts are:

- `PredictionOwnershipSessionComponent` and `PredictionSessionComponent`
- `MotionPredictionSessionComponent`, which runs the client timeline ahead of the server
- `PossessionSessionComponent.cs:34`, which keeps control on the server

Motion prediction is on only for remote clients (`GameClientWorldBuilder.cs:85`).

### Persistent world

A persistent world is a "cloud world" that players host, with snapshots stored in the cloud (`ICloudBasedWorldsService`).
One member holds an exclusive lease with a heartbeat (`TryAcquireWorldLeaseAsync` :72) and hosts the world. Other members
connect to that host (`CloudWorldBootstrapLoaderComponent.cs:33`, :299). Snapshots upload through
`CloudWorldSessionStorageComponent`. Joining players become members automatically (`GameHostCloudWorldComponent.cs:33`).
Nobody can play the world while no member holds the lease.

### Dedicated server

4.2 ships a dedicated mode inside `SpaceEngineers2.exe` (`-dedicatedServer`, `Program.cs:82`), built by
`DedicatedServerGameLoaderComponent`. It listens on 0.0.0.0:27015 through `GameSessionDedicatedServerComponent`. There is
no separate exe and no new assemblies.

### Gaps that SE2 Online's features fill

- Admission only checks version, a full server and mods (`GameServerNetworkingComponent.HandleClientHello` :319). Keen has
  no password, ban, kick or whitelist.
- `CoreValidators.HasAdminAccess` returns true for everyone (`VRage.Game/.../CoreValidators.cs:99`).
  `CommonValidators.ValidateControlled` and `ValidateGamePlayer` (:53, :57) have empty bodies.
- Keen has no chat, MOTD, server info, scheduled restarts or RCON.

### Bootstrap rewrite, the biggest API change

`GameAppComponent` lost `Server`, `Client`, `ServerSession`, `ClientSession`, `_isTransitioning`, `GameData`,
`Disconnect` and `EnableTransitionDelay`. That file has 2,771 lines deleted. The running worlds now live on
`GameAppComponent.GameBootstrap`, as `GameServer` and `GameClient` of type `LoadedGame`, built by bootstrap
components under `SpaceEngineers2/Keen/Game2/Bootstrap/Game/` (Local, NetworkClient, DedicatedServer, CloudWorld).
`GameApp` became `Keen.Game2.Game2` (`Game2.cs:109`).

## Map of SE2 Online's layers

| Layer | Folder (files) | Dedicated path | Co-op path on Keen 4.2 |
|---|---|---|---|
| Wire, links, fragments, acks | `Net/` (43) | keep, port | not used; feature messages ride a Keen channel (see Step 2) |
| Steam host, lobby, joins | `Steam/` (9), `NetHost/` (3) | keep, port | drop for co-op; Keen's lobby, invites and join codes take over; keep our directory listing for dedicated |
| Entity replication, stories, signals | `Engine/` (28), most of `Sync/` (171) | keep, port | drop for co-op; Keen replicates |
| Own prediction, smoothing, playout | `KeenNetcode/OwnMotion`, `MotionSmoothing`, `AnimPlayout`, `ClientClock`, `OwnStatePrediction` | keep for dedicated clients | drop for co-op; Keen 4.2 predicts |
| Feature messages (chat, admin, permissions, rules, roster, pings, trade, GPS, factions UI) | `Sync/HostSession.*`, `TextMessage`, `PlayerRoster`, `Permissions*`, `SyncEngine/*Ui` | keep | shared code, new carrier |
| Gameplay rules patched into Keen's simulation (`ServerAccess`, `PvpRules`, `TurretRelations`, `ResourceMultipliers`, `KeenGuards`) | `KeenNetcode/`, `SyncEngine/` | keep | shared; they patch the server simulation that both paths run |
| UI (menus, F-keys, HUD, screens) | `SyncEngine/` (136) | keep | shared; only the menu entry points differ |
| Headless runner, RCON, perf, mods | `Dedicated/` (11), `Core/` (50) | rebuild on 4.2's dedicated bootstrap | not used |

### Features that need a second implementation on the co-op path

- **Join gate** (password, bans, whitelist, version). Patch `GameServerNetworkingComponent.HandleClientHello` and
  `RejectPeer` (:428). Today the gate is our `HostSession.HandleJoin`.
- **Admin identity.** Patch `CoreValidators.HasAdminAccess` so only the host and our admins pass.
- **Player list and join/leave events.** Feed them from `ConnectedUsersServerSessionComponent`
  (`OnClientConnected`/`Disconnected` :640/657) instead of our `ClientSession`.
- **Kick.** Use `CloseConnection(user, ConnectionFailureReason)` on Keen's session.
- **Feature-message carrier.** Restore `Net/KeenLink.cs` and `KeenNetcode/Fragments.cs` from `f4cccb2^`. They rode
  channels 120 to 122 of Keen's `IPeerToPeerSession` on 4.0. They need the new `SendMessage` result and `MaxMessageSize`.
- **Late-join staged spawns, own-identity carry-over and same-account instances.** Check each one against 4.2 before
  porting. Keen's new possession and prediction code may already cover them.

### Shared code (one implementation)

These run on both paths and only need a session-type check where they read the transport:

- chat
- MOTD and server info
- custom rules and their UI
- permissions and access rules (`ServerAccess*`)
- factions UI, GPS share, trade, nametags, emotes
- PvP rules and turret relations
- resource multipliers
- proximity voice capture and playback (the relay differs per carrier)
- control panel groups
- all F-key screens

### Runtime switch

`OwnHost.For(session)` decides whether a session runs our netcode (`Engine/OwnHost.cs:25`). Add one
`SessionKind { Dedicated, DedicatedClient, Coop }` there. Set it to Dedicated when `DedicatedRuntime.Headless` is true.
Set it to DedicatedClient when the join went through `OwnSessionID` (`KeenNetcode/OwnNet.cs:25`). Use Coop otherwise.
`KeenOff` (`Engine/KeenOff.cs:26`) keeps turning Keen's networking off, but only for Dedicated and DedicatedClient.
`Tests/NetGate` currently fails the build when any code outside `KeenOff` names Keen network types, so it needs an
allow-list folder for the co-op adapter.

## Compile status

Builds use `dotnet build Y51_SE2Online.csproj -c Release` against the playtest.

- 0 errors on 4.0.0.3169 before the change.
- On 4.2, the first pass showed 26 errors. These were type-level errors, which hid the rest. Fixing them uncovered
  314 errors in 87 files.
- Commit `f26d5e7` brings it down to **150 errors in about 60 files**. Nothing is fenced off.

Done in `f26d5e7`:

- SE2Bin now points at the playtest.
- `GameApp` is an alias for `Keen.Game2.Game2`, in `Dedicated/HeadlessEngine.cs` and `DedicatedRuntime.cs`.
- The `HUD.Notification` namespace is now `HUD.Notifications`.
- `KeenOff.NullComms` has the new `IPeerToPeerSession` members.
- `OwnSessionID` is a class, because `GameSessionID` is an abstract class now.
- `OwnIds` overrides the `CustomNetworkId` methods. Our callers use `IdOf` and `ObjectOf`, and `TryGetRetiredId` is our
  own method now.
- `Core/AppState.cs` rebuilds `Server()`, `Client()`, `ServerSession()`, `ClientSession()` and `IsTransitioning()` from
  `GameBootstrap`. 58 call sites now use it.
- `FastTravelGuard` is deleted, because 4.2 has per-operation results plus `RequestCancelTravel`. Bring it back only if
  stuck travel comes back.

The 150 remaining errors fall into five groups:

1. **Dedicated bootstrap**, about 45 errors in `HeadlessEngine` (24), `DedicatedRuntime` (13) and `DedicatedMods`.
   Missing pieces are `FailureResolutionComponent`, `InProcessGameServerSessionComponent`, `CreateBaseGame` (now 4
   arguments), `WorldSessionComponent.SaveContainerId`/`DisplayName`/`SetDisplayName`, the `WorldLoadArgs` override
   fields, `GameCoreScene.TransitionToGame`/`UnloadAllScenes`, `WaitForSaveToFinish` and `NotifySessionLoadFinished`.
   The fix is to rebuild HeadlessEngine on 4.2's `DedicatedServerGameLoaderComponent` path, not to patch it line by line.
2. **UI screens**, 13 errors. `SharedUIComponent.CreateScreen<T>(vm, ...)` is no longer generic
   (`SharedUIComponent.cs:1545`), so our screens need the 4.2 view-model to view lookup.
3. **The MultiplayerEnabled gate**, 7 errors in `KeenNetcode/OwnNet.cs:61-72` and `MpPlugin.cs:252,652`. Delete it. Keen
   multiplayer is always on, and `KeenOff` covers the dedicated path.
4. **Motion and respawn API drift**, about 40 errors. `MotionHistory.Cadence`/`Previous`/`Newest` (`MotionSmoothing`,
   14) and `RespawnScreenViewModel.SelectedRespawnRequestType`/`RespawnPointsData` (`InGameRespawn`, 12).
5. **Smaller moves**, about 45 errors. These include `ControlPanelGroupModel.Group`, `PlayerControllerComponent`
   possession requests, `StoryFieldValue`, `ReconnectComponent`, `ReplicationFailureStrategyHelpers`,
   `ObservableObjectReplicationDeltas`, `Blob.FromGuid`, `AntennaMarkersSessionComponent._markers` and
   `FloraSectorComponent.PlanetEntity`.

At runtime, `Core/HookTargets.cs` still names `GameBuild = "4.0.0.3169"` and 106 engine members, including
`_isTransitioning` (:199). It needs a 4.2 pass before any live run.

## Phased integration, highest leverage first

1. **Get it compiling.** Fix groups 3, 4 and 5 and the UI screens mechanically. Then rebuild the dedicated bootstrap
   (group 1) on `DedicatedServerGameLoaderComponent`. Our own transport keeps listening on 27016. Keen's
   `GameSessionDedicatedServerComponent` stays off through `KeenOff`. Refresh `HookTargets` for 4.2.
2. **Add the session-kind switch** in `OwnHost`, and gate `KeenOff`, our Steam host and our replication on it. Co-op then
   runs pure Keen networking with our gameplay patches still applied. This is the smallest version that ships co-op.
3. **Build the co-op feature carrier.** Restore `KeenLink` and `Fragments` on spare channels of Keen's session. Send
   the existing `Sync` feature messages over it (chat, roster, permissions, rules, admin), sharing their code.
4. **Second implementations for co-op.** Join gate in `HandleClientHello`, admin identity in
   `CoreValidators.HasAdminAccess`, roster and kick from `ConnectedUsersServerSessionComponent`.
5. **Persistent worlds.** Make sure our host-side state (rules, permissions, bans, factions extras) saves with the world,
   so it follows a cloud world when the lease moves to another member. Test hand-over between two hosts.
6. **Dedicated parity pass on 4.2.** Check own prediction against 4.2 physics and possession changes, and late-join
   staged spawns.
7. **Release plumbing.** Version 1.0.0, protocol bump, `Build.ps1`/`preflight` and the runtime ZIP for 4.2,
   `Tests/NetGate` allow-list, and Tests repointed to the playtest.

## Risks

- 4.2 is a playtest. 1326 to 1334 is already a drift, and the public 4.2 build may move again before release.
- Two netcodes in one DLL doubles the test matrix: dedicated host, dedicated client, co-op host and co-op client.
- Our Harmony patches on Keen's simulation now run beside Keen's client prediction in co-op. The patches that change
  server outcomes, like access refusals and toggles, may cause prediction rollbacks Keen does not expect.
- Cloud worlds move the host between members. Host-only state held in our side files is lost unless it saves into
  the world.
- HeadlessEngine copied Keen's 4.0 dedicated bootstrap. 4.2's bootstrap is component-based, so expect behaviour gaps
  such as save, restart and mod download.
- `AppState.IsTransitioning` is an approximation, because 4.2 has no transition flag.

## User decisions (2026-12-01)

1. No co-op release with Keen's admission only. 1.0.0 co-op ships with every SE2 Online feature (join gate, password,
   whitelist, bans, kick, admin, chat, permissions, panel, cleanup and the rest) on top of Keen's co-op features. Steps
   3 and 4 are release blockers.
2. The netcode is picked by how the player joined. Our browser or IP means our netcode. A Keen invite or join code means
   Keen's.
3. Our dedicated server stays local-save only, with no cloud-world import.
4. Our runner keeps its own Steam game server registration on port 27016.

## Status after phase 2 (2026-12-01)

The plugin builds with 0 errors against the playtest (4.2.0.1334), commits `c8efa4d` to `893b76a` on `dev-1.0.0`. Nothing
is fenced. The 1334 assemblies the plugin uses were decompiled to the session scratchpad; 1326 was close enough for every
lookup.

### Dedicated server on 4.2

- The headless engine (`Dedicated/HeadlessEngine.cs`) still composes its own GPU-less engine. It now registers 4.2's
  bootstrap jobs (`AddGameBootstrapping`) and creates `GameAppComponent` in the core scene, as `Game2.PostEngineInit` does.
- The world loads through Keen's own `LoadDedicatedServerAsync`, which runs `DedicatedServerGameLoaderComponent`.
  HeadlessEngine's own load and transition code is deleted.
- `GameBuilderPrefix` replaces the dedicated game builder on a headless server. It drops `AutoPauseWorldComponent`, which
  needs the UI, and adds SE2 Online's server networking (`KeenOff.AddServerNetworking`). The window adapter's render and
  window services are stripped, and its show-window signal is skipped.
- The save id, world name and renames come from `SaveGameContainerWorldSessionStorageComponent` and
  `GameSaveInfoSessionComponent` (`Core/AppState.cs`). The profiler hooks `DedicatedServerGameLoaderComponent.GameUpdate`.
- Our runner keeps its own Steam registration and port 27016. Keen's 27015 listener stays inert through `KeenOff`.

### Superseded by 4.2 and dropped

- `FastTravelGuard`: fast travel now has per-trip results and a cancel request.
- `ControlPanelGroupReplication`, `GroupProbe` and the `NameSync` viewer patches: 4.2 updates every viewer's group models.
- The mission client-parts patch: 4.2 builds `ClientMissionCoreComponent` for every client.
- `MotionSmoothing` playout: it now writes 4.2's 8-sample buffer, but Keen plays from its own cursor. The playout is opt-in
  (`-y51online:playout:on`) until it is re-tuned on a 4.2 trace.

### Wire format

- Story leaves now travel as their runtime type, because 4.2 has no `StoryFieldValue<T>` box. Old clients cannot read
  them, so 1.0.0 needs a protocol bump.

### HookTargets: 26 of 101 engine members still have no 4.2 counterpart

The hook-target checker (`hookcheck`, session scratchpad) lists them. Everything else resolves.

- In-process replication internals that the dedicated server's own netcode hooks:
  - `ReplicationCommandBuffer.Replay`
  - `ServerSceneContext+ServerToClientEntityReplicationData` (and its Builder)
  - `ServerSceneContext+ServerSessionComponent.MoveToClient`
  - `ClientSceneContext+ClientSessionComponent.AwaitReplication`
  - `InProcessReplicationSessionComponent._replayTable` and `MoveNextRemotely`
  - `ObservableObjectReplication(Client)SessionComponent.OnReplicate*`, `OnRelease*` and `_queuedSignals`

  4.2 rewrote this layer (`InProcessCommandBufferContext`, `ReplayContext`, `LegacyServerSessionComponent`). **This
  blocks a running dedicated server.** It is the next job.
- `PlayersSessionComponent.AllocatePlayer` and `PropagateCreatedPlayer`, and `PlayersSessionObjectBuilder.Identities`:
  player identity allocation for players.
- `SpectatingModesSessionComponent.GetNextCharacter` and `SetEntityTypeToPossess`, from 0.7.5.
- `StreamedControlPanelSessionComponent.DetachControlPanelList` and `DetachAllBlockDetailsFromEntity`, the per-viewer
  panel fix. 4.2 may cover it.
- `CharacterMovementComponent.OnEntityRemoved`.
- `IRenderContracts.DestroyEntity`, a render crash guard whose signature changed.

### Session-kind switch (step 2, started)

- `Core/NetMode.cs` sets the session kind. It is Dedicated on our runner, DedicatedClient after a join to an
  `OwnSessionID`, and Coop for a world loaded from the game or a join through Keen.
- `KeenOff` turns Keen's networking, lobby and reconnect off only when `NetMode.Own` is true. Co-op therefore runs Keen's
  4.2 netcode untouched.
- Still to do in step 2:
  - `MpPlugin.KeenJoinPrefix` still sends Keen invites through SE2 Online's controller.
  - The menu's "Host" still starts our own host.
  - Our replication and Steam host need the same gate.
  - Tests (`Tests/ControlPanelGroupChecks` names the dropped types) and `SE2Bin` in Tests need repointing.

### Other follow-ups

- The respawn card overlay (`InGameRespawn.Additions`) falls back to the plain menu. 4.2's respawn screen is an options
  list, so the cards need a port.

## Status after phase 3 (2026-12-01)

- The plugin builds with 0 errors. The HookTargets checker resolves all 75 registry members. It also checks 161 members the
  code names by string: 155 resolve, and the other 6 are `GameApp` (an alias of `Keen.Game2.Game2`) and a generic type
  that the checker cannot parse.
- The 26 gaps from phase 2 were registry entries that nothing hooked any more (4.0 probes). They are deleted.
  `CharacterRemovalGuard` is dropped, because 4.2 no longer leaks the subscription it guarded.
- The protocol is 22.
- Tests live in worktree `D:\SE2Online-port\wt-190-tests`, branch `dev-1.0.0-tests`. The harness is
  `D:\SE2Online-port\release-1.0.0`, with junctions to wt-190 and wt-190-tests. All of Build.ps1's test stages pass on
  the playtest:
  - NetGate
  - OwnNet (114 passed)
  - Session
  - Movement
  - UI
  - Validation
- `DedicatedServer\Validation` needs System.Text.Json 10, because 4.2 ships it beside the game. That change and the
  regenerated `PERMISSIONS-REFERENCE.md` are in the harness copy of `DedicatedServer`, which is not under git.
- Session kinds:
  - A Steam invite, join code or rich-presence join goes through the game's own join flow in Coop mode.
  - An address join stays on our netcode.
  - The Host button calls `IGameHost.SetFriendsCanJoin(true)` on the loaded world.
- The respawn cards fill 4.2's `RespawnOptionViewModel` list. The 4.0 overlay is deleted.

### Still blocking a first playtest

- (a) **Dedicated server**: never run on 4.2. The new parts are the `GameBuilderPrefix` world, Keen's dedicated loader on
  a headless engine, `AppState.IsTransitioning` and the save ids. The motion playout is off.
- (b) **Co-op on Keen's netcode**: runs Keen's netcode only. None of our features reach co-op players yet:
  - the join gate, password, whitelist and bans
  - kick and admin
  - chat, permissions and the control panel
  - cleanup

  That needs the KeenLink carrier (plan step 3) and the second implementations (step 4). User decision 1 makes those
  release blockers.

## Status after phase B (2026-12-01): co-op on the game's connection

- `KeenNetcode/KeenCoop.cs` is new, and `Net/KeenLink.cs` is restored from 0.16.8. In Coop mode, `NetSession.RunKeen`
  (`NetHost/NetSession.Keen.cs`) runs SE2 Online's own host and player sessions on channels 120 to 122 of the game's
  connection.
- **Join gate.** The player's hello is held in `GameServerNetworkingComponent.HandleClientHello` until `HostSession`
  admits the player or refuses it. The check covers the password, whitelist, bans, version and a full server. A refused
  player is rejected with the game's `RejectPeer`. A password change drops admissions that are still unused.
- **Kick.** A kick goes `HostSession` to `KeenLink.Close` to `KeenCoop.Kick` to `RejectPeer`.
- **Admin and access.** These checks find the caller's Steam account through the game's ClientId
  (`ConnectedUsersServerSessionComponent` to `KeenCoop.SteamOfClient`).
- **Shared without changes.** Chat, admin panel, permissions, control panel, cleanup, rules, factions, GPS, trade,
  nametags and the spawn menu cards run in `HostSession`/`ClientSession` and the server-side patches, so co-op uses the
  same code as dedicated.
- **Hosting.** Every co-op world that the player hosts starts SE2 Online's host session (`MpPlugin.CoopHostTick`). The Host
  button also sets `FriendsCanJoin`.
- **Joining.** A Keen invite or join code becomes an SE2 Online join (`OnlineSettings.KeenJoinOptions`), and the game builds
  the world itself. SE2 Online's mod preparation is skipped on that path, because 4.2's handshake checks mods.
- The test build is 1.0.0-test2 (`D:\SE2Online-port\release-1.0.0\dist\1.0.0-test2`). All Build.ps1 stages pass.

### Untested and open

- None of this has run. The co-op join has two connections in play: Keen's handshake and our join check, which holds it.
  This is the first thing to check in a playtest.
- The protocol now carries a co-op player's identity through Keen (`SteamUsers.UserOf`), not through our own
  `UserFor`/`OwnNet` path.
- Co-op worlds are listed in the sessions list with their game join code as a tag; joining one goes through the game's join code (Keen netcode).
- `TurretControl`: 4.2 moved turret control to the server, so the old client guard is skipped. The listen-host panel
  case needs a check.
