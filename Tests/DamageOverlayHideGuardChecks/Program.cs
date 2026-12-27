using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: DamageOverlayHideGuardChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var uiAsm = Assembly.Load("VRage.UI");
var clientAsm = Assembly.Load("Game2.Client");
var physicsAsm = Assembly.Load("VRage.Physics");
_ = Assembly.Load("VRage.Platform.Windows");
_ = Assembly.Load("VRage.Render12");
_ = Assembly.Load("VRage.Voxels.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.damage-overlay.spy")!;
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

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.CaptureWarn), AnyStat)!);

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.damage-overlay.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var overlayCompType = clientAsm.GetType("Keen.Game2.Client.UI.Damage.DamageUIOverlaySessionComponent", true)!;
var vmType = clientAsm.GetType("Keen.Game2.Client.UI.Damage.DamageOverlayScreenViewModel", true)!;
var defType = clientAsm.GetType("Keen.Game2.Client.UI.Damage.DamageOverlayDefinition", true)!;
var handleType = uiAsm.GetType("Keen.VRage.UI.Screens.ScreenHandle", true)!;
var screenViewType = uiAsm.GetType("Keen.VRage.UI.Screens.ScreenView", true)!;

var hideMethod = overlayCompType.GetMethod("Hide", AnyInst, new[] { vmType })!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
Check(getPatchInfo.Invoke(null, new object[] { hideMethod }) != null, "Missing Harmony patch on DamageUIOverlaySessionComponent.Hide");
Console.WriteLine("[PASS] 1. All KeenGuards installed and Harmony prefix active on DamageUIOverlaySessionComponent.Hide");

// Construct a real DamageUIOverlaySessionComponent (constructor initializes _shownOverlays and _overlaysPerDefinition).
object comp = Activator.CreateInstance(overlayCompType)!;
var shownDict = (IDictionary)overlayCompType.GetField("_shownOverlays", AnyInst)!.GetValue(comp)!;
var perDefDict = (IDictionary)overlayCompType.GetField("_overlaysPerDefinition", AnyInst)!.GetValue(comp)!;

object def = RuntimeHelpers.GetUninitializedObject(defType);
object staleVm = RuntimeHelpers.GetUninitializedObject(vmType);
object activeVm = RuntimeHelpers.GetUninitializedObject(vmType);
var vmDefField = vmType.GetField("<Definition>k__BackingField", AnyInst)
    ?? vmType.GetFields(AnyInst).First(f => f.FieldType == defType);
vmDefField.SetValue(staleVm, def);
vmDefField.SetValue(activeVm, def);

// Case A: null viewModel does not throw.
hideMethod.Invoke(comp, new object?[] { null });
Console.WriteLine("[PASS] 2. Null viewModel passed to Hide returns cleanly without throwing");

// Case B: exact crash reproduction (HideAll cleared staleVm; a new activeVm for the same Definition is now shown; staleVm's fade timer calls Hide(staleVm)).
var concreteScreenViewType = new[] { uiAsm, clientAsm }.SelectMany(a => a.GetTypes()).First(t => !t.IsAbstract && screenViewType.IsAssignableFrom(t));
object activeView = RuntimeHelpers.GetUninitializedObject(concreteScreenViewType);
object activeHandle = Activator.CreateInstance(handleType, AnyInst, null, new[] { activeView }, null)!;
shownDict[activeVm] = activeHandle;
perDefDict[def] = activeVm;

hideMethod.Invoke(comp, new[] { staleVm });
Check(shownDict.Contains(activeVm), "Active overlay must remain in _shownOverlays");
Check(ReferenceEquals(perDefDict[def], activeVm), "Stale Hide(staleVm) must NOT evict newer activeVm from _overlaysPerDefinition");
Check(LogSpy.Messages.Any(m => m.Contains("skipped hiding a damage overlay")), "Expected stale-hide warning log");
Console.WriteLine("[PASS] 3. Stale Hide(staleVm) after HideAll did not crash and preserved newer overlay for same Definition");

// Case C: default(ScreenHandle) (ScreenView == null) in _shownOverlays cleans up without NRE.
shownDict.Clear();
perDefDict.Clear();
shownDict[staleVm] = Activator.CreateInstance(handleType)!; // default(ScreenHandle), ScreenView == null
perDefDict[def] = staleVm;
hideMethod.Invoke(comp, new[] { staleVm });
Check(shownDict.Count == 0 && perDefDict.Count == 0, "Null-ScreenView handle entry must be cleaned from both dictionaries");
Console.WriteLine("[PASS] 4. Default ScreenHandle (null ScreenView) entry removed cleanly without NullReferenceException");

// Case D: valid ScreenHandle (ScreenView != null) passes through to Keen's Hide and disposes ScreenView.
SpyPatch(screenViewType.GetMethod("Dispose", AnyInst, Type.EmptyTypes)!, typeof(DisposeSpy).GetMethod(nameof(DisposeSpy.OnDispose), AnyStat)!);
shownDict[activeVm] = activeHandle;
perDefDict[def] = activeVm;
hideMethod.Invoke(comp, new[] { activeVm });
Check(DisposeSpy.Calls == 1, $"Expected ScreenView.Dispose called once, got {DisposeSpy.Calls}");
Check(shownDict.Count == 0 && perDefDict.Count == 0, "Valid Hide must remove viewModel from _shownOverlays and _overlaysPerDefinition");
Console.WriteLine("[PASS] 5. Valid active overlay still disposes ScreenView and clears dictionaries normally");

Console.WriteLine("ALL DAMAGE OVERLAY HIDE GUARD CHECKS PASSED.");

public static class DisposeSpy
{
    public static int Calls;
    public static bool OnDispose() { Calls++; return false; }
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
