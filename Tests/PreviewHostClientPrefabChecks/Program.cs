using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: PreviewHostClientPrefabChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var dcsAsm = Assembly.Load("VRage.DCS");
var mpAsm = Assembly.Load("VRage.Multiplayer");
var clientAsm = Assembly.Load("Game2.Client");
var physicsAsm = Assembly.Load("VRage.Physics");
_ = Assembly.Load("VRage.Platform.Windows");
_ = Assembly.Load("VRage.Render12");
_ = Assembly.Load("VRage.Voxels.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.preview-prefab.spy")!;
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

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.preview-prefab.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var strategyType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ReplicationStrategy", true)!;
var compositeType = dcsAsm.GetType("Keen.VRage.DCS.Definitions.EntityCompositeDefinition", true)!;
var prefabDefType = coreGameAsm.GetType("Keen.VRage.Core.Game.Definitions.PrefabDefinition", true)!;
var previewHostType = clientAsm.GetType("Keen.Game2.Client.GameSystems.Render.PreviewHostComponent", true)!;

var allPreviewMethods = new[] { previewHostType }.Concat(previewHostType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
    .SelectMany(t => t.GetMethods(AnyInst | AnyStat | BindingFlags.DeclaredOnly))
    .ToArray();
var getClientPrefabMethod = strategyType.GetMethod("GetClientPrefab", AnyInst, new[] { compositeType })!;
var allocPreviewMethod = allPreviewMethods.Single(m => m.Name.Contains("<CollectBlockRenderState>g__AllocatePreview|", StringComparison.Ordinal));
var collectSubpartsMethod = allPreviewMethods.Single(m => m.Name.Contains("<CollectBlockRenderState>g__CollectSubparts|", StringComparison.Ordinal));
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;

Check(getPatchInfo.Invoke(null, new object[] { getClientPrefabMethod }) != null, "Missing patch on ReplicationStrategy.GetClientPrefab");
Check(getPatchInfo.Invoke(null, new object[] { allocPreviewMethod }) != null, "Missing transpiler on PreviewHostComponent.AllocatePreview");
Check(getPatchInfo.Invoke(null, new object[] { collectSubpartsMethod }) != null, "Missing prefix on PreviewHostComponent.CollectSubparts");
Console.WriteLine("[PASS] 1. All KeenGuards installed and Harmony patches active on GetClientPrefab, AllocatePreview, and CollectSubparts");

// Build a ReplicationStrategy with controlled _serverToClientParings and _clientToServerParings.
object strategy = RuntimeHelpers.GetUninitializedObject(strategyType);
var s2cField = strategyType.GetField("_serverToClientParings", AnyInst)!;
var c2sField = strategyType.GetField("_clientToServerParings", AnyInst)!;
var s2cDict = (IDictionary)Activator.CreateInstance(s2cField.FieldType)!;
var c2sDict = (IDictionary)Activator.CreateInstance(c2sField.FieldType)!;
s2cField.SetValue(strategy, s2cDict);
c2sField.SetValue(strategy, c2sDict);

object serverComp = RuntimeHelpers.GetUninitializedObject(compositeType);
object clientComp = RuntimeHelpers.GetUninitializedObject(compositeType);
object unmappedComp = RuntimeHelpers.GetUninitializedObject(compositeType);
object clientPrefab = RuntimeHelpers.GetUninitializedObject(prefabDefType);

s2cDict[serverComp] = clientPrefab;
c2sDict[clientComp] = serverComp;

// Case A: direct server->client pairing works normally.
object? resDirect = getClientPrefabMethod.Invoke(strategy, new[] { serverComp });
Check(ReferenceEquals(resDirect, clientPrefab), "Direct server composite must resolve to its client prefab");
Console.WriteLine("[PASS] 2. Direct server-to-client prefab pairing resolves normally");

// Case B: already-client composite resolves via _clientToServerParings -> _serverToClientParings without failing!
object? resFromClient = getClientPrefabMethod.Invoke(strategy, new[] { clientComp });
Check(ReferenceEquals(resFromClient, clientPrefab), "Already-client composite must resolve via reverse pairing to its client prefab");
Console.WriteLine("[PASS] 3. Already-client composite resolves cleanly via _clientToServerParings");

// Case C: completely unmapped composite returns null without Assert.NotNull error, and CollectSubparts(null, ...) skips safely!
object? resUnmapped = getClientPrefabMethod.Invoke(strategy, new[] { unmappedComp });
Check(resUnmapped == null, "Unmapped composite without DefaultPrefabs entry must return null cleanly");

object eobTypeObj = RuntimeHelpers.GetUninitializedObject(dcsAsm.GetType("Keen.VRage.DCS.ObjectBuilders.EntityObjectBuilder", true)!);
object previewHost = RuntimeHelpers.GetUninitializedObject(previewHostType);
object? subpartsTarget = collectSubpartsMethod.IsStatic ? null : RuntimeHelpers.GetUninitializedObject(collectSubpartsMethod.DeclaringType!);
var subpartsParams = collectSubpartsMethod.GetParameters();
object?[] subpartsArgs = subpartsParams.Select(p =>
    p.Name == "parentProjection" ? null :
    p.Name == "parentRender" ? eobTypeObj :
    p.ParameterType.IsByRef ? Activator.CreateInstance(p.ParameterType.GetElementType()!) :
    p.ParameterType == previewHostType ? previewHost :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
collectSubpartsMethod.Invoke(subpartsTarget, subpartsArgs);
Console.WriteLine("[PASS] 4. Unmapped composite returns null without assertion failure and CollectSubparts(null, ...) returns cleanly without NRE");

Console.WriteLine("ALL PREVIEW HOST CLIENT PREFAB CHECKS PASSED.");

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
