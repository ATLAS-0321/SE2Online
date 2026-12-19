using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: ClientBatchParentUnrollChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var mpAsm = Assembly.Load("VRage.Multiplayer");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.client-batch-parent.spy")!;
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
    .Invoke(metadataMgr, new object[] { new[] { libraryAsm, coreAsm, dcsAsm, coreGameAsm } });

var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
var compositionDataType = dcsAsm.GetType("Keen.VRage.DCS.Components.CompositionData", true)!;
var entityAllocatorType = dcsAsm.GetType("Keen.VRage.DCS.Builders.EntityAllocator", true)!;
var defaultTagGeneric = dcsAsm.GetType("Keen.VRage.DCS.Components.DefaultTag`1", true)!;
var entityObType = dcsAsm.GetType("Keen.VRage.DCS.ObjectBuilders.EntityObjectBuilder", true)!;
var hierarchyCompType = coreGameAsm.GetType("Keen.VRage.Core.Game.Components.HierarchyComponent", true)!;
var hierarchyObType = coreGameAsm.GetType("Keen.VRage.Core.Game.Components.HierarchyComponentObjectBuilder", true)!;
var entityBundleType = coreGameAsm.GetType("Keen.VRage.Core.Game.Systems.EntityBundle", true)!;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var stringIdType = libraryAsm.GetType("Keen.VRage.Library.Utils.StringId", true)!;
var serializableEntityDataType = dcsAsm.GetType("Keen.VRage.DCS.Serialization.SerializableEntityData", true)!;

var networkIdType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.NetworkId", true)!;
var replayContextType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ReplayContext", true)!;
var replDataType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ServerToClientEntityReplicationData", true)!;

var ownIdsType = pluginAsm.GetType("Y51_SE2Online.Engine.OwnIds", true)!;
var ownHostType = pluginAsm.GetType("Y51_SE2Online.Engine.OwnHost", true)!;
var peerTransportType = pluginAsm.GetType("Y51_SE2Online.Engine.Y51PeerTransport", true)!;
var clientTransportType = pluginAsm.GetType("Y51_SE2Online.Engine.Y51ClientTransport", true)!;
var engineCodecType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.EngineCodec", true)!;

runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { dEntityType });

var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneCtorArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"ClientBatchParentTestScene" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneCtorArgs);

var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var removeEntityMethod = sceneType.GetMethod("RemoveEntity", AnyInst, new[] { dEntityType })!;

// CompositionData with HierarchyComponent vs without HierarchyComponent.
object emptyCompData = Activator.CreateInstance(compositionDataType, new object[] { 0 })!;
object hierarchyCompData = Activator.CreateInstance(compositionDataType, new object[] { 1 })!;
object defaultStringId = Activator.CreateInstance(stringIdType)!;
object hierarchyTag = defaultTagGeneric.MakeGenericType(hierarchyCompType)
    .GetMethod("Get", AnyStat, new[] { stringIdType })!
    .Invoke(null, new[] { defaultStringId })!;
int hierarchyTagId = (int)(stringIdType.GetField("ID", AnyInst)?.GetValue(hierarchyTag)
    ?? stringIdType.GetProperty("ID", AnyInst)!.GetValue(hierarchyTag)!);
((IDictionary)hierarchyCompData).Add(hierarchyTagId, 0);

object hierarchyComponentInstance = RuntimeHelpers.GetUninitializedObject(hierarchyCompType);
var immutableCreateMethod = typeof(ImmutableArray).GetMethods(BindingFlags.Public | BindingFlags.Static)
    .Single(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == m.GetGenericArguments()[0])
    .MakeGenericMethod(componentType);
object hierarchyComponentsArray = immutableCreateMethod.Invoke(null, new[] { hierarchyComponentInstance })!;
object emptyComponentsArray = typeof(ImmutableArray<>).MakeGenericType(componentType).GetField("Empty", AnyStat)!.GetValue(null)!;

object MakeStubEntity()
{
    return Activator.CreateInstance(entityType, AnyInst, null, Array.Empty<object>(), null)!;
}

(object Entity, object DEntity) SpawnLiveEntity(bool withHierarchy)
{
    object dCtx = addEntityTypes.Invoke(scene, new object[] { Array.Empty<Type>() })!;
    object dEnt = (dEntityCtxType.GetField("Entity", AnyInst)?.GetValue(dCtx) ?? dEntityCtxType.GetProperty("Entity", AnyInst)?.GetValue(dCtx))!;
    object ent = MakeStubEntity();
    entityType.GetProperty("Data", AnyInst)!.SetValue(ent, dCtx);
    entityType.GetProperty("CompositionData", AnyInst)!.SetValue(ent, withHierarchy ? hierarchyCompData : emptyCompData);
    entityType.GetField("Components", AnyInst)!.SetValue(ent, withHierarchy ? hierarchyComponentsArray : emptyComponentsArray);
    return (ent, dEnt);
}

object MakeNetworkId(ulong id) => Activator.CreateInstance(networkIdType, new object[] { id })!;

object MakeTransport(out object ownHost, out object ownIds, out object replayCtx)
{
    ownIds = Activator.CreateInstance(ownIdsType)!;
    var replayCtor = replayContextType.GetConstructors(AnyInst).First();
    object?[] replayArgs = replayCtor.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
    replayCtx = replayCtor.Invoke(replayArgs);

    ownHost = RuntimeHelpers.GetUninitializedObject(ownHostType);
    ownHostType.GetField("Ids", AnyInst)!.SetValue(ownHost, ownIds);
    ownHostType.GetField("Replay", AnyInst)!.SetValue(ownHost, replayCtx);

    object transport = RuntimeHelpers.GetUninitializedObject(clientTransportType);
    peerTransportType.GetField("Host", AnyInst)!.SetValue(transport, ownHost);
    peerTransportType.GetField("Name", AnyInst)!.SetValue(transport, "client-test");
    return transport;
}

object MakeFreshList()
{
    Type tupleType = typeof(ValueTuple<,>).MakeGenericType(typeof(object), networkIdType);
    return Activator.CreateInstance(typeof(List<>).MakeGenericType(tupleType))!;
}

void RegisterFresh(object ownHost, object ownIds, object freshList, object entity, ulong rawId)
{
    object netId = MakeNetworkId(rawId);
    ownIdsType.GetMethod("Add", AnyInst)!.Invoke(ownIds, new[] { entity, netId });
    ownHostType.GetMethod("MapToReplay", AnyInst)!.Invoke(ownHost, new[] { entity });
    Type tupleType = freshList.GetType().GetGenericArguments()[0];
    object tuple = Activator.CreateInstance(tupleType, new[] { entity, netId })!;
    freshList.GetType().GetMethod("Add")!.Invoke(freshList, new[] { tuple });
}

bool HasId(object ownIds, ulong rawId)
    => ownIdsType.GetMethod("TryGetObject", AnyInst)!.Invoke(ownIds, new[] { MakeNetworkId(rawId) }) != null;

bool HasReplayRemote(object replayCtx, object entity)
    => (bool)replayContextType.GetMethod("HasPairingRemote", AnyInst)!.Invoke(replayCtx, new[] { entity })!;

object MakeEntityOb(params object[] childEntityObs)
{
    object eob = Activator.CreateInstance(entityObType)!;
    if (childEntityObs.Length > 0)
    {
        object hob = Activator.CreateInstance(hierarchyObType)!;
        var childrenFieldOrProp = (MemberInfo?)hierarchyObType.GetField("Children", AnyInst) ?? hierarchyObType.GetProperty("Children", AnyInst)!;
        object? childrenList = childrenFieldOrProp switch
        {
            FieldInfo fi => fi.GetValue(hob),
            PropertyInfo pi => pi.GetValue(hob),
            _ => null
        };
        if (childrenList == null)
        {
            Type childrenListType = childrenFieldOrProp is FieldInfo fi2 ? fi2.FieldType : ((PropertyInfo)childrenFieldOrProp).PropertyType;
            childrenList = Activator.CreateInstance(childrenListType)!;
            if (childrenFieldOrProp is FieldInfo fi3) fi3.SetValue(hob, childrenList);
            else ((PropertyInfo)childrenFieldOrProp).SetValue(hob, childrenList);
        }
        var addChildMethod = childrenList.GetType().GetMethod("Add", new[] { typeof(Guid), entityObType })!;
        foreach (object c in childEntityObs) addChildMethod.Invoke(childrenList, new[] { Guid.NewGuid(), c });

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

void AddToReplData(object replData, object bundle, object entity, object eob, bool isRoot, object? parent = null, bool hasParentEntry = false)
{
    entityBundleType.GetMethod("Add", AnyInst, new[] { entityObType, entityType, typeof(bool) })!
        .Invoke(bundle, new[] { eob, entity, (object)isRoot });

    object entitiesInBatch = (replDataType.GetField("EntitiesInBatch", AnyInst)?.GetValue(replData)
        ?? replDataType.GetProperty("EntitiesInBatch", AnyInst)!.GetValue(replData))!;
    entitiesInBatch.GetType().GetMethod("Add")!.Invoke(entitiesInBatch, new[] { entity });

    IDictionary entityData = (IDictionary)(replDataType.GetField("EntityData", AnyInst)?.GetValue(replData)
        ?? replDataType.GetProperty("EntityData", AnyInst)!.GetValue(replData))!;
    entityData[entity] = Activator.CreateInstance(serializableEntityDataType, AnyInst, null, Array.Empty<object>(), null)
        ?? RuntimeHelpers.GetUninitializedObject(serializableEntityDataType);

    if (hasParentEntry)
    {
        IDictionary entityParents = (IDictionary)(replDataType.GetField("EntityParents", AnyInst)?.GetValue(replData)
            ?? replDataType.GetProperty("EntityParents", AnyInst)!.GetValue(replData))!;
        entityParents.Add(entity, parent);
    }
}

// =================================================================================================
// TEST 1: PruneOrphanEntityChildren prunes null, stub, dead (+ nested subtree), leaving, and
//         no-HierarchyComponent parents while preserving valid roots and valid parented children.
// =================================================================================================
{
    object transport = MakeTransport(out object host, out object ids, out object replay);
    object fresh = MakeFreshList();

    var (liveParent, _) = SpawnLiveEntity(withHierarchy: true);
    Check(entityType.GetMethods(AnyInst).Single(m => m.Name == "TryGet" && m.IsGenericMethodDefinition).MakeGenericMethod(hierarchyCompType).Invoke(liveParent, new[] { defaultStringId }) != null,
        "liveParent must expose HierarchyComponent via Entity.TryGet<HierarchyComponent>()");

    object unbuiltStubParent = MakeStubEntity();
    var (deadParent, deadParentDEnt) = SpawnLiveEntity(withHierarchy: true);
    removeEntityMethod.Invoke(scene, new[] { deadParentDEnt });

    var (leavingParent, _) = SpawnLiveEntity(withHierarchy: true);
    ownIdsType.GetMethod("Add", AnyInst)!.Invoke(ids, new[] { leavingParent, MakeNetworkId(5) });
    ownIdsType.GetMethod("BeginDestroy", AnyInst)!.MakeGenericMethod(entityType).Invoke(ids, new object[] { MakeNetworkId(5), false });
    Check((bool)ownIdsType.GetMethod("IsLeaving", AnyInst, new[] { typeof(object) })!.Invoke(ids, new[] { leavingParent })!,
        "leavingParent must be marked IsLeaving");

    var (noHierarchyParent, _) = SpawnLiveEntity(withHierarchy: false);

    object validRoot = MakeStubEntity();
    object validChild = MakeStubEntity();
    object nullParentChild = MakeStubEntity();
    object stubParentChild = MakeStubEntity();
    object deadParentChild = MakeStubEntity();
    object nestedOrphanChild = MakeStubEntity();
    object leavingParentChild = MakeStubEntity();
    object noHierarchyParentChild = MakeStubEntity();

    RegisterFresh(host, ids, fresh, validRoot, 10);
    RegisterFresh(host, ids, fresh, validChild, 11);
    RegisterFresh(host, ids, fresh, nullParentChild, 12);
    RegisterFresh(host, ids, fresh, stubParentChild, 13);
    RegisterFresh(host, ids, fresh, deadParentChild, 14);
    RegisterFresh(host, ids, fresh, nestedOrphanChild, 15);
    RegisterFresh(host, ids, fresh, leavingParentChild, 16);
    RegisterFresh(host, ids, fresh, noHierarchyParentChild, 17);

    object replData = Activator.CreateInstance(replDataType)!;
    object bundle = (replDataType.GetField("EntityBundle", AnyInst)?.GetValue(replData)
        ?? replDataType.GetProperty("EntityBundle", AnyInst)!.GetValue(replData))!;

    object nestedOb = MakeEntityOb();
    object deadParentChildOb = MakeEntityOb(nestedOb);

    AddToReplData(replData, bundle, validRoot, MakeEntityOb(), isRoot: true);
    AddToReplData(replData, bundle, validChild, MakeEntityOb(), isRoot: true, parent: liveParent, hasParentEntry: true);
    AddToReplData(replData, bundle, nullParentChild, MakeEntityOb(), isRoot: true, parent: null, hasParentEntry: true);
    AddToReplData(replData, bundle, stubParentChild, MakeEntityOb(), isRoot: true, parent: unbuiltStubParent, hasParentEntry: true);
    AddToReplData(replData, bundle, deadParentChild, deadParentChildOb, isRoot: true, parent: deadParent, hasParentEntry: true);
    AddToReplData(replData, bundle, nestedOrphanChild, nestedOb, isRoot: false);
    AddToReplData(replData, bundle, leavingParentChild, MakeEntityOb(), isRoot: true, parent: leavingParent, hasParentEntry: true);
    AddToReplData(replData, bundle, noHierarchyParentChild, MakeEntityOb(), isRoot: true, parent: noHierarchyParent, hasParentEntry: true);

    var pruneMethod = clientTransportType.GetMethod("PruneOrphanEntityChildren", AnyInst)!;
    int pruned = (int)pruneMethod.Invoke(transport, new[] { replData, fresh })!;
    Check(pruned == 6, $"Expected 6 pruned entities (5 orphan roots + 1 nested child), got {pruned}");

    int remainingRoots = (int)entityBundleType.GetProperty("Roots", AnyInst)!.GetValue(bundle)!;
    IList bundleEntities = (IList)entityBundleType.GetField("Entities", AnyInst)!.GetValue(bundle)!;
    Check(remainingRoots == 2, $"Expected 2 remaining bundle roots, got {remainingRoots}");
    Check(bundleEntities.Count == 2, $"Expected 2 remaining bundle entities, got {bundleEntities.Count}");
    Check(bundleEntities.Contains(validRoot) && bundleEntities.Contains(validChild), "Bundle must retain validRoot and validChild");

    IDictionary entityParents = (IDictionary)(replDataType.GetField("EntityParents", AnyInst)?.GetValue(replData)
        ?? replDataType.GetProperty("EntityParents", AnyInst)!.GetValue(replData))!;
    Check(entityParents.Count == 1 && ReferenceEquals(entityParents[validChild], liveParent), "EntityParents must retain only validChild -> liveParent");

    IDictionary entityData = (IDictionary)(replDataType.GetField("EntityData", AnyInst)?.GetValue(replData)
        ?? replDataType.GetProperty("EntityData", AnyInst)!.GetValue(replData))!;
    Check(entityData.Count == 2 && entityData.Contains(validRoot) && entityData.Contains(validChild), "EntityData must retain only validRoot and validChild");

    Check(HasId(ids, 10) && HasId(ids, 11), "OwnIds must retain validRoot (10) and validChild (11)");
    Check(HasReplayRemote(replay, validRoot) && HasReplayRemote(replay, validChild), "ReplayContext must retain validRoot and validChild");
    for (ulong orphanId = 12; orphanId <= 17; orphanId++)
        Check(!HasId(ids, orphanId), $"OwnIds must unpair pruned orphan id {orphanId}");
    foreach (object orphanEnt in new[] { nullParentChild, stubParentChild, deadParentChild, nestedOrphanChild, leavingParentChild, noHierarchyParentChild })
        Check(!HasReplayRemote(replay, orphanEnt), "ReplayContext must unpair every pruned orphan entity");
    Check(((ICollection)fresh).Count == 2, $"Expected fresh list to shrink to 2 valid stubs, got {((ICollection)fresh).Count}");
}

// =================================================================================================
// TEST 2: All-orphan batch clears bundle cleanly (Roots == 0 && Entities.Count == 0).
// =================================================================================================
{
    object transport = MakeTransport(out object host, out object ids, out object replay);
    object fresh = MakeFreshList();

    object orphanRoot = MakeStubEntity();
    object extraNonRoot = MakeStubEntity();
    RegisterFresh(host, ids, fresh, orphanRoot, 30);
    RegisterFresh(host, ids, fresh, extraNonRoot, 31);

    object replData = Activator.CreateInstance(replDataType)!;
    object bundle = (replDataType.GetField("EntityBundle", AnyInst)?.GetValue(replData)
        ?? replDataType.GetProperty("EntityBundle", AnyInst)!.GetValue(replData))!;

    AddToReplData(replData, bundle, orphanRoot, MakeEntityOb(), isRoot: true, parent: null, hasParentEntry: true);
    AddToReplData(replData, bundle, extraNonRoot, MakeEntityOb(), isRoot: false);

    var pruneMethod = clientTransportType.GetMethod("PruneOrphanEntityChildren", AnyInst)!;
    int pruned = (int)pruneMethod.Invoke(transport, new[] { replData, fresh })!;
    Check(pruned == 1, $"Expected 1 pruned orphan root, got {pruned}");

    int remainingRoots = (int)entityBundleType.GetProperty("Roots", AnyInst)!.GetValue(bundle)!;
    IList bundleEntities = (IList)entityBundleType.GetField("Entities", AnyInst)!.GetValue(bundle)!;
    Check(remainingRoots == 0 && bundleEntities.Count == 0, "All-orphan bundle must end with Roots == 0 and Entities.Count == 0");
    Check(!HasId(ids, 30) && !HasId(ids, 31), "All-orphan bundle must unpair all fresh stubs");
}

// =================================================================================================
// TEST 3: CleanupFreshObjects(fresh, stubsOnly: true) unpairs BOTH unbuilt stubs AND unrolled dead
//         entities (CompositionData != null, !Scene.IsEntityAlive) while keeping live entities.
// =================================================================================================
{
    object transport = MakeTransport(out object host, out object ids, out object replay);
    object fresh = MakeFreshList();

    var (liveEntity, _) = SpawnLiveEntity(withHierarchy: true);
    object unbuiltStub = MakeStubEntity();
    var (unrolledDeadEntity, unrolledDeadDEnt) = SpawnLiveEntity(withHierarchy: true);
    removeEntityMethod.Invoke(scene, new[] { unrolledDeadDEnt });

    var isStubMethod = entityAllocatorType.GetMethod("IsStub", AnyStat)!;
    var isDeadMethod = engineCodecType.GetMethod("IsDead", AnyStat)!;
    Check(!(bool)isStubMethod.Invoke(null, new[] { unrolledDeadEntity })!,
        "EntityAllocator.IsStub must be false on an unrolled dead entity whose CompositionData is still non-null");
    Check((bool)isDeadMethod.Invoke(null, new[] { unrolledDeadEntity })!,
        "EngineCodec.IsDead must be true on an unrolled dead entity removed from Scene");

    RegisterFresh(host, ids, fresh, liveEntity, 40);
    RegisterFresh(host, ids, fresh, unbuiltStub, 41);
    RegisterFresh(host, ids, fresh, unrolledDeadEntity, 42);

    var cleanupMethod = clientTransportType.GetMethod("CleanupFreshObjects", AnyInst)!;
    cleanupMethod.Invoke(transport, new object[] { fresh, true });

    Check(HasId(ids, 40) && HasReplayRemote(replay, liveEntity), "CleanupFreshObjects(stubsOnly: true) must preserve liveEntity (40)");
    Check(!HasId(ids, 41) && !HasReplayRemote(replay, unbuiltStub), "CleanupFreshObjects(stubsOnly: true) must unpair unbuiltStub (41)");
    Check(!HasId(ids, 42) && !HasReplayRemote(replay, unrolledDeadEntity), "CleanupFreshObjects(stubsOnly: true) must unpair unrolledDeadEntity (42)");
}

Console.WriteLine("ALL CLIENT BATCH PARENT AND UNROLL CHECKS PASSED.");

internal static unsafe class LinuxNativeMemoryShim
{
    private static readonly Dictionary<nint, nuint> Sizes = new();

    public static bool Allocate(ref nint __result, nuint size, nuint alignment)
    {
        nuint align = alignment < (nuint)sizeof(nint) ? (nuint)sizeof(nint) : alignment;
        if ((align & (align - 1)) != 0)
        {
            nuint p = 1;
            while (p < align) p <<= 1;
            align = p;
        }
        nuint allocSize = size == 0 ? align : size;
        void* ptr = NativeMemory.AlignedAlloc(allocSize, align);
        NativeMemory.Clear(ptr, allocSize);
        lock (Sizes) Sizes[(nint)ptr] = size;
        __result = (nint)ptr;
        return false;
    }

    public static bool Free(nint ptr)
    {
        if (ptr != 0)
        {
            lock (Sizes) Sizes.Remove(ptr);
            NativeMemory.AlignedFree((void*)ptr);
        }
        return false;
    }

    public static bool GetAllocationSize(ref nuint __result, nint ptr)
    {
        lock (Sizes) __result = Sizes.TryGetValue(ptr, out nuint s) ? s : 0;
        return false;
    }
}
