using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: ContractAbandonChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", true)!;
var singletonType = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", true)!.MakeGenericType(metadataMgrType);
var metadataMgr = singletonType.GetProperty("Instance", AnyStat)!.GetValue(null)!;
metadataMgrType.GetMethod("PushContext", new[] { typeof(IEnumerable<Assembly>) })!
    .Invoke(metadataMgr, new object[] { new[] { libraryAsm, coreAsm, dcsAsm, coreGameAsm, simAsm } });

var contractSessionType = simAsm.GetType("Keen.Game2.Simulation.GameSystems.Encounters.ContractSessionComponent", true)!;
var contractIdType = simAsm.GetType("Keen.Game2.Simulation.GameSystems.Encounters.ContractId", true)!;
var localContractType = contractSessionType.GetNestedType("LocalContract", BindingFlags.NonPublic)!;
var iTimerType = coreGameAsm.GetType("Keen.VRage.Core.Game.GameSystems.GameTimes.ITimer", true)!;
var keenTcsType = libraryAsm.GetType("Keen.VRage.Library.Threading.TaskCompletionSource", true)!;

var tryRemoveEndless = contractSessionType.GetMethod("TryRemoveEndlessContract", AnyInst, new[] { contractIdType })!;
var deleteContract = contractSessionType.GetMethod("DeleteContract", AnyInst, new[] { localContractType })!;
var contractsField = contractSessionType.GetField("_contracts", AnyInst)!;
var pendingRemovalField = contractSessionType.GetField("_contractPendingRemoval", AnyInst)!;
var timerField = contractSessionType.GetField("_timer", AnyInst)!;

object MakeContractId(ulong raw)
{
    object boxed = Activator.CreateInstance(contractIdType)!;
    foreach (var f in contractIdType.GetFields(AnyInst))
    {
        if (f.FieldType == typeof(ulong)) { f.SetValue(boxed, raw); break; }
        if (f.FieldType == typeof(long)) { f.SetValue(boxed, (long)raw); break; }
        if (f.FieldType == typeof(int)) { f.SetValue(boxed, (int)raw); break; }
    }
    return boxed;
}

object MakeEndlessLocalContract(object contractId, bool endless)
{
    object local = RuntimeHelpers.GetUninitializedObject(localContractType);
    var offloadedField = localContractType.GetField("Contract", AnyInst)!;
    object offloaded = Activator.CreateInstance(offloadedField.FieldType) ?? RuntimeHelpers.GetUninitializedObject(offloadedField.FieldType);
    var innerContractField = offloadedField.FieldType.GetField("Contract", AnyInst)!;
    object innerContract = Activator.CreateInstance(innerContractField.FieldType) ?? RuntimeHelpers.GetUninitializedObject(innerContractField.FieldType);

    void SetMember(object target, string memberName, object val)
    {
        var t = target.GetType();
        var prop = t.GetProperty(memberName, AnyInst);
        if (prop?.CanWrite == true) { prop.SetValue(target, val); return; }
        var fld = t.GetField(memberName, AnyInst) ?? t.GetField($"<{memberName}>k__BackingField", AnyInst);
        Check(fld != null, $"Could not find member {memberName} on {t.FullName}");
        fld!.SetValue(target, val);
    }

    SetMember(innerContract, "Id", contractId);
    SetMember(innerContract, "Endless", endless);
    SetMember(offloaded, "Contract", innerContract);
    offloadedField.SetValue(local, offloaded);
    return local;
}

object MakePendingKeenTask()
{
    var tcs = Activator.CreateInstance(keenTcsType, "ContractAbandonChecks.Delay")!;
    return keenTcsType.GetProperty("Task", AnyInst)!.GetValue(tcs)!;
}

int delayCalls = 0;
MethodInfo createProxy = typeof(DispatchProxy).GetMethods(BindingFlags.Public | BindingFlags.Static)
    .Single(m => m.Name == "Create" && m.GetGenericArguments().Length == 2)
    .MakeGenericMethod(iTimerType, typeof(TimerProxy));
var timerProxy = (TimerProxy)createProxy.Invoke(null, null)!;
timerProxy.OnDelay = () =>
{
    delayCalls++;
    return (MakePendingKeenTask(), new DummyDisposable());
};

object BuildComponent(params (object Id, object Local)[] listed)
{
    object comp = RuntimeHelpers.GetUninitializedObject(contractSessionType);
    var contractsDict = (IDictionary)Activator.CreateInstance(contractsField.FieldType)!;
    foreach (var (id, loc) in listed) contractsDict.Add(id, loc);
    contractsField.SetValue(comp, contractsDict);
    pendingRemovalField.SetValue(comp, Activator.CreateInstance(pendingRemovalField.FieldType)!);
    timerField.SetValue(comp, timerProxy);
    return comp;
}

var id1 = MakeContractId(101);
var id2 = MakeContractId(202);
var local1 = MakeEndlessLocalContract(id1, endless: true);
var local2 = MakeEndlessLocalContract(id2, endless: true);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.contract-abandon.spy")!;
var defaultExHandler = libraryAsm.GetType("Keen.VRage.Library.Threading.DefaultExceptionHandler", true)!
    .GetMethod("HandleException", AnyInst, new[] { typeof(Exception) })!;
object spyPrefix = Activator.CreateInstance(harmonyMethodType,
    typeof(ExceptionCapture).GetMethod(nameof(ExceptionCapture.HandleExceptionPrefix), AnyStat)!)!;
harmonyType.GetMethod("Patch", new[] { typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType })!
    .Invoke(spyHarmony, new object?[] { defaultExHandler, spyPrefix, null, null, null });

var lifetimeAdapterType = dcsAsm.GetType("Keen.VRage.DCS.Components.EntityLifetimeAdapter", true)!;
object captureHandlePrefix = Activator.CreateInstance(harmonyMethodType,
    typeof(ExceptionCapture).GetMethod(nameof(ExceptionCapture.CaptureLifetimeHandlePrefix), AnyStat)!)!;
object isExpiredPrefix = Activator.CreateInstance(harmonyMethodType,
    typeof(ExceptionCapture).GetMethod(nameof(ExceptionCapture.IsExpiredPrefix), AnyStat)!)!;
harmonyType.GetMethod("Patch", new[] { typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType })!
    .Invoke(spyHarmony, new object?[] { lifetimeAdapterType.GetMethod("CaptureLifetimeHandle", AnyInst)!, captureHandlePrefix, null, null, null });
harmonyType.GetMethod("Patch", new[] { typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType })!
    .Invoke(spyHarmony, new object?[] { lifetimeAdapterType.GetMethod("IsExpired", AnyInst)!, isExpiredPrefix, null, null, null });

// 1. Pre-fix reproduction: invoking TryRemoveEndlessContract twice sends ArgumentException to DefaultExceptionHandler.HandleException.
ExceptionCapture.Captured.Clear();
delayCalls = 0;
object unpatchedComp = BuildComponent((id1, local1));
tryRemoveEndless.Invoke(unpatchedComp, new[] { id1 });
Check(delayCalls == 1, "Pre-fix first call should schedule one 10s timer");
Check(ExceptionCapture.Captured.Count == 0, "Pre-fix first call should not fault: " + ExceptionCapture.Captured.FirstOrDefault());

tryRemoveEndless.Invoke(unpatchedComp, new[] { id1 });
Check(ExceptionCapture.Captured.Count == 1 && ExceptionCapture.Captured[0] is ArgumentException,
    $"Expected pre-fix duplicate abandon to fault DefaultExceptionHandler with ArgumentException, got {ExceptionCapture.Captured.FirstOrDefault()?.GetType().FullName ?? "none"}");
Check(delayCalls == 2, "Pre-fix duplicate call leaked a second timer before crashing");
Console.WriteLine("[PASS] Pre-fix reproduced: duplicate TryRemoveEndlessContract faults VRage async void DefaultExceptionHandler with ArgumentException.");

// 2. Install ContractDeleteGuard and verify duplicate TryRemoveEndlessContract is skipped cleanly.
var harmony = Activator.CreateInstance(harmonyType, "se2online.contract-abandon.checks")!;
var guardType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.ContractDeleteGuard", true)!;
guardType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { harmony });

var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static, new[] { typeof(MethodBase) })!;
Check(getPatchInfo.Invoke(null, new object[] { tryRemoveEndless }) != null, "TryRemoveEndlessContract must be patched by ContractDeleteGuard");
Check(getPatchInfo.Invoke(null, new object[] { deleteContract }) != null, "DeleteContract must remain patched by ContractDeleteGuard");

ExceptionCapture.Captured.Clear();
delayCalls = 0;
object patchedComp = BuildComponent((id1, local1), (id2, local2));
var pendingDict = (IDictionary)pendingRemovalField.GetValue(patchedComp)!;

tryRemoveEndless.Invoke(patchedComp, new[] { id1 });
Check(delayCalls == 1, "Patched first call should schedule timer once");
Check(pendingDict.Contains(id1), "Patched first call should record id1 in _contractPendingRemoval");

// Duplicate call within the 10-second window (e.g. double abandon or complete + abandon):
tryRemoveEndless.Invoke(patchedComp, new[] { id1 });
Check(delayCalls == 1, $"Duplicate call for id1 must not allocate a second timer (delayCalls={delayCalls})");
Check(ExceptionCapture.Captured.Count == 0, "Duplicate call for id1 must not fault async void");

// Distinct contract ID still schedules normally:
tryRemoveEndless.Invoke(patchedComp, new[] { id2 });
Check(delayCalls == 2, "Distinct contract id2 must still schedule its own 10s timer");
Check(pendingDict.Contains(id2), "Distinct contract id2 must be recorded in _contractPendingRemoval");
Check(ExceptionCapture.Captured.Count == 0, "No async void faults allowed");

// DeleteContract guard still skips unlisted contracts cleanly:
object unlistedLocal = MakeEndlessLocalContract(MakeContractId(999), endless: true);
deleteContract.Invoke(patchedComp, new[] { unlistedLocal });

Console.WriteLine("[PASS] Post-fix verified: duplicate TryRemoveEndlessContract skipped without leaked timer or exception; distinct contracts and DeleteContract guard work.");
Console.WriteLine("ALL CONTRACT ABANDON CHECKS PASSED.");

public class TimerProxy : DispatchProxy
{
    public Func<(object Task, IDisposable Cancellation)>? OnDelay;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "Delay" && args != null && OnDelay != null)
        {
            var (task, cancel) = OnDelay();
            args[1] = cancel;
            return task;
        }
        throw new NotSupportedException(targetMethod?.Name);
    }
}

public sealed class DummyDisposable : IDisposable
{
    public void Dispose() { }
}

public static class ExceptionCapture
{
    public static readonly List<Exception> Captured = new();
    private static readonly object LiveHandle = new();

    public static bool HandleExceptionPrefix(Exception exception)
    {
        Captured.Add(exception);
        return false;
    }

    public static bool CaptureLifetimeHandlePrefix(ref object __result)
    {
        __result = LiveHandle;
        return false;
    }

    public static bool IsExpiredPrefix(ref bool __result)
    {
        __result = false;
        return false;
    }
}
