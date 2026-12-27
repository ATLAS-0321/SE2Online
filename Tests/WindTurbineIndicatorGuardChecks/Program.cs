using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: WindTurbineIndicatorGuardChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var simAsm = Assembly.Load("Game2.Simulation");
var clientAsm = Assembly.Load("Game2.Client");
var physicsAsm = Assembly.Load("VRage.Physics");
_ = Assembly.Load("VRage.Platform.Windows");
_ = Assembly.Load("VRage.Render12");
_ = Assembly.Load("VRage.Voxels.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.wind-turbine.spy")!;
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

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.wind-turbine.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var indicatorType = clientAsm.GetType("Keen.Game2.Client.WorldObjects.CubeBlocks.Production.WindTurbineIndicatorComponent", true)!;
var indicatorStateDataType = indicatorType.GetNestedType("IndicatorStateData", BindingFlags.Public | BindingFlags.NonPublic)!;
var turbineType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.WindTurbineComponent", true)!;
var placementDataType = turbineType.GetNestedType("WindTurbinePlacementData", BindingFlags.Public | BindingFlags.NonPublic)!;
var dynamicDataType = turbineType.GetNestedType("WindTurbineDynamicData", BindingFlags.Public | BindingFlags.NonPublic)!;
var funcBlockType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.FunctionalBlockComponent", true)!;

var updateStateMethod = indicatorType.GetMethod("UpdateState", AnyInst, Type.EmptyTypes)!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
Check(getPatchInfo.Invoke(null, new object[] { updateStateMethod }) != null, "Missing prefix on WindTurbineIndicatorComponent.UpdateState()");
Console.WriteLine("[PASS] 1. All KeenGuards installed and Harmony prefix active on WindTurbineIndicatorComponent.UpdateState()");

var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var worldTransformType = coreAsm.GetType("Keen.VRage.Core.WorldTransform", true)!;
var functionalDataType = funcBlockType.GetNestedType("FunctionalData", BindingFlags.Public | BindingFlags.NonPublic);
var workingDataType = funcBlockType.GetNestedType("WorkingData", BindingFlags.Public | BindingFlags.NonPublic);

var typesToReg = new List<Type> { dEntityType, worldTransformType, placementDataType, dynamicDataType, indicatorStateDataType };
if (functionalDataType != null) typesToReg.Add(functionalDataType);
if (workingDataType != null) typesToReg.Add(workingDataType);
foreach (var t in typesToReg)
    runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { t });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"WindTurbineIndicatorTest" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneArgs);
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var hasMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Has" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
var setMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
var getMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);

// Create entity WITH WindTurbinePlacementData and WITHOUT WindTurbineDynamicData (exact crash state of report 20338df1!).
var entDataTypes = new List<Type> { worldTransformType, placementDataType, indicatorStateDataType };
if (functionalDataType != null) entDataTypes.Add(functionalDataType);
if (workingDataType != null) entDataTypes.Add(workingDataType);
object ctx = addEntityTypes.Invoke(scene, new object[] { entDataTypes.ToArray() })!;
object ent = RuntimeHelpers.GetUninitializedObject(entityType);
entityType.GetProperty("Data", AnyInst)!.SetValue(ent, ctx);

object funcBlock = RuntimeHelpers.GetUninitializedObject(funcBlockType);
componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(funcBlock, ent);
// Stub FunctionalBlockComponent.get_Functional / get_Working to return true so CalculateState exercises placementData check too!
var getFuncProp = funcBlockType.GetProperty("Functional", AnyInst)?.GetGetMethod(true);
var getWorkProp = funcBlockType.GetProperty("Working", AnyInst)?.GetGetMethod(true);
if (getFuncProp != null) SpyPatch(getFuncProp, typeof(BlockStateStub).GetMethod(nameof(BlockStateStub.ReturnTrue), AnyStat)!);
if (getWorkProp != null) SpyPatch(getWorkProp, typeof(BlockStateStub).GetMethod(nameof(BlockStateStub.ReturnTrue), AnyStat)!);

object indicator = RuntimeHelpers.GetUninitializedObject(indicatorType);
componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(indicator, ent);
indicatorType.GetField("_block", AnyInst)!.SetValue(indicator, funcBlock);

// Pre-seed IndicatorStateData to a non-zero state (e.g. 2) so we can verify UpdateState() writes NotFunctional (0)!
object seededState = Activator.CreateInstance(indicatorStateDataType)!;
var stateField = indicatorStateDataType.GetField("State", AnyInst)!;
stateField.SetValue(seededState, Enum.ToObject(stateField.FieldType, 2));
setMethodDef.MakeGenericMethod(indicatorStateDataType).Invoke(ctx, new[] { seededState });

Check((bool)hasMethodDef.MakeGenericMethod(placementDataType).Invoke(ctx, null)!, "Expected WindTurbinePlacementData present");
Check(!(bool)hasMethodDef.MakeGenericMethod(dynamicDataType).Invoke(ctx, null)!, "Expected WindTurbineDynamicData absent");

// Case A: Exact crash reproduction -> UpdateState() does NOT throw "Data not found" and transitions state cleanly to NotFunctional (0)!
updateStateMethod.Invoke(indicator, null);
object updatedState = getMethodDef.MakeGenericMethod(indicatorStateDataType).Invoke(ctx, null)!;
Check(Convert.ToInt32(stateField.GetValue(updatedState)) == 0, $"Expected IndicatorStateData.State == NotFunctional (0), got {stateField.GetValue(updatedState)}");
Check(LogSpy.Messages.Any(m => m.Contains("WindTurbineIndicatorComponent.UpdateState ran before WindTurbineDynamicData arrived")),
    "Expected wind turbine indicator guard warning log");
Console.WriteLine("[PASS] 2. UpdateState() with PlacementData and missing DynamicData transitioned cleanly to NotFunctional without throwing");

// Case B: Dead entity returns cleanly without throwing.
var removeEntity = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;
object dEnt = dEntityCtxType.GetField("Entity", AnyInst)?.GetValue(ctx) ?? dEntityCtxType.GetProperty("Entity", AnyInst)!.GetValue(ctx)!;
removeEntity.Invoke(scene, new[] { dEnt });
updateStateMethod.Invoke(indicator, null);
Console.WriteLine("[PASS] 3. UpdateState() on destroyed entity skipped cleanly without throwing");

Console.WriteLine("ALL WIND TURBINE INDICATOR GUARD CHECKS PASSED.");

public static class BlockStateStub
{
    public static bool ReturnTrue(ref bool __result) { __result = true; return false; }
}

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
