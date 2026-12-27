using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: StagedReplicationOfflineChecks <Game2 directory> <Y51_SE2Online.dll>");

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

var libraryAsm = Assembly.Load("VRage.Library");
var coreAsm = Assembly.Load("VRage.Core");
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var dcsAsm = Assembly.Load("VRage.DCS");
var mpAsm = Assembly.Load("VRage.Multiplayer");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.staged-offline.spy")!;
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
}

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

var stagedRepType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.StagedReplication", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.staged-offline.test")!;
stagedRepType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var clientCtxType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ClientSceneContext", true)!;
var addPendingMethod = clientCtxType.GetMethod("AddPendingStagedEntitiesToScene", AnyInst)!;
var addBatchMethod = clientCtxType.GetMethod("AddPendingStagedBatch", AnyInst)!;

var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
Check(getPatchInfo.Invoke(null, new object[] { addPendingMethod }) != null, "Missing prefix on ClientSceneContext.AddPendingStagedEntitiesToScene");
Console.WriteLine("[PASS] 1. StagedReplication.Install patched ClientSceneContext.AddPendingStagedEntitiesToScene");

// Ensure MpPlugin.Online == false (exact offline InProcess session condition of report b2849807!).
var mpPluginType = pluginAsm.GetType("Y51_SE2Online.MpPlugin", true)!;
Check(!(bool)mpPluginType.GetProperty("Online", AnyStat)!.GetValue(null)!, "Expected MpPlugin.Online == false for offline test");

// Spy on Session.AddEntityBundleToScene(ReadOnlySpan<Entity>) to verify exact entities passed through!
var sessionType = coreGameAsm.GetType("Keen.VRage.Core.Game.Systems.Session", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var roSpanEntityType = typeof(ReadOnlySpan<>).MakeGenericType(entityType);
var addBundleMethod = sessionType.GetMethod("AddEntityBundleToScene", AnyInst, new[] { roSpanEntityType })!;

var dynAsm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("BundleSpyAsm"), AssemblyBuilderAccess.Run);
var dynMod = dynAsm.DefineDynamicModule("Main");
var tb = dynMod.DefineType("BundleSpyGen", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
var mb = tb.DefineMethod("AddBundlePrefix", MethodAttributes.Public | MethodAttributes.Static, typeof(bool), new[] { roSpanEntityType });
mb.DefineParameter(1, ParameterAttributes.None, "entities");
var il = mb.GetILGenerator();
var getLen = roSpanEntityType.GetProperty("Length")!.GetGetMethod()!;
var getItem = roSpanEntityType.GetMethod("get_Item")!;
var locI = il.DeclareLocal(typeof(int));
var loopStart = il.DefineLabel();
var loopCond = il.DefineLabel();
il.Emit(OpCodes.Ldarga_S, (byte)0);
il.Emit(OpCodes.Call, getLen);
il.Emit(OpCodes.Call, typeof(BundleSpy).GetMethod(nameof(BundleSpy.BeginCall), AnyStat)!);
il.Emit(OpCodes.Ldc_I4_0);
il.Emit(OpCodes.Stloc, locI);
il.Emit(OpCodes.Br, loopCond);
il.MarkLabel(loopStart);
il.Emit(OpCodes.Ldarga_S, (byte)0);
il.Emit(OpCodes.Ldloc, locI);
il.Emit(OpCodes.Call, getItem);
il.Emit(OpCodes.Ldind_Ref);
il.Emit(OpCodes.Call, typeof(BundleSpy).GetMethod(nameof(BundleSpy.RecordEntity), AnyStat)!);
il.Emit(OpCodes.Ldloc, locI);
il.Emit(OpCodes.Ldc_I4_1);
il.Emit(OpCodes.Add);
il.Emit(OpCodes.Stloc, locI);
il.MarkLabel(loopCond);
il.Emit(OpCodes.Ldloc, locI);
il.Emit(OpCodes.Ldarga_S, (byte)0);
il.Emit(OpCodes.Call, getLen);
il.Emit(OpCodes.Blt, loopStart);
il.Emit(OpCodes.Ldc_I4_0);
il.Emit(OpCodes.Ret);
SpyPatch(addBundleMethod, tb.CreateType()!.GetMethod("AddBundlePrefix")!);

// Build real Scene + staged live Entity + destroyed staged Entity.
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var stagingTagType = dcsAsm.GetType("Keen.VRage.DCS.CoreData.StagingTag", true)!;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var worldTransformType = coreAsm.GetType("Keen.VRage.Core.WorldTransform", true)!;
foreach (var t in new[] { dEntityType, worldTransformType, stagingTagType })
    runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { t });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"StagedOfflineTest" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneArgs);
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var removeEntity = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;

var compositionDataType = entityType.GetProperty("CompositionData", AnyInst)!.PropertyType;
(object ent, object dEnt) MakeStagedEntity()
{
    object ctx = addEntityTypes.Invoke(scene, new object[] { new[] { worldTransformType, stagingTagType } })!;
    object ent = RuntimeHelpers.GetUninitializedObject(entityType);
    entityType.GetProperty("Data", AnyInst)!.SetValue(ent, ctx);
    entityType.GetProperty("CompositionData", AnyInst)!.SetValue(ent,
        Activator.CreateInstance(compositionDataType, AnyInst, null, new object[] { 0 }, null)!);
    object dEnt = dEntityCtxType.GetField("Entity", AnyInst)?.GetValue(ctx) ?? dEntityCtxType.GetProperty("Entity", AnyInst)!.GetValue(ctx)!;
    return (ent, dEnt);
}

var (liveStagedEnt, _) = MakeStagedEntity();
var (deadStagedEnt, deadDEnt) = MakeStagedEntity();
removeEntity.Invoke(scene, new[] { deadDEnt });

// Construct ClientSceneContext with _pendingStagedEntityBatches and SessionComponent.Session wired.
object clientCtx = RuntimeHelpers.GetUninitializedObject(clientCtxType);
var queueField = clientCtxType.GetField("_pendingStagedEntityBatches", AnyInst)!;
object queueObj = Activator.CreateInstance(queueField.FieldType)!;
queueField.SetValue(clientCtx, queueObj);

object gameSession = RuntimeHelpers.GetUninitializedObject(sessionType);
var baseCtxType = clientCtxType.BaseType!;
var sessionCompField = baseCtxType.GetFields(AnyInst).First(f => f.Name.Contains("SessionComponent", StringComparison.OrdinalIgnoreCase));
object sessionComp = RuntimeHelpers.GetUninitializedObject(sessionCompField.FieldType);
coreGameAsm.GetType("Keen.VRage.Core.Game.Components.SessionComponent", true)!
    .GetField("<Session>k__BackingField", AnyInst)!.SetValue(sessionComp, gameSession);
sessionCompField.SetValue(clientCtx, sessionComp);

Array MakeEntArray(params object[] ents)
{
    var arr = Array.CreateInstance(entityType, ents.Length);
    for (int i = 0; i < ents.Length; i++) arr.SetValue(ents[i], i);
    return arr;
}

// Case A: Offline batch with { deadStagedEnt, liveStagedEnt } filters out deadStagedEnt and passes ONLY liveStagedEnt!
addBatchMethod.Invoke(clientCtx, new object[] { MakeEntArray(deadStagedEnt, liveStagedEnt) });
addPendingMethod.Invoke(clientCtx, new object[] { MakeEntArray(liveStagedEnt) });
Check(BundleSpy.Calls == 1 && BundleSpy.Seen.Count == 1 && ReferenceEquals(BundleSpy.Seen[0], liveStagedEnt),
    $"Expected only liveStagedEnt added to scene offline, got Calls={BundleSpy.Calls}, Seen={BundleSpy.Seen.Count}");
Check(LogSpy.Messages.Any(m => m.Contains("staged entities were removed before their batch completed")),
    "Expected staged-client-dead warning log offline");
Console.WriteLine("[PASS] 2. Offline InProcess staged batch filtered destroyed entity and added only live staged entity");

// Case B: Batch where ALL staged entities were destroyed dequeues cleanly and skips AddEntityBundleToScene completely!
addBatchMethod.Invoke(clientCtx, new object[] { MakeEntArray(deadStagedEnt) });
addPendingMethod.Invoke(clientCtx, new object[] { MakeEntArray() });
Check(BundleSpy.Calls == 1, "All-dead staged batch must dequeue and skip Session.AddEntityBundleToScene");
int remainingBatches = (int)queueObj.GetType().GetProperty("Count")!.GetValue(queueObj)!;
Check(remainingBatches == 0, $"Expected empty _pendingStagedEntityBatches queue, got {remainingBatches}");
Console.WriteLine("[PASS] 3. All-dead staged batch dequeued cleanly without calling AddEntityBundleToScene");

Console.WriteLine("ALL STAGED REPLICATION OFFLINE CHECKS PASSED.");

public static class BundleSpy
{
    public static int Calls;
    public static readonly List<object> Seen = new();
    public static void BeginCall(int count) { Calls++; Seen.Clear(); }
    public static void RecordEntity(object e) { Seen.Add(e); }
}

internal static class LogSpy
{
    public static readonly List<string> Messages = new();
    public static bool CaptureWarn(string message) { Messages.Add("WARN: " + message); return false; }
}

internal static unsafe class LinuxNativeMemoryShim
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
