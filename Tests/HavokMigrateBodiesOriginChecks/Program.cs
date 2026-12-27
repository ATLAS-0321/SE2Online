using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: HavokMigrateBodiesOriginChecks <Game2 directory> <Y51_SE2Online.dll>");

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
_ = Assembly.Load("VRage.Render12");
_ = Assembly.Load("VRage.Voxels.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.migrate-origin.spy")!;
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

    var smcForNativeStub = physicsAsm.GetType("Keen.VRage.Physics.Havok.MotionSharing.MultiEntitySharedMotionSessionComponent", true)!;
    SpyPatch(smcForNativeStub.GetMethod("ValidateEntityWorld", AnyInst)!,
        typeof(LogSpy).GetMethod(nameof(LogSpy.SkipNativeInit), AnyStat)!);
    SpyPatch(smcForNativeStub.GetMethod("ValidateEntityAfterMigration", AnyInst)!,
        typeof(LogSpy).GetMethod(nameof(LogSpy.SkipNativeInit), AnyStat)!);
}

var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", true)!;
var heapAllocatorType = libraryAsm.GetType("Keen.VRage.Library.Memory.HeapAllocator", true)!;
singletonGeneric.MakeGenericType(heapAllocatorType).GetProperty("Instance")!.GetValue(null);

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.migrate-origin.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var largeWorldMgrType = physicsAsm.GetType("Keen.VRage.Physics.Havok.WorldManager.HavokLargeWorldManager", true)!;
var clusterInfoType = largeWorldMgrType.GetNestedType("ClusterInfo", BindingFlags.Public | BindingFlags.NonPublic)!;
var worldHelperType = physicsAsm.GetType("Keen.VRage.Physics.Havok.WorldManager.HavokWorldHelper", true)!;
var havokSessionType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HavokSessionComponent", true)!;
var multiSmcType = physicsAsm.GetType("Keen.VRage.Physics.Havok.MotionSharing.MultiEntitySharedMotionSessionComponent", true)!;
var groupInfoType = physicsAsm.GetType("Keen.VRage.Physics.Havok.MotionSharing.MultiEntitySharedMotionGroupInfo", true)!;
var smDataType = physicsAsm.GetType("Keen.VRage.Physics.Havok.MotionSharing.SharedMotionData", true)!;
var bodyProxyType = physicsAsm.GetType("Keen.VRage.Physics.Havok.BodyProxy", true)!;
var bodyMotionType = physicsAsm.GetType("Keen.VRage.Physics.Data.BodyMotion", true)!;
var clusterIndexType = physicsAsm.GetType("Keen.VRage.Physics.Havok.ClusterIndex", true)!;
var dynamicTagType = physicsAsm.GetType("Keen.VRage.Physics.Data.DynamicTag", true)!;
var rigidBodyDataType = physicsAsm.GetType("Keen.VRage.Physics.Data.RigidBodyData", true)!;
var hknpBodyIdType = physicsAsm.GetType("Keen.VRage.Physics.Havok.Core.HknpBodyId", true)!;
var hknpWorldPtrType = bodyProxyType.GetField("World", AnyInst)!.FieldType;
var bboxDType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.BoundingBoxD", true)!;
var vec3DType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3D", true)!;

var migrateMethod = largeWorldMgrType.GetMethod("MigrateBodies", AnyInst)!;
var reorderMethod = largeWorldMgrType.GetMethod("ReorderClusters", AnyInst)!;
var updateAddedMethod = largeWorldMgrType.GetMethod("UpdateAddedEntityCluster", AnyInst)!;
var updateStaticMethod = largeWorldMgrType.GetMethod("UpdateStaticEntityCluster", AnyInst)!;
var collectGroupMethod = multiSmcType.GetMethod("CollectGroupMembers", AnyInst)!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;

foreach (var m in new MethodBase[] { migrateMethod, reorderMethod, updateAddedMethod, updateStaticMethod, collectGroupMethod })
    Check(getPatchInfo.Invoke(null, new object[] { m }) != null, $"Missing Harmony patch on {m.DeclaringType?.Name}.{m.Name}");
Console.WriteLine("[PASS] 1. All KeenGuards installed and Harmony patches active on MigrateBodies/ReorderClusters/Update*Cluster/CollectGroupMembers");

// Build a DynamicMethod shim to call HavokWorldHelper.MigrateBodies spy and HavokLargeWorldManager.MigrateBodies(in origin, in dest, Span<HknpBodyId>, bool).
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var worldTransformType = coreAsm.GetType("Keen.VRage.Core.WorldTransform", true)!;

foreach (var t in new[] { dEntityType, worldTransformType, bodyProxyType, bodyMotionType, clusterIndexType, dynamicTagType, smDataType, rigidBodyDataType })
    runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { t });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"MigrateOriginTest" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneArgs);
MigrationSpy.Init(scene, dEntityType, dEntityCtxType, bodyProxyType, hknpBodyIdType);

// Intercept HavokWorldHelper.MigrateBodies with a baked static prefix on a dynamic type that verifies every body's BodyProxy.World == origin and updates it to destination.
var helperMigrate = worldHelperType.GetMethod("MigrateBodies", AnyStat)!;
var spanBodyIdType = typeof(Span<>).MakeGenericType(hknpBodyIdType);
var dynAsmName = new AssemblyName("MigrateSpyDynamicAsm");
var dynAsm = AssemblyBuilder.DefineDynamicAssembly(dynAsmName, AssemblyBuilderAccess.Run);
var dynMod = dynAsm.DefineDynamicModule("Main");
var iactBuilder = dynMod.DefineType("System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute",
    TypeAttributes.Public | TypeAttributes.Class, typeof(Attribute));
var iactCtor = iactBuilder.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(string) });
iactCtor.GetILGenerator().Emit(OpCodes.Ret);
_ = iactBuilder.CreateType();
dynAsm.SetCustomAttribute(new CustomAttributeBuilder(iactCtor, new object[] { "VRage.Physics" }));
var dynTypeBuilder = dynMod.DefineType("MigrateSpyGenerated", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
var mbSpy = dynTypeBuilder.DefineMethod("HelperMigrateSpyPrefix", MethodAttributes.Public | MethodAttributes.Static, typeof(bool),
    new[] { hknpWorldPtrType, hknpWorldPtrType, typeof(int), havokSessionType, spanBodyIdType, typeof(bool) });
var origParams = helperMigrate.GetParameters();
for (int pi = 0; pi < origParams.Length; pi++)
    mbSpy.DefineParameter(pi + 1, ParameterAttributes.None, origParams[pi].Name);
var ilSpy = mbSpy.GetILGenerator();
var spanGetLen = spanBodyIdType.GetProperty("Length")!.GetGetMethod()!;
var spanGetItem = spanBodyIdType.GetMethod("get_Item")!;
var locI = ilSpy.DeclareLocal(typeof(int));
var loopStart = ilSpy.DefineLabel();
var loopCond = ilSpy.DefineLabel();
ilSpy.Emit(OpCodes.Ldarg_0);
ilSpy.Emit(OpCodes.Conv_I);
ilSpy.Emit(OpCodes.Ldarg_1);
ilSpy.Emit(OpCodes.Conv_I);
ilSpy.Emit(OpCodes.Ldarg_2);
ilSpy.Emit(OpCodes.Ldarga_S, (byte)4);
ilSpy.Emit(OpCodes.Call, spanGetLen);
ilSpy.Emit(OpCodes.Call, typeof(MigrationSpy).GetMethod(nameof(MigrationSpy.BeginCall), AnyStat)!);
ilSpy.Emit(OpCodes.Ldc_I4_0);
ilSpy.Emit(OpCodes.Stloc, locI);
ilSpy.Emit(OpCodes.Br, loopCond);
ilSpy.MarkLabel(loopStart);
ilSpy.Emit(OpCodes.Ldarg_0);
ilSpy.Emit(OpCodes.Conv_I);
ilSpy.Emit(OpCodes.Ldarg_1);
ilSpy.Emit(OpCodes.Conv_I);
ilSpy.Emit(OpCodes.Ldarga_S, (byte)4);
ilSpy.Emit(OpCodes.Ldloc, locI);
ilSpy.Emit(OpCodes.Call, spanGetItem);
ilSpy.Emit(OpCodes.Ldobj, hknpBodyIdType);
ilSpy.Emit(OpCodes.Box, hknpBodyIdType);
ilSpy.Emit(OpCodes.Call, typeof(MigrationSpy).GetMethod(nameof(MigrationSpy.OnBodyMigrated), AnyStat)!);
ilSpy.Emit(OpCodes.Ldloc, locI);
ilSpy.Emit(OpCodes.Ldc_I4_1);
ilSpy.Emit(OpCodes.Add);
ilSpy.Emit(OpCodes.Stloc, locI);
ilSpy.MarkLabel(loopCond);
ilSpy.Emit(OpCodes.Ldloc, locI);
ilSpy.Emit(OpCodes.Ldarga_S, (byte)4);
ilSpy.Emit(OpCodes.Call, spanGetLen);
ilSpy.Emit(OpCodes.Blt, loopStart);
ilSpy.Emit(OpCodes.Ldc_I4_0);
ilSpy.Emit(OpCodes.Ret);
Type bakedSpyType = dynTypeBuilder.CreateType()!;
SpyPatch(helperMigrate, bakedSpyType.GetMethod("HelperMigrateSpyPrefix")!);

// Build DynamicMethod invoker for HavokLargeWorldManager.MigrateBodies(in origin, in dest, Span<HknpBodyId>, bool) using boxed ClusterInfo + Array of HknpBodyId.
var arrBodyIdType = hknpBodyIdType.MakeArrayType();
var opImplicitArrToSpan = spanBodyIdType.GetMethod("op_Implicit", new[] { arrBodyIdType })!;
var dmInvokeMigrate = new DynamicMethod("InvokeLwmMigrate", typeof(void),
    new[] { typeof(object), typeof(object), typeof(object), typeof(Array), typeof(bool) },
    typeof(MigrationSpy), skipVisibility: true);
var ilInv = dmInvokeMigrate.GetILGenerator();
var locOrig = ilInv.DeclareLocal(clusterInfoType);
var locDest = ilInv.DeclareLocal(clusterInfoType);
ilInv.Emit(OpCodes.Ldarg_1);
ilInv.Emit(OpCodes.Unbox_Any, clusterInfoType);
ilInv.Emit(OpCodes.Stloc, locOrig);
ilInv.Emit(OpCodes.Ldarg_2);
ilInv.Emit(OpCodes.Unbox_Any, clusterInfoType);
ilInv.Emit(OpCodes.Stloc, locDest);
ilInv.Emit(OpCodes.Ldarg_0);
ilInv.Emit(OpCodes.Castclass, largeWorldMgrType);
ilInv.Emit(OpCodes.Ldloca, locOrig);
ilInv.Emit(OpCodes.Ldloca, locDest);
ilInv.Emit(OpCodes.Ldarg_3);
ilInv.Emit(OpCodes.Castclass, arrBodyIdType);
ilInv.Emit(OpCodes.Call, opImplicitArrToSpan);
ilInv.Emit(OpCodes.Ldarg_S, (byte)4);
ilInv.Emit(OpCodes.Call, migrateMethod);
ilInv.Emit(OpCodes.Ret);
var invokeMigrate = (Action<object, object, object, Array, bool>)dmInvokeMigrate.CreateDelegate(typeof(Action<object, object, object, Array, bool>));

// Set up Session, HavokSessionComponent, HavokLargeWorldManager (via its real constructor), and MultiEntitySharedMotionSessionComponent.
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var sessionType = coreGameAsm.GetType("Keen.VRage.Core.Game.Systems.Session", true)!;
var sessionCompType = coreGameAsm.GetType("Keen.VRage.Core.Game.Components.SessionComponent", true)!;
object gameSession = RuntimeHelpers.GetUninitializedObject(sessionType);
sessionType.GetField("<Scene>k__BackingField", AnyInst)!.SetValue(gameSession, scene);

var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
object sessionCtx = addEntityTypes.Invoke(scene, new object[] { new[] { worldTransformType } })!;
object sessionEnt = RuntimeHelpers.GetUninitializedObject(entityType);
entityType.GetProperty("Data", AnyInst)!.SetValue(sessionEnt, sessionCtx);

object havokSession = RuntimeHelpers.GetUninitializedObject(havokSessionType);
componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(havokSession, sessionEnt);
sessionCompType.GetField("<Session>k__BackingField", AnyInst)!.SetValue(havokSession, gameSession);
havokSessionType.GetField("<Scene>k__BackingField", AnyInst)!.SetValue(havokSession, scene);
var lwmCtor = largeWorldMgrType.GetConstructors(AnyInst).Single();
var lwmSettings = Activator.CreateInstance(lwmCtor.GetParameters()[0].ParameterType)!;
object worldMgr = lwmCtor.Invoke(new object?[] { lwmSettings, havokSession, null });
for (Type? cur = largeWorldMgrType; cur != null; cur = cur.BaseType)
{
    cur.GetField("_scene", AnyInst)?.SetValue(worldMgr, scene);
    cur.GetField("_session", AnyInst)?.SetValue(worldMgr, havokSession);
}
for (Type? cur = havokSessionType; cur != null; cur = cur.BaseType)
{
    var wf = cur.GetField("<WorldManager>k__BackingField", AnyInst) ?? cur.GetField("_worldManager", AnyInst);
    if (wf != null && wf.FieldType.IsAssignableFrom(largeWorldMgrType)) wf.SetValue(havokSession, worldMgr);
}

object multiSmc = Activator.CreateInstance(multiSmcType, nonPublic: true)!;
componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(multiSmc, sessionEnt);
sessionCompType.GetField("<Session>k__BackingField", AnyInst)!.SetValue(multiSmc, gameSession);
multiSmcType.GetField("_havokSession", AnyInst)?.SetValue(multiSmc, havokSession);
// Bind SharedMotion on HavokSessionComponent.
foreach (var f in havokSessionType.GetFields(AnyInst))
{
    if (f.FieldType == multiSmcType) f.SetValue(havokSession, multiSmc);
}

// Populate _clusters FreeList<ClusterInfo> on HavokLargeWorldManager with C0 (0x1000), C1 (0x1500), C2 (0x2000), C3 (0x3000).
var clustersField = largeWorldMgrType.GetField("_clusters", AnyInst)!;
object freeList = clustersField.GetValue(worldMgr)!;

unsafe object MakeCluster(int expectedIdx, nint worldPtr, double centerX)
{
    object min = Activator.CreateInstance(vec3DType, new object[] { centerX - 500.0, -500.0, -500.0 })!;
    object max = Activator.CreateInstance(vec3DType, new object[] { centerX + 500.0, 500.0, 500.0 })!;
    object bounds = Activator.CreateInstance(bboxDType, new[] { min, max })!;
    object offset = Activator.CreateInstance(vec3DType, new object[] { centerX, 0.0, 0.0 })!;
    var ctor = clusterInfoType.GetConstructors(AnyInst).Single(c => c.GetParameters().Length == 5);
    int allocated = (int)freeList.GetType().GetMethod("Allocate", AnyInst, Type.EmptyTypes)!.Invoke(freeList, null)!;
    Check(allocated == expectedIdx, $"Expected cluster slot {expectedIdx}, got {allocated}");
    object ci = ctor.Invoke(new[] { bounds, Pointer.Box((void*)worldPtr, hknpWorldPtrType), allocated, allocated, offset });
    ((Array)freeList.GetType().GetField("_list", AnyInst)!.GetValue(freeList)!).SetValue(ci, allocated);
    return ci;
}

object c0 = MakeCluster(0, 0x1000, 0.0);
object c1 = MakeCluster(1, 0x1500, 5000.0);
object c2 = MakeCluster(2, 0x2000, 10000.0);
object c3 = MakeCluster(3, 0x3000, 20000.0);
_ = c1;

object GetDynSet(object ci) => clusterInfoType.GetField("DynamicEntities", AnyInst)!.GetValue(ci)!;
void DynAdd(object ci, object dEnt) => GetDynSet(ci).GetType().GetMethod("Add")!.Invoke(GetDynSet(ci), new[] { dEnt });
bool DynContains(object ci, object dEnt) => (bool)GetDynSet(ci).GetType().GetMethod("Contains")!.Invoke(GetDynSet(ci), new[] { dEnt })!;
int DynCount(object ci) => (int)GetDynSet(ci).GetType().GetProperty("Count")!.GetValue(GetDynSet(ci))!;

var setMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
var getMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
void SetData(object ctx, Type dt, object val) => setMethodDef.MakeGenericMethod(dt).Invoke(ctx, new[] { val });
object GetData(object ctx, Type dt) => getMethodDef.MakeGenericMethod(dt).Invoke(ctx, null)!;

unsafe (object dEnt, object ctx) MakeBody(nint worldPtr, int clusterIdx, bool isDynamic, int? smGroupIdx = null)
{
    var types = new List<Type> { worldTransformType, bodyProxyType, bodyMotionType, clusterIndexType };
    if (isDynamic) types.Add(dynamicTagType);
    if (smGroupIdx.HasValue) types.Add(smDataType);
    object ctx = addEntityTypes.Invoke(scene, new object[] { types.ToArray() })!;
    SetData(ctx, worldTransformType, worldTransformType.GetField("Identity", AnyStat)!.GetValue(null)!);
    object bp = Activator.CreateInstance(bodyProxyType)!;
    bodyProxyType.GetField("World", AnyInst)!.SetValue(bp, Pointer.Box((void*)worldPtr, hknpWorldPtrType));
    SetData(ctx, bodyProxyType, bp);
    SetData(ctx, bodyMotionType, Activator.CreateInstance(bodyMotionType)!);
    SetData(ctx, clusterIndexType, Activator.CreateInstance(clusterIndexType, new object[] { clusterIdx })!);
    if (smGroupIdx.HasValue)
    {
        object smd = Activator.CreateInstance(smDataType)!;
        smDataType.GetField("GroupIndex", AnyInst)!.SetValue(smd, smGroupIdx.Value);
        SetData(ctx, smDataType, smd);
    }
    object dEnt = dEntityCtxType.GetField("Entity", AnyInst)?.GetValue(ctx)
        ?? dEntityCtxType.GetProperty("Entity", AnyInst)!.GetValue(ctx)!;
    return (dEnt, ctx);
}

int GetClusterIdx(object ctx)
{
    object ci = GetData(ctx, clusterIndexType);
    return (int)(clusterIndexType.GetField("Index", AnyInst)?.GetValue(ci)
        ?? clusterIndexType.GetProperty("Index", AnyInst)!.GetValue(ci)!);
}

object ToBodyId(object dEnt)
{
    var op = hknpBodyIdType.GetMethods(AnyStat).First(m => m.Name == "op_Implicit" && m.ReturnType == hknpBodyIdType && m.GetParameters()[0].ParameterType == dEntityType);
    return op.Invoke(null, new[] { dEnt })!;
}

Array BodyIdArray(params object[] dEnts)
{
    var arr = Array.CreateInstance(hknpBodyIdType, dEnts.Length);
    for (int i = 0; i < dEnts.Length; i++) arr.SetValue(ToBodyId(dEnts[i]), i);
    return arr;
}

// Allocate a SharedMotion group 0 holding dynamic bodies A and B (plus C_other already in an unrelated world 0x9000).
var groupsField = multiSmcType.GetField("_groups", AnyInst)!;
object groupsList = groupsField.FieldType.GetConstructors().Single().Invoke(new object?[] { 16, Activator.CreateInstance(groupInfoType)!, true });
groupsField.SetValue(multiSmc, groupsList);
object group0 = Activator.CreateInstance(groupInfoType)!;
object bodiesSet = groupInfoType.GetField("Bodies", AnyInst)!.GetValue(group0)!;
var (bodyA, ctxA) = MakeBody(0x1000, 2, isDynamic: true, smGroupIdx: 0);
var (bodyB, ctxB) = MakeBody(0x1000, 3, isDynamic: true, smGroupIdx: 0);
var (bodyOut, ctxOut) = MakeBody(0x9000, 1, isDynamic: true, smGroupIdx: 0);
var setAdd = bodiesSet.GetType().GetMethod("Add", AnyInst, new[] { dEntityType })!;
setAdd.Invoke(bodiesSet, new[] { bodyA });
setAdd.Invoke(bodiesSet, new[] { bodyB });
setAdd.Invoke(bodiesSet, new[] { bodyOut });
groupInfoType.GetField("Bodies", AnyInst)!.SetValue(group0, bodiesSet);
int gIdx = (int)groupsList.GetType().GetMethod("Allocate", AnyInst, Type.EmptyTypes)!.Invoke(groupsList, null)!;
((Array)groupsList.GetType().GetField("_list", AnyInst)!.GetValue(groupsList)!).SetValue(group0, gIdx);
Check(gIdx == 0, $"Expected group index 0, got {gIdx}");

// Replicate ReorderClusters pre-migration state: A assigned to C2, B assigned to C3, both physically still in C0 (0x1000).
DynAdd(c2, bodyA);
DynAdd(c3, bodyB);

// Step 1: MigrateBodies(C0 -> C2, [A]) pulls B into C2 via SharedMotion while GroupMembersPostfix filters out bodyOut (0x9000 != 0x1000).
invokeMigrate(worldMgr, c0, c2, BodyIdArray(bodyA), true);
Check(MigrationSpy.Calls == 1, $"Expected 1 native MigrateBodies call, got {MigrationSpy.Calls}");
Check(MigrationSpy.LastCount == 2, $"Expected A and B (2 bodies) migrated together, got {MigrationSpy.LastCount}");
Check(MigrationSpy.GetWorld(ctxA) == 0x2000 && MigrationSpy.GetWorld(ctxB) == 0x2000, "A and B should both be on world 0x2000");
Check(MigrationSpy.GetWorld(ctxOut) == 0x9000, "bodyOut in world 0x9000 must not be touched");
Check(GetClusterIdx(ctxB) == 2 && DynContains(c2, bodyB), "B should now be registered in C2");
Console.WriteLine("[PASS] 2. First migration (C0 -> C2, [A]) migrated shared-motion partner B and excluded out-of-origin bodyOut");

// Step 2: MigrateBodies(C0 -> C3, [B]) runs next in ReorderClusters! Without the fix, B (already in 0x2000) caused 0xC0000005 in TryMoveBodies(0x1000 -> 0x3000).
invokeMigrate(worldMgr, c0, c3, BodyIdArray(bodyB), true);
Check(MigrationSpy.Calls == 1, "Second migration with already-migrated triggering body B must NOT invoke HavokWorldHelper.MigrateBodies");
Check(!DynContains(c3, bodyB) && DynCount(c3) == 0, "B must be removed from C3.DynamicEntities so C3 does not keep a ghost entry");
Check(DynContains(c2, bodyB) && GetClusterIdx(ctxB) == 2, "B must remain cleanly reconciled in C2");
Check(LogSpy.Messages.Any(m => m.Contains("triggering physics body migration")), "Expected origin-mismatch guard warning in log");
Console.WriteLine("[PASS] 3. Second migration (C0 -> C3, [B]) skipped already-migrated triggering body B and cleaned C3.DynamicEntities");

// Step 3: Mixed triggering batch [B_alreadyInC2, S_stillInC0] -> B is skipped, S still migrates from C0 (0x1000) to C3 (0x3000)!
var (staticS, ctxS) = MakeBody(0x1000, 3, isDynamic: false, smGroupIdx: null);
invokeMigrate(worldMgr, c0, c3, BodyIdArray(bodyB, staticS), true);
Check(MigrationSpy.Calls == 2 && MigrationSpy.LastCount == 1, "Mixed batch must still migrate valid origin body S");
Check(MigrationSpy.GetWorld(ctxS) == 0x3000, "Valid static body S must migrate to 0x3000");
Check(MigrationSpy.GetWorld(ctxB) == 0x2000 && GetClusterIdx(ctxB) == 2, "B must stay on 0x2000 / cluster 2");
Console.WriteLine("[PASS] 4. Mixed triggering batch skipped hijacked body B while still migrating valid origin body S");

// Step 4: UpdateAddedEntityClusterPrefix reconciles stale ClusterIndex (3) when bodyB's actual BodyProxy.World is C2 (0x2000).
SetData(ctxB, clusterIndexType, Activator.CreateInstance(clusterIndexType, new object[] { 3 })!);
DynAdd(c3, bodyB);
object bodyBBounds = Activator.CreateInstance(bboxDType, new[]
{
    Activator.CreateInstance(vec3DType, new object[] { 9990.0, -10.0, -10.0 })!,
    Activator.CreateInstance(vec3DType, new object[] { 10010.0, 10.0, 10.0 })!
})!;
object staleCiArg = Activator.CreateInstance(clusterIndexType, new object[] { 3 })!;
object rbDataArg = Activator.CreateInstance(rigidBodyDataType)!;
updateAddedMethod.Invoke(worldMgr, new[] { bodyB, bodyBBounds, staleCiArg, rbDataArg });
Check(GetClusterIdx(ctxB) == 2 && !DynContains(c3, bodyB) && DynContains(c2, bodyB),
    "UpdateAddedEntityClusterPrefix must reconcile stale ClusterIndex onto actual world cluster C2");
Console.WriteLine("[PASS] 5. UpdateAddedEntityClusterPrefix reconciled stale ClusterIndex before containment check");

Console.WriteLine("ALL HAVOK MIGRATE BODIES ORIGIN CHECKS PASSED.");

public static class MigrationSpy
{
    private const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private static object _scene = null!;
    private static Type _dEntityType = null!;
    private static Type _dEntityCtxType = null!;
    private static Type _bodyProxyType = null!;
    private static Type _hknpBodyIdType = null!;
    private static FieldInfo _worldField = null!;
    private static MethodInfo _getProxy = null!;
    private static MethodInfo _setProxy = null!;
    private static MethodInfo _toDEntity = null!;

    public static int Calls;
    public static int LastCount;

    public static void Init(object scene, Type dEntityType, Type dEntityCtxType, Type bodyProxyType, Type hknpBodyIdType)
    {
        _scene = scene;
        _dEntityType = dEntityType;
        _dEntityCtxType = dEntityCtxType;
        _bodyProxyType = bodyProxyType;
        _hknpBodyIdType = hknpBodyIdType;
        _worldField = bodyProxyType.GetField("World", AnyInst)!;
        _getProxy = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
            .MakeGenericMethod(bodyProxyType);
        _setProxy = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
            .MakeGenericMethod(bodyProxyType);
        _toDEntity = hknpBodyIdType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .First(m => m.Name == "op_Implicit" && m.ReturnType == dEntityType);
    }

    public static unsafe nint GetWorld(object ctx)
    {
        object bp = _getProxy.Invoke(ctx, null)!;
        return (nint)Pointer.Unbox(_worldField.GetValue(bp)!);
    }

    public static void BeginCall(nint origin, nint destination, int destIdx, int count)
    {
        if (origin == 0 || destination == 0 || origin == destination)
            throw new InvalidOperationException($"Invalid migration worlds: origin=0x{origin:X}, dest=0x{destination:X}");
        Calls++;
        LastCount = count;
    }

    public static unsafe void OnBodyMigrated(nint origin, nint destination, object boxedBodyId)
    {
        object dEnt = _toDEntity.Invoke(null, new[] { boxedBodyId })!;
        object ctx = Activator.CreateInstance(_dEntityCtxType, new[] { _scene, dEnt })!;
        object bp = _getProxy.Invoke(ctx, null)!;
        nint actualWorld = (nint)Pointer.Unbox(_worldField.GetValue(bp)!);
        if (actualWorld != origin)
            throw new AccessViolationException($"HkSession.TryMoveBodies crash reproduced: body {dEnt} is in world 0x{actualWorld:X}, not origin 0x{origin:X}");
        _worldField.SetValue(bp, Pointer.Box((void*)destination, _worldField.FieldType));
        _setProxy.Invoke(ctx, new[] { bp });
    }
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
