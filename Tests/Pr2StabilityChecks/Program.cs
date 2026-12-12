using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

if (args.Length != 2)
{
    throw new ArgumentException("Usage: Pr2StabilityChecks <Game2 directory> <Y51_SE2Online.dll>");
}

string gameDir = Path.GetFullPath(args[0]);
string pluginPath = Path.GetFullPath(args[1]);
string pluginDir = Path.GetDirectoryName(pluginPath)!;

AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    string p1 = Path.Combine(gameDir, name.Name + ".dll");
    if (File.Exists(p1)) return AssemblyLoadContext.Default.LoadFromAssemblyPath(p1);
    string p2 = Path.Combine(pluginDir, name.Name + ".dll");
    if (File.Exists(p2)) return AssemblyLoadContext.Default.LoadFromAssemblyPath(p2);
    return null;
};

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("CHECK FAILED: " + message);
}

const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

// Load SE2 runtime assemblies and push MetadataManager context just like SE2 + ControlPanelChecks.
var runtimeAssemblies = Directory.GetFiles(gameDir, "*.dll")
    .Select(Path.GetFileNameWithoutExtension)
    .Where(n => n != null
        && (n.StartsWith("VRage.", StringComparison.Ordinal) || n.StartsWith("Game2.", StringComparison.Ordinal))
        && !new[] { "Editor", "Content", "Generator", "ShaderBuilder", "CodeAnalysis", "Native", "Windows" }.Any(n.Contains))
    .Select(n => Assembly.Load(n!))
    .ToArray();

var libraryAsm = Assembly.Load("VRage.Library");
var coreAsm = Assembly.Load("VRage.Core");
var dcsAsm = Assembly.Load("VRage.DCS");
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var gameAsm = Assembly.Load("VRage.Game");
var multiplayerAsm = Assembly.Load("VRage.Multiplayer");
var physicsAsm = Assembly.Load("VRage.Physics");
var simAsm = Assembly.Load("Game2.Simulation");
var clientAsm = Assembly.Load("Game2.Client");
var steamworksAsm = Assembly.Load("Steamworks.NET");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", throwOnError: true)!;
var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", throwOnError: true)!;
// Pre-initialize HeapAllocator singleton on the main thread so VRage ThreadPoolWorker threads do not race in
// SingletonManager.Get<HeapAllocator>() and call HeapAllocator.Dispose() -> NativeMemory.TotalAllocated (Windows-only).
var heapAllocatorType = libraryAsm.GetType("Keen.VRage.Library.Memory.HeapAllocator", throwOnError: true)!;
singletonGeneric.MakeGenericType(heapAllocatorType).GetProperty("Instance")!.GetValue(null);
object metadataMgr = singletonGeneric.MakeGenericType(metadataMgrType).GetProperty("Instance")!.GetValue(null)!;
metadataMgrType.GetMethod("PushContext", new[] { typeof(IEnumerable<Assembly>) })!
    .Invoke(metadataMgr, new object[] { runtimeAssemblies });

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", throwOnError: true)!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static, new[] { typeof(MethodBase) })!;

var motionSmoothingType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.MotionSmoothing", throwOnError: true)!;
var hostWorldType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.HostWorld", throwOnError: true)!;
var keenRespawnType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenRespawn", throwOnError: true)!;
var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", throwOnError: true)!;
var steamDedicatedType = pluginAsm.GetType("Y51_SE2Online.Steam.SteamDedicatedSession", throwOnError: true)!;
var transportOptionsType = pluginAsm.GetType("Y51_SE2Online.Net.TransportOptions", throwOnError: true)!;
var mpTransportType = pluginAsm.GetType("Y51_SE2Online.Net.MpTransport", throwOnError: true)!;
var loopbackLinkType = pluginAsm.GetType("Y51_SE2Online.Net.LoopbackLink", throwOnError: true)!;
var peerIdType = pluginAsm.GetType("Y51_SE2Online.Net.PeerId", throwOnError: true)!;
var peerStatsType = pluginAsm.GetType("Y51_SE2Online.Net.PeerStats", throwOnError: true)!;

// 1. Real Harmony patch installation against SE2 4.1.1.97 assemblies
const string harmonyId = "se2online.pr2.checks";
object harmony = Activator.CreateInstance(harmonyType, harmonyId)!;

void CheckPatch(MethodBase? target, bool expectPrefix, bool expectPostfix, bool expectFinalizer, string label)
{
    Check(target != null, "Missing target method: " + label);
    object? patches = getPatchInfo.Invoke(null, new object[] { target! });
    Check(patches != null, "No Harmony PatchInfo attached to " + label);
    Type pt = patches!.GetType();
    int CountOwned(string fieldName)
    {
        var items = (IEnumerable)pt.GetField(fieldName)!.GetValue(patches)!;
        int n = 0;
        foreach (object item in items)
        {
            if ((string?)item.GetType().GetField("owner")?.GetValue(item) == harmonyId) n++;
        }
        return n;
    }
    int preCount = CountOwned("Prefixes");
    int postCount = CountOwned("Postfixes");
    int finCount = CountOwned("Finalizers");
    Check((preCount > 0) == expectPrefix, $"{label} Prefix presence mismatch (expected {expectPrefix}, got {preCount})");
    Check((postCount > 0) == expectPostfix, $"{label} Postfix presence mismatch (expected {expectPostfix}, got {postCount})");
    Check((finCount > 0) == expectFinalizer, $"{label} Finalizer presence mismatch (expected {expectFinalizer}, got {finCount})");
}

var motionInterpType = multiplayerAsm.GetType("Keen.VRage.Multiplayer.Replications.MotionInterpolationSessionComponent", throwOnError: true)!;
var motionAppSysType = gameAsm.GetType("Keen.VRage.Game.Multiplayer.MotionStateApplicationSystem", throwOnError: true)!;
var clientRespawnType = clientAsm.GetType("Keen.Game2.Client.GameSystems.Respawn.ClientRespawnSessionComponent", throwOnError: true)!;
var blockOctreeType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent", throwOnError: true)!;
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", throwOnError: true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", throwOnError: true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", throwOnError: true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", throwOnError: true)!;
var sessionType = coreGameAsm.GetType("Keen.VRage.Core.Game.Systems.Session", throwOnError: true)!;
var motionHistoryType = gameAsm.GetType("Keen.VRage.Game.Multiplayer.MotionHistory", throwOnError: true)!;

try
{
    motionSmoothingType.GetMethod("Install", All)!.Invoke(null, new[] { harmony });
    keenRespawnType.GetMethod("Install", All)!.Invoke(null, new[] { harmony });

    // Capture KeenGuards log output via GameLog/Console.Error or inspect attached patches
    var origErr = Console.Error;
    using var errWriter = new StringWriter();
    Console.SetError(errWriter);
    try
    {
        keenGuardsType.GetMethod("Install", All)!.Invoke(null, new[] { harmony });
    }
    finally
    {
        Console.SetError(origErr);
    }
    string guardsLog = errWriter.ToString();
    Console.WriteLine("KeenGuards.Install log:\n" + guardsLog.TrimEnd());
    string? summaryLine = guardsLog.Split('\n').FirstOrDefault(l => l.Contains("[keen guards", StringComparison.Ordinal) && l.Contains("installed", StringComparison.Ordinal));
    Check(summaryLine != null, "KeenGuards.Install must log summary line");
    var m = System.Text.RegularExpressions.Regex.Match(summaryLine!, @"(\d+)\s+of\s+(\d+)\s+installed");
    Check(m.Success && m.Groups[1].Value == m.Groups[2].Value && int.Parse(m.Groups[1].Value) >= 33,
        "Expected all KeenGuards to install, got: " + summaryLine);

    // Verify all expected PR 2 hooks attached cleanly
    CheckPatch(motionInterpType.GetMethod("AdvanceClock", All), true, false, false, "MotionInterpolationSessionComponent.AdvanceClock");
    CheckPatch(motionAppSysType.GetMethod("EvaluateMotionState", All), true, false, false, "MotionStateApplicationSystem.EvaluateMotionState");
    CheckPatch(motionAppSysType.GetMethod("RecordMotionState", All), false, true, false, "MotionStateApplicationSystem.RecordMotionState");
    CheckPatch(clientRespawnType.GetMethod("RequestRespawnScreenAsync", All), true, false, false, "ClientRespawnSessionComponent.RequestRespawnScreenAsync");
    CheckPatch(clientRespawnType.GetMethod("OnLocalPlayerDeath", All), true, false, false, "ClientRespawnSessionComponent.OnLocalPlayerDeath");
    CheckPatch(clientRespawnType.GetMethod("OnBeforeSessionUnloaded", All), false, true, false, "ClientRespawnSessionComponent.OnBeforeSessionUnloaded");
    CheckPatch(blockOctreeType.GetMethod("LogOperationDataMismatch", All), false, false, true, "BlockOctreeComponent.LogOperationDataMismatch");

    Check(!guardsLog.Contains("'octree operation data mismatch' not installed", StringComparison.Ordinal),
        "octree operation data mismatch guard failed to install");
    Console.WriteLine("[PASS] 1. Harmony Install attached MotionSmoothing, KeenRespawn, and KeenGuards patches on SE2 4.1.1.97 (" + summaryLine!.Trim() + ")");
}
finally
{
    harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) })!.Invoke(harmony, new object?[] { harmonyId });
}

// 2. Reflective signature verification against SE2 4.1.1.97
var logMismatchMethod = blockOctreeType.GetMethod("LogOperationDataMismatch", All, new[] { typeof(int), typeof(int) });
Check(logMismatchMethod != null, "BlockOctreeComponent.LogOperationDataMismatch(int, int) missing");
var hostTickMethod = motionSmoothingType.GetMethod("HostTick", All, new[] { sessionType, typeof(HashSet<>).MakeGenericType(entityType) });
Check(hostTickMethod != null, "MotionSmoothing.HostTick(Session, HashSet<Entity>) signature mismatch");
var hostPlayMethod = motionSmoothingType.GetMethod("HostPlay", All, new[] { dEntityType, motionHistoryType.MakeByRefType(), motionInterpType });
Check(hostPlayMethod != null, "MotionSmoothing.HostPlay(DEntity, ref MotionHistory, MotionInterpolationSessionComponent) signature mismatch");
var beforeUnloadedPostfix = keenRespawnType.GetMethod("BeforeSessionUnloadedPostfix", All, new[] { clientRespawnType });
Check(beforeUnloadedPostfix != null, "KeenRespawn.BeforeSessionUnloadedPostfix(ClientRespawnSessionComponent) signature mismatch");
Check(motionSmoothingType.GetMethod("ResetHost", All, Type.EmptyTypes) != null, "MotionSmoothing.ResetHost() missing");
Console.WriteLine("[PASS] 2. Reflective signatures match SE2 4.1.1.97 types");

// 3. Fix A unit/behavioral tests: MotionSmoothing.ResetHost & HostPlay scene mismatch guard
var hostSceneField = motionSmoothingType.GetField("_hostScene", All)!;
var hostPlayoutField = motionSmoothingType.GetField("_hostPlayout", All)!;
var hostTracksField = motionSmoothingType.GetField("HostTracks", All)!;
var hostOwnField = motionSmoothingType.GetField("_hostOwn", All)!;
var resetHostMethod = motionSmoothingType.GetMethod("ResetHost", All)!;
var resetMethod = motionSmoothingType.GetMethod("Reset", All)!;

object sceneA = RuntimeHelpers.GetUninitializedObject(sceneType);
object sceneB = RuntimeHelpers.GetUninitializedObject(sceneType);

// Create a MotionInterpolationSessionComponent whose Entity belongs to sceneB
object interp = RuntimeHelpers.GetUninitializedObject(motionInterpType);
object interpEntity = RuntimeHelpers.GetUninitializedObject(entityType);
var deEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", throwOnError: true)!;
object deEntityCtxB = Activator.CreateInstance(deEntityCtxType, All, null, new object[] { sceneB }, null)!;
entityType.GetField("Data", All)?.SetValue(interpEntity, deEntityCtxB);
entityType.GetProperty("Data", All)?.SetValue(interpEntity, deEntityCtxB);
// Verify Entity.Scene actually returns sceneB
object? observedSceneB = entityType.GetProperty("Scene")!.GetValue(interpEntity);
Check(ReferenceEquals(observedSceneB, sceneB), "Test setup: Entity.Scene did not resolve to sceneB");
componentType.GetProperty("Entity")!.GetSetMethod(true)!.Invoke(interp, new[] { interpEntity });

// Set _hostScene = sceneA, _hostPlayout = true, and add a dummy entry to HostTracks
hostSceneField.SetValue(null, sceneA);
hostPlayoutField.SetValue(null, true);
var hostTracks = (IDictionary)hostTracksField.GetValue(null)!;
object dEntityDummy = Activator.CreateInstance(dEntityType)!;
hostTracks.Add(dEntityDummy, null!);
Check(hostTracks.Count == 1, "Test setup: HostTracks should have 1 entry");

// Build a MotionHistory with non-zero ServerTime so HostPlay would enter track lookup if scene wasn't guarded
object history = Activator.CreateInstance(motionHistoryType)!;
object entityMotionState = Activator.CreateInstance(gameAsm.GetType("Keen.VRage.Game.Multiplayer.EntityMotionState", throwOnError: true)!)!;
entityMotionState.GetType().GetField("ServerTime")!.SetValue(entityMotionState, TimeSpan.FromSeconds(10));
motionHistoryType.GetField("Newest")!.SetValue(history, entityMotionState);

object?[] hostPlayArgs = { dEntityDummy, history, interp };
bool playedMismatched = (bool)hostPlayMethod!.Invoke(null, hostPlayArgs)!;
Check(!playedMismatched, "HostPlay must return false when interpolation.Entity.Scene != _hostScene");

// Also verify null interpolation and null Entity are handled cleanly without throwing
object?[] hostPlayNullArgs = { dEntityDummy, history, null };
Check(!(bool)hostPlayMethod.Invoke(null, hostPlayNullArgs)!, "HostPlay must return false for null interpolation");
object interpNoEntity = RuntimeHelpers.GetUninitializedObject(motionInterpType);
object?[] hostPlayNoEntityArgs = { dEntityDummy, history, interpNoEntity };
Check(!(bool)hostPlayMethod.Invoke(null, hostPlayNoEntityArgs)!, "HostPlay must return false when interpolation.Entity is null");

// Verify ResetHost clears everything
resetHostMethod.Invoke(null, null);
Check(!(bool)hostPlayoutField.GetValue(null)!, "ResetHost must set _hostPlayout = false");
Check(hostSceneField.GetValue(null) == null, "ResetHost must clear _hostScene = null");
Check(hostTracks.Count == 0, "ResetHost must clear HostTracks");
object hostOwn = hostOwnField.GetValue(null)!;
Check((int)hostOwn.GetType().GetProperty("Count")!.GetValue(hostOwn)! == 0, "ResetHost must clear _hostOwn");

// Verify Reset() also invokes ResetHost()
hostSceneField.SetValue(null, sceneA);
hostPlayoutField.SetValue(null, true);
hostTracks.Add(dEntityDummy, null!);
resetMethod.Invoke(null, null);
Check(!(bool)hostPlayoutField.GetValue(null)! && hostSceneField.GetValue(null) == null && hostTracks.Count == 0,
    "MotionSmoothing.Reset() must also call ResetHost()");

// Verify HostWorld.Reset() invokes ResetHost()
hostSceneField.SetValue(null, sceneA);
hostPlayoutField.SetValue(null, true);
hostTracks.Add(dEntityDummy, null!);
hostWorldType.GetMethod("Reset", All)!.Invoke(null, null);
Check(!(bool)hostPlayoutField.GetValue(null)! && hostSceneField.GetValue(null) == null && hostTracks.Count == 0,
    "HostWorld.Reset() must call MotionSmoothing.ResetHost()");
Console.WriteLine("[PASS] 3. Fix A MotionSmoothing.ResetHost and HostPlay scene-mismatch checks");

// 4. Fix B behavioral unit tests: KeenRespawn timer tracking and BeforeSessionUnloadedPostfix cleanup
var iTimerType = coreGameAsm.GetType("Keen.VRage.Core.Game.GameSystems.GameTimes.ITimer", throwOnError: true)!;
var vrageTcsType = libraryAsm.GetType("Keen.VRage.Library.Threading.TaskCompletionSource", throwOnError: true)!;
var vrageTaskType = libraryAsm.GetType("Keen.VRage.Library.Threading.Task", throwOnError: true)!;
var disposableType = libraryAsm.GetType("Keen.VRage.Library.Utils.Disposable", throwOnError: true)!;

var timerProxy = FakeTimerProxy.Create(iTimerType, vrageTcsType, disposableType);
object fakeRespawn = RuntimeHelpers.GetUninitializedObject(clientRespawnType);
clientRespawnType.GetField("_timer", All)!.SetValue(fakeRespawn, timerProxy.Proxy);

var iLifetimeTrackerType = dcsAsm.GetType("Keen.VRage.DCS.Components.IEntityLifetimeTracker", throwOnError: true)!;
var iLifetimeType = dcsAsm.GetType("Keen.VRage.DCS.Components.IEntityLifetime", throwOnError: true)!;
object fakeSceneForRespawn = RuntimeHelpers.GetUninitializedObject(sceneType);
object fakeLifetime = FakeLifetimeProxy.Create(iLifetimeType);
object fakeTracker = FakeLifetimeTrackerProxy.Create(iLifetimeTrackerType, fakeLifetime);
sceneType.GetProperty("EntityLifetimeTracker", All)!.SetValue(fakeSceneForRespawn, fakeTracker);
object fakeRespawnEntity = RuntimeHelpers.GetUninitializedObject(entityType);
object deEntityCtxRespawn = Activator.CreateInstance(deEntityCtxType, All, null, new object[] { fakeSceneForRespawn }, null)!;
entityType.GetField("Data", All)?.SetValue(fakeRespawnEntity, deEntityCtxRespawn);
entityType.GetProperty("Data", All)?.SetValue(fakeRespawnEntity, deEntityCtxRespawn);
componentType.GetProperty("Entity")!.GetSetMethod(true)!.Invoke(fakeRespawn, new[] { fakeRespawnEntity });

var activeTimerField = keenRespawnType.GetField("_activeTimer", All)!;
var activeRespawnField = keenRespawnType.GetField("_activeRespawn", All)!;
var sessionUnloadingField = keenRespawnType.GetField("_sessionUnloading", All)!;
var localMenuField = keenRespawnType.GetField("_localMenu", All)!;
var localFailureField = keenRespawnType.GetField("_localFailure", All)!;
var waitTimerDelayMethod = keenRespawnType.GetMethod("WaitTimerDelayAsync", All)!;

// Reset state
sessionUnloadingField.SetValue(null, false);
activeRespawnField.SetValue(null, fakeRespawn);
activeTimerField.SetValue(null, null);
localMenuField.SetValue(null, RuntimeHelpers.GetUninitializedObject(pluginAsm.GetType("Y51_SE2Online.Sync.SpawnMenu", true)!));
localFailureField.SetValue(null, "test failure");

bool WaitForVrageTask(object vrageTask, TimeSpan timeout)
{
    var isCompProp = vrageTaskType.GetProperty("IsCompleted")!;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (!(bool)isCompProp.GetValue(vrageTask)!)
    {
        if (sw.Elapsed > timeout) return false;
        Thread.Sleep(5);
    }
    return true;
}

Exception? GetVrageTaskException(object vrageTask)
{
    var awaiter = vrageTaskType.GetMethod("GetAwaiter")!.Invoke(vrageTask, null)!;
    var edi = (System.Runtime.ExceptionServices.ExceptionDispatchInfo?)awaiter.GetType().GetMethod("GetExceptionResult")!.Invoke(awaiter, null);
    return edi?.SourceException;
}

// Invoke WaitTimerDelayAsync(fakeRespawn, 30s) -> returns pending VRage Task
object pendingVrageTask = waitTimerDelayMethod.Invoke(null, new object[] { fakeRespawn, TimeSpan.FromSeconds(30) })!;
Thread.Sleep(20);
bool isCompletedBefore = (bool)vrageTaskType.GetProperty("IsCompleted")!.GetValue(pendingVrageTask)!;
if (isCompletedBefore)
{
    Console.WriteLine("WaitTimerDelayAsync unexpectedly completed early; exception: " + GetVrageTaskException(pendingVrageTask));
}
Check(!isCompletedBefore, "WaitTimerDelayAsync should remain pending while session is active");
Check(activeTimerField.GetValue(null) != null, "_activeTimer must be registered while WaitTimerDelayAsync awaits");
Check(!timerProxy.LastDisposed, "Timer disposable must not be disposed before session unload");

// Trigger BeforeSessionUnloadedPostfix -> must dispose _activeTimer, unblock WaitTimerDelayAsync immediately, clear menu/failure
beforeUnloadedPostfix!.Invoke(null, new[] { fakeRespawn });
Check((bool)sessionUnloadingField.GetValue(null)!, "_sessionUnloading must be true after BeforeSessionUnloadedPostfix");
Check(activeTimerField.GetValue(null) == null, "_activeTimer must be cleared after BeforeSessionUnloadedPostfix");
Check(timerProxy.LastDisposed, "Active timer disposable must be disposed on BeforeSessionUnloaded");
Check(localFailureField.GetValue(null) == null, "_localFailure must be cleared on BeforeSessionUnloaded");

bool isCompletedAfter = WaitForVrageTask(pendingVrageTask, TimeSpan.FromSeconds(2));
Exception? waitEx = isCompletedAfter ? GetVrageTaskException(pendingVrageTask) : null;
Check(isCompletedAfter && waitEx is OperationCanceledException,
    $"WaitTimerDelayAsync task must complete promptly with OperationCanceledException on unload, got completed={isCompletedAfter}, ex={waitEx?.GetType().Name}");

// Also verify SpawnThroughHost full path returns cleanly when unloaded mid-wait (no hang, no fault, no Keen fallback)
var controllerType = clientAsm.GetType("Keen.Game2.Client.GameSystems.PlayerControl.PlayerControllerComponent", throwOnError: true)!;
var playersType = clientAsm.GetType("Keen.Game2.Client.GameSystems.PlayerControl.ClientPlayersSessionComponent", throwOnError: true)!;
var fakeController = RuntimeHelpers.GetUninitializedObject(controllerType);
var controlledField = controllerType.GetField("_controlledEntities", All) ?? controllerType.GetField("<ControlledEntities>k__BackingField", All);
if (controlledField != null)
{
    controlledField.SetValue(fakeController, Activator.CreateInstance(controlledField.FieldType));
}
var fakePlayers = RuntimeHelpers.GetUninitializedObject(playersType);
playersType.GetProperty("LocalPlayerController")!.GetSetMethod(true)!.Invoke(fakePlayers, new[] { fakeController });
clientRespawnType.GetField("_players", All)!.SetValue(fakeRespawn, fakePlayers);

// Invoke SpawnThroughHost directly and wait briefly until it suspends on WaitTimerDelayAsync
var spawnThroughHostMethod = keenRespawnType.GetMethod("SpawnThroughHost", All)!;
timerProxy.ResetTracking();
activeRespawnField.SetValue(null, null);
sessionUnloadingField.SetValue(null, false);
object spawnTask = spawnThroughHostMethod.Invoke(null, new[] { fakeRespawn })!;
{
    var swWait = System.Diagnostics.Stopwatch.StartNew();
    while (activeTimerField.GetValue(null) == null && !(bool)vrageTaskType.GetProperty("IsCompleted")!.GetValue(spawnTask)! && swWait.Elapsed < TimeSpan.FromSeconds(2))
        Thread.Sleep(5);
}
Check(!(bool)vrageTaskType.GetProperty("IsCompleted")!.GetValue(spawnTask)!,
    "SpawnThroughHost should suspend at WaitTimerDelayAsync (ex=" +
    ((bool)vrageTaskType.GetProperty("IsCompleted")!.GetValue(spawnTask)! ? GetVrageTaskException(spawnTask)?.ToString() : "none") + ")");
Check(ReferenceEquals(activeRespawnField.GetValue(null), fakeRespawn), "_activeRespawn must track the active respawn component");

beforeUnloadedPostfix.Invoke(null, new[] { fakeRespawn });
bool spawnDone = WaitForVrageTask(spawnTask, TimeSpan.FromSeconds(2));
Check(spawnDone, "SpawnThroughHost must complete promptly upon BeforeSessionUnloadedPostfix");
Exception? spawnEx = GetVrageTaskException(spawnTask);
Check(spawnEx == null,
    "SpawnThroughHost must NOT fault on unload (catch handles TaskCanceledException cleanly), got: " + spawnEx);
Check(activeRespawnField.GetValue(null) == null && activeTimerField.GetValue(null) == null,
    "SpawnThroughHost finally must clear _activeRespawn and _activeTimer");
Console.WriteLine("[PASS] 4. Fix B KeenRespawn WaitTimerDelayAsync and SpawnThroughHost unload cancellation checks");

// 5. Fix C unit tests: SteamDedicatedSession.HasAssignedAccount + MpTransport dynamic ResolveLocalId
var hasAssignedAccount = steamDedicatedType.GetMethod("HasAssignedAccount", All)!;
var liveSteamId = steamDedicatedType.GetMethod("LiveSteamId", All)!;
bool Assigned(ulong id) => (bool)hasAssignedAccount.Invoke(null, new object[] { id })!;

Check(!Assigned(0UL), "0UL must not have assigned account");
Check(!Assigned(90071992547409920UL), "90071992547409920UL (blank AnonGameServer AccountID=0) must return false");
Check(Assigned(90299437019560990UL), "90299437019560990UL (valid AnonGameServer with non-zero AccountID) must return true");
Check(Assigned(76561198000000001UL), "Standard Individual SteamID must return true");

var cSteamIdType = steamworksAsm.GetType("Steamworks.CSteamID", throwOnError: true)!;
var accountIdType = steamworksAsm.GetType("Steamworks.AccountID_t", throwOnError: true)!;
var eUniverseType = steamworksAsm.GetType("Steamworks.EUniverse", throwOnError: true)!;
var eAccountType = steamworksAsm.GetType("Steamworks.EAccountType", throwOnError: true)!;
ulong MakeSteamId(uint accountId, string accountTypeName)
{
    object acct = Activator.CreateInstance(accountIdType, accountId)!;
    object univ = Enum.Parse(eUniverseType, "k_EUniversePublic");
    object kind = Enum.Parse(eAccountType, accountTypeName);
    object csid = Activator.CreateInstance(cSteamIdType, acct, univ, kind)!;
    return (ulong)cSteamIdType.GetField("m_SteamID")!.GetValue(csid)!;
}
Check(!Assigned(MakeSteamId(0, "k_EAccountTypeGameServer")), "Persistent GameServer with AccountID=0 must return false");
Check(Assigned(MakeSteamId(12345, "k_EAccountTypeGameServer")), "Persistent GameServer with non-zero AccountID must return true");
Check((ulong)liveSteamId.Invoke(null, null)! == 0UL, "LiveSteamId must return 0 when not initialized/live");

// LoopbackLink handshake test: stale LocalId=90071992547409920UL + ResolveLocalId=() => 90299437019560990UL
const ulong blankAnonId = 90071992547409920UL;
const ulong assignedDsId = 90299437019560990UL;
const ulong clientSteamId = 76561198000000001UL;

var iMpLogType = pluginAsm.GetType("Y51_SE2Online.Core.IMpLog", throwOnError: true)!;
var logImpl = TestLogProxy.Create(iMpLogType);
object? RunLoopbackHandshake(Func<ulong>? resolveServerId)
{
    var sync = new object();
    object srvLink = Activator.CreateInstance(loopbackLinkType, "server", assignedDsId, 1, sync)!;
    object cliLink = Activator.CreateInstance(loopbackLinkType, "client", clientSteamId, 2, sync)!;

    object srvOpts = Activator.CreateInstance(transportOptionsType)!;
    transportOptionsType.GetField("LocalId")!.SetValue(srvOpts, blankAnonId);
    transportOptionsType.GetField("ResolveLocalId")!.SetValue(srvOpts, resolveServerId);
    transportOptionsType.GetField("Role")!.SetValue(srvOpts, (byte)0);
    transportOptionsType.GetField("LocalName")!.SetValue(srvOpts, "Dedicated");
    transportOptionsType.GetField("PluginVersion")!.SetValue(srvOpts, "0.18.20");
    transportOptionsType.GetField("GameVersion")!.SetValue(srvOpts, "4.1.1.97");
    transportOptionsType.GetField("Dedicated")!.SetValue(srvOpts, true);

    object cliOpts = Activator.CreateInstance(transportOptionsType)!;
    transportOptionsType.GetField("LocalId")!.SetValue(cliOpts, clientSteamId);
    transportOptionsType.GetField("Role")!.SetValue(cliOpts, (byte)1);
    transportOptionsType.GetField("LocalName")!.SetValue(cliOpts, "Player");
    transportOptionsType.GetField("PluginVersion")!.SetValue(cliOpts, "0.18.20");
    transportOptionsType.GetField("GameVersion")!.SetValue(cliOpts, "4.1.1.97");

    using var srvTransport = (IDisposable)Activator.CreateInstance(mpTransportType, srvLink, srvOpts, logImpl, null)!;
    using var cliTransport = (IDisposable)Activator.CreateInstance(mpTransportType, cliLink, cliOpts, logImpl, null)!;

    loopbackLinkType.GetMethod("Connect")!.Invoke(null, new[] { srvLink, cliLink });
    var poll = mpTransportType.GetMethod("Poll")!;
    for (int i = 0; i < 10; i++)
    {
        poll.Invoke(srvTransport, null);
        poll.Invoke(cliTransport, null);
    }

    var peersProp = mpTransportType.GetProperty("Peers")!;
    var cliPeers = (IList)peersProp.GetValue(cliTransport)!;
    if (cliPeers.Count == 0) return null;

    var tryGetStats = mpTransportType.GetMethod("TryGetStats")!;
    object?[] argsStats = { Activator.CreateInstance(peerIdType, assignedDsId)!, null };
    bool gotStats = (bool)tryGetStats.Invoke(cliTransport, argsStats)!;
    Check(gotStats && argsStats[1] != null, "Client TryGetStats must succeed after handshake");
    return peerStatsType.GetField("RemoteSteamId")!.GetValue(argsStats[1]!);
}

object? mismatchResult = RunLoopbackHandshake(null);
Check(mismatchResult == null, "Without ResolveLocalId, stale blank AnonGameServer ID must fail handshake with SteamID mismatch");
object? resolvedRemoteId = RunLoopbackHandshake(() => assignedDsId);
Check(resolvedRemoteId is ulong u && u == assignedDsId,
    $"With ResolveLocalId, handshake must succeed and client must observe RemoteSteamId={assignedDsId}, got {resolvedRemoteId}");
Console.WriteLine("[PASS] 5. Fix C SteamDedicatedSession.HasAssignedAccount and MpTransport dynamic ResolveLocalId checks");

// 6. Fix D unit tests: KeenGuards.OctreeMismatchFinalizer
var octreeFinalizer = keenGuardsType.GetMethod("OctreeMismatchFinalizer", All)!;
Check(octreeFinalizer.Invoke(null, new object?[] { new IndexOutOfRangeException("idx") }) == null,
    "OctreeMismatchFinalizer must suppress IndexOutOfRangeException");
Check(octreeFinalizer.Invoke(null, new object?[] { new ArgumentOutOfRangeException("arg") }) == null,
    "OctreeMismatchFinalizer must suppress ArgumentOutOfRangeException");
Check(octreeFinalizer.Invoke(null, new object?[] { new NullReferenceException("nre") }) == null,
    "OctreeMismatchFinalizer must suppress NullReferenceException");
var unexpected = new InvalidOperationException("unexpected");
Check(ReferenceEquals(octreeFinalizer.Invoke(null, new object?[] { unexpected }), unexpected),
    "OctreeMismatchFinalizer must pass through InvalidOperationException");
Check(octreeFinalizer.Invoke(null, new object?[] { null }) == null,
    "OctreeMismatchFinalizer must return null for null exception");
Console.WriteLine("[PASS] 6. Fix D KeenGuards.OctreeMismatchFinalizer checks");

Console.WriteLine("ALL PR 2 STABILITY CHECKS PASSED.");

public class TestLogProxy : DispatchProxy
{
    public static object Create(Type iMpLogType)
    {
        var method = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!.MakeGenericMethod(iMpLogType, typeof(TestLogProxy));
        return method.Invoke(null, null)!;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
}

public class FakeTimerProxy : DispatchProxy
{
    private Type _tcsType = null!;
    private Type _disposableType = null!;
    private bool _lastDisposed;

    public object Proxy => this;
    public bool LastDisposed => _lastDisposed;

    public void ResetTracking() => _lastDisposed = false;

    public static FakeTimerProxy Create(Type iTimerType, Type tcsType, Type disposableType)
    {
        var method = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!.MakeGenericMethod(iTimerType, typeof(FakeTimerProxy));
        var proxy = (FakeTimerProxy)method.Invoke(null, null)!;
        proxy._tcsType = tcsType;
        proxy._disposableType = disposableType;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "Delay")
        {
            object tcs = Activator.CreateInstance(_tcsType, new object[] { "Pr2StabilityChecks" })!;
            Action disposeAction = () =>
            {
                _lastDisposed = true;
                _tcsType.GetMethod("Dispose")!.Invoke(tcs, null);
            };
            object disp = Activator.CreateInstance(_disposableType, disposeAction)!;
            args![1] = disp;
            return _tcsType.GetProperty("Task")!.GetValue(tcs);
        }
        throw new NotSupportedException("Unexpected ITimer call: " + targetMethod?.Name);
    }
}

public class FakeLifetimeProxy : DispatchProxy
{
    public bool Expired { get; set; }

    public static object Create(Type iLifetimeType)
    {
        var method = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!.MakeGenericMethod(iLifetimeType, typeof(FakeLifetimeProxy));
        return method.Invoke(null, null)!;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "get_IsExpired") return Expired;
        throw new NotSupportedException("Unexpected IEntityLifetime call: " + targetMethod?.Name);
    }
}

public class FakeLifetimeTrackerProxy : DispatchProxy
{
    private object _lifetime = null!;

    public static object Create(Type iLifetimeTrackerType, object lifetime)
    {
        var method = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!.MakeGenericMethod(iLifetimeTrackerType, typeof(FakeLifetimeTrackerProxy));
        var proxy = (FakeLifetimeTrackerProxy)method.Invoke(null, null)!;
        proxy._lifetime = lifetime;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        return targetMethod?.Name switch
        {
            "GetInSceneLifetime" or "TryGetInSceneLifetime" or "GetAllocationLifetime" or "TryGetAllocationLifetime" => _lifetime,
            _ => throw new NotSupportedException("Unexpected IEntityLifetimeTracker call: " + targetMethod?.Name)
        };
    }
}
