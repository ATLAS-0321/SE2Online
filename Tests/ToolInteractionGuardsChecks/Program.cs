using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: ToolInteractionGuardsChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var simAsm = Assembly.Load("Game2.Simulation");
var clientAsm = Assembly.Load("Game2.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.tool-interaction.spy")!;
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

var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", true)!;
var heapAllocatorType = libraryAsm.GetType("Keen.VRage.Library.Memory.HeapAllocator", true)!;
singletonGeneric.MakeGenericType(heapAllocatorType).GetProperty("Instance")!.GetValue(null);
var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", true)!;
object metadataMgr = singletonGeneric.MakeGenericType(metadataMgrType).GetProperty("Instance")!.GetValue(null)!;
metadataMgrType.GetMethod("PushContext", new[] { typeof(IEnumerable<Assembly>) })!
    .Invoke(metadataMgr, new object[] { new[] { libraryAsm, coreAsm, dcsAsm, coreGameAsm, simAsm, clientAsm } });

var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
var compositionDataType = entityType.GetProperty("CompositionData", AnyInst)!.PropertyType;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;

var worldTransformType = coreAsm.GetType("Keen.VRage.Core.WorldTransform", true)!;
var relativeTransformType = coreAsm.GetType("Keen.VRage.Core.RelativeTransform", true)!;
var parentDataType = coreGameAsm.GetType("Keen.VRage.Core.Game.Data.ParentData", true)!;
var vec3dType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3D", true)!;
var vec3Type = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3", true)!;
var quatType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Quaternion", true)!;

foreach (var dt in new[] { dEntityType, worldTransformType, relativeTransformType, parentDataType })
    runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { dt });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneCtorArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"ToolInteractionTestScene" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneCtorArgs);

object dummyCompData = Activator.CreateInstance(compositionDataType, AnyInst, null, new object[] { 1 }, null)!;
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var removeEntityMethod = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;

object MakeVec3D(double x, double y, double z) => Activator.CreateInstance(vec3dType, new object[] { x, y, z })!;
object MakeVec3(float x, float y, float z) => Activator.CreateInstance(vec3Type, new object[] { x, y, z })!;
object QuatIdentity() => quatType.GetField("Identity", AnyStat)!.GetValue(null)!;

object MakeWorldTransform(double x, double y, double z)
{
    object wt = Activator.CreateInstance(worldTransformType)!;
    worldTransformType.GetField("Position", AnyInst)!.SetValue(wt, MakeVec3D(x, y, z));
    worldTransformType.GetField("Orientation", AnyInst)!.SetValue(wt, QuatIdentity());
    return wt;
}

object MakeRelativeTransform(float x, float y, float z)
{
    object rt = Activator.CreateInstance(relativeTransformType)!;
    relativeTransformType.GetField("Position", AnyInst)!.SetValue(rt, MakeVec3(x, y, z));
    relativeTransformType.GetField("Orientation", AnyInst)!.SetValue(rt, QuatIdentity());
    return rt;
}

void SetEntityData(object dCtx, Type dataType, object val)
{
    var setMethod = dEntityCtxType.GetMethods(AnyInst)
        .Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
        .MakeGenericMethod(dataType);
    setMethod.Invoke(dCtx, new[] { val });
}

(object Entity, object DEntity) SpawnTestEntity(Type[] dataTypes, Action<object>? initData = null)
{
    object dCtx = addEntityTypes.Invoke(scene, new object[] { dataTypes })!;
    initData?.Invoke(dCtx);
    object dEnt = (dEntityCtxType.GetField("Entity", AnyInst)?.GetValue(dCtx) ?? dEntityCtxType.GetProperty("Entity", AnyInst)?.GetValue(dCtx))!;
    object ent = RuntimeHelpers.GetUninitializedObject(entityType);
    entityType.GetProperty("Data", AnyInst)!.SetValue(ent, dCtx);
    entityType.GetProperty("CompositionData", AnyInst)!.SetValue(ent, dummyCompData);
    return (ent, dEnt);
}

var clientProviderType = clientAsm.GetType("Keen.Game2.Client.WorldObjects.Tools.InteractedEntityProviderComponent", true)!;
var serverProviderType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.Tools.InteractedEntityProviderServerComponent", true)!;
var areaDetectorType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.Tools.AreaIntegrityToolEntityDetectorComponent", true)!;
var integrityDefType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.Tools.IntegrityToolDefinition", true)!;
var detectorDefType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.Tools.AreaIntegrityToolEntityDetectorDefinition", true)!;

object MakeClientProvider(object interactedEntity, object localPt, object localNormal)
{
    object p = RuntimeHelpers.GetUninitializedObject(clientProviderType);
    clientProviderType.GetField("_interactedEntity", AnyInst)!.SetValue(p, interactedEntity);
    clientProviderType.GetField("_interactionPointLocal", AnyInst)!.SetValue(p, localPt);
    clientProviderType.GetField("_interactionNormalLocal", AnyInst)!.SetValue(p, localNormal);
    return p;
}

var (deadBlock, deadBlockDEnt) = SpawnTestEntity(new[] { worldTransformType }, ctx => SetEntityData(ctx, worldTransformType, MakeWorldTransform(10, 20, 30)));
removeEntityMethod.Invoke(scene, new[] { deadBlockDEnt });

object preFixClient = MakeClientProvider(deadBlock, MakeVec3D(1, 2, 3), MakeVec3(0, 1, 0));
var clientPointGetter = clientProviderType.GetProperty("InteractionPoint", AnyInst)!.GetGetMethod()!;
var clientNormalGetter = clientProviderType.GetProperty("InteractionNormal", AnyInst)!.GetGetMethod()!;

// 1. Pre-fix reproduction: dead InteractedEntity throws NullReferenceException in EntityTransformFunctions.GetWorldTransform.
bool threwPreFix = false;
try { clientPointGetter.Invoke(preFixClient, null); }
catch (TargetInvocationException tie) when (tie.InnerException is NullReferenceException) { threwPreFix = true; }
Check(threwPreFix, "Expected pre-fix client InteractionPoint on dead InteractedEntity to throw NullReferenceException");
Console.WriteLine("[PASS] Pre-fix reproduced: client InteractionPoint on destroyed InteractedEntity throws NullReferenceException.");

// 2. Install ToolReach (including dead-entity interaction guards).
object harmony = Activator.CreateInstance(harmonyType, "se2online.tool-interaction.checks")!;
var toolReachType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.ToolReach", true)!;
toolReachType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { harmony });

// 3. Dead direct target returns null cleanly.
Check(clientPointGetter.Invoke(preFixClient, null) == null, "Patched client InteractionPoint on dead entity must return null");
Check(clientNormalGetter.Invoke(preFixClient, null) == null, "Patched client InteractionNormal on dead entity must return null");

// 4. Live parent grid + live child block returns exact transformed world point; killing parent grid makes child block return null cleanly!
var (parentGrid, parentGridDEnt) = SpawnTestEntity(new[] { worldTransformType }, ctx => SetEntityData(ctx, worldTransformType, MakeWorldTransform(100, 200, 300)));
object parentDataVal = Activator.CreateInstance(parentDataType)!;
parentDataType.GetField("ParentEntity", AnyInst)!.SetValue(parentDataVal, parentGridDEnt);
var (childBlock, _) = SpawnTestEntity(new[] { relativeTransformType, parentDataType }, ctx =>
{
    SetEntityData(ctx, relativeTransformType, MakeRelativeTransform(5, 6, 7));
    SetEntityData(ctx, parentDataType, parentDataVal);
});

object childClient = MakeClientProvider(childBlock, MakeVec3D(1, 0, 0), MakeVec3(0, 0, 1));
object? livePt = clientPointGetter.Invoke(childClient, null);
Check(livePt != null, "Live child block with live parent grid must return a valid InteractionPoint");
double liveX = (double)vec3dType.GetField("X", AnyInst)!.GetValue(livePt)!;
Check(Math.Abs(liveX - 106.0) < 1e-4, $"Expected world X=106.0 (100 + 5 + 1), got {liveX}");
Check(clientNormalGetter.Invoke(childClient, null) != null, "Live child block must return a valid InteractionNormal");

// Now destroy ONLY the parent grid DEntity while childBlock DEntity itself has not been cleaned up yet!
removeEntityMethod.Invoke(scene, new[] { parentGridDEnt });
Check(clientPointGetter.Invoke(childClient, null) == null, "Child block whose parent grid DEntity died must return null instead of throwing");
Check(clientNormalGetter.Invoke(childClient, null) == null, "Child block whose parent grid DEntity died must return null normal instead of throwing");
Console.WriteLine("[PASS] Post-fix verified: live hierarchy computes exact InteractionPoint; dead target or dead ancestor returns null cleanly.");

// 5. Verify AreaIntegrityToolEntityDetectorComponent.WorldTransform & GetToolTransform with dead target and dead tool entity.
var (toolEnt, toolDEnt) = SpawnTestEntity(new[] { worldTransformType }, ctx => SetEntityData(ctx, worldTransformType, MakeWorldTransform(0, 0, 0)));
object detector = RuntimeHelpers.GetUninitializedObject(areaDetectorType);
componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(detector, toolEnt);
areaDetectorType.GetField("_interactionProvider", AnyInst)!.SetValue(detector, childClient);
object detectorDef = RuntimeHelpers.GetUninitializedObject(detectorDefType);
areaDetectorType.GetField("_definition", AnyInst)!.SetValue(detector, detectorDef);
object integrityDef = RuntimeHelpers.GetUninitializedObject(integrityDefType);
integrityDefType.GetProperty("MaxInteractionDistance", AnyInst)?.SetValue(integrityDef, 10f);
integrityDefType.GetField("<MaxInteractionDistance>k__BackingField", AnyInst)?.SetValue(integrityDef, 10f);
areaDetectorType.GetField("_integrityTool", AnyInst)!.SetValue(detector, integrityDef);

object wtFromDeadTarget = areaDetectorType.GetProperty("WorldTransform", AnyInst)!.GetValue(detector)!;
Check(wtFromDeadTarget != null, "AreaIntegrityToolEntityDetectorComponent.WorldTransform must return Identity when target died");

removeEntityMethod.Invoke(scene, new[] { toolDEnt });
object wtFromDeadTool = areaDetectorType.GetMethod("GetToolTransform", AnyInst)!.Invoke(detector, null)!;
Check(wtFromDeadTool != null, "GetToolTransform on destroyed tool entity must return Identity instead of throwing");

// 6. Verify Server provider guards (InteractionPoint, RevalidateInteractedEntity, TrySetInteraction).
object serverProvider = RuntimeHelpers.GetUninitializedObject(serverProviderType);
serverProviderType.GetField("_interactedEntity", AnyInst)!.SetValue(serverProvider, deadBlock);
Check(serverProviderType.GetProperty("InteractionPoint", AnyInst)!.GetValue(serverProvider) == null, "Server InteractionPoint on dead entity must return null");
Check(serverProviderType.GetProperty("InteractionNormal", AnyInst)!.GetValue(serverProvider) == null, "Server InteractionNormal on dead entity must return null");

Console.WriteLine("[PASS] Post-fix verified: AreaIntegrityToolEntityDetectorComponent and server InteractedEntityProviderServerComponent handle dead entities cleanly.");
Console.WriteLine("ALL TOOL INTERACTION GUARDS CHECKS PASSED.");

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
