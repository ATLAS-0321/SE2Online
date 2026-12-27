using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: ArmorSubColliderGuardChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var gameAsm = Assembly.Load("VRage.Game");
var simAsm = Assembly.Load("Game2.Simulation");
var physicsAsm = Assembly.Load("VRage.Physics");
_ = Assembly.Load("VRage.Platform.Windows");
_ = Assembly.Load("VRage.Render12");
_ = Assembly.Load("VRage.Voxels.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.armor-subcollider.spy")!;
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
    .Invoke(metadataMgr, new object[] { new[] { dcsAsm, simAsm } });

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.armor-subcollider.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var gridPhysType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss.GridPhysicsComponent", true)!;
var cubeBlockType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent", true)!;
var sectorCollidersType = gameAsm.GetType("Keen.VRage.Game.Armor.Data.SectorColliders", true)!;
var subColliderKeyType = physicsAsm.GetType("Keen.VRage.Physics.Colliders.SubColliderKey", true)!;
var tryGetArmorMethod = gridPhysType.GetMethod("TryGetArmorBlockFromSubCollider", AnyInst)!;
var tryGetArmorDataMethod = gridPhysType.GetMethod("TryGetArmorColliderIndexAndArmorData", AnyInst)!;
var armorColliderDataType = tryGetArmorDataMethod.GetParameters()[1].ParameterType.GetElementType()!;

var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
Check(getPatchInfo.Invoke(null, new object[] { tryGetArmorMethod }) != null, "Missing prefix on TryGetArmorBlockFromSubCollider");
Console.WriteLine("[PASS] 1. All KeenGuards installed and Harmony prefix active on GridPhysicsComponent.TryGetArmorBlockFromSubCollider");

// Stub TryGetArmorColliderIndexAndArmorData(SubColliderKey, out ArmorColliderData, out uint) so TryGetArmorBlockFromSubCollider runs end-to-end.
var dynAsm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ArmorStubAsm"), AssemblyBuilderAccess.Run);
var dynMod = dynAsm.DefineDynamicModule("Main");
var iact = dynMod.DefineType("System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute",
    TypeAttributes.Public | TypeAttributes.Class, typeof(Attribute));
var iactCtor = iact.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(string) });
iactCtor.GetILGenerator().Emit(OpCodes.Ret);
_ = iact.CreateType();
dynAsm.SetCustomAttribute(new CustomAttributeBuilder(iactCtor, new object[] { "Game2.Simulation" }));
var tb = dynMod.DefineType("ArmorDataStubGen", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
var mb = tb.DefineMethod("StubPrefix", MethodAttributes.Public | MethodAttributes.Static, typeof(bool),
    new[] { armorColliderDataType.MakeByRefType(), typeof(uint).MakeByRefType(), typeof(bool).MakeByRefType() });
mb.DefineParameter(1, ParameterAttributes.None, "armorData");
mb.DefineParameter(2, ParameterAttributes.None, "key");
mb.DefineParameter(3, ParameterAttributes.None, "__result");
var il = mb.GetILGenerator();
il.Emit(OpCodes.Ldarg_0);
il.Emit(OpCodes.Call, typeof(ArmorStubState).GetMethod(nameof(ArmorStubState.GetBoxedArmorData), AnyStat)!);
il.Emit(OpCodes.Unbox_Any, armorColliderDataType);
il.Emit(OpCodes.Stobj, armorColliderDataType);
il.Emit(OpCodes.Ldarg_1);
il.Emit(OpCodes.Ldc_I4_0);
il.Emit(OpCodes.Stind_I4);
il.Emit(OpCodes.Ldarg_2);
il.Emit(OpCodes.Ldc_I4_1);
il.Emit(OpCodes.Stind_I1);
il.Emit(OpCodes.Ldc_I4_0);
il.Emit(OpCodes.Ret);
SpyPatch(tryGetArmorDataMethod, tb.CreateType()!.GetMethod("StubPrefix")!);

// Build a real Scene with a Grid Entity, a destroyed armor block DEntity, and two live CubeBlockComponent entities.
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
var compositionDataType = entityType.GetProperty("CompositionData", AnyInst)!.PropertyType;
var instanceBindEntityType = dcsAsm.GetType("Keen.VRage.DCS.CoreData.InstanceBind`1", true)!.MakeGenericType(entityType);
var defaultTagGeneric = dcsAsm.GetType("Keen.VRage.DCS.Components.DefaultTag`1", true)!;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var worldTransformType = coreAsm.GetType("Keen.VRage.Core.WorldTransform", true)!;
var stringIdType = libraryAsm.GetType("Keen.VRage.Library.Utils.StringId", true)!;
var bboxIType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.BoundingBoxI", true)!;
var vec3IType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3I", true)!;
var vec3DType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3D", true)!;

foreach (var t in new[] { dEntityType, worldTransformType, instanceBindEntityType })
    runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { t });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"ArmorSubColliderTest" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneArgs);
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var removeEntity = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;
var setMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
void SetData(object ctx, Type dt, object val) => setMethodDef.MakeGenericMethod(dt).Invoke(ctx, new[] { val });

object gridCtx = addEntityTypes.Invoke(scene, new object[] { new[] { worldTransformType, instanceBindEntityType } })!;
SetData(gridCtx, worldTransformType, worldTransformType.GetField("Identity", AnyStat)!.GetValue(null)!);
object gridEnt = RuntimeHelpers.GetUninitializedObject(entityType);
entityType.GetProperty("Data", AnyInst)!.SetValue(gridEnt, gridCtx);
SetData(gridCtx, instanceBindEntityType, Activator.CreateInstance(instanceBindEntityType, new[] { gridEnt })!);
object gridPhys = RuntimeHelpers.GetUninitializedObject(gridPhysType);
componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(gridPhys, gridEnt);

var cbDefaultTag = defaultTagGeneric.MakeGenericType(cubeBlockType)
    .GetMethod("Get", AnyStat)!.Invoke(null, new[] { Activator.CreateInstance(stringIdType)! })!;
int cbTagId = (int)stringIdType.GetField("ID", AnyInst)!.GetValue(cbDefaultTag)!;
var immCreate = typeof(ImmutableArray).GetMethods(BindingFlags.Public | BindingFlags.Static)
    .Single(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsArray)
    .MakeGenericMethod(componentType);

(object dEnt, object blockComp) MakeArmorBlock(int minX, int maxX)
{
    object ctx = addEntityTypes.Invoke(scene, new object[] { new[] { worldTransformType, instanceBindEntityType } })!;
    SetData(ctx, worldTransformType, worldTransformType.GetField("Identity", AnyStat)!.GetValue(null)!);
    object ent = RuntimeHelpers.GetUninitializedObject(entityType);
    entityType.GetProperty("Data", AnyInst)!.SetValue(ent, ctx);

    object cb = RuntimeHelpers.GetUninitializedObject(cubeBlockType);
    componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(cb, ent);
    object minV = Activator.CreateInstance(vec3IType, new object[] { minX, 0, 0 })!;
    object maxV = Activator.CreateInstance(vec3IType, new object[] { maxX, 0, 0 })!;
    object aabb = Activator.CreateInstance(bboxIType, new[] { minV, maxV })!;
    var aabbField = cubeBlockType.GetField("<AABB>k__BackingField", AnyInst)
        ?? cubeBlockType.GetFields(AnyInst).First(f => f.FieldType == bboxIType);
    aabbField.SetValue(cb, aabb);

    var arr = Array.CreateInstance(componentType, 1);
    arr.SetValue(cb, 0);
    entityType.GetField("Components", AnyInst)!.SetValue(ent, immCreate.Invoke(null, new object[] { arr })!);
    var compData = Activator.CreateInstance(compositionDataType, AnyInst, null, new object[] { 1 }, null)!;
    ((Dictionary<int, int>)compData)[cbTagId] = 0;
    entityType.GetProperty("CompositionData", AnyInst)!.SetValue(ent, compData);
    SetData(ctx, instanceBindEntityType, Activator.CreateInstance(instanceBindEntityType, new[] { ent })!);

    object dEnt = dEntityCtxType.GetField("Entity", AnyInst)?.GetValue(ctx)
        ?? dEntityCtxType.GetProperty("Entity", AnyInst)!.GetValue(ctx)!;
    return (dEnt, cb);
}

var (deadDEnt, _) = MakeArmorBlock(0, 0);
var (liveADEnt, _) = MakeArmorBlock(0, 0);
var (liveBDEnt, liveBBlock) = MakeArmorBlock(10, 10);
removeEntity.Invoke(scene, new[] { deadDEnt });

var setDEntityType = libraryAsm.GetType("Keen.VRage.Library.Memory.Set`1", true)!.MakeGenericType(dEntityType);
var setAdd = setDEntityType.GetMethod("Add", AnyInst, new[] { dEntityType })!;
var blockIdsField = sectorCollidersType.GetField("BlockIds", AnyInst)!;
var mapField = sectorCollidersType.GetField("ColliderIndexToBlockIds", AnyInst)!;

object BuildArmorDataWithBlocks(params object[] dEntities)
{
    object colliderSet = Activator.CreateInstance(setDEntityType)!;
    foreach (var de in dEntities) setAdd.Invoke(colliderSet, new[] { de });
    object sc = Activator.CreateInstance(sectorCollidersType)!;
    object blockIdsBuf = Activator.CreateInstance(blockIdsField.FieldType)!;
    blockIdsField.FieldType.GetMethod("Add", AnyInst, new[] { setDEntityType })!.Invoke(blockIdsBuf, new[] { colliderSet });
    blockIdsField.SetValue(sc, blockIdsBuf);

    object map = Activator.CreateInstance(mapField.FieldType)!;
    var mapSetter = mapField.FieldType.GetMethod("set_Item", AnyInst, new[] { typeof(ushort), typeof(int) })
        ?? mapField.FieldType.GetMethod("Add", AnyInst, new[] { typeof(ushort), typeof(int) })!;
    mapSetter.Invoke(map, new object[] { (ushort)0, 0 });
    mapField.SetValue(sc, map);

    object ad = Activator.CreateInstance(armorColliderDataType)!;
    armorColliderDataType.GetField("SectorColliders", AnyInst)!.SetValue(ad, sc);
    return ad;
}

double cellSize = (float)simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeGrids.CubeGridCoords", true)!
    .GetField("CELL_SIZE", AnyStat)!.GetValue(null)!;
object hitWorldPos = Activator.CreateInstance(vec3DType, new object[] { 10.0 * cellSize, 0.0, 0.0 })!;
object defaultKey = Activator.CreateInstance(subColliderKeyType)!;

// Case A: merged subcollider { deadDEnt, liveADEnt, liveBDEnt } skips deadDEnt and returns exact hit liveBBlock!
ArmorStubState.CurrentArmorData = BuildArmorDataWithBlocks(deadDEnt, liveADEnt, liveBDEnt);
object? resolved = tryGetArmorMethod.Invoke(gridPhys, new[] { defaultKey, hitWorldPos });
Check(ReferenceEquals(resolved, liveBBlock), $"Expected liveBBlock at cell (10,0,0), got {resolved}");
Check(LogSpy.Messages.Any(m => m.Contains("destroyed block entry still listed in a grid armor subcollider")),
    "Expected stale armor subcollider warning log");
Console.WriteLine("[PASS] 2. Merged armor subcollider with {deadDEntity, liveA, liveB} skipped deadDEntity and returned exact hit liveBBlock");

// Case B: subcollider containing only deadDEnt returns null cleanly without throwing!
ArmorStubState.CurrentArmorData = BuildArmorDataWithBlocks(deadDEnt);
object? resolvedDeadOnly = tryGetArmorMethod.Invoke(gridPhys, new[] { defaultKey, hitWorldPos });
Check(resolvedDeadOnly == null, "Dead-only subcollider must return null cleanly");
Console.WriteLine("[PASS] 3. Subcollider containing only destroyed DEntity returned null cleanly without NullReferenceException");

Console.WriteLine("ALL ARMOR SUBCOLLIDER GUARD CHECKS PASSED.");

public static class ArmorStubState
{
    public static object CurrentArmorData = null!;
    public static object GetBoxedArmorData() => CurrentArmorData;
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
