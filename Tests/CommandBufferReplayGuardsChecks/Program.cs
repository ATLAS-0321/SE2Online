using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: CommandBufferReplayGuardsChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var dcsAsm = Assembly.Load("VRage.DCS");
var physicsAsm = Assembly.Load("VRage.Physics");
var winPlatformAsm = Assembly.Load("VRage.Platform.Windows");
var mpAsm = Assembly.Load("VRage.Multiplayer");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.cb-replay-guards.spy")!;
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

var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var sceneCbType = sceneType.GetNestedType("CommandBuffer", BindingFlags.NonPublic)!;
var queryFlagsType = sceneType.GetNestedType("DataPointerQueryFlags", BindingFlags.Public | BindingFlags.NonPublic)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var compositionDataType = entityType.GetProperty("CompositionData", AnyInst)!.PropertyType;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var worldTransformType = coreAsm.GetType("Keen.VRage.Core.WorldTransform", true)!;
var vec3dType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3D", true)!;
var quatType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Quaternion", true)!;

runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { dEntityType });
object wtInfo = runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { worldTransformType })!;
int wtTypeId = (int)(wtInfo.GetType().GetProperty("TypeId", AnyInst)?.GetValue(wtInfo) ?? wtInfo.GetType().GetField("TypeId", AnyInst)!.GetValue(wtInfo))!;

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneCtorArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"CbReplayTestScene" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneCtorArgs);

object dummyCompData = Activator.CreateInstance(compositionDataType, AnyInst, null, new object[] { 1 }, null)!;
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var removeEntityMethod = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;

object MakeWorldTransform(double x, double y, double z)
{
    object wt = Activator.CreateInstance(worldTransformType)!;
    object pos = Activator.CreateInstance(vec3dType, new object[] { x, y, z })!;
    object rot = quatType.GetField("Identity", AnyStat)!.GetValue(null)!;
    worldTransformType.GetField("Position", AnyInst)!.SetValue(wt, pos);
    worldTransformType.GetField("Orientation", AnyInst)!.SetValue(wt, rot);
    return wt;
}

double ReadWorldX(object dCtx)
{
    var getMethod = dEntityCtxType.GetMethods(AnyInst)
        .Single(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
        .MakeGenericMethod(worldTransformType);
    object wt = getMethod.Invoke(dCtx, null)!;
    object pos = worldTransformType.GetField("Position", AnyInst)!.GetValue(wt)!;
    return (double)vec3dType.GetField("X", AnyInst)!.GetValue(pos)!;
}

(object Entity, object DEntity, object DCtx) SpawnEntity(bool withTransform)
{
    object dCtx = addEntityTypes.Invoke(scene, new object[] { withTransform ? new[] { worldTransformType } : Type.EmptyTypes })!;
    object dEnt = dEntityCtxType.GetField("Entity", AnyInst)!.GetValue(dCtx)!;
    object ent = RuntimeHelpers.GetUninitializedObject(entityType);
    entityType.GetProperty("Data", AnyInst)!.SetValue(ent, dCtx);
    entityType.GetProperty("CompositionData", AnyInst)!.SetValue(ent, dummyCompData);
    return (ent, dEnt, dCtx);
}

var dataCbType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.InProcess.DataCommandBuffer", true)!;
var writeDataGeneric = dataCbType.GetMethods(AnyInst)
    .Single(m => m.Name == "WriteData" && m.IsGenericMethodDefinition).MakeGenericMethod(worldTransformType);
var removeDataGeneric = dataCbType.GetMethods(AnyInst)
    .Single(m => m.Name == "RemoveData" && m.IsGenericMethodDefinition).MakeGenericMethod(worldTransformType);
var replayClientMethod = dataCbType.GetMethod("ReplayClient", AnyInst)!;
var replayServerMethod = dataCbType.GetMethod("ReplayServer", AnyInst)!;

void RecordSceneCbAdd(object sceneCb, object dEnt, double x)
{
    // AddData returns ref byte (ByRef return): copy WorldTransform bytes via a small helper or WriteBuffer directly.
    // Scene.CommandBuffer.AddData(DEntity, int, nint, DataPointerQueryFlags) returns ref byte pointing into the command buffer slot.
    var cbBaseType = dcsAsm.GetType("Keen.VRage.DCS.Utils.CommandBufferBase", true)!;
    var committedBuffers = (List<byte[]>)cbBaseType.GetField("_committedBuffers", AnyInst)!.GetValue(sceneCb)!;
    byte[] buf = committedBuffers[^1];
    int offset = Unsafe.ReadUnaligned<int>(ref buf[0]);
    int dSize = Marshal.SizeOf(dEntityType);
    int wtSize = Marshal.SizeOf(worldTransformType);
    int recLen = 1 + dSize + 12 + wtSize;
    buf[offset] = 0; // C_ADD_DATA
    nint tmp = Marshal.AllocHGlobal(Math.Max(dSize, wtSize));
    try
    {
        Marshal.StructureToPtr(dEnt, tmp, false);
        Marshal.Copy(tmp, buf, offset + 1, dSize);
        Unsafe.WriteUnaligned(ref buf[offset + 1 + dSize], wtTypeId);
        Unsafe.WriteUnaligned(ref buf[offset + 1 + dSize + 4], 3); // WriteAccess (MarkWrite | AddIfNeeded)
        Unsafe.WriteUnaligned(ref buf[offset + 1 + dSize + 8], wtSize);
        Marshal.StructureToPtr(MakeWorldTransform(x, 0, 0), tmp, false);
        Marshal.Copy(tmp, buf, offset + 1 + dSize + 12, wtSize);
    }
    finally { Marshal.FreeHGlobal(tmp); }
    Unsafe.WriteUnaligned(ref buf[0], offset + recLen);
}

var sceneCbInit = sceneCbType.GetMethod("Init", AnyInst)!;
var sceneCbReplay = sceneCbType.GetMethod("Replay", AnyInst)!;
var sceneCbRemoveData = sceneCbType.GetMethod("RemoveData", AnyInst)!;
var sceneCbRemoveEntity = sceneCbType.GetMethod("RemoveEntity", AnyInst)!;

// 1. Pre-fix reproduction A: Scene.CommandBuffer.Replay on dead DEntity throws NullReferenceException.
{
    var (_, deadDEnt, _) = SpawnEntity(withTransform: false);
    object sceneCb = Activator.CreateInstance(sceneCbType, true)!;
    sceneCbInit.Invoke(sceneCb, new object[] { false });
    RecordSceneCbAdd(sceneCb, deadDEnt, 123.0);
    removeEntityMethod.Invoke(scene, new[] { deadDEnt });

    bool threw = false;
    try { sceneCbReplay.Invoke(sceneCb, new[] { scene }); }
    catch (TargetInvocationException tie) when (tie.InnerException is NullReferenceException) { threw = true; }
    Check(threw, "Expected pre-fix Scene.CommandBuffer.Replay on dead DEntity to throw NullReferenceException");
    Console.WriteLine("[PASS] Pre-fix reproduced: Scene.CommandBuffer.Replay throws NullReferenceException on unrolled/destroyed DEntity.");
}

// 2. Pre-fix reproduction B: DataCommandBuffer.ReplayClient on dead Entity throws NullReferenceException.
{
    var (deadEnt, deadDEnt, _) = SpawnEntity(withTransform: true);
    object dataCb = Activator.CreateInstance(dataCbType, true)!;
    object[] writeArgs = { deadEnt, MakeWorldTransform(50, 0, 0) };
    writeDataGeneric.Invoke(dataCb, writeArgs);
    removeEntityMethod.Invoke(scene, new[] { deadDEnt });

    bool threw = false;
    try { replayClientMethod.Invoke(dataCb, new[] { scene }); }
    catch (TargetInvocationException tie) when (tie.InnerException is NullReferenceException) { threw = true; }
    Check(threw, "Expected pre-fix DataCommandBuffer.ReplayClient on dead Entity to throw NullReferenceException");
    Console.WriteLine("[PASS] Pre-fix reproduced: DataCommandBuffer.ReplayClient throws NullReferenceException on destroyed Entity.");
}

// 3. Install KeenGuards and verify 0 failures.
var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
var infoLogs = new List<string>();
var warnLogs = new List<string>();
LogSpy.Infos = infoLogs;
LogSpy.Warns = warnLogs;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.OnInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.OnWarn), AnyStat)!);

object harmony = Activator.CreateInstance(harmonyType, "se2online.cb-replay-guards.checks")!;
var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { harmony });

string? summary = infoLogs.LastOrDefault(l => l.Contains("keen guards:", StringComparison.Ordinal));
Check(summary != null && summary.Contains("52 of 52 installed", StringComparison.Ordinal),
    $"Expected 'keen guards: 52 of 52 installed', got '{summary}' (warns: {string.Join(" | ", warnLogs)})");
Console.WriteLine("Guard install log: " + summary);

// 4. Post-fix verification A: Scene.CommandBuffer.Replay drops dead DEntity commands and applies live DEntity command.
{
    var (_, dead1, _) = SpawnEntity(false);
    var (_, live, liveCtx) = SpawnEntity(false);
    var (_, dead2, _) = SpawnEntity(true);

    object sceneCb = Activator.CreateInstance(sceneCbType, true)!;
    sceneCbInit.Invoke(sceneCb, new object[] { false });
    RecordSceneCbAdd(sceneCb, dead1, 11.0);
    RecordSceneCbAdd(sceneCb, live, 77.0);
    sceneCbRemoveData.Invoke(sceneCb, new object[] { dead2, wtTypeId, true });
    sceneCbRemoveEntity.Invoke(sceneCb, new object[] { dead1 });

    removeEntityMethod.Invoke(scene, new[] { dead1 });
    removeEntityMethod.Invoke(scene, new[] { dead2 });

    sceneCbReplay.Invoke(sceneCb, new[] { scene });
    Check(Math.Abs(ReadWorldX(liveCtx) - 77.0) < 1e-4, $"Expected live entity WorldTransform.X == 77.0 after Scene.CommandBuffer.Replay, got {ReadWorldX(liveCtx)}");
    Console.WriteLine("[PASS] Post-fix verified: Scene.CommandBuffer.Replay drops dead DEntity records and replays live DEntity records.");
}

// 5. Post-fix verification B: DataCommandBuffer.ReplayClient & ReplayServer drop dead Entity records and apply live Entity records.
{
    var (dead1, dead1DEnt, _) = SpawnEntity(true);
    var (live, _, liveCtx) = SpawnEntity(true);
    var (dead2, dead2DEnt, _) = SpawnEntity(true);

    object dataCb = Activator.CreateInstance(dataCbType, true)!;
    writeDataGeneric.Invoke(dataCb, new object[] { dead1, MakeWorldTransform(999, 0, 0) });
    writeDataGeneric.Invoke(dataCb, new object[] { live, MakeWorldTransform(42, 0, 0) });
    removeDataGeneric.Invoke(dataCb, new object[] { dead2 });

    removeEntityMethod.Invoke(scene, new[] { dead1DEnt });
    removeEntityMethod.Invoke(scene, new[] { dead2DEnt });

    replayClientMethod.Invoke(dataCb, new[] { scene });
    Check(Math.Abs(ReadWorldX(liveCtx) - 42.0) < 1e-4, $"Expected live entity WorldTransform.X == 42.0 after ReplayClient, got {ReadWorldX(liveCtx)}");

    // ReplayServer with real InboundCommunicationContext + InProcessReplicationTracker:
    var serverTransportType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.InProcess.InProcessServerPeerTransportSessionComponent", true)!;
    var trackerType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.InProcess.InProcessReplicationTracker", true)!;
    var inboundCtxType = serverTransportType.GetNestedType("InboundCommunicationContext", BindingFlags.NonPublic | BindingFlags.Public)!;

    object fakeServerTransport = RuntimeHelpers.GetUninitializedObject(serverTransportType);
    object hostCompEntity = SpawnEntity(false).Entity;
    dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(fakeServerTransport, hostCompEntity);
    object tracker = Activator.CreateInstance(trackerType, AnyInst, null, new[] { fakeServerTransport }, null)!;
    serverTransportType.GetProperty("Tracker", AnyInst)!.SetValue(fakeServerTransport, tracker);
    object inboundCtx = Activator.CreateInstance(inboundCtxType, AnyInst, null, new[] { fakeServerTransport }, null)!;

    var remoteToLocal = (System.Collections.IDictionary)trackerType.BaseType!.GetField("_remoteToLocalPairing", AnyInst)!.GetValue(tracker)!;
    object clientDeadStub = RuntimeHelpers.GetUninitializedObject(entityType);
    object clientLiveStub = RuntimeHelpers.GetUninitializedObject(entityType);
    object clientUnmappedStub = RuntimeHelpers.GetUninitializedObject(entityType);

    var (serverDead, serverDeadDEnt, _) = SpawnEntity(true);
    var (serverLive, _, serverLiveCtx) = SpawnEntity(true);
    remoteToLocal.Add(clientDeadStub, serverDead);
    remoteToLocal.Add(clientLiveStub, serverLive);

    object serverCb = Activator.CreateInstance(dataCbType, true)!;
    writeDataGeneric.Invoke(serverCb, new object[] { clientDeadStub, MakeWorldTransform(888, 0, 0) });
    writeDataGeneric.Invoke(serverCb, new object[] { clientLiveStub, MakeWorldTransform(55, 0, 0) });
    writeDataGeneric.Invoke(serverCb, new object[] { clientUnmappedStub, MakeWorldTransform(777, 0, 0) });

    // Destroy serverDead directly in Scene while _remoteToLocalPairing still maps clientDeadStub -> serverDead (exact report a7f2496a state):
    removeEntityMethod.Invoke(scene, new[] { serverDeadDEnt });

    replayServerMethod.Invoke(serverCb, new[] { inboundCtx, scene });
    Check(Math.Abs(ReadWorldX(serverLiveCtx) - 55.0) < 1e-4, $"Expected serverLive WorldTransform.X == 55.0 after ReplayServer, got {ReadWorldX(serverLiveCtx)}");
    Console.WriteLine("[PASS] Post-fix verified: DataCommandBuffer.ReplayClient and ReplayServer drop dead paired entities and replay live entities.");
}

Console.WriteLine("ALL COMMAND BUFFER REPLAY GUARDS CHECKS PASSED.");

public static class LogSpy
{
    public static List<string>? Infos;
    public static List<string>? Warns;

    public static bool OnInfo(string message) { Infos?.Add(message); return false; }
    public static bool OnWarn(string message) { Warns?.Add(message); return false; }
    public static bool SkipNativeInit() => false;
}

public static unsafe class LinuxNativeMemoryShim
{
    public static bool Allocate(nuint size, uint alignment, out nint __result)
    {
        nuint effAlign = Math.Max(alignment, (nuint)sizeof(nuint));
        nuint total = size + effAlign + (nuint)sizeof(nuint) * 2;
        void* raw = NativeMemory.AlignedAlloc(total, effAlign);
        nuint aligned = ((nuint)raw + (nuint)sizeof(nuint) * 2 + effAlign - 1) & ~(effAlign - 1);
        *((nuint*)aligned - 1) = (nuint)raw;
        *((nuint*)aligned - 2) = size;
        __result = (nint)aligned;
        return false;
    }

    public static bool Free(nint ptr)
    {
        if (ptr != 0)
        {
            void* raw = (void*)*((nuint*)ptr - 1);
            NativeMemory.AlignedFree(raw);
        }
        return false;
    }

    public static bool GetAllocationSize(nint ptr, out nuint __result)
    {
        __result = ptr != 0 ? *((nuint*)ptr - 2) : 0;
        return false;
    }
}
