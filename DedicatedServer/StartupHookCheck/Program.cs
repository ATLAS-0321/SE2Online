using System.Reflection;
using System.Runtime.Loader;
using HarmonyLib;

// StartupHookCheck <Game2 dir> [skip]: loads the real VRage.Platform.Windows, makes DirectInput fail like it
// does on the reported hosts, and builds WinInputEngineComponent. With "skip" the startup hook is not installed
// and Init must fail; otherwise the hook must keep Init, Update and Destroy free of DirectInput.
string game = args[0];
bool hooked = !args.Contains("skip");
AssemblyLoadContext.Default.Resolving += (c, n) => File.Exists(Path.Combine(game, n.Name + ".dll")) ? c.LoadFromAssemblyPath(Path.Combine(game, n.Name + ".dll")) : null;
if (hooked) Type.GetType("StartupHook, Y51_SE2Online.StartupHook", true)!.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);

const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
var dinput = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(game, "SharpDX.DirectInput.dll")).GetType("SharpDX.DirectInput.DirectInput", true)!;
new Harmony("check.dinput").Patch(dinput.GetConstructor(Type.EmptyTypes), prefix: new HarmonyMethod(typeof(Check), nameof(Check.Fail)));
var platform = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(game, "VRage.Platform.Windows.dll"));
var component = platform.GetType("Keen.VRage.Platform.Windows.EngineComponents.WinInputEngineComponent", true)!;
var builder = platform.GetType("Keen.VRage.Platform.Windows.EngineComponents.InputObjectBuilder", true)!;
var inputApi = platform.GetType("Keen.VRage.Platform.Windows.Input.InputAPI.InputApi", true)!;

var input = Activator.CreateInstance(component, nonPublic: true)!;
try { component.GetMethod("Init", all, new[] { builder })!.Invoke(input, new[] { Activator.CreateInstance(builder) }); }
catch (TargetInvocationException e)
{
    Console.WriteLine($"Init threw {e.InnerException!.GetType().Name}: {e.InnerException.Message}");
    if (hooked) return Fail("Init must not reach DirectInput when the hook is installed");
    Console.WriteLine("PASS: without the hook, a DirectInput failure aborts WinInputEngineComponent.Init (the reported crash)");
    return 0;
}
if (!hooked) return Fail("Init should have failed without the hook");
if (Check.Calls != 0) return Fail("DirectInput was created");
var api = inputApi.GetField("_singleton", all)!.GetValue(null);
if (api == null) return Fail("InputApi singleton missing");
var pollGuard = inputApi.GetField("_polling", all) ?? inputApi.GetField("_lastDevicePoll", all)!;
object pollGuardValue = pollGuard.FieldType == typeof(int) ? (object)1 : long.MaxValue;
if (!Equals(pollGuard.GetValue(api), pollGuardValue)) return Fail("device polling is on");
if (inputApi.GetField("DirectInput", all)!.GetValue(api) != null) return Fail("DirectInput object exists");
var classes = (System.Collections.ICollection)component.GetField("_deviceClasses", all)!.GetValue(input)!;
if (classes.Count != 2) return Fail($"{classes.Count} device classes, expected mouse and keyboard");
if ((bool)component.GetField("ClearInputOnFocusLost", all)!.GetValue(input)! != true) return Fail("ClearInputOnFocusLost not copied from the builder");
inputApi.GetMethod("Update", all)!.Invoke(null, new object[] { (nint)0 });
inputApi.GetMethod("NotifyDevicesChanged", all)?.Invoke(null, null);
inputApi.GetMethod("Update", all)!.Invoke(null, new object[] { (nint)0 });
if (!Equals(pollGuard.GetValue(api), pollGuardValue)) return Fail("a device change restarted polling");
if (Check.Calls != 0) return Fail("Update reached DirectInput");
inputApi.GetMethod("Destroy", all)!.Invoke(null, null);
Console.WriteLine("PASS: with the hook, WinInputEngineComponent.Init, InputApi.Update and Destroy run without DirectInput (2 device classes, no polling)");
return 0;

static int Fail(string why) { Console.WriteLine("FAIL: " + why); return 1; }

static class Check
{
    public static int Calls;
    public static bool Fail() { Calls++; throw new InvalidOperationException("injected DirectInput E_FAIL"); }
}
