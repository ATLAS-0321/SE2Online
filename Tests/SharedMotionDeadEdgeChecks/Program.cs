using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: SharedMotionDeadEdgeChecks <Game2 directory> <Y51_SE2Online.dll>");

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

const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
const BindingFlags AnyStat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

var runtimeAssemblies = Directory.GetFiles(gameDir, "*.dll")
    .Select(Path.GetFileNameWithoutExtension)
    .Where(n => n != null
        && (n.StartsWith("VRage.", StringComparison.Ordinal) || n.StartsWith("Game2.", StringComparison.Ordinal))
        && !new[] { "Editor", "Content", "Generator", "ShaderBuilder", "CodeAnalysis", "Native", "Windows" }.Any(n.Contains))
    .Select(n => Assembly.Load(n!))
    .ToArray();

var libraryAsm = Assembly.Load("VRage.Library");
var coreAsm = Assembly.Load("VRage.Core");
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var dcsAsm = Assembly.Load("VRage.DCS");
var physicsAsm = Assembly.Load("VRage.Physics");
_ = Assembly.Load("VRage.Platform.Windows");
_ = Assembly.Load("VRage.Render12");
_ = Assembly.Load("VRage.Voxels.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.shared-motion-guards.spy")!;
void SpyPatch(MethodBase target, MethodInfo prefix)
{
    object hm = Activator.CreateInstance(harmonyMethodType, prefix)!;
    harmonyType.GetMethod("Patch", new[] { typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType })!
        .Invoke(spyHarmony, new object?[] { target, hm, null, null, null });
}

if (!OperatingSystem.IsWindows())
{
    var keenNativeMem = libraryAsm.GetType("Keen.VRage.Library.Memory.NativeMemory", true)!;
    SpyPatch(keenNativeMem.GetMethod("Allocate", AnyStat)!, typeof(LinuxNativeMemoryShim).GetMethod(nameof(LinuxNativeMemoryShim.Allocate), AnyStat)!);
    SpyPatch(keenNativeMem.GetMethod("Free", AnyStat)!, typeof(LinuxNativeMemoryShim).GetMethod(nameof(LinuxNativeMemoryShim.Free), AnyStat)!);
    SpyPatch(keenNativeMem.GetMethod("GetAllocationSize", AnyStat)!, typeof(LinuxNativeMemoryShim).GetMethod(nameof(LinuxNativeMemoryShim.GetAllocationSize), AnyStat)!);

    var hkCollidersType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HkColliders", true)!;
    SpyPatch(hkCollidersType.GetMethod("SetColliderDeletionCallback", AnyStat)!,
        typeof(LogSpy).GetMethod(nameof(LogSpy.SkipNativeInit), AnyStat)!);
}

var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", true)!;
var heapAllocatorType = libraryAsm.GetType("Keen.VRage.Library.Memory.HeapAllocator", true)!;
singletonGeneric.MakeGenericType(heapAllocatorType).GetProperty("Instance")!.GetValue(null);
var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", true)!;
object metadataMgr = singletonGeneric.MakeGenericType(metadataMgrType).GetProperty("Instance")!.GetValue(null)!;
metadataMgrType.GetMethod("PushContext", new[] { typeof(IEnumerable<Assembly>) })!
    .Invoke(metadataMgr, new object[] { runtimeAssemblies });

// Capture GameLog.Instance.Info / Warn messages before installing KeenGuards.
var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.shared-motion-guards.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

string? installInfo = LogSpy.Messages.FirstOrDefault(m => m.Contains("keen guards:") && m.Contains("installed"));
Console.WriteLine("Install log: " + (installInfo ?? "<missing>"));
Check(installInfo != null, "KeenGuards.Install did not log summary");
var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var smcMgrType = physicsAsm.GetType("Keen.VRage.Physics.Havok.Constraints.HavokSharedMotionConstraintManager", true)!;
var multiType = physicsAsm.GetType("Keen.VRage.Physics.Havok.MotionSharing.MultiEntitySharedMotionSessionComponent", true)!;
var sharedMotionDataType = physicsAsm.GetType("Keen.VRage.Physics.Havok.MotionSharing.SharedMotionData", true)!;
var bodyProxyType = physicsAsm.GetType("Keen.VRage.Physics.Havok.BodyProxy", true)!;
var dynamicTagType = physicsAsm.GetType("Keen.VRage.Physics.Data.DynamicTag", true)!;
var kinematicTagType = physicsAsm.GetType("Keen.VRage.Physics.Data.KinematicTag", true)!;
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;

var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
Check(getPatchInfo.Invoke(null, new object[] { smcMgrType.GetMethod("ReconcileEdge", AnyInst, new[] { dEntityType, dEntityType })! }) != null,
    "Missing Harmony patch on HavokSharedMotionConstraintManager.ReconcileEdge");
Check(getPatchInfo.Invoke(null, new object[] { multiType.GetMethod("ResolveStaticAnchor", AnyInst, new[] { dEntityType })! }) != null,
    "Missing Harmony patch on MultiEntitySharedMotionSessionComponent.ResolveStaticAnchor");
Check(getPatchInfo.Invoke(null, new object[] { multiType.GetMethod("RemoveFromGroup", AnyInst, new[] { dEntityType, typeof(bool) })! }) != null,
    "Missing Harmony patch on MultiEntitySharedMotionSessionComponent.RemoveFromGroup");
Console.WriteLine("[PASS] 1. All KeenGuards installed and Harmony patches active on ReconcileEdge, ResolveStaticAnchor, and RemoveFromGroup");

// Register DCS data types and create a real Scene.
foreach (var t in new[] { dEntityType, bodyProxyType, sharedMotionDataType, dynamicTagType, kinematicTagType })
    runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { t });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneCtorArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"SharedMotionGuardTest" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneCtorArgs);
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var removeEntityMethod = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;

// Create real MultiEntitySharedMotionSessionComponent wired to a Session whose Scene is our real Scene.
object multi = RuntimeHelpers.GetUninitializedObject(multiType);
PropertyInfo? sessionProp = null;
for (Type? cur = multiType; cur != null && sessionProp == null; cur = cur.BaseType)
    sessionProp = cur.GetProperty("Session", AnyInst);
Check(sessionProp != null, "Could not find Session property on MultiEntitySharedMotionSessionComponent");

object fakeSession = RuntimeHelpers.GetUninitializedObject(sessionProp!.PropertyType);
bool sceneWired = false;
for (Type? cur = fakeSession.GetType(); cur != null; cur = cur.BaseType)
{
    var sf = cur.GetField("<Scene>k__BackingField", AnyInst) ?? cur.GetField("_scene", AnyInst);
    if (sf != null && sf.FieldType == sceneType)
    {
        sf.SetValue(fakeSession, scene);
        sceneWired = true;
    }
}
Check(sceneWired, "Could not bind Scene onto Session");

bool sessionWired = false;
for (Type? cur = multiType; cur != null; cur = cur.BaseType)
{
    var sf = cur.GetField("<Session>k__BackingField", AnyInst) ?? cur.GetField("_session", AnyInst);
    if (sf != null && sf.FieldType.IsAssignableFrom(fakeSession.GetType()))
    {
        sf.SetValue(multi, fakeSession);
        sessionWired = true;
    }
}
Check(sessionWired, "Could not bind Session onto MultiEntitySharedMotionSessionComponent");

// Initialize _groups FreeList on MultiEntitySharedMotionSessionComponent.
var groupsField = multiType.GetField("_groups", AnyInst)!;
groupsField.SetValue(multi, Activator.CreateInstance(groupsField.FieldType, new object?[] { 16, null, true })!);

// Create real HavokSharedMotionConstraintManager backed by our MultiEntitySharedMotionSessionComponent.
object mgr = Activator.CreateInstance(smcMgrType, new[] { multi })!;

var setMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
var hasMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Has" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
void SetData(object ctx, Type dataType, object val) => setMethodDef.MakeGenericMethod(dataType).Invoke(ctx, new[] { val });
bool HasData(object ctx, Type dataType) => (bool)hasMethodDef.MakeGenericMethod(dataType).Invoke(ctx, null)!;

unsafe object MakeBodyProxy(nint worldPtr)
{
    object bp = Activator.CreateInstance(bodyProxyType)!;
    bodyProxyType.GetField("World", AnyInst)!.SetValue(bp, Pointer.Box((void*)worldPtr, bodyProxyType.GetField("World", AnyInst)!.FieldType));
    return bp;
}

(object dEntity, object ctx) MakeBodyEntity(bool simulated, nint worldPtr = 0x1000, bool dynamic = true)
{
    var types = new List<Type>();
    if (dynamic) types.Add(dynamicTagType);
    if (simulated) types.Add(bodyProxyType);
    object ctx = addEntityTypes.Invoke(scene, new object[] { types.ToArray() })!;
    if (simulated) SetData(ctx, bodyProxyType, MakeBodyProxy(worldPtr));
    object dEnt = dEntityCtxType.GetField("Entity", AnyInst)?.GetValue(ctx)
        ?? dEntityCtxType.GetProperty("Entity", AnyInst)!.GetValue(ctx)!;
    return (dEnt, ctx);
}

var onAdded = smcMgrType.GetMethod("OnSharedMotionConnectionAdded", AnyInst)!;
var onRemoved = smcMgrType.GetMethod("OnSharedMotionConnectionRemoved", AnyInst)!;
var process = smcMgrType.GetMethod("Process", AnyInst)!;
var onBecameSim = smcMgrType.GetMethod("OnBodyBecameSimulated", AnyInst)!;
var reconcileEdge = smcMgrType.GetMethod("ReconcileEdge", AnyInst)!;
var areOnSameWorld = multiType.GetMethod("AreOnSameWorld", AnyInst)!;
var areSharingMotion = multiType.GetMethod("AreBodiesSharingMotion", AnyInst)!;
var resolveStaticAnchor = multiType.GetMethod("ResolveStaticAnchor", AnyInst)!;
var removeFromGroup = multiType.GetMethod("RemoveFromGroup", AnyInst)!;

int GetMapCount(object obj, string fieldName)
{
    object map = obj.GetType().GetField(fieldName, AnyInst)!.GetValue(obj)!;
    return (int)map.GetType().GetProperty("Count", AnyInst)!.GetValue(map)!;
}

// ---------------------------------------------------------------------------
// Test 2: Exact b3c5f1bf repro - OnBodyBecameSimulated when peer DEntity was destroyed
// ---------------------------------------------------------------------------
{
    var (aliveA, ctxA) = MakeBodyEntity(simulated: true, worldPtr: 0x1000);
    var (peerB, _) = MakeBodyEntity(simulated: false);

    // Connect aliveA <-> peerB: aliveA becomes a forced-static pending anchor waiting on unsimulated peerB.
    onAdded.Invoke(mgr, new[] { aliveA, peerB });
    process.Invoke(mgr, null);
    Check(HasData(ctxA, sharedMotionDataType), "Expected aliveA to receive SharedMotionData forced-static placeholder");
    Check(GetMapCount(mgr, "_connections") == 2, $"Expected 2 connection map entries, got {GetMapCount(mgr, "_connections")}");
    Check(GetMapCount(mgr, "_pendingAnchors") == 1, $"Expected 1 pending anchor entry, got {GetMapCount(mgr, "_pendingAnchors")}");

    // Destroy peerB in the Scene (simulating client subset unload / entity removal before constraint removal).
    removeEntityMethod.Invoke(scene, new[] { peerB });

    // Confirm unguarded AreOnSameWorld(aliveA, peerB) throws the exact b3c5f1bf NullReferenceException!
    bool sawVanillaNre = false;
    try
    {
        object?[] args2 = new object?[] { aliveA, peerB, false, false };
        areOnSameWorld.Invoke(multi, args2);
    }
    catch (TargetInvocationException tie) when (tie.InnerException is NullReferenceException)
    {
        sawVanillaNre = true;
    }
    Check(sawVanillaNre, "Expected unguarded MultiEntitySharedMotionSessionComponent.AreOnSameWorld to throw NullReferenceException on dead peer");

    // Now invoke OnBodyBecameSimulated(aliveA) (exact HavokWorldHelper.MigrateBodies call path):
    // must NOT throw, must purge the stale edge, clear pending anchor, and release aliveA from forced-static group!
    LogSpy.Messages.Clear();
    onBecameSim.Invoke(mgr, new[] { aliveA });
    Check(GetMapCount(mgr, "_connections") == 0, $"Stale edge must be purged from _connections, got {GetMapCount(mgr, "_connections")}");
    Check(GetMapCount(mgr, "_pendingAnchors") == 0, $"Pending anchor must be cleared, got {GetMapCount(mgr, "_pendingAnchors")}");
    Check(!HasData(ctxA, sharedMotionDataType), "aliveA should be released from forced-static placeholder group once its dead peer is purged");
    Check(LogSpy.Messages.Any(m => m.Contains("purged a shared-motion constraint edge referencing a dead entity")),
        "Expected shared-motion-dead-edge warning");
    Console.WriteLine("[PASS] 2. Exact b3c5f1bf repro: unguarded AreOnSameWorld threw NRE, guarded OnBodyBecameSimulated purged dead edge and released alive anchor");
}

// ---------------------------------------------------------------------------
// Test 3: Dead anchor with pending anchor pointing to alive peer
// ---------------------------------------------------------------------------
{
    var (deadAnchor, _) = MakeBodyEntity(simulated: true, worldPtr: 0x1000);
    var (alivePeer, _) = MakeBodyEntity(simulated: false);

    onAdded.Invoke(mgr, new[] { deadAnchor, alivePeer });
    process.Invoke(mgr, null);
    Check(GetMapCount(mgr, "_pendingAnchors") == 1, "Expected pending anchor on deadAnchor");

    // Destroy deadAnchor while alivePeer stays alive; alivePeer later migrates / becomes simulated.
    removeEntityMethod.Invoke(scene, new[] { deadAnchor });
    onBecameSim.Invoke(mgr, new[] { alivePeer });
    Check(GetMapCount(mgr, "_connections") == 0, $"Expected _connections empty after purging dead anchor, got {GetMapCount(mgr, "_connections")}");
    Check(GetMapCount(mgr, "_pendingAnchors") == 0, $"Expected _pendingAnchors empty after DropPendingAnchorDirect, got {GetMapCount(mgr, "_pendingAnchors")}");
    Console.WriteLine("[PASS] 3. Dead anchor with pending anchor entry stripped directly without calling ResolveStaticAnchor on dead entity");
}

// ---------------------------------------------------------------------------
// Test 4: Healthy live edges & existing SharedMotionFinalizer preserved intact
// ---------------------------------------------------------------------------
{
    // 4a: Two alive simulated bodies on the same world group together normally.
    var (liveA, _) = MakeBodyEntity(simulated: true, worldPtr: 0x1000);
    var (liveB, _) = MakeBodyEntity(simulated: true, worldPtr: 0x1000);
    onAdded.Invoke(mgr, new[] { liveA, liveB });
    process.Invoke(mgr, null);
    Check((bool)areSharingMotion.Invoke(multi, new[] { liveA, liveB })!, "Healthy same-world bodies must share motion normally");

    // Clean removal of healthy edge still works.
    onRemoved.Invoke(mgr, new[] { liveA, liveB });
    process.Invoke(mgr, null);
    Check(!(bool)areSharingMotion.Invoke(multi, new[] { liveA, liveB })!, "Healthy bodies must ungroup cleanly on removal");

    // 4b: Two alive unsimulated bodies still hit SharedMotionFinalizer (suppressing InvalidOperationException).
    var (unsimA, _) = MakeBodyEntity(simulated: false);
    var (unsimB, _) = MakeBodyEntity(simulated: false);
    reconcileEdge.Invoke(mgr, new[] { unsimA, unsimB }); // must not throw!
    Console.WriteLine("[PASS] 4. Healthy shared-motion grouping/ungrouping and existing SharedMotionFinalizer preserved untouched");
}

// ---------------------------------------------------------------------------
// Test 5: Direct ResolveStaticAnchor(dead) and RemoveFromGroup(dead) cleanup
// ---------------------------------------------------------------------------
{
    var (deadX, _) = MakeBodyEntity(simulated: true, worldPtr: 0x1000);
    var (aliveY, ctxY) = MakeBodyEntity(simulated: true, worldPtr: 0x1000);

    onAdded.Invoke(mgr, new[] { deadX, aliveY });
    process.Invoke(mgr, null);
    Check((bool)areSharingMotion.Invoke(multi, new[] { deadX, aliveY })!, "Expected deadX and aliveY to be grouped before destruction");

    // Destroy deadX while still in the shared-motion group!
    removeEntityMethod.Invoke(scene, new[] { deadX });

    // 5a: ResolveStaticAnchor(deadX) must not throw NRE.
    resolveStaticAnchor.Invoke(multi, new[] { deadX });
    Check(LogSpy.Messages.Any(m => m.Contains("skipped ResolveStaticAnchor for a dead shared-motion entity")),
        "Expected shared-motion-dead-anchor warning");

    // 5b: RemoveFromGroup(deadX) must not throw NRE and must cleanly dissolve the group & release lone aliveY!
    removeFromGroup.Invoke(multi, new object[] { deadX, false });
    Check(!HasData(ctxY, sharedMotionDataType), "Lone alive peer aliveY must be detached from dissolved group");
    Check(LogSpy.Messages.Any(m => m.Contains("purged a dead entity from shared-motion group tracking")),
        "Expected shared-motion-dead-remove warning");

    // 5c: Subsequent ProcessRemoval(deadX, aliveY) must also complete with zero errors!
    onRemoved.Invoke(mgr, new[] { deadX, aliveY });
    process.Invoke(mgr, null);
    Console.WriteLine("[PASS] 5. Direct ResolveStaticAnchor(dead), RemoveFromGroup(dead), and ProcessRemoval(dead, alive) complete cleanly without NRE");
}

// ---------------------------------------------------------------------------
// Test 6: Active group member dies before OnBodyBecameSimulated + ProcessSharedMotionTypeChanges dead entry
// ---------------------------------------------------------------------------
{
    var (aliveG1, ctxG1) = MakeBodyEntity(simulated: true, worldPtr: 0x1000);
    var (deadG2, _) = MakeBodyEntity(simulated: true, worldPtr: 0x1000);

    onAdded.Invoke(mgr, new[] { aliveG1, deadG2 });
    process.Invoke(mgr, null);
    Check((bool)areSharingMotion.Invoke(multi, new[] { aliveG1, deadG2 })!, "Expected aliveG1 and deadG2 to be in an active group");

    // Destroy deadG2 while in the active group, then trigger OnBodyBecameSimulated(aliveG1) BEFORE any removal!
    removeEntityMethod.Invoke(scene, new[] { deadG2 });
    onBecameSim.Invoke(mgr, new[] { aliveG1 });

    object connMap = smcMgrType.GetField("_connections", AnyInst)!.GetValue(mgr)!;
    var containsKey = connMap.GetType().GetMethod("ContainsKey", AnyInst)!;
    Check(!(bool)containsKey.Invoke(connMap, new[] { aliveG1 })! && !(bool)containsKey.Invoke(connMap, new[] { deadG2 })!,
        "Expected dead edge keys removed from _connections");
    Check(!HasData(ctxG1, sharedMotionDataType), "Expected active group dissolved and aliveG1 freed from SharedMotionData");

    // Clear aliveG1 from _bodyMotionTypeChanges (fake 0x1000 world pointer has no native HknpWorld),
    // then queue a dead entity in _bodyMotionTypeChanges and run ProcessSharedMotionTypeChanges():
    var bodyTypeChangesField = multiType.GetField("_bodyMotionTypeChanges", AnyInst)!;
    object changesSet = bodyTypeChangesField.GetValue(multi)!;
    changesSet.GetType().GetMethod("Clear", AnyInst)!.Invoke(changesSet, null);
    changesSet.GetType().GetMethod("Add", AnyInst)!.Invoke(changesSet, new[] { deadG2 });
    bodyTypeChangesField.SetValue(multi, changesSet);

    var processTypes = multiType.GetMethod("ProcessSharedMotionTypeChanges", AnyInst, Type.EmptyTypes)!;
    processTypes.Invoke(multi, null); // must strip deadG2 in prefix without NRE!
    object changesAfter = bodyTypeChangesField.GetValue(multi)!;
    int countAfter = (int)changesAfter.GetType().GetProperty("Count", AnyInst)!.GetValue(changesAfter)!;
    Check(countAfter == 0, $"Expected _bodyMotionTypeChanges empty after purging dead entity, got {countAfter}");
    Console.WriteLine("[PASS] 6. Active group dissolved on ReconcileEdge dead peer & ProcessSharedMotionTypeChanges strips dead entries cleanly");
}

Console.WriteLine("ALL SHARED MOTION DEAD EDGE CHECKS PASSED!");

static class LogSpy
{
    public static readonly List<string> Messages = new();
    public static bool CaptureInfo(string message) { Messages.Add(message); return false; }
    public static bool CaptureWarn(string message) { Messages.Add(message); return false; }
    public static bool SkipNativeInit() => false;
}

static unsafe class LinuxNativeMemoryShim
{
    private static readonly Dictionary<nint, ulong> Sizes = new();
    private static readonly object Gate = new();

    public static bool Allocate(nuint size, nuint alignment, ref nint __result)
    {
        nuint allocSize = size == 0 ? 1u : size;
        nuint align = alignment < 16 ? 16u : alignment;
        void* ptr = NativeMemory.AlignedAlloc(allocSize, align);
        NativeMemory.Clear(ptr, allocSize);
        nint addr = (nint)ptr;
        lock (Gate) Sizes[addr] = allocSize;
        __result = addr;
        return false;
    }

    public static bool Free(nint ptr)
    {
        if (ptr == 0) return false;
        lock (Gate) Sizes.Remove(ptr);
        NativeMemory.AlignedFree((void*)ptr);
        return false;
    }

    public static bool GetAllocationSize(nint ptr, ref nuint __result)
    {
        lock (Gate) __result = Sizes.TryGetValue(ptr, out ulong sz) ? (nuint)sz : 0u;
        return false;
    }
}
