using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
    throw new ArgumentException("Usage: ClientLifecycleGuardsChecks <Game2 directory> <Y51_SE2Online.dll>");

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

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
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
var simAsm = Assembly.Load("Game2.Simulation");
var clientAsm = Assembly.Load("Game2.Client");
var harmonyAsm = Assembly.Load("0Harmony");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);

// Initialize HeapAllocator and MetadataManager before DCS types construct scenes.
var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", true)!;
var heapAllocatorType = libraryAsm.GetType("Keen.VRage.Library.Memory.HeapAllocator", true)!;
singletonGeneric.MakeGenericType(heapAllocatorType).GetProperty("Instance")!.GetValue(null);
var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", true)!;
object metadataMgr = singletonGeneric.MakeGenericType(metadataMgrType).GetProperty("Instance")!.GetValue(null)!;
metadataMgrType.GetMethod("PushContext", new[] { typeof(IEnumerable<Assembly>) })!
    .Invoke(metadataMgr, new object[] { runtimeAssemblies });

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static, new[] { typeof(MethodBase) })!;

var spyHarmony = Activator.CreateInstance(harmonyType, "se2online.client-lifecycle-guards.spy")!;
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

const string harmonyId = "se2online.client-lifecycle-guards.checks";
object harmony = Activator.CreateInstance(harmonyType, harmonyId)!;

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
var lifecycleGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.ClientLifecycleGuards", true)!;
var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;

// Capture GameLog.Warn / Info so we can assert installed counts and WarnOnce emission.
var infoLogs = new List<string>();
var warnLogs = new List<string>();
LogSpy.Infos = infoLogs;
LogSpy.Warns = warnLogs;
SpyPatch(gameLogType.GetMethod("Info", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.OnInfo), AnyStat)!);
SpyPatch(gameLogType.GetMethod("Warn", AnyInst, new[] { typeof(string) })!, typeof(LogSpy).GetMethod(nameof(LogSpy.OnWarn), AnyStat)!);

// Install all KeenGuards (including ClientLifecycleGuards with VRage.Render12 loaded).
keenGuardsType.GetMethod("Install", AnyStat)!.Invoke(null, new[] { harmony });
string? summaryLine = infoLogs.LastOrDefault(l => l.Contains("keen guards:", StringComparison.Ordinal));
Check(summaryLine != null, "Expected KeenGuards summary info line");
Console.WriteLine("Guard install log: " + summaryLine);
// Parse "keen guards: X of Y installed" and require X == Y (zero failed installs!).
var parts = summaryLine!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
int idxOf = Array.IndexOf(parts, "of");
Check(idxOf > 0 && idxOf + 1 < parts.Length, "Unexpected KeenGuards log format: " + summaryLine);
int installedCount = int.Parse(parts[idxOf - 1]);
int totalCount = int.Parse(parts[idxOf + 1]);
Check(installedCount == totalCount && totalCount >= 39,
    $"Expected all KeenGuards + ClientLifecycleGuards installed (>= 39), got {installedCount} of {totalCount}. Warnings: {string.Join(" | ", warnLogs)}");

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

// 1. Verify all 20 Harmony patch targets installed cleanly.
var charCompType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.Characters.CharacterComponent", true)!;
var entityParentUpdateType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.Shared.EntityParentDataUpdate", true)!;
var entityParentContainerType = simAsm.GetType("Keen.Game2.Simulation.WorldObjects.Shared.EntityParentDataUpdate_GeneratedContainer", true)!;
var sessionType = coreGameAsm.GetType("Keen.VRage.Core.Game.Systems.Session", true)!;
var weatherRenderType = clientAsm.GetType("Keen.Game2.Client.WorldObjects.Weather.WeatherModifierRenderComponent", true)!;
var weatherEventType = simAsm.GetType("Keen.Game2.Simulation.GameSystems.Weather.WeatherEventComponent", true)!;
var planetEnvRenderType = clientAsm.GetType("Keen.Game2.Client.WorldObjects.PlanetEnvironmentRenderComponent", true)!;
var cameraWeatherType = clientAsm.GetType("Keen.Game2.Client.GameSystems.Weather.CameraWeatherEffectsComponent", true)!;
var closestPlanetType = voxelsAsm.GetType("Keen.VRage.Voxels.Components.ClosestPlanetFinderComponent", true)!;
var rootEntityCompType = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.Components.RootEntityComponent", true)!;
var particleCompType = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.Components.ParticleEffectEntityComponent", true)!;
var lightEntityCompType = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.Components.LightEntityComponent", true)!;
var sceneManagerTypeTop = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.SceneManager", true)!;
var cascadeTypeTop = render12Asm.GetType("Keen.VRage.Render12.LightingStage.Cascade", true)!;
var shadowCtxType = lightEntityCompType.GetNestedType("ShadowPriorityUpdateContext", Any)!;

CheckPatch(charCompType.GetMethod("PositionUpdate", AnyStat), true, false, "CharacterComponent.PositionUpdate");
CheckPatch(charCompType.GetMethod("PositionUpdate_InvocationStub", AnyStat), true, false, "CharacterComponent.PositionUpdate_InvocationStub");
CheckPatch(entityParentUpdateType.GetMethod("PositionUpdate", AnyStat), true, false, "EntityParentDataUpdate.PositionUpdate");
CheckPatch(entityParentContainerType.GetMethod("PositionUpdate_InvocationStub", AnyStat), true, false, "EntityParentDataUpdate_GeneratedContainer.PositionUpdate_InvocationStub");
CheckPatch(sessionType.GetMethod("Update", AnyInst, new[] { typeof(bool) }), false, true, "Session.Update");
CheckPatch(weatherEventType.GetMethod("Keen.VRage.Core.Game.Systems.IEntityBundleListener.OnBundleAddedToScene", AnyInst, Type.EmptyTypes), true, false, "WeatherEventComponent.OnBundleAddedToScene");
CheckPatch(weatherEventType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", AnyInst, Type.EmptyTypes), true, false, "WeatherEventComponent.OnBeforeRemovedFromScene");
CheckPatch(weatherRenderType.GetMethod("OnAddedToScene", AnyInst, Type.EmptyTypes), true, false, "WeatherModifierRenderComponent.OnAddedToScene");
CheckPatch(weatherRenderType.GetMethod("SpawnEntity", AnyInst, Type.EmptyTypes), true, false, "WeatherModifierRenderComponent.SpawnEntity");
CheckPatch(weatherRenderType.GetMethod("OnBeforeRemovedFromScene", AnyInst, Type.EmptyTypes), true, false, "WeatherModifierRenderComponent.OnBeforeRemovedFromScene");
CheckPatch(planetEnvRenderType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnAddedToScene", AnyInst, Type.EmptyTypes), false, true, "PlanetEnvironmentRenderComponent.OnAddedToScene");
CheckPatch(cameraWeatherType.GetMethod("UpdateActiveWeatherEvent", AnyInst, Type.EmptyTypes), true, false, "CameraWeatherEffectsComponent.UpdateActiveWeatherEvent");
CheckPatch(cameraWeatherType.GetMethod("UpdateActiveWeatherEvent_InvocationStub", AnyStat), true, false, "CameraWeatherEffectsComponent.UpdateActiveWeatherEvent_InvocationStub");
CheckPatch(closestPlanetType.GetMethod("OnFindClosestPlanet", AnyInst, Type.EmptyTypes), true, false, "ClosestPlanetFinderComponent.OnFindClosestPlanet");
CheckPatch(closestPlanetType.GetMethod("OnFindClosestPlanet_InvocationStub", AnyStat), true, false, "ClosestPlanetFinderComponent.OnFindClosestPlanet_InvocationStub");
CheckPatch(closestPlanetType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", AnyInst, Type.EmptyTypes), true, false, "ClosestPlanetFinderComponent.OnBeforeRemovedFromScene");
CheckPatch(rootEntityCompType.GetMethod("OnRemovedFromScene", AnyInst, Type.EmptyTypes), false, true, "RootEntityComponent.OnRemovedFromScene");
CheckPatch(sceneManagerTypeTop.GetMethod("Tick", AnyInst, Type.EmptyTypes), true, false, "SceneManager.Tick");
CheckPatch(cascadeTypeTop.GetMethod("ComputeCascadeView", AnyStat), true, false, "Cascade.ComputeCascadeView");
CheckPatch(shadowCtxType.GetMethod("BeginWarp", AnyInst, Type.EmptyTypes), true, false, "ShadowPriorityUpdateContext.BeginWarp");
Console.WriteLine("PASS: All 20 ClientLifecycleGuards Harmony targets verified");

// Shared DCS reflection types
var sceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", true)!;
var dEntityType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntity", true)!;
var dEntityCtxType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var worldTransformType = coreAsm.GetType("Keen.VRage.Core.WorldTransform", true)!;
var relativeTransformType = coreAsm.GetType("Keen.VRage.Core.RelativeTransform", true)!;
var vector3DType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3D", true)!;
var vector3Type = libraryAsm.GetType("Keen.VRage.Library.Mathematics.Vector3", true)!;
var entityParentDataType = coreGameAsm.GetType("Keen.VRage.Core.Game.Components.EntityParentData", true)!;
var rigidBodyDataType = physicsAsm.GetType("Keen.VRage.Physics.Data.RigidBodyData", true)!;
var rigidBodyMassType = physicsAsm.GetType("Keen.VRage.Physics.Data.RigidBodyMassProperties", true)!;
// Initialize DCS TypeId<T> values just like SE2's startup does before constructing scenes.
var runtimeDataInfoType = dcsAsm.GetType("Keen.VRage.DCS.Internal.RuntimeDataInfo", true)!;
var rdiOfType = runtimeDataInfoType.GetMethod("Of", AnyStat, new[] { typeof(Type) })!;
foreach (Type dt in new[] { dEntityType, worldTransformType, entityParentDataType, rigidBodyDataType, rigidBodyMassType })
    rdiOfType.Invoke(null, new object[] { dt });
var readOnlyGeneric = dcsAsm.GetType("Keen.VRage.DCS.Accessors.ReadOnlyEntityData`1", true)!;
var writableGeneric = dcsAsm.GetType("Keen.VRage.DCS.Accessors.Writable`1", true)!;
var optWritableGeneric = dcsAsm.GetType("Keen.VRage.DCS.Accessors.OptionalWritable`1", true)!;
var instanceBindGeneric = dcsAsm.GetType("Keen.VRage.DCS.CoreData.InstanceBind`1", true)!;
var instanceBindHelper = dcsAsm.GetType("Keen.VRage.DCS.CoreData.InstanceBind", true)!;

object NewScene(string name)
{
    var ctor = sceneType.GetConstructors(AnyInst).OrderBy(c => c.GetParameters().Length).First();
    object?[] ctorArgs = ctor.GetParameters().Select(p =>
        p.ParameterType == typeof(string) ? (object?)name :
        p.HasDefaultValue ? p.DefaultValue :
        p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) :
        p.ParameterType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
    return ctor.Invoke(ctorArgs);
}

object AddDataEntity(object scene, params Type[] types)
{
    var addMethod = sceneType.GetMethod("AddEntity", AnyInst, new[] { typeof(Type[]) })!;
    object ctx = addMethod.Invoke(scene, new object[] { types })!;
    return dEntityCtxType.GetField("Entity", AnyInst)!.GetValue(ctx)!;
}

void DeleteDataEntity(object scene, object dEntity)
{
    var del = sceneType.GetMethod("DeleteEntity", AnyInst, new[] { dEntityType })!;
    del.Invoke(scene, new[] { dEntity });
}

void DoSync(object scene)
{
    sceneType.GetMethod("DoSync", AnyInst, Type.EmptyTypes)!.Invoke(scene, null);
}

void SetData(object scene, object dEntity, Type dataType, object value)
{
    object ctx = Activator.CreateInstance(dEntityCtxType, scene, dEntity)!;
    var setMethod = dEntityCtxType.GetMethods(AnyInst)
        .First(m => m.Name == "Set" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
        .MakeGenericMethod(dataType);
    setMethod.Invoke(ctx, new[] { value });
}

bool HasData(object scene, object dEntity, Type dataType)
{
    object ctx = Activator.CreateInstance(dEntityCtxType, scene, dEntity)!;
    var hasMethod = dEntityCtxType.GetMethods(AnyInst)
        .First(m => m.Name == "Has" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
        .MakeGenericMethod(dataType);
    return (bool)hasMethod.Invoke(ctx, null)!;
}

object MakeWorldTransform(double x, double y, double z)
{
    object pos = Activator.CreateInstance(vector3DType, x, y, z)!;
    return Activator.CreateInstance(worldTransformType, pos)!;
}

object MakeRelativeIdentity()
{
    return relativeTransformType.GetField("Identity", AnyStat)!.GetValue(null)!;
}

object MakeEntityParentData(object parentDEntity, object offset)
{
    object epd = Activator.CreateInstance(entityParentDataType)!;
    entityParentDataType.GetField("ParentEntity", AnyInst)!.SetValue(epd, parentDEntity);
    entityParentDataType.GetField("Offset", AnyInst)!.SetValue(epd, offset);
    return epd;
}

double GetWtX(object wt)
{
    object pos = worldTransformType.GetField("Position", AnyInst)!.GetValue(wt)!;
    return (double)vector3DType.GetField("X", AnyInst)!.GetValue(pos)!;
}

// =========================================================================
// TEST 1: CharacterComponent.PositionUpdate & EntityParentDataUpdate (mixed chunks + direct + deferred cleanup)
// =========================================================================
{
    object scene = NewScene("ParentTestScene");
    object liveParent = AddDataEntity(scene);
    object deadParent = AddDataEntity(scene);
    object orphanedChild = AddDataEntity(scene);
    object healthyChild = AddDataEntity(scene);
    object reparentedChild = AddDataEntity(scene);

    SetData(scene, liveParent, worldTransformType, MakeWorldTransform(123.0, 45.0, -67.0));
    SetData(scene, deadParent, worldTransformType, MakeWorldTransform(999.0, 0.0, 0.0));
    SetData(scene, orphanedChild, entityParentDataType, MakeEntityParentData(deadParent, MakeRelativeIdentity()));
    SetData(scene, healthyChild, entityParentDataType, MakeEntityParentData(liveParent, MakeRelativeIdentity()));
    SetData(scene, reparentedChild, entityParentDataType, MakeEntityParentData(deadParent, MakeRelativeIdentity()));

    // Destroy deadParent so its DCS archetype becomes null (exact crash condition).
    DoSync(scene);
    DeleteDataEntity(scene, deadParent);
    DoSync(scene);

    int deSize = Marshal.SizeOf(dEntityType);
    int epdSize = Marshal.SizeOf(entityParentDataType);
    int wtSize = Marshal.SizeOf(worldTransformType);
    int rbSize = Marshal.SizeOf(rigidBodyDataType);

    // 1A: CharacterComponent.PositionUpdate_InvocationStub mixed chunk [orphanedChild, healthyChild] WITH RigidBodyData absent (null p3/p5) AND present!
    var charStub = charCompType.GetMethod("PositionUpdate_InvocationStub", AnyStat)!;
    var charDirect = charCompType.GetMethod("PositionUpdate", AnyStat)!;
    unsafe
    {
        foreach (bool withRb in new[] { false, true })
        {
            IntPtr deBuf = Marshal.AllocHGlobal(deSize * 2);
            IntPtr epdBuf = Marshal.AllocHGlobal(epdSize * 2);
            IntPtr wtBuf = Marshal.AllocHGlobal(wtSize * 2);
            IntPtr rbBuf = withRb ? Marshal.AllocHGlobal(rbSize * 2) : IntPtr.Zero;
            IntPtr wtDirty = Marshal.AllocHGlobal(2);
            IntPtr rbDirty = withRb ? Marshal.AllocHGlobal(2) : IntPtr.Zero;
            IntPtr strides = Marshal.AllocHGlobal(sizeof(int) * 6);
            IntPtr dpBuf = Marshal.AllocHGlobal(IntPtr.Size * 7);
            try
            {
                Marshal.StructureToPtr(orphanedChild, deBuf, false);
                Marshal.StructureToPtr(healthyChild, deBuf + deSize, false);
                Marshal.StructureToPtr(MakeEntityParentData(deadParent, MakeRelativeIdentity()), epdBuf, false);
                Marshal.StructureToPtr(MakeEntityParentData(liveParent, MakeRelativeIdentity()), epdBuf + epdSize, false);
                Marshal.StructureToPtr(MakeWorldTransform(-5.0, 0.0, 0.0), wtBuf, false);
                Marshal.StructureToPtr(MakeWorldTransform(0.0, 0.0, 0.0), wtBuf + wtSize, false);
                if (withRb)
                {
                    Marshal.StructureToPtr(Activator.CreateInstance(rigidBodyDataType)!, rbBuf, false);
                    Marshal.StructureToPtr(Activator.CreateInstance(rigidBodyDataType)!, rbBuf + rbSize, false);
                    ((byte*)rbDirty)[0] = 0;
                    ((byte*)rbDirty)[1] = 0;
                }
                ((byte*)wtDirty)[0] = 0;
                ((byte*)wtDirty)[1] = 0;

                int* sp = (int*)strides;
                sp[0] = deSize; sp[1] = epdSize; sp[2] = wtSize; sp[3] = withRb ? rbSize : 0; sp[4] = 1; sp[5] = 1;
                byte** baseArr = (byte**)dpBuf;
                baseArr[0] = (byte*)strides; // index -1
                baseArr[1] = (byte*)deBuf;
                baseArr[2] = (byte*)epdBuf;
                baseArr[3] = (byte*)wtBuf;
                baseArr[4] = (byte*)rbBuf;
                baseArr[5] = (byte*)wtDirty;
                baseArr[6] = (byte*)rbDirty;

                byte** dataPointers = &baseArr[1];
                charStub.Invoke(null, new object?[] { Pointer.Box(dataPointers, typeof(byte**)), 2, scene, null });

                object orphanWtAfter = Marshal.PtrToStructure(wtBuf, worldTransformType)!;
                object healthyWtAfter = Marshal.PtrToStructure(wtBuf + wtSize, worldTransformType)!;
                Check(Math.Abs(GetWtX(orphanWtAfter) - (-5.0)) < 1e-6, $"Orphaned child WT changed unexpectedly (withRb={withRb})");
                Check(((byte*)wtDirty)[0] == 0, $"Orphaned child dirty flag set unexpectedly (withRb={withRb})");
                Check(Math.Abs(GetWtX(healthyWtAfter) - 123.0) < 1e-6, $"Healthy child WT not updated to liveParent X=123 (got {GetWtX(healthyWtAfter)}, withRb={withRb})");
                Check(((byte*)wtDirty)[1] == 1, $"Healthy child dirty flag not set (withRb={withRb})");
            }
            finally
            {
                Marshal.FreeHGlobal(deBuf); Marshal.FreeHGlobal(epdBuf); Marshal.FreeHGlobal(wtBuf);
                if (rbBuf != IntPtr.Zero) Marshal.FreeHGlobal(rbBuf);
                Marshal.FreeHGlobal(wtDirty);
                if (rbDirty != IntPtr.Zero) Marshal.FreeHGlobal(rbDirty);
                Marshal.FreeHGlobal(strides); Marshal.FreeHGlobal(dpBuf);
            }
        }

        // SE2 4.2 made Writable<T> a ref struct, which reflection cannot construct or pass.
        if (writableGeneric.IsByRefLike)
            Console.WriteLine("SKIP: Test 1 direct CharacterComponent.PositionUpdate call (Writable<T> is a ref struct on this build)");
        else
        {
        // Direct CharacterComponent.PositionUpdate with deadParent must skip cleanly without throwing.
        IntPtr wtOne = Marshal.AllocHGlobal(wtSize);
        IntPtr wtDirtyOne = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.StructureToPtr(MakeWorldTransform(7.0, 0.0, 0.0), wtOne, false);
            *(byte*)wtDirtyOne = 0;
            object roWt = Activator.CreateInstance(readOnlyGeneric.MakeGenericType(worldTransformType), scene)!;
            object roRb = Activator.CreateInstance(readOnlyGeneric.MakeGenericType(rigidBodyDataType), scene)!;
            object roMass = Activator.CreateInstance(readOnlyGeneric.MakeGenericType(rigidBodyMassType), scene)!;
            object wWt = writableGeneric.MakeGenericType(worldTransformType).GetConstructors(AnyInst)[0].Invoke(new object?[]
            {
                Pointer.Box((void*)wtOne, worldTransformType.MakePointerType()),
                Pointer.Box((void*)wtDirtyOne, typeof(bool*))
            })!;
            object optRb = optWritableGeneric.MakeGenericType(rigidBodyDataType).GetConstructors(AnyInst)[0].Invoke(new object?[]
            {
                Pointer.Box((void*)IntPtr.Zero, rigidBodyDataType.MakePointerType()),
                Pointer.Box((void*)IntPtr.Zero, typeof(bool*))
            })!;
            charDirect.Invoke(null, new object?[] { MakeEntityParentData(deadParent, MakeRelativeIdentity()), roWt, roRb, roMass, wWt, optRb });
            Check(Math.Abs(GetWtX(Marshal.PtrToStructure(wtOne, worldTransformType)!) - 7.0) < 1e-6, "Direct CharacterComponent.PositionUpdate modified WT for dead parent");
        }
        finally { Marshal.FreeHGlobal(wtOne); Marshal.FreeHGlobal(wtDirtyOne); }
        }
    }

    // 1B: EntityParentDataUpdate_GeneratedContainer.PositionUpdate_InvocationStub mixed chunk [reparentedChild(dead), healthyChild(live)]
    var genStub = entityParentContainerType.GetMethod("PositionUpdate_InvocationStub", AnyStat)!;
    unsafe
    {
        IntPtr deBuf = Marshal.AllocHGlobal(deSize * 2);
        IntPtr epdBuf = Marshal.AllocHGlobal(epdSize * 2);
        IntPtr wtBuf = Marshal.AllocHGlobal(wtSize * 2);
        IntPtr strides = Marshal.AllocHGlobal(sizeof(int) * 3);
        IntPtr dpBuf = Marshal.AllocHGlobal(IntPtr.Size * 4);
        try
        {
            Marshal.StructureToPtr(reparentedChild, deBuf, false);
            Marshal.StructureToPtr(healthyChild, deBuf + deSize, false);
            Marshal.StructureToPtr(MakeEntityParentData(deadParent, MakeRelativeIdentity()), epdBuf, false);
            Marshal.StructureToPtr(MakeEntityParentData(liveParent, MakeRelativeIdentity()), epdBuf + epdSize, false);
            Marshal.StructureToPtr(MakeWorldTransform(-9.0, 0.0, 0.0), wtBuf, false);
            Marshal.StructureToPtr(MakeWorldTransform(0.0, 0.0, 0.0), wtBuf + wtSize, false);
            int* sp = (int*)strides;
            sp[0] = deSize; sp[1] = epdSize; sp[2] = wtSize;
            byte** baseArr = (byte**)dpBuf;
            baseArr[0] = (byte*)strides;
            baseArr[1] = (byte*)deBuf;
            baseArr[2] = (byte*)epdBuf;
            baseArr[3] = (byte*)wtBuf;

            genStub.Invoke(null, new object?[] { Pointer.Box(&baseArr[1], typeof(byte**)), 2, scene, null });
            Check(Math.Abs(GetWtX(Marshal.PtrToStructure(wtBuf, worldTransformType)!) - (-9.0)) < 1e-6, "Generic stub altered dead-parent WT");
            Check(Math.Abs(GetWtX(Marshal.PtrToStructure(wtBuf + wtSize, worldTransformType)!) - 123.0) < 1e-6, "Generic stub failed to update live-parent WT");
        }
        finally
        {
            Marshal.FreeHGlobal(deBuf); Marshal.FreeHGlobal(epdBuf); Marshal.FreeHGlobal(wtBuf);
            Marshal.FreeHGlobal(strides); Marshal.FreeHGlobal(dpBuf);
        }
    }

    // Re-parent reparentedChild to liveParent BEFORE draining -> DrainStaleParents must NOT strip it, while orphanedChild IS stripped!
    SetData(scene, reparentedChild, entityParentDataType, MakeEntityParentData(liveParent, MakeRelativeIdentity()));
    DoSync(scene);
    int removed = (int)lifecycleGuardsType.GetMethod("DrainStaleParents", AnyStat)!.Invoke(null, new[] { scene })!;
    DoSync(scene);
    Check(removed == 1, $"Expected DrainStaleParents to remove exactly 1 orphaned EntityParentData, got {removed}");
    Check(!HasData(scene, orphanedChild, entityParentDataType), "orphanedChild should no longer have EntityParentData");
    Check(HasData(scene, healthyChild, entityParentDataType), "healthyChild must retain EntityParentData");
    Check(HasData(scene, reparentedChild, entityParentDataType), "reparentedChild with live parent must retain EntityParentData");
    Console.WriteLine("PASS: Test 1 (CharacterComponent + EntityParentDataUpdate mixed chunks, direct call, and deferred stale-parent drain)");
}

// =========================================================================
// TEST 2: WeatherModifierRenderComponent & ClosestPlanetFinderComponent
// =========================================================================
var compDataType = dcsAsm.GetType("Keen.VRage.DCS.Components.CompositionData", true)!;
var entityDataProp = entityType.GetProperty("Data", AnyInst)!;
var entityCompDataProp = entityType.GetProperty("CompositionData", AnyInst)!;
var componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", true)!;
var immutableCreateArr = typeof(System.Collections.Immutable.ImmutableArray)
    .GetMethods(BindingFlags.Public | BindingFlags.Static)
    .First(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsArray)
    .MakeGenericMethod(componentType);
{
    object scene = NewScene("WeatherPlanetTestScene");
    var weakRefType = coreGameAsm.GetType("Keen.VRage.Core.Game.Utils.WeakEntityReference", true)!;

    object MakeWeatherRender(object? planetEntity)
    {
        object ev = RuntimeHelpers.GetUninitializedObject(weatherEventType);
        object weakRef = Activator.CreateInstance(weakRefType)!;
        weakRefType.GetProperty("IsActive", AnyInst)!.SetValue(weakRef, false);
        weakRefType.GetProperty("Entity", AnyInst)!.SetValue(weakRef, planetEntity);
        weatherEventType.GetField("_planet", AnyInst)!.SetValue(ev, weakRef);

        object wr = RuntimeHelpers.GetUninitializedObject(weatherRenderType);
        weatherRenderType.GetField("_event", AnyInst)!.SetValue(wr, ev);
        return wr;
    }

    // Case 2a: null planet, uninitialized stub Entity, and live non-stub Entity without PlanetEnvironmentRenderComponent.
    object stubPlanet = RuntimeHelpers.GetUninitializedObject(entityType);
    object liveNoEnvPlanet = RuntimeHelpers.GetUninitializedObject(entityType);
    object planetDEntity = AddDataEntity(scene, worldTransformType);
    SetData(scene, planetDEntity, worldTransformType, MakeWorldTransform(10.0, 20.0, 30.0));
    entityDataProp.SetValue(liveNoEnvPlanet, Activator.CreateInstance(dEntityCtxType, scene, planetDEntity)!);
    entityCompDataProp.SetValue(liveNoEnvPlanet, Activator.CreateInstance(compDataType, 0)!);
    entityType.GetField("Components", AnyInst)!.SetValue(liveNoEnvPlanet, immutableCreateArr.Invoke(null, new object[] { Array.CreateInstance(componentType, 0) })!);

    var onAdded = weatherRenderType.GetMethod("OnAddedToScene", AnyInst, Type.EmptyTypes)!;
    var spawnEntity = weatherRenderType.GetMethod("SpawnEntity", AnyInst, Type.EmptyTypes)!;
    var onBeforeRemoved = weatherRenderType.GetMethod("OnBeforeRemovedFromScene", AnyInst, Type.EmptyTypes)!;
    var evBundleAdded = weatherEventType.GetMethod("Keen.VRage.Core.Game.Systems.IEntityBundleListener.OnBundleAddedToScene", AnyInst, Type.EmptyTypes)!;
    var evBeforeRemoved = weatherEventType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", AnyInst, Type.EmptyTypes)!;

    foreach (var (label, planetObj) in new (string, object?)[] { ("null", null), ("stub", stubPlanet), ("live-without-PlanetEnvironmentRenderComponent", liveNoEnvPlanet) })
    {
        object wr = MakeWeatherRender(planetObj);
        object evObj = weatherRenderType.GetField("_event", AnyInst)!.GetValue(wr)!;
        onAdded.Invoke(wr, null);
        // WeatherEventComponent.OnBundleAddedToScene & OnBeforeRemovedFromScene must also survive stub/detached planets without crashing on Scene.UserObject!
        evBundleAdded.Invoke(evObj, null);
        spawnEntity.Invoke(wr, null);
        // Force _isActive = true on stub planet ref and verify OnBeforeRemovedFromScene safely resets it without Detach() NRE
        if (planetObj != null)
        {
            object pRef = weatherEventType.GetField("_planet", AnyInst)!.GetValue(evObj)!;
            weakRefType.GetField("_isActive", AnyInst)!.SetValue(pRef, true);
        }
        evBeforeRemoved.Invoke(evObj, null);
        if (planetObj != null)
        {
            object pRef = weatherEventType.GetField("_planet", AnyInst)!.GetValue(evObj)!;
            Check(!(bool)weakRefType.GetProperty("IsActive", AnyInst)!.GetValue(pRef)!, $"WeatherEventComponent._planet.IsActive must be cleared for {label}");
        }
        onBeforeRemoved.Invoke(wr, null);
        Console.WriteLine($"PASS: Test 2a WeatherEvent + WeatherModifierRenderComponent ({label} planet skipped cleanly without throwing)");
    }

    // Case 2a-recovery: Deferred weather event & modifier recover once PlanetEnvironmentRenderComponent.OnAddedToScene runs!
    {
        object fakeSession = RuntimeHelpers.GetUninitializedObject(sessionType);
        // Populate Session.OnBeforeEntityRemovedFromScene event collection so WeakEntityReference.Attach() actually succeeds!
        var onBeforeRemovedEvtField = sessionType.GetField("OnBeforeEntityRemovedFromScene", AnyInst);
        if (onBeforeRemovedEvtField != null)
            onBeforeRemovedEvtField.SetValue(fakeSession, Activator.CreateInstance(onBeforeRemovedEvtField.FieldType));
        sceneType.GetProperty("UserObject", AnyInst)!.SetValue(scene, fakeSession);

        object delayedPlanet = RuntimeHelpers.GetUninitializedObject(entityType); // starts as stub!
        object weatherDEntity = AddDataEntity(scene, worldTransformType);
        object weatherEntity = RuntimeHelpers.GetUninitializedObject(entityType);
        entityDataProp.SetValue(weatherEntity, Activator.CreateInstance(dEntityCtxType, scene, weatherDEntity)!);
        entityCompDataProp.SetValue(weatherEntity, Activator.CreateInstance(compDataType, 0)!);
        entityType.GetField("Components", AnyInst)!.SetValue(weatherEntity, immutableCreateArr.Invoke(null, new object[] { Array.CreateInstance(componentType, 0) })!);

        object wrDelayed = MakeWeatherRender(delayedPlanet);
        object evDelayed = weatherRenderType.GetField("_event", AnyInst)!.GetValue(wrDelayed)!;
        componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(wrDelayed, weatherEntity);
        componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(evDelayed, weatherEntity);

        // Both defer cleanly while planet is still a stub
        onAdded.Invoke(wrDelayed, null);
        evBundleAdded.Invoke(evDelayed, null);
        object delayedRef = weatherEventType.GetField("_planet", AnyInst)!.GetValue(evDelayed)!;
        Check(!(bool)weakRefType.GetProperty("IsActive", AnyInst)!.GetValue(delayedRef)!, "Deferred WeatherEventComponent must keep _planet.IsActive == false while stub");

        // Now initialize delayedPlanet in-scene with a PlanetEnvironmentRenderComponent (non-valid render entity -> subscribes EntitySpawned)
        object delayedPlanetDEntity = AddDataEntity(scene, worldTransformType);
        SetData(scene, delayedPlanetDEntity, worldTransformType, MakeWorldTransform(1.0, 2.0, 3.0));
        entityDataProp.SetValue(delayedPlanet, Activator.CreateInstance(dEntityCtxType, scene, delayedPlanetDEntity)!);
        object planetEnvComp = RuntimeHelpers.GetUninitializedObject(planetEnvRenderType);
        Array envArr = Array.CreateInstance(componentType, 1);
        envArr.SetValue(planetEnvComp, 0);
        entityType.GetField("Components", AnyInst)!.SetValue(delayedPlanet, immutableCreateArr.Invoke(null, new object[] { envArr })!);
        var defaultTagEnv = dcsAsm.GetType("Keen.VRage.DCS.Components.DefaultTag`1", true)!.MakeGenericType(planetEnvRenderType);
        int envTagId = 54321;
        defaultTagEnv.GetField("InternalValue", AnyStat)!.SetValue(null, envTagId);
        object envCd = Activator.CreateInstance(compDataType, 1)!;
        ((IDictionary)envCd).Add(envTagId, 0);
        entityCompDataProp.SetValue(delayedPlanet, envCd);

        // Fire PlanetEnvironmentRenderComponent.OnAddedToScene postfix (skipping GPU work in test spy)
        SpyPatch(planetEnvRenderType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnAddedToScene", AnyInst, Type.EmptyTypes)!,
            typeof(RenderRootSkipSpy).GetMethod(nameof(RenderRootSkipSpy.SkipOriginal), AnyStat)!);
        planetEnvRenderType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnAddedToScene", AnyInst, Type.EmptyTypes)!.Invoke(planetEnvComp, null);

        Check((bool)weakRefType.GetProperty("IsActive", AnyInst)!.GetValue(delayedRef)!,
            "PlanetEnvironmentOnAddedPostfix must recover deferred WeatherEventComponent (_planet.IsActive -> true)");
        object? subscribed = planetEnvRenderType.GetFields(AnyInst).First(f => f.Name.Contains("EntitySpawned")).GetValue(planetEnvComp);
        Check(subscribed != null,
            "PlanetEnvironmentOnAddedPostfix must recover deferred WeatherModifierRenderComponent (subscribed to EntitySpawned)");
        Console.WriteLine("PASS: Test 2a-recovery (Deferred WeatherEvent + WeatherModifier recovered when PlanetEnvironmentRenderComponent entered scene)");
    }

    // Case 2b: ClosestPlanetFinderComponent with null _planetsTrigger AND mixed chunk + dead trigger entity!
    object nullTriggerFinder = RuntimeHelpers.GetUninitializedObject(closestPlanetType);
    var findMethod = closestPlanetType.GetMethod("OnFindClosestPlanet", AnyInst, Type.EmptyTypes)!;
    var findStub = closestPlanetType.GetMethod("OnFindClosestPlanet_InvocationStub", AnyStat)!;
    var removeFinder = closestPlanetType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", AnyInst, Type.EmptyTypes)!;

    // Direct call and OnBeforeRemovedFromScene with _planetsTrigger == null must not throw!
    findMethod.Invoke(nullTriggerFinder, null);
    removeFinder.Invoke(nullTriggerFinder, null);

    // Create a healthy finder with an empty IEntityTrigger and a dead+live trigger finder!
    var iTriggerType = coreGameAsm.GetType("Keen.VRage.Core.Game.GameSystems.SpatialTrigger.IEntityTrigger", true)!;
    var hashSetReaderGeneric = libraryAsm.GetType("Keen.VRage.Library.Collections.Readers.HashSetReader`1", true)!.MakeGenericType(dEntityType);
    var hashSetGeneric = typeof(HashSet<>).MakeGenericType(dEntityType);

    object MakeFakeTrigger(params object[] dEntities)
    {
        object hs = Activator.CreateInstance(hashSetGeneric)!;
        var addM = hashSetGeneric.GetMethod("Add")!;
        foreach (object de in dEntities) addM.Invoke(hs, new[] { de });
        object reader = Activator.CreateInstance(hashSetReaderGeneric, hs)!;
        return FakeEntityTriggerFactory.Create(iTriggerType, reader);
    }

    object emptyTriggerFinder = RuntimeHelpers.GetUninitializedObject(closestPlanetType);
    closestPlanetType.GetField("_planetsTrigger", AnyInst)!.SetValue(emptyTriggerFinder, MakeFakeTrigger());
    // Set non-null _closestPlanet first to prove healthy empty-trigger finder runs and resets _closestPlanet to null!
    closestPlanetType.GetField("_closestPlanet", AnyInst)!.SetValue(emptyTriggerFinder, Activator.CreateInstance(weakRefType)!);

    // Mixed chunk [nullTriggerFinder, emptyTriggerFinder] through REAL OnFindClosestPlanet_InvocationStub!
    MethodInfo createBind = instanceBindHelper.GetMethod("Create")!.MakeGenericMethod(closestPlanetType);
    Type closedBindType = instanceBindGeneric.MakeGenericType(closestPlanetType);
    MethodInfo disposeBind = closedBindType.GetMethod("Dispose")!;
    FieldInfo handleField = closedBindType.GetField("_instanceHandle", AnyInst)!;
    FieldInfo idField = handleField.FieldType.GetField("_id", AnyInst)!;

    unsafe
    {
        int bindSize = IntPtr.Size;
        int deSize = Marshal.SizeOf(dEntityType);
        object b0 = createBind.Invoke(null, new[] { nullTriggerFinder })!;
        object b1 = createBind.Invoke(null, new[] { emptyTriggerFinder })!;
        IntPtr deBuf = Marshal.AllocHGlobal(deSize * 2);
        IntPtr bindBuf = Marshal.AllocHGlobal(bindSize * 2);
        IntPtr strides = Marshal.AllocHGlobal(sizeof(int) * 2);
        IntPtr dpBuf = Marshal.AllocHGlobal(IntPtr.Size * 3);
        try
        {
            *(nint*)bindBuf = (nint)idField.GetValue(handleField.GetValue(b0)!)!;
            *(nint*)(bindBuf + bindSize) = (nint)idField.GetValue(handleField.GetValue(b1)!)!;
            ((int*)strides)[0] = deSize;
            ((int*)strides)[1] = bindSize;
            byte** baseArr = (byte**)dpBuf;
            baseArr[0] = (byte*)strides;
            baseArr[1] = (byte*)deBuf;
            baseArr[2] = (byte*)bindBuf;

            findStub.Invoke(null, new object?[] { Pointer.Box(&baseArr[1], typeof(byte**)), 2, scene, null });
            Check(closestPlanetType.GetField("_closestPlanet", AnyInst)!.GetValue(emptyTriggerFinder) == null,
                "Healthy ClosestPlanetFinderComponent in mixed chunk did not run and clear _closestPlanet");
        }
        finally
        {
            disposeBind.Invoke(b0, null);
            disposeBind.Invoke(b1, null);
            Marshal.FreeHGlobal(deBuf); Marshal.FreeHGlobal(bindBuf);
            Marshal.FreeHGlobal(strides); Marshal.FreeHGlobal(dpBuf);
        }
    }

    // Dead planet inside _planetsTrigger.Entities must not throw!
    object deadPlanetDEntity = AddDataEntity(scene, worldTransformType);
    DeleteDataEntity(scene, deadPlanetDEntity);
    object observerDEntity = AddDataEntity(scene, worldTransformType);
    SetData(scene, observerDEntity, worldTransformType, MakeWorldTransform(0.0, 0.0, 0.0));
    object observerEntity = RuntimeHelpers.GetUninitializedObject(entityType);
    entityDataProp.SetValue(observerEntity, Activator.CreateInstance(dEntityCtxType, scene, observerDEntity)!);
    object deadTriggerFinder = RuntimeHelpers.GetUninitializedObject(closestPlanetType);
    var compEntityField = componentType.GetField("<Entity>k__BackingField", AnyInst)!;
    compEntityField.SetValue(deadTriggerFinder, observerEntity);
    closestPlanetType.GetField("_planetsTrigger", AnyInst)!.SetValue(deadTriggerFinder, MakeFakeTrigger(deadPlanetDEntity));
    findMethod.Invoke(deadTriggerFinder, null);
    Check(closestPlanetType.GetField("_closestPlanet", AnyInst)!.GetValue(deadTriggerFinder) == null,
        "ClosestPlanetFinderComponent with dead trigger entity should clear _closestPlanet cleanly");
    Console.WriteLine("PASS: Test 2b (ClosestPlanetFinderComponent null trigger, mixed InvocationStub chunk, dead trigger entity)");

    // Case 2c: CameraWeatherEffectsComponent.UpdateActiveWeatherEvent & UpdateActiveWeatherEvent_InvocationStub
    // entering a WeatherEventComponent whose Planet is null/stub must NOT crash on DCS worker thread!
    {
        var weatherEffectDataType = cameraWeatherType.GetNestedType("WeatherEffectData", Any)!;
        rdiOfType.Invoke(null, new object[] { weatherEffectDataType });
        var entityInstanceBindType = instanceBindGeneric.MakeGenericType(entityType);
        rdiOfType.Invoke(null, new object[] { entityInstanceBindType });

        object camDEntity = AddDataEntity(scene, worldTransformType);
        SetData(scene, camDEntity, worldTransformType, MakeWorldTransform(0.0, 0.0, 0.0));
        object camEntity = RuntimeHelpers.GetUninitializedObject(entityType);
        entityDataProp.SetValue(camEntity, Activator.CreateInstance(dEntityCtxType, scene, camDEntity)!);

        // Weather event entity in-scene with null Planet and bounding sphere covering origin
        object badWeatherDEntity = AddDataEntity(scene, worldTransformType, entityInstanceBindType);
        object badWeatherEntity = RuntimeHelpers.GetUninitializedObject(entityType);
        entityDataProp.SetValue(badWeatherEntity, Activator.CreateInstance(dEntityCtxType, scene, badWeatherDEntity)!);
        object badWeatherComp = RuntimeHelpers.GetUninitializedObject(weatherEventType);
        object nullPlanetRef = Activator.CreateInstance(weakRefType)!;
        weakRefType.GetProperty("IsActive", AnyInst)!.SetValue(nullPlanetRef, false);
        weakRefType.GetProperty("Entity", AnyInst)!.SetValue(nullPlanetRef, null);
        weatherEventType.GetField("_planet", AnyInst)!.SetValue(badWeatherComp, nullPlanetRef);
        var bSphereDType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.BoundingSphereD", true)!;
        object sphere = Activator.CreateInstance(bSphereDType, new object[] { Activator.CreateInstance(vector3DType)!, 500.0 })!;
        weatherEventType.GetField("<BoundingSphere>k__BackingField", AnyInst)!.SetValue(badWeatherComp, sphere);
        Array wComps = Array.CreateInstance(componentType, 1);
        wComps.SetValue(badWeatherComp, 0);
        entityType.GetField("Components", AnyInst)!.SetValue(badWeatherEntity, immutableCreateArr.Invoke(null, new object[] { wComps })!);
        var defaultTagWeather = dcsAsm.GetType("Keen.VRage.DCS.Components.DefaultTag`1", true)!.MakeGenericType(weatherEventType);
        int weatherTagId = 54322;
        defaultTagWeather.GetField("InternalValue", AnyStat)!.SetValue(null, weatherTagId);
        object weatherCd = Activator.CreateInstance(compDataType, 1)!;
        ((IDictionary)weatherCd).Add(weatherTagId, 0);
        entityCompDataProp.SetValue(badWeatherEntity, weatherCd);
        object entityBind = instanceBindHelper.GetMethod("Create")!.MakeGenericMethod(entityType).Invoke(null, new[] { badWeatherEntity })!;
        SetData(scene, badWeatherDEntity, entityInstanceBindType, entityBind);

        object camWeather = RuntimeHelpers.GetUninitializedObject(cameraWeatherType);
        compEntityField.SetValue(camWeather, camEntity);
        cameraWeatherType.GetField("_trigger", AnyInst)!.SetValue(camWeather, MakeFakeTrigger(badWeatherDEntity));

        var camUpdateMethod = cameraWeatherType.GetMethod("UpdateActiveWeatherEvent", AnyInst, Type.EmptyTypes)!;
        var camUpdateStub = cameraWeatherType.GetMethod("UpdateActiveWeatherEvent_InvocationStub", AnyStat)!;
        // Direct call must skip cleanly without throwing!
        camUpdateMethod.Invoke(camWeather, null);

        // InvocationStub call must also skip cleanly without throwing!
        MethodInfo createCamBind = instanceBindHelper.GetMethod("Create")!.MakeGenericMethod(cameraWeatherType);
        Type closedCamBindType = instanceBindGeneric.MakeGenericType(cameraWeatherType);
        MethodInfo disposeCamBind = closedCamBindType.GetMethod("Dispose")!;
        FieldInfo camHandleField = closedCamBindType.GetField("_instanceHandle", AnyInst)!;
        FieldInfo camIdField = camHandleField.FieldType.GetField("_id", AnyInst)!;
        unsafe
        {
            int bindSize = IntPtr.Size;
            int deSize = Marshal.SizeOf(dEntityType);
            object cb = createCamBind.Invoke(null, new[] { camWeather })!;
            IntPtr deBuf = Marshal.AllocHGlobal(deSize);
            IntPtr bindBuf = Marshal.AllocHGlobal(bindSize);
            IntPtr strides = Marshal.AllocHGlobal(sizeof(int) * 2);
            IntPtr dpBuf = Marshal.AllocHGlobal(IntPtr.Size * 3);
            try
            {
                *(nint*)bindBuf = (nint)camIdField.GetValue(camHandleField.GetValue(cb)!)!;
                ((int*)strides)[0] = deSize;
                ((int*)strides)[1] = bindSize;
                byte** baseArr = (byte**)dpBuf;
                baseArr[0] = (byte*)strides;
                baseArr[1] = (byte*)deBuf;
                baseArr[2] = (byte*)bindBuf;
                camUpdateStub.Invoke(null, new object?[] { Pointer.Box(&baseArr[1], typeof(byte**)), 1, scene, null });
            }
            finally
            {
                disposeCamBind.Invoke(cb, null);
                Marshal.FreeHGlobal(deBuf); Marshal.FreeHGlobal(bindBuf);
                Marshal.FreeHGlobal(strides); Marshal.FreeHGlobal(dpBuf);
            }
        }
        entityInstanceBindType.GetMethod("Dispose")!.Invoke(entityBind, null);
        Console.WriteLine("PASS: Test 2c (CameraWeatherEffectsComponent.UpdateActiveWeatherEvent & InvocationStub skip null/stub planet weather volume)");
    }
}

// =========================================================================
// TEST 3: Render12 RootEntityComponent.OnRemovedFromScene & ShadowPriorityUpdateContext.BeginWarp
// =========================================================================
{
    var coreSystemsType = render12Asm.GetType("Keen.VRage.Render12.Core.CoreSystems", true)!;
    var settingsManagerType = render12Asm.GetType("Keen.VRage.Render12.Core.Systems.SettingsManager", true)!;
    var sceneManagerType = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.SceneManager", true)!;
    var renderViewType = render12Asm.GetType("Keen.VRage.Render12.Primitives.RenderView", true)!;
    var rootEntityContractType = renderAsm.GetType("Keen.VRage.Render.Contracts.RootEntity", true)!;
    var renderIdType = libraryAsm.GetType("Keen.VRage.Library.Utils.RenderId", true)!;
    var bboxType = libraryAsm.GetType("Keen.VRage.Library.Mathematics.BoundingBox", true)!;
    var dcsRenderIdType = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.DCSRenderIdTranslation", true)!;
    var asRenderId = dcsRenderIdType.GetMethod("AsRenderId", AnyStat, new[] { dEntityType })!;

    object renderScene = NewScene("Render12TestScene");
    object settingsMgr = RuntimeHelpers.GetUninitializedObject(settingsManagerType);
    object defaultRv = renderViewType.GetField("Default", AnyStat)?.GetValue(null) ?? Activator.CreateInstance(renderViewType)!;
    settingsManagerType.GetField("_renderView", AnyInst)!.SetValue(settingsMgr, defaultRv);

    object sceneMgr = RuntimeHelpers.GetUninitializedObject(sceneManagerType);
    sceneManagerType.GetField("_scene", AnyInst)!.SetValue(sceneMgr, renderScene);
    // Construct _allEntities and _stagedEntities dictionaries on SceneManager.
    var allEntitiesField = sceneManagerType.GetField("_allEntities", AnyInst)!;
    object allEntities = Activator.CreateInstance(allEntitiesField.FieldType)!;
    allEntitiesField.SetValue(sceneMgr, allEntities);
    var stagedEntitiesField = sceneManagerType.GetField("_stagedEntities", AnyInst)!;
    object stagedEntities = Activator.CreateInstance(stagedEntitiesField.FieldType)!;
    stagedEntitiesField.SetValue(sceneMgr, stagedEntities);

    SpyPatch(coreSystemsType.TypeInitializer!, typeof(RenderRootSkipSpy).GetMethod(nameof(RenderRootSkipSpy.SkipOriginal), AnyStat)!);
    coreSystemsType.GetField("Settings", AnyStat)!.SetValue(null, settingsMgr);
    coreSystemsType.GetField("Scene", AnyStat)!.SetValue(null, sceneMgr);

    var setShadowRoot = settingsManagerType.GetMethod("SetLocalShadowsStreamingRoot", AnyInst)!;
    var setEnvRoot = settingsManagerType.GetMethod("SetLocalEnvironmentRoot", AnyInst)!;
    var getRenderView = settingsManagerType.GetProperty("RenderView", AnyInst)!;
    var getShadowRootProp = renderViewType.GetProperty("LocalShadowsStreamingRoot", AnyInst)!;
    var getEnvRootProp = renderViewType.GetProperty("LocalEnvironmentRoot", AnyInst)!;

    object MakeRootEntityStruct(object renderId)
    {
        object re = Activator.CreateInstance(rootEntityContractType)!;
        rootEntityContractType.GetField("<Id>k__BackingField", AnyInst)!.SetValue(re, renderId);
        return re;
    }

    object? ReadShadowRoot() => getShadowRootProp.GetValue(getRenderView.GetValue(settingsMgr)!);
    object? ReadEnvRoot() => getEnvRootProp.GetValue(getRenderView.GetValue(settingsMgr)!);

    // Test 3a: RootEntityComponent.OnRemovedFromScene postfix clears matching LocalShadowsStreamingRoot & LocalEnvironmentRoot!
    // Use a Harmony prefix on RootEntityComponent.OnRemovedFromScene only in this spy to skip GPU buffer teardown while letting
    // ClientLifecycleGuards's Postfix run with the exact real RootEntityComponent instance.
    object removedRootDEntity = AddDataEntity(renderScene);
    object otherRootDEntity = AddDataEntity(renderScene);
    object removedRenderId = asRenderId.Invoke(null, new[] { removedRootDEntity })!;
    object otherRenderId = asRenderId.Invoke(null, new[] { otherRootDEntity })!;

    object entityDataFieldVal = Activator.CreateInstance(dEntityCtxType, renderScene, removedRootDEntity)!;
    object removedEntity = RuntimeHelpers.GetUninitializedObject(entityType);
    entityDataProp.SetValue(removedEntity, entityDataFieldVal);
    object removedRootComp = RuntimeHelpers.GetUninitializedObject(rootEntityCompType);
    componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(removedRootComp, removedEntity);

    object otherEntity = RuntimeHelpers.GetUninitializedObject(entityType);
    entityDataProp.SetValue(otherEntity, Activator.CreateInstance(dEntityCtxType, renderScene, otherRootDEntity)!);
    object otherRootComp = RuntimeHelpers.GetUninitializedObject(rootEntityCompType);
    componentType.GetField("<Entity>k__BackingField", AnyInst)!.SetValue(otherRootComp, otherEntity);

    SpyPatch(rootEntityCompType.GetMethod("OnRemovedFromScene", AnyInst, Type.EmptyTypes)!,
        typeof(RenderRootSkipSpy).GetMethod(nameof(RenderRootSkipSpy.SkipOriginal), AnyStat)!);

    setShadowRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(removedRenderId), Activator.CreateInstance(vector3Type)! });
    setEnvRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(removedRenderId), Activator.CreateInstance(bboxType)! });
    Check(ReadShadowRoot() != null && ReadEnvRoot() != null, "Setup failed: roots should be set");

    // Removing an UNRELATED root must NOT clear removedRenderId!
    rootEntityCompType.GetMethod("OnRemovedFromScene", AnyInst, Type.EmptyTypes)!.Invoke(otherRootComp, null);
    Check(ReadShadowRoot() != null && ReadEnvRoot() != null, "Removing unrelated RootEntityComponent cleared active streaming roots!");

    // Removing the MATCHING root MUST clear BOTH LocalShadowsStreamingRoot and LocalEnvironmentRoot in SettingsManager._renderView!
    rootEntityCompType.GetMethod("OnRemovedFromScene", AnyInst, Type.EmptyTypes)!.Invoke(removedRootComp, null);
    Check(ReadShadowRoot() == null, "RootEntityComponent.OnRemovedFromScene did not clear LocalShadowsStreamingRoot on SettingsManager._renderView!");
    Check(ReadEnvRoot() == null, "RootEntityComponent.OnRemovedFromScene did not clear LocalEnvironmentRoot on SettingsManager._renderView!");
    Console.WriteLine("PASS: Test 3a (RootEntityComponent.OnRemovedFromScene clears matching LocalShadowsStreamingRoot & LocalEnvironmentRoot)");

    // Test 3b: Exact f845327f crash repro - LocalShadowsStreamingRoot points to a recycled slot holding ParticleEffectEntityComponent!
    object staleDEntity = AddDataEntity(renderScene);
    object staleRenderId = asRenderId.Invoke(null, new[] { staleDEntity })!;

    // Build a real Entity in renderScene that has ParticleEffectEntityComponent (NOT RootEntityComponent) registered in _allEntities.
    object particleComp = RuntimeHelpers.GetUninitializedObject(particleCompType);
    var gpuCompType = render12Asm.GetType("Keen.VRage.Render12.SceneSystem.Components.GPUEntityComponent", true)!;
    var defaultTagGpu = dcsAsm.GetType("Keen.VRage.DCS.Components.DefaultTag`1", true)!.MakeGenericType(gpuCompType);
    object gpuTag = defaultTagGpu.GetMethod("Get", AnyStat)!.Invoke(null, new object[] { Activator.CreateInstance(libraryAsm.GetType("Keen.VRage.Library.Utils.StringId", true)!)! })!;

    object MakeRenderEntityWithComponent(object de, object comp, object tag)
    {
        object ent = RuntimeHelpers.GetUninitializedObject(entityType);
        entityDataProp.SetValue(ent, Activator.CreateInstance(dEntityCtxType, renderScene, de)!);
        Array compsArr = Array.CreateInstance(componentType, 1);
        compsArr.SetValue(comp, 0);
        entityType.GetField("Components", AnyInst)!.SetValue(ent, immutableCreateArr.Invoke(null, new object[] { compsArr })!);

        // CompositionData inherits Dictionary<int, int>; add StringId.ID -> 0 so Entity.TryGet<RootEntityComponent>() sees the component at GPUEntityComponent's default tag!
        object cd = Activator.CreateInstance(compDataType, 1)!;
        int rawId = (int)(tag.GetType().GetField("ID", AnyInst)?.GetValue(tag)
            ?? tag.GetType().GetProperty("ID", AnyInst)?.GetValue(tag)
            ?? tag.GetType().GetFields(AnyInst).First(f => f.FieldType == typeof(int)).GetValue(tag)!);
        ((IDictionary)cd).Add(rawId, 0);
        entityCompDataProp.SetValue(ent, cd);
        return ent;
    }

    object particleEntity = MakeRenderEntityWithComponent(staleDEntity, particleComp, gpuTag);
    allEntitiesField.FieldType.GetMethod("Add", AnyInst)!.Invoke(allEntities, new[] { staleDEntity, particleEntity });
    setShadowRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(staleRenderId), Activator.CreateInstance(vector3Type)! });
    setEnvRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(staleRenderId), Activator.CreateInstance(bboxType)! });
    Check(ReadShadowRoot() != null && ReadEnvRoot() != null, "Expected both streaming roots to be set to recycled particle slot");

    // Test 3b-readonly: Calling ShadowPriorityUpdateContext.BeginWarp() directly (worker thread) MUST NOT throw
    // InvalidCastException, must return ShadowStreamingPosition == null, and MUST NOT mutate SettingsManager._renderView!
    object shadowCtx = Activator.CreateInstance(shadowCtxType)!;
    object warpResult = shadowCtxType.GetMethod("BeginWarp", AnyInst, Type.EmptyTypes)!.Invoke(shadowCtx, null)!;
    object? shadowPos = warpResult.GetType().GetField("ShadowStreamingPosition", AnyInst)!.GetValue(warpResult);
    Check(shadowPos == null, "Expected BeginWarp to return ShadowStreamingPosition == null for recycled non-root slot");
    Check(ReadShadowRoot() != null, "Read-only BeginWarp prefix must NOT mutate SettingsManager._renderView from worker threads");

    // Test 3b-renderthread: SceneManager.Tick() prefix runs on the single render thread BEFORE _scene.Tick(doSync: false)
    // and clears BOTH stale LocalShadowsStreamingRoot and stale LocalEnvironmentRoot!
    SpyPatch(sceneManagerType.GetMethod("Tick", AnyInst, Type.EmptyTypes)!,
        typeof(RenderRootSkipSpy).GetMethod(nameof(RenderRootSkipSpy.SkipOriginal), AnyStat)!);
    sceneManagerType.GetMethod("Tick", AnyInst, Type.EmptyTypes)!.Invoke(sceneMgr, null);
    Check(ReadShadowRoot() == null, "SceneManager.Tick prefix must clear stale LocalShadowsStreamingRoot on render thread");
    Check(ReadEnvRoot() == null, "SceneManager.Tick prefix must clear stale LocalEnvironmentRoot on render thread");
    Console.WriteLine("PASS: Test 3b (BeginWarp read-only skip + SceneManager.Tick clears both stale shadow & environment roots)");

    // Test 3c: Cascade.ComputeCascadeView prefix also clears stale LocalEnvironmentRoot on render thread!
    setEnvRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(staleRenderId), Activator.CreateInstance(bboxType)! });
    Check(ReadEnvRoot() != null, "Expected LocalEnvironmentRoot set before Cascade.ComputeCascadeView check");
    var computeCascadeMethod = cascadeTypeTop.GetMethod("ComputeCascadeView", AnyStat)!;
    SpyPatch(computeCascadeMethod, typeof(RenderRootSkipSpy).GetMethod(nameof(RenderRootSkipSpy.SkipOriginal), AnyStat)!);
    object?[] cascadeArgs = computeCascadeMethod.GetParameters().Select(p =>
    {
        Type t = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
        return t.IsValueType ? Activator.CreateInstance(t) : null;
    }).ToArray();
    computeCascadeMethod.Invoke(null, cascadeArgs);
    Check(ReadEnvRoot() == null, "Cascade.ComputeCascadeView prefix must clear stale LocalEnvironmentRoot");

    // Test 3d: Valid RootEntityComponent in _allEntities OR _stagedEntities MUST NOT be cleared by SanitizeRenderViewRoots!
    object validRootDEntity = AddDataEntity(renderScene);
    object validRootRenderId = asRenderId.Invoke(null, new[] { validRootDEntity })!;
    object validRootComp = RuntimeHelpers.GetUninitializedObject(rootEntityCompType);
    object validRootEntity = MakeRenderEntityWithComponent(validRootDEntity, validRootComp, gpuTag);
    allEntitiesField.FieldType.GetMethod("Add", AnyInst)!.Invoke(allEntities, new[] { validRootDEntity, validRootEntity });

    object stagedRootDEntity = AddDataEntity(renderScene);
    object stagedRootRenderId = asRenderId.Invoke(null, new[] { stagedRootDEntity })!;
    object stagedRootComp = RuntimeHelpers.GetUninitializedObject(rootEntityCompType);
    object stagedRootEntity = MakeRenderEntityWithComponent(stagedRootDEntity, stagedRootComp, gpuTag);
    stagedEntitiesField.FieldType.GetMethod("Add", AnyInst)!.Invoke(stagedEntities, new[] { stagedRootDEntity, stagedRootEntity });

    setShadowRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(validRootRenderId), Activator.CreateInstance(vector3Type)! });
    setEnvRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(stagedRootRenderId), Activator.CreateInstance(bboxType)! });

    bool sanitized = (bool)lifecycleGuardsType.GetMethod("SanitizeRenderViewRoots", AnyStat)!.Invoke(null, null)!;
    Check(!sanitized, "Valid RootEntityComponent in _allEntities or _stagedEntities must NOT be cleared!");
    Check(ReadShadowRoot() != null && ReadEnvRoot() != null, "Valid _allEntities / _stagedEntities roots were unexpectedly cleared!");

    // Test 3e: Missing RenderId (absent from both _allEntities and _stagedEntities) MUST be cleared cleanly!
    object missingDEntity = AddDataEntity(renderScene);
    object missingRenderId = asRenderId.Invoke(null, new[] { missingDEntity })!;
    setShadowRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(missingRenderId), Activator.CreateInstance(vector3Type)! });
    setEnvRoot.Invoke(settingsMgr, new object?[] { MakeRootEntityStruct(missingRenderId), Activator.CreateInstance(bboxType)! });
    bool sanitizedMissing = (bool)lifecycleGuardsType.GetMethod("SanitizeRenderViewRoots", AnyStat)!.Invoke(null, null)!;
    Check(sanitizedMissing && ReadShadowRoot() == null && ReadEnvRoot() == null, "Missing RenderId should clear both roots cleanly");
    Console.WriteLine("PASS: Test 3c + 3d + 3e (Cascade.ComputeCascadeView guard; _allEntities & _stagedEntities preserved; missing RenderId cleared)");
}

Console.WriteLine("ALL CLIENT LIFECYCLE GUARDS CHECKS PASSED");

public static class LogSpy
{
    public static List<string>? Infos;
    public static List<string>? Warns;
    public static bool OnInfo(string message) { Infos?.Add(message); return false; }
    public static bool OnWarn(string message) { Warns?.Add(message); return false; }
}

public static class RenderRootSkipSpy
{
    public static bool SkipOriginal() => false;
}

public static class LinuxNativeMemoryShim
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

public class FakeEntityTriggerProxy : DispatchProxy
{
    public object? EntitiesReader;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "get_Entities") return EntitiesReader;
        return null;
    }
}

public static class FakeEntityTriggerFactory
{
    public static object Create(Type iface, object reader)
    {
        var m = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!
            .MakeGenericMethod(iface, typeof(FakeEntityTriggerProxy));
        object proxy = m.Invoke(null, null)!;
        ((FakeEntityTriggerProxy)proxy).EntitiesReader = reader;
        return proxy;
    }
}
