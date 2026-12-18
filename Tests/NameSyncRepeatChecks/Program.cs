using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: NameSyncRepeatChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var dcsAsm = Assembly.Load("VRage.DCS");
var mpAsm = Assembly.Load("VRage.Multiplayer");
var simAsm = Assembly.Load("Game2.Simulation");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
object harmony = Activator.CreateInstance(harmonyType, "se2online.namesync.checks")!;
var nameSyncType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.NameSync", true)!;
nameSyncType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { harmony });

var panelType = simAsm.GetType("Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.StreamedControlPanelSessionComponent", true)!;
var listModelType = simAsm.GetType("Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelListModel", true)!;
var gridModelBaseType = simAsm.GetType("Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelGridModel", true)!;
var gridModelServerType = simAsm.GetType("Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelGridModelServer", true)!;
var groupModelType = simAsm.GetType("Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelGroupModel", true)!;
var entityModelType = simAsm.GetType("Keen.Game2.Simulation.StreamedUI.Terminal.ControlPanel.ControlPanelEntityModel", true)!;
var gridGroupType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.GridGroup", true)!;
var cubeGridCompType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeGrids.CubeGridComponent", true)!;
var cubeGridGroupsCompType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeGridGroupsComponent", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
var compDataType = dcsAsm.GetType("Keen.VRage.DCS.Components.CompositionData", true)!;
var defaultTagOpen = dcsAsm.GetType("Keen.VRage.DCS.Components.DefaultTag`1", true)!;
var obsListOpen = libraryAsm.GetType("Keen.VRage.Library.Collections.ObservableList`1", true)!;
var entityIdType = mpAsm.GetType("Keen.VRage.Multiplayer.SecureIds.EntityId", true)!;

var immutableCreateArr = typeof(ImmutableArray)
    .GetMethods(BindingFlags.Public | BindingFlags.Static)
    .First(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsArray)
    .MakeGenericMethod(componentType);

// Construct a grid Entity carrying CubeGridComponent + CubeGridGroupsComponent so CreateEmptyGroupModel works cleanly.
object gridEntity = RuntimeHelpers.GetUninitializedObject(entityType);
object blockA = RuntimeHelpers.GetUninitializedObject(entityType);
object blockB = RuntimeHelpers.GetUninitializedObject(entityType);

object cubeGridComp = RuntimeHelpers.GetUninitializedObject(cubeGridCompType);
object cubeGridGroupsComp = RuntimeHelpers.GetUninitializedObject(cubeGridGroupsCompType);
componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(cubeGridComp, gridEntity);
componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(cubeGridGroupsComp, gridEntity);

Array compArr = Array.CreateInstance(componentType, 2);
compArr.SetValue(cubeGridComp, 0);
compArr.SetValue(cubeGridGroupsComp, 1);
entityType.GetField("Components", AnyInst)!.SetValue(gridEntity, immutableCreateArr.Invoke(null, new object[] { compArr })!);

int tagGrid = 41001, tagGroups = 41002;
defaultTagOpen.MakeGenericType(cubeGridCompType).GetField("InternalValue", AnyStat)!.SetValue(null, tagGrid);
defaultTagOpen.MakeGenericType(cubeGridGroupsCompType).GetField("InternalValue", AnyStat)!.SetValue(null, tagGroups);
object cd = Activator.CreateInstance(compDataType, 2)!;
((IDictionary)cd).Add(tagGrid, 0);
((IDictionary)cd).Add(tagGroups, 1);
entityType.GetProperty("CompositionData", AnyInst)!.SetValue(gridEntity, cd);

object NewObsList(Type itemType) => Activator.CreateInstance(obsListOpen.MakeGenericType(itemType))!;
object NewObsCollection(Type itemType) => Activator.CreateInstance(typeof(System.Collections.ObjectModel.ObservableCollection<>).MakeGenericType(itemType))!;

object? GetMember(Type type, object instance, string name)
{
    if (type.GetProperty(name, AnyInst) is { } prop) return prop.GetValue(instance);
    if (type.GetField(name, AnyInst) is { } field) return field.GetValue(instance);
    throw new MissingMemberException(type.FullName, name);
}

void SetMember(Type type, object instance, string name, object? value)
{
    if (type.GetProperty(name, AnyInst) is { CanWrite: true } prop) { prop.SetValue(instance, value); return; }
    if (type.GetField(name, AnyInst) is { } field) { field.SetValue(instance, value); return; }
    throw new MissingMemberException(type.FullName, name);
}

object MakeEntityId(ulong raw)
{
    object boxed = Activator.CreateInstance(entityIdType)!;
    var f = entityIdType.GetFields(AnyInst).FirstOrDefault();
    if (f != null)
    {
        object val = f.FieldType == typeof(Guid)
            ? new Guid((uint)raw, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
            : Convert.ChangeType(raw, f.FieldType);
        f.SetValue(boxed, val);
    }
    return boxed;
}

(object List, object GridModel, object BlockModelA, object BlockModelB) MakeViewer(ulong baseId)
{
    object list = RuntimeHelpers.GetUninitializedObject(listModelType);
    SetMember(listModelType, list, "Groups", NewObsCollection(groupModelType));

    object gm = RuntimeHelpers.GetUninitializedObject(gridModelServerType);
    gridModelServerType.GetField("<Grid>k__BackingField", AnyInst)!.SetValue(gm, cubeGridComp);
    SetMember(gridModelBaseType, gm, "RootGroups", NewObsList(groupModelType));

    object bmA = RuntimeHelpers.GetUninitializedObject(entityModelType);
    SetMember(entityModelType, bmA, "EntityId", MakeEntityId(baseId + 1));

    object bmB = RuntimeHelpers.GetUninitializedObject(entityModelType);
    SetMember(entityModelType, bmB, "EntityId", MakeEntityId(baseId + 2));

    return (list, gm, bmA, bmB);
}

var v1 = MakeViewer(100);
var v2 = MakeViewer(200);

object panel = RuntimeHelpers.GetUninitializedObject(panelType);
Type innerGridDictType = typeof(Dictionary<,>).MakeGenericType(entityType, gridModelBaseType);
Type outerModelsType = typeof(Dictionary<,>).MakeGenericType(listModelType, innerGridDictType);
Type innerBlockDictType = typeof(Dictionary<,>).MakeGenericType(entityType, entityModelType);
Type outerBlocksType = typeof(Dictionary<,>).MakeGenericType(listModelType, innerBlockDictType);

var modelsDict = (IDictionary)Activator.CreateInstance(outerModelsType)!;
var blocksDict = (IDictionary)Activator.CreateInstance(outerBlocksType)!;

foreach (var v in new[] { v1, v2 })
{
    var gd = (IDictionary)Activator.CreateInstance(innerGridDictType)!;
    gd.Add(gridEntity, v.GridModel);
    modelsDict.Add(v.List, gd);

    var bd = (IDictionary)Activator.CreateInstance(innerBlockDictType)!;
    bd.Add(blockA, v.BlockModelA);
    bd.Add(blockB, v.BlockModelB);
    blocksDict.Add(v.List, bd);
}

panelType.GetField("_models", AnyInst)!.SetValue(panel, modelsDict);
panelType.GetField("_blockModels", AnyInst)!.SetValue(panel, blocksDict);

object MakeGroup(string name, object? parent = null)
{
    object g = Activator.CreateInstance(gridGroupType)!;
    gridGroupType.GetProperty("DisplayName", AnyInst)!.SetValue(g, name);
    if (parent != null)
        gridGroupType.GetProperty("ParentGroup", AnyInst)!.SetValue(g, parent);
    return g;
}

object groupMain = MakeGroup("Main Thrusters");
object groupParent = MakeGroup("All Systems");

var onGroupAdded = panelType.GetMethod("OnGroupAdded", AnyInst)!;
var onGroupRemoved = panelType.GetMethod("OnGroupRemoved", AnyInst)!;
var onGroupMoved = panelType.GetMethod("OnGroupMoved", AnyInst)!;
var onBlockAdded = panelType.GetMethod("OnBlockAddedToGroup", AnyInst)!;
var onBlockRemoved = panelType.GetMethod("OnBlockRemovedFromGroup", AnyInst)!;

int CountOf(object collection) => ((ICollection)collection).Count;
IList AsList(object collection) => (IList)collection;

// 1. Two-viewer OnGroupAdded multicast (2 back-to-back calls per group): both viewers must have 1 group, not 2, and zero exceptions.
onGroupAdded.Invoke(panel, new[] { gridEntity, groupMain });
onGroupAdded.Invoke(panel, new[] { gridEntity, groupMain });

// Immediately adding a DIFFERENT group within 50 ms must NOT be suppressed.
onGroupAdded.Invoke(panel, new[] { gridEntity, groupParent });
onGroupAdded.Invoke(panel, new[] { gridEntity, groupParent });

foreach (var (label, v) in new[] { ("Viewer1", v1), ("Viewer2", v2) })
{
    object rootGroups = GetMember(gridModelBaseType, v.GridModel, "RootGroups")!;
    object listGroups = GetMember(listModelType, v.List, "Groups")!;
    Check(CountOf(rootGroups) == 2, $"{label}: expected 2 root groups after 2-viewer OnGroupAdded, got {CountOf(rootGroups)}");
    Check(CountOf(listGroups) == 2, $"{label}: expected 2 list groups after 2-viewer OnGroupAdded, got {CountOf(listGroups)}");
}
Console.WriteLine("[PASS] OnGroupAdded 2-viewer deduplication and distinct-group distinction verified.");

// 2. Two-viewer OnBlockAddedToGroup multicast (exact path of ValueTuple<string, Entity, Entity, GridGroup>):
// Add blockA (2 viewer callbacks) and immediately blockB (2 viewer callbacks) -> both blocks present once per viewer.
onBlockAdded.Invoke(panel, new[] { gridEntity, blockA, groupMain });
onBlockAdded.Invoke(panel, new[] { gridEntity, blockA, groupMain });
onBlockAdded.Invoke(panel, new[] { gridEntity, blockB, groupMain });
onBlockAdded.Invoke(panel, new[] { gridEntity, blockB, groupMain });

foreach (var (label, v) in new[] { ("Viewer1", v1), ("Viewer2", v2) })
{
    object rootGroups = GetMember(gridModelBaseType, v.GridModel, "RootGroups")!;
    object gmMain = AsList(rootGroups)[0]!;
    object blockIds = GetMember(groupModelType, gmMain, "BlockIds")!;
    Check(CountOf(blockIds) == 2, $"{label}: expected 2 BlockIds in groupMain after OnBlockAddedToGroup, got {CountOf(blockIds)}");
    Check(GetMember(entityModelType, v.BlockModelA, "GroupModel") == gmMain, $"{label}: blockA GroupModel not set");
    Check(GetMember(entityModelType, v.BlockModelB, "GroupModel") == gmMain, $"{label}: blockB GroupModel not set");
}
Console.WriteLine("[PASS] OnBlockAddedToGroup 2-viewer deduplication verified without EntryPointNotFoundException.");

// 3. Two-viewer OnBlockRemovedFromGroup multicast (exact crash stack from report dd66b660e48f07ecda8392ad, passing SkipOnReplicationFail<Entity>):
var skipFailEntityType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.FailureStrategies.SkipOnReplicationFail`1", true)!.MakeGenericType(entityType);
object wrappedBlockA = Activator.CreateInstance(skipFailEntityType, new[] { blockA })!;
onBlockRemoved.Invoke(panel, new[] { gridEntity, wrappedBlockA, groupMain });
onBlockRemoved.Invoke(panel, new[] { gridEntity, wrappedBlockA, groupMain });

foreach (var (label, v) in new[] { ("Viewer1", v1), ("Viewer2", v2) })
{
    object rootGroups = GetMember(gridModelBaseType, v.GridModel, "RootGroups")!;
    object gmMain = AsList(rootGroups)[0]!;
    object blockIds = GetMember(groupModelType, gmMain, "BlockIds")!;
    Check(CountOf(blockIds) == 1, $"{label}: expected 1 remaining BlockId after removing blockA, got {CountOf(blockIds)}");
    Check(GetMember(entityModelType, v.BlockModelA, "GroupModel") == null, $"{label}: blockA GroupModel must be cleared");
    Check(GetMember(entityModelType, v.BlockModelB, "GroupModel") == gmMain, $"{label}: blockB GroupModel must stay intact");
}
Console.WriteLine("[PASS] OnBlockRemovedFromGroup 2-viewer deduplication verified (report dd66b660e48f07ecda8392ad).");

// 4. Wait >60 ms, re-add blockA and remove it again to verify the 50 ms repeat window expires cleanly.
Thread.Sleep(65);
onBlockAdded.Invoke(panel, new[] { gridEntity, blockA, groupMain });
onBlockAdded.Invoke(panel, new[] { gridEntity, blockA, groupMain });
foreach (var (label, v) in new[] { ("Viewer1", v1), ("Viewer2", v2) })
{
    object rootGroups = GetMember(gridModelBaseType, v.GridModel, "RootGroups")!;
    object gmMain = AsList(rootGroups)[0]!;
    object blockIds = GetMember(groupModelType, gmMain, "BlockIds")!;
    Check(CountOf(blockIds) == 2, $"{label}: expected 2 BlockIds after window expiry re-add, got {CountOf(blockIds)}");
}

// 5. Two-viewer OnGroupMoved multicast (move groupMain under groupParent):
SetMember(gridGroupType, groupMain, "ParentGroup", groupParent);
onGroupMoved.Invoke(panel, new object?[] { gridEntity, groupMain, null });
onGroupMoved.Invoke(panel, new object?[] { gridEntity, groupMain, null });

foreach (var (label, v) in new[] { ("Viewer1", v1), ("Viewer2", v2) })
{
    object rootGroups = GetMember(gridModelBaseType, v.GridModel, "RootGroups")!;
    Check(CountOf(rootGroups) == 1, $"{label}: expected 1 root group after moving groupMain under groupParent, got {CountOf(rootGroups)}");
    object gmParent = AsList(rootGroups)[0]!;
    object subGroups = GetMember(groupModelType, gmParent, "SubGroups")!;
    Check(CountOf(subGroups) == 1, $"{label}: expected 1 subgroup under groupParent, got {CountOf(subGroups)}");
}
Console.WriteLine("[PASS] OnGroupMoved 2-viewer synchronization and deduplication verified.");

// 6. Two-viewer OnGroupRemoved multicast:
onGroupRemoved.Invoke(panel, new[] { gridEntity, groupMain });
onGroupRemoved.Invoke(panel, new[] { gridEntity, groupMain });

foreach (var (label, v) in new[] { ("Viewer1", v1), ("Viewer2", v2) })
{
    object rootGroups = GetMember(gridModelBaseType, v.GridModel, "RootGroups")!;
    object gmParent = AsList(rootGroups)[0]!;
    object subGroups = GetMember(groupModelType, gmParent, "SubGroups")!;
    object listGroups = GetMember(listModelType, v.List, "Groups")!;
    Check(CountOf(subGroups) == 0, $"{label}: expected 0 subgroups after OnGroupRemoved, got {CountOf(subGroups)}");
    Check(CountOf(listGroups) == 1, $"{label}: expected 1 remaining group in list.Groups, got {CountOf(listGroups)}");
}
Console.WriteLine("[PASS] OnGroupRemoved 2-viewer deduplication verified.");

Console.WriteLine("ALL NAMESYNC REPEAT CHECKS PASSED");
