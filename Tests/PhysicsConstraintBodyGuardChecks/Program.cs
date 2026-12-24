using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: PhysicsConstraintBodyGuardChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.constraint-body-guards.spy")!;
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

// Capture GameLog.Instance.Info / Warn messages (WarnOnce delegates to Warn) before installing KeenGuards.
var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

// Install KeenGuards via real Harmony patching.
var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.constraint-body-guards.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

string? installInfo = LogSpy.Messages.FirstOrDefault(m => m.Contains("keen guards:") && m.Contains("installed"));
Console.WriteLine("Install log: " + (installInfo ?? "<missing>"));
Check(installInfo != null, "KeenGuards.Install did not log summary");
var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var constraintBaseType = physicsAsm.GetType("Keen.VRage.Physics.Components.PhysicsConstraintBaseComponent", true)!;
var sharedConstraintType = physicsAsm.GetType("Keen.VRage.Physics.Components.SharedMotionPhysicsConstraintComponent", true)!;
var rigidBodyType = physicsAsm.GetType("Keen.VRage.Physics.Components.RigidBodyComponent", true)!;
var havokSessionType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HavokSessionComponent", true)!;
var largeWorldMgrType = physicsAsm.GetType("Keen.VRage.Physics.Havok.WorldManager.HavokLargeWorldManager", true)!;
var staticDataType = largeWorldMgrType.GetNestedType("StaticData", BindingFlags.Public | BindingFlags.NonPublic)!;
var bodyProxyType = physicsAsm.GetType("Keen.VRage.Physics.Havok.BodyProxy", true)!;
var dynamicTagType = physicsAsm.GetType("Keen.VRage.Physics.Data.DynamicTag", true)!;
var sharedArgsType = physicsAsm.GetType("Keen.VRage.Physics.Constraints.Arguments.SharedMotionConstraintArgs", true)!;
var iConstraintType = physicsAsm.GetType("Keen.VRage.Physics.Constraints.IPhysicsConstraint", true)!;
var iConstraintArgsType = physicsAsm.GetType("Keen.VRage.Physics.Constraints.Arguments.IConstraintArgs", true)!;
var constraintMgrType = physicsAsm.GetType("Keen.VRage.Physics.Havok.Constraints.HavokConstraintManager", true)!;
var worldMgrBaseType = largeWorldMgrType.BaseType!; // HavokWorldManagerBase<HavokLargeWorldManager>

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
var quatType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Quaternion", true)!;

var tryAddMethod = constraintBaseType.GetMethod("TryAddConstraint", AnyInst, new[] { dEntityType })!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
Check(getPatchInfo.Invoke(null, new object[] { tryAddMethod }) != null, "Missing Harmony patch on PhysicsConstraintBaseComponent.TryAddConstraint");
Console.WriteLine("[PASS] 1. All KeenGuards installed and Harmony prefix active on PhysicsConstraintBaseComponent.TryAddConstraint");

var parentDataType = coreGameAsm.GetType("Keen.VRage.Core.Game.Data.ParentData", true)!;
var massPropsType = physicsAsm.GetType("Keen.VRage.Physics.Data.RigidBodyMassProperties", true)!;

// Register DCS data types and create a real Scene.
foreach (var t in new[] { dEntityType, worldTransformType, instanceBindEntityType, parentDataType, staticDataType, bodyProxyType, dynamicTagType, massPropsType })
    runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { t });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneCtorArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"ConstraintGuardTest" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneCtorArgs);
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var removeEntityMethod = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;

// Create real HavokSessionComponent + HavokLargeWorldManager bound to our real Scene.
object havokSession = RuntimeHelpers.GetUninitializedObject(havokSessionType);
var worldMgr = RuntimeHelpers.GetUninitializedObject(largeWorldMgrType);
worldMgrBaseType.GetField("_scene", AnyInst)?.SetValue(worldMgr, scene);
worldMgrBaseType.GetField("_session", AnyInst)?.SetValue(worldMgr, havokSession);
largeWorldMgrType.GetField("_scene", AnyInst)?.SetValue(worldMgr, scene);
largeWorldMgrType.GetField("_session", AnyInst)?.SetValue(worldMgr, havokSession);

// Wire Scene on HavokSessionComponent (inherited from GameSessionComponent/SessionComponent).
for (Type? cur = havokSessionType; cur != null; cur = cur.BaseType)
{
    var sf = cur.GetField("<Scene>k__BackingField", AnyInst) ?? cur.GetField("_scene", AnyInst);
    if (sf != null && sf.FieldType == sceneType) sf.SetValue(havokSession, scene);
    var wf = cur.GetField("<WorldManager>k__BackingField", AnyInst) ?? cur.GetField("_worldManager", AnyInst);
    if (wf != null && wf.FieldType.IsAssignableFrom(largeWorldMgrType)) wf.SetValue(havokSession, worldMgr);
}

var worldMgrProp = havokSessionType.GetProperty("WorldManager", AnyInst);
if (worldMgrProp?.GetValue(havokSession) == null)
{
    foreach (var f in havokSessionType.GetFields(AnyInst))
    {
        if (f.FieldType.IsAssignableFrom(largeWorldMgrType)) f.SetValue(havokSession, worldMgr);
    }
}
Check(ReferenceEquals(worldMgrProp?.GetValue(havokSession), worldMgr), "Failed to bind HavokLargeWorldManager onto HavokSessionComponent");

var setMethodDef = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
void SetData(object ctx, Type dataType, object val)
{
    setMethodDef.MakeGenericMethod(dataType).Invoke(ctx, new[] { val });
}

object DefaultWorldTransform()
    => worldTransformType.GetField("Identity", AnyStat)!.GetValue(null)!;

unsafe object MakeBodyProxy(nint worldPtr)
{
    object bp = Activator.CreateInstance(bodyProxyType)!;
    bodyProxyType.GetField("World", AnyInst)!.SetValue(bp, Pointer.Box((void*)worldPtr, bodyProxyType.GetField("World", AnyInst)!.FieldType));
    return bp;
}

// Helper to build a real DCS Entity with optional RigidBodyComponent, StaticData, DynamicTag, BodyProxy, InstanceBind<Entity>.
var rbDefaultTag = defaultTagGeneric.MakeGenericType(rigidBodyType)
    .GetMethod("Get", AnyStat)!.Invoke(null, new[] { Activator.CreateInstance(stringIdType)! })!;

(object dEntity, object entity) MakePhysicsEntity(
    bool attachEntity = true,
    bool withRigidBodyComp = false,
    bool hasStaticData = false,
    bool hasDynamicTag = false,
    bool hasBodyProxy = false,
    nint worldPtr = 0)
{
    var types = new List<Type> { worldTransformType };
    if (attachEntity) types.Add(instanceBindEntityType);
    if (hasStaticData) types.Add(staticDataType);
    if (hasDynamicTag) types.Add(dynamicTagType);
    if (hasBodyProxy) types.Add(bodyProxyType);

    object ctx = addEntityTypes.Invoke(scene, new object[] { types.ToArray() })!;
    SetData(ctx, worldTransformType, DefaultWorldTransform());
    if (hasBodyProxy) SetData(ctx, bodyProxyType, MakeBodyProxy(worldPtr));

    object ent = RuntimeHelpers.GetUninitializedObject(entityType);
    entityType.GetProperty("Data", AnyInst)!.SetValue(ent, ctx);

    var compData = Activator.CreateInstance(compositionDataType, AnyInst, null, new object[] { withRigidBodyComp ? 1 : 0 }, null)!;
    var immCreate = typeof(ImmutableArray).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsArray)
        .MakeGenericMethod(componentType);

    if (withRigidBodyComp)
    {
        object rb = RuntimeHelpers.GetUninitializedObject(rigidBodyType);
        componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(rb, ent);
        var arr = Array.CreateInstance(componentType, 1);
        arr.SetValue(rb, 0);
        entityType.GetField("Components", AnyInst)!.SetValue(ent, immCreate.Invoke(null, new object[] { arr })!);
        int rbTagId = (int)stringIdType.GetField("ID", AnyInst)!.GetValue(rbDefaultTag)!;
        ((Dictionary<int, int>)compData)[rbTagId] = 0;
    }
    else
    {
        var arr = Array.CreateInstance(componentType, 0);
        entityType.GetField("Components", AnyInst)!.SetValue(ent, immCreate.Invoke(null, new object[] { arr })!);
    }

    entityType.GetProperty("CompositionData", AnyInst)!.SetValue(ent, compData);

    if (attachEntity)
    {
        object bind = Activator.CreateInstance(instanceBindEntityType, new[] { ent })!;
        SetData(ctx, instanceBindEntityType, bind);
    }

    object dEnt = dEntityCtxType.GetField("Entity", AnyInst)?.GetValue(ctx)
        ?? dEntityCtxType.GetProperty("Entity", AnyInst)!.GetValue(ctx)!;
    return (dEnt, ent);
}

object MakeConstraintComponent(object ownerEntity)
{
    object comp = RuntimeHelpers.GetUninitializedObject(sharedConstraintType);
    componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(comp, ownerEntity);
    constraintBaseType.GetField("_physics", AnyInst)!.SetValue(comp, havokSession);
    return comp;
}

bool CallTryAdd(object comp, object targetDEntity) => (bool)tryAddMethod.Invoke(comp, new[] { targetDEntity })!;
int GetConstraintCount(object comp) => (int)constraintBaseType.GetProperty("Count", AnyInst)!.GetValue(comp)!;

// ---------------------------------------------------------------------------
// Test 2: Exact 67214cd2 crash scenario - static self + target without physics body
// ---------------------------------------------------------------------------
{
    var (selfD, selfEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: true, hasStaticData: true);
    var (targetD, _) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: false, hasStaticData: false, hasDynamicTag: false, hasBodyProxy: false);

    // First verify that unguarded HavokLargeWorldManager.AllocateConstraint actually throws the exact 67214cd2 exception!
    var allocMethod = largeWorldMgrType.GetMethod("AllocateConstraint", AnyInst, new[] { dEntityType, dEntityType, iConstraintArgsType })!;
    object dummyArgs = Activator.CreateInstance(sharedArgsType)!;
    bool sawExactVanillaCrash = false;
    try
    {
        allocMethod.Invoke(worldMgr, new[] { selfD, targetD, dummyArgs });
    }
    catch (TargetInvocationException tie) when (tie.InnerException?.Message == "Cannot add a constraint between two static bodies.")
    {
        sawExactVanillaCrash = true;
    }
    Check(sawExactVanillaCrash, "Expected unguarded HavokLargeWorldManager.AllocateConstraint to throw 'Cannot add a constraint between two static bodies.'");

    // Now invoke the Harmony-guarded TryAddConstraint: must return false cleanly with Count == 0!
    LogSpy.Messages.Clear();
    object comp = MakeConstraintComponent(selfEnt);
    bool added = CallTryAdd(comp, targetD);
    Check(!added, "TryAddConstraint must return false when target has no physics body");
    Check(GetConstraintCount(comp) == 0, $"_constrained must remain empty on rejection, got {GetConstraintCount(comp)}");
    Check(LogSpy.Messages.Any(m => m.Contains("target entity has no physics body")), "Expected target-no-body warning");
    Console.WriteLine("[PASS] 2. Exact 67214cd2 repro: unguarded AllocateConstraint threw, guarded TryAddConstraint returned false cleanly (Count=0)");
}

// ---------------------------------------------------------------------------
// Test 3: Dead, empty, missing-Entity targets and missing/bodyless self entities
// ---------------------------------------------------------------------------
{
    var (selfD, selfEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: true, hasStaticData: true);
    object comp = MakeConstraintComponent(selfEnt);

    // 3a: Empty DEntity
    object emptyD = Activator.CreateInstance(dEntityType)!;
    Check(!CallTryAdd(comp, emptyD) && GetConstraintCount(comp) == 0, "Empty target must be rejected");

    // 3b: Dead (removed) DEntity
    var (deadD, _) = MakePhysicsEntity(attachEntity: true, hasStaticData: false, hasDynamicTag: true);
    removeEntityMethod.Invoke(scene, new[] { deadD });
    Check(!CallTryAdd(comp, deadD) && GetConstraintCount(comp) == 0, "Dead target must be rejected");

    // 3c: Target with StaticData but no attached Entity
    var (noEntD, _) = MakePhysicsEntity(attachEntity: false, hasStaticData: true);
    Check(!CallTryAdd(comp, noEntD) && GetConstraintCount(comp) == 0, "Target without Entity must be rejected");

    // 3d: Owning entity without RigidBodyComponent
    var (_, noRbEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: false, hasStaticData: true);
    var (validStaticD, _) = MakePhysicsEntity(attachEntity: true, hasStaticData: true);
    object noRbComp = MakeConstraintComponent(noRbEnt);
    Check(!CallTryAdd(noRbComp, validStaticD) && GetConstraintCount(noRbComp) == 0, "Owner without RigidBodyComponent must be rejected");

    // 3e: Owning entity with RigidBodyComponent but NO physics body
    var (_, bodylessSelfEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: true, hasStaticData: false, hasBodyProxy: false);
    object bodylessComp = MakeConstraintComponent(bodylessSelfEnt);
    Check(!CallTryAdd(bodylessComp, validStaticD) && GetConstraintCount(bodylessComp) == 0, "Owner without physics body must be rejected");

    // 3f: Self-constraint (target == selfD)
    Check(!CallTryAdd(comp, selfD) && GetConstraintCount(comp) == 0, "Self-targeting constraint must be rejected");

    Console.WriteLine("[PASS] 3. Dead, empty, missing-Entity, self-loop targets and missing/bodyless self entities rejected cleanly");
}

// ---------------------------------------------------------------------------
// Test 4: HavokLargeWorldManager.AllocateConstraint preconditions (even when HasBody is true!)
// ---------------------------------------------------------------------------
{
    // 4a: Both have HasBody==true (StaticData vs non-dynamic BodyProxy), neither DynamicTag -> would throw "Cannot add a constraint between two static bodies."
    LogSpy.Messages.Clear();
    var (_, staticSelfEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: true, hasStaticData: true);
    var (nonDynProxyTargetD, _) = MakePhysicsEntity(attachEntity: true, hasStaticData: false, hasDynamicTag: false, hasBodyProxy: true, worldPtr: 0x1000);
    object c1 = MakeConstraintComponent(staticSelfEnt);
    Check(!CallTryAdd(c1, nonDynProxyTargetD) && GetConstraintCount(c1) == 0, "Two non-dynamic bodies without both StaticData must be rejected");
    Check(LogSpy.Messages.Any(m => m.Contains("neither body is dynamic")), "Expected two-static warning");

    // 4b: Dynamic body with null Havok world pointer + Static body -> would pass null world to AddConstraint!
    LogSpy.Messages.Clear();
    var (_, dynNullWorldSelfEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: true, hasDynamicTag: true, hasBodyProxy: true, worldPtr: 0);
    var (staticTargetD, _) = MakePhysicsEntity(attachEntity: true, hasStaticData: true);
    object c2 = MakeConstraintComponent(dynNullWorldSelfEnt);
    Check(!CallTryAdd(c2, staticTargetD) && GetConstraintCount(c2) == 0, "Null resolved Havok world must be rejected");
    Check(LogSpy.Messages.Any(m => m.Contains("resolved Havok simulation world is null")), "Expected null-world warning");

    // 4c: Two dynamic bodies in DIFFERENT Havok clusters -> would throw "Entities from different clusters..."
    LogSpy.Messages.Clear();
    var (_, dynClusterAEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: true, hasDynamicTag: true, hasBodyProxy: true, worldPtr: 0x1000);
    var (dynClusterBTargetD, _) = MakePhysicsEntity(attachEntity: true, hasDynamicTag: true, hasBodyProxy: true, worldPtr: 0x2000);
    object c3 = MakeConstraintComponent(dynClusterAEnt);
    Check(!CallTryAdd(c3, dynClusterBTargetD) && GetConstraintCount(c3) == 0, "Cross-cluster dynamic-dynamic pair must be rejected");
    Check(LogSpy.Messages.Any(m => m.Contains("different Havok clusters")), "Expected cross-cluster warning");

    Console.WriteLine("[PASS] 4. Invalid AllocateConstraint states (two-static, null-world, cross-cluster) rejected cleanly before _constrained mutation");
}

// ---------------------------------------------------------------------------
// Test 5: Valid pairs pass prefix cleanly and reach AllocateConstraint
// ---------------------------------------------------------------------------
{
    // Spy/stub HavokSessionComponent.AllocateConstraint and WeakEntityReference.Attach/Detach (no full GameSession).
    var weakRefType = coreGameAsm.GetType("Keen.VRage.Core.Game.Utils.WeakEntityReference", true)!;
    SpyPatch(weakRefType.GetMethod("Attach", AnyInst)!, typeof(LogSpy).GetMethod(nameof(LogSpy.SkipNativeInit), AnyStat)!);
    SpyPatch(weakRefType.GetMethod("Detach", AnyInst)!, typeof(LogSpy).GetMethod(nameof(LogSpy.SkipNativeInit), AnyStat)!);
    var sessionAlloc = havokSessionType.GetMethod("AllocateConstraint", AnyInst, new[] { dEntityType, dEntityType, iConstraintArgsType })!;
    SpyPatch(sessionAlloc, typeof(AllocateStub).GetMethod(nameof(AllocateStub.Intercept), AnyStat)!);

    // 5a: Static + Static (both StaticData)
    AllocateStub.Calls = 0;
    var (_, sSelfEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: true, hasStaticData: true);
    var (sTargetD, _) = MakePhysicsEntity(attachEntity: true, hasStaticData: true);
    object cStatic = MakeConstraintComponent(sSelfEnt);
    Check(CallTryAdd(cStatic, sTargetD), "Valid Static+Static pair must succeed");
    Check(AllocateStub.Calls == 1 && GetConstraintCount(cStatic) == 1, "Static+Static must allocate constraint and record Count=1");

    // 5b: Dynamic + Dynamic on same Havok cluster
    AllocateStub.Calls = 0;
    var (_, dSelfEnt) = MakePhysicsEntity(attachEntity: true, withRigidBodyComp: true, hasDynamicTag: true, hasBodyProxy: true, worldPtr: 0x1000);
    var (dTargetD, _) = MakePhysicsEntity(attachEntity: true, hasDynamicTag: true, hasBodyProxy: true, worldPtr: 0x1000);
    object cDyn = MakeConstraintComponent(dSelfEnt);
    Check(CallTryAdd(cDyn, dTargetD), "Valid same-cluster Dynamic+Dynamic pair must succeed");
    Check(AllocateStub.Calls == 1 && GetConstraintCount(cDyn) == 1, "Same-cluster Dynamic+Dynamic must allocate constraint and record Count=1");

    // 5c: Static + Dynamic (cross-cluster downgrade supported by HavokLargeWorldManager)
    AllocateStub.Calls = 0;
    object cMixed = MakeConstraintComponent(sSelfEnt);
    Check(CallTryAdd(cMixed, dTargetD), "Valid Static+Dynamic pair must succeed");
    Check(AllocateStub.Calls == 1 && GetConstraintCount(cMixed) == 1, "Static+Dynamic must allocate constraint and record Count=1");

    Console.WriteLine("[PASS] 5. Valid pairs (Static+Static, same-cluster Dynamic+Dynamic, Static+Dynamic) pass through guard cleanly");
}

Console.WriteLine("ALL PHYSICS CONSTRAINT BODY GUARD CHECKS PASSED!");

static class LogSpy
{
    public static readonly List<string> Messages = new();
    public static readonly HashSet<string> WarnKeys = new();
    public static bool CaptureInfo(string message) { Messages.Add(message); return false; }
    public static bool CaptureWarn(string message) { Messages.Add(message); return false; }
    public static bool CaptureWarnOnce(string key, string message) { WarnKeys.Add(key); Messages.Add(message); return false; }
    public static bool SkipNativeInit() => false;
}

static class AllocateStub
{
    public static int Calls;
    public static bool Intercept(ref object? __result)
    {
        Calls++;
        __result = null;
        return false;
    }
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
