using System;
using System.Buffers;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using HarmonyLib;
using Keen.Game2.Client.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.Game2.Simulation.GameSystems.Discoveries;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Utils;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Physics.Data;
using Keen.VRage.Physics.Havok;
using Keen.VRage.Physics.Havok.WorldManager;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Components.Flora;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>Crashes in SE2 4.0's own code that only multiplayer worlds reach; each guard turns one into a skipped frame.</summary>
internal static class KeenGuards
{
	// The game's BlockToolsComponent.EquipToolImpl reads its ToolsToolbar (declared nullable) without a check: a request to
	// equip a tile on a block without one threw on the server and faulted the player's story (a pre3 playtest, right after
	// leaving a cockpit). Nothing is equipped instead.
	private static bool EquipToolPrefix(Keen.Game2.Simulation.WorldObjects.CubeBlocks.Tools.BlockToolsComponent __instance, Keen.Game2.Simulation.GameSystems.Toolbars.ToolbarSelection? tile)
	{
		if (!tile.HasValue || __instance.Toolbar != null) return true;
		GameLog.Instance.WarnOnce("block-tools-equip", $"keen guards: a tool was asked for on a block with no tool toolbar ({__instance.Entity}); nothing equipped");
		return false;
	}

	// GridPastingToolComponent.Cut calls target.GetRoot() before checking whether target is null (for example when cutting
	// a grid that was removed or lost target focus in the same tick), crashing the client with NullReferenceException.
	private static bool GridCutPrefix(Keen.VRage.DCS.Components.Entity target, ref Keen.VRage.Library.Threading.Task __result)
	{
		if (target != null) return true;
		GameLog.Instance.WarnOnce("grid-cut-null", "keen guards: GridPastingToolComponent.Cut called with a null target; skipped");
		__result = System.Threading.Tasks.Task.CompletedTask;
		return false;
	}

	public static void Install(Harmony harmony)
	{
		int installed = 0, total = 0;
		// Each guard installs on its own: a method this game build renamed or overloaded turns off that guard only.
		void Guard(string name, Action patch)
		{
			total++;
			try { patch(); installed++; }
			catch (Exception ex) { GameLog.Instance.Warn($"keen guards: '{name}' not installed for this game build ({ex.GetType().Name}: {ex.Message.Split('\n')[0]})"); }
		}
		Guard("block tools equip", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.Tools.BlockToolsComponent), "EquipToolImpl"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(EquipToolPrefix))));
		Guard("wheel audio", () => harmony.Patch(AccessTools.Method(AccessTools.Inner(typeof(DrivingWheelAudioComponent), "AudioAdapter"), "TryGetEffectDefinition"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(WheelAudioFinalizer))));
		Guard("grid cut null target", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Client.GameSystems.BlockPlacement.BlockPlacer.GridPastingToolComponent), "Cut",
			new[] { typeof(Keen.VRage.DCS.Components.Entity) }), prefix: new HarmonyMethod(typeof(KeenGuards), nameof(GridCutPrefix))));
		Guard("discoveries", () => harmony.Patch(AccessTools.Method(typeof(DiscoveriesServerSessionComponent), nameof(DiscoveriesServerSessionComponent.TryIncreaseDiscoveryState)),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(DiscoveryFinalizer))));
		Guard("body flags", () => harmony.Patch(AccessTools.Method(typeof(HavokSessionComponent), "OnUpdateBodyFlags"), prefix: new HarmonyMethod(typeof(KeenGuards), nameof(BodyFlagsPrefix))));
		Guard("flora sector server-only data", () => harmony.Patch(AccessTools.Method(typeof(PlanetFloraSectorPhysicsComponent), "Init", new[] { typeof(PlanetFloraSectorPhysicsComponentObjectBuilder) }),
			transpiler: new HarmonyMethod(typeof(KeenGuards), nameof(ServerOnlyDataTranspiler))));
		Guard("flora entity server-only data", () => harmony.Patch(AccessTools.Method(typeof(FloraEntityPhysicsComponent), "Init", new[] { typeof(Keen.VRage.Game.Components.Physics.ScalablePhysicsObjectBuilder) }),
			transpiler: new HarmonyMethod(typeof(KeenGuards), nameof(ServerOnlyDataTranspiler))));
		Guard("havok reorder entry", () => harmony.Patch(AccessTools.Method(typeof(HavokLargeWorldManager), "GetEntityReorderEntryIndex",
			new[] { typeof(DEntity), typeof(BufferReference<HavokLargeWorldManager.EntityReorderEntry>), typeof(System.Collections.Generic.Dictionary<DEntity, int>) }),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(ReorderEntryPrefix))));
		Guard("motion type", () =>
		{
			harmony.Patch(AccessTools.Method(typeof(HavokLargeWorldManager), nameof(HavokLargeWorldManager.SetBodyMotionType)),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(MotionTypePrefix)), finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(MotionTypeFinalizer)));
			harmony.Patch(AccessTools.Method(typeof(HavokSessionComponent), "ProcessMotionTypeChanges"), postfix: new HarmonyMethod(typeof(KeenGuards), nameof(MotionChangesPostfix)));
		});
		Guard("destroy body", () => harmony.Patch(AccessTools.Method(typeof(HavokLargeWorldManager), "DestroyBody", new[] { typeof(DEntity), typeof(bool) }),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(DestroyBodyPrefix))));
		Guard("shared motion removal", () => harmony.Patch(AccessTools.Method(AccessTools.TypeByName("Keen.VRage.Physics.Havok.Constraints.HavokSharedMotionConstraintManager"), "ReconcileEdge"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(SharedMotionFinalizer))));
		Guard("steam display name", () => harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Steam.EngineComponents.SteamSocialInteractionServiceComponent), "GetDisplayName"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(DisplayNameFinalizer))));
		Guard("replay signals", () => harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Multiplayer.Transport.InProcess.InProcessServerPeerTransportSessionComponent), "ReplaySignals"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(ReplaySignalsFinalizer))));
		Guard("workshop recheck at load", () => harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Steam.UGC.SteamUGCServiceComponent), "DownloadItem", new[] { typeof(Steamworks.PublishedFileId_t), typeof(bool), typeof(System.Threading.CancellationToken) }),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(DownloadItemPrefix))));
		Guard("unawaited exception", () => harmony.Patch(AccessTools.Method(AccessTools.TypeByName("Keen.VRage.Library.Threading.SkipWaitMonitor"), "ProcessException"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(UnawaitedExceptionPrefix))));
		Guard("host's own story faults", () => harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Multiplayer.Transport.InProcess.InProcessPeerTransportSessionComponent), "ProcessCompleteStory"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(InProcessCompletionPrefix))));
		Guard("sort grids", () => harmony.Patch(AccessTools.Method(AccessTools.TypeByName("Keen.Game2.Client.UI.TerminalScreen.ControlPanel.ControlPanelTreeViewModel"), "SortGrids"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(SortGridsPrefix))));
		if (AccessTools.TypeByName("Keen.VRage.Render12.SceneSystem.SceneManager") is { } sceneManager)
			foreach (var method in AccessTools.GetDeclaredMethods(sceneManager))
				if (method.Name.StartsWith("IRootEntity_", StringComparison.Ordinal) && !method.IsAbstract && !method.ContainsGenericParameters)
					Guard("render entity " + method.Name, () => harmony.Patch(method, finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(RenderEntityFinalizer))));
		if (AccessTools.TypeByName("Keen.VRage.Render12.SceneSystem.Components.FloraSectorEntityComponent") is { } floraSector)
		{
			Guard("flora gpu proxy", () =>
			{
				_scrubFloraProxies = CompileFloraProxyScrubber(floraSector);
				harmony.Patch(AccessTools.Method(floraSector, "UpdateProxiesOnGpu"), prefix: new HarmonyMethod(typeof(KeenGuards), nameof(FloraProxyUpdatePrefix)));
			});
			Guard("flora instance buffers", () => harmony.Patch(AccessTools.Method(floraSector, "PrepareInstanceBuffers"), finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(FloraInstanceBuffersFinalizer))));
		}
		Guard("camera sync", () => harmony.Patch(AccessTools.Method(AccessTools.TypeByName("Keen.Game2.Client.GameSystems.CameraSystems.CameraSystemComponent"), "TrySyncCameraData"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(CameraSyncFinalizer))));
		Guard("thrust unsubscribe", () => harmony.Patch(AccessTools.Method(AccessTools.TypeByName("Keen.Game2.Client.WorldObjects.Shared.Movement.Effects.GridThrustEffectsComponent"), "UnsubscribeBlock"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(ThrustUnsubscribePrefix))));
		Guard("refused request", () => harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Core.Platform.CrashReporting.CrashHandler), "HandleUnobservedException"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(RefusedRequestPrefix))));
		Guard("entity id", () => harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Multiplayer.Replications.OutOfProcess.ReplicationEntitySerializationContext), "GetEntityId"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(EntityIdFinalizer))));
		Guard("support contacts", () => harmony.Patch(AccessTools.Method(typeof(HavokSessionComponent), "UpdateSupportDataFromCharacters"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(SupportContactsFinalizer))));
		// Recharge is also the name of the static job stub around it; the instance one reads the seat's ownership.
		Guard("seat recharge", () => harmony.Patch(System.Linq.Enumerable.Single(AccessTools.GetDeclaredMethods(AccessTools.TypeByName("Keen.Game2.Simulation.WorldObjects.Characters.CharacterChargeStatFromSeatResourceComponent")), m => m.Name == "Recharge" && !m.IsStatic),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(SeatRechargeFinalizer))));
		Guard("impact effects", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Client.GameSystems.ProjectileSystems.ProjectileVisualsSessionComponent), "CreateImpactEffect"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(ImpactEffectPrefix))));
		Guard("tracer effects", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Client.GameSystems.ProjectileSystems.ProjectileVisualsSessionComponent), "CreateTracerEffect"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(TracerEffectPrefix))));
		Guard("nan transform and velocity", () =>
		{
			_getExpectedTopPivot = (Func<Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.ToppedMechanicalBlockComponent, RelativeTransform>)Delegate.CreateDelegate(
				typeof(Func<Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.ToppedMechanicalBlockComponent, RelativeTransform>),
				AccessTools.Method(typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.ToppedMechanicalBlockComponent), "GetExpectedTopPartPivotRelativeTransform"));
			harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Core.Game.Components.WorldTransformComponent), "Init", new[] { typeof(Keen.VRage.Core.Game.Components.WorldTransformComponentObjectBuilder) }),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(WorldTransformInitPrefix)));
			harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Core.Game.Components.WorldTransformComponent), "Serialize", new[] { typeof(Keen.VRage.Core.Game.Components.WorldTransformComponentObjectBuilder) }),
				postfix: new HarmonyMethod(typeof(KeenGuards), nameof(WorldTransformSerializePostfix)));
			harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Physics.Components.RigidBodyComponent), "Init", new[] { typeof(Keen.VRage.Physics.Components.RigidBodyComponentObjectBuilder) }),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(RigidBodyInitPrefix)));
			harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Physics.Components.RigidBodyComponent), "Serialize", new[] { typeof(Keen.VRage.Physics.Components.RigidBodyComponentObjectBuilder) }),
				postfix: new HarmonyMethod(typeof(KeenGuards), nameof(RigidBodySerializePostfix)));
			harmony.Patch(AccessTools.Method(typeof(HavokLargeWorldManager), nameof(HavokLargeWorldManager.AllocateBody)),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(AllocateBodyNanSnapPrefix)));
			harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent), "InitializeConstraint"),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(InitializeConstraintNanSnapPrefix)));
		});
		Guard("havok nan body output", () =>
		{
			harmony.Patch(AccessTools.Method(typeof(HkWorld), nameof(HkWorld.GetBodiesInfo), new[] { typeof(HkBodyInfoUpdate*), typeof(int) }),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(GetBodiesInfoPrefix)));
			harmony.Patch(AccessTools.Method(typeof(HkWorld), nameof(HkWorld.GetMotionSharedBodiesInfo), new[] { typeof(HkPackedBodyInfoExtended*), typeof(int) }),
				postfix: new HarmonyMethod(typeof(KeenGuards), nameof(GetMotionSharedBodiesInfoPostfix)));
		});
		Guard("mechanical constraint fallback", () =>
		{
			harmony.Patch(AccessTools.Method(typeof(HavokLargeWorldManager), nameof(HavokLargeWorldManager.AllocateConstraint)),
				postfix: new HarmonyMethod(typeof(KeenGuards), nameof(AllocateConstraintPostfix)));
			var createFinalizer = new HarmonyMethod(typeof(KeenGuards), nameof(MechanicalCreateConstraintFinalizer));
			var motorFinalizer = new HarmonyMethod(typeof(KeenGuards), nameof(MechanicalConstraintFinalizer));
			var pistonType = typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.PistonComponent);
			harmony.Patch(AccessTools.Method(pistonType, "CreateConstraint"), finalizer: createFinalizer);
			foreach (string method in new[] { "OnWorkingChanged", "ToggleConstraintMotor", "UpdateMotorTargetPosition", "UpdateMotors" })
				harmony.Patch(AccessTools.Method(pistonType, method), finalizer: motorFinalizer);
			var hingeType = typeof(Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.HingeComponent);
			harmony.Patch(AccessTools.Method(hingeType, "CreateConstraint"), finalizer: createFinalizer);
			foreach (string method in new[] { "ToggleConstraintMotor", "UpdateMotorTargetPosition", "UpdateMotors" })
				harmony.Patch(AccessTools.Method(hingeType, method), finalizer: motorFinalizer);
		});
		Guard("relative dampers target", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Simulation.WorldObjects.Characters.CharacterMovementComponent), "UpdateTargetDistances"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(TargetDistancesPrefix))));
		Guard("octree operation data mismatch", () => harmony.Patch(
			AccessTools.Method(typeof(Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent), "LogOperationDataMismatch"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(OctreeMismatchFinalizer))));
		Guard("dynamic voxel stub anchor", () =>
		{
			Type dynRenderType = RequireVoxelClientType("Keen.VRage.Voxels.Client.Components.DynamicVoxelRenderComponent");
			_dynVoxelStorageField = RequireField(dynRenderType, "_storage");
			_dynStorageAnchorField = RequireField(typeof(DynamicVoxelStorageComponent), "_anchor");
			var prefix = new HarmonyMethod(typeof(KeenGuards), nameof(DynamicVoxelStubAnchorPrefix));
			harmony.Patch(RequireMethod(dynRenderType, "CreateVoxelRenderSetup", Type.EmptyTypes), prefix: prefix);
			harmony.Patch(RequireMethod(dynRenderType, "CreateRenderDataBuilder"), prefix: prefix);
		});
		Guard("voxel uninitialized clipmap", () =>
		{
			Type voxelRenderType = RequireVoxelClientType("Keen.VRage.Voxels.Client.Components.VoxelRenderComponent");
			_voxelClipmapField = RequireField(voxelRenderType, "_clipmap");
			_voxelPostProcessCellsMethod = RequireMethod(voxelRenderType, "PostProcessCells", Type.EmptyTypes);
			_voxelUpdatePositionMethod = RequireMethod(voxelRenderType, "UpdatePosition", Type.EmptyTypes);
			var skipPrefix = new HarmonyMethod(typeof(KeenGuards), nameof(VoxelSkipNullClipmapPrefix));
			harmony.Patch(RequireMethod(voxelRenderType, "Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", Type.EmptyTypes),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(VoxelBeforeRemovedNullClipmapPrefix)));
			harmony.Patch(_voxelPostProcessCellsMethod, prefix: skipPrefix);
			harmony.Patch(_voxelUpdatePositionMethod, prefix: skipPrefix);
			harmony.Patch(RequireMethod(voxelRenderType, "PostProcessCells_InvocationStub"),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(VoxelPostProcessCellsInvocationPrefix)));
			harmony.Patch(RequireMethod(voxelRenderType, "UpdatePosition_InvocationStub"),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(VoxelUpdatePositionInvocationPrefix)));
			harmony.Patch(RequireMethod(voxelRenderType, "RebuildMesh"), prefix: skipPrefix);
			harmony.Patch(RequireMethod(voxelRenderType, "OnAODefinitionReloaded"), prefix: skipPrefix);
			harmony.Patch(RequireMethod(voxelRenderType, "UpdateClipmapQuality", Type.EmptyTypes), prefix: skipPrefix);
			harmony.Patch(RequireMethod(voxelRenderType, "SetVisible", new[] { typeof(bool) }), prefix: skipPrefix);
			harmony.Patch(AccessTools.PropertyGetter(voxelRenderType, "FreezeClipmap") ?? throw new MissingMemberException(voxelRenderType.FullName, "get_FreezeClipmap"),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(VoxelFreezeClipmapGetPrefix)));
			harmony.Patch(AccessTools.PropertySetter(voxelRenderType, "FreezeClipmap") ?? throw new MissingMemberException(voxelRenderType.FullName, "set_FreezeClipmap"),
				prefix: skipPrefix);
			harmony.Patch(RequireMethod(voxelRenderType, "WaitClipmapWorkCompleted", Type.EmptyTypes),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(VoxelWaitClipmapWorkCompletedPrefix)));
		});
		Guard("octree block removal", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent), "Remove"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(OctreeRemoveFinalizer))));
		Guard("octree split consistency", () =>
		{
			var octreeType = typeof(Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent);
			harmony.Patch(RequireMethod(octreeType, "CollectDisconnectedBlocks"),
				postfix: new HarmonyMethod(typeof(KeenGuards), nameof(OctreeCollectDisconnectedPostfix)));
			harmony.Patch(RequireMethod(octreeType, "SplitDisconnectedBlocks"),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(OctreeSplitDisconnectedPrefix)),
				finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(OctreeSplitDisconnectedFinalizer)));
		});
		Guard("toolbar block valid", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionBlock), "UpdateValid"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(ToolbarBlockValidFinalizer))));
		Guard("toolbar group valid", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Simulation.GameSystems.Toolbars.Targets.ToolbarActionGroup), "UpdateValid"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(ToolbarGroupValidFinalizer))));
		Guard("contract delayed gps", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Client.GameSystems.Contracts.ContractModelClientSessionComponent), "SetDelayedGPS"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(DelayedGpsPrefix))));
		Guard("shared motion split", () => harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Physics.Havok.MotionSharing.MultiEntitySharedMotionSessionComponent), "CollectGroupMembers"),
			postfix: new HarmonyMethod(typeof(KeenGuards), nameof(GroupMembersPostfix))));
		Guard("conveyor detach", () => harmony.Patch(AccessTools.Method(typeof(Keen.Game2.Simulation.WorldObjects.CubeGrids.ResourceDistribution.Conveyors.ConveyorGraph), "DetachLink"),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(DetachLinkPrefix))));
		Guard("process drive type", () => harmony.Patch(AccessTools.Method(AccessTools.TypeByName("Keen.VRage.Platform.Windows.EngineComponents.WinSystemEngineComponent"), "GetProcessDriveType"),
			finalizer: new HarmonyMethod(typeof(KeenGuards), nameof(DriveTypeFinalizer))));
		Guard("havok disposed collider queries", () =>
		{
			var instanceAlivePrefix = new HarmonyMethod(typeof(KeenGuards), nameof(HavokColliderAlivePrefix));
			var castColliderPrefix = new HarmonyMethod(typeof(KeenGuards), nameof(HavokCastColliderPrefix));
			var queryColliderPrefix = new HarmonyMethod(typeof(KeenGuards), nameof(HavokQueryColliderPrefix));
			foreach (Type colliderType in new[]
			{
				typeof(Keen.VRage.Physics.Havok.Colliders.HavokShape),
				typeof(Keen.VRage.Physics.Havok.Colliders.Large.LargeColliderBase)
			})
			{
				foreach (string method in new[] { "CastRay", "QueryAabb", "QueryPoint", "AppendGeometry" })
					harmony.Patch(RequireMethod(colliderType, method), prefix: instanceAlivePrefix);
				harmony.Patch(RequireMethod(colliderType, "CastCollider"), prefix: castColliderPrefix);
				harmony.Patch(RequireMethod(colliderType, "QueryCollider"), prefix: queryColliderPrefix);
			}
			Type dispatcherType = typeof(HkColliderQueryDispatcher);
			var aabbPrefix = new HarmonyMethod(typeof(KeenGuards), nameof(HkQueryAabbNativePrefix));
			harmony.Patch(RequireMethod(dispatcherType, nameof(HkColliderQueryDispatcher.CastRay)),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(HkCastRayNativePrefix)));
			harmony.Patch(RequireMethod(dispatcherType, nameof(HkColliderQueryDispatcher.CastShape)),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(HkCastShapeNativePrefix)));
			harmony.Patch(RequireMethod(dispatcherType, nameof(HkColliderQueryDispatcher.NearestPointsToPoint)),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(HkNearestPointNativePrefix)));
			harmony.Patch(RequireMethod(dispatcherType, nameof(HkColliderQueryDispatcher.NearestPointsToCollider)),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(HkNearestColliderNativePrefix)));
			foreach (string method in new[]
			{
				nameof(HkColliderQueryDispatcher.QueryAabb),
				nameof(HkColliderQueryDispatcher.QueryGeometry),
				nameof(HkColliderQueryDispatcher.QueryLeaves)
			})
				harmony.Patch(RequireMethod(dispatcherType, method), prefix: aabbPrefix);
		});
		Guard("wait for saving caller thread", () => harmony.Patch(
			RequireMethod(typeof(Keen.Game2.Game.SessionComponents.WorldSessionComponent),
				nameof(Keen.Game2.Game.SessionComponents.WorldSessionComponent.WaitForSavingToFinish), Type.EmptyTypes),
			prefix: new HarmonyMethod(typeof(KeenGuards), nameof(WaitForSavingPrefix)),
			postfix: new HarmonyMethod(typeof(KeenGuards), nameof(WaitForSavingPostfix))));
		Guard("in-process replay data dead entity", () =>
		{
			InitCommandBufferAccessors();
			Type dataCbType = typeof(Keen.VRage.Multiplayer.Transport.InProcess.DataCommandBuffer);
			harmony.Patch(RequireMethod(dataCbType, "ReplayServer"),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(DataCommandReplayServerPrefix)));
			harmony.Patch(RequireMethod(dataCbType, "ReplayClient"),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(DataCommandReplayClientPrefix)));
		});
		Guard("scene command buffer dead entity", () =>
		{
			InitCommandBufferAccessors();
			Type sceneCbType = AccessTools.Inner(typeof(Keen.VRage.DCS.Scenes.Scene), "CommandBuffer")
				?? throw new TypeLoadException("Keen.VRage.DCS.Scenes.Scene+CommandBuffer");
			harmony.Patch(RequireMethod(sceneCbType, "Replay", new[] { typeof(Keen.VRage.DCS.Scenes.Scene) }),
				prefix: new HarmonyMethod(typeof(KeenGuards), nameof(SceneCommandBufferReplayPrefix)));
		});
		ClientLifecycleGuards.Install(harmony, Guard);
		GameLog.Instance.Info($"keen guards: {installed} of {total} installed");
	}

	// CharacterMovementComponent.UpdateTargetDistances (both sides, every tick) reads RelativeDampeningData.Target's entity,
	// its WorldTransform and a grid's BoundingBoxData without checks: a target that left the scene without Keen's removal
	// watch (OwnMotion.LockBrake) threw every tick. Released here as Keen releases a target out of range. Alive first: a
	// deleted slot has no archetype (any data read throws) and a recycled one is another entity.
	private static bool TargetDistancesPrefix(Keen.Game2.Simulation.WorldObjects.Characters.CharacterMovementComponent __instance,
		in Keen.Game2.Simulation.WorldObjects.Movement.RelativeDampeningData relativeData)
	{
		if (__instance.Entity == null || BrakeableTarget(__instance.Entity.Scene, relativeData.Target)) return true;
		GameLog.Instance.WarnOnce("relative-dampers-target", $"keen guards: a character's relative dampers named an entity no longer in this world ({__instance.Entity}); dampers released from it");
		__instance.RequestRelativeDampenerClearInternal();
		return false;
	}

	// Everything UpdateTargetDistances reads of a relative-dampers target, checked without throwing. OwnMotion locks only
	// targets that pass, so the lock and the guard agree (no lock, release, lock again every tick).
	internal static bool BrakeableTarget(Keen.VRage.DCS.Scenes.Scene? scene, DEntity target)
	{
		if (scene == null || target.IsEmpty || !scene.IsEntityAlive(target)) return false;
		var data = new DEntityContext(scene, target);
		return Keen.VRage.DCS.Components.Entity.TryGetFromDataEntity(data) is { } entity
			&& !data.Has<Keen.VRage.DCS.CoreData.StagingTag>() && data.Has<WorldTransform>()
			&& (entity.TryGet<Keen.Game2.Simulation.WorldObjects.CubeGrids.CubeGridComponent>() == null || data.Has<BoundingBoxData>());
	}

	// The client's impact job reads the hit entity, projectile and material of every queued request without a check; a
	// request whose hit entity this player does not have (or that left the world before the job ran) crashed the game.
	private static bool ImpactEffectPrefix(Keen.Game2.Client.GameSystems.ProjectileSystems.ProjectileVisualsSessionComponent.ImpactEffectRequest request)
	{
		var hit = request.HitEntity;
		string? why = Sync.ImpactRequestRule.Refusal(hit != null, hit != null && hit.Data.Scene is { } scene && scene.IsEntityAlive(hit.DEntity),
			request.Projectile != null, request.HitMaterial != null);
		if (why == null) return true;
		GameLog.Instance.WarnOnce("impact-effect-" + why, $"keen guards: skipped a projectile impact effect with {why} (further ones not logged)");
		return false;
	}

	// The tracer job reads the shooter's parents before its own alive check.
	private static bool TracerEffectPrefix(in Keen.Game2.Client.GameSystems.ProjectileSystems.ProjectileVisualsSessionComponent.TracerEffectRequest request)
	{
		var source = request.SourceEntity;
		string? why = Sync.ImpactRequestRule.TracerRefusal(source != null, source != null && source.Data.Scene is { } scene && scene.IsEntityAlive(source.DEntity));
		if (why == null) return true;
		GameLog.Instance.WarnOnce("tracer-effect-" + why, $"keen guards: skipped a projectile tracer with {why} (further ones not logged)");
		return false;
	}

	// A character's controller can still hold a contact with a body that was destroyed this frame (a corpse or grid piece
	// removed under its feet); reading that body's freed owner handle threw and the game died. The character has no
	// contacts for this one frame and the controller drops the stale one on its next step.
	private static Exception? SupportContactsFinalizer(Exception? __exception, ref Keen.VRage.Physics.Character.CharacterSupportData support)
	{
		if (__exception is not InvalidOperationException) return __exception;
		support.CharacterContacts.Clear();
		support.AnyBreachedContacts = false;
		GameLog.Instance.WarnOnce("support-contact", "keen guards: a character stood on a body removed this frame; its contacts were skipped for one frame");
		return null;
	}

	// On a bulk character unload an edge can remain after both bodies left simulation. The game's own method says that
	// case needs no action until a body is simulated again, but throws instead while splitting a constraint group.
	private static Exception? SharedMotionFinalizer(Exception? __exception)
	{
		if (__exception is not InvalidOperationException { Message: "Body A and B are not on a simulation" }) return __exception;
		GameLog.Instance.WarnOnce("shared-motion-unloaded", "keen guards: skipped a shared-motion edge after both bodies left simulation");
		return null;
	}

	// A cluster reorder can move part of a shared-motion group to one cluster and then drag the rest from another
	// origin ("SMC group member ... is not on the migration's origin world"); Keen still hands those bodies to
	// HkSession.TryMoveBodies, which dies natively on a body the origin world does not hold. Members outside the
	// origin world stay where they are.
	private static unsafe void GroupMembersPostfix(Keen.VRage.Physics.Havok.MotionSharing.MultiEntitySharedMotionSessionComponent __instance,
		ReadOnlySpan<Keen.VRage.Physics.Havok.Core.HknpBodyId> triggeringEntities, BufferReference<Keen.VRage.Physics.Havok.Core.HknpBodyId> entitiesToMigrate)
	{
		if (triggeringEntities.Length == 0 || !__instance.GetContext(triggeringEntities[0]).TryGet<BodyProxy>(out var origin)) return;
		int skipped = 0;
		for (int i = entitiesToMigrate.Count - 1; i >= triggeringEntities.Length; i--)
		{
			if (__instance.GetContext(entitiesToMigrate[i]).TryGet<BodyProxy>(out var proxy) && proxy.World == origin.World) continue;
			entitiesToMigrate.RemoveAt(i);
			skipped++;
		}
		if (skipped > 0)
			GameLog.Instance.WarnOnce("shared-motion-split", $"keen guards: left {skipped} shared-motion bodies out of a cluster migration because they were not in its origin world");
	}

	// A client's mechanical conveyor link can be detached twice when link and unlink signals arrive out of step
	// ("Node has no link attached"), and DetachLink then reads the null link id and the game died.
	private static bool DetachLinkPrefix(Keen.Game2.Simulation.WorldObjects.CubeGrids.ResourceDistribution.Conveyors.ConveyorGraph __instance, int nodeIdx)
	{
		if (__instance.GetNode(nodeIdx).LinkDecoration.HasValue) return true;
		GameLog.Instance.WarnOnce("conveyor-detach", "keen guards: skipped detaching a conveyor link that was already gone");
		return false;
	}

	// Under Wine, Process.MainModule can fail with "Access denied" (EnumProcessModules), which crashed the
	// minimum-hardware check on the way back to the main menu. Unknown drive type is a valid answer.
	private static Exception? DriveTypeFinalizer(Exception? __exception) =>
		__exception is System.ComponentModel.Win32Exception ? null : __exception;

	// A client's static-object tree can keep a body whose static data never landed (Keen's command-buffer replay drops a
	// write whose slot is gone: "There should have been someone who already wrote the data"); cluster reordering then read a
	// garbage collider (EntryPointNotFoundException) or missing data ("Data not found") and the client died. The first
	// orphan seen clears every orphan out of the tree, and this one is entered as a point so the current reorder goes on.
	private static bool ReorderEntryPrefix(HavokLargeWorldManager __instance, DEntity entity, BufferReference<HavokLargeWorldManager.EntityReorderEntry> entries,
		System.Collections.Generic.Dictionary<DEntity, int> keys, ref int __result)
	{
		if (keys.ContainsKey(entity)) return true;
		var context = __instance.GetContext(entity);
		if (context.TryGet<ClusterIndex>(out _) || context.TryGet<HavokLargeWorldManager.StaticData>(out _)) return true;
		var position = context.GetWorldTransform().Position;
		// ponytail: a full tree scan per orphan seen (about one every few seconds on a planet world); a point query missed
		// orphans whose box does not hold their origin, and the reorder then crashed on them.
		int purged = PurgeStaticOrphans(__instance);
		int index = entries.Count;
		entries.Add(new HavokLargeWorldManager.EntityReorderEntry(entity, -1, new BoundingBoxD(position, position)));
		keys.Add(entity, index);
		__result = index;
		GameLog.Instance.WarnOnce("reorder-orphan", $"keen guards: physics body of entity {entity} is listed without its physics data; kept as a point (further ones not logged)");
		if (purged > 0) GameLog.Instance.Warn($"keen guards: removed {purged} static-tree entries whose physics data was gone");
		return false;
	}

	// Unloading a world (leaving a server) destroys every body; a cluster's static list can still name an entity that is
	// already gone, and DestroyBody on it threw in the scene lookup and the crash handler closed the game on the way out.
	// The same teardown also reaches entities still alive but already half-removed (no archetype): DestroyBody's first read,
	// Has<BodyProxy>, threw. That read is done here first, before DestroyBody changes anything.
	private static bool DestroyBodyPrefix(HavokLargeWorldManager __instance, DEntity body)
	{
		if (__instance._session.Scene.IsEntityAlive(body))
		{
			try
			{
				__instance.GetContext(body).Has<BodyProxy>();
				return true;
			}
			catch (NullReferenceException) { }
		}
		GameLog.Instance.WarnOnce("destroy-dead-body", $"keen guards: skipped destroying the physics body of entity {body}, which no longer exists");
		return false;
	}

	private static int PurgeStaticOrphans(HavokLargeWorldManager manager)
	{
		var tree = manager._staticObjectTree;
		var scene = manager._session.Scene;
		int purged = 0;
		using Buffer<int> leaves = default;
		tree.CollectLeafIdentifiers(leaves);
		foreach (int leaf in leaves)
		{
			DEntity owner = tree.GetValue(leaf);
			if (scene.IsEntityAlive(owner) && manager.GetContext(owner).Has<HavokLargeWorldManager.StaticData>()) continue;
			tree.Remove(leaf);
			purged++;
		}
		return purged;
	}

	// A planet's flora sector, and each breakable tree, replicates to clients with the server's destruction data (asymmetric
	// destruction, safe-speed override); the client scene has no storage for those types, Data.Set threw, and the joining client crashed (about half
	// of joins on planet worlds). Only the server breaks flora, so the client goes on without them.
	// The finalizer alone was not enough: adding a data type moves the entity to another archetype, the client scene threw
	// in the middle of that move, and the half-moved entity corrupted the scene's storage ("Source entity out of active
	// range"), which crashed the client seconds later (often as a respawn ship arrived). The two writes (the only
	// Data.Set calls in these Init bodies) are now skipped on a client before they start.
	private static System.Collections.Generic.IEnumerable<CodeInstruction> ServerOnlyDataTranspiler(System.Collections.Generic.IEnumerable<CodeInstruction> instructions)
	{
		var helper = AccessTools.Method(typeof(KeenGuards), nameof(ServerOnlySet));
		foreach (var instruction in instructions)
		{
			if (instruction.operand is System.Reflection.MethodInfo { Name: "Set", IsGenericMethod: true } method && method.DeclaringType == typeof(DEntityContext))
				yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, helper.MakeGenericMethod(method.GetGenericArguments())).WithLabels(instruction.labels).WithBlocks(instruction.blocks);
			else
				yield return instruction;
		}
	}

	private static void ServerOnlySet<T>(in DEntityContext context, T data) where T : unmanaged
	{
		if (MpPlugin.App?.ClientSession is { } client && ReferenceEquals(context.Scene, client.Scene)) return;
		context.Set(data);
	}

	// On a client, a replicated body can get its contact flags updated before (or after) Havok holds it; the native call
	// then wrote through an invalid body and the process died with an access violation (0xC0000005), no crash report.
	private static unsafe bool BodyFlagsPrefix(DEntity body, BodyProxy proxy)
	{
		if (proxy.World != null && proxy.World->isBodyValid(body) && proxy.World->isBodyAdded(body)) return true;
		GameLog.Instance.WarnOnce("body-flags-invalid", $"keen guards: skipped a contact-flag update for a physics body Havok does not hold (entity {body})");
		return false;
	}

	// Same gap for a motion change: a grid that just arrived (a respawn lander placed and held on its site) can be switched
	// static or dynamic before this client's Havok holds its body; reading that body crashed the client. The change is
	// skipped; the body is built with the grid's current motion when it is added.
	private static unsafe bool MotionTypePrefix(HavokLargeWorldManager __instance, DEntity body, BodyArgs.Motion motionType)
	{
		var context = new DEntityContext(__instance._session.Scene, body);
		// A body that already has its Havok proxy but no cluster yet (a lander's grids arriving while the server switches
		// them dynamic, or back to static as the lander settles): the switch reads the cluster, after it took a static body
		// out of the static tree, so it threw half done ("Data not found") and the client died. The change waits for the
		// next frames instead.
		// Only the two switches that read the cluster wait: static to dynamic/kinematic, and anything to static
		// (HavokLargeWorldManager.SetBodyMotionType); a dynamic/kinematic switch never needs it.
		bool readsCluster = context.Has<HavokLargeWorldManager.StaticData>() ? motionType != BodyArgs.Motion.Static : motionType == BodyArgs.Motion.Static;
		if (readsCluster && context.Has<BodyProxy>() && !context.Has<Keen.VRage.Physics.Havok.ClusterIndex>())
		{
			lock (DeferredMotion)
			{
				int tries = DeferredMotion.TryGetValue(body, out var d) ? d.Tries + 1 : 1;
				if (tries <= MaxMotionTries) DeferredMotion[body] = (__instance._session, motionType, tries);
				else DeferredMotion.Remove(body);
			}
			GameLog.Instance.WarnOnce("motion-type-cluster", $"keen guards: held back a motion change for a static physics body that has no cluster yet (entity {body})");
			return false;
		}
		if (DeferredMotion.Count > 0) lock (DeferredMotion) DeferredMotion.Remove(body);
		if (context.Has<HavokLargeWorldManager.StaticData>() || !context.TryGet<BodyProxy>(out var proxy)) return true;
		if (proxy.World != null && proxy.World->isBodyValid(body) && proxy.World->isBodyAdded(body)) return true;
		GameLog.Instance.WarnOnce("motion-type-invalid", $"keen guards: skipped a motion change for a physics body Havok does not hold yet (entity {body})");
		return false;
	}

	private const int MaxMotionTries = 600;

	private static readonly System.Collections.Generic.Dictionary<DEntity, (HavokSessionComponent Session, BodyArgs.Motion Motion, int Tries)> DeferredMotion = new();

	// After the frame's motion changes ran (and were cleared), the held-back ones go in again for the next frame.
	private static void MotionChangesPostfix(HavokSessionComponent session)
	{
		lock (DeferredMotion)
			foreach (var (body, (owner, motion, _)) in DeferredMotion)
				if (ReferenceEquals(owner, session)) session.SetBodyMotionType(body, motion);
	}

	// Reading the body is the first thing the static switch does (nothing has changed yet when it throws), so a body the
	// client's Havok lost track of skips the switch instead of crashing.
	private static Exception? MotionTypeFinalizer(Exception? __exception, DEntity body)
	{
		if (__exception is not NullReferenceException || __exception.TargetSite?.Name != "getBody") return __exception;
		GameLog.Instance.WarnOnce("motion-type-nre", $"keen guards: skipped a motion change for a physics body Havok could not read (entity {body})");
		return null;
	}

	// A character shot dead in a seat can still be recharged from the seat in the frame it is torn down; the creative check
	// read its torn-down ownership and the host died (co-op, Classic Survival, a turret killing a seated player).
	private static Exception? SeatRechargeFinalizer(Exception? __exception)
	{
		if (__exception is not NullReferenceException) return __exception;
		GameLog.Instance.WarnOnce("seat-recharge", "keen guards: skipped a seat recharge for a character torn down this frame");
		return null;
	}

	// A co-op host's own game hands its signals to the in-process server as a copied command buffer. The copy ends at the
	// buffer's allocated size, which a parallel job (an armor sector remesh, e.g. while a new lander settles) has already
	// bumped before writing its signal, so the server read a half-written signal with a stale object slot and the host died
	// (ArgumentOutOfRange in Read_..._SectorCollidersChangedSignal). That frame of the host game's signals is dropped instead.
	private static Exception? ReplaySignalsFinalizer(Exception? __exception)
	{
		if (__exception is not (ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidCastException)) return __exception;
		GameLog.Instance.WarnOnce("replay-signals-torn", "keen guards: skipped one frame of this host game's signals to its server (a torn command buffer: " + __exception.Message.Split('\n')[0] + ")");
		return null;
	}

	// SE2 4.0 only sets up discovery data for identities with a connected client; an offline player's character standing
	// in a discoverable's bounds threw here every tick and stopped the server (vanilla -localDedicatedServer too).
	private static Exception? DiscoveryFinalizer(Exception? __exception, IdentityId owner, ref bool __result)
	{
		if (__exception is not NullReferenceException) return __exception;
		GameLog.Instance.WarnOnce("discovery-offline-" + (long)owner, $"keen guards: identity {(long)owner} has no discovery data yet (offline player); discovery skipped");
		__result = false;
		return null;
	}

	// Players SE2 Online adds without a Steam session of their own (other game instances of one account on a PC) have no
	// Steam id; asking Steam for their name threw inside a network story, and the fault took the server down with it.
	private static Exception? DisplayNameFinalizer(Exception? __exception, ref string? __result)
	{
		if (__exception is not ArgumentException) return __exception;
		__result = "Player";
		return null;
	}

	// One client's failed network story is that client's problem: SE2 4.0 rethrew it on the server's continuation queue
	// and the crash handler closed the server for everyone.
	// The server turning down a request (no access, the block is gone) faults the story the client awaited; a terminal
	// screen awaiting it handed that to the crash handler and the game closed. In multiplayer it is a refusal, not a crash.
	// The server sends no grids for a control panel the player may not use; Keen's panel then moved "the grid you opened
	// it from" to the top without checking it was there, and the game closed.
	private static bool SortGridsPrefix(object __instance, Keen.VRage.Multiplayer.SecureIds.EntityId mainEntity)
	{
		var grids = (System.Collections.IList)AccessTools.Field(__instance.GetType(), "_grids").GetValue(__instance)!;
		foreach (object grid in grids)
			if (Equals(AccessTools.Property(grid.GetType(), "EntityId").GetValue(grid), mainEntity)) return true;
		if (Y51_SE2Online.SyncEngine.AdminAccess.InSession)
			Y51_SE2Online.Sync.ChatLog.Add(new Y51_SE2Online.Sync.ChatLine("Server", 0, "Access denied.", Y51_SE2Online.Sync.ChatKind.System, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), MpClock.NowMs());
		return false;
	}

	// Leaving a world unloads its scenes on the main thread while the render thread still replays commands queued for
	// their entities ("deactivate this root entity"); looking the entity up then hit the freed scene and the game closed
	// on the way to the main menu. A command for an entity that no longer exists has nothing left to do.
	private static Exception? RenderEntityFinalizer(Exception? __exception, System.Reflection.MethodBase __originalMethod)
	{
		if (__exception is not (NullReferenceException or EntryPointNotFoundException)) return __exception;
		GameLog.Instance.WarnOnce("render-entity-gone", $"keen guards: render command {__originalMethod.Name} for an entity whose world was already unloaded; skipped");
		return null;
	}

	// A body handed over by the host and then seated by it switches the camera from the character to the cockpit within a
	// frame or two; saving the third-person camera's state in between read the camera's not yet set observed entity and
	// the game closed the moment a respawn ship's pilot arrived. The save is only for restoring the camera next session.
	private static Exception? CameraSyncFinalizer(Exception? __exception)
	{
		if (__exception is not NullReferenceException) return __exception;
		GameLog.Instance.WarnOnce("camera-sync", "keen guards: skipped saving the camera state while the camera changed bodies");
		return null;
	}

	// A grid's block-removal commit can run after the removed thruster's own entity was already torn down (replicated
	// removals arrive in one batch); unhooking from a torn-down entity read its freed signal table and the client died.
	// Nothing listens on a torn-down entity, so only the grid's own list needs the thruster out of it.
	private static bool ThrustUnsubscribePrefix(object __instance, Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent block)
	{
		if (block.Entity != null && Keen.VRage.DCS.Signals.EntityInternalSignalsApi.Constructed(block.Entity)) return true;
		if (block is Keen.Game2.Simulation.WorldObjects.CubeBlocks.FunctionalBlockComponent thruster)
			(Traverse.Create(__instance).Field("_thrusterBlocks").GetValue() as System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.FunctionalBlockComponent>)?.Remove(thruster);
		return false;
	}

	// Remote faults an SE2 Online session delivered to this game, and whether the player was told. Keyed by the exception
	// itself: the game hands the same instance to its unawaited-exception finalizer, which reports it again when collected.
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, System.Runtime.CompilerServices.StrongBox<bool>> _ownFaults = new();

	/// <summary>A story's fault an SE2 Online transport is handing to the game (the server's answer to this game's request).</summary>
	internal static void NoteRemoteFault(Exception? fault)
	{
		if (fault is Keen.VRage.Multiplayer.NetworkStories.NetworkStoryRemoteFaultException) _ownFaults.AddOrUpdate(fault, new System.Runtime.CompilerServices.StrongBox<bool>(false));
	}

	private static bool RefusedRequestPrefix(Exception ex)
	{
		bool inSession = Y51_SE2Online.SyncEngine.AdminAccess.InSession;
		for (Exception? e = ex; e != null; e = e is AggregateException a && a.InnerExceptions.Count > 0 ? a.InnerExceptions[0] : e.InnerException)
		{
			bool ownRefusal = e is ServerAccess.AccessDeniedException || (ServerAccess.RefusedLocalRecently && e.Message.StartsWith("No Entity found for EntityId", StringComparison.Ordinal));
			bool own = _ownFaults.TryGetValue(e, out var told);
			switch (RemoteFaultRule.Judge(inSession, e is Keen.VRage.Multiplayer.NetworkStories.NetworkStoryRemoteFaultException, ownRefusal, own, told?.Value == true))
			{
			case RemoteFaultRule.Verdict.Crash:
				continue;
			case RemoteFaultRule.Verdict.Quiet:
				GameLog.Instance.WarnOnce("refused-request-late", $"keen guards: a refused request was reported again {(inSession ? "" : "after the player left the world ")}({e.Message.Split('\n')[0]}); the game goes on (further ones not logged)");
				return false;
			}
			_ownFaults.AddOrUpdate(e, new System.Runtime.CompilerServices.StrongBox<bool>(true));
			GameLog.Instance.Warn($"keen guards: the server refused a request ({e.Message.Split('\n')[0]}); the game goes on");
			// Only SE2 Online's own refusals are about access; SE2's faults (a block gone, a bad request) are not.
			string said = e.Message.Contains("Access denied", StringComparison.Ordinal) ? "Access denied." : "The server could not do that.";
			Y51_SE2Online.Sync.ChatLog.Add(new Y51_SE2Online.Sync.ChatLine("Server", 0, said, Y51_SE2Online.Sync.ChatKind.System, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), MpClock.NowMs());
			return false;
		}
		return true;
	}

	// The co-op host's own requests reach the server in process, and one the server turned down there (an access refusal,
	// or SE2's own throw on a block that refusal left out of the screen) came back to the host's game as the raw exception:
	// its terminal and toolbar code handed that to the crash handler (async void) or rethrew it on the continuation queue
	// (an unawaited request), and the host's game closed. Only completions arriving at the host's client transport are
	// converted, exactly as StoryFaultSerializer does for a player's on the wire (descriptor round trip: skip or remote fault).
	private static void InProcessCompletionPrefix(object __instance, ref Keen.VRage.Multiplayer.Transport.IStoryCompletion completion)
	{
		if (__instance is not Keen.VRage.Multiplayer.Transport.InProcess.InProcessClientPeerTransportSessionComponent
			|| completion is not Keen.VRage.Multiplayer.Transport.StoryFault fault || !HostFaultRule.AsRemoteFault(fault.Exception)) return;
		var raw = fault.Exception;
		GameLog.Instance.WarnOnce("in-process-story-fault", $"keen guards: a request of the host's own game failed on the server ({raw.GetType().Name}: {raw.Message.Split('\n')[0]}); it ends the way a player's failed request does (further ones not logged)");
		var converted = Keen.VRage.Multiplayer.Transport.StoryFaultDescriptor.FromException(raw).ToException();
		NoteRemoteFault(converted);
		completion = new Keen.VRage.Multiplayer.Transport.StoryFault(converted);
	}

	// The game asks Steam again for every mod while loading, so one Steam hiccup ended joins whose mods SE2 Online had just checked.
	private static void DownloadItemPrefix(Steamworks.PublishedFileId_t id, ref bool force)
	{
		if (force && MpPlugin.Controller?.Current?.Join == true && Y51_SE2Online.SyncEngine.WorkshopMods.Installed(id)) force = false;
	}

	private static bool UnawaitedExceptionPrefix(System.Runtime.ExceptionServices.ExceptionDispatchInfo? ____exception)
	{
		if (____exception?.SourceException is not { } exception || exception.GetType().Name != "NetworkStoryRemoteFaultException") return true;
		GameLog.Instance.Warn("keen guards: a player's network story failed on their side; the server goes on (" + exception.Message + ")");
		return false;
	}

	// A signal for a player can name an entity that player was never sent (out of range, or created and removed between two
	// sends); serializing it threw "Replication entity has no network id" and the server died. It goes out as -1, the id
	// Keen already uses for stubs, and that player's client skips the reference.
	private static Exception? EntityIdFinalizer(Exception? __exception, ref int __result)
	{
		if (__exception is not Keen.VRage.Multiplayer.Replications.InProcess.NoMatchingLocalPairingException) return __exception;
		GameLog.Instance.WarnOnce("entity-no-network-id", "keen guards: a signal named an entity this player was never sent; the reference was dropped (" + __exception.Message + ")");
		__result = -1;
		return null;
	}

	// A client's wheel can touch ground whose material has no effect group yet; the lookup then threw ArgumentNullException
	// and the crash handler closed the game (seen joining a Classic Survival world).
	private static Exception? WheelAudioFinalizer(Exception? __exception, ref bool __result)
	{
		if (__exception is not ArgumentNullException) return __exception;
		GameLog.Instance.WarnOnce("wheel-audio-null", "keen guards: a wheel touched a surface without a sound group; rolling sound skipped");
		__result = false;
		return null;
	}

	// FloraSectorEntityComponent.UpdateProxiesOnGpu can see a queued proxy update whose entity still has GpuProxyLocation == -1
	// (not yet uploaded to the GPU scene); SparseUpdateData.ScheduleUpdate asserts on index -1 without returning and still
	// writes targetIndex -1 (0xFFFFFFFF) into the GPU upload buffer, causing a GPU write page fault / DXGI_ERROR_DEVICE_REMOVED
	// (especially fatal on AMD/VKD3D). Mark those unallocated proxy updates with EntityID = -1 so UpdateProxiesOnGpu skips them.
	private static Func<object, int> _scrubFloraProxies;

	// The render thread's PrepareInstanceBuffers threw a NullReferenceException inside Buffer.Add while copying a flora
	// batch whose pooled instance list was recycled under it (analytics group 96ee6d64b76c7858, render thread, game closed).
	// Batches that got their GPU buffer this frame are skipped next frame by Keen's own check; the rest retry.
	private static Exception? FloraInstanceBuffersFinalizer(Exception? __exception)
	{
		if (__exception is not NullReferenceException) return __exception;
		GameLog.Instance.WarnOnce("flora-instance-buffers", "keen guards: a flora batch's instance list was gone while building its GPU buffer; retried next frame");
		return null;
	}

	private static void FloraProxyUpdatePrefix(object __instance)
	{
		if (_scrubFloraProxies == null) return;
		int skipped = _scrubFloraProxies(__instance);
		if (skipped > 0)
			GameLog.Instance.WarnOnce("flora-gpu-proxy", $"keen guards: skipped {skipped} flora GPU proxy update(s) with unallocated GPU slot (-1) to prevent a GPU fault");
	}

	private static Func<object, int> CompileFloraProxyScrubber(Type floraType)
	{
		var proxiesField = AccessTools.Field(floraType, "_proxiesToUpdate") ?? throw new MissingFieldException(floraType.FullName, "_proxiesToUpdate");
		var entitiesField = AccessTools.Field(floraType, "_instancedModelEntities") ?? throw new MissingFieldException(floraType.FullName, "_instancedModelEntities");
		var proxiesType = proxiesField.FieldType;
		var entitiesType = entitiesField.FieldType;
		var pCountProp = proxiesType.GetProperty("Count") ?? throw new MissingMemberException(proxiesType.FullName, "Count");
		var pBufField = AccessTools.Field(proxiesType, "_buffer") ?? throw new MissingFieldException(proxiesType.FullName, "_buffer");
		var eCountProp = entitiesType.GetProperty("Count") ?? throw new MissingMemberException(entitiesType.FullName, "Count");
		var eBufField = AccessTools.Field(entitiesType, "_buffer") ?? throw new MissingFieldException(entitiesType.FullName, "_buffer");
		var proxyElemType = pBufField.FieldType.GetElementType() ?? throw new InvalidOperationException("unexpected _proxiesToUpdate buffer type");
		var entityElemType = eBufField.FieldType.GetElementType() ?? throw new InvalidOperationException("unexpected _instancedModelEntities buffer type");
		var entityIdField = AccessTools.Field(proxyElemType, "EntityID") ?? throw new MissingFieldException(proxyElemType.FullName, "EntityID");
		var gpuProxyLocField = AccessTools.Field(entityElemType, "GpuProxyLocation") ?? throw new MissingFieldException(entityElemType.FullName, "GpuProxyLocation");
		var gpuEntityLocField = AccessTools.Field(entityElemType, "GpuEntityLocation") ?? throw new MissingFieldException(entityElemType.FullName, "GpuEntityLocation");

		var instParam = Expression.Parameter(typeof(object), "inst");
		var flora = Expression.Variable(floraType, "flora");
		var proxies = Expression.Variable(proxiesType, "proxies");
		var entities = Expression.Variable(entitiesType, "entities");
		var pBuf = Expression.Variable(pBufField.FieldType, "pBuf");
		var eBuf = Expression.Variable(eBufField.FieldType, "eBuf");
		var pCount = Expression.Variable(typeof(int), "pCount");
		var eCount = Expression.Variable(typeof(int), "eCount");
		var i = Expression.Variable(typeof(int), "i");
		var id = Expression.Variable(typeof(int), "id");
		var skipped = Expression.Variable(typeof(int), "skipped");
		var retLabel = Expression.Label(typeof(int), "ret");
		var breakLabel = Expression.Label("break");
		var zero = Expression.Constant(0);
		var negOne = Expression.Constant(-1);

		var invalidSlot = Expression.OrElse(
			Expression.GreaterThanOrEqual(id, eCount),
			Expression.OrElse(
				Expression.LessThan(Expression.Field(Expression.ArrayAccess(eBuf, id), gpuProxyLocField), zero),
				Expression.LessThan(Expression.Field(Expression.ArrayAccess(eBuf, id), gpuEntityLocField), zero)));

		var loopBody = Expression.Block(
			Expression.IfThen(Expression.GreaterThanOrEqual(i, pCount), Expression.Break(breakLabel)),
			Expression.Assign(id, Expression.Field(Expression.ArrayAccess(pBuf, i), entityIdField)),
			Expression.IfThen(
				Expression.AndAlso(Expression.GreaterThanOrEqual(id, zero), invalidSlot),
				Expression.Block(
					Expression.Assign(Expression.Field(Expression.ArrayAccess(pBuf, i), entityIdField), negOne),
					Expression.PreIncrementAssign(skipped))),
			Expression.PreIncrementAssign(i));

		var body = Expression.Block(
			new[] { flora, proxies, entities, pBuf, eBuf, pCount, eCount, i, id, skipped },
			Expression.Assign(skipped, zero),
			Expression.Assign(flora, Expression.Convert(instParam, floraType)),
			Expression.Assign(proxies, Expression.Field(flora, proxiesField)),
			Expression.Assign(entities, Expression.Field(flora, entitiesField)),
			Expression.IfThen(
				Expression.OrElse(
					Expression.ReferenceEqual(proxies, Expression.Constant(null, proxiesType)),
					Expression.ReferenceEqual(entities, Expression.Constant(null, entitiesType))),
				Expression.Return(retLabel, zero)),
			Expression.Assign(pCount, Expression.Property(proxies, pCountProp)),
			Expression.IfThen(Expression.LessThanOrEqual(pCount, zero), Expression.Return(retLabel, zero)),
			Expression.Assign(pBuf, Expression.Field(proxies, pBufField)),
			Expression.Assign(eBuf, Expression.Field(entities, eBufField)),
			Expression.IfThen(
				Expression.OrElse(
					Expression.ReferenceEqual(pBuf, Expression.Constant(null, pBufField.FieldType)),
					Expression.ReferenceEqual(eBuf, Expression.Constant(null, eBufField.FieldType))),
				Expression.Return(retLabel, zero)),
			Expression.IfThen(Expression.GreaterThan(pCount, Expression.ArrayLength(pBuf)), Expression.Assign(pCount, Expression.ArrayLength(pBuf))),
			Expression.Assign(eCount, Expression.Property(entities, eCountProp)),
			Expression.IfThen(Expression.GreaterThan(eCount, Expression.ArrayLength(eBuf)), Expression.Assign(eCount, Expression.ArrayLength(eBuf))),
			Expression.Assign(i, zero),
			Expression.Loop(loopBody, breakLabel),
			Expression.Label(retLabel, skipped));

		return Expression.Lambda<Func<object, int>>(body, instParam).Compile();
	}

	// --- NaN Transform / Velocity Recovery & Mechanical Constraint Fallback ---

	private const long HealedNanTtlMs = 30_000;
	private static readonly System.Collections.Generic.Dictionary<Keen.VRage.DCS.Components.Entity, long> HealedNanEntities = new();
	private static int _healedNanCount;
	private static Func<Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.ToppedMechanicalBlockComponent, RelativeTransform> _getExpectedTopPivot;

	[ThreadStatic]
	private static Keen.VRage.Physics.Constraints.IPhysicsConstraint _lastAllocatedConstraint;

	private static void PruneHealedNanLocked(long nowMs)
	{
		if (HealedNanEntities.Count == 0)
		{
			System.Threading.Volatile.Write(ref _healedNanCount, 0);
			return;
		}
		System.Collections.Generic.List<Keen.VRage.DCS.Components.Entity> expired = null;
		foreach (var kv in HealedNanEntities)
		{
			var e = kv.Key;
			if (e == null || e.Scene == null || !e.Scene.IsEntityAlive(e.DEntity) || nowMs - kv.Value > HealedNanTtlMs)
			{
				expired ??= new();
				expired.Add(e);
			}
		}
		if (expired != null)
		{
			foreach (var e in expired) HealedNanEntities.Remove(e);
		}
		System.Threading.Volatile.Write(ref _healedNanCount, HealedNanEntities.Count);
	}

	private static WorldTransform SanitizeWorldTransform(in WorldTransform raw)
	{
		var p = raw.Position;
		var pos = new Vector3D(
			double.IsFinite(p.X) ? p.X : 0.0,
			double.IsFinite(p.Y) ? p.Y : 0.0,
			double.IsFinite(p.Z) ? p.Z : 0.0);
		var rot = raw.Orientation;
		if (!MathHelper.IsValid(rot) || rot.LengthSquared() < 1e-8f)
			rot = Quaternion.Identity;
		else
			rot.Normalize();
		return new WorldTransform(pos, rot);
	}

	private static void WorldTransformInitPrefix(Keen.VRage.Core.Game.Components.WorldTransformComponent __instance,
		Keen.VRage.Core.Game.Components.WorldTransformComponentObjectBuilder ob)
	{
		if (ob == null || ob.Transform.IsValid()) return;
		var rawPos = ob.Transform.Position;
		ob.Transform = SanitizeWorldTransform(in ob.Transform);
		if (__instance?.Entity is { } entity)
		{
			long now = MpClock.NowMs();
			lock (HealedNanEntities)
			{
				PruneHealedNanLocked(now);
				if (HealedNanEntities.Count > 128) HealedNanEntities.Clear();
				HealedNanEntities[entity] = now;
				System.Threading.Volatile.Write(ref _healedNanCount, HealedNanEntities.Count);
			}
			GameLog.Instance.Warn($"keen guards: sanitized invalid saved WorldTransform ({rawPos}) on entity {entity.DEntity}");
		}
	}

	private static void WorldTransformSerializePostfix(Keen.VRage.Core.Game.Components.WorldTransformComponent __instance,
		Keen.VRage.Core.Game.Components.WorldTransformComponentObjectBuilder ob)
	{
		if (ob == null || ob.Transform.IsValid()) return;
		ob.Transform = SanitizeWorldTransform(in ob.Transform);
		GameLog.Instance.WarnOnce("nan-wt-save", $"keen guards: prevented saving invalid WorldTransform on entity {__instance?.Entity?.DEntity}");
	}

	private static void RigidBodyInitPrefix(Keen.VRage.Physics.Components.RigidBodyComponent __instance,
		Keen.VRage.Physics.Components.RigidBodyComponentObjectBuilder ob)
	{
		if (ob == null) return;
		bool badLin = !ob.LinearVelocity.IsValid();
		bool badAng = !ob.AngularVelocity.IsValid();
		if (!badLin && !badAng) return;
		if (badLin) ob.LinearVelocity = Vector3.Zero;
		if (badAng) ob.AngularVelocity = Vector3.Zero;
		GameLog.Instance.Warn($"keen guards: reset invalid saved velocity (linear={badLin}, angular={badAng}) on entity {__instance?.Entity?.DEntity}");
	}

	private static void RigidBodySerializePostfix(Keen.VRage.Physics.Components.RigidBodyComponent __instance,
		Keen.VRage.Physics.Components.RigidBodyComponentObjectBuilder ob)
	{
		if (ob == null) return;
		if (!ob.LinearVelocity.IsValid())
		{
			ob.LinearVelocity = Vector3.Zero;
			GameLog.Instance.WarnOnce("nan-linvel-save", $"keen guards: prevented saving invalid LinearVelocity on entity {__instance?.Entity?.DEntity}");
		}
		if (!ob.AngularVelocity.IsValid())
		{
			ob.AngularVelocity = Vector3.Zero;
			GameLog.Instance.WarnOnce("nan-angvel-save", $"keen guards: prevented saving invalid AngularVelocity on entity {__instance?.Entity?.DEntity}");
		}
	}

	// Runs right before HavokLargeWorldManager.AllocateBody reads the entity's WorldTransform and assigns a Havok cluster.
	// If this root entity had a NaN WorldTransform in the save and carries a MechanicalBlockComponent pointing to an intact
	// counterpart, snap it straight onto its counterpart's expected pivot before Havok allocates its body.
	private static void AllocateBodyNanSnapPrefix(HavokLargeWorldManager __instance, DEntity entity)
	{
		if (System.Threading.Volatile.Read(ref _healedNanCount) <= 0) return;
		var scene = __instance?._session?.Scene;
		if (scene == null || !scene.IsEntityAlive(entity)) return;
		var root = Keen.VRage.DCS.Components.Entity.FromDataEntity(new DEntityContext(scene, entity));
		if (root == null) return;

		bool isHealed;
		long now = MpClock.NowMs();
		lock (HealedNanEntities)
		{
			PruneHealedNanLocked(now);
			isHealed = HealedNanEntities.ContainsKey(root);
		}
		if (!isHealed) return;

		bool hasAnyMechanicalBlock = false;
		if (root.TryGet<Keen.Game2.Simulation.WorldObjects.CubeGrids.CubeGridComponent>() is { } grid
			&& grid.CubeBlockStorage != null)
		{
			var blocks = grid.CubeBlockStorage.GetAllCubeBlocks();
			GameLog.Instance.Warn($"keen guards: inspecting NaN-healed grid {entity} ('{grid.DisplayName}', {blocks.Length} block slot(s)) before AllocateBody");
			for (int i = 0; i < blocks.Length; i++)
			{
				var block = blocks[i];
				if (block?.Entity?.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent>() is { } mech)
				{
					hasAnyMechanicalBlock = true;
					if (TrySnapMechanicalPairIfHealed(mech, reallocateBodyIfInScene: false))
						return;
				}
			}
		}

		var children = root.TryGet<Keen.VRage.Core.Game.Components.HierarchyComponent>()?.Children;
		if (children != null)
		{
			foreach (var child in children)
			{
				if (child?.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent>() is { } mech)
				{
					hasAnyMechanicalBlock = true;
					if (TrySnapMechanicalPairIfHealed(mech, reallocateBodyIfInScene: false))
						return;
				}
			}
		}

		// Standalone debris/entities with no mechanical blocks at all will never enter InitializeConstraint, so drop them now.
		if (!hasAnyMechanicalBlock)
		{
			lock (HealedNanEntities)
			{
				if (HealedNanEntities.Remove(root))
					System.Threading.Volatile.Write(ref _healedNanCount, HealedNanEntities.Count);
			}
		}
	}

	// Second-chance hook during OnBundleAddedToScene: covers the case where only the intact parent grid's mechanical block
	// stored _stagedConnectedEntity pointing to the NaN-healed subgrid (so AllocateBody on the subgrid did not yet see the link).
	private static void InitializeConstraintNanSnapPrefix(Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent __instance)
	{
		if (System.Threading.Volatile.Read(ref _healedNanCount) <= 0 || __instance == null) return;
		TrySnapMechanicalPairIfHealed(__instance, reallocateBodyIfInScene: true);
	}

	private static bool TrySnapMechanicalPairIfHealed(
		Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent mech,
		bool reallocateBodyIfInScene)
	{
		var otherEntity = mech._stagedConnectedEntity ?? mech.ConnectedEntity;
		if (otherEntity?.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent>() is not { } otherMech)
			return false;
		var rootA = mech.RootEntity;
		var rootB = otherMech.RootEntity;
		if (rootA == null || rootB == null || ReferenceEquals(rootA, rootB)) return false;

		Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent moving = null;
		Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent anchor = null;
		long now = MpClock.NowMs();
		lock (HealedNanEntities)
		{
			PruneHealedNanLocked(now);
			bool aHealed = HealedNanEntities.ContainsKey(rootA);
			bool bHealed = HealedNanEntities.ContainsKey(rootB);
			if (aHealed && !bHealed) { moving = mech; anchor = otherMech; }
			else if (bHealed && !aHealed) { moving = otherMech; anchor = mech; }
		}
		if (moving == null || anchor == null) return false;

		var movingRoot = moving.RootEntity;
		var rb = reallocateBodyIfInScene ? movingRoot.TryGet<Keen.VRage.Physics.Components.RigidBodyComponent>() : null;
		bool reallocate = rb != null && rb._initialized && !movingRoot.Data.Has<Keen.VRage.DCS.CoreData.StagingTag>();
		if (reallocate)
			rb._physics.DestroyBody(movingRoot.DEntity);

		bool snapped = TrySnapRootToCounterpart(moving, anchor);
		if (snapped)
		{
			lock (HealedNanEntities)
			{
				if (HealedNanEntities.Remove(movingRoot))
					System.Threading.Volatile.Write(ref _healedNanCount, HealedNanEntities.Count);
			}
		}

		if (reallocate)
			rb._physics.AllocateBody(movingRoot.DEntity, in rb._bodyArgs);

		return snapped;
	}

	private static bool TrySnapRootToCounterpart(
		Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent movingMech,
		Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.MechanicalBlockComponent anchorMech)
	{
		var movingRoot = movingMech.RootEntity;
		var anchorRoot = anchorMech.RootEntity;
		if (!anchorRoot.Data.TryGet<WorldTransform>(out var anchorGridWt) || !anchorGridWt.IsValid())
			return false;
		var anchorRel = anchorMech.Data.TryGet<RelativeTransform>(out var ar) ? ar : RelativeTransform.Identity;
		WorldTransform anchorBlockWt = anchorRel * anchorGridWt;
		WorldTransform snappedWt;
		if (_getExpectedTopPivot != null && anchorMech is Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.ToppedMechanicalBlockComponent anchorTopped)
		{
			WorldTransform expectedPivotWorld = _getExpectedTopPivot(anchorTopped) * anchorBlockWt;
			Matrix movingPivot = movingMech.GridSpaceUnitPivot;
			snappedWt = Matrix.Invert(movingPivot) * expectedPivotWorld;
		}
		else if (_getExpectedTopPivot != null && movingMech is Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.ToppedMechanicalBlockComponent movingTopped)
		{
			WorldTransform targetPivotWorld = anchorMech.GridSpaceUnitPivot * anchorGridWt;
			var movingRel = movingMech.Data.TryGet<RelativeTransform>(out var mr) ? mr : RelativeTransform.Identity;
			Matrix movingToPivot = Matrix.Normalize((Matrix)_getExpectedTopPivot(movingTopped) * (Matrix)movingRel);
			snappedWt = Matrix.Invert(movingToPivot) * targetPivotWorld;
		}
		else
		{
			WorldTransform targetPivotWorld = anchorMech.GridSpaceUnitPivot * anchorGridWt;
			Matrix movingPivot = movingMech.GridSpaceUnitPivot;
			snappedWt = Matrix.Invert(movingPivot) * targetPivotWorld;
		}
		if (!snappedWt.IsValid()) return false;
		if (!snappedWt.Orientation.IsValidAndRotationIsNormalized(1e-5f))
			snappedWt.Orientation.Normalize();
		Keen.VRage.Core.Game.Data.EntityTransformFunctions.Teleport(movingRoot.Data, in snappedWt);
		GameLog.Instance.Warn($"keen guards: re-snapped NaN-healed mechanical subgrid {movingRoot.DEntity} onto counterpart {anchorRoot.DEntity} at {snappedWt.Position}");
		return true;
	}

	// Runtime NaN prevention: if Havok outputs NaN/Inf position, orientation, or velocity for a dynamic body during a Klang
	// spike, revert the body to its pre-step valid WorldTransform and zero its velocity in both DCS and native Havok so the
	// simulation and save remain valid.
	private static unsafe bool GetBodiesInfoPrefix(HkBodyInfoUpdate* update, int count)
	{
		if (count <= 0 || update == null) return true;
		if (HavokPhysicsNativeLogger.Enabled)
			HavokPhysicsNativeLogger.Instance.LogGetBodiesInfo(update, count);

		var inner = update->__Instance;
		var bodies = (DEntity*)inner.Bodies;
		var proxies = (BodyProxy*)inner.BodyProxies;
		var transforms = (WorldTransform*)inner.WorldTransforms;
		var rbData = (RigidBodyData*)inner.RigidBodyData;

		WorldTransform[] rented = count > 64 ? ArrayPool<WorldTransform>.Shared.Rent(count) : null;
		try
		{
			Span<WorldTransform> prevTransforms = rented != null
				? rented.AsSpan(0, count)
				: stackalloc WorldTransform[count];
			for (int i = 0; i < count; i++)
				prevTransforms[i] = transforms[i];

			HkWorld.__Internal.GetBodiesInfo(new IntPtr(update), count);

			for (int i = 0; i < count; i++)
			{
				if (transforms[i].IsValid() && rbData[i].LinearVelocity.IsValid() && rbData[i].AngularVelocity.IsValid())
					continue;

				DEntity body = bodies[i];
				WorldTransform safeWt = prevTransforms[i].IsValid() ? prevTransforms[i] : SanitizeWorldTransform(in transforms[i]);
				if (!safeWt.Orientation.IsValidAndRotationIsNormalized(1e-5f))
					safeWt.Orientation.Normalize();
				RigidBodyData zeroRb = default;
				transforms[i] = safeWt;
				rbData[i] = zeroRb;
				if (proxies[i].World != null && proxies[i].World->isBodyValid(body) && proxies[i].World->isBodyAdded(body))
					Keen.VRage.Physics.Havok.Core.HknpWorld.SetBodyInfo(proxies[i].World, body, in safeWt, in zeroRb);
				GameLog.Instance.WarnOnce("havok-nan-body-" + body.GetHashCode(),
					$"keen guards: clamped NaN/Inf Havok output on body {body} back to {safeWt.Position} with zero velocity");
			}
		}
		finally
		{
			if (rented != null) ArrayPool<WorldTransform>.Shared.Return(rented);
		}
		return false;
	}

	private static unsafe void GetMotionSharedBodiesInfoPostfix(HkPackedBodyInfoExtended* bodies, int count)
	{
		if (count <= 0 || bodies == null) return;
		var raw = (HkPackedBodyInfoExtended.__Internal*)bodies;
		for (int i = 0; i < count; i++)
		{
			var wt = (WorldTransform*)(&raw[i].WorldTransform);
			var rb = (RigidBodyData*)(&raw[i].RigidBodyData);
			if (!wt->IsValid())
			{
				*wt = SanitizeWorldTransform(in *wt);
				GameLog.Instance.WarnOnce("havok-nan-shared-wt", $"keen guards: sanitized NaN/Inf shared-motion transform on body {raw[i].BodyId.m_value}");
			}
			if (!rb->LinearVelocity.IsValid() || !rb->AngularVelocity.IsValid())
			{
				*rb = default;
				GameLog.Instance.WarnOnce("havok-nan-shared-rb", $"keen guards: zeroed NaN/Inf shared-motion velocity on body {raw[i].BodyId.m_value}");
			}
		}
	}

	private static void AllocateConstraintPostfix(Keen.VRage.Physics.Constraints.IPhysicsConstraint __result)
	{
		_lastAllocatedConstraint = __result;
	}

	// HavokLargeWorldManager.AllocateConstraint downgrades Prismatic/Hinge constraints to SharedMotionConstraintArgs when a
	// static grid and dynamic subgrid span two Havok clusters; PistonComponent and HingeComponent call .Get<I*Constraint>()
	// without TryGet and throw KeyNotFoundException. Return the downgraded constraint and skip motor updates cleanly.
	private static Exception MechanicalCreateConstraintFinalizer(Exception __exception,
		ref Keen.VRage.Physics.Constraints.IPhysicsConstraint __result)
	{
		var last = _lastAllocatedConstraint;
		_lastAllocatedConstraint = null;
		if (__exception is not System.Collections.Generic.KeyNotFoundException || last == null) return __exception;
		__result = last;
		GameLog.Instance.WarnOnce("mech-constraint-downgrade",
			"keen guards: a mechanical block's constraint was downgraded to shared-motion across Havok clusters; motor control skipped");
		return null;
	}

	private static Exception MechanicalConstraintFinalizer(Exception __exception)
	{
		if (__exception is not System.Collections.Generic.KeyNotFoundException) return __exception;
		GameLog.Instance.WarnOnce("mech-constraint-motor-skip",
			"keen guards: skipped motor update on a mechanical block whose constraint was downgraded to shared-motion");
		return null;
	}

	// BlockOctreeComponent.LogOperationDataMismatch indexes _cubeBlocks with leaf data indices that can already be freed
	// or out of range when mismatched block removals occur; suppress those lookup exceptions so mismatch handling can proceed.
	private static Exception? OctreeMismatchFinalizer(Exception? __exception)
	{
		if (__exception is IndexOutOfRangeException or ArgumentOutOfRangeException or NullReferenceException)
		{
			GameLog.Instance.WarnOnce("octree-mismatch-log",
				$"keen guards: suppressed {__exception.GetType().Name} in BlockOctreeComponent.LogOperationDataMismatch on mismatched grid block removal");
			return null;
		}
		return __exception;
	}

	// The same mismatched removal then reaches Remove itself, which clears _transformedGroupsByBlock at the bogus leaf
	// block index (analytics group aa5f12bab127f96a, client). Dropping the rest of that removal lets UpdateBlockChanges
	// still insert this commit's added blocks and recheck the grid; for any removed block whose leaves are all gone,
	// also free its _cubeBlocks slot so CubeBlockCount stays accurate for later splits.
	private static Exception? OctreeRemoveFinalizer(Exception? __exception,
		Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent __instance,
		ReadOnlySpan<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent> cubeBlocks)
	{
		if (__exception is not (ArgumentOutOfRangeException or IndexOutOfRangeException)) return __exception;
		if (__instance != null)
		{
			for (int i = 0; i < cubeBlocks.Length; i++)
			{
				if (cubeBlocks[i] != null)
					CleanupUnreferencedOctreeBlock(__instance, cubeBlocks[i]);
			}
		}
		GameLog.Instance.WarnOnce("octree-remove", $"keen guards: a grid block removal hit a mismatched octree leaf ({__exception.GetType().Name}); rest of that removal skipped");
		return null;
	}

	private static void CleanupUnreferencedOctreeBlock(
		Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent octree,
		Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent block)
	{
		if (octree._cubeBlocks == null || octree._nodes == null) return;
		var all = octree._cubeBlocks.AsSpan();
		int blockIndex = -1;
		for (int i = 0; i < all.Length; i++)
		{
			if (ReferenceEquals(all[i], block))
			{
				blockIndex = i;
				break;
			}
		}
		if (blockIndex < 0 || OctreeContainsBlockIndex(octree, 0, blockIndex)) return;
		if ((uint)blockIndex < (uint)octree._transformedGroupsByBlock.Count)
			octree._transformedGroupsByBlock[blockIndex] = null;
		octree._cubeBlocks.Free(blockIndex);
		octree._dirtyNodes.Add(0);
		octree.ReleaseEmptyNodes();
	}

	private static bool OctreeContainsBlockIndex(
		Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent octree,
		int nodeIndex,
		int blockIndex)
	{
		if (nodeIndex < 0 || nodeIndex >= octree._nodes.UsedLength) return false;
		var node = octree._nodes[nodeIndex];
		if (node.IsEmpty) return false;
		if (node.NodeData.IsLeafNode)
		{
			try { return octree.ReadLeafData(node).Block == blockIndex; }
			catch { return true; }
		}
		int firstChild = node.FirstChild;
		for (int i = 0; i < 8; i++)
		{
			if (OctreeContainsBlockIndex(octree, firstChild + i, blockIndex))
				return true;
		}
		return false;
	}

	private const int MaxSplitRecursionDepth = 32;

	[ThreadStatic]
	private static int _splitRecursionDepth;

	// BlockOctreeComponent.ComputeConnectivity only unions octree subtrees that share a cardinal face, so a single
	// indivisible block whose OccupiedGridCellsGroups span non-adjacent cells (or a corrupted octree) can appear in
	// multiple union-find groups. CollectDisconnectedBlocks then places the same block into multiple split sets or splits
	// 100% of a child grid's blocks into a clone of itself, causing synchronous infinite recursion through
	// CubeGridSplitterComponent.AfterSplitGrid -> CommitBlockChangesImpl until StackOverflowException (0xC00000FD).
	private static void OctreeCollectDisconnectedPostfix(
		Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent __instance,
		Keen.VRage.Library.Collections.PooledList<System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>> disconnectedBlocksOut)
	{
		if (__instance == null || disconnectedBlocksOut == null || disconnectedBlocksOut.Count == 0) return;
		SanitizeOctreeSplitGroups(__instance, disconnectedBlocksOut);
	}

	private static bool OctreeSplitDisconnectedPrefix(
		Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent __instance,
		Keen.VRage.Library.Collections.PooledList<System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>> disconnectedBlocks,
		out bool __state)
	{
		__state = false;
		if (__instance == null || disconnectedBlocks == null || disconnectedBlocks.Count == 0) return true;
		if (_splitRecursionDepth >= MaxSplitRecursionDepth)
		{
			disconnectedBlocks.Clear();
			GameLog.Instance.WarnOnce("octree-split-depth",
				$"keen guards: aborted nested grid split at depth {_splitRecursionDepth} to prevent stack overflow");
			return false;
		}

		var seen = new System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>();
		bool modified = false;
		for (int i = disconnectedBlocks.Count - 1; i >= 0; i--)
		{
			var set = disconnectedBlocks[i];
			if (set == null || set.Count == 0)
			{
				disconnectedBlocks.RemoveAt(i);
				modified = true;
				continue;
			}
			System.Collections.Generic.List<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>? toDrop = null;
			foreach (var block in set)
			{
				if (block == null || !seen.Add(block))
				{
					toDrop ??= new();
					toDrop.Add(block!);
				}
			}
			if (toDrop != null)
			{
				foreach (var dup in toDrop) set.Remove(dup);
				modified = true;
			}
			if (set.Count == 0)
			{
				disconnectedBlocks.RemoveAt(i);
				modified = true;
			}
		}

		if (modified)
			GameLog.Instance.WarnOnce("octree-split-dedup", "keen guards: removed duplicate block entries from a grid split batch");

		int liveBlockCount = __instance.CubeBlockCount;
		if (seen.Count == 0 || seen.Count >= liveBlockCount)
		{
			disconnectedBlocks.Clear();
			GameLog.Instance.WarnOnce("octree-split-all-blocks",
				$"keen guards: cancelled a grid split that would detach all {seen.Count} block(s) from the grid");
			return false;
		}

		_splitRecursionDepth++;
		__state = true;
		return true;
	}

	private static Exception? OctreeSplitDisconnectedFinalizer(Exception? __exception, bool __state)
	{
		if (__state) _splitRecursionDepth--;
		return __exception;
	}

	private static void SanitizeOctreeSplitGroups(
		Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees.BlockOctreeComponent octree,
		Keen.VRage.Library.Collections.PooledList<System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>> disconnectedBlocks)
	{
		if (octree.CubeBlockCount <= 1)
		{
			disconnectedBlocks.Clear();
			GameLog.Instance.WarnOnce("octree-split-single-block",
				"keen guards: cancelled a grid split on a grid with one or fewer blocks");
			return;
		}

		var dict = octree._disconnectedGroupsDictionary;
		if (dict == null || dict.KeyCount == 0) return;
		if (dict.KeyCount == 1)
		{
			disconnectedBlocks.Clear();
			GameLog.Instance.WarnOnce("octree-split-single-group",
				"keen guards: cancelled a grid split with only one octree group");
			return;
		}

		var groups = new System.Collections.Generic.List<System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>>(dict.KeyCount);
		using (var buffer = Keen.VRage.Library.Memory.Buffer.Inline16<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>("KeenGuards.SanitizeOctreeSplit"))
		{
			foreach (var kv in dict)
			{
				var set = new System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>();
				foreach (int unionIdx in kv.Value)
				{
					if (!octree._unionIndexToNodeIndex.TryGetValue(unionIdx, out int nodeIndex)) continue;
					octree.CollectAllCubeBlocks(nodeIndex, buffer);
					var data = buffer.Data;
					for (int i = 0; i < data.Length; i++)
					{
						if (data[i] != null) set.Add(data[i]);
					}
					buffer.Clear();
				}
				if (set.Count > 0) groups.Add(set);
			}
		}

		if (groups.Count <= 1)
		{
			disconnectedBlocks.Clear();
			GameLog.Instance.WarnOnce("octree-split-single-group",
				"keen guards: cancelled a grid split whose octree subtrees resolved to a single block group");
			return;
		}

		int[] parent = new int[groups.Count];
		for (int i = 0; i < parent.Length; i++) parent[i] = i;
		int Find(int x)
		{
			while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
			return x;
		}

		var blockToGroup = new System.Collections.Generic.Dictionary<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent, int>();
		bool mergedAny = false;
		for (int g = 0; g < groups.Count; g++)
		{
			foreach (var block in groups[g])
			{
				if (blockToGroup.TryGetValue(block, out int firstGroup))
				{
					int ra = Find(firstGroup);
					int rb = Find(g);
					if (ra != rb)
					{
						parent[rb] = ra;
						mergedAny = true;
					}
				}
				else
				{
					blockToGroup[block] = g;
				}
			}
		}

		if (!mergedAny)
		{
			var outSeen = new System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>();
			bool valid = true;
			for (int i = 0; i < disconnectedBlocks.Count; i++)
			{
				var set = disconnectedBlocks[i];
				if (set == null || set.Count == 0) { valid = false; break; }
				foreach (var block in set)
				{
					if (block == null || !outSeen.Add(block)) { valid = false; break; }
				}
				if (!valid) break;
			}
			if (valid && outSeen.Count > 0 && outSeen.Count < blockToGroup.Count)
				return;
		}

		var merged = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>>();
		for (int g = 0; g < groups.Count; g++)
		{
			int root = Find(g);
			if (!merged.TryGetValue(root, out var target))
			{
				target = new System.Collections.Generic.HashSet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.CubeBlockComponent>();
				merged[root] = target;
			}
			foreach (var block in groups[g]) target.Add(block);
		}

		if (merged.Count <= 1)
		{
			disconnectedBlocks.Clear();
			GameLog.Instance.WarnOnce("octree-split-shared-block",
				"keen guards: cancelled a grid split whose disconnected octree subtrees shared the same block(s)");
			return;
		}

		int keepRoot = -1;
		int keepCount = -1;
		foreach (var kv in merged)
		{
			if (kv.Value.Count > keepCount)
			{
				keepCount = kv.Value.Count;
				keepRoot = kv.Key;
			}
		}

		disconnectedBlocks.Clear();
		foreach (var kv in merged)
		{
			if (kv.Key != keepRoot && kv.Value.Count > 0)
				disconnectedBlocks.Add(kv.Value);
		}
		GameLog.Instance.WarnOnce("octree-split-merged",
			$"keen guards: merged overlapping octree split subtrees into {merged.Count} disjoint block group(s)");
	}

	// ToolbarActionBlock.UpdateValid reads _toolbar.Block.Grid without checks; welding a block to functional fired it
	// for a slot whose toolbar block or grid was gone, on the server thread (group 96ee6d64b76c7858).
	private static Exception? ToolbarBlockValidFinalizer(Exception? __exception)
	{
		if (__exception is not NullReferenceException) return __exception;
		GameLog.Instance.WarnOnce("toolbar-block-valid", "keen guards: a toolbar slot's block or its toolbar's grid was gone while rechecking it; left as it was");
		return null;
	}

	// ToolbarActionGroup.UpdateValid sets Valid = false first, then walks the grid's connection groups; a grid split
	// or merge announced mid-walk indexed past them (group 96ee6d64b76c7858). The slot stays invalid until the next recheck.
	private static Exception? ToolbarGroupValidFinalizer(Exception? __exception)
	{
		if (__exception is not ArgumentOutOfRangeException) return __exception;
		GameLog.Instance.WarnOnce("toolbar-group-valid", "keen guards: a toolbar group slot was rechecked while its grid's groups were changing; left invalid");
		return null;
	}

	// An Accepted contract state can reach the client before SyncContractsStateModel has loaded _models; the async void
	// SetDelayedGPS then dereferences null and the unobserved exception kills the game (group e1d893ace23642df).
	// Skipping is safe: once the models load, Keen runs UpdateGPS(Accepted) for every accepted contract itself.
	private static bool DelayedGpsPrefix(Keen.Game2.Client.GameSystems.Contracts.ContractModelClientSessionComponent __instance)
	{
		if (__instance._models != null) return true;
		GameLog.Instance.WarnOnce("contract-delayed-gps", "keen guards: a contract was accepted before this game had the contract models; its marker is placed when they arrive");
		return false;
	}

	private static FieldInfo? _dynVoxelStorageField;
	private static FieldInfo? _dynStorageAnchorField;
	private static FieldInfo? _voxelClipmapField;
	private static MethodInfo? _voxelPostProcessCellsMethod;
	private static MethodInfo? _voxelUpdatePositionMethod;

	private static Type RequireVoxelClientType(string fullName)
		=> Type.GetType(fullName + ", VRage.Voxels.Client")
			?? AccessTools.TypeByName(fullName)
			?? throw new TypeLoadException(fullName);

	private static FieldInfo RequireField(Type type, string name)
		=> type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
			?? throw new MissingFieldException(type.FullName, name);

	private static MethodInfo RequireMethod(Type type, string name, Type[]? parameters = null)
		=> AccessTools.Method(type, name, parameters)
			?? throw new MissingMethodException(type.FullName, name);

	// DynamicVoxelRenderComponent.CreateRenderDataBuilder and CreateVoxelRenderSetup read
	// _storage.Anchor?.TryGet<VoxelPlanetRenderComponent>() while building scene render data. If a replicated
	// batch runs before the referenced anchor entity is built (CompositionData == null), TryGet throws NRE.
	// Clearing the uninitialized stub reference triggers Keen's safe base fallback and lets OnBundleAddedToScene
	// re-anchor by position once the bundle enters the scene.
	private static void DynamicVoxelStubAnchorPrefix(object __instance)
	{
		if (_dynVoxelStorageField?.GetValue(__instance) is not DynamicVoxelStorageComponent storage) return;
		Entity? anchor = storage.Anchor;
		if (anchor == null || !EntityAllocator.IsStub(anchor)) return;
		if (_dynStorageAnchorField?.GetValue(storage) is WeakEntityReference weak)
			weak.Entity = null;
		GameLog.Instance.WarnOnce("dynamic-voxel-stub-anchor",
			$"keen guards: cleared uninitialized stub anchor on DynamicVoxelStorageComponent ({storage.Entity}); using fallback render setup");
	}

	private static bool HasInitializedClipmap(object instance)
		=> _voxelClipmapField == null || _voxelClipmapField.GetValue(instance) != null;

	// If OnAddedToScene fails partway (for example in CreateRenderDataBuilder), _clipmap remains null and the
	// component is never registered with VoxelRenderUpdateSessionComponent. Skipping OnBeforeRemovedFromScene when
	// _clipmap is null prevents both _clipmap.Dispose() NRE and UnregisterClipmap calling RemoveAtFast(0) on an
	// unrelated registered component.
	private static bool VoxelBeforeRemovedNullClipmapPrefix(object __instance)
	{
		if (HasInitializedClipmap(__instance)) return true;
		GameLog.Instance.WarnOnce("voxel-clipmap-null-remove",
			"keen guards: skipped VoxelRenderComponent.OnBeforeRemovedFromScene because clipmap was never initialized");
		return false;
	}

	private static bool VoxelSkipNullClipmapPrefix(object __instance, MethodBase __originalMethod)
	{
		if (HasInitializedClipmap(__instance)) return true;
		GameLog.Instance.WarnOnce("voxel-clipmap-null-" + __originalMethod.Name,
			$"keen guards: skipped VoxelRenderComponent.{__originalMethod.Name} because clipmap is null");
		return false;
	}

	private static bool VoxelFreezeClipmapGetPrefix(object __instance, ref bool __result)
	{
		if (HasInitializedClipmap(__instance)) return true;
		__result = false;
		GameLog.Instance.WarnOnce("voxel-clipmap-null-get_FreezeClipmap",
			"keen guards: FreezeClipmap getter returned false because clipmap is null");
		return false;
	}

	private static bool VoxelWaitClipmapWorkCompletedPrefix(object __instance, ref Keen.VRage.Library.Threading.Task __result)
	{
		if (HasInitializedClipmap(__instance)) return true;
		__result = System.Threading.Tasks.Task.CompletedTask;
		GameLog.Instance.WarnOnce("voxel-clipmap-null-WaitClipmapWorkCompleted",
			"keen guards: WaitClipmapWorkCompleted returned completed because clipmap is null");
		return false;
	}

	// ReadyToRun inlines PostProcessCells() and UpdatePosition() into their DCS *_InvocationStub loop helpers in
	// VRage.Voxels.Client.dll, bypassing patches on the inner instance methods alone. Check each element of the
	// chunk on the fast path; only when a stub/null clipmap is encountered run healthy elements individually.
	private static unsafe bool VoxelPostProcessCellsInvocationPrefix([HarmonyArgument(0)] byte** dataPointers, [HarmonyArgument(1)] int loops)
		=> RunHealthyVoxelChunk(dataPointers, loops, useActiveMask: false, _voxelPostProcessCellsMethod,
			"voxel-clipmap-null-PostProcessCells", "PostProcessCells");

	private static unsafe bool VoxelUpdatePositionInvocationPrefix([HarmonyArgument(0)] byte** dataPointers, [HarmonyArgument(1)] int loops)
		=> RunHealthyVoxelChunk(dataPointers, loops, useActiveMask: true, _voxelUpdatePositionMethod,
			"voxel-clipmap-null-UpdatePosition", "UpdatePosition");

	private static unsafe bool IsVoxelChunkHealthy(byte** dataPointers, int loops, bool useActiveMask)
	{
		if (loops <= 0 || dataPointers == null || _voxelClipmapField == null) return true;
		int* strides = (int*)dataPointers[-1];
		ulong* maskPtr = useActiveMask ? (ulong*)dataPointers[-2] : null;
		ulong mask = 0uL;
		ulong bit = 0uL;
		byte* elemPtr = dataPointers[1];
		for (int i = 0; i < loops; i++)
		{
			bool active = true;
			if (useActiveMask)
			{
				if (bit == 0L) { bit = 1uL; mask = *maskPtr++; }
				active = (bit & mask) != 0L;
				bit <<= 1;
			}
			if (active)
			{
				var bind = (InstanceBind<object>*)elemPtr;
				if (bind->IsEmpty || bind->Instance is not { } inst || _voxelClipmapField.GetValue(inst) == null)
					return false;
			}
			if (i + 1 < loops) elemPtr += strides[1];
		}
		return true;
	}

	private static unsafe bool RunHealthyVoxelChunk(byte** dataPointers, int loops, bool useActiveMask,
		MethodInfo? method, string warnTag, string actionName)
	{
		if (IsVoxelChunkHealthy(dataPointers, loops, useActiveMask)) return true;
		int* strides = (int*)dataPointers[-1];
		ulong* maskPtr = useActiveMask ? (ulong*)dataPointers[-2] : null;
		ulong mask = 0uL;
		ulong bit = 0uL;
		while (true)
		{
			bool active = true;
			if (useActiveMask)
			{
				if (bit == 0L) { bit = 1uL; mask = *maskPtr++; }
				active = (bit & mask) != 0L;
				bit <<= 1;
			}
			if (active)
			{
				var bind = (InstanceBind<object>*)dataPointers[1];
				object? inst = bind->IsEmpty ? null : bind->Instance;
				if (inst != null && (_voxelClipmapField == null || _voxelClipmapField.GetValue(inst) != null))
				{
					try { method!.Invoke(inst, null); }
					catch (TargetInvocationException tie) when (tie.InnerException != null)
					{
						ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
					}
				}
				else
				{
					GameLog.Instance.WarnOnce(warnTag,
						$"keen guards: skipped {actionName} on a voxel render component with no initialized clipmap");
				}
			}
			if (--loops == 0) break;
			*dataPointers += *strides;
			dataPointers[1] += strides[1];
		}
		return false;
	}

	// Native HkColliderQueryDispatcher in VRage.Physics.Native.dll dereferences args->m_collider without a null check
	// (movzx eax, byte ptr [rbx+18h]), causing a fatal 0xC0000005 access violation whenever a worker job queries a
	// HavokShape or LargeColliderBase section whose handle was concurrently disposed during block fracture or despawn.
	internal static bool IsColliderDisposed(object collider)
	{
		if (collider == null) return true;
		if (collider is Keen.VRage.Physics.Havok.Util.HkReferenceObjectWrapper wrapper)
			return wrapper.IsDisposed;
		if (collider is Keen.VRage.Physics.Havok.Colliders.Large.LargeColliderBase large)
			return System.Threading.Volatile.Read(ref large._referenceCount) <= 0;
		return false;
	}

	private static bool HavokColliderAlivePrefix(object __instance, MethodBase __originalMethod)
	{
		if (!IsColliderDisposed(__instance)) return true;
		GameLog.Instance.WarnOnce("havok-disposed-collider-" + __originalMethod.Name,
			$"keen guards: skipped {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name} on a disposed Havok collider");
		return false;
	}

	private static bool HavokCastColliderPrefix(object __instance, in Keen.VRage.Physics.Queries.ColliderCastArgs args)
	{
		if (!IsColliderDisposed(__instance) && !IsColliderDisposed(args.Collider)) return true;
		GameLog.Instance.WarnOnce("havok-disposed-collider-CastCollider",
			"keen guards: skipped CastCollider because the target or swept Havok collider was already disposed");
		return false;
	}

	private static bool HavokQueryColliderPrefix(object __instance, in Keen.VRage.Physics.Queries.ColliderQueryArgs args)
	{
		if (!IsColliderDisposed(__instance) && !IsColliderDisposed(args.Collider)) return true;
		GameLog.Instance.WarnOnce("havok-disposed-collider-QueryCollider",
			"keen guards: skipped QueryCollider because the target or queried Havok collider was already disposed");
		return false;
	}

	private static unsafe bool HkCastRayNativePrefix(HkColliderQueryDispatcher.HkColliderCastRayArgs* args)
	{
		if (args != null && args->__Instance.m_collider != IntPtr.Zero) return true;
		GameLog.Instance.WarnOnce("havok-native-query-CastRay",
			"keen guards: skipped HkColliderQueryDispatcher.CastRay with a null native shape handle");
		return false;
	}

	private static unsafe bool HkCastShapeNativePrefix(HkColliderQueryDispatcher.HkColliderCastColliderArgs* args)
	{
		if (args != null && args->__Instance.m_collider != IntPtr.Zero && args->__Instance.m_castedCollider != IntPtr.Zero) return true;
		GameLog.Instance.WarnOnce("havok-native-query-CastShape",
			"keen guards: skipped HkColliderQueryDispatcher.CastShape with a null native shape handle");
		return false;
	}

	private static unsafe bool HkQueryAabbNativePrefix(HkColliderQueryDispatcher.HkColliderQueryAABBArgs* args, MethodBase __originalMethod)
	{
		if (args != null && args->__Instance.m_collider != IntPtr.Zero) return true;
		GameLog.Instance.WarnOnce("havok-native-query-" + __originalMethod.Name,
			$"keen guards: skipped HkColliderQueryDispatcher.{__originalMethod.Name} with a null native shape handle");
		return false;
	}

	private static unsafe bool HkNearestPointNativePrefix(HkColliderQueryDispatcher.HkColliderNearestPointsArgs* args)
	{
		if (args != null && args->__Instance.m_collider != IntPtr.Zero) return true;
		GameLog.Instance.WarnOnce("havok-native-query-NearestPointsToPoint",
			"keen guards: skipped HkColliderQueryDispatcher.NearestPointsToPoint with a null native shape handle");
		return false;
	}

	private static unsafe bool HkNearestColliderNativePrefix(HkColliderQueryDispatcher.HkColliderNearestPointsToColliderArgs* args)
	{
		if (args != null && args->__Instance.m_collider != IntPtr.Zero && args->__Instance.m_queryCollider != IntPtr.Zero) return true;
		GameLog.Instance.WarnOnce("havok-native-query-NearestPointsToCollider",
			"keen guards: skipped HkColliderQueryDispatcher.NearestPointsToCollider with a null native shape handle");
		return false;
	}

	private readonly struct SaveWaitCaller
	{
		public readonly int ThreadId;
		public readonly Keen.VRage.Library.Threading.ContinuationQueue Queue;

		public SaveWaitCaller(int threadId, Keen.VRage.Library.Threading.ContinuationQueue queue)
		{
			ThreadId = threadId;
			Queue = queue;
		}
	}

	// InProcessServerThread.RunSession installs _mainThreadSyncContext on the In-Process Server Thread, and Keen's
	// ContinuationQueueContinuation.ShouldContinueDirectly checks current.Queue == queue without checking ManagedThreadId.
	// When WorldSessionComponent.RunGuardedSaveAsync completes _isSavingCompletionSource on the In-Process Server Thread,
	// Main Thread callers such as GameAppComponent.TransitionToGame / LoadGameAsync resume inline on the server thread and
	// crash Avalonia with "Call from invalid thread". Hop back onto the caller's ContinuationQueue via MoveTo().
	private static void WaitForSavingPrefix(out SaveWaitCaller __state)
	{
		__state = new SaveWaitCaller(Environment.CurrentManagedThreadId,
			Keen.VRage.Library.Threading.SynchronizationContext.Current?.Queue);
	}

	private static void WaitForSavingPostfix(SaveWaitCaller __state, ref Keen.VRage.Library.Threading.Task __result)
	{
		if (__state.Queue == null || __result.IsCompleted) return;
		__result = ResumeSaveWaitOnCallerQueue(__result, __state.Queue, __state.ThreadId);
	}

	private static readonly Keen.VRage.Library.Threading.NamedLifetime SaveWaitLifetime = new("SE2OnlineSaveWait");

	private static async Keen.VRage.Library.Threading.Task ResumeSaveWaitOnCallerQueue(
		Keen.VRage.Library.Threading.Task saveTask,
		Keen.VRage.Library.Threading.ContinuationQueue callerQueue,
		int callerThreadId)
	{
		await Keen.VRage.Library.Threading.Task.SetLifetime(SaveWaitLifetime);
		ExceptionDispatchInfo captured = null;
		try
		{
			await saveTask;
		}
		catch (Exception ex)
		{
			captured = ExceptionDispatchInfo.Capture(ex);
		}
		if (Environment.CurrentManagedThreadId != callerThreadId)
		{
			GameLog.Instance.WarnOnce("wait-for-save-thread",
				"keen guards: WaitForSavingToFinish completed off the caller thread; hopping back to the caller queue");
			await callerQueue.MoveTo();
		}
		captured?.Throw();
	}

	private static AccessTools.FieldRef<Keen.VRage.DCS.Utils.CommandBufferBase, System.Collections.Generic.List<byte[]>> _cbCommittedBuffers;
	private static AccessTools.FieldRef<Keen.VRage.DCS.Utils.CommandBufferBase.WithObjects, System.Collections.Generic.List<ValueTuple<object>>> _cbObjects;
	private static AccessTools.FieldRef<Keen.VRage.DCS.Utils.CommandBufferBase.WithObjects, int> _cbObjectOffset;

	private static void InitCommandBufferAccessors()
	{
		_cbCommittedBuffers ??= AccessTools.FieldRefAccess<Keen.VRage.DCS.Utils.CommandBufferBase, System.Collections.Generic.List<byte[]>>("_committedBuffers");
		_cbObjects ??= AccessTools.FieldRefAccess<Keen.VRage.DCS.Utils.CommandBufferBase.WithObjects, System.Collections.Generic.List<ValueTuple<object>>>("_objects");
		_cbObjectOffset ??= AccessTools.FieldRefAccess<Keen.VRage.DCS.Utils.CommandBufferBase.WithObjects, int>("_objectIndexOffset");
	}

	private static int ReadActiveBufferBytes(byte[] buffer)
	{
		int committed = Unsafe.ReadUnaligned<int>(ref buffer[4]);
		if (committed != 0) return committed;
		int running = Unsafe.ReadUnaligned<int>(ref buffer[0]);
		if (running <= buffer.Length) return running;
		SpinWait spin = default;
		while ((committed = Volatile.Read(ref Unsafe.As<byte, int>(ref buffer[4]))) == 0)
			spin.SpinOnce();
		return committed;
	}

	private static void SetActiveBufferBytes(byte[] buffer, int activeBytes)
	{
		if (Unsafe.ReadUnaligned<int>(ref buffer[4]) != 0)
			Unsafe.WriteUnaligned(ref buffer[4], activeBytes);
		Unsafe.WriteUnaligned(ref buffer[0], activeBytes);
	}

	// InProcessServerPeerTransportSessionComponent.ReplayData and InProcessClientPeerTransportSessionComponent.ReplayData
	// replay DataCommandBuffer entries directly via DataMarshal.GetDataPointer without checking Scene.IsEntityAlive. When a
	// paired entity's DEntity was already destroyed in the target scene, Scene.GetDataPointer throws NullReferenceException.
	// Compact only the dead-entity records out of _committedBuffers so every live entity's command in the batch still runs.
	private static void DataCommandReplayServerPrefix(
		Keen.VRage.Multiplayer.Transport.InProcess.DataCommandBuffer __instance,
		Keen.VRage.Multiplayer.Transport.InProcess.ReplicationTranslationCloningContext translationContext,
		Keen.VRage.DCS.Scenes.Scene scene)
	{
		if (__instance == null || translationContext == null || scene == null) return;
		ScrubDataCommandBuffer(__instance, translationContext, scene);
	}

	private static void DataCommandReplayClientPrefix(
		Keen.VRage.Multiplayer.Transport.InProcess.DataCommandBuffer __instance,
		Keen.VRage.DCS.Scenes.Scene scene)
	{
		if (__instance == null || scene == null) return;
		ScrubDataCommandBuffer(__instance, null, scene);
	}

	private static void ScrubDataCommandBuffer(
		Keen.VRage.DCS.Utils.CommandBufferBase.WithObjects cb,
		Keen.VRage.Multiplayer.Transport.InProcess.ReplicationTranslationCloningContext translationContext,
		Keen.VRage.DCS.Scenes.Scene scene)
	{
		var buffers = _cbCommittedBuffers(cb);
		var objects = _cbObjects(cb);
		int indexOffset = _cbObjectOffset(cb);
		int dropped = 0;

		for (int i = 0; i < buffers.Count; i++)
		{
			byte[] buf = buffers[i];
			int activeBytes = ReadActiveBufferBytes(buf);
			if (activeBytes <= 8) continue;

			int pos = 8;
			int writePos = -1;
			while (pos < activeBytes)
			{
				if (pos + 12 > activeBytes) break;
				int objectId = Unsafe.ReadUnaligned<int>(ref buf[pos]);
				int dataSize = Unsafe.ReadUnaligned<int>(ref buf[pos + 8]);
				int recordLen = 12 + (dataSize >= 0 ? dataSize : 0);
				if (recordLen < 12 || pos + recordLen > activeBytes) break;

				int listIdx = objectId - indexOffset;
				Entity rawEntity = (uint)listIdx < (uint)objects.Count ? objects[listIdx].Item1 as Entity : null;
				bool keep;
				if (translationContext != null)
				{
					bool skip = false;
					Entity mapped = rawEntity == null
						? null
						: translationContext.TryRemap(rawEntity,
							Keen.VRage.Multiplayer.Replications.FailureStrategies.ReplicationFailureStrategy.Skip,
							ref skip) as Entity;
					keep = skip || (mapped != null && !EntityAllocator.IsStub(mapped) && scene.IsEntityAlive(mapped.DEntity));
				}
				else
				{
					keep = rawEntity != null && !EntityAllocator.IsStub(rawEntity) && scene.IsEntityAlive(rawEntity.DEntity);
				}

				if (!keep)
				{
					if (writePos < 0) writePos = pos;
					dropped++;
				}
				else if (writePos >= 0)
				{
					System.Buffer.BlockCopy(buf, pos, buf, writePos, recordLen);
					writePos += recordLen;
				}
				pos += recordLen;
			}

			if (writePos >= 0 && pos == activeBytes)
				SetActiveBufferBytes(buf, writePos);
		}

		if (dropped > 0)
			GameLog.Instance.WarnOnce("inprocess-replay-data-dead",
				$"keen guards: skipped {dropped} in-process data command(s) targeting entities no longer in the scene");
	}

	// When GameEntitySerializer.BuildFromBundleAsync unrolls a failed parallel spawn via UnrollFailedSpawnIfNeeded,
	// entities that recorded deferred C_ADD_DATA / C_RECORD_WRITE / C_REMOVE_DATA / C_REMOVE_ENTITY commands into a worker
	// Scene.CommandBuffer are destroyed immediately, leaving their DEntity slots with a null ArchetypeRef. On the next
	// Scene.Tick, Scene.CommandBuffer.Replay calls Scene.TryGetDataPointer without checking IsEntityAlive and crashes in
	// Scene.Archetype.TypeIndex. Fast-scan and drop only dead-DEntity commands in-place so live commands still replay.
	private static void SceneCommandBufferReplayPrefix(Keen.VRage.DCS.Utils.CommandBufferBase __instance, Keen.VRage.DCS.Scenes.Scene scene)
	{
		if (__instance == null || scene == null) return;
		var buffers = _cbCommittedBuffers(__instance);
		int dSize = Unsafe.SizeOf<DEntity>();
		int dropped = 0;

		for (int i = 0; i < buffers.Count; i++)
		{
			byte[] buf = buffers[i];
			int activeBytes = ReadActiveBufferBytes(buf);
			if (activeBytes <= 8) continue;

			int pos = 8;
			int writePos = -1;
			bool malformed = false;
			while (pos < activeBytes)
			{
				if (pos + 1 + dSize > activeBytes) { malformed = true; break; }
				byte cmd = buf[pos];
				DEntity target = Unsafe.ReadUnaligned<DEntity>(ref buf[pos + 1]);
				int recordLen;
				switch (cmd)
				{
				case 0:
					if (pos + 1 + dSize + 12 > activeBytes) { malformed = true; recordLen = 0; break; }
					int payloadLen = Unsafe.ReadUnaligned<int>(ref buf[pos + 1 + dSize + 8]);
					if (payloadLen < 0 || pos + 1 + dSize + 12 + payloadLen > activeBytes) { malformed = true; recordLen = 0; break; }
					recordLen = 1 + dSize + 12 + payloadLen;
					break;
				case 1:
					recordLen = 1 + dSize + 8;
					if (pos + recordLen > activeBytes) malformed = true;
					break;
				case 2:
					recordLen = 1 + dSize + 4;
					if (pos + recordLen > activeBytes) malformed = true;
					break;
				case 3:
					recordLen = 1 + dSize;
					break;
				default:
					malformed = true;
					recordLen = 0;
					break;
				}
				if (malformed) break;

				bool keep = !target.IsEmpty && scene.IsEntityAlive(target);
				if (!keep)
				{
					if (writePos < 0) writePos = pos;
					dropped++;
				}
				else if (writePos >= 0)
				{
					System.Buffer.BlockCopy(buf, pos, buf, writePos, recordLen);
					writePos += recordLen;
				}
				pos += recordLen;
			}

			if (!malformed && writePos >= 0 && pos == activeBytes)
				SetActiveBufferBytes(buf, writePos);
		}

		if (dropped > 0)
			GameLog.Instance.WarnOnce("scene-cb-dead-entity",
				$"keen guards: skipped {dropped} deferred scene command(s) for entities destroyed before replay");
	}
}
