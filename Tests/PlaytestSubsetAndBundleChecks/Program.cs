using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: PlaytestSubsetAndBundleChecks <Game2Playtest directory> <Y51_SE2Online.dll>");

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

var pushAssemblies = Directory.GetFiles(gameDir, "*.dll")
    .Select(Path.GetFileNameWithoutExtension)
    .Where(n => n != null
        && (n.StartsWith("VRage.", StringComparison.Ordinal) || n.StartsWith("Game2.", StringComparison.Ordinal))
        && !new[] { "Editor", "Content", "Generator", "ShaderBuilder", "CodeAnalysis", "Native", "Windows", "Multiplayer" }.Any(n.Contains))
    .Select(n => Assembly.Load(n!))
    .ToArray();

var libraryAsm = Assembly.Load("VRage.Library");
var coreAsm = Assembly.Load("VRage.Core");
var dcsAsm = Assembly.Load("VRage.DCS");
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var physicsAsm = Assembly.Load("VRage.Physics");
var winPlatformAsm = Assembly.Load("VRage.Platform.Windows");
var mpAsm = Assembly.Load("VRage.Multiplayer");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.playtest-subset-bundle.spy")!;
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

    var hkCollidersType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HkColliders", false);
    if (hkCollidersType?.GetMethod("SetColliderDeletionCallback", AnyStat) is { } setColliderCb)
        SpyPatch(setColliderCb, typeof(LogSpy).GetMethod(nameof(LogSpy.SkipNativeInit), AnyStat)!);

    var customNetIdIndexerType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.CustomNetworkIdIndexer", false);
    if (customNetIdIndexerType?.GetMethod("AfterInit", AnyInst) is { } afterInit)
        SpyPatch(afterInit, typeof(LogSpy).GetMethod(nameof(LogSpy.SkipNativeInit), AnyStat)!);
}

var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", true)!;
var heapAllocatorType = libraryAsm.GetType("Keen.VRage.Library.Memory.HeapAllocator", true)!;
singletonGeneric.MakeGenericType(heapAllocatorType).GetProperty("Instance")!.GetValue(null);
var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", true)!;
object metadataMgr = singletonGeneric.MakeGenericType(metadataMgrType).GetProperty("Instance")!.GetValue(null)!;
metadataMgrType.GetMethod("PushContext", new[] { typeof(IEnumerable<Assembly>) })!
    .Invoke(metadataMgr, new object[] { pushAssemblies });

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
object gameLogInstance = gameLogType.GetField("Instance", AnyStat)!.GetValue(null)!;
LogSpy.Infos = new List<string>();
LogSpy.Warns = new List<string>();
SpyPatch(gameLogType.GetMethod("Info", AnyInst)!, typeof(LogSpy).GetMethod(nameof(LogSpy.OnInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst)!, typeof(LogSpy).GetMethod(nameof(LogSpy.OnWarn), AnyStat)!);

// =================================================================================================
// TEST 1: KeenGuards.Install and Streaming.Install succeed cleanly on SE2 4.2.0.1565.
// =================================================================================================
var pluginHarmony = Activator.CreateInstance(harmonyType, "se2online.playtest.guards")!;
var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var streamingType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.Streaming", true)!;

keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { pluginHarmony });
streamingType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { pluginHarmony });

string? guardSummary = LogSpy.Infos.LastOrDefault(l => l.Contains("keen guards:", StringComparison.Ordinal));
Check(guardSummary != null, "Expected keen guards install summary log");
// Extract 'X of Y installed' and assert X == Y and X > 0.
var parts = guardSummary!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
int installedIdx = Array.IndexOf(parts, "of");
Check(installedIdx >= 1 && int.TryParse(parts[installedIdx - 1], out int instCount) && int.TryParse(parts[installedIdx + 1], out int totalCount) && instCount == totalCount && instCount > 0,
    $"Expected all keen guards to install on 4.2.0.1565, got '{guardSummary}' (warns: {string.Join(" | ", LogSpy.Warns)})");
Console.WriteLine("Guard install log: " + guardSummary);

// Common DCS / Game types on 4.2.0.1565.
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var sceneCbType = sceneType.GetNestedType("CommandBuffer", BindingFlags.NonPublic | BindingFlags.Public)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
var compositionDataType = dcsAsm.GetType("Keen.VRage.DCS.Components.CompositionData", true)!;
var defaultTagGeneric = dcsAsm.GetType("Keen.VRage.DCS.Components.DefaultTag`1", true)!;
var instanceBindGeneric = dcsAsm.GetType("Keen.VRage.DCS.CoreData.InstanceBind`1", true)!;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var entityObType = dcsAsm.GetType("Keen.VRage.DCS.ObjectBuilders.EntityObjectBuilder", true)!;
var serializableEntityDataType = dcsAsm.GetType("Keen.VRage.DCS.Serialization.SerializableEntityData", true)!;

var stringIdType = libraryAsm.GetType("Keen.VRage.Library.Utils.StringId", true)!;
var vec3dType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3D", true)!;
var quatType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Quaternion", true)!;
var worldTransformType = coreAsm.GetType("Keen.VRage.Core.WorldTransform", true)!;

var boundingBoxDataType = coreGameAsm.GetType("Keen.VRage.Core.Game.Data.BoundingBoxData", true)!;
var parentDataType = coreGameAsm.GetType("Keen.VRage.Core.Game.Data.ParentData", true)!;
var exclusiveTagType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.ExclusiveTag", true)!;
var alwaysReplicatedTagType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.SceneSubset.AlwaysReplicatedTag", true)!;
var unobservedTagType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.SceneSubset.UnobservedTag", true)!;
var replBoundsDataType = coreGameAsm.GetType("Keen.VRage.Core.Game.Data.ReplicationBoundsData", true)!;
var replRangeDataType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.SceneSubset.ReplicationRangeData", true)!;
var entityParentDataType = coreGameAsm.GetType("Keen.VRage.Core.Game.Components.EntityParentData", true)!;
var hierarchyCompType = coreGameAsm.GetType("Keen.VRage.Core.Game.Components.HierarchyComponent", true)!;
var hierarchyObType = coreGameAsm.GetType("Keen.VRage.Core.Game.Components.HierarchyComponentObjectBuilder", true)!;
var sessionType = coreGameAsm.GetType("Keen.VRage.Core.Game.Systems.Session", true)!;
var entityBundleType = coreGameAsm.GetType("Keen.VRage.Core.Game.Systems.EntityBundle", true)!;
var gameEntitySerializerType = coreGameAsm.GetType("Keen.VRage.Core.Game.Systems.GameEntitySerializer", true)!;
var bundleInitArgsType = gameEntitySerializerType.GetNestedType("BundleInitArgs", BindingFlags.Public)!;

var subsetCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.SceneSubset.SceneSubsetServerSessionComponent", true)!;
var subsetConfigType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.SceneSubset.SceneSubsetCoreConfiguration", true)!;
var replServerCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.ReplicationServerSessionComponent", true)!;
var legacyClientCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.LegacyClientSessionComponent", true)!;
var replDataType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ServerToClientEntityReplicationData", true)!;
var oopClientCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Client.OutOfProcessClientPeerTransportSessionComponent", true)!;
var dataCbType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.InProcess.DataCommandBuffer", true)!;

Type instanceBindEntityType = instanceBindGeneric.MakeGenericType(entityType);

// Register DEntity first so TypeId<DEntity>.Value == 0, followed by all data types we touch.
object? wtTypeInfo = null;
foreach (Type dt in new[]
{
    dEntityType, worldTransformType, boundingBoxDataType, parentDataType, instanceBindEntityType,
    exclusiveTagType, alwaysReplicatedTagType, unobservedTagType, replBoundsDataType, replRangeDataType, entityParentDataType
})
{
    object info = runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { dt })!;
    if (dt == worldTransformType) wtTypeInfo = info;
}
int wtTypeId = (int)(wtTypeInfo!.GetType().GetProperty("TypeId", AnyInst)?.GetValue(wtTypeInfo)
    ?? wtTypeInfo.GetType().GetField("TypeId", AnyInst)!.GetValue(wtTypeInfo)!);

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneCtorArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"PlaytestSubsetBundleTestScene" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneCtorArgs);

var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var removeEntityMethod = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;

object defaultStringId = Activator.CreateInstance(stringIdType)!;
int GetDefaultTagId(Type compT)
{
    object tag = defaultTagGeneric.MakeGenericType(compT)
        .GetMethod("Get", AnyStat, new[] { stringIdType })!
        .Invoke(null, new[] { defaultStringId })!;
    return (int)(stringIdType.GetField("ID", AnyInst)?.GetValue(tag)
        ?? stringIdType.GetProperty("ID", AnyInst)!.GetValue(tag)!);
}

var immutableCreateArrayMethod = typeof(ImmutableArray).GetMethods(BindingFlags.Public | BindingFlags.Static)
    .Single(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsArray)
    .MakeGenericMethod(componentType);

object MakeStubEntity()
    => Activator.CreateInstance(entityType, AnyInst, null, Array.Empty<object>(), null)!;

object AttachComponents(object ent, params (Type TagType, object Instance)[] comps)
{
    object compData = Activator.CreateInstance(compositionDataType, new object[] { comps.Length })!;
    Array arr = Array.CreateInstance(componentType, comps.Length);
    for (int i = 0; i < comps.Length; i++)
    {
        ((IDictionary)compData).Add(GetDefaultTagId(comps[i].TagType), i);
        arr.SetValue(comps[i].Instance, i);
        componentType.GetField("<Entity>k__BackingField", AnyInst)?.SetValue(comps[i].Instance, ent);
    }
    object imm = immutableCreateArrayMethod.Invoke(null, new object[] { arr })!;
    entityType.GetProperty("CompositionData", AnyInst)!.SetValue(ent, compData);
    entityType.GetField("Components", AnyInst)!.SetValue(ent, imm);
    return ent;
}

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

void SetCtxData(object dCtx, Type dataType, object val)
{
    dEntityCtxType.GetMethods(AnyInst)
        .Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
        .MakeGenericMethod(dataType)
        .Invoke(dCtx, new[] { val });
}

bool HasCtxData(object dCtx, Type dataType)
{
    return (bool)dEntityCtxType.GetMethods(AnyInst)
        .Single(m => m.Name == "Has" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
        .MakeGenericMethod(dataType)
        .Invoke(dCtx, null)!;
}

(object Entity, object DEntity, object DCtx) SpawnEntity(Type[] dataTypes, bool withHierarchy = false)
{
    object dCtx = addEntityTypes.Invoke(scene, new object[] { dataTypes })!;
    object dEnt = dEntityCtxType.GetField("Entity", AnyInst)!.GetValue(dCtx)!;
    object ent = MakeStubEntity();
    entityType.GetProperty("Data", AnyInst)!.SetValue(ent, dCtx);
    if (withHierarchy)
        AttachComponents(ent, (hierarchyCompType, RuntimeHelpers.GetUninitializedObject(hierarchyCompType)));
    else
        AttachComponents(ent);

    if (dataTypes.Contains(instanceBindEntityType))
    {
        object bind = Activator.CreateInstance(instanceBindEntityType, new[] { ent })!;
        SetCtxData(dCtx, instanceBindEntityType, bind);
    }
    return (ent, dEnt, dCtx);
}

// =================================================================================================
// TEST 2: Streaming.Tick flips SceneSubsetServerSessionComponent.EnforcementEnabled to true BEFORE
//         AdoptLoadedWorld runs, marks pre-loaded roots UnobservedTag, and enables SubsetEnforced.
// =================================================================================================
{
    streamingType.GetMethod("Reset", AnyStat)!.Invoke(null, null);

    object subsetComp = Activator.CreateInstance(subsetCompType, true)!;
    object subsetConfig = Activator.CreateInstance(subsetConfigType, true)!;
    subsetCompType.GetField("_configuration", AnyInst)!.SetValue(subsetComp, subsetConfig);

    object replServerComp = Activator.CreateInstance(replServerCompType, true)!;
    replServerCompType.GetField("_sceneSubset", AnyInst)!.SetValue(replServerComp, subsetComp);
    object rawReplSet = replServerCompType.GetField("_replicatedEntities", AnyInst)!.GetValue(replServerComp)!;

    var (sessionCompEntity, _, sessionCompCtx) = SpawnEntity(Array.Empty<Type>());
    AttachComponents(sessionCompEntity,
        (subsetCompType, subsetComp),
        (replServerCompType, replServerComp));

    // Pre-loaded subset-managed root grid + child block on that grid.
    var (preloadedGrid, preloadedGridDEnt, preloadedGridCtx) = SpawnEntity(new[] { worldTransformType, boundingBoxDataType, instanceBindEntityType }, withHierarchy: true);
    SetCtxData(preloadedGridCtx, worldTransformType, MakeWorldTransform(100, 0, 0));

    object parentDataVal = Activator.CreateInstance(parentDataType)!;
    parentDataType.GetField("ParentEntity", AnyInst)!.SetValue(parentDataVal, preloadedGridDEnt);

    var (childBlock, _, childBlockCtx) = SpawnEntity(new[] { parentDataType, instanceBindEntityType });
    SetCtxData(childBlockCtx, parentDataType, parentDataVal);

    rawReplSet.GetType().GetMethod("Add")!.Invoke(rawReplSet, new[] { preloadedGrid });
    rawReplSet.GetType().GetMethod("Add")!.Invoke(rawReplSet, new[] { childBlock });

    object session = RuntimeHelpers.GetUninitializedObject(sessionType);
    sessionType.GetProperty("SessionComponents", AnyInst)!.SetValue(session, sessionCompEntity);
    if (sessionType.GetField("<Scene>k__BackingField", AnyInst) is { } sessSceneField)
        sessSceneField.SetValue(session, scene);

    Check(!(bool)subsetCompType.GetProperty("EnforcementEnabled", AnyInst)!.GetValue(subsetComp)!,
        "Pre-tick EnforcementEnabled must start false");
    Check(!(bool)replServerCompType.GetProperty("SubsetEnforced", AnyInst)!.GetValue(replServerComp)!,
        "Pre-tick SubsetEnforced must start false");

    streamingType.GetMethod("Tick", AnyStat)!.Invoke(null, new object[] { session, 5000.0, 0, gameLogInstance });

    Check((bool)subsetCompType.GetProperty("EnforcementEnabled", AnyInst)!.GetValue(subsetComp)!,
        "Post-tick subset.EnforcementEnabled must be true on SE2 4.2.0.1565");
    Check((bool)replServerCompType.GetProperty("SubsetEnforced", AnyInst)!.GetValue(replServerComp)!,
        "Post-tick ReplicationServerSessionComponent.SubsetEnforced must be true");

    int remainingBroadcast = (int)rawReplSet.GetType().GetProperty("Count")!.GetValue(rawReplSet)!;
    Check(remainingBroadcast == 0, $"AdoptLoadedWorld must remove preloadedGrid and childBlock from _replicatedEntities, remaining: {remainingBroadcast}");
    Check(HasCtxData(preloadedGridCtx, unobservedTagType),
        "AdoptLoadedWorld -> ApplyInitialObservedState must add UnobservedTag to preloadedGrid (proving EnforcementEnabled became true BEFORE AdoptLoadedWorld)");

    bool childIsSubsetManaged = (bool)replServerCompType.GetMethod("IsSubsetManagedForReplication", AnyInst)!.Invoke(replServerComp, new[] { childBlock })!;
    Check(childIsSubsetManaged,
        "Child block on pre-loaded grid must return IsSubsetManagedForReplication == true so newly built blocks are not broadcast as orphans");

    object radiiTuple = subsetCompType.GetMethod("ComputeRadii", AnyInst)!.Invoke(subsetComp, new object[] { 10.0, 0.0 })!;
    double vis = (double)radiiTuple.GetType().GetField("Item1")!.GetValue(radiiTuple)!;
    Check(Math.Abs(vis - 5010.0) < 1e-6, $"Expected Streaming.ComputeRadiiPrefix to return visibility 5010.0, got {vis}");
    Console.WriteLine("[PASS] Streaming.Tick flips EnforcementEnabled before AdoptLoadedWorld and overrides ComputeRadii(double, double).");
}

// =================================================================================================
// TEST 3: ClientEntityBatchPrefix, BuildFromBundleAsyncPrefix, CollectPairedSubtreePrefix, and
//         MarkEntityForClosePrefix protect the client against orphan parents and unbuilt stubs.
// =================================================================================================
{
    object MakeEntityOb(params object[] childEntityObs)
    {
        object eob = Activator.CreateInstance(entityObType)!;
        if (childEntityObs.Length > 0)
        {
            object hob = Activator.CreateInstance(hierarchyObType)!;
            var childrenMember = (MemberInfo?)hierarchyObType.GetField("Children", AnyInst) ?? hierarchyObType.GetProperty("Children", AnyInst)!;
            object? childrenList = childrenMember is FieldInfo fi ? fi.GetValue(hob) : ((PropertyInfo)childrenMember).GetValue(hob);
            if (childrenList == null)
            {
                Type listT = childrenMember is FieldInfo fi2 ? fi2.FieldType : ((PropertyInfo)childrenMember).PropertyType;
                childrenList = Activator.CreateInstance(listT)!;
                if (childrenMember is FieldInfo fi3) fi3.SetValue(hob, childrenList);
                else ((PropertyInfo)childrenMember).SetValue(hob, childrenList);
            }
            var addChild = childrenList.GetType().GetMethod("Add", new[] { typeof(Guid), entityObType })!;
            foreach (object c in childEntityObs) addChild.Invoke(childrenList, new[] { Guid.NewGuid(), c });

            var obsField = entityObType.GetField("ObjectBuilders", AnyInst)!;
            object? obsList = obsField.GetValue(eob);
            if (obsList == null)
            {
                obsList = Activator.CreateInstance(obsField.FieldType)!;
                obsField.SetValue(eob, obsList);
            }
            obsList.GetType().GetMethod("Add", new[] { typeof(Guid), typeof(object) })!.Invoke(obsList, new[] { Guid.NewGuid(), hob });
        }
        return eob;
    }

    var (liveParent, _, _) = SpawnEntity(new[] { worldTransformType }, withHierarchy: true);
    var (deadParent, deadParentDEnt, _) = SpawnEntity(new[] { worldTransformType }, withHierarchy: true);
    removeEntityMethod.Invoke(scene, new[] { deadParentDEnt });
    object stubParent = MakeStubEntity();

    object validRoot = MakeStubEntity();
    object validChild = MakeStubEntity();
    object nullOrphan = MakeStubEntity();
    object stubOrphan = MakeStubEntity();
    object deadOrphan = MakeStubEntity();
    object nestedOrphan = MakeStubEntity();

    object oopClientComp = RuntimeHelpers.GetUninitializedObject(oopClientCompType);
    var removedMappingsField = oopClientCompType.GetField("_removedMappings", AnyInst)!;
    var removedMappings = new HashSet<object>(ReferenceEqualityComparer.Instance);
    removedMappingsField.SetValue(oopClientComp, removedMappings);

    object legacyClientComp = RuntimeHelpers.GetUninitializedObject(legacyClientCompType);
    var (clientSessionEntity, _, _) = SpawnEntity(Array.Empty<Type>());
    AttachComponents(clientSessionEntity,
        (oopClientCompType, oopClientComp),
        (legacyClientCompType, legacyClientComp));

    object replData = Activator.CreateInstance(replDataType)!;
    object bundle = replDataType.GetProperty("EntityBundle", AnyInst)!.GetValue(replData)!;
    IList entitiesInBatch = (IList)replDataType.GetProperty("EntitiesInBatch", AnyInst)!.GetValue(replData)!;
    IDictionary entityData = (IDictionary)replDataType.GetProperty("EntityData", AnyInst)!.GetValue(replData)!;
    IDictionary entityParents = (IDictionary)replDataType.GetProperty("EntityParents", AnyInst)!.GetValue(replData)!;
    IDictionary entityRefs = (IDictionary)replDataType.GetProperty("EntityRefs", AnyInst)!.GetValue(replData)!;
    Type replEntityRefType = entityRefs.GetType().GetGenericArguments()[1];

    void AddBatchEntry(object ent, object eob, bool isRoot, bool hasParent = false, object? parent = null)
    {
        entityBundleType.GetMethod("Add", AnyInst, new[] { entityObType, entityType, typeof(bool) })!
            .Invoke(bundle, new[] { eob, ent, (object)isRoot });
        entitiesInBatch.Add(ent);
        entityData[ent] = RuntimeHelpers.GetUninitializedObject(serializableEntityDataType);
        entityRefs[ent] = Activator.CreateInstance(replEntityRefType)!;
        if (hasParent) entityParents.Add(ent, parent);
    }

    object nestedOb = MakeEntityOb();
    object deadOrphanOb = MakeEntityOb(nestedOb);
    AddBatchEntry(validRoot, MakeEntityOb(), isRoot: true);
    AddBatchEntry(validChild, MakeEntityOb(), isRoot: true, hasParent: true, parent: liveParent);
    AddBatchEntry(nullOrphan, MakeEntityOb(), isRoot: true, hasParent: true, parent: null);
    AddBatchEntry(stubOrphan, MakeEntityOb(), isRoot: true, hasParent: true, parent: stubParent);
    AddBatchEntry(deadOrphan, deadOrphanOb, isRoot: true, hasParent: true, parent: deadParent);
    AddBatchEntry(nestedOrphan, nestedOb, isRoot: false);

    // Invoke ClientEntityBatchPrefix directly via KeenGuards to verify full pruning before async state machine runs.
    keenGuardsType.GetMethod("ClientEntityBatchPrefix", AnyStat)!.Invoke(null, new[] { legacyClientComp, replData });

    int rootsLeft = (int)entityBundleType.GetProperty("Roots", AnyInst)!.GetValue(bundle)!;
    IList bundleEntities = (IList)entityBundleType.GetField("Entities", AnyInst)!.GetValue(bundle)!;
    Check(rootsLeft == 2 && bundleEntities.Count == 2, $"Expected 2 valid entities left in bundle, got Roots={rootsLeft}, Count={bundleEntities.Count}");
    Check(bundleEntities.Contains(validRoot) && bundleEntities.Contains(validChild), "Bundle must keep validRoot and validChild");
    Check(entityParents.Count == 1 && ReferenceEquals(entityParents[validChild], liveParent), "EntityParents must keep only validChild -> liveParent");
    Check(entityRefs.Count == 2 && entityRefs.Contains(validRoot) && entityRefs.Contains(validChild), "EntityRefs must drop all pruned orphans before capture");
    foreach (object pruned in new[] { nullOrphan, stubOrphan, deadOrphan, nestedOrphan })
        Check(removedMappings.Contains(pruned), "OutOfProcessClientPeerTransportSessionComponent._removedMappings must queue every pruned stub");

    // Verify BuildFromBundleAsync returns an empty completed Task<Entity[]> when given an all-orphan BundleInitArgs.
    object orphanOnlyBundle = Activator.CreateInstance(entityBundleType)!;
    object orphanStub = MakeStubEntity();
    entityBundleType.GetMethod("Add", AnyInst, new[] { entityObType, entityType, typeof(bool) })!
        .Invoke(orphanOnlyBundle, new[] { MakeEntityOb(), orphanStub, (object)true });
    IDictionary orphanParents = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(entityType, entityType))!;
    orphanParents.Add(orphanStub, null);

    object bundleInitArgs = Activator.CreateInstance(bundleInitArgsType)!;
    bundleInitArgsType.GetField("Bundle")!.SetValue(bundleInitArgs, orphanOnlyBundle);
    bundleInitArgsType.GetField("EntityParents")!.SetValue(bundleInitArgs, orphanParents);

    object serializer = RuntimeHelpers.GetUninitializedObject(gameEntitySerializerType);
    object buildTask = gameEntitySerializerType.GetMethod("BuildFromBundleAsync", AnyInst, new[] { bundleInitArgsType, typeof(bool) })!
        .Invoke(serializer, new[] { bundleInitArgs, (object)true })!;
    object awaiter = buildTask.GetType().GetMethod("GetAwaiter")!.Invoke(buildTask, null)!;
    Check((bool)awaiter.GetType().GetProperty("IsCompleted")!.GetValue(awaiter)!, "All-orphan BuildFromBundleAsync task must complete synchronously");
    Array builtEntities = (Array)awaiter.GetType().GetMethod("GetResult")!.Invoke(awaiter, null)!;
    Check(builtEntities.Length == 0, $"Expected 0 built entities for all-orphan bundle, got {builtEntities.Length}");

    // Verify CollectPairedSubtree and Session.MarkEntityForClose safely ignore an unbuilt stub instead of throwing NRE.
    legacyClientCompType.GetMethod("CollectPairedSubtree", AnyInst)!.Invoke(legacyClientComp, new[] { orphanStub });
    object dummySession = RuntimeHelpers.GetUninitializedObject(sessionType);
    sessionType.GetMethod("MarkEntityForClose", AnyInst, new[] { entityType, typeof(bool) })!.Invoke(dummySession, new[] { orphanStub, (object)true });
    Console.WriteLine("[PASS] Client orphan-parent pruning, BuildFromBundleAsync guard, and unbuilt-stub close guards verified.");
}

// =================================================================================================
// TEST 4: Scene.CommandBuffer.Replay and DataCommandBuffer.ReplayClient drop dead-entity commands
//         and replay live-entity commands on SE2 4.2.0.1565.
// =================================================================================================
{
    var sceneCbInit = sceneCbType.GetMethod("Init", AnyInst)!;
    var sceneCbRemoveData = sceneCbType.GetMethod("RemoveData", AnyInst)!;
    var sceneCbRemoveEntity = sceneCbType.GetMethod("RemoveEntity", AnyInst)!;
    var sceneCbReplay = sceneCbType.GetMethod("Replay", AnyInst, new[] { sceneType })!;
    var cbBaseType = dcsAsm.GetType("Keen.VRage.DCS.Utils.CommandBufferBase", true)!;

    void RecordSceneCbAdd(object sceneCb, object dEnt, double x)
    {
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
        finally
        {
            Marshal.FreeHGlobal(tmp);
        }
        Unsafe.WriteUnaligned(ref buf[0], offset + recLen);
    }

    var (_, dead1, _) = SpawnEntity(Array.Empty<Type>());
    var (_, live1, live1Ctx) = SpawnEntity(Array.Empty<Type>());
    var (_, dead2, _) = SpawnEntity(new[] { worldTransformType });

    object sceneCb = Activator.CreateInstance(sceneCbType, true)!;
    sceneCbInit.Invoke(sceneCb, new object[] { false });
    RecordSceneCbAdd(sceneCb, dead1, 11.0);
    RecordSceneCbAdd(sceneCb, live1, 77.0);
    sceneCbRemoveData.Invoke(sceneCb, new object[] { dead2, wtTypeId, true });
    sceneCbRemoveEntity.Invoke(sceneCb, new object[] { dead1 });

    removeEntityMethod.Invoke(scene, new[] { dead1 });
    removeEntityMethod.Invoke(scene, new[] { dead2 });

    sceneCbReplay.Invoke(sceneCb, new[] { scene });
    Check(Math.Abs(ReadWorldX(live1Ctx) - 77.0) < 1e-4, $"Expected live1 WorldTransform.X == 77.0 after Scene.CommandBuffer.Replay, got {ReadWorldX(live1Ctx)}");

    var writeDataGeneric = dataCbType.GetMethods(AnyInst).Single(m => m.Name == "WriteData" && m.IsGenericMethodDefinition).MakeGenericMethod(worldTransformType);
    var removeDataGeneric = dataCbType.GetMethods(AnyInst).Single(m => m.Name == "RemoveData" && m.IsGenericMethodDefinition).MakeGenericMethod(worldTransformType);
    var replayClientMethod = dataCbType.GetMethod("ReplayClient", AnyInst)!;

    var (deadEnt1, deadEnt1D, _) = SpawnEntity(new[] { worldTransformType });
    var (liveEnt1, _, liveEnt1Ctx) = SpawnEntity(new[] { worldTransformType });
    var (deadEnt2, deadEnt2D, _) = SpawnEntity(new[] { worldTransformType });

    object dataCb = Activator.CreateInstance(dataCbType, true)!;
    writeDataGeneric.Invoke(dataCb, new[] { deadEnt1, MakeWorldTransform(999, 0, 0) });
    writeDataGeneric.Invoke(dataCb, new[] { liveEnt1, MakeWorldTransform(42, 0, 0) });
    removeDataGeneric.Invoke(dataCb, new[] { deadEnt2 });

    removeEntityMethod.Invoke(scene, new[] { deadEnt1D });
    removeEntityMethod.Invoke(scene, new[] { deadEnt2D });

    replayClientMethod.Invoke(dataCb, new[] { scene });
    Check(Math.Abs(ReadWorldX(liveEnt1Ctx) - 42.0) < 1e-4, $"Expected liveEnt1 WorldTransform.X == 42.0 after DataCommandBuffer.ReplayClient, got {ReadWorldX(liveEnt1Ctx)}");
    Console.WriteLine("[PASS] Scene.CommandBuffer.Replay and DataCommandBuffer.ReplayClient dead-entity guards verified on 4.2.0.1565.");
}

// =================================================================================================
// TEST 5: SessionIds.GetOrAssign registers a stable server NetworkId on live un-replicated entities
//         (such as 100+ km distant subset-culled grids in Admin Everywhere) while ignoring dead/client entities.
// =================================================================================================
{
    var sessionIdsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.SessionIds", true)!;
    var oopServerCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.Server.OutOfProcessServerPeerTransportSessionComponent", true)!;
    var oopBaseCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.OutOfProcessPeerTransportSessionComponent", true)!;
    var netIdMapperType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.OutOfProcess.NetworkIdMapper", true)!;
    var nullPredictedType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.IPredictedNetworkIdProvider+NullImpl", true)!;
    var replayContextType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ReplayContext", true)!;
    var sessionCompBaseType = coreGameAsm.GetType("Keen.VRage.Core.Game.Components.SessionComponent", true)!;

    object oopServerComp = Activator.CreateInstance(oopServerCompType, true)!;
    object nullPredicted = Activator.CreateInstance(nullPredictedType, true)!;
    object mapper = Activator.CreateInstance(netIdMapperType, AnyInst, null, new[] { nullPredicted }, null)!;
    object replayCtx = Activator.CreateInstance(replayContextType, AnyInst, null, new object?[] { null }, null)!;

    oopBaseCompType.GetField("NetworkIdMapper", AnyInst)!.SetValue(oopServerComp, mapper);
    oopBaseCompType.GetField("_replayContext", AnyInst)!.SetValue(oopServerComp, replayCtx);

    var (serverSessionEnt, _, _) = SpawnEntity(Array.Empty<Type>());
    AttachComponents(serverSessionEnt, (oopServerCompType, oopServerComp));

    object serverSession = RuntimeHelpers.GetUninitializedObject(sessionType);
    sessionType.GetProperty("SessionComponents", AnyInst)!.SetValue(serverSession, serverSessionEnt);
    if (sessionType.GetField("<Scene>k__BackingField", AnyInst) is { } sessSceneField)
        sessSceneField.SetValue(serverSession, scene);
    sessionCompBaseType.GetField("<Session>k__BackingField", AnyInst)?.SetValue(oopServerComp, serverSession);
    sessionCompBaseType.GetProperty("Session", AnyInst)?.SetValue(oopServerComp, serverSession);

    object serverIds = Activator.CreateInstance(sessionIdsType, AnyInst, null, new[] { serverSession, (object)true }, null)!;
    object clientIds = Activator.CreateInstance(sessionIdsType, AnyInst, null, new[] { serverSession, (object)false }, null)!;

    var getOrAssign = sessionIdsType.GetMethod("GetOrAssign", AnyInst)!;
    var tryGetById = sessionIdsType.GetMethod("TryGet", AnyInst, new[] { typeof(uint), entityType.MakeByRefType() })!;

    var (distantGrid, distantGridDEnt, _) = SpawnEntity(new[] { worldTransformType });
    object unbuiltStub = MakeStubEntity();

    // Client SessionIds must not allocate server IDs for un-replicated entities.
    uint clientUnrepId = (uint)getOrAssign.Invoke(clientIds, new[] { distantGrid })!;
    Check(clientUnrepId == 0, $"Client SessionIds.GetOrAssign on un-replicated entity must return 0, got {clientUnrepId}");

    // Server SessionIds must not allocate IDs for unbuilt stubs or dead entities.
    Check((uint)getOrAssign.Invoke(serverIds, new[] { unbuiltStub })! == 0, "Server SessionIds.GetOrAssign on stub must return 0");

    // Server SessionIds must allocate a non-zero NetworkId for a live distant grid and resolve it back via TryGet.
    uint assignedId = (uint)getOrAssign.Invoke(serverIds, new[] { distantGrid })!;
    Check(assignedId > 0, $"Expected Server SessionIds.GetOrAssign to allocate > 0 NetworkId for distant live grid, got {assignedId}");
    Check((uint)getOrAssign.Invoke(serverIds, new[] { distantGrid })! == assignedId, "Repeated GetOrAssign must return the same NetworkId");

    object?[] tryGetArgs = { assignedId, null };
    bool found = (bool)tryGetById.Invoke(serverIds, tryGetArgs)!;
    Check(found && ReferenceEquals(tryGetArgs[1], distantGrid), "SessionIds.TryGet(assignedId) must resolve the distant grid for Admin TeleportTo/EntityAction");

    // Subsequent transport replication must reuse the exact same NetworkId.
    object transportNetId = oopServerCompType.GetMethod("GetOrRegisterNetworkId", AnyInst)!
        .MakeGenericMethod(entityType)
        .Invoke(oopServerComp, new[] { distantGrid })!;
    ulong transportVal = (ulong)transportNetId.GetType().GetField("Value")!.GetValue(transportNetId)!;
    Check(transportVal == assignedId, $"Transport GetOrRegisterNetworkId must reuse {assignedId}, got {transportVal}");

    removeEntityMethod.Invoke(scene, new[] { distantGridDEnt });
    Console.WriteLine("[PASS] SessionIds.GetOrAssign allocates and resolves stable server NetworkIds for subset-culled distant grids.");
}

Console.WriteLine("ALL PLAYTEST SUBSET AND BUNDLE CHECKS PASSED.");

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
