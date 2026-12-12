using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

if (args.Length != 2)
	throw new ArgumentException("Usage: VoxelBatchChecks <Game2 directory> <Y51_SE2Online.dll>");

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

var runtime = Directory.GetFiles(gameDir, "*.dll").Select(Path.GetFileNameWithoutExtension)
	.Where(n => n != null && (n.StartsWith("VRage.", StringComparison.Ordinal) || n.StartsWith("Game2.", StringComparison.Ordinal))
		&& !new[] { "Editor", "Content", "Generator", "ShaderBuilder", "CodeAnalysis", "Native", "Windows" }.Any(n.Contains))
	.Select(n => Assembly.Load(n!)).ToArray();

var libraryAsm = Assembly.Load("VRage.Library");
var dcsAsm = Assembly.Load("VRage.DCS");
var coreAsm = Assembly.Load("VRage.Core");
var coreGameAsm = Assembly.Load("VRage.Core.Game");
var mpAsm = Assembly.Load("VRage.Multiplayer");
var voxelsAsm = Assembly.Load("VRage.Voxels");
var voxelsClientAsm = Assembly.Load("VRage.Voxels.Client");
var pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);
var harmonyAsm = Assembly.Load("0Harmony");

var metadataMgrType = libraryAsm.GetType("Keen.VRage.Library.Reflection.MetadataManager", true)!;
var singletonGeneric = libraryAsm.GetType("Keen.VRage.Library.Utils.Singleton`1", true)!;
object GetSingleton(Type t) => singletonGeneric.MakeGenericType(t).GetProperty("Instance")!.GetValue(null)!;
var metadataMgr = GetSingleton(metadataMgrType);
metadataMgrType.GetMethod("PushContext", [typeof(IEnumerable<Assembly>)])!.Invoke(metadataMgr, [runtime]);

// Capture GameLog output to verify KeenGuards installs both voxel guards cleanly.
var logMessages = new List<string>();
var gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", true)!;
var gameLog = gameLogType.GetField("Instance", BindingFlags.Static | BindingFlags.Public)!.GetValue(null)!;

var harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", true)!;
object harmony = Activator.CreateInstance(harmonyType, "SE2Online.VoxelBatchChecks")!;

// Capture log warnings by installing a prefix spy on GameLog.Warn.
var harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", true)!;
object NewHarmonyMethod(MethodInfo m) => Activator.CreateInstance(harmonyMethodType, m)!;

void PatchMethod(MethodInfo target, MethodInfo? prefix = null, MethodInfo? postfix = null)
{
	harmonyType.GetMethod("Patch", [typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType])!
		.Invoke(harmony, [target, prefix != null ? NewHarmonyMethod(prefix) : null, postfix != null ? NewHarmonyMethod(postfix) : null, null, null]);
}

PatchMethod(gameLogType.GetMethod("Warn", [typeof(string)])!, prefix: typeof(LogSpy).GetMethod(nameof(LogSpy.OnWarn), BindingFlags.Static | BindingFlags.Public)!);
LogSpy.Warnings = logMessages;

var keenGuardsType = pluginAsm.GetType("Y51_SE2Online.KeenNetcode.KeenGuards", true)!;
keenGuardsType.GetMethod("Install", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [harmony]);

const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

// ---------------------------------------------------------------------------
// 1. Verify all 14 new guard patch targets on real VRage.Voxels.Client types
// ---------------------------------------------------------------------------
var dynVoxelRenderType = voxelsClientAsm.GetType("Keen.VRage.Voxels.Client.Components.DynamicVoxelRenderComponent", true)!;
var dynVoxelStorageType = voxelsAsm.GetType("Keen.VRage.Voxels.Components.DynamicVoxelStorageComponent", true)!;
var voxelRenderType = voxelsClientAsm.GetType("Keen.VRage.Voxels.Client.Components.VoxelRenderComponent", true)!;
var voxelUpdateSessionType = voxelsClientAsm.GetType("Keen.VRage.Voxels.Client.Components.VoxelRenderUpdateSessionComponent", true)!;
var voxelClipmapType = voxelsClientAsm.GetType("Keen.VRage.Voxels.Client.Clipmap.VoxelClipmap", true)!;
var voxelRenderTargetType = voxelsClientAsm.GetType("Keen.VRage.Voxels.Client.Render.VoxelRenderTarget", true)!;
var weakEntityRefType = coreGameAsm.GetType("Keen.VRage.Core.Game.Utils.WeakEntityReference", true)!;
var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
var compDataType = dcsAsm.GetType("Keen.VRage.DCS.Components.CompositionData", true)!;

Check(!logMessages.Any(w => w.Contains("dynamic voxel stub anchor", StringComparison.Ordinal) || w.Contains("voxel uninitialized clipmap", StringComparison.Ordinal)),
	"KeenGuards reported failed voxel guard installation: " + string.Join(" | ", logMessages));

var getPatchInfo = harmonyType.GetMethod("GetPatchInfo", [typeof(MethodBase)])!;
MethodInfo[] guardedMethods =
[
	dynVoxelRenderType.GetMethod("CreateVoxelRenderSetup", AnyInstance, Type.EmptyTypes)!,
	dynVoxelRenderType.GetMethod("CreateRenderDataBuilder", AnyInstance)!,
	voxelRenderType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", AnyInstance, Type.EmptyTypes)!,
	voxelRenderType.GetMethod("PostProcessCells", AnyInstance, Type.EmptyTypes)!,
	voxelRenderType.GetMethod("PostProcessCells_InvocationStub", AnyStatic)!,
	voxelRenderType.GetMethod("UpdatePosition", AnyInstance, Type.EmptyTypes)!,
	voxelRenderType.GetMethod("UpdatePosition_InvocationStub", AnyStatic)!,
	voxelRenderType.GetMethod("RebuildMesh", AnyInstance)!,
	voxelRenderType.GetMethod("OnAODefinitionReloaded", AnyInstance)!,
	voxelRenderType.GetMethod("UpdateClipmapQuality", AnyInstance, Type.EmptyTypes)!,
	voxelRenderType.GetMethod("SetVisible", AnyInstance, [typeof(bool)])!,
	voxelRenderType.GetProperty("FreezeClipmap", AnyInstance)!.GetMethod!,
	voxelRenderType.GetProperty("FreezeClipmap", AnyInstance)!.SetMethod!,
	voxelRenderType.GetMethod("WaitClipmapWorkCompleted", AnyInstance, Type.EmptyTypes)!,
];
foreach (MethodInfo m in guardedMethods)
{
	object? info = getPatchInfo.Invoke(null, [m]);
	Check(info != null, $"Missing Harmony patch info on {m.DeclaringType!.Name}.{m.Name}");
}
Console.WriteLine("PASS: 14 of 14 voxel guard targets patched on VRage.Voxels.Client");

// ---------------------------------------------------------------------------
// 2. Fix C: DynamicVoxelRenderComponent with uninitialized Entity stub Anchor
// ---------------------------------------------------------------------------
object NewStubEntity() => RuntimeHelpers.GetUninitializedObject(entityType);

object NewInitializedEntity()
{
	object ent = RuntimeHelpers.GetUninitializedObject(entityType);
	object compData = Activator.CreateInstance(compDataType, [0])!;
	entityType.GetProperty("CompositionData", AnyInstance)!.GetSetMethod(true)!.Invoke(ent, [compData]);
	return ent;
}

object CreateDynStorageWithAnchor(object? anchor)
{
	object storage = RuntimeHelpers.GetUninitializedObject(dynVoxelStorageType);
	object weakRef = Activator.CreateInstance(weakEntityRefType)!;
	weakEntityRefType.GetProperty("IsActive")!.SetValue(weakRef, false);
	weakEntityRefType.GetProperty("Entity")!.SetValue(weakRef, anchor);
	dynVoxelStorageType.GetField("_anchor", AnyInstance)!.SetValue(storage, weakRef);
	return storage;
}

object stubAnchor = NewStubEntity();
object dynStorage = CreateDynStorageWithAnchor(stubAnchor);
object dynRender = RuntimeHelpers.GetUninitializedObject(dynVoxelRenderType);
dynVoxelRenderType.GetField("_storage", AnyInstance)!.SetValue(dynRender, dynStorage);

var createSetup = dynVoxelRenderType.GetMethod("CreateVoxelRenderSetup", AnyInstance, Type.EmptyTypes)!;
var createBuilder = dynVoxelRenderType.GetMethod("CreateRenderDataBuilder", AnyInstance)!;

object setupResult = createSetup.Invoke(dynRender, null)!;
Check(setupResult != null, "CreateVoxelRenderSetup returned null");
Check(dynVoxelStorageType.GetProperty("Anchor")!.GetValue(dynStorage) == null,
	"CreateVoxelRenderSetup did not clear stub Anchor");

// Re-arm stub anchor and verify CreateRenderDataBuilder too (exact crash method from report 344b12e5).
weakEntityRefType.GetProperty("Entity")!.SetValue(dynVoxelStorageType.GetField("_anchor", AnyInstance)!.GetValue(dynStorage)!, stubAnchor);
object defaultModelTarget = Enum.ToObject(voxelRenderTargetType, 0);
object builderResult = createBuilder.Invoke(dynRender, [defaultModelTarget])!;
Check(builderResult != null && builderResult.GetType().Name.Contains("DefaultRenderDataBuilder", StringComparison.Ordinal),
	$"CreateRenderDataBuilder returned unexpected type: {builderResult?.GetType().Name ?? "null"}");
Check(dynVoxelStorageType.GetProperty("Anchor")!.GetValue(dynStorage) == null,
	"CreateRenderDataBuilder did not clear stub Anchor");

// Non-stub entity (with initialized empty CompositionData) must NOT be wiped by DynamicVoxelStubAnchorPrefix.
object realAnchor = NewInitializedEntity();
weakEntityRefType.GetProperty("Entity")!.SetValue(dynVoxelStorageType.GetField("_anchor", AnyInstance)!.GetValue(dynStorage)!, realAnchor);
_ = createSetup.Invoke(dynRender, null);
Check(ReferenceEquals(dynVoxelStorageType.GetProperty("Anchor")!.GetValue(dynStorage), realAnchor),
	"Non-stub entity Anchor was unexpectedly cleared");
Console.WriteLine("PASS: Fix C (DynamicVoxelRenderComponent clears stub Anchor cleanly and falls back without NRE)");

// ---------------------------------------------------------------------------
// 3. Fix D: VoxelRenderComponent null _clipmap guards + UnregisterClipmap safety + InvocationStubs
// ---------------------------------------------------------------------------
object updateSession = RuntimeHelpers.GetUninitializedObject(voxelUpdateSessionType);
var listType = typeof(List<>).MakeGenericType(voxelRenderType);
var dictType = typeof(Dictionary<,>).MakeGenericType(voxelRenderType, typeof(int));
IList regList = (IList)Activator.CreateInstance(listType)!;
IDictionary regDict = (IDictionary)Activator.CreateInstance(dictType)!;
object sentinelHealthy = RuntimeHelpers.GetUninitializedObject(voxelRenderType);
voxelRenderType.GetField("_clipmap", AnyInstance)!.SetValue(sentinelHealthy, RuntimeHelpers.GetUninitializedObject(voxelClipmapType));
regList.Add(sentinelHealthy);
regDict.Add(sentinelHealthy, 0);
voxelUpdateSessionType.GetField("_renderComponents", AnyInstance)!.SetValue(updateSession, regList);
voxelUpdateSessionType.GetField("_renderComponentIndexes", AnyInstance)!.SetValue(updateSession, regDict);

object brokenVoxel = RuntimeHelpers.GetUninitializedObject(voxelRenderType);
voxelRenderType.GetField("UpdateSession", AnyInstance)!.SetValue(brokenVoxel, updateSession);

// OnBeforeRemovedFromScene must skip AND preserve sentinelHealthy at index 0.
var onBeforeRemoved = voxelRenderType.GetMethod("Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", AnyInstance, Type.EmptyTypes)!;
onBeforeRemoved.Invoke(brokenVoxel, null);
Check(regList.Count == 1 && ReferenceEquals(regList[0], sentinelHealthy),
	"OnBeforeRemovedFromScene corrupted VoxelRenderUpdateSessionComponent._renderComponents when _clipmap == null");

// Direct null-clipmap guards.
voxelRenderType.GetMethod("PostProcessCells", AnyInstance, Type.EmptyTypes)!.Invoke(brokenVoxel, null);
voxelRenderType.GetMethod("UpdatePosition", AnyInstance, Type.EmptyTypes)!.Invoke(brokenVoxel, null);
voxelRenderType.GetMethod("RebuildMesh", AnyInstance)!.Invoke(brokenVoxel,
	[Activator.CreateInstance(voxelRenderType.GetMethod("RebuildMesh", AnyInstance)!.GetParameters()[0].ParameterType)!,
	 Activator.CreateInstance(voxelRenderType.GetMethod("RebuildMesh", AnyInstance)!.GetParameters()[1].ParameterType)!,
	 Enum.ToObject(voxelRenderType.GetMethod("RebuildMesh", AnyInstance)!.GetParameters()[2].ParameterType, 0),
	 Enum.ToObject(voxelRenderType.GetMethod("RebuildMesh", AnyInstance)!.GetParameters()[3].ParameterType, 0)]);
voxelRenderType.GetMethod("OnAODefinitionReloaded", AnyInstance)!.Invoke(brokenVoxel, [null, Enum.ToObject(voxelRenderType.GetMethod("OnAODefinitionReloaded", AnyInstance)!.GetParameters()[1].ParameterType, 0)]);
voxelRenderType.GetMethod("UpdateClipmapQuality", AnyInstance, Type.EmptyTypes)!.Invoke(brokenVoxel, null);
voxelRenderType.GetMethod("SetVisible", AnyInstance, [typeof(bool)])!.Invoke(brokenVoxel, [true]);

var freezeProp = voxelRenderType.GetProperty("FreezeClipmap", AnyInstance)!;
Check((bool)freezeProp.GetValue(brokenVoxel)! == false, "FreezeClipmap getter should return false when _clipmap == null");
freezeProp.SetValue(brokenVoxel, true);

object waitTask = voxelRenderType.GetMethod("WaitClipmapWorkCompleted", AnyInstance, Type.EmptyTypes)!.Invoke(brokenVoxel, null)!;
var kTaskType = libraryAsm.GetType("Keen.VRage.Library.Threading.Task", true)!;
Check((bool)kTaskType.GetProperty("IsCompleted")!.GetValue(waitTask)!, "WaitClipmapWorkCompleted must return completed Task when _clipmap == null");

// InvocationStub mixed-chunk test with real unsafe __dataPointers + InstanceBind<VoxelRenderComponent>.
var instanceBindGeneric = dcsAsm.GetType("Keen.VRage.DCS.CoreData.InstanceBind`1", true)!;
var instanceBindHelper = dcsAsm.GetType("Keen.VRage.DCS.CoreData.InstanceBind", true)!;
MethodInfo createBindGeneric = instanceBindHelper.GetMethod("Create")!.MakeGenericMethod(voxelRenderType);
MethodInfo disposeBind = instanceBindGeneric.MakeGenericType(voxelRenderType).GetMethod("Dispose")!;
object healthyVoxel = RuntimeHelpers.GetUninitializedObject(voxelRenderType);
voxelRenderType.GetField("_clipmap", AnyInstance)!.SetValue(healthyVoxel, RuntimeHelpers.GetUninitializedObject(voxelClipmapType));

// Spy on healthyVoxel only via Harmony prefix returning false so healthyVoxel proves it ran cleanly without GPU state.
VoxelSpy.HealthyTarget = healthyVoxel;
PatchMethod(voxelRenderType.GetMethod("PostProcessCells", AnyInstance, Type.EmptyTypes)!,
	prefix: typeof(VoxelSpy).GetMethod(nameof(VoxelSpy.OnPostProcess), AnyStatic)!);
PatchMethod(voxelRenderType.GetMethod("UpdatePosition", AnyInstance, Type.EmptyTypes)!,
	prefix: typeof(VoxelSpy).GetMethod(nameof(VoxelSpy.OnUpdatePos), AnyStatic)!);

var postStub = voxelRenderType.GetMethod("PostProcessCells_InvocationStub", AnyStatic)!;
var updateStub = voxelRenderType.GetMethod("UpdatePosition_InvocationStub", AnyStatic)!;

unsafe
{
	int bindSize = IntPtr.Size; // InstanceBind<T> wraps a single ReferenceHandle<T> (nint _id).
	Type closedBindType = instanceBindGeneric.MakeGenericType(voxelRenderType);
	FieldInfo handleField = closedBindType.GetField("_instanceHandle", AnyInstance)!;
	FieldInfo idField = handleField.FieldType.GetField("_id", AnyInstance)!;
	void WriteBind(IntPtr dst, object bind) => *(nint*)dst = (nint)idField.GetValue(handleField.GetValue(bind)!)!;

	// Chunk 1: [brokenVoxel, healthyVoxel] for PostProcessCells_InvocationStub
	object b0 = createBindGeneric.Invoke(null, [brokenVoxel])!;
	object b1 = createBindGeneric.Invoke(null, [healthyVoxel])!;
	IntPtr deBuf = Marshal.AllocHGlobal(32);
	IntPtr bindBuf = Marshal.AllocHGlobal(bindSize * 3);
	IntPtr stridesPtr = Marshal.AllocHGlobal(sizeof(int) * 2);
	IntPtr maskPtr = Marshal.AllocHGlobal(sizeof(ulong) * 2);
	IntPtr dpBuf = Marshal.AllocHGlobal(IntPtr.Size * 4);
	try
	{
		((int*)stridesPtr)[0] = 8;
		((int*)stridesPtr)[1] = bindSize;
		WriteBind(bindBuf, b0);
		WriteBind(bindBuf + bindSize, b1);

		byte** baseArr = (byte**)dpBuf;
		baseArr[0] = (byte*)maskPtr;      // index -2 relative to dataPointers = &baseArr[2]
		baseArr[1] = (byte*)stridesPtr;   // index -1
		baseArr[2] = (byte*)deBuf;        // dataPointers[0]
		baseArr[3] = (byte*)bindBuf;      // dataPointers[1]
		byte** dataPointers = &baseArr[2];

		VoxelSpy.PostProcessHits = 0;
		VoxelSpy.BrokenHit = false;
		postStub.Invoke(null, [Pointer.Box(dataPointers, typeof(byte**)), 2, null, null]);
		Check(!VoxelSpy.BrokenHit, "PostProcessCells_InvocationStub entered PostProcessCells on broken null-clipmap instance");
		Check(VoxelSpy.PostProcessHits == 1, $"PostProcessCells_InvocationStub expected 1 healthy hit, got {VoxelSpy.PostProcessHits}");

		// Chunk 2: [brokenInactive, brokenActive, healthyActive] for UpdatePosition_InvocationStub with mask 0b110
		object b2 = createBindGeneric.Invoke(null, [healthyVoxel])!;
		WriteBind(bindBuf, b0);
		WriteBind(bindBuf + bindSize, b0);
		WriteBind(bindBuf + bindSize * 2, b2);
		*((ulong*)maskPtr) = 0b110UL; // slot 0 inactive, slot 1 broken active, slot 2 healthy active
		baseArr[2] = (byte*)deBuf;
		baseArr[3] = (byte*)bindBuf;

		VoxelSpy.UpdatePosHits = 0;
		VoxelSpy.BrokenHit = false;
		updateStub.Invoke(null, [Pointer.Box(dataPointers, typeof(byte**)), 3, null, null]);
		Check(!VoxelSpy.BrokenHit, "UpdatePosition_InvocationStub entered UpdatePosition on broken instance");
		Check(VoxelSpy.UpdatePosHits == 1, $"UpdatePosition_InvocationStub expected 1 healthy hit, got {VoxelSpy.UpdatePosHits}");

		disposeBind.Invoke(b2, null);
	}
	finally
	{
		disposeBind.Invoke(b0, null);
		disposeBind.Invoke(b1, null);
		Marshal.FreeHGlobal(dpBuf);
		Marshal.FreeHGlobal(maskPtr);
		Marshal.FreeHGlobal(stridesPtr);
		Marshal.FreeHGlobal(bindBuf);
		Marshal.FreeHGlobal(deBuf);
	}
}
Console.WriteLine("PASS: Fix D (VoxelRenderComponent null _clipmap guards + UnregisterClipmap preservation + InvocationStubs)");

// ---------------------------------------------------------------------------
// 4. Fix A & Fix B: Y51ClientTransport ordering, blob concurrency & failed stub cleanup
// ---------------------------------------------------------------------------
var pump = new SingleThreadSyncContext();
var prevSync = SynchronizationContext.Current;
SynchronizationContext.SetSynchronizationContext(pump);
try
{
	RunClientTransportChecks(pluginAsm, dcsAsm, coreGameAsm, libraryAsm, mpAsm, harmonyAsm, harmony, harmonyType, harmonyMethodType, pump, metadataMgr, singletonGeneric);
}
finally
{
	SynchronizationContext.SetSynchronizationContext(prevSync);
}

static void RunClientTransportChecks(
	Assembly pluginAsm, Assembly dcsAsm, Assembly coreGameAsm, Assembly libraryAsm, Assembly mpAsm,
	Assembly harmonyAsm, object harmony, Type harmonyType, Type harmonyMethodType,
	SingleThreadSyncContext pump, object metadataMgr, Type singletonGeneric)
{
	const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
	var clientCompType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.ReplicationClientSessionComponent", true)!;
	var repSessType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.ReplicationSessionComponent", true)!;
	var replayCtxType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.InProcess.ReplayContext", true)!;
	var ownHostType = pluginAsm.GetType("Y51_SE2Online.Engine.OwnHost", true)!;
	var clientTransportType = pluginAsm.GetType("Y51_SE2Online.Engine.Y51ClientTransport", true)!;
	var ownUnitsType = pluginAsm.GetType("Y51_SE2Online.Engine.OwnUnits", true)!;
	var stubType = ownUnitsType.GetNestedType("Stub", AnyInst | BindingFlags.Public)!;
	var stubKindType = ownUnitsType.GetNestedType("StubKind", AnyInst | BindingFlags.Public)!;
	var netIdType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.NetworkId", true)!;
	var targetCtxType = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.ReplicationTargetContext", true)!;
	var clientIdType = mpAsm.GetType("Keen.VRage.Multiplayer.ClientId", true)!;
	var ownIdsType = pluginAsm.GetType("Y51_SE2Online.Engine.OwnIds", true)!;
	var entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", true)!;
	var compDataType = dcsAsm.GetType("Keen.VRage.DCS.Components.CompositionData", true)!;
	var blobStubType = mpAsm.GetType("Keen.VRage.Multiplayer.Replications.DataOffloading.BlobReplicationData+Stub", true)!;
	var kTaskType = libraryAsm.GetType("Keen.VRage.Library.Threading.Task", true)!;
	var kTaskImplicit = kTaskType.GetMethod("op_Implicit", [typeof(Task)])!;
	var lifetimeAdapterType = dcsAsm.GetType("Keen.VRage.DCS.Components.EntityLifetimeAdapter", true)!;
	var entityLifetimeIntf = dcsAsm.GetType("Keen.VRage.DCS.Components.IEntityLifetime", true)!;
	var ownHostSessionCtxType = ownHostType.GetNestedType("SessionContext", AnyInst | BindingFlags.NonPublic)!;
	var defMgrType = libraryAsm.GetType("Keen.VRage.Library.Definitions.DefinitionManager", true)!;
	var defSerCtxType = libraryAsm.GetType("Keen.VRage.Library.Definitions.DefinitionManagerDefinitionSerializationContext", true)!;

	// Initialize Keen's thread-local BumpAllocator once for the BinaryArchiveReader on the test thread.
	var bumpAllocType = libraryAsm.GetType("Keen.VRage.Library.Memory.BumpAllocator", true)!;
	object bumpInst = bumpAllocType.GetProperty("Instance", AnyStatic)!.GetValue(null)!;
	bumpAllocType.GetMethod("InitIfRequired", AnyInst)!.Invoke(bumpInst, null);

	// On Linux, Keen's VRage.Library NativeMemory throws PlatformNotSupportedException outside Windows.
	// Shim Allocate/GetAllocationSize/Free in the test harness so Keen's real BinaryArchiveWriter/Reader run cleanly.
	var nativeMemType = libraryAsm.GetType("Keen.VRage.Library.Memory.NativeMemory", true)!;
	void PatchStatic(MethodInfo target, MethodInfo prefix) =>
		harmonyType.GetMethod("Patch", [typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType])!
			.Invoke(harmony, [target, Activator.CreateInstance(harmonyMethodType, prefix)!, null, null, null]);
	PatchStatic(nativeMemType.GetMethod("Allocate", AnyStatic)!, typeof(NativeMemSpy).GetMethod(nameof(NativeMemSpy.AllocatePrefix), AnyStatic)!);
	PatchStatic(nativeMemType.GetMethod("GetAllocationSize", AnyStatic)!, typeof(NativeMemSpy).GetMethod(nameof(NativeMemSpy.GetSizePrefix), AnyStatic)!);
	PatchStatic(nativeMemType.GetMethod("Free", AnyStatic)!, typeof(NativeMemSpy).GetMethod(nameof(NativeMemSpy.FreePrefix), AnyStatic)!);

	// Install test-only lifetime adapter stub returning non-expired IEntityLifetime for our harness _client.
	LifetimeSpy.FakeLifetime = TestLifetimeProxy.Create(entityLifetimeIntf);
	var captureMethod = lifetimeAdapterType.GetMethod("CaptureLifetimeHandle", AnyInst)!;
	object hmPrefix = Activator.CreateInstance(harmonyMethodType, typeof(LifetimeSpy).GetMethod(nameof(LifetimeSpy.CapturePrefix), BindingFlags.Static | BindingFlags.Public)!)!;
	harmonyType.GetMethod("Patch", [typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType])!
		.Invoke(harmony, [captureMethod, hmPrefix, null, null, null]);

	// Spy on OwnUnits.ReadPayload to observe exact execution timing of deferred ReadPayload calls.
	var timeline = new List<string>();
	ReadPayloadSpy.Timeline = timeline;
	object rpPrefix = Activator.CreateInstance(harmonyMethodType, typeof(ReadPayloadSpy).GetMethod(nameof(ReadPayloadSpy.OnReadPayload), BindingFlags.Static | BindingFlags.Public)!)!;
	harmonyType.GetMethod("Patch", [typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType])!
		.Invoke(harmony, [ownUnitsType.GetMethod("ReadPayload", BindingFlags.Static | BindingFlags.Public)!, rpPrefix, null, null, null]);

	// Initialize mock OwnHost without running a full ECS World.
	object host = RuntimeHelpers.GetUninitializedObject(ownHostType);
	object clientComp = RuntimeHelpers.GetUninitializedObject(clientCompType);
	clientCompType.GetField("_replicationHandlers", AnyInst)!.SetValue(clientComp, new Dictionary<Type, object>());
	clientCompType.GetField("_replicationStubFactories", AnyInst)!.SetValue(clientComp, new Dictionary<Type, object>());
	var scField = repSessType.GetField("_serializationConfigurators", AnyInst)!;
	scField.SetValue(clientComp, Activator.CreateInstance(scField.FieldType)!);

	var replayCtor = replayCtxType.GetConstructors(AnyInst)[0];
	object replay = replayCtor.Invoke(replayCtor.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray());
	object ids = Activator.CreateInstance(ownIdsType)!;
	object defMgr = singletonGeneric.MakeGenericType(defMgrType).GetProperty("Instance")!.GetValue(null)!;
	object defSerCtx = Activator.CreateInstance(defSerCtxType, [defMgr])!;
	object sessionCtx = RuntimeHelpers.GetUninitializedObject(ownHostSessionCtxType);

	ownHostType.GetField("IsServer", AnyInst)!.SetValue(host, false);
	ownHostType.GetField("Replication", AnyInst)!.SetValue(host, clientComp);
	ownHostType.GetField("Replay", AnyInst)!.SetValue(host, replay);
	ownHostType.GetField("Ids", AnyInst)!.SetValue(host, ids);
	var removedField = ownHostType.GetField("_removed", AnyInst)!;
	removedField.SetValue(host, Activator.CreateInstance(removedField.FieldType)!);
	ownHostType.GetField("_definitions", AnyInst)!.SetValue(host, defSerCtx);
	ownHostType.GetField("_sessionContext", AnyInst)!.SetValue(host, sessionCtx);

	var acks = new List<ulong>();
	Func<byte[], bool> sendFn = _ => true;
	object transport = Activator.CreateInstance(clientTransportType, [host, sendFn])!;

	// Intercept EnqueueReplicationPacket via Harmony postfix on OwnUnits.WriteAck to capture Ack order cleanly!
	AckSpy.Acked = acks;
	object ackPrefix = Activator.CreateInstance(harmonyMethodType, typeof(AckSpy).GetMethod(nameof(AckSpy.OnWriteAck), BindingFlags.Static | BindingFlags.Public)!)!;
	harmonyType.GetMethod("Patch", [typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType])!
		.Invoke(harmony, [ownUnitsType.GetMethod("WriteAck", BindingFlags.Static | BindingFlags.Public)!, ackPrefix, null, null, null]);

	// Dynamic handlers implementing IReplicationHandler<Entity, string>, IReplicationHandler<Entity>, IReplicationHandler<Blob.Stub, string>.
	var pendingInits = new Queue<(string Tag, TaskCompletionSource? Tcs, bool MarkBuilt, Exception? SyncThrow)>();
	var destroyedEntities = new List<object>();
	int blobInits = 0;

	object MakeStubEntity() => RuntimeHelpers.GetUninitializedObject(entityType);

	object entityHandler = DynamicReplicationHandlerFactory.CreateHandler(
		mpAsm, entityType, typeof(string),
		allocStub: _ => MakeStubEntity(),
		initAsync: (objs, payload) =>
		{
			string tag = (string)payload;
			timeline.Add("init-start:" + tag);
			var step = pendingInits.Dequeue();
			Check(step.Tag == tag, $"Expected init tag '{step.Tag}', got '{tag}'");
			if (step.SyncThrow != null) throw step.SyncThrow;
			Task t = step.Tcs!.Task.ContinueWith(prev =>
			{
				if (prev.IsFaulted)
					System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(prev.Exception!.InnerException!).Throw();
				if (step.MarkBuilt)
				{
					object cd = Activator.CreateInstance(compDataType, [0])!;
					foreach (object obj in objs)
						entityType.GetProperty("CompositionData", AnyInst)!.GetSetMethod(true)!.Invoke(obj, [cd]);
				}
				timeline.Add("init-done:" + tag);
			}, TaskScheduler.FromCurrentSynchronizationContext());
			return kTaskImplicit.Invoke(null, [t])!;
		},
		destroyAsync: objs =>
		{
			timeline.Add("destroy-start:" + objs.Length);
			destroyedEntities.AddRange(objs);
			timeline.Add("destroy-done:" + objs.Length);
			return kTaskImplicit.Invoke(null, [Task.CompletedTask])!;
		});

	object blobHandler = DynamicReplicationHandlerFactory.CreateHandler(
		mpAsm, blobStubType, typeof(string),
		allocStub: _ => throw new NotSupportedException(),
		initAsync: (_, payload) =>
		{
			timeline.Add("blob-init:" + payload);
			blobInits++;
			return kTaskImplicit.Invoke(null, [Task.CompletedTask])!;
		},
		destroyAsync: _ => kTaskImplicit.Invoke(null, [Task.CompletedTask])!);

	var hDict = (IDictionary)clientCompType.GetField("_replicationHandlers", AnyInst)!.GetValue(clientComp)!;
	var fDict = (IDictionary)clientCompType.GetField("_replicationStubFactories", AnyInst)!.GetValue(clientComp)!;
	var iRepHandler1 = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.IReplicationHandler`1", true)!;
	var iRepHandler2 = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.IReplicationHandler`2", true)!;
	hDict[iRepHandler2.MakeGenericType(entityType, typeof(string))] = entityHandler;
	fDict[iRepHandler1.MakeGenericType(entityType)] = entityHandler;
	hDict[iRepHandler2.MakeGenericType(blobStubType, typeof(string))] = blobHandler;

	// Build real wire replication units via OwnUnits.WriteBatch / OwnUnits.WriteDestroy.
	var ctxMethod = ownHostType.GetMethod("Contexts", AnyInst)!;
	object targetCtx = clientTransportType.GetField("TargetContext", AnyInst)!.GetValue(transport)!;
	object EmptyServices() => ctxMethod.Invoke(host, [targetCtx, null])!;
	var writeBatch = ownUnitsType.GetMethod("WriteBatch", BindingFlags.Static | BindingFlags.Public)!;
	var writeDestroy = ownUnitsType.GetMethod("WriteDestroy", BindingFlags.Static | BindingFlags.Public)!;
	var handleRep = clientTransportType.GetMethod("HandleReplication", AnyInst)!;
	var tryGetObj = ownIdsType.GetMethod("TryGetObject", AnyInst)!;
	var buildingProp = clientTransportType.GetProperty("Building", AnyInst)!;

	object MakeStub(int kind, ulong id) => Activator.CreateInstance(stubType, [Enum.ToObject(stubKindType, kind), id, null])!;
	Array StubArray(params object[] items)
	{
		var arr = Array.CreateInstance(stubType, items.Length);
		for (int i = 0; i < items.Length; i++) arr.SetValue(items[i], i);
		return arr;
	}
	byte[] BuildEntityBatch(ulong batch, string payload, params ulong[] idsToMake)
		=> (byte[])writeBatch.Invoke(null, [batch, entityType, typeof(string), StubArray(idsToMake.Select(i => MakeStub(0, i)).ToArray()), payload, EmptyServices()])!;
	byte[] BuildBlobBatch(ulong batch, string payload)
		=> (byte[])writeBatch.Invoke(null, [batch, blobStubType, typeof(string), StubArray(), payload, EmptyServices()])!;
	byte[] BuildDestroyBatch(ulong batch, params ulong[] idsToDestroy)
		=> (byte[])writeDestroy.Invoke(null, [batch, entityType, idsToDestroy.ToArray()])!;

	// Scenario A1 + A3: Queue Batch #1 (Entity 101, blocked), Blob Batch #2 (concurrent!), Batch #3 (Entity 102, queued behind #1).
	timeline.Clear();
	acks.Clear();
	var tcs1 = new TaskCompletionSource();
	var tcs3 = new TaskCompletionSource();
	pendingInits.Enqueue(("b1", tcs1, true, null));
	pendingInits.Enqueue(("b3", tcs3, true, null));

	byte[] u1 = BuildEntityBatch(1, "b1", 101);
	byte[] u2 = BuildBlobBatch(2, "blob");
	byte[] u3 = BuildEntityBatch(3, "b3", 102);

	handleRep.Invoke(transport, [u1]);
	handleRep.Invoke(transport, [u2]);
	handleRep.Invoke(transport, [u3]);
	pump.Drain();

	// While #1 is incomplete: Blob #2 MUST already complete (zero deadlock!), #3 MUST read its payload at arrival
	// (before EndInbound can retire referenced IDs), while #3's InitializeObjectsAsync MUST NOT start yet!
	Check(blobInits == 1, "BlobReplicationData batch was blocked by pending Entity batch (deadlock risk)");
	Check(acks.Contains(2UL) && !acks.Contains(1UL) && !acks.Contains(3UL),
		$"Unexpected Acks while #1 pending: [{string.Join(",", acks)}]");
	Check(timeline.Contains("read-payload:b3"),
		$"Batch #3 did not read payload at arrival time (EndInbound race risk)! Timeline: {string.Join(" -> ", timeline)}");
	Check(!timeline.Contains("init-start:b3"),
		$"Batch #3 InitializeObjectsAsync started before Batch #1 completed! Timeline: {string.Join(" -> ", timeline)}");
	Check((int)buildingProp.GetValue(transport)! == 2, $"Expected Building == 2, got {buildingProp.GetValue(transport)}");

	// Simulate EndInbound() running at the end of the inbound frame before #1 finishes.
	ownIdsType.GetMethod("EndInbound", AnyInst)!.Invoke(ids, null);

	// Complete #1 -> #3's InitializeObjectsAsync must start strictly AFTER #1 finishes!
	tcs1.SetResult();
	pump.Drain();
	Check(acks.Contains(1UL) && !acks.Contains(3UL), "Batch #1 should ack before #3 completes");
	Check(timeline.IndexOf("init-done:b1") < timeline.IndexOf("init-start:b3"),
		"Batch #3 init ran before Batch #1 finished");
	object e101 = tryGetObj.Invoke(ids, [Activator.CreateInstance(netIdType, [101UL])!])!;
	Check(entityType.GetProperty("CompositionData")!.GetValue(e101) != null, "Entity 101 should be initialized");

	tcs3.SetResult();
	pump.Drain();
	Check((int)buildingProp.GetValue(transport)! == 0, "Building should reach 0 after #3");
	Check(acks.SequenceEqual([2UL, 1UL, 3UL]), $"Unexpected Ack sequence: [{string.Join(",", acks)}]");
	Console.WriteLine("PASS: Fix A (Entity batch #3 reads payload at arrival, waits for #1 before init, Blob #2 concurrent)");

	// Scenario A2: Destroy<Entity> waits behind pending Create<Entity>.
	timeline.Clear();
	acks.Clear();
	destroyedEntities.Clear();
	var tcs4 = new TaskCompletionSource();
	pendingInits.Enqueue(("b4", tcs4, true, null));
	handleRep.Invoke(transport, [BuildEntityBatch(4, "b4", 201)]);
	handleRep.Invoke(transport, [BuildDestroyBatch(5, 201)]);
	pump.Drain();
	Check(destroyedEntities.Count == 0 && !timeline.Any(s => s.StartsWith("destroy-start", StringComparison.Ordinal)),
		"Destroy<Entity> ran before pending Create<Entity> completed");
	tcs4.SetResult();
	pump.Drain();
	Check(destroyedEntities.Count == 1, $"Expected 1 destroyed entity, got {destroyedEntities.Count}");
	Check(timeline.IndexOf("init-done:b4") < timeline.IndexOf("destroy-start:1"),
		"Destroy ran before Create finished");
	Check(acks.SequenceEqual([4UL, 5UL]), $"Unexpected A2 acks: [{string.Join(",", acks)}]");
	Console.WriteLine("PASS: Fix A (Destroy<Entity> serializes after pending Create<Entity>)");

	// Scenario A4 + B1: Failed Create<Entity> cleans zombie stub 401 from OwnIds + ReplayContext,
	// does NOT stall successor Batch #7 (Entity 402), and queued Destroy(401) skips the dead stub cleanly.
	timeline.Clear();
	acks.Clear();
	destroyedEntities.Clear();
	var tcs6 = new TaskCompletionSource();
	var tcs7 = new TaskCompletionSource();
	pendingInits.Enqueue(("b6", tcs6, false, null));
	pendingInits.Enqueue(("b7", tcs7, true, null));

	handleRep.Invoke(transport, [BuildEntityBatch(6, "b6", 401)]);
	handleRep.Invoke(transport, [BuildEntityBatch(7, "b7", 402)]);
	handleRep.Invoke(transport, [BuildDestroyBatch(8, 401)]);
	pump.Drain();

	object stub401 = tryGetObj.Invoke(ids, [Activator.CreateInstance(netIdType, [401UL])!])!;
	Check(stub401 != null, "Stub 401 should exist while Batch #6 builds");

	tcs6.SetException(new InvalidOperationException("simulated bundle failure"));
	pump.Drain();

	// Fix B: Stub 401 MUST already be gone from OwnIds AND ReplayContext before #7 finishes!
	Check(tryGetObj.Invoke(ids, [Activator.CreateInstance(netIdType, [401UL])!]) == null,
		"Fix B failed: zombie stub 401 remained in OwnIds after Batch #6 failed");
	bool hasRemote401 = (bool)replayCtxType.GetMethod("HasPairingRemote", AnyInst)!.Invoke(replay, [stub401])!;
	Check(!hasRemote401, "Fix B failed: zombie stub 401 remained in ReplayContext");
	Check(timeline.Contains("init-start:b7"), "Batch #7 was stalled by failed Batch #6");

	tcs7.SetResult();
	pump.Drain();
	Check(destroyedEntities.Count == 0, "Queued Destroy(401) passed dead stub into DestroyObjectsAsync instead of filtering it out");
	Check(acks.SequenceEqual([6UL, 7UL, 8UL]), $"Expected all failed+subsequent batches acked [6,7,8], got [{string.Join(",", acks)}]");
	Check((int)buildingProp.GetValue(transport)! == 0, $"Expected Building == 0, got {buildingProp.GetValue(transport)}");
	Console.WriteLine("PASS: Fix B (failed Entity stub cleaned from OwnIds/ReplayContext, successor unblocked, queued Destroy filtered)");

	// Scenario B2: Synchronous throw from unchained InitializeObjectsAsync still cleans stub, acks batch, and does not leak Building.
	timeline.Clear();
	acks.Clear();
	var tcs10 = new TaskCompletionSource();
	pendingInits.Enqueue(("b9", null, false, new InvalidOperationException("simulated sync init failure")));
	pendingInits.Enqueue(("b10", tcs10, true, null));

	handleRep.Invoke(transport, [BuildEntityBatch(9, "b9", 501)]);
	pump.Drain();
	Check(tryGetObj.Invoke(ids, [Activator.CreateInstance(netIdType, [501UL])!]) == null,
		"Fix B2 failed: zombie stub 501 remained in OwnIds after synchronous InitializeObjectsAsync throw");
	Check(acks.Contains(9UL), "Fix B2 failed: batch #9 was not acknowledged after synchronous InitializeObjectsAsync throw");
	Check((int)buildingProp.GetValue(transport)! == 0, $"Fix B2 failed: Building leaked ({buildingProp.GetValue(transport)})");

	handleRep.Invoke(transport, [BuildEntityBatch(10, "b10", 502)]);
	tcs10.SetResult();
	pump.Drain();
	Check(acks.SequenceEqual([9UL, 10UL]), $"Fix B2 unexpected acks: [{string.Join(",", acks)}]");
	Check((int)buildingProp.GetValue(transport)! == 0, "Fix B2 failed: Building did not return to 0 after #10");
	Console.WriteLine("PASS: Fix B2 (synchronous InitializeObjectsAsync throw on unchained batch cleans stub, acks, and leaves queue healthy)");
}

Console.WriteLine("ALL VOXEL BATCH CHECKS PASSED");

public static class LogSpy
{
	public static List<string>? Warnings;
	public static void OnWarn(string message) => Warnings?.Add(message);
}

public static class VoxelSpy
{
	public static object? HealthyTarget;
	public static int PostProcessHits;
	public static int UpdatePosHits;
	public static bool BrokenHit;

	public static bool OnPostProcess(object __instance)
	{
		if (ReferenceEquals(__instance, HealthyTarget)) { PostProcessHits++; return false; }
		BrokenHit = true;
		return false;
	}

	public static bool OnUpdatePos(object __instance)
	{
		if (ReferenceEquals(__instance, HealthyTarget)) { UpdatePosHits++; return false; }
		BrokenHit = true;
		return false;
	}
}

public static class LifetimeSpy
{
	public static object? FakeLifetime;
	public static bool CapturePrefix(ref object __result)
	{
		__result = FakeLifetime!;
		return false;
	}
}

public static class ReadPayloadSpy
{
	public static List<string>? Timeline;
	public static void OnReadPayload(byte[] unit, int archiveAt)
	{
		// Peek batch id right after Op byte [1..8] and payload tag length/string if helpful via Timeline marker.
		ulong batch = BitConverter.ToUInt64(unit, 1);
		Timeline?.Add("read-payload:" + (batch == 3 ? "b3" : batch.ToString()));
	}
}

public static class AckSpy
{
	public static List<ulong>? Acked;
	public static void OnWriteAck(ulong batch) => Acked?.Add(batch);
}

public class TestLifetimeProxy : DispatchProxy
{
	protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
		=> targetMethod?.Name == "get_IsExpired" ? false : null;

	public static object Create(Type interfaceType)
	{
		var method = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!.MakeGenericMethod(interfaceType, typeof(TestLifetimeProxy));
		return method.Invoke(null, null)!;
	}
}

public sealed class SingleThreadSyncContext : SynchronizationContext
{
	private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

	public override void Post(SendOrPostCallback d, object? state)
	{
		lock (_queue) _queue.Enqueue((d, state));
	}

	public override void Send(SendOrPostCallback d, object? state) => d(state);

	public void Drain()
	{
		for (int guard = 0; guard < 10_000; guard++)
		{
			(SendOrPostCallback Callback, object? State) item;
			lock (_queue)
			{
				if (_queue.Count == 0) return;
				item = _queue.Dequeue();
			}
			item.Callback(item.State);
		}
		throw new InvalidOperationException("SyncContext pump exceeded iteration limit");
	}
}

public static class DynamicReplicationHandlerFactory
{
	private static readonly ModuleBuilder Module = AssemblyBuilder
		.DefineDynamicAssembly(new AssemblyName("DynamicReplicationHandlers"), AssemblyBuilderAccess.Run)
		.DefineDynamicModule("Main");

	private static int _counter;

	public static object CreateHandler(
		Assembly mpAsm, Type objectType, Type payloadType,
		Func<Type, object> allocStub,
		Func<object[], object, object> initAsync,
		Func<object[], object> destroyAsync)
	{
		Type iface1 = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.IReplicationHandler`1", true)!.MakeGenericType(objectType);
		Type iface2 = mpAsm.GetType("Keen.VRage.Multiplayer.Transport.IReplicationHandler`2", true)!.MakeGenericType(objectType, payloadType);
		Type spanType = typeof(ReadOnlySpan<>).MakeGenericType(objectType);
		MethodInfo spanToArray = spanType.GetMethod("ToArray", BindingFlags.Instance | BindingFlags.Public)!;
		Type kTaskType = iface1.GetMethod("DestroyObjectsAsync")!.ReturnType;

		TypeBuilder tb = Module.DefineType("TestHandler_" + Interlocked.Increment(ref _counter),
			TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), [iface2, iface1]);

		var fAlloc = tb.DefineField("_alloc", typeof(Func<Type, object>), FieldAttributes.Private);
		var fInit = tb.DefineField("_init", typeof(Func<object[], object, object>), FieldAttributes.Private);
		var fDestroy = tb.DefineField("_destroy", typeof(Func<object[], object>), FieldAttributes.Private);

		var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
			[typeof(Func<Type, object>), typeof(Func<object[], object, object>), typeof(Func<object[], object>)]);
		var ilCtor = ctor.GetILGenerator();
		ilCtor.Emit(OpCodes.Ldarg_0);
		ilCtor.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
		ilCtor.Emit(OpCodes.Ldarg_0); ilCtor.Emit(OpCodes.Ldarg_1); ilCtor.Emit(OpCodes.Stfld, fAlloc);
		ilCtor.Emit(OpCodes.Ldarg_0); ilCtor.Emit(OpCodes.Ldarg_2); ilCtor.Emit(OpCodes.Stfld, fInit);
		ilCtor.Emit(OpCodes.Ldarg_0); ilCtor.Emit(OpCodes.Ldarg_3); ilCtor.Emit(OpCodes.Stfld, fDestroy);
		ilCtor.Emit(OpCodes.Ret);

		// TObject AllocateStub(Type)
		var mAlloc = tb.DefineMethod("AllocateStub", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
			objectType, [typeof(Type)]);
		var ilAlloc = mAlloc.GetILGenerator();
		ilAlloc.Emit(OpCodes.Ldarg_0);
		ilAlloc.Emit(OpCodes.Ldfld, fAlloc);
		ilAlloc.Emit(OpCodes.Ldarg_1);
		ilAlloc.Emit(OpCodes.Callvirt, typeof(Func<Type, object>).GetMethod("Invoke")!);
		ilAlloc.Emit(OpCodes.Castclass, objectType);
		ilAlloc.Emit(OpCodes.Ret);

		// Task DestroyObjectsAsync(ReadOnlySpan<TObject>)
		var mDestroy = tb.DefineMethod("DestroyObjectsAsync", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
			kTaskType, [spanType]);
		var ilDestroy = mDestroy.GetILGenerator();
		ilDestroy.Emit(OpCodes.Ldarg_0);
		ilDestroy.Emit(OpCodes.Ldfld, fDestroy);
		ilDestroy.Emit(OpCodes.Ldarga_S, (byte)1);
		ilDestroy.Emit(OpCodes.Call, spanToArray);
		ilDestroy.Emit(OpCodes.Callvirt, typeof(Func<object[], object>).GetMethod("Invoke")!);
		ilDestroy.Emit(OpCodes.Unbox_Any, kTaskType);
		ilDestroy.Emit(OpCodes.Ret);

		// Task InitializeObjectsAsync(ReadOnlySpan<TObject>, TPayload)
		var mInit = tb.DefineMethod("InitializeObjectsAsync", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
			kTaskType, [spanType, payloadType]);
		var ilInit = mInit.GetILGenerator();
		ilInit.Emit(OpCodes.Ldarg_0);
		ilInit.Emit(OpCodes.Ldfld, fInit);
		ilInit.Emit(OpCodes.Ldarga_S, (byte)1);
		ilInit.Emit(OpCodes.Call, spanToArray);
		ilInit.Emit(OpCodes.Ldarg_2);
		if (payloadType.IsValueType) ilInit.Emit(OpCodes.Box, payloadType);
		ilInit.Emit(OpCodes.Callvirt, typeof(Func<object[], object, object>).GetMethod("Invoke")!);
		ilInit.Emit(OpCodes.Unbox_Any, kTaskType);
		ilInit.Emit(OpCodes.Ret);

		Type created = tb.CreateType()!;
		return Activator.CreateInstance(created, [allocStub, initAsync, destroyAsync])!;
	}
}

public static unsafe class NativeMemSpy
{
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, nuint> Sizes = new();

	public static bool AllocatePrefix(nuint size, nuint alignment, ref nint __result)
	{
		nuint aligned = alignment < (nuint)IntPtr.Size ? (nuint)IntPtr.Size : alignment;
		void* ptr = NativeMemory.AlignedAlloc(size == 0 ? 1 : size, aligned);
		Sizes[(nint)ptr] = size;
		__result = (nint)ptr;
		return false;
	}

	public static bool GetSizePrefix(nint ptr, nuint alignment, ref nuint __result)
	{
		__result = Sizes.TryGetValue(ptr, out nuint s) ? s : 0;
		return false;
	}

	public static bool FreePrefix(nint ptr, nuint alignment)
	{
		if (ptr != 0)
		{
			Sizes.TryRemove(ptr, out _);
			NativeMemory.AlignedFree((void*)ptr);
		}
		return false;
	}
}
