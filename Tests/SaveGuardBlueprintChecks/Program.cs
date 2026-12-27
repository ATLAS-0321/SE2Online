using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: SaveGuardBlueprintChecks <Game2 directory> <Y51_SE2Online.dll>");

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

var coreAsm = Assembly.Load("VRage.Core");
var dcsAsm = Assembly.Load("VRage.DCS");
var simAsm = Assembly.Load("Game2.Simulation");
var clientAsm = Assembly.Load("Game2.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.saveguard-bp.spy")!;
void SpyPatch(MethodBase target, MethodInfo prefix)
{
    object hm = Activator.CreateInstance(harmonyMethodType, prefix)!;
    harmonyType.GetMethod("Patch", new[] { typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType })!
        .Invoke(spyHarmony, new object?[] { target, hm, null, null, null });
}

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

var saveGuardType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.SaveGuard", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.saveguard-bp.test")!;
saveGuardType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var serializerOpen = simAsm.GetType("Keen.Game2.Simulation.RuntimeSystems.Serialization.EntityContainerSerializer`1", true)!;
var metaTypes = new[]
{
    coreAsm.GetType("Keen.VRage.Core.Worlds.WorldSessionSaveGameMetaData", true)!,
    clientAsm.GetType("Keen.Game2.Client.GameSystems.Blueprints.BlueprintMetadata", true)!,
    simAsm.GetType("Keen.Game2.Simulation.GameSystems.ManagedAreas.ManagedWorldAreaMetadata", true)!,
    simAsm.GetType("Keen.Game2.Simulation.GameSystems.Encounters.EncounterMetadata", true)!
};

var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
var throwMethods = new List<MethodInfo>();
foreach (var mt in metaTypes)
{
    var closed = serializerOpen.MakeGenericType(mt);
    var tm = closed.GetMethod("ThrowInvalidEntities", AnyInst | AnyStat)!;
    Check(getPatchInfo.Invoke(null, new object[] { tm }) != null, $"SaveGuard missing patch on EntityContainerSerializer<{mt.Name}>.ThrowInvalidEntities");
    throwMethods.Add(tm);
}
Console.WriteLine("[PASS] 1. SaveGuard.Install patched ThrowInvalidEntities on WorldSessionSaveGameMetaData, BlueprintMetadata, ManagedWorldAreaMetadata, and EncounterMetadata");

var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
object deadEnt = RuntimeHelpers.GetUninitializedObject(entityType);
var emptyComps = typeof(ImmutableArray).GetMethods(BindingFlags.Public | BindingFlags.Static)
    .Single(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
    .MakeGenericMethod(componentType).Invoke(null, null)!;
entityType.GetField("Components", AnyInst)!.SetValue(deadEnt, emptyComps);

var listEntityType = typeof(List<>).MakeGenericType(entityType);
object invalidList = Activator.CreateInstance(listEntityType)!;
listEntityType.GetMethod("Add")!.Invoke(invalidList, new[] { deadEnt });

var bpSerializerType = serializerOpen.MakeGenericType(metaTypes[1]);
MethodInfo bpThrow = throwMethods[1];
object? bpInstance = bpThrow.IsStatic ? null : RuntimeHelpers.GetUninitializedObject(bpSerializerType);
object?[] invokeArgs = bpThrow.GetParameters().Length == 1
    ? new[] { invalidList }
    : bpThrow.GetParameters().Select(p => p.ParameterType.IsAssignableFrom(listEntityType) ? invalidList : (p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)).ToArray();

// Case A: Offline (MpPlugin.Online == false) -> original ThrowInvalidEntities still throws!
var mpPluginType = pluginAsm.GetType("Y51_SE2Online.MpPlugin", true)!;
Check(!(bool)mpPluginType.GetProperty("Online", AnyStat)!.GetValue(null)!, "Expected MpPlugin.Online == false initially");
bool threwOffline = false;
try
{
    bpThrow.Invoke(bpInstance, invokeArgs);
}
catch (TargetInvocationException tie) when (tie.InnerException != null && tie.InnerException.Message.Contains("Serializing dead Entities"))
{
    threwOffline = true;
}
Check(threwOffline, "Offline BlueprintMetadata.ThrowInvalidEntities should still throw vanilla exception");
Console.WriteLine("[PASS] 2. Offline BlueprintMetadata serialization still enforces vanilla ThrowInvalidEntities");

// Case B: Online session (MpPlugin.Online == true) -> suppressed and logged!
var dedicatedRuntimeType = pluginAsm.GetType("Y51_SE2Online.Dedicated.DedicatedRuntime", true)!;
var requestedProp = dedicatedRuntimeType.GetProperty("Requested", AnyStat);
if (requestedProp?.GetSetMethod(true) != null)
{
    requestedProp.GetSetMethod(true)!.Invoke(null, new object[] { true });
}
else
{
    var reqField = dedicatedRuntimeType.GetFields(AnyStat).First(f => f.FieldType == typeof(bool));
    reqField.SetValue(null, true);
}
Check((bool)mpPluginType.GetProperty("Online", AnyStat)!.GetValue(null)!, "Expected MpPlugin.Online == true");

foreach (var tm in throwMethods)
{
    object? inst = tm.IsStatic ? null : RuntimeHelpers.GetUninitializedObject(tm.DeclaringType!);
    tm.Invoke(inst, invokeArgs);
}
Check(LogSpy.Messages.Any(m => m.Contains("the world was saved without")), "Expected SaveGuard warning log when online");
Console.WriteLine("[PASS] 3. Online BlueprintMetadata / ManagedWorldAreaMetadata / EncounterMetadata dead-entity throws are suppressed and logged");

Console.WriteLine("ALL SAVE GUARD BLUEPRINT CHECKS PASSED.");

internal static class LogSpy
{
    public static readonly List<string> Messages = new();
    public static bool CaptureWarn(string message) { Messages.Add("WARN: " + message); return false; }
}
