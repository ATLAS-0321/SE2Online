using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: JoinStatusOrphanDialogChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var clientAsm = Assembly.Load("Game2.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.joinstatus-orphan.spy")!;
void SpyPatch(MethodBase target, MethodInfo prefix)
{
    object hm = Activator.CreateInstance(harmonyMethodType, prefix)!;
    harmonyType.GetMethod("Patch", new[] { typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType })!
        .Invoke(spyHarmony, new object?[] { target, hm, null, null, null });
}

var obsDispType = libraryAsm.GetType("Keen.VRage.Library.Utils.IObservableDisposable", true)!;
var sharedUiType = clientAsm.GetType("Keen.Game2.Client.UI.Library.SharedUIComponent", true)!;
var dialogVmType = clientAsm.GetType("Keen.Game2.Client.UI.Library.Dialogs.DialogViewModel", true)!;

// Dynamically build a lightweight IObservableDisposable implementation in-memory so we can track Dispose() accurately.
var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("JoinStatusFakeDispAsm"), AssemblyBuilderAccess.Run);
var modBuilder = asmBuilder.DefineDynamicModule("Main");
var tb = modBuilder.DefineType("FakeDisposable", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), new[] { obsDispType });
var disposedField = tb.DefineField("IsDisposed", typeof(bool), FieldAttributes.Public);
Type actionObsType = typeof(Action<>).MakeGenericType(obsDispType);
var onDisposingField = tb.DefineField("_onDisposing", actionObsType, FieldAttributes.Private);
var onDisposedField = tb.DefineField("_onDisposed", actionObsType, FieldAttributes.Private);

void ImplementEvent(string eventName, FieldBuilder field)
{
    var ev = tb.DefineEvent(eventName, EventAttributes.None, actionObsType);
    var addMb = tb.DefineMethod("add_" + eventName, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(void), new[] { actionObsType });
    var addIl = addMb.GetILGenerator();
    addIl.Emit(OpCodes.Ldarg_0);
    addIl.Emit(OpCodes.Ldarg_0);
    addIl.Emit(OpCodes.Ldfld, field);
    addIl.Emit(OpCodes.Ldarg_1);
    addIl.Emit(OpCodes.Call, typeof(Delegate).GetMethod("Combine", new[] { typeof(Delegate), typeof(Delegate) })!);
    addIl.Emit(OpCodes.Castclass, actionObsType);
    addIl.Emit(OpCodes.Stfld, field);
    addIl.Emit(OpCodes.Ret);

    var remMb = tb.DefineMethod("remove_" + eventName, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(void), new[] { actionObsType });
    var remIl = remMb.GetILGenerator();
    remIl.Emit(OpCodes.Ldarg_0);
    remIl.Emit(OpCodes.Ldarg_0);
    remIl.Emit(OpCodes.Ldfld, field);
    remIl.Emit(OpCodes.Ldarg_1);
    remIl.Emit(OpCodes.Call, typeof(Delegate).GetMethod("Remove", new[] { typeof(Delegate), typeof(Delegate) })!);
    remIl.Emit(OpCodes.Castclass, actionObsType);
    remIl.Emit(OpCodes.Stfld, field);
    remIl.Emit(OpCodes.Ret);

    ev.SetAddOnMethod(addMb);
    ev.SetRemoveOnMethod(remMb);
}

ImplementEvent("OnDisposing", onDisposingField);
ImplementEvent("OnDisposed", onDisposedField);

var dispMb = tb.DefineMethod("Dispose", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig, typeof(void), Type.EmptyTypes);
var dispIl = dispMb.GetILGenerator();
var doneLbl = dispIl.DefineLabel();
dispIl.Emit(OpCodes.Ldarg_0);
dispIl.Emit(OpCodes.Ldfld, disposedField);
dispIl.Emit(OpCodes.Brtrue_S, doneLbl);
dispIl.Emit(OpCodes.Ldarg_0);
dispIl.Emit(OpCodes.Ldc_I4_1);
dispIl.Emit(OpCodes.Stfld, disposedField);
var noCb1 = dispIl.DefineLabel();
dispIl.Emit(OpCodes.Ldarg_0);
dispIl.Emit(OpCodes.Ldfld, onDisposingField);
dispIl.Emit(OpCodes.Brfalse_S, noCb1);
dispIl.Emit(OpCodes.Ldarg_0);
dispIl.Emit(OpCodes.Ldfld, onDisposingField);
dispIl.Emit(OpCodes.Ldarg_0);
dispIl.Emit(OpCodes.Callvirt, actionObsType.GetMethod("Invoke")!);
dispIl.MarkLabel(noCb1);
var noCb2 = dispIl.DefineLabel();
dispIl.Emit(OpCodes.Ldarg_0);
dispIl.Emit(OpCodes.Ldfld, onDisposedField);
dispIl.Emit(OpCodes.Brfalse_S, noCb2);
dispIl.Emit(OpCodes.Ldarg_0);
dispIl.Emit(OpCodes.Ldfld, onDisposedField);
dispIl.Emit(OpCodes.Ldarg_0);
dispIl.Emit(OpCodes.Callvirt, actionObsType.GetMethod("Invoke")!);
dispIl.MarkLabel(noCb2);
dispIl.MarkLabel(doneLbl);
dispIl.Emit(OpCodes.Ret);

Type fakeDispType = tb.CreateType()!;
DialogSpy.FakeDispType = fakeDispType;
DialogSpy.DialogVmType = dialogVmType;

SpyPatch(sharedUiType.GetMethod("ShowDialog", AnyInst, new[] { dialogVmType })!,
    typeof(DialogSpy).GetMethod(nameof(DialogSpy.ShowDialogPrefix), AnyStat)!);

// Prevent OnlineUi.Raw from touching uninitialized TextManager during unit check.
var onlineUiType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.OnlineUi", true)!;
var locKeyType = libraryAsm.GetType("Keen.VRage.Library.Localization.LocKey", true)!;
DialogSpy.DefaultLocKey = Activator.CreateInstance(locKeyType)!;
SpyPatch(onlineUiType.GetMethod("Raw", AnyStat)!,
    typeof(DialogSpy).GetMethod(nameof(DialogSpy.RawPrefix), AnyStat)!);

// Force JoinMenuScreen.ShowOrUpdate to return false so JoinStatusUi exercises native ShowDialog (matching Wine/fallback path).
var joinMenuScreenType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.JoinMenuScreen", true)!;
joinMenuScreenType.GetField("_failed", AnyStat)!.SetValue(null, true);

var mpPluginType = pluginAsm.GetType("Y51_SE2Online.MpPlugin", true)!;
var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
var mpOptionsType = pluginAsm.GetType("Y51_SE2Online.Core.MpOptions", true)!;
var onlineRuntimeInterface = pluginAsm.GetType("Y51_SE2Online.Core.IOnlineRuntime", true)!;
var controllerType = pluginAsm.GetType("Y51_SE2Online.Core.OnlineSessionController", true)!;
var clientSessionType = pluginAsm.GetType("Y51_SE2Online.Sync.ClientSession", true)!;
var joinStageType = pluginAsm.GetType("Y51_SE2Online.Sync.JoinStage", true)!;
var joinProgressType = pluginAsm.GetType("Y51_SE2Online.Sync.JoinProgress", true)!;
var joinStatusUiType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.JoinStatusUi", true)!;
var clientWorldType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.ClientWorld", true)!;

// Build a minimal IOnlineRuntime stub for OnlineSessionController.
var rtBuilder = modBuilder.DefineType("FakeOnlineRuntime", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), new[] { onlineRuntimeInterface });
foreach (string propName in new[] { "HasWorld", "IsTransitioning", "NetworkingStopped" })
{
    var prop = rtBuilder.DefineProperty(propName, PropertyAttributes.None, typeof(bool), null);
    var getter = rtBuilder.DefineMethod("get_" + propName, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(bool), Type.EmptyTypes);
    var il = getter.GetILGenerator();
    il.Emit(OpCodes.Ldc_I4_0);
    il.Emit(OpCodes.Ret);
    prop.SetGetMethod(getter);
}
foreach (var ifaceMethod in onlineRuntimeInterface.GetMethods().Where(m => !m.IsSpecialName))
{
    var mb = rtBuilder.DefineMethod(ifaceMethod.Name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
        ifaceMethod.ReturnType, ifaceMethod.GetParameters().Select(p => p.ParameterType).ToArray());
    var il = mb.GetILGenerator();
    il.Emit(OpCodes.Ret);
}
object fakeRuntime = Activator.CreateInstance(rtBuilder.CreateType()!)!;
object controller = Activator.CreateInstance(controllerType, new[] { fakeRuntime })!;
mpPluginType.GetProperty("Controller", AnyStat)!.SetValue(null, controller);

object joinOptions = mpOptionsType.GetMethod("Parse", AnyStat)!.Invoke(null, new object[] { new[] { "-y51online:join-address:192.168.178.138:27016" } })!;
controllerType.GetMethod("Attach", AnyInst)!.Invoke(controller, new[] { joinOptions });

object gameLog = gameLogType.GetField("Instance", AnyStat)!.GetValue(null)!;
object sharedUi = RuntimeHelpers.GetUninitializedObject(sharedUiType);

// Install ClientWorld + JoinStatusUi, set stage = Connecting ("NeoEngineers").
clientWorldType.GetMethod("Reset", AnyStat)!.Invoke(null, null);
clientWorldType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { gameLog, joinOptions });
object progress = clientWorldType.GetProperty("Progress", AnyStat)!.GetValue(null)!;
joinProgressType.GetMethod("SetHost", AnyInst)!.Invoke(progress, new object[] { "NeoEngineers" });
joinProgressType.GetMethod("Set", AnyInst)!.Invoke(progress, new object?[] { Enum.Parse(joinStageType, "Connecting"), 1000L, "Connecting..." });

object statusUi = clientWorldType.GetField("s_ui", AnyStat)!.GetValue(null)!;
var applyMethod = joinStatusUiType.GetMethod("Apply", AnyInst)!;

// 1. Open SealPrompt ("Modified server").
var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
clientSessionType.GetField("SealPrompt", AnyStat)!.SetValue(null, tcs);

applyMethod.Invoke(statusUi, new object[] { sharedUi, progress, 1500L });
Check(DialogSpy.Created.Count == 1, $"Expected 1 dialog ('Modified server'), got {DialogSpy.Created.Count}");
object sealDialog = DialogSpy.Created[0].Handle;

// 2. User presses Cancel/Esc on 'Modified server':
//    (a) Immediately after TrySetResult(false), even BEFORE MpMenu.Leave transitions Controller.State to Stopping:
tcs.TrySetResult(false);
applyMethod.Invoke(statusUi, new object[] { sharedUi, progress, 1600L });
Check(DialogSpy.Created.Count == 1, $"Cancelling SealPrompt must NOT open a new 'Joining NeoEngineers' dialog before Leave dequeues; count={DialogSpy.Created.Count}");
Check((bool)fakeDispType.GetField("IsDisposed")!.GetValue(sealDialog)!, "Cancelled SealPrompt dialog must be disposed");

//    (b) While Controller.State == Stopping and Controller.Current.Join is STILL true (exact 01:03:57.195 window):
controllerType.GetMethod("Request", AnyInst)!.Invoke(controller, new object?[] { null, 1700L });
Check(controllerType.GetProperty("State")!.GetValue(controller)!.ToString() == "Stopping", "Controller must be Stopping");
Check(controllerType.GetProperty("Current")!.GetValue(controller) != null, "Controller.Current must still be non-null while Stopping");

clientSessionType.GetField("SealPrompt", AnyStat)!.SetValue(null, null);
applyMethod.Invoke(statusUi, new object[] { sharedUi, progress, 1800L });
Check(DialogSpy.Created.Count == 1, $"Stopping controller must NOT reopen 'Joining NeoEngineers'; count={DialogSpy.Created.Count}");

// 3. Verify ClientWorld.Reset() disposes an active progress dialog so no dialog is orphaned when Current becomes null.
object controller2 = Activator.CreateInstance(controllerType, new[] { fakeRuntime })!;
mpPluginType.GetProperty("Controller", AnyStat)!.SetValue(null, controller2);
controllerType.GetMethod("Attach", AnyInst)!.Invoke(controller2, new[] { joinOptions });

DialogSpy.Created.Clear();
applyMethod.Invoke(statusUi, new object[] { sharedUi, progress, 2500L });
Check(DialogSpy.Created.Count == 1, $"Expected 1 progress dialog while Joining, got {DialogSpy.Created.Count}");
object progressDialog = DialogSpy.Created[0].Handle;
Check(!(bool)fakeDispType.GetField("IsDisposed")!.GetValue(progressDialog)!, "Progress dialog must start open");

clientWorldType.GetMethod("Reset", AnyStat)!.Invoke(null, null);
Check((bool)fakeDispType.GetField("IsDisposed")!.GetValue(progressDialog)!, "ClientWorld.Reset() must dispose active JoinStatusUi progress dialog");

Console.WriteLine("ALL JOIN STATUS ORPHAN DIALOG CHECKS PASSED.");

public static class DialogSpy
{
    public static Type? FakeDispType;
    public static Type? DialogVmType;
    public static object? DefaultLocKey;
    public static readonly List<(object Vm, object Handle)> Created = new();

    public static bool RawPrefix(ref object __result)
    {
        __result = DefaultLocKey!;
        return false;
    }

    public static bool ShowDialogPrefix(object dialogViewModel, ref object __result)
    {
        object handle = Activator.CreateInstance(FakeDispType!)!;
        Created.Add((dialogViewModel, handle));
        __result = handle;
        return false;
    }
}
