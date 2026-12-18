using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: HavokAndSaveWaitGuardsChecks <Game2 directory> <Y51_SE2Online.dll>");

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
        && !new[] { "Editor", "Content", "Generator", "ShaderBuilder", "CodeAnalysis", "Native", "Windows" }.Any(n.Contains))
    .Select(n => Assembly.Load(n!))
    .ToArray();

var libraryAsm = Assembly.Load("VRage.Library");
var coreAsm = Assembly.Load("VRage.Core");
var dcsAsm = Assembly.Load("VRage.DCS");
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var voxelsAsm = Assembly.Load("VRage.Voxels");
var renderAsm = Assembly.Load("VRage.Render");
var render12Asm = Assembly.Load("VRage.Render12");
var physicsAsm = Assembly.Load("VRage.Physics");
var winPlatformAsm = Assembly.Load("VRage.Platform.Windows");
var simAsm = Assembly.Load("Game2.Simulation");
var gameAsm = Assembly.Load("Game2.Game");
var clientAsm = Assembly.Load("Game2.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static, new[] { typeof(MethodBase) })!;

var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.havok-save-guards.spy")!;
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

    // HavokShape..cctor registers a native deletion callback in VRage.Physics.Native.dll (Windows PE);
    // HkColliderQueryDispatcher P/Invokes remain unshimmed so any unguarded query call would fail immediately.
    var hkCollidersType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HkColliders", true)!;
    SpyPatch(hkCollidersType.GetMethod("SetColliderDeletionCallback", AnyStat)!,
        typeof(LogSpy).GetMethod(nameof(LogSpy.SkipNativeInit), AnyStat)!);
}

// Initialize HeapAllocator and MetadataManager so WorldSessionComponent..cctor (SceneBuilder) resolves JobReflectionIndexer.
var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", true)!;
var heapAllocatorType = libraryAsm.GetType("Keen.VRage.Library.Memory.HeapAllocator", true)!;
singletonGeneric.MakeGenericType(heapAllocatorType).GetProperty("Instance")!.GetValue(null);
var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", true)!;
object metadataMgr = singletonGeneric.MakeGenericType(metadataMgrType).GetProperty("Instance")!.GetValue(null)!;
metadataMgrType.GetMethod("PushContext", new[] { typeof(IEnumerable<Assembly>) })!
    .Invoke(metadataMgr, new object[] { runtimeAssemblies });

var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
var infoLogs = new List<string>();
var warnLogs = new List<string>();
LogSpy.Infos = infoLogs;
LogSpy.Warns = warnLogs;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.OnInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.OnWarn), AnyStat)!);

const string harmonyId = "se2online.havok-save-guards.checks";
object harmony = Activator.CreateInstance(harmonyType, harmonyId)!;
var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { harmony });

string? summaryLine = infoLogs.LastOrDefault(l => l.Contains("keen guards:", StringComparison.Ordinal));
Check(summaryLine != null, "Expected KeenGuards summary info line");
Console.WriteLine("Guard install log: " + summaryLine);
var parts = summaryLine!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
int idxOf = Array.IndexOf(parts, "of");
int installedCount = int.Parse(parts[idxOf - 1]);
int totalCount = int.Parse(parts[idxOf + 1]);
Check(installedCount == totalCount && totalCount >= 41,
    $"Expected all KeenGuards installed (>= 41), got {installedCount} of {totalCount}. Warnings: {string.Join(" | ", warnLogs)}");

void CheckPatch(MethodBase? target, bool expectPrefix, bool expectPostfix, string label)
{
    Check(target != null, "Missing target method: " + label);
    object? patches = getPatchInfo.Invoke(null, new object[] { target! });
    Check(patches != null, "No Harmony PatchInfo on " + label);
    Type pt = patches!.GetType();
    int CountOwned(string field)
    {
        int n = 0;
        foreach (object item in (IEnumerable)pt.GetField(field)!.GetValue(patches)!)
            if ((string?)item.GetType().GetField("owner")?.GetValue(item) == harmonyId) n++;
        return n;
    }
    Check((CountOwned("Prefixes") > 0) == expectPrefix, $"{label}: prefix mismatch");
    Check((CountOwned("Postfixes") > 0) == expectPostfix, $"{label}: postfix mismatch");
}

// =========================================================================
// TEST 1: HavokShape, LargeColliderBase, and HkColliderQueryDispatcher guards
// =========================================================================
{
    var havokShapeType = physicsAsm.GetType("Keen.VRage.Physics.Havok.Colliders.HavokShape", true)!;
    var largeBaseType = physicsAsm.GetType("Keen.VRage.Physics.Havok.Colliders.Large.LargeColliderBase", true)!;
    var largeGridShapeType = physicsAsm.GetType("Keen.VRage.Physics.Havok.Colliders.Large.LargeSimdTreeGridShape", true)!;
    var wrapperType = physicsAsm.GetType("Keen.VRage.Physics.Havok.Util.HkReferenceObjectWrapper", true)!;
    var dispatcherType = physicsAsm.GetType("Keen.VRage.Physics.Havok.HkColliderQueryDispatcher", true)!;

    foreach (Type ct in new[] { havokShapeType, largeBaseType })
    {
        foreach (string m in new[] { "CastRay", "CastCollider", "QueryAabb", "QueryPoint", "QueryCollider", "AppendGeometry" })
            CheckPatch(ct.GetMethod(m, AnyInst), true, false, $"{ct.Name}.{m}");
    }
    foreach (string m in new[] { "CastRay", "CastShape", "QueryAabb", "QueryGeometry", "QueryLeaves", "NearestPointsToPoint", "NearestPointsToCollider" })
        CheckPatch(dispatcherType.GetMethod(m, AnyStat), true, false, $"HkColliderQueryDispatcher.{m}");

    var isDisposedHelper = keenGuardsType.GetMethod("IsColliderDisposed", AnyStat)!;

    object disposedShape = RuntimeHelpers.GetUninitializedObject(havokShapeType); // Handle == 0 -> IsDisposed == true
    object aliveShape = RuntimeHelpers.GetUninitializedObject(havokShapeType);
    var handleField = wrapperType.GetFields(AnyInst).First(f => f.FieldType == typeof(nint) || f.FieldType == typeof(IntPtr));
    handleField.SetValue(aliveShape, (nint)0x123400);

    object disposedLarge = RuntimeHelpers.GetUninitializedObject(largeGridShapeType); // _referenceCount == 0
    object aliveLarge = RuntimeHelpers.GetUninitializedObject(largeGridShapeType);
    largeBaseType.GetField("_referenceCount", AnyInst)!.SetValue(aliveLarge, 1);

    Check((bool)isDisposedHelper.Invoke(null, new object?[] { null })!, "null collider must count as disposed");
    Check((bool)isDisposedHelper.Invoke(null, new[] { disposedShape })!, "Handle==0 HavokShape must be detected as disposed");
    Check(!(bool)isDisposedHelper.Invoke(null, new[] { aliveShape })!, "Handle!=0 HavokShape must be detected as alive");
    Check((bool)isDisposedHelper.Invoke(null, new[] { disposedLarge })!, "_referenceCount==0 LargeColliderBase must be detected as disposed");
    Check(!(bool)isDisposedHelper.Invoke(null, new[] { aliveLarge })!, "_referenceCount==1 LargeColliderBase must be detected as alive");

    // Invoke methods that take ref-struct BufferReference<T> parameters directly via IL DynamicMethod so we exercise
    // the real Harmony-patched entry points without MethodInfo.Invoke's ByRefLike boxing restriction.
    static void InvokePatched(MethodInfo mi, object? instance, IntPtr firstPtrArg = default, object? secondStructArg = null)
    {
        var dm = new DynamicMethod("Call_" + mi.Name, typeof(void), new[] { typeof(object), typeof(IntPtr), typeof(object) }, restrictedSkipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        if (!mi.IsStatic)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, mi.DeclaringType!);
        }
        ParameterInfo[] ps = mi.GetParameters();
        for (int i = 0; i < ps.Length; i++)
        {
            Type pt = ps[i].ParameterType;
            if (i == 0 && pt.IsPointer)
            {
                il.Emit(OpCodes.Ldarg_1);
                continue;
            }
            Type elem = pt.IsByRef ? pt.GetElementType()! : pt;
            LocalBuilder loc = il.DeclareLocal(elem);
            if (i == 1 && secondStructArg != null)
            {
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Unbox_Any, elem);
                il.Emit(OpCodes.Stloc, loc);
            }
            else
            {
                il.Emit(OpCodes.Ldloca, loc);
                il.Emit(OpCodes.Initobj, elem);
            }
            il.Emit(pt.IsByRef ? OpCodes.Ldloca : OpCodes.Ldloc, loc);
        }
        il.Emit(mi.IsStatic || !mi.IsVirtual ? OpCodes.Call : OpCodes.Callvirt, mi);
        il.Emit(OpCodes.Ret);
        var invoker = (Action<object?, IntPtr, object?>)dm.CreateDelegate(typeof(Action<object?, IntPtr, object?>));
        invoker(instance, firstPtrArg, secondStructArg);
    }

    // Invoke all 6 query methods on both disposedShape and disposedLarge:
    // without the guard, every single one would either P/Invoke VRage.Physics.Native.dll (DllNotFoundException/0xC0000005) or NRE inside ReadSections!
    foreach (object target in new[] { disposedShape, disposedLarge })
    {
        Type ct = target.GetType();
        foreach (string m in new[] { "CastRay", "CastCollider", "QueryAabb", "QueryPoint", "QueryCollider", "AppendGeometry" })
            InvokePatched(ct.GetMethod(m, AnyInst)!, target);
    }

    // Also invoke CastCollider and QueryCollider on ALIVE shape/large collider, passing a DISPOSED args.Collider!
    var castArgsType = physicsAsm.GetType("Keen.VRage.Physics.Queries.ColliderCastArgs", true)!;
    var queryArgsType = physicsAsm.GetType("Keen.VRage.Physics.Queries.ColliderQueryArgs", true)!;
    object boxedCastArgs = Activator.CreateInstance(castArgsType)!;
    castArgsType.GetField("Collider", AnyInst)!.SetValue(boxedCastArgs, disposedShape);
    object boxedQueryArgs = Activator.CreateInstance(queryArgsType)!;
    queryArgsType.GetField("Collider", AnyInst)!.SetValue(boxedQueryArgs, disposedShape);

    foreach (object aliveTarget in new[] { aliveShape, aliveLarge })
    {
        Type ct = aliveTarget.GetType();
        InvokePatched(ct.GetMethod("CastCollider", AnyInst)!, aliveTarget, secondStructArg: boxedCastArgs);
        InvokePatched(ct.GetMethod("QueryCollider", AnyInst)!, aliveTarget, secondStructArg: boxedQueryArgs);
    }

    // Also invoke all 7 HkColliderQueryDispatcher static methods with zeroed native arg structs (m_collider == 0):
    // without the native-boundary prefix, they would call DllImport("VRage.Physics.Native.dll") and fail immediately.
    IntPtr zeroStruct = Marshal.AllocHGlobal(256);
    try
    {
        unsafe { new Span<byte>((void*)zeroStruct, 256).Clear(); }
        foreach (string m in new[] { "CastRay", "CastShape", "QueryAabb", "QueryGeometry", "QueryLeaves", "NearestPointsToPoint", "NearestPointsToCollider" })
            InvokePatched(dispatcherType.GetMethod(m, AnyStat)!, null, firstPtrArg: zeroStruct);
    }
    finally
    {
        Marshal.FreeHGlobal(zeroStruct);
    }

    Check(warnLogs.Any(w => w.Contains("disposed Havok collider", StringComparison.Ordinal)), "Expected WarnOnce for disposed Havok collider query");
    Check(warnLogs.Any(w => w.Contains("null native shape handle", StringComparison.Ordinal)), "Expected WarnOnce for null native shape handle at HkColliderQueryDispatcher");
    Console.WriteLine("[PASS] All 19 Havok collider query guards verified on HavokShape, LargeColliderBase, and HkColliderQueryDispatcher.");
}

// =========================================================================
// TEST 2: WorldSessionComponent.WaitForSavingToFinish caller queue hop
// =========================================================================
{
    var accessToolsType = harmonyAsm.GetType("HarmonyLib.AccessTools", true)!;
    var worldSessionType = (Type)accessToolsType.GetMethod("TypeByName", AnyStat, new[] { typeof(string) })!
        .Invoke(null, new object[] { "Keen.Game2.Game.SessionComponents.WorldSessionComponent" })!;
    var saveResultsType = worldSessionType.GetField("_isSavingCompletionSource", AnyInst)!.FieldType.GetGenericArguments()[0].GetGenericArguments()[0];

    var waitMethod = worldSessionType.GetMethod("WaitForSavingToFinish", AnyInst, Type.EmptyTypes)!;
    CheckPatch(waitMethod, true, true, "WorldSessionComponent.WaitForSavingToFinish");

    var contQueueType = libraryAsm.GetType("Keen.VRage.Library.Threading.ContinuationQueue", true)!;
    var keenSyncCtxType = libraryAsm.GetType("Keen.VRage.Library.Threading.SynchronizationContext", true)!;
    var tcsOpenType = libraryAsm.GetType("Keen.VRage.Library.Threading.TaskCompletionSource`1", true)!;
    var tcsClosedType = tcsOpenType.MakeGenericType(saveResultsType);
    var nullableTcsType = typeof(Nullable<>).MakeGenericType(tcsClosedType);

    object mainQueue = Activator.CreateInstance(contQueueType, new object?[] { "MainThreadTest", null })!;
    var keenSyncCtx = (SynchronizationContext)Activator.CreateInstance(keenSyncCtxType, new object?[] { mainQueue, null })!;
    var prevCtx = SynchronizationContext.Current;
    int mainThreadId = Environment.CurrentManagedThreadId;

    try
    {
        SynchronizationContext.SetSynchronizationContext(keenSyncCtx);

        // Case 2a: Successful save completed on background "In-Process Server Thread" must NOT resume inline on server thread.
        var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
        var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
        var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
        var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
        var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
        var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
        runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!.Invoke(null, new object[] { dEntityType });

        var sceneCtor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
        object?[] sceneCtorArgs = sceneCtor.GetParameters().Select(p =>
            p.ParameterType == typeof(string) ? (object?)"SaveWaitTestScene" :
            p.HasDefaultValue ? p.DefaultValue :
            p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
            p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        object scene = sceneCtor.Invoke(sceneCtorArgs);
        var iLifetimeType = dcsAsm.GetType("Keen.VRage.DCS.Components.IEntityLifetime", true)!;
        var iTrackerType = dcsAsm.GetType("Keen.VRage.DCS.Components.IEntityLifetimeTracker", true)!;
        object lifetimeObj = FakeLifetimeProxy.Create(iLifetimeType, null);
        object trackerObj = FakeLifetimeProxy.Create(iTrackerType, lifetimeObj);
        sceneType.GetProperty("EntityLifetimeTracker", AnyInst)!.SetValue(scene, trackerObj);

        object dCtx = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!.Invoke(scene, new object[] { Type.EmptyTypes })!;
        object hostEntity = RuntimeHelpers.GetUninitializedObject(entityType);
        entityType.GetProperty("Data", AnyInst)!.SetValue(hostEntity, dCtx);

        object worldSession = Activator.CreateInstance(worldSessionType)!;
        componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(worldSession, hostEntity);
        var createTcs = tcsClosedType.GetMethod("Create", AnyStat)!;
        object?[] createArgs = createTcs.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : (p.ParameterType == typeof(string) ? "test" : null)).ToArray();
        object tcs = createTcs.Invoke(null, createArgs)!;
        worldSessionType.GetField("_isSavingCompletionSource", AnyInst)!.SetValue(worldSession, tcs);

        object keenTask = waitMethod.Invoke(worldSession, null)!;
        object awaiter = keenTask.GetType().GetMethod("GetAwaiter", AnyInst)!.Invoke(keenTask, null)!;
        if ((bool)awaiter.GetType().GetProperty("IsCompleted", AnyInst)!.GetValue(awaiter)!)
        {
            awaiter.GetType().GetMethod("GetResult", AnyInst)!.Invoke(awaiter, null);
            Check(false, $"Save wait task started completed unexpectedly (hasVal={worldSessionType.GetField("_isSavingCompletionSource", AnyInst)!.GetValue(worldSession) != null})");
        }

        int resumedThreadId = 0;
        Exception? continuationError = null;
        Action onDone = () =>
        {
            resumedThreadId = Environment.CurrentManagedThreadId;
            try { awaiter.GetType().GetMethod("GetResult", AnyInst)!.Invoke(awaiter, null); }
            catch (TargetInvocationException tie) { continuationError = tie.InnerException; }
            catch (Exception ex) { continuationError = ex; }
        };
        awaiter.GetType().GetMethod("OnCompleted", AnyInst, new[] { typeof(Action) })!.Invoke(awaiter, new object[] { onDone });

        int serverThreadId = 0;
        object successVal = Enum.ToObject(saveResultsType, 0);
        var setResultMethod = tcsClosedType.GetMethod("SetResult", AnyInst)!;
        var serverThread = new Thread(() =>
        {
            // Match Keen.Game2.InProcessServerThread.RunSession(), which installs _mainThreadSyncContext on the server thread.
            SynchronizationContext.SetSynchronizationContext(keenSyncCtx);
            serverThreadId = Environment.CurrentManagedThreadId;
            setResultMethod.Invoke(tcs, new[] { successVal });
        })
        {
            IsBackground = true,
            Name = "In-Process Server Thread (Test)"
        };
        serverThread.Start();
        serverThread.Join();

        Check(serverThreadId != 0 && serverThreadId != mainThreadId, "Background server thread must have a distinct ManagedThreadId");
        Check(resumedThreadId == 0, $"UI continuation ran prematurely on thread {resumedThreadId} (serverThread={serverThreadId}) before MainThread ProcessQueue!");

        var processQueue = contQueueType.GetMethod("ProcessQueue", AnyInst, new[] { typeof(bool) })!;
        bool processed = (bool)processQueue.Invoke(mainQueue, new object[] { true })!;
        Check(processed, "MainThread ContinuationQueue should have processed the hopped save-wait continuation");
        Check(resumedThreadId == mainThreadId, $"Expected continuation to resume on mainThreadId {mainThreadId}, got {resumedThreadId}");
        Check(continuationError == null, $"Unexpected error on successful save wait: {continuationError}");

        // Case 2b: Faulted save completed on background server thread must ALSO hop back to mainQueue before rethrowing on mainThreadId.
        object tcsFault = createTcs.Invoke(null, createArgs)!;
        worldSessionType.GetField("_isSavingCompletionSource", AnyInst)!.SetValue(worldSession, tcsFault);
        object faultTask = waitMethod.Invoke(worldSession, null)!;
        object faultAwaiter = faultTask.GetType().GetMethod("GetAwaiter", AnyInst)!.Invoke(faultTask, null)!;

        int faultResumedThreadId = 0;
        Exception? observedFault = null;
        Action onFaultDone = () =>
        {
            faultResumedThreadId = Environment.CurrentManagedThreadId;
            try { faultAwaiter.GetType().GetMethod("GetResult", AnyInst)!.Invoke(faultAwaiter, null); }
            catch (TargetInvocationException tie) { observedFault = tie.InnerException; }
            catch (Exception ex) { observedFault = ex; }
        };
        faultAwaiter.GetType().GetMethod("OnCompleted", AnyInst, new[] { typeof(Action) })!.Invoke(faultAwaiter, new object[] { onFaultDone });

        var setExceptionMethod = tcsClosedType.GetMethod("SetException", AnyInst, new[] { typeof(Exception) })!;
        var faultThread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(keenSyncCtx);
            setExceptionMethod.Invoke(tcsFault, new object[] { new InvalidOperationException("simulated save failure") });
        })
        {
            IsBackground = true,
            Name = "In-Process Server Thread (Fault Test)"
        };
        faultThread.Start();
        faultThread.Join();

        Check(faultResumedThreadId == 0, "Faulted save continuation must not run inline on background server thread");
        processQueue.Invoke(mainQueue, new object[] { true });
        Check(faultResumedThreadId == mainThreadId, $"Faulted save continuation must resume on mainThreadId {mainThreadId}, got {faultResumedThreadId}");
        Check(observedFault is InvalidOperationException { Message: "simulated save failure" },
            $"Expected InvalidOperationException('simulated save failure') on main thread, got {observedFault}");
    }
    finally
    {
        SynchronizationContext.SetSynchronizationContext(prevCtx);
        (mainQueue as IDisposable)?.Dispose();
    }

    Check(warnLogs.Any(w => w.Contains("WaitForSavingToFinish completed off the caller thread", StringComparison.Ordinal)),
        "Expected WarnOnce for WaitForSavingToFinish off-thread completion");
    Console.WriteLine("[PASS] WorldSessionComponent.WaitForSavingToFinish hopped back to caller ContinuationQueue for both success and fault paths.");
}

Console.WriteLine("ALL HAVOK AND SAVE WAIT GUARDS CHECKS PASSED");

internal static class LogSpy
{
    public static List<string>? Infos;
    public static List<string>? Warns;
    public static bool OnInfo(string message) { Infos?.Add(message); return false; }
    public static bool OnWarn(string message) { Warns?.Add(message); return false; }
    public static bool SkipNativeInit() => false;
}

internal static class LinuxNativeMemoryShim
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, nuint> Sizes = new();

    public static unsafe bool Allocate(nuint size, nuint alignment, ref nint __result)
    {
        nuint align = alignment < 16 ? 16 : alignment;
        nuint allocSize = size == 0 ? 16 : size;
        void* p = NativeMemory.AlignedAlloc(allocSize, align);
        NativeMemory.Clear(p, allocSize);
        __result = (nint)p;
        Sizes[__result] = allocSize;
        return false;
    }

    public static unsafe bool Free(nint ptr, nuint alignment)
    {
        if (ptr != 0)
        {
            Sizes.TryRemove(ptr, out _);
            NativeMemory.AlignedFree((void*)ptr);
        }
        return false;
    }

    public static bool GetAllocationSize(nint ptr, nuint alignment, ref nuint __result)
    {
        __result = Sizes.TryGetValue(ptr, out nuint s) ? s : 0;
        return false;
    }
}

public class FakeLifetimeProxy : DispatchProxy
{
    public object? Lifetime;

    public static object Create(Type iface, object? lifetime)
    {
        var create = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!
            .MakeGenericMethod(iface, typeof(FakeLifetimeProxy));
        object proxy = create.Invoke(null, null)!;
        ((FakeLifetimeProxy)proxy).Lifetime = lifetime;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod == null) return null;
        if (targetMethod.Name == "get_IsExpired") return false;
        if (targetMethod.Name == "GetInSceneLifetime") return Lifetime;
        return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
}
