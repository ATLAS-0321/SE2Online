using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: OctreeSplitGuardsChecks <Game2 directory> <Y51_SE2Online.dll>");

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
        && !new[] { "Editor", "Content", "Generator", "ShaderBuilder", "CodeAnalysis", "Native", "Windows", "Render12" }.Any(n.Contains))
    .Select(n => { try { return Assembly.Load(n!); } catch (BadImageFormatException) { return null; } })
    .Where(a => a != null)
    .Select(a => a!)
    .ToArray();

var libraryAsm = Assembly.Load("VRage.Library");
var coreAsm = Assembly.Load("VRage.Core");
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var dcsAsm = Assembly.Load("VRage.DCS");
var physicsAsm = Assembly.Load("VRage.Physics");
var simAsm = Assembly.Load("Game2.Simulation");
Assembly.Load("VRage.Platform.Windows");
Assembly.Load("VRage.Render12");
Assembly.Load("VRage.Voxels.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.octree-split-guards.spy")!;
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

// Initialize DefinitionManager singleton so BlockOctreeComponent.Init() succeeds cleanly.
var defMgrType = libraryAsm.GetType("Keen.VRage.Library.Definitions.DefinitionManager", true)!;
singletonGeneric.MakeGenericType(defMgrType).GetProperty("Instance")!.GetValue(null);

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
foreach (var methodName in new[] { "Info", "Warn", "WarnOnce" })
{
    foreach (var m in gameLogType.GetMethods(AnyInst).Where(m => m.Name == methodName))
        SpyPatch(m, typeof(LogSpy).GetMethod(nameof(LogSpy.Capture), AnyStat)!);
}

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardsHarmony = Activator.CreateInstance(harmonyType, "se2online.octree-split-guards.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardsHarmony });

var installInfo = LogSpy.Messages.FirstOrDefault(m => m.StartsWith("keen guards:", StringComparison.Ordinal) && m.Contains(" of ") && m.Contains(" installed"));
Console.WriteLine("Install log: " + (installInfo ?? "<missing>"));
Check(installInfo != null, "KeenGuards.Install did not log summary");
var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var octreeType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent", true)!;
var blockType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent", true)!;
var blockDefType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockDefinition", true)!;
var mountPointDataType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.MountPointsGroupData", true)!;
var consistencySvcType = simAsm.GetType("Keen.Game2.Simulation.GameSystems.GridConsistency.GridConsistencySessionComponent", true)!;
var consistencyObType = simAsm.GetType("Keen.Game2.Simulation.GameSystems.GridConsistency.GridConsistencyObjectBuilder", true)!;
var serverInfoType = octreeType.GetField("_serverInfoProvider", AnyInst)!.FieldType;
var detConfigType = octreeType.GetField("_deterministic", AnyInst)!.FieldType;
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var queryFlagsType = sceneType.GetNestedType("DataPointerQueryFlags", BindingFlags.Public | BindingFlags.NonPublic)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var relTransformType = coreAsm.GetType("Keen.VRage.Core.RelativeTransform", true)!;
var vec3iType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3I", true)!;
var vec3Type = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3", true)!;
var quatType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Quaternion", true)!;
var bboxiType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.BoundingBoxI", true)!;
var intOrientType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.IntegerOrientation", true)!;
var dirEnumType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Base6Directions+Direction", true)!;
var listDictGeneric = libraryAsm.GetType("Keen.VRage.Library.Collections.ListDictionary`2", true)!;
var listDictReaderGeneric = libraryAsm.GetType("Keen.VRage.Library.Collections.Readers.ListDictionaryReader`2", true)!;
var pooledListGeneric = libraryAsm.GetType("Keen.VRage.Library.Collections.PooledList`1", true)!;
var spanCreateMethod = typeof(MemoryMarshal).GetMethod("CreateReadOnlySpan", AnyStat)!;

// Patch Assert.True/False/Fail/NotNull to avoid native debugger traps on synthetic assertions in test 6.
var assertType = libraryAsm.GetType("Keen.VRage.Library.Diagnostics.Assert", true)!;
foreach (var m in assertType.GetMethods(AnyStat).Where(m => !m.IsGenericMethod && m.Name is "True" or "False" or "Fail" or "NotNull"))
    SpyPatch(m, typeof(LogSpy).GetMethod(nameof(LogSpy.SkipAssert), AnyStat)!);

// Verify patches exist on CollectDisconnectedBlocks, SplitDisconnectedBlocks, Remove.
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
foreach (var name in new[] { "CollectDisconnectedBlocks", "SplitDisconnectedBlocks", "Remove" })
{
    var method = octreeType.GetMethod(name, AnyInst)!;
    Check(getPatchInfo.Invoke(null, new object[] { method }) != null, $"Missing Harmony patch on BlockOctreeComponent.{name}");
}
Console.WriteLine("[PASS] 1. Harmony patches installed on CollectDisconnectedBlocks, SplitDisconnectedBlocks, and Remove");

// Scene setup for creating real Entity/DEntity with RelativeTransform data.
runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { dEntityType });
runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { relTransformType });
var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
object?[] sceneCtorArgs = sceneCtor.GetParameters().Select(p =>
    p.ParameterType == typeof(string) ? (object?)"OctreeTest" :
    p.HasDefaultValue ? p.DefaultValue :
    p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
    p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
object scene = sceneCtor.Invoke(sceneCtorArgs);
var addEntityTypes = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
var compositionDataType = entityType.GetProperty("CompositionData", AnyInst)!.PropertyType;
object dummyCompData = Activator.CreateInstance(compositionDataType, AnyInst, null, new object[] { 1 }, null)!;

object Vec3I(int x, int y, int z) => Activator.CreateInstance(vec3iType, x, y, z)!;
object BBoxI(int minX, int minY, int minZ, int maxX, int maxY, int maxZ)
    => Activator.CreateInstance(bboxiType, Vec3I(minX, minY, minZ), Vec3I(maxX, maxY, maxZ))!;

object MakeBlockDefinition(params (int minX, int minY, int minZ, int maxX, int maxY, int maxZ)[] cellBoxes)
{
    object def = RuntimeHelpers.GetUninitializedObject(blockDefType);
    var arr = Array.CreateInstance(bboxiType, cellBoxes.Length);
    int bMinX = int.MaxValue, bMinY = int.MaxValue, bMinZ = int.MaxValue;
    int bMaxX = int.MinValue, bMaxY = int.MinValue, bMaxZ = int.MinValue;
    for (int i = 0; i < cellBoxes.Length; i++)
    {
        var c = cellBoxes[i];
        arr.SetValue(BBoxI(c.minX, c.minY, c.minZ, c.maxX, c.maxY, c.maxZ), i);
        bMinX = Math.Min(bMinX, c.minX); bMinY = Math.Min(bMinY, c.minY); bMinZ = Math.Min(bMinZ, c.minZ);
        bMaxX = Math.Max(bMaxX, c.maxX); bMaxY = Math.Max(bMaxY, c.maxY); bMaxZ = Math.Max(bMaxZ, c.maxZ);
    }
    var immCreate = typeof(ImmutableArray).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsArray)
        .MakeGenericMethod(bboxiType);
    object immBoxes = immCreate.Invoke(null, new object[] { arr })!;
    blockDefType.GetProperty("OccupiedGridCellsGroups", AnyInst)!.SetValue(def, immBoxes);
    blockDefType.GetProperty("BoundingBox", AnyInst)!.SetValue(def, BBoxI(bMinX, bMinY, bMinZ, bMaxX, bMaxY, bMaxZ));

    // Populate MountPointsGroupsPerDirection on all 6 faces of each cell box so adjacent blocks connect cleanly.
    var ldType = listDictGeneric.MakeGenericType(dirEnumType, mountPointDataType);
    var ld = Activator.CreateInstance(ldType)!;
    var addLd = ldType.GetMethod("Add", new[] { dirEnumType, mountPointDataType })!;
    var mpBoxField = mountPointDataType.GetField("GroupBoundingBox", AnyInst)!;
    foreach (var dirVal in Enum.GetValues(dirEnumType))
    {
        for (int i = 0; i < cellBoxes.Length; i++)
        {
            var c = cellBoxes[i];
            object mp = Activator.CreateInstance(mountPointDataType)!;
            mpBoxField.SetValue(mp, BBoxI(c.minX, c.minY, c.minZ, c.maxX, c.maxY, c.maxZ));
            addLd.Invoke(ld, new[] { dirVal, mp });
        }
    }
    var ldrType = listDictReaderGeneric.MakeGenericType(dirEnumType, mountPointDataType);
    object ldr = Activator.CreateInstance(ldrType, ld)!;
    blockDefType.GetProperty("MountPointsGroupsPerDirection", AnyInst)!.SetValue(def, ldr);
    return def;
}

object MakeBlock(object def, int posX, int posY, int posZ)
{
    object ctx = addEntityTypes.Invoke(scene, new object[] { new[] { relTransformType } })!;
    object pos = Activator.CreateInstance(vec3Type, posX * 0.25f, posY * 0.25f, posZ * 0.25f)!;
    object identQuat = quatType.GetField("Identity", AnyStat)!.GetValue(null)!;
    object relTransform = Activator.CreateInstance(relTransformType, pos, identQuat)!;

    // Write RelativeTransform into the scene entity's data slot.
    var setMethod = dEntityCtxType.GetMethods(AnyInst).Single(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
        .MakeGenericMethod(relTransformType);
    setMethod.Invoke(ctx, new[] { relTransform });

    object ent = RuntimeHelpers.GetUninitializedObject(entityType);
    entityType.GetProperty("Data", AnyInst)!.SetValue(ent, ctx);
    entityType.GetProperty("CompositionData", AnyInst)!.SetValue(ent, dummyCompData);

    object block = RuntimeHelpers.GetUninitializedObject(blockType);
    var compBase = blockType.BaseType!.BaseType!; // Component
    compBase.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(block, ent);
    blockType.GetField("<Definition>k__BackingField", AnyInst)!.SetValue(block, def);

    var computeBounds = blockDefType.GetMethod("ComputeBlockBoundsAndRotation", AnyInst)!;
    object tuple = computeBounds.Invoke(def, new[] { relTransform })!;
    object aabb = tuple.GetType().GetField("Item1")!.GetValue(tuple)!;
    object orient = tuple.GetType().GetField("Item2")!.GetValue(tuple)!;
    blockType.GetProperty("AABB", AnyInst)!.SetValue(block, aabb);
    blockType.GetProperty("BlockOrientation", AnyInst)!.SetValue(block, orient);
    return block;
}

object MakeOctree()
{
    object octree = Activator.CreateInstance(octreeType, nonPublic: true)!;
    object det = RuntimeHelpers.GetUninitializedObject(detConfigType);
    octreeType.GetField("_deterministic", AnyInst)!.SetValue(octree, det);

    object serverInfo = Activator.CreateInstance(serverInfoType, new object[] { true })!;
    octreeType.GetField("_serverInfoProvider", AnyInst)!.SetValue(octree, serverInfo);

    object cOb = Activator.CreateInstance(consistencyObType)!;
    consistencyObType.GetField("AllowInitialGridSplitting", AnyInst)?.SetValue(cOb, true);
    consistencyObType.GetProperty("AllowInitialGridSplitting", AnyInst)?.SetValue(cOb, true);
    object cSvc = RuntimeHelpers.GetUninitializedObject(consistencySvcType);
    consistencySvcType.GetField("_settings", AnyInst)!.SetValue(cSvc, cOb);
    octreeType.GetField("_consistencyService", AnyInst)!.SetValue(octree, cSvc);

    // Mirror BlockOctreeComponent.Init() without requiring Singleton<DefinitionManager>.Instance.
    var nodeType = octreeType.GetField("_emptyLeafNode", AnyInst)!.FieldType;
    var emptyLeaf = nodeType.GetMethod("CreateEmptyLeaf", AnyStat)!.Invoke(null, null)!;
    octreeType.GetProperty("Boundary", AnyInst)!.SetValue(octree, BBoxI(-4, -4, -4, 3, 3, 3));
    octreeType.GetField("_emptyLeafNode", AnyInst)!.SetValue(octree, emptyLeaf);
    var nodesType = octreeType.GetField("_nodes", AnyInst)!.FieldType;
    object nodes = Activator.CreateInstance(nodesType, new object?[] { 16, emptyLeaf, true })!;
    var allocMethod = nodesType.GetMethods(AnyInst).Single(m => m.Name == "Allocate" && m.GetParameters().Length == 1);
    allocMethod.Invoke(nodes, new[] { emptyLeaf });
    octreeType.GetField("_nodes", AnyInst)!.SetValue(octree, nodes);
    var cubeBlocksType = octreeType.GetField("_cubeBlocks", AnyInst)!.FieldType;
    octreeType.GetField("_cubeBlocks", AnyInst)!.SetValue(octree, Activator.CreateInstance(cubeBlocksType, new object?[] { 16, null, true })!);
    return octree;
}

void InsertBlocks(object octree, params object[] blocks)
{
    var insertHelper = typeof(SpanInvoker).GetMethod(nameof(SpanInvoker.CallInsertRange), AnyStat)!.MakeGenericMethod(blockType);
    insertHelper.Invoke(null, new object[] { octree, blocks });
}

void RemoveBlocks(object octree, params object[] blocks)
{
    var removeHelper = typeof(SpanInvoker).GetMethod(nameof(SpanInvoker.CallRemove), AnyStat)!.MakeGenericMethod(blockType);
    removeHelper.Invoke(null, new object[] { octree, blocks });
}

int GetSplitCacheCount(object octree)
{
    object cache = octreeType.GetField("_blocksToSplitCache", AnyInst)!.GetValue(octree)!;
    return (int)cache.GetType().GetProperty("Count", AnyInst)!.GetValue(cache)!;
}

int GetDisconnectedGroupCount(object octree)
{
    object uf = octreeType.GetField("_disconnectedGroups", AnyInst)!.GetValue(octree)!;
    return (int)uf.GetType().GetProperty("GroupCount", AnyInst)!.GetValue(uf)!;
}

var updateConsistency = octreeType.GetMethod("UpdateGridConsistency", AnyInst)!;
var splitDisconnected = octreeType.GetMethod("SplitDisconnectedBlocks", AnyInst)!;

object unitDef = MakeBlockDefinition((0, 0, 0, 0, 0, 0));
// Multi-part block with 2 disjoint OccupiedGridCellsGroups occupying non-face-adjacent octree leaves (diagonal offset).
object disjointDef = MakeBlockDefinition((0, 0, 0, 0, 0, 0), (2, 2, 0, 2, 2, 0));

// ---------------------------------------------------------------------------
// Test 2: Single multi-part block with 2 disjoint cell groups must NOT self-split!
// ---------------------------------------------------------------------------
{
    object octree = MakeOctree();
    object bDisjoint = MakeBlock(disjointDef, 0, 0, 0);
    InsertBlocks(octree, bDisjoint);
    updateConsistency.Invoke(octree, new object[] { false, false });

    int ufGroups = GetDisconnectedGroupCount(octree);
    int splitSets = GetSplitCacheCount(octree);
    Check(ufGroups == 2, $"Expected Keen union-find to detect 2 octree groups for disjoint block, got {ufGroups}");
    Check(splitSets == 0, $"Single multi-part block must produce 0 split groups (was {splitSets})");
    Console.WriteLine($"[PASS] 2. Single disjoint multi-part block: Keen GroupCount={ufGroups}, guard cancelled self-split (splitSets={splitSets})");
}

// ---------------------------------------------------------------------------
// Test 3: Connected ship + multi-part block attached by 1 box only must NOT split!
// ---------------------------------------------------------------------------
{
    object octree = MakeOctree();
    object s1 = MakeBlock(unitDef, -2, 0, 0);
    object s2 = MakeBlock(unitDef, -1, 0, 0);
    object bDisjoint = MakeBlock(disjointDef, 0, 0, 0); // Box0 at [0,0,0] touches s2; Box1 at [2,0,0] floats
    InsertBlocks(octree, s1, s2, bDisjoint);
    updateConsistency.Invoke(octree, new object[] { false, false });

    int ufGroups = GetDisconnectedGroupCount(octree);
    int splitSets = GetSplitCacheCount(octree);
    Check(ufGroups == 2, $"Expected Keen union-find GroupCount=2, got {ufGroups}");
    Check(splitSets == 0, $"Ship + attached multi-part block must produce 0 split groups (was {splitSets})");
    Console.WriteLine($"[PASS] 3. Ship + attached multi-part block: Keen GroupCount={ufGroups}, guard merged shared block (splitSets={splitSets})");
}

// ---------------------------------------------------------------------------
// Test 4: Genuine 2-piece split where detached half also contains a multi-part block!
// ---------------------------------------------------------------------------
{
    object octree = MakeOctree();
    object s1 = MakeBlock(unitDef, -3, 0, 0);
    object s2 = MakeBlock(unitDef, -2, 0, 0);
    object s3 = MakeBlock(unitDef, -1, 0, 0);
    object d1 = MakeBlock(unitDef, 4, 0, 0);
    object dDisjoint = MakeBlock(disjointDef, 5, 0, 0); // Box0 at [5,0,0] touches d1; Box1 at [7,0,0] floats
    InsertBlocks(octree, s1, s2, s3, d1, dDisjoint);
    updateConsistency.Invoke(octree, new object[] { false, false });

    int ufGroups = GetDisconnectedGroupCount(octree);
    int splitSets = GetSplitCacheCount(octree);
    Check(ufGroups == 3, $"Expected Keen union-find GroupCount=3 (ship + d1/box0 + box1), got {ufGroups}");
    Check(splitSets == 1, $"Expected exactly 1 merged split batch for detached half, got {splitSets}");

    object cache = octreeType.GetField("_blocksToSplitCache", AnyInst)!.GetValue(octree)!;
    var itemProp = cache.GetType().GetProperty("Item", AnyInst)!;
    var firstSet = (System.Collections.IEnumerable)itemProp.GetValue(cache, new object[] { 0 })!;
    var blocksInSplit = firstSet.Cast<object>().ToList();
    Check(blocksInSplit.Count == 2, $"Expected detached split batch to contain 2 blocks, got {blocksInSplit.Count}");
    Check(blocksInSplit.Contains(d1) && blocksInSplit.Contains(dDisjoint), "Detached split batch must contain exactly {d1, dDisjoint}");
    Console.WriteLine($"[PASS] 4. Genuine 2-piece split with multi-part block: Keen GroupCount={ufGroups} -> merged into 1 clean split batch of 2 blocks");
}

// ---------------------------------------------------------------------------
// Test 5: Standard healthy vanilla 2-piece split remains completely intact!
// ---------------------------------------------------------------------------
{
    object octree = MakeOctree();
    object s1 = MakeBlock(unitDef, -2, 0, 0);
    object s2 = MakeBlock(unitDef, -1, 0, 0);
    object d1 = MakeBlock(unitDef, 4, 0, 0);
    InsertBlocks(octree, s1, s2, d1);
    updateConsistency.Invoke(octree, new object[] { false, false });

    int splitSets = GetSplitCacheCount(octree);
    Check(splitSets == 1, $"Expected 1 split batch for standard 2-piece split, got {splitSets}");
    object cache = octreeType.GetField("_blocksToSplitCache", AnyInst)!.GetValue(octree)!;
    var firstSet = ((System.Collections.IEnumerable)cache.GetType().GetProperty("Item", AnyInst)!.GetValue(cache, new object[] { 0 })!).Cast<object>().ToList();
    Check(firstSet.Count == 1 && ReferenceEquals(firstSet[0], d1), "Standard split batch must contain only {d1}");
    Console.WriteLine("[PASS] 5. Standard healthy 2-piece split preserved untouched");
}

// ---------------------------------------------------------------------------
// Test 6: SplitDisconnectedBlocks prefix guards (all-blocks split & recursion cap & depth unwind)
// ---------------------------------------------------------------------------
{
    object octree = MakeOctree();
    object b1 = MakeBlock(unitDef, 0, 0, 0);
    object b2 = MakeBlock(unitDef, 1, 0, 0);
    InsertBlocks(octree, b1, b2);

    var hashSetType = typeof(HashSet<>).MakeGenericType(blockType);
    var plType = pooledListGeneric.MakeGenericType(hashSetType);

    // 6a: Attempting to split ALL blocks of the grid must be cancelled without invoking BeforeSplitGrid.
    object batchAll = Activator.CreateInstance(plType)!;
    object hsAll = Activator.CreateInstance(hashSetType)!;
    hashSetType.GetMethod("Add")!.Invoke(hsAll, new[] { b1 });
    hashSetType.GetMethod("Add")!.Invoke(hsAll, new[] { b2 });
    plType.GetMethod("Add")!.Invoke(batchAll, new[] { hsAll });
    splitDisconnected.Invoke(octree, new[] { batchAll });
    int remainingAll = (int)plType.GetProperty("Count", AnyInst)!.GetValue(batchAll)!;
    Check(remainingAll == 0, $"All-blocks split must be cleared, got {remainingAll}");
    Check((int)octreeType.GetProperty("CubeBlockCount", AnyInst)!.GetValue(octree)! == 2, "Blocks must remain in octree after cancelled all-blocks split");

    // 6b: Recursion depth cap aborts split cleanly when _splitRecursionDepth >= MaxSplitRecursionDepth.
    var depthField = keenGuardsType.GetField("_splitRecursionDepth", AnyStat)!;
    depthField.SetValue(null, 32);
    try
    {
        object batchOne = Activator.CreateInstance(plType)!;
        object hsOne = Activator.CreateInstance(hashSetType)!;
        hashSetType.GetMethod("Add")!.Invoke(hsOne, new[] { b1 });
        plType.GetMethod("Add")!.Invoke(batchOne, new[] { hsOne });
        splitDisconnected.Invoke(octree, new[] { batchOne });
        int remainingDepth = (int)plType.GetProperty("Count", AnyInst)!.GetValue(batchOne)!;
        Check(remainingDepth == 0, $"Depth-capped split must be cleared, got {remainingDepth}");
        Check((int)depthField.GetValue(null)! == 32, "Depth counter must not change when aborted at cap");
    }
    finally
    {
        depthField.SetValue(null, 0);
    }

    // 6c: Even if SplitDisconnectedBlocks throws internally (e.g., null Entity in synthetic octree), finalizer resets depth to 0!
    object batchThrow = Activator.CreateInstance(plType)!;
    object hsThrow = Activator.CreateInstance(hashSetType)!;
    hashSetType.GetMethod("Add")!.Invoke(hsThrow, new[] { b1 });
    plType.GetMethod("Add")!.Invoke(batchThrow, new[] { hsThrow });
    bool threw = false;
    try
    {
        splitDisconnected.Invoke(octree, new[] { batchThrow });
    }
    catch (TargetInvocationException)
    {
        threw = true;
    }
    Check(threw, "Expected synthetic SplitDisconnectedBlocks without Entity to throw in BeforeSplitGrid");
    Check((int)depthField.GetValue(null)! == 0, $"_splitRecursionDepth must unwind to 0 after exception, got {depthField.GetValue(null)}");
    Console.WriteLine("[PASS] 6. SplitDisconnectedBlocks prefix guards (all-blocks cancel, recursion depth cap, exception unwind)");
}

// ---------------------------------------------------------------------------
// Test 7: OctreeRemoveFinalizer suppresses mismatched empty-leaf Remove and frees unreferenced slot!
// ---------------------------------------------------------------------------
{
    object octree = MakeOctree();
    object b1 = MakeBlock(unitDef, 0, 0, 0);
    InsertBlocks(octree, b1);
    Check((int)octreeType.GetProperty("CubeBlockCount", AnyInst)!.GetValue(octree)! == 1, "Expected 1 block before mismatch removal");

    // Clear root node children to empty leaves while leaving b1 allocated in _cubeBlocks (simulates overwritten/empty leaf).
    object nodesFreeList = octreeType.GetField("_nodes", AnyInst)!.GetValue(octree)!;
    object emptyLeaf = octreeType.GetField("_emptyLeafNode", AnyInst)!.GetValue(octree)!;
    int usedLen = (int)nodesFreeList.GetType().GetProperty("UsedLength", AnyInst)!.GetValue(nodesFreeList)!;
    Array backingNodes = (Array)nodesFreeList.GetType().GetField("_list", AnyInst)!.GetValue(nodesFreeList)!;
    for (int i = 1; i < usedLen; i++)
        backingNodes.SetValue(emptyLeaf, i);

    // Calling Remove([b1]) now hits empty leaves (OperationData == 0 -> Block = -1 -> ArgumentOutOfRangeException).
    RemoveBlocks(octree, b1);
    int afterCount = (int)octreeType.GetProperty("CubeBlockCount", AnyInst)!.GetValue(octree)!;
    Check(afterCount == 0, $"OctreeRemoveFinalizer must suppress ArgumentOutOfRangeException and free unreferenced slot (CubeBlockCount={afterCount})");

    // Now test conservative protection: if a block's slot IS still referenced by a live leaf elsewhere, it must NOT be freed.
    object octree2 = MakeOctree();
    object bKeep = MakeBlock(disjointDef, 0, 0, 0); // leaves at [0,0,0] and [2,0,0]
    InsertBlocks(octree2, bKeep);
    // Wipe only cell [2,0,0] by overwriting just that leaf? Simpler: call CleanupUnreferencedOctreeBlock directly while live leaf exists!
    keenGuardsType.GetMethod("CleanupUnreferencedOctreeBlock", AnyStat)!.Invoke(null, new[] { octree2, bKeep });
    int keptCount = (int)octreeType.GetProperty("CubeBlockCount", AnyInst)!.GetValue(octree2)!;
    Check(keptCount == 1, $"Block still referenced by live octree leaf must NOT be freed (CubeBlockCount={keptCount})");
    Console.WriteLine("[PASS] 7. OctreeRemoveFinalizer suppresses mismatched Remove, frees unreferenced slot, preserves referenced slots");
}

Console.WriteLine("ALL OCTREE SPLIT GUARD CHECKS PASSED!");

static class SpanInvoker
{
    public static void CallInsertRange<T>(object octree, object[] blocks)
    {
        T[] typed = new T[blocks.Length];
        for (int i = 0; i < blocks.Length; i++) typed[i] = (T)blocks[i];
        var method = octree.GetType().GetMethod("InsertRange", BindingFlags.Public | BindingFlags.Instance)!;
        var del = (Action<ReadOnlySpan<T>>)Delegate.CreateDelegate(typeof(Action<ReadOnlySpan<T>>), octree, method);
        del(typed);
    }

    public static void CallRemove<T>(object octree, object[] blocks)
    {
        T[] typed = new T[blocks.Length];
        for (int i = 0; i < blocks.Length; i++) typed[i] = (T)blocks[i];
        var method = octree.GetType().GetMethod("Remove", BindingFlags.Public | BindingFlags.Instance)!;
        var del = (Action<ReadOnlySpan<T>>)Delegate.CreateDelegate(typeof(Action<ReadOnlySpan<T>>), octree, method);
        del(typed);
    }
}

static class LogSpy
{
    public static readonly List<string> Messages = new();

    public static bool Capture(object[] __args)
    {
        if (__args.Length > 0 && __args[^1] is string s) Messages.Add(s);
        return false;
    }

    public static bool SkipNativeInit() => false;
    public static bool SkipAssert() => false;
}

public static unsafe class LinuxNativeMemoryShim
{
    public static bool Allocate(nuint size, nuint alignment, out nint __result)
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
