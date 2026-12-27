using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: RenderEntityHandlerGuardsChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var dcsAsm = Assembly.Load("VRage.DCS");
var physicsAsm = Assembly.Load("VRage.Physics");
_ = Assembly.Load("VRage.Platform.Windows");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.render-entity.spy")!;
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

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

Check(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "VRage.Render12"),
    "VRage.Render12 must not be preloaded before KeenGuards.Install");

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.render-entity.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var render12Asm = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => a.GetName().Name == "VRage.Render12")
    ?? throw new InvalidOperationException("KeenGuards.Install did not resolve VRage.Render12 on demand");
var sceneManagerType = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.SceneManager", true)!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;

var entityHandlers = sceneManagerType
    .GetMethods(AnyInst | BindingFlags.DeclaredOnly)
    .Where(m => m.CustomAttributes.Any(a => a.AttributeType.Name == "EntityInstanceHandlerAttribute"))
    .ToList();

Check(entityHandlers.Count >= 90, $"Expected >= 90 EntityInstanceHandler methods on SceneManager, found {entityHandlers.Count}");
foreach (var method in entityHandlers)
    Check(getPatchInfo.Invoke(null, new object[] { method }) != null, $"Missing Harmony finalizer on SceneManager.{method.Name}");

var destroyInternal = sceneManagerType.GetMethod("DestroyEntityInternal", AnyInst)!;
var destroyPooled = sceneManagerType.GetMethod("DestroyPooledInstancedModelEntity", AnyInst)!;
Check(getPatchInfo.Invoke(null, new object[] { destroyInternal }) != null, "Missing Harmony finalizer on SceneManager.DestroyEntityInternal");
Check(getPatchInfo.Invoke(null, new object[] { destroyPooled }) != null, "Missing Harmony finalizer on SceneManager.DestroyPooledInstancedModelEntity");
Console.WriteLine($"[PASS] 1. All {entityHandlers.Count} EntityInstanceHandler methods plus DestroyEntityInternal/DestroyPooledInstancedModelEntity patched on SceneManager");

// Case A: Exact crash reproduction (report f1ed4896): IDecalEntity_SetSize replayed against an unloaded SceneManager (_scene == null).
var setSizeMethod = sceneManagerType.GetMethod("IDecalEntity_SetSize", AnyInst)!;
var renderIdType = setSizeMethod.GetParameters()[0].ParameterType;
var vec3Type = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3", true)!;
object defaultRenderId = Activator.CreateInstance(renderIdType)!;
object sizeVec = Activator.CreateInstance(vec3Type, new object[] { 1f, 2f, 3f })!;

object unloadedSceneManager = RuntimeHelpers.GetUninitializedObject(sceneManagerType);
setSizeMethod.Invoke(unloadedSceneManager, new[] { defaultRenderId, sizeVec });
Check(LogSpy.Messages.Any(m => m.Contains("render command IDecalEntity_SetSize for an entity whose world was already unloaded; skipped")),
    "Expected WarnOnce log when IDecalEntity_SetSize runs on an unloaded SceneManager");
Console.WriteLine("[PASS] 2. IDecalEntity_SetSize on unloaded SceneManager skipped cleanly without NullReferenceException");

// Case B: Live SceneManager._scene where the target RenderId was already destroyed earlier in the frame (AssertionException: No attached Entity).
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var instanceBindEntityType = dcsAsm.GetType("Keen.VRage.DCS.CoreData.InstanceBind`1", true)!.MakeGenericType(entityType);
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
foreach (var t in new[] { dEntityType, instanceBindEntityType })
    runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { t });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"RenderEntityGuardTest" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object liveScene = sceneCtor.Invoke(sceneArgs);

object liveSceneManager = RuntimeHelpers.GetUninitializedObject(sceneManagerType);
sceneManagerType.GetField("_scene", AnyInst)!.SetValue(liveSceneManager, liveScene);

setSizeMethod.Invoke(liveSceneManager, new[] { defaultRenderId, sizeVec });
destroyInternal.Invoke(liveSceneManager, new[] { defaultRenderId });
Console.WriteLine("[PASS] 3. IDecalEntity_SetSize and DestroyEntityInternal on destroyed RenderId in live Scene skipped cleanly");

// Case C: Unrelated exceptions are NOT swallowed by RenderEntityFinalizer.
var finalizerMethod = keenGuardsType.GetMethod("RenderEntityFinalizer", AnyStat)!;
var unrelated = new InvalidOperationException("unrelated render fault");
object? passthrough = finalizerMethod.Invoke(null, new object?[] { unrelated, setSizeMethod });
Check(ReferenceEquals(passthrough, unrelated), "RenderEntityFinalizer must not swallow unrelated InvalidOperationException");
Console.WriteLine("[PASS] 4. Unrelated exceptions pass through RenderEntityFinalizer untouched");

Console.WriteLine("ALL RENDER ENTITY HANDLER GUARD CHECKS PASSED.");

internal static class LogSpy
{
    public static readonly List<string> Messages = new();
    public static bool SkipNativeInit() => false;
    public static bool CaptureInfo(string message) { Messages.Add("INFO: " + message); return false; }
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
