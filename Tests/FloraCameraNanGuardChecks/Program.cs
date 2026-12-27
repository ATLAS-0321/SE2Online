using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: FloraCameraNanGuardChecks <Game2 directory> <Y51_SE2Online.dll>");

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
var physicsAsm = Assembly.Load("VRage.Physics");
_ = Assembly.Load("VRage.Platform.Windows");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.flora-camera.spy")!;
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

Check(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "VRage.Render12"),
    "VRage.Render12 must not be preloaded before KeenGuards.Install");

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var guardHarmony = Activator.CreateInstance(harmonyType, "se2online.flora-camera.test")!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { guardHarmony });

var guardWarns = LogSpy.Messages.Where(m => m.Contains("not installed for this game build")).ToList();
Check(guardWarns.Count == 0, "Some KeenGuards failed to install: " + string.Join("; ", guardWarns));

var render12Asm = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(a => a.GetName().Name == "VRage.Render12")
    ?? throw new InvalidOperationException("KeenGuards.Install did not resolve VRage.Render12 on demand");
var floraSectorType = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.Components.FloraSectorEntityComponent", true)!;
var octreeType = floraSectorType.GetNestedType("InstanceSparseOctree", BindingFlags.Public | BindingFlags.NonPublic)!;
var relTransformType = coreAsm.GetType("Keen.VRage.Core.RelativeTransform", true)!;
var vec3Type = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3", true)!;
var quatType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Quaternion", true)!;

var octreeUpdateCam = octreeType.GetMethod("UpdateCamera", AnyInst)!;
var octreeUpdateVis = octreeType.GetMethod("UpdateVisibility", AnyInst)!;
var computeCoords = octreeType.GetMethod("ComputeLevelCellCoords", AnyStat)!;
var floraUpdateCam = floraSectorType.GetMethod("UpdateCameraPosition", AnyInst)!;
var floraUpdateVis = floraSectorType.GetMethod("UpdateVisibility", AnyInst)!;

var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", AnyStat)!;
foreach (var m in new MethodBase[] { octreeUpdateCam, octreeUpdateVis, computeCoords, floraUpdateCam, floraUpdateVis })
    Check(getPatchInfo.Invoke(null, new object[] { m }) != null, $"Missing Harmony patch on {m.DeclaringType?.Name}.{m.Name}");
Console.WriteLine("[PASS] 1. All KeenGuards installed and Harmony patches active on FloraSectorEntityComponent & InstanceSparseOctree");

// Case A: Exact crash reproduction (InstanceSparseOctree.UpdateCamera with NaN RelativeTransform previously threw ArithmeticException in Vector3I.Sign).
object octree = RuntimeHelpers.GetUninitializedObject(octreeType);
octreeType.GetField("_freshlyBuilt", AnyInst)!.SetValue(octree, true);
object nanVec = Activator.CreateInstance(vec3Type, new object[] { float.NaN, 0f, float.PositiveInfinity })!;
object idQuat = quatType.GetField("Identity", AnyStat)!.GetValue(null)!;
var relCtor = relTransformType.GetConstructors().First(c =>
{
    var ps = c.GetParameters();
    return ps.Length == 2 && ps[0].ParameterType == vec3Type && ps[1].ParameterType == quatType;
});
object nanRelTransform = relCtor.Invoke(new[] { nanVec, idQuat });

octreeUpdateCam.Invoke(octree, new[] { nanRelTransform });
Check((bool)octreeType.GetField("_freshlyBuilt", AnyInst)!.GetValue(octree)!,
    "NaN UpdateCamera must be skipped without clearing _freshlyBuilt or mutating octree state");
Check(LogSpy.Messages.Any(m => m.Contains("InstanceSparseOctree.UpdateCamera with a non-finite camera transform")),
    "Expected flora camera NaN warning log");
Console.WriteLine("[PASS] 2. InstanceSparseOctree.UpdateCamera with NaN transform skipped cleanly without ArithmeticException");

// Case B: InstanceSparseOctree.UpdateVisibility with NaN position skipped cleanly.
octreeType.GetField("_shouldUpdateVisibility", AnyInst)!.SetValue(octree, true);
octreeUpdateVis.Invoke(octree, new[] { nanVec });
Check(LogSpy.Messages.Any(m => m.Contains("InstanceSparseOctree.UpdateVisibility with a non-finite camera position")),
    "Expected flora visibility NaN warning log");
Console.WriteLine("[PASS] 3. InstanceSparseOctree.UpdateVisibility with NaN position skipped cleanly");

// Case C: ComputeLevelCellCoords with NaN position (for example during octree construction) sanitizes to zero instead of throwing ArithmeticException.
object coords = computeCoords.Invoke(null, new object[] { nanVec, 0 })!;
Check(coords != null, "ComputeLevelCellCoords returned valid Vector3I for sanitized NaN input");
Check(LogSpy.Messages.Any(m => m.Contains("sanitized non-finite flora octree cell position")),
    "Expected ComputeLevelCellCoords NaN warning log");
Console.WriteLine("[PASS] 4. ComputeLevelCellCoords sanitized NaN position without throwing ArithmeticException");

// Case D: Finite ComputeLevelCellCoords still produces exact vanilla cell coordinates.
object validVec = Activator.CreateInstance(vec3Type, new object[] { 10f, -6f, 2f })!;
object validCoords = computeCoords.Invoke(null, new object[] { validVec, 0 })!;
int cx = (int)validCoords.GetType().GetField("X")!.GetValue(validCoords)!;
int cy = (int)validCoords.GetType().GetField("Y")!.GetValue(validCoords)!;
int cz = (int)validCoords.GetType().GetField("Z")!.GetValue(validCoords)!;
// (int)(10/4)=2 -> (2*2+1)*1 = 5; (int)(6/4)=1 -> (1*2+1)*-1 = -3; (int)(2/4)=0 -> (0*2+1)*1 = 1
Check(cx == 5 && cy == -3 && cz == 1, $"Unexpected finite cell coords: ({cx}, {cy}, {cz})");
Console.WriteLine("[PASS] 5. Finite flora octree cell coordinates compute identically to vanilla");

Console.WriteLine("ALL FLORA CAMERA NAN GUARD CHECKS PASSED.");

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
