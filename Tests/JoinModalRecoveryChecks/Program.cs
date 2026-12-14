using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

internal static class Program
{
	private static string _se2Bin = "";
	private static string _pluginDir = "";
	private static int _disconnectCalls;

	private static int Main(string[] args)
	{
		if (args.Length < 2)
		{
			Console.Error.WriteLine("Usage: JoinModalRecoveryChecks <SE2Game2Dir> <Y51_SE2Online.dll>");
			return 2;
		}
		_se2Bin = Path.GetFullPath(args[0]);
		string pluginPath = Path.GetFullPath(args[1]);
		_pluginDir = Path.GetDirectoryName(pluginPath)!;

		AssemblyLoadContext.Default.Resolving += (_, name) =>
		{
			string dll = name.Name + ".dll";
			foreach (string dir in new[] { _pluginDir, _se2Bin })
			{
				string path = Path.Combine(dir, dll);
				if (File.Exists(path)) return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
			}
			return null;
		};

		Assembly pluginAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(pluginPath);
		Assembly se2Asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(_se2Bin, "SpaceEngineers2.dll"));
		Assembly simAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(_se2Bin, "Game2.Simulation.dll"));
		Assembly dcsAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(_se2Bin, "VRage.DCS.dll"));
		Assembly libAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(_se2Bin, "VRage.Library.dll"));
		Assembly gameAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(_se2Bin, "Game2.Game.dll"));
		Assembly harmonyAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(_pluginDir, "0Harmony.dll"));

		VerifyPurePolicy(pluginAsm);
		// The MainTick harness fakes the 4.1 GameAppComponent (Client property, Scene.GameClient/MainMenu, _isTransitioning);
		// 4.2 builds worlds through GameBootstrap/MainMenuBootstrap instead.
		if (se2Asm.GetType("Keen.Game2.GameAppComponent", throwOnError: true)!.GetProperty("Client", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) == null)
			Console.WriteLine("[SKIP] 2. Real ClientWorld.MainTick checks need the SE2 4.1 GameAppComponent");
		else
			VerifyClientWorldMainTick(pluginAsm, se2Asm, simAsm, dcsAsm, libAsm, gameAsm, harmonyAsm);

		Console.WriteLine("ALL JOIN MODAL RECOVERY CHECKS PASSED.");
		return 0;
	}

	private static void Check(bool cond, string msg)
	{
		if (!cond) throw new Exception("ASSERT FAILED: " + msg);
	}

	private static void VerifyPurePolicy(Assembly pluginAsm)
	{
		Type policyType = pluginAsm.GetType("Y51_SE2Online.Sync.RejoinPolicy", throwOnError: true)!;
		Type stageType = pluginAsm.GetType("Y51_SE2Online.Sync.JoinStage", throwOnError: true)!;
		Type actionType = pluginAsm.GetType("Y51_SE2Online.Sync.LoadCompletedAction", throwOnError: true)!;

		MethodInfo isPrePlay = policyType.GetMethod("IsPrePlayJoinStage", BindingFlags.Public | BindingFlags.Static)!;
		MethodInfo afterLoad = policyType.GetMethod("AfterLoadCompleted", BindingFlags.Public | BindingFlags.Static)!;
		MethodInfo isOrphaned = policyType.GetMethod("IsOrphanedPrePlayLoad", BindingFlags.Public | BindingFlags.Static)!;
		MethodInfo preClientTimeout = policyType.GetMethod("PreClientTimeoutMs", BindingFlags.Public | BindingFlags.Static)!;

		object Stage(string name) => Enum.Parse(stageType, name);
		object Action(string name) => Enum.Parse(actionType, name);

		// 1a. Active pre-play stage classification
		foreach (string active in new[] { "Connecting", "WaitingForHostWorld", "Queued", "Receiving", "Loading", "Building", "WaitingForCharacter" })
			Check((bool)isPrePlay.Invoke(null, new[] { Stage(active) })!, $"{active} must be pre-play");
		foreach (string nonActive in new[] { "Idle", "WaitingForSteam", "LookingForHost", "Playing", "Left", "Lost", "Rejected", "GaveUp", "Failed" })
			Check(!(bool)isPrePlay.Invoke(null, new[] { Stage(nonActive) })!, $"{nonActive} must not be pre-play");

		// 1b. AfterLoadCompleted with hasClient == false never advances to Loading
		foreach (string active in new[] { "Connecting", "WaitingForHostWorld", "Queued", "Receiving", "Loading", "Building", "WaitingForCharacter" })
		{
			object act = afterLoad.Invoke(null, new object[] { Stage(active), false, false, false, 0 })!;
			Check(Equals(act, Action("FaultMissingClient")), $"AfterLoadCompleted({active}, hasClient=false) expected FaultMissingClient, got {act}");

			object actLeft = afterLoad.Invoke(null, new object[] { Stage(active), false, true, false, 0 })!;
			Check(Equals(actLeft, Action("None")), $"AfterLoadCompleted({active}, hasClient=false, left=true) expected None, got {actLeft}");
		}
		foreach (string terminal in new[] { "Idle", "Playing", "Left", "Rejected", "GaveUp", "Failed" })
		{
			object act = afterLoad.Invoke(null, new object[] { Stage(terminal), false, false, false, 0 })!;
			Check(Equals(act, Action("None")), $"AfterLoadCompleted({terminal}, hasClient=false) expected None, got {act}");
		}
		// Mid-load Lost parity: initial player join (rejoins=0) faults to Failed, auto-rejoin (rejoins>0) preserves Lost
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Lost"), false, false, true, 0 }), Action("FaultMissingClient")),
			"Lost + hasClient=false + rejoins=0 expected FaultMissingClient");
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Lost"), false, false, true, 1 }), Action("None")),
			"Lost + hasClient=false + rejoins=1 expected None (keep rejoin schedule)");

		// 1c. AfterLoadCompleted with hasClient == true preserves normal & late-load paths
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Connecting"), true, false, false, 0 }), Action("AdvanceToLoading")),
			"Connecting + hasClient must AdvanceToLoading");
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Receiving"), true, false, false, 0 }), Action("AdvanceToLoading")),
			"Receiving + hasClient must AdvanceToLoading");
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Failed"), true, false, false, 0 }), Action("LateLoadResume")),
			"Failed + hasClient + no loss must LateLoadResume");
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Failed"), true, false, true, 0 }), Action("LateLoadLost")),
			"Failed + hasClient + loss must LateLoadLost");
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Lost"), true, false, false, 1 }), Action("LateLoadResume")),
			"Lost + hasClient + no loss must LateLoadResume");
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Rejected"), true, false, false, 0 }), Action("None")),
			"Rejected + hasClient must stay None");
		Check(Equals(afterLoad.Invoke(null, new object[] { Stage("Connecting"), true, true, false, 0 }), Action("None")),
			"left=true + hasClient must stay None");

		// 1d. IsOrphanedPrePlayLoad guards
		Check((bool)isOrphaned.Invoke(null, new object[] { Stage("Loading"), true, false, false, false, false, false })!,
			"orphaned Loading without client/transition/pending must be true");
		Check(!(bool)isOrphaned.Invoke(null, new object[] { Stage("Loading"), false, false, false, false, false, false })!,
			"loadStarted=false must not trigger orphan");
		Check(!(bool)isOrphaned.Invoke(null, new object[] { Stage("Loading"), true, true, false, false, false, false })!,
			"loadingPending=true must not trigger orphan");
		Check(!(bool)isOrphaned.Invoke(null, new object[] { Stage("Loading"), true, false, true, false, false, false })!,
			"joinWorkPending=true must not trigger orphan");
		Check(!(bool)isOrphaned.Invoke(null, new object[] { Stage("Loading"), true, false, false, true, false, false })!,
			"transitioning=true must not trigger orphan");
		Check(!(bool)isOrphaned.Invoke(null, new object[] { Stage("Loading"), true, false, false, false, true, false })!,
			"hasClient=true must not trigger orphan");
		Check(!(bool)isOrphaned.Invoke(null, new object[] { Stage("Loading"), true, false, false, false, false, true })!,
			"left=true must not trigger orphan");
		Check(!(bool)isOrphaned.Invoke(null, new object[] { Stage("Playing"), true, false, false, false, false, false })!,
			"Playing must not trigger orphan");

		// 1e. PreClientTimeoutMs (pre-accept 60 s, post-accept 210 s > OwnNet.SnapshotWaitMs 180 s, null once client exists)
		Check(Equals(preClientTimeout.Invoke(null, new object[] { Stage("Connecting"), false, false }), 60_000L), "Pre-accept Connecting must use 60 s");
		Check(Equals(preClientTimeout.Invoke(null, new object[] { Stage("Connecting"), true, false }), 60_000L), "Pre-accept Connecting preserves existing 60 s");
		Check(Equals(preClientTimeout.Invoke(null, new object[] { Stage("Receiving"), false, false }), 60_000L), "Pre-accept Receiving without client must use 60 s");
		Check(Equals(preClientTimeout.Invoke(null, new object[] { Stage("Loading"), false, false }), 60_000L), "Pre-accept Loading without client must use 60 s");
		Check(preClientTimeout.Invoke(null, new object[] { Stage("Receiving"), true, false }) == null, "Pre-accept Receiving with client must not timeout");
		Check(preClientTimeout.Invoke(null, new object[] { Stage("Loading"), true, false }) == null, "Pre-accept Loading with client must not timeout");
		Check(Equals(preClientTimeout.Invoke(null, new object[] { Stage("Connecting"), false, true }), 210_000L), "Post-accept Connecting without client must use 210 s");
		Check(Equals(preClientTimeout.Invoke(null, new object[] { Stage("Receiving"), false, true }), 210_000L), "Post-accept Receiving without client must use 210 s");
		Check(Equals(preClientTimeout.Invoke(null, new object[] { Stage("Loading"), false, true }), 210_000L), "Post-accept Loading without client must use 210 s");
		Check(preClientTimeout.Invoke(null, new object[] { Stage("Receiving"), true, true }) == null, "Post-accept Receiving with client must not timeout");
		Check(preClientTimeout.Invoke(null, new object[] { Stage("Loading"), true, true }) == null, "Post-accept Loading with client must not timeout");
		Check(preClientTimeout.Invoke(null, new object[] { Stage("Queued"), false, true }) == null, "Queued must not connect-timeout");
		Check(preClientTimeout.Invoke(null, new object[] { Stage("Playing"), false, true }) == null, "Playing must not connect-timeout");

		Console.WriteLine("[PASS] 1. RejoinPolicy pure state-machine transitions and guards verified");
	}

	private static void VerifyClientWorldMainTick(
		Assembly pluginAsm,
		Assembly se2Asm,
		Assembly simAsm,
		Assembly dcsAsm,
		Assembly libAsm,
		Assembly gameAsm,
		Assembly harmonyAsm)
	{
		const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		const BindingFlags AnyStat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

		Type clientWorldType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.ClientWorld", throwOnError: true)!;
		Type mpOptionsType = pluginAsm.GetType("Y51_SE2Online.Core.MpOptions", throwOnError: true)!;
		Type mpLogType = pluginAsm.GetType("Y51_SE2Online.Core.IMpLog", throwOnError: true)!;
		Type gameLogType = pluginAsm.GetType("Y51_SE2Online.GameLog", throwOnError: true)!;
		Type mpClockType = pluginAsm.GetType("Y51_SE2Online.Core.MpClock", throwOnError: true)!;
		Type stageType = pluginAsm.GetType("Y51_SE2Online.Sync.JoinStage", throwOnError: true)!;
		Type dialogKindType = pluginAsm.GetType("Y51_SE2Online.Sync.JoinProgress+DialogKind", throwOnError: true)!;
		Type rejoinPolicyType = pluginAsm.GetType("Y51_SE2Online.Sync.RejoinPolicy", throwOnError: true)!;

		Type gameAppType = se2Asm.GetType("Keen.Game2.GameAppComponent", throwOnError: true)!;
		Type coreSceneType = simAsm.GetType("Keen.Game2.Simulation.RuntimeSystems.CoreScenes.GameCoreScene", throwOnError: true)!;
		Type entityType = dcsAsm.GetType("Keen.VRage.DCS.Components.Entity", throwOnError: true)!;
		Type componentType = dcsAsm.GetType("Keen.VRage.DCS.Components.Component", throwOnError: true)!;
		Type dEntityContextType = dcsAsm.GetType("Keen.VRage.DCS.Accessors.DEntityContext", throwOnError: true)!;
		Type compositionDataType = dcsAsm.GetType("Keen.VRage.DCS.Components.CompositionData", throwOnError: true)!;
		Type worldTickType = gameAppType.GetProperty("Client", AnyInst)!.PropertyType;
		Type vrageTaskType = libAsm.GetType("Keen.VRage.Library.Threading.Task", throwOnError: true)!;
		Type vrageTaskExtType = libAsm.GetType("Keen.VRage.Library.Threading.TaskExtensions", throwOnError: true)!;
		Type vrageTcsType = libAsm.GetType("Keen.VRage.Library.Threading.TaskCompletionSource", throwOnError: true)!;
		Type stringIdType = libAsm.GetType("Keen.VRage.Library.Utils.StringId", throwOnError: true)!;
		Type atomicFlagType = libAsm.GetType("Keen.VRage.Library.Threading.AtomicFlag", throwOnError: true)!;

		// Patch GameAppComponent.Disconnect to spy calls without requiring full Keen engine runtime.
		Type harmonyType = harmonyAsm.GetType("HarmonyLib.Harmony", throwOnError: true)!;
		Type harmonyMethodType = harmonyAsm.GetType("HarmonyLib.HarmonyMethod", throwOnError: true)!;
		object harmony = Activator.CreateInstance(harmonyType, "join-modal-recovery-checks")!;
		MethodInfo disconnectMethod = gameAppType.GetMethod("Disconnect", AnyInst)!;
		MethodInfo spyPrefix = typeof(Program).GetMethod(nameof(DisconnectSpyPrefix), BindingFlags.Static | BindingFlags.NonPublic)!;
		MethodInfo patchMethod = harmonyType.GetMethod("Patch", new[]
		{
			typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType
		})!;
		patchMethod.Invoke(harmony, new object?[]
		{
			disconnectMethod,
			Activator.CreateInstance(harmonyMethodType, spyPrefix),
			null, null, null
		});
		// Return null from WorldTickComponent.get_Session so ClientClock.Tick(app.ClientSession, now) is a no-op without initializing WorldSessionComponent..cctor.
		MethodInfo getSessionMethod = worldTickType.GetProperty("Session", AnyInst)!.GetMethod!;
		MethodInfo nullSessionPrefix = typeof(Program).GetMethod(nameof(NullSessionPrefix), BindingFlags.Static | BindingFlags.NonPublic)!;
		patchMethod.Invoke(harmony, new object?[]
		{
			getSessionMethod,
			Activator.CreateInstance(harmonyMethodType, nullSessionPrefix),
			null, null, null
		});

		object Stage(string name) => Enum.Parse(stageType, name);
		object DialogKind(string name) => Enum.Parse(dialogKindType, name);
		long NowMs() => (long)mpClockType.GetMethod("NowMs", AnyStat)!.Invoke(null, null)!;

		object CompletedVrageTask()
		{
			MethodInfo fromResult = vrageTaskType.GetMethod("FromResult", AnyStat)!.MakeGenericMethod(typeof(bool));
			object typedTask = fromResult.Invoke(null, new object[] { true })!;
			MethodInfo strip = vrageTaskExtType.GetMethods(AnyStat)
				.Single(m => m.Name == "StripResult" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
				.MakeGenericMethod(typeof(bool));
			return strip.Invoke(null, new[] { typedTask })!;
		}

		object PendingVrageTask()
		{
			object tcs = Activator.CreateInstance(vrageTcsType, new object[] { "join-modal-recovery-pending" })!;
			return vrageTcsType.GetProperty("Task", AnyInst)!.GetValue(tcs)!;
		}

		object MakeClientEntity()
		{
			Type concreteTickType = new[] { gameAsm, simAsm, se2Asm }
				.SelectMany(a => a.GetTypes())
				.First(t => !t.IsAbstract && worldTickType.IsAssignableFrom(t));
			object tickComp = RuntimeHelpers.GetUninitializedObject(concreteTickType);
			object entity = RuntimeHelpers.GetUninitializedObject(entityType);
			MethodInfo createArr = typeof(ImmutableArray)
				.GetMethods(BindingFlags.Public | BindingFlags.Static)
				.Single(m => m.Name == "Create" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsGenericMethodParameter)
				.MakeGenericMethod(componentType);
			object immutableComps = createArr.Invoke(null, new[] { tickComp })!;
			entityType.GetField("Components", AnyInst)!.SetValue(entity, immutableComps);

			Type defaultTagType = dcsAsm.GetType("Keen.VRage.DCS.Components.DefaultTag`1", throwOnError: true)!
				.MakeGenericType(worldTickType);
			const int tagId = 12345;
			defaultTagType.GetField("InternalValue", AnyStat)!.SetValue(null, tagId);

			object compData = Activator.CreateInstance(compositionDataType, new object[] { 1 })!;
			((IDictionary<int, int>)compData).Add(tagId, 0);
			entityType.GetProperty("CompositionData", AnyInst)!.SetValue(entity, compData);

			MethodInfo getGeneric = entityType.GetMethods(AnyInst)
				.Single(m => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
				.MakeGenericMethod(worldTickType);
			object? got = getGeneric.Invoke(entity, new[] { Activator.CreateInstance(stringIdType)! });
			Check(ReferenceEquals(got, tickComp), "MakeClientEntity must resolve WorldTickComponent via Entity.Get<WorldTickComponent>()");
			return entity;
		}

		(object App, object Scene, Action<object?> SetGameClient, Action<object?> SetMainMenu, Action<bool> SetTransitioning, Action<Delegate?> SetSessionLoadingFinished) MakeApp()
		{
			object coreScene = RuntimeHelpers.GetUninitializedObject(coreSceneType);
			Type dcsSceneType = dcsAsm.GetType("Keen.VRage.DCS.Scenes.Scene", throwOnError: true)!;
			object dcsScene = RuntimeHelpers.GetUninitializedObject(dcsSceneType);
			dcsSceneType.GetProperty("UserObject", AnyInst)!.SetValue(dcsScene, coreScene);

			object appEntity = RuntimeHelpers.GetUninitializedObject(entityType);
			object ctx = RuntimeHelpers.GetUninitializedObject(dEntityContextType);
			FieldInfo sceneFieldOnCtx = dEntityContextType.GetFields(AnyInst).Single(f => f.FieldType == dcsSceneType);
			sceneFieldOnCtx.SetValue(ctx, dcsScene);

			FieldInfo dataFieldOnEntity = entityType.GetFields(AnyInst).First(f => f.FieldType == dEntityContextType);
			dataFieldOnEntity.SetValue(appEntity, ctx);

			object app = RuntimeHelpers.GetUninitializedObject(gameAppType);
			FieldInfo entityFieldOnComp = componentType.GetFields(AnyInst).First(f => f.FieldType == entityType);
			entityFieldOnComp.SetValue(app, appEntity);

			FieldInfo gameClientField = coreSceneType.GetFields(AnyInst).First(f => f.Name.Contains("GameClient"));
			FieldInfo mainMenuField = coreSceneType.GetFields(AnyInst).First(f => f.Name.Contains("MainMenu"));
			FieldInfo transitioningField = gameAppType.GetField("_isTransitioning", AnyInst)!;
			FieldInfo loadFinishedField = gameAppType.GetField("_sessionLoadingFinished", AnyInst)!;

			void SetTransitioning(bool value)
			{
				object flag = Activator.CreateInstance(atomicFlagType)!;
				if (value) atomicFlagType.GetMethod("Set", AnyInst)!.Invoke(flag, null);
				transitioningField.SetValue(app, flag);
			}

			return (
				app,
				coreScene,
				c => gameClientField.SetValue(coreScene, c),
				m => mainMenuField.SetValue(coreScene, m),
				SetTransitioning,
				d => loadFinishedField.SetValue(app, d)
			);
		}

		object progress = clientWorldType.GetProperty("Progress", AnyStat)!.GetValue(null)!;
		Type progressType = progress.GetType();
		PropertyInfo stageProp = progressType.GetProperty("Stage", AnyInst)!;
		MethodInfo setStage = progressType.GetMethod("Set", AnyInst)!;
		MethodInfo dialogMethod = progressType.GetMethod("Dialog", AnyInst)!;
		MethodInfo mainTick = clientWorldType.GetMethod("MainTick", AnyInst)!;
		FieldInfo loadingField = clientWorldType.GetField("_loading", AnyInst)!;
		FieldInfo loadStartedField = clientWorldType.GetField("_loadStarted", AnyInst)!;
		FieldInfo connectingSinceField = clientWorldType.GetField("_connectingSinceMs", AnyInst)!;
		FieldInfo backToMenuField = clientWorldType.GetField("_backToMenu", AnyInst)!;
		FieldInfo leftField = clientWorldType.GetField("_left", AnyInst)!;
		FieldInfo lossReportedField = clientWorldType.GetField("_lossReported", AnyInst)!;
		FieldInfo rejoinStaticField = clientWorldType.GetField("s_rejoin", AnyStat)!;
		FieldInfo uiStaticField = clientWorldType.GetField("s_ui", AnyStat)!;
		object rejoinStatic = rejoinStaticField.GetValue(null)!;
		PropertyInfo rejoinsProp = rejoinPolicyType.GetProperty("Rejoins", AnyInst)!;
		FieldInfo rejoinsBacking = rejoinPolicyType.GetFields(AnyInst).First(f => f.Name.Contains("Rejoins"));

		object NewClientWorld(bool rejoinOn = true, int rejoins = 0)
		{
			// Ensure clean static state between test cases
			uiStaticField.SetValue(null, null);
			rejoinsBacking.SetValue(rejoinStatic, rejoins);
			object log = gameLogType.GetField("Instance", AnyStat)!.GetValue(null)!;
			object opts = RuntimeHelpers.GetUninitializedObject(mpOptionsType);
			mpOptionsType.GetFields(AnyInst).First(f => f.Name.Contains("Rejoin") && f.FieldType == typeof(bool)).SetValue(opts, rejoinOn);
			ConstructorInfo ctor = clientWorldType.GetConstructors(AnyInst).Single();
			object cw = ctor.Invoke(new[] { log, opts });
			setStage.Invoke(progress, new object?[] { Stage("Connecting"), NowMs(), null });
			return cw;
		}

		object GetDialogKind(long now)
		{
			object tuple = dialogMethod.Invoke(progress, new object[] { now })!;
			return tuple.GetType().GetField("Item1")!.GetValue(tuple)!;
		}

		string GetDialogText(long now)
		{
			object tuple = dialogMethod.Invoke(progress, new object[] { now })!;
			return (string)tuple.GetType().GetField("Item3")!.GetValue(tuple)!;
		}

		object validClientEntity = MakeClientEntity();
		object fakeMainMenuEntity = RuntimeHelpers.GetUninitializedObject(entityType);

		// Test 2: _loading completes cleanly with app.Client == null from Connecting (player join)
		// Previously: unconditionally moved Progress.Stage to Loading -> non-cancellable DialogKind.Download modal forever.
		{
			_disconnectCalls = 0;
			var (app, _, setClient, setMenu, setTrans, _) = MakeApp();
			setClient(null);
			setMenu(fakeMainMenuEntity); // already back at main menu (like f555791ef05743156f235158)
			setTrans(false);

			object cw = NewClientWorld(rejoinOn: true, rejoins: 0);
			long now = NowMs();
			setStage.Invoke(progress, new object?[] { Stage("Connecting"), now, null });
			loadStartedField.SetValue(cw, true);
			connectingSinceField.SetValue(cw, now);
			loadingField.SetValue(cw, CompletedVrageTask());

			mainTick.Invoke(cw, new[] { app });

			Check(Equals(stageProp.GetValue(progress), Stage("Failed")),
				$"Connecting + completed _loading + null client expected Failed, got {stageProp.GetValue(progress)}");
			Check(!(bool)loadStartedField.GetValue(cw)!, "_loadStarted must be cleared after FaultMissingClient");
			Check((long)connectingSinceField.GetValue(cw)! == 0L, "_connectingSinceMs must be cleared after FaultMissingClient");
			Check(Equals(GetDialogKind(NowMs()), DialogKind("Retry")),
				$"Dialog must be Retry (dismissible), not Download; got {GetDialogKind(NowMs())}");
			Check(_disconnectCalls == 0, $"Already on MainMenu must not call Disconnect(); got {_disconnectCalls}");
		}

		// Test 3: Same scenario from Receiving when MainMenu was unloaded (MainMenu == null) -> calls Disconnect() once
		{
			_disconnectCalls = 0;
			var (app, _, setClient, setMenu, setTrans, _) = MakeApp();
			setClient(null);
			setMenu(null); // Main menu unloaded by failed TransitionToGame
			setTrans(false);

			object cw = NewClientWorld(rejoinOn: true, rejoins: 0);
			long now = NowMs();
			setStage.Invoke(progress, new object?[] { Stage("Receiving"), now, null });
			loadStartedField.SetValue(cw, true);
			connectingSinceField.SetValue(cw, now);
			loadingField.SetValue(cw, CompletedVrageTask());

			mainTick.Invoke(cw, new[] { app });

			Check(Equals(stageProp.GetValue(progress), Stage("Failed")),
				$"Receiving + completed _loading + null client expected Failed, got {stageProp.GetValue(progress)}");
			Check(_disconnectCalls == 1, $"MainMenu==null must invoke Disconnect() once; got {_disconnectCalls}");
			Check(!(bool)backToMenuField.GetValue(cw)!, "_backToMenu must be cleared after Disconnect()");
		}

		// Test 4: Auto-rejoin (rejoins > 0) with completed _loading + null client -> JoinStage.Lost (backoff rejoin)
		{
			_disconnectCalls = 0;
			var (app, _, setClient, setMenu, setTrans, _) = MakeApp();
			setClient(null);
			setMenu(fakeMainMenuEntity);
			setTrans(false);

			object cw = NewClientWorld(rejoinOn: true, rejoins: 1);
			long now = NowMs();
			setStage.Invoke(progress, new object?[] { Stage("Connecting"), now, null });
			loadStartedField.SetValue(cw, true);
			loadingField.SetValue(cw, CompletedVrageTask());

			mainTick.Invoke(cw, new[] { app });

			Check(Equals(stageProp.GetValue(progress), Stage("Lost")),
				$"Auto-rejoin + completed _loading + null client expected Lost, got {stageProp.GetValue(progress)}");
			Check(Equals(GetDialogKind(NowMs()), DialogKind("Progress")),
				$"Auto-rejoin Lost dialog must be cancellable Progress, got {GetDialogKind(NowMs())}");
		}

		// Test 5: Completed _loading + null client preserves existing Failed timeout reason and Left stage
		{
			var (app, _, setClient, setMenu, setTrans, _) = MakeApp();
			setClient(null);
			setMenu(fakeMainMenuEntity);
			setTrans(false);

			object cw = NewClientWorld(rejoinOn: true, rejoins: 0);
			long now = NowMs();
			setStage.Invoke(progress, new object?[] { Stage("Failed"), now, "Original timeout reason" });
			loadStartedField.SetValue(cw, true);
			loadingField.SetValue(cw, CompletedVrageTask());

			mainTick.Invoke(cw, new[] { app });

			Check(Equals(stageProp.GetValue(progress), Stage("Failed")), "Failed stage must be preserved");
			Check(GetDialogText(NowMs()).Contains("Original timeout reason", StringComparison.Ordinal),
				$"Existing failure detail must not be overwritten; got: {GetDialogText(NowMs())}");

			// Left stage preserved even when _loading completes cleanly
			object cwLeft = NewClientWorld(rejoinOn: true, rejoins: 0);
			setStage.Invoke(progress, new object?[] { Stage("Left"), now, null });
			leftField.SetValue(cwLeft, true);
			loadStartedField.SetValue(cwLeft, true);
			loadingField.SetValue(cwLeft, CompletedVrageTask());
			mainTick.Invoke(cwLeft, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Left")), "Left stage must be preserved");
		}

		// Test 6: Completed _loading + valid app.Client advances Connecting -> Loading, then -> Playing
		// Also verifies LateLoadResume when stage was Failed (e.g., connect timeout before load finished).
		{
			var (app, _, setClient, setMenu, setTrans, setLoadFin) = MakeApp();
			setClient(validClientEntity);
			setMenu(null);
			setTrans(false);
			setLoadFin((Action<Exception?>)(_ => { })); // still finishing session load -> stays in Loading

			object cw = NewClientWorld(rejoinOn: true, rejoins: 0);
			long now = NowMs();
			setStage.Invoke(progress, new object?[] { Stage("Connecting"), now, null });
			loadStartedField.SetValue(cw, true);
			connectingSinceField.SetValue(cw, now);
			loadingField.SetValue(cw, CompletedVrageTask());

			mainTick.Invoke(cw, new[] { app });

			Check(Equals(stageProp.GetValue(progress), Stage("Loading")),
				$"Valid client with pending _sessionLoadingFinished must enter Loading; got {stageProp.GetValue(progress)}");
			Check((bool)loadStartedField.GetValue(cw)!, "_loadStarted stays true until Playing");

			// Session load finishes -> Playing, clears _loadStarted & _connectingSinceMs
			setLoadFin(null);
			mainTick.Invoke(cw, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Playing")),
				$"Finished session load must reach Playing; got {stageProp.GetValue(progress)}");
			Check(!(bool)loadStartedField.GetValue(cw)!, "_loadStarted must clear on Playing");
			Check((long)connectingSinceField.GetValue(cw)! == 0L, "_connectingSinceMs must clear on Playing");

			// Subsequent client teardown in Playing must NOT trigger orphan pre-play recovery
			setClient(null);
			setMenu(fakeMainMenuEntity);
			mainTick.Invoke(cw, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Playing")),
				$"Playing must not be mutated by pre-play orphan recovery; got {stageProp.GetValue(progress)}");

			// LateLoadResume: stage was Failed, then _loading completes with valid client -> Loading
			setClient(validClientEntity);
			setLoadFin((Action<Exception?>)(_ => { }));
			object cwLate = NewClientWorld(rejoinOn: true, rejoins: 0);
			setStage.Invoke(progress, new object?[] { Stage("Failed"), now, "timed out" });
			loadStartedField.SetValue(cwLate, true);
			loadingField.SetValue(cwLate, CompletedVrageTask());
			mainTick.Invoke(cwLate, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Loading")),
				$"LateLoadResume with valid client must recover to Loading; got {stageProp.GetValue(progress)}");
		}

		// Test 7: Orphaned pre-play recovery (e.g., world torn down & returned to menu while stage stuck in Loading)
		{
			_disconnectCalls = 0;
			var (app, _, setClient, setMenu, setTrans, _) = MakeApp();
			setClient(null);
			setMenu(fakeMainMenuEntity);

			// While still transitioning: must wait and NOT fault prematurely
			setTrans(true);
			object cw = NewClientWorld(rejoinOn: true, rejoins: 0);
			long now = NowMs();
			setStage.Invoke(progress, new object?[] { Stage("Loading"), now, null });
			loadStartedField.SetValue(cw, true);
			loadingField.SetValue(cw, null);
			mainTick.Invoke(cw, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Loading")),
				$"While transitioning, orphan check must wait; got {stageProp.GetValue(progress)}");

			// While _loading is still pending (incomplete): must wait
			setTrans(false);
			loadingField.SetValue(cw, PendingVrageTask());
			mainTick.Invoke(cw, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Loading")),
				$"While _loading pending, orphan check must wait; got {stageProp.GetValue(progress)}");

			// Once _loading is null and transition ended with app.Client == null: recover immediately!
			loadingField.SetValue(cw, null);
			mainTick.Invoke(cw, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Failed")),
				$"Orphaned Loading with null client must recover to Failed; got {stageProp.GetValue(progress)}");
			Check(Equals(GetDialogKind(NowMs()), DialogKind("Retry")),
				$"Recovered modal must be Retry, not Download; got {GetDialogKind(NowMs())}");
			Check(_disconnectCalls == 0, "Already on MainMenu must not call Disconnect()");
		}

		// Test 8: PreClientTimeoutMs with BOTH unbound (pre-accept 60 s) and real bound ClientSession (Accept != null, 210 s)
		{
			var (app, _, setClient, setMenu, setTrans, setLoadFin) = MakeApp();
			setMenu(fakeMainMenuEntity);
			setTrans(false);

			Type clientSessionType = pluginAsm.GetType("Y51_SE2Online.Sync.ClientSession", throwOnError: true)!;
			PropertyInfo acceptProp = clientSessionType.GetProperty("Accept", AnyInst)!;
			MethodInfo bindMethod = clientWorldType.GetMethod("Bind", AnyInst)!;

			object MakeAcceptedSession()
			{
				object sess = RuntimeHelpers.GetUninitializedObject(clientSessionType);
				object acceptObj = RuntimeHelpers.GetUninitializedObject(acceptProp.PropertyType);
				clientSessionType.GetFields(AnyInst).First(f => f.FieldType == acceptProp.PropertyType).SetValue(sess, acceptObj);
				return sess;
			}

			// 8a. Pre-accept (_session == null): stuck in Loading > 60 s -> times out to Failed
			setClient(null);
			object cwPreAccept = NewClientWorld(rejoinOn: true, rejoins: 0);
			long now = NowMs();
			setStage.Invoke(progress, new object?[] { Stage("Loading"), now - 70_000, null });
			loadStartedField.SetValue(cwPreAccept, true);
			loadingField.SetValue(cwPreAccept, PendingVrageTask());
			connectingSinceField.SetValue(cwPreAccept, now - 70_000);
			mainTick.Invoke(cwPreAccept, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Failed")),
				$"Pre-accept timeout on Loading without client must fail; got {stageProp.GetValue(progress)}");
			Check(GetDialogText(NowMs()).Contains("No answer from the server", StringComparison.Ordinal),
				$"Pre-accept timeout message expected; got: {GetDialogText(NowMs())}");

			// 8b. Post-accept (real bound ClientSession with Accept != null): 70 s MUST NOT abort (OwnNet.SnapshotWaitMs is 180 s!)
			object cwAccepted70 = NewClientWorld(rejoinOn: true, rejoins: 0);
			bindMethod.Invoke(cwAccepted70, new[] { MakeAcceptedSession() });
			setStage.Invoke(progress, new object?[] { Stage("Receiving"), now - 70_000, null });
			loadStartedField.SetValue(cwAccepted70, true);
			loadingField.SetValue(cwAccepted70, PendingVrageTask());
			connectingSinceField.SetValue(cwAccepted70, now - 70_000);
			mainTick.Invoke(cwAccepted70, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Receiving")),
				$"Post-accept load at 70 s must NOT prematurely time out; got {stageProp.GetValue(progress)}");

			// 8c. Post-accept (real bound ClientSession with Accept != null): > 210 s without client MUST time out!
			object cwAccepted220 = NewClientWorld(rejoinOn: true, rejoins: 0);
			bindMethod.Invoke(cwAccepted220, new[] { MakeAcceptedSession() });
			setStage.Invoke(progress, new object?[] { Stage("Loading"), now - 220_000, null });
			loadStartedField.SetValue(cwAccepted220, true);
			loadingField.SetValue(cwAccepted220, PendingVrageTask());
			connectingSinceField.SetValue(cwAccepted220, now - 220_000);
			mainTick.Invoke(cwAccepted220, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Failed")),
				$"Post-accept hung load past 210 s without client must time out; got {stageProp.GetValue(progress)}");
			Check(GetDialogText(NowMs()).Contains("210 s", StringComparison.Ordinal),
				$"Post-accept timeout message must mention 210 s; got: {GetDialogText(NowMs())}");

			// 8d. Post-accept WITH valid client past 220 s -> must NOT time out (big world building terrain/entities)
			setClient(validClientEntity);
			setLoadFin((Action<Exception?>)(_ => { }));
			object cwBigWorld = NewClientWorld(rejoinOn: true, rejoins: 0);
			bindMethod.Invoke(cwBigWorld, new[] { MakeAcceptedSession() });
			setStage.Invoke(progress, new object?[] { Stage("Loading"), now - 250_000, null });
			loadStartedField.SetValue(cwBigWorld, true);
			loadingField.SetValue(cwBigWorld, null);
			connectingSinceField.SetValue(cwBigWorld, now - 250_000);
			mainTick.Invoke(cwBigWorld, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Loading")),
				$"Large world Loading with valid client must never timeout; got {stageProp.GetValue(progress)}");

			// Test 9: Premature Connecting -> Receiving blocked while _loadStarted == false even with _session.Accept != null
			setClient(null);
			object cwPrep = NewClientWorld(rejoinOn: true, rejoins: 0);
			bindMethod.Invoke(cwPrep, new[] { MakeAcceptedSession() });
			setStage.Invoke(progress, new object?[] { Stage("Connecting"), now, null });
			loadStartedField.SetValue(cwPrep, false);
			clientWorldType.GetField("_ownJoinStarted", AnyInst)!.SetValue(cwPrep, true);
			mainTick.Invoke(cwPrep, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Connecting")),
				$"Before StartWorldLoad (_loadStarted=false), stage must stay Connecting instead of leaking non-cancellable Receiving; got {stageProp.GetValue(progress)}");
			Check(Equals(GetDialogKind(NowMs()), DialogKind("Progress")),
				$"Pre-load Connecting dialog must stay cancellable Progress, got {GetDialogKind(NowMs())}");

			// Test 10: Mid-load Lost parity on initial player join (rejoins=0 -> Failed) vs auto-rejoin (rejoins=1 -> Lost)
			object cwLostInitial = NewClientWorld(rejoinOn: true, rejoins: 0);
			setStage.Invoke(progress, new object?[] { Stage("Lost"), now, "connection closed" });
			lossReportedField.SetValue(cwLostInitial, "connection closed");
			loadStartedField.SetValue(cwLostInitial, true);
			loadingField.SetValue(cwLostInitial, CompletedVrageTask());
			mainTick.Invoke(cwLostInitial, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Failed")),
				$"Initial join mid-load Lost + completed _loading without client expected Failed parity, got {stageProp.GetValue(progress)}");

			object cwLostRejoin = NewClientWorld(rejoinOn: true, rejoins: 1);
			setStage.Invoke(progress, new object?[] { Stage("Lost"), now, "connection closed" });
			lossReportedField.SetValue(cwLostRejoin, "connection closed");
			loadStartedField.SetValue(cwLostRejoin, true);
			loadingField.SetValue(cwLostRejoin, CompletedVrageTask());
			mainTick.Invoke(cwLostRejoin, new[] { app });
			Check(Equals(stageProp.GetValue(progress), Stage("Lost")),
				$"Auto-rejoin mid-load Lost + completed _loading without client must keep Lost, got {stageProp.GetValue(progress)}");

			// Test 11: JoinStatusUi.Holding transitions true (Loading) -> false (Failed/Lost) so held loading screen releases
			Type joinStatusUiType = pluginAsm.GetType("Y51_SE2Online.SyncEngine.JoinStatusUi", throwOnError: true)!;
			Type mpPluginType = pluginAsm.GetType("Y51_SE2Online.MpPlugin", throwOnError: true)!;
			Type controllerType = pluginAsm.GetType("Y51_SE2Online.Core.OnlineSessionController", throwOnError: true)!;
			object fakeCtrl = RuntimeHelpers.GetUninitializedObject(controllerType);
			object joinOpts = RuntimeHelpers.GetUninitializedObject(mpOptionsType);
			mpOptionsType.GetFields(AnyInst).First(f => f.Name.Contains("Join") && f.FieldType == typeof(bool)).SetValue(joinOpts, true);
			controllerType.GetFields(AnyInst).First(f => f.Name.Contains("Current")).SetValue(fakeCtrl, joinOpts);
			PropertyInfo ctrlProp = mpPluginType.GetProperty("Controller", AnyStat)!;
			object? prevCtrl = ctrlProp.GetValue(null);
			try
			{
				ctrlProp.SetValue(null, fakeCtrl);
				MethodInfo holdingMethod = joinStatusUiType.GetMethod("Holding", AnyStat)!;
				Check((bool)holdingMethod.Invoke(null, new[] { Stage("Loading") })!,
					"JoinStatusUi.Holding(Loading) must be true while joining");
				Check(!(bool)holdingMethod.Invoke(null, new[] { Stage("Failed") })!,
					"JoinStatusUi.Holding(Failed) must be false so ReleaseHold closes held loading screen");
				Check(!(bool)holdingMethod.Invoke(null, new[] { Stage("Lost") })!,
					"JoinStatusUi.Holding(Lost) must be false so ReleaseHold closes held loading screen");
			}
			finally
			{
				ctrlProp.SetValue(null, prevCtrl);
			}
		}

		Console.WriteLine("[PASS] 2. Real ClientWorld.MainTick modal recovery, Disconnect, LateLoad, orphan, and timeout checks verified");
	}

	private static bool DisconnectSpyPrefix()
	{
		_disconnectCalls++;
		return false;
	}

	private static bool NullSessionPrefix(ref object? __result)
	{
		__result = null;
		return false;
	}
}
