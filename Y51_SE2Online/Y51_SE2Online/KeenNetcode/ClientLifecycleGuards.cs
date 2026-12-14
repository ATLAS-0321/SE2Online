#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.Weather;
using Keen.Game2.Client.WorldObjects;
using Keen.Game2.Client.WorldObjects.Weather;
using Keen.Game2.Simulation.GameSystems.Weather;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.Shared;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.SpatialTrigger;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Game.Utils;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.CoreData;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Physics.Data;
using Keen.VRage.Render.Contracts;
using Keen.VRage.Voxels.Components;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Client simulation and render lifecycle guards for SE2 4.1.1 crashes triggered by multiplayer entity/world lifecycles:
/// 1) Stale EntityParentData.ParentEntity in CharacterComponent.PositionUpdate and EntityParentDataUpdate.PositionUpdate.
/// 2) Missing/stub planet in WeatherEventComponent, WeatherModifierRenderComponent, and CameraWeatherEffectsComponent
///    aborting AddEntityBundleToScene or crashing worker jobs, plus ClosestPlanetFinderComponent._planetsTrigger guards
///    and deferred recovery when the planet enters the scene later.
/// 3) Stale RenderView.LocalShadowsStreamingRoot / LocalEnvironmentRoot surviving RootEntityComponent.OnRemovedFromScene
///    and hitting recycled DCS slots in LightEntityComponent.ShadowPriorityUpdateContext.BeginWarp or Cascade.ComputeCascadeView.
/// </summary>
internal static class ClientLifecycleGuards
{
	private delegate bool TryGetRenderEntityDelegate(object sceneManager, RenderId id, out Entity? entity);

	// Deferred cleanup of orphaned EntityParentData so DCS archetype mutation never happens inside a chunk job iteration.
	private static readonly ConditionalWeakTable<Scene, ConcurrentQueue<DEntity>> _staleParentCleanup = new();
	private static int _staleParentEverQueued;

	// Deferred recovery for weather events/modifiers that replicated before their referenced planet entered the scene.
	private static readonly object _weatherPendingLock = new();
	private static readonly List<WeatherEventComponent> _pendingWeatherEvents = new();
	private static readonly List<WeatherModifierRenderComponent> _pendingWeatherModifiers = new();

	private static Func<ReadOnlyEntityData<WorldTransform>, Scene?>? _getReadOnlyTransformScene;

	private static Func<WeatherEventComponent, WeakEntityReference?>? _getWeatherEventPlanetRef;
	private static Action<WeakEntityReference, bool>? _setWeakRefIsActive;

	private static Func<CameraWeatherEffectsComponent, IEntityTrigger?>? _getCameraWeatherTrigger;
	private static Func<CameraWeatherEffectsComponent, WeakEntityReference?>? _getCameraActiveWeather;
	private static Action<CameraWeatherEffectsComponent>? _invokeCameraUpdateActiveWeather;
	private static Action<CameraWeatherEffectsComponent>? _invokeCameraClearActiveWeather;

	private static Func<ClosestPlanetFinderComponent, IEntityTrigger?>? _getPlanetsTrigger;
	private static Func<ClosestPlanetFinderComponent, WeakEntityReference?>? _getClosestPlanet;
	private static Action<ClosestPlanetFinderComponent, WeakEntityReference?>? _setClosestPlanet;
	private static Action<ClosestPlanetFinderComponent>? _invokeOnFindClosestPlanet;

	private static Func<object?>? _getRenderSettings;
	private static Func<object?>? _getRenderScene;
	private static Func<object, RootEntity?>? _getShadowStreamingRoot;
	private static Func<object, RootEntity?>? _getLocalEnvironmentRoot;
	private static Action<object, RootEntity?, Vector3>? _setShadowStreamingRoot;
	private static Action<object, RootEntity?, BoundingBox?>? _setLocalEnvironmentRoot;
	private static TryGetRenderEntityDelegate? _tryGetRenderEntity;
	private static Func<object, Dictionary<DEntity, Entity>?>? _getStagedRenderEntities;
	private static Func<Entity, object?>? _tryGetRootEntityComponent;

	internal static void Install(Harmony harmony, Action<string, Action> guard)
	{
		guard("entity parent position update", () =>
		{
			_getReadOnlyTransformScene = CompileFieldGetter<ReadOnlyEntityData<WorldTransform>, Scene?>("_scene");
			MethodInfo charPosUpdate = RequireMethod(typeof(CharacterComponent), "PositionUpdate");
			MethodInfo charPosStub = RequireMethod(typeof(CharacterComponent), "PositionUpdate_InvocationStub");
			harmony.Patch(charPosUpdate, prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(CharacterPositionUpdatePrefix)));
			harmony.Patch(charPosStub, prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(CharacterPositionUpdateInvocationPrefix)));

			MethodInfo genericPosUpdate = RequireMethod(typeof(EntityParentDataUpdate), "PositionUpdate");
			Type genericContainer = AccessTools.TypeByName("Keen.Game2.Simulation.WorldObjects.Shared.EntityParentDataUpdate_GeneratedContainer")
				?? throw new MissingMemberException("EntityParentDataUpdate_GeneratedContainer");
			MethodInfo genericPosStub = RequireMethod(genericContainer, "PositionUpdate_InvocationStub");
			harmony.Patch(genericPosUpdate, prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(GenericParentPositionUpdatePrefix)));
			harmony.Patch(genericPosStub, prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(GenericParentPositionUpdateInvocationPrefix)));

			MethodInfo sessionUpdate = RequireMethod(typeof(Session), nameof(Session.Update), new[] { typeof(bool) });
			harmony.Patch(sessionUpdate, postfix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(SessionUpdateDrainStaleParentsPostfix)));
		});

		guard("weather modifier and event missing planet", () =>
		{
			_getWeatherEventPlanetRef = CompileFieldGetter<WeatherEventComponent, WeakEntityReference?>("_planet");
			_setWeakRefIsActive = CompileFieldSetter<WeakEntityReference, bool>("_isActive");

			Type weatherEventType = typeof(WeatherEventComponent);
			harmony.Patch(RequireMethod(weatherEventType, "Keen.VRage.Core.Game.Systems.IEntityBundleListener.OnBundleAddedToScene", Type.EmptyTypes),
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(WeatherEventOnBundleAddedPrefix)));
			harmony.Patch(RequireMethod(weatherEventType, "Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", Type.EmptyTypes),
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(WeatherEventBeforeRemovedPrefix)));

			Type weatherRenderType = typeof(WeatherModifierRenderComponent);
			harmony.Patch(RequireMethod(weatherRenderType, nameof(WeatherModifierRenderComponent.OnAddedToScene), Type.EmptyTypes),
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(WeatherModifierOnAddedPrefix)));
			harmony.Patch(RequireMethod(weatherRenderType, "SpawnEntity", Type.EmptyTypes),
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(WeatherModifierSpawnEntityPrefix)));
			harmony.Patch(RequireMethod(weatherRenderType, nameof(WeatherModifierRenderComponent.OnBeforeRemovedFromScene), Type.EmptyTypes),
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(WeatherModifierBeforeRemovedPrefix)));

			Type planetEnvType = typeof(PlanetEnvironmentRenderComponent);
			harmony.Patch(RequireMethod(planetEnvType, "Keen.VRage.Core.Game.Systems.IInSceneListener.OnAddedToScene", Type.EmptyTypes),
				postfix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(PlanetEnvironmentOnAddedPostfix)));

			Type cameraWeatherType = typeof(CameraWeatherEffectsComponent);
			_getCameraWeatherTrigger = CompileFieldGetter<CameraWeatherEffectsComponent, IEntityTrigger?>("_trigger");
			_getCameraActiveWeather = CompileFieldGetter<CameraWeatherEffectsComponent, WeakEntityReference?>("_activeWeather");
			MethodInfo updateCameraWeather = RequireMethod(cameraWeatherType, "UpdateActiveWeatherEvent", Type.EmptyTypes);
			_invokeCameraUpdateActiveWeather = CompileInstanceAction<CameraWeatherEffectsComponent>(updateCameraWeather);
			MethodInfo? clearCameraWeather = cameraWeatherType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
				.FirstOrDefault(m => m.Name.Contains("ClearActiveEvent", StringComparison.Ordinal) && m.GetParameters().Length == 0);
			if (clearCameraWeather != null)
				_invokeCameraClearActiveWeather = CompileInstanceAction<CameraWeatherEffectsComponent>(clearCameraWeather);

			harmony.Patch(updateCameraWeather,
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(CameraWeatherUpdatePrefix)));
			harmony.Patch(RequireMethod(cameraWeatherType, "UpdateActiveWeatherEvent_InvocationStub"),
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(CameraWeatherUpdateInvocationPrefix)));
		});

		guard("closest planet finder trigger", () =>
		{
			Type finderType = typeof(ClosestPlanetFinderComponent);
			_getPlanetsTrigger = CompileFieldGetter<ClosestPlanetFinderComponent, IEntityTrigger?>("_planetsTrigger");
			_getClosestPlanet = CompileFieldGetter<ClosestPlanetFinderComponent, WeakEntityReference?>("_closestPlanet");
			_setClosestPlanet = CompileFieldSetter<ClosestPlanetFinderComponent, WeakEntityReference?>("_closestPlanet");
			MethodInfo findMethod = RequireMethod(finderType, "OnFindClosestPlanet", Type.EmptyTypes);
			_invokeOnFindClosestPlanet = CompileInstanceAction<ClosestPlanetFinderComponent>(findMethod);

			harmony.Patch(findMethod, prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(ClosestPlanetFindPrefix)));
			harmony.Patch(RequireMethod(finderType, "OnFindClosestPlanet_InvocationStub"),
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(ClosestPlanetFindInvocationPrefix)));
			harmony.Patch(RequireMethod(finderType, "Keen.VRage.Core.Game.Systems.IInSceneListener.OnBeforeRemovedFromScene", Type.EmptyTypes),
				prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(ClosestPlanetBeforeRemovedPrefix)));
		});

		if (AccessTools.TypeByName("Keen.VRage.Render12.Core.CoreSystems") is { } coreSystemsType
			&& AccessTools.TypeByName("Keen.VRage.Render12.SceneSystem.Components.RootEntityComponent") is { } rootEntityCompType
			&& AccessTools.TypeByName("Keen.VRage.Render12.SceneSystem.Components.LightEntityComponent") is { } lightEntityCompType
			&& AccessTools.TypeByName("Keen.VRage.Render12.LightingStage.Cascade") is { } cascadeType)
		{
			guard("render shadow and environment root lifetime", () =>
			{
				Type settingsManagerType = RequireType("Keen.VRage.Render12.Core.Systems.SettingsManager");
				Type sceneManagerType = RequireType("Keen.VRage.Render12.SceneSystem.SceneManager");
				Type renderViewType = RequireType("Keen.VRage.Render12.Primitives.RenderView");
				Type shadowCtxType = AccessTools.Inner(lightEntityCompType, "ShadowPriorityUpdateContext")
					?? throw new MissingMemberException(lightEntityCompType.FullName, "ShadowPriorityUpdateContext");

				_getRenderSettings = CompileStaticFieldGetter(coreSystemsType, "Settings");
				_getRenderScene = CompileStaticFieldGetter(coreSystemsType, "Scene");
				_getShadowStreamingRoot = CompileRenderViewRootGetter(settingsManagerType, renderViewType, "LocalShadowsStreamingRoot");
				_getLocalEnvironmentRoot = CompileRenderViewRootGetter(settingsManagerType, renderViewType, "LocalEnvironmentRoot");
				_setShadowStreamingRoot = CompileSettingsAction<RootEntity?, Vector3>(settingsManagerType, "SetLocalShadowsStreamingRoot");
				_setLocalEnvironmentRoot = CompileSettingsAction<RootEntity?, BoundingBox?>(settingsManagerType, "SetLocalEnvironmentRoot");
				_tryGetRenderEntity = CompileTryGetRenderEntity(sceneManagerType);
				_getStagedRenderEntities = CompileObjectFieldGetter<Dictionary<DEntity, Entity>?>(sceneManagerType, "_stagedEntities");
				_tryGetRootEntityComponent = CompileTryGetComponent(rootEntityCompType);

				harmony.Patch(RequireMethod(rootEntityCompType, "OnRemovedFromScene", Type.EmptyTypes),
					postfix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(RootEntityRemovedPostfix)));
				harmony.Patch(RequireMethod(sceneManagerType, "Tick", Type.EmptyTypes),
					prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(SceneManagerTickPrefix)));
				harmony.Patch(RequireMethod(cascadeType, "ComputeCascadeView"),
					prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(CascadeComputeViewPrefix)));
				harmony.Patch(RequireMethod(shadowCtxType, "BeginWarp", Type.EmptyTypes),
					prefix: new HarmonyMethod(typeof(ClientLifecycleGuards), nameof(ShadowPriorityBeginWarpPrefix)));
			});
		}
	}

	// =========================================================================
	// 1. EntityParentData.ParentEntity lifetime guard (CharacterComponent & EntityParentDataUpdate)
	// =========================================================================

	internal static bool IsValidParent(Scene? scene, DEntity parent)
		=> scene != null && !parent.IsEmpty && scene.IsEntityAlive(parent) && new DEntityContext(scene, parent).Has<WorldTransform>();

	private static void QueueStaleParentCleanup(Scene scene, DEntity child)
	{
		if (child.IsEmpty) return;
		System.Threading.Volatile.Write(ref _staleParentEverQueued, 1);
		_staleParentCleanup.GetOrCreateValue(scene).Enqueue(child);
	}

	private static bool CharacterPositionUpdatePrefix(in EntityParentData data, ReadOnlyEntityData<WorldTransform> transforms)
	{
		Scene? scene = _getReadOnlyTransformScene?.Invoke(transforms);
		if (IsValidParent(scene, data.ParentEntity)) return true;
		GameLog.Instance.WarnOnce("character-parent-missing",
			"keen guards: skipped CharacterComponent.PositionUpdate because EntityParentData.ParentEntity is dead or missing WorldTransform");
		return false;
	}

	private static bool GenericParentPositionUpdatePrefix(in EntityParentData data, ReadOnlyEntityData<WorldTransform> transforms)
	{
		Scene? scene = _getReadOnlyTransformScene?.Invoke(transforms);
		if (IsValidParent(scene, data.ParentEntity)) return true;
		GameLog.Instance.WarnOnce("entity-parent-missing",
			"keen guards: skipped EntityParentDataUpdate.PositionUpdate because EntityParentData.ParentEntity is dead or missing WorldTransform");
		return false;
	}

	private static unsafe bool IsParentChunkHealthy(byte** dataPointers, int loops, Scene? scene)
	{
		if (loops <= 0 || dataPointers == null || scene == null) return true;
		int* strides = (int*)dataPointers[-1];
		byte* parentPtr = dataPointers[1];
		int parentStride = strides[1];
		for (int i = 0; i < loops; i++)
		{
			DEntity parent = ((EntityParentData*)parentPtr)->ParentEntity;
			if (!IsValidParent(scene, parent)) return false;
			if (i + 1 < loops) parentPtr += parentStride;
		}
		return true;
	}

	private static unsafe bool CharacterPositionUpdateInvocationPrefix([HarmonyArgument(0)] byte** dataPointers, [HarmonyArgument(1)] int loops, [HarmonyArgument(2)] Scene scene)
	{
		if (IsParentChunkHealthy(dataPointers, loops, scene)) return true;
		int* strides = (int*)dataPointers[-1];
		byte* p0 = dataPointers[0];
		byte* p1 = dataPointers[1];
		byte* p2 = dataPointers[2];
		byte* p3 = dataPointers[3];
		byte* p4 = dataPointers[4];
		byte* p5 = dataPointers[5];
		var transforms = new ReadOnlyEntityData<WorldTransform>(scene);
		var velocities = new ReadOnlyEntityData<RigidBodyData>(scene);
		var masses = new ReadOnlyEntityData<RigidBodyMassProperties>(scene);
		for (int i = 0; i < loops; i++)
		{
			ref readonly EntityParentData parentData = ref *(EntityParentData*)p1;
			if (IsValidParent(scene, parentData.ParentEntity))
			{
				CharacterComponent.PositionUpdate(
					in parentData,
					transforms,
					velocities,
					masses,
					new Writable<WorldTransform>((WorldTransform*)p2, (bool*)p4),
					new OptionalWritable<RigidBodyData>((RigidBodyData*)p3, (bool*)p5));
			}
			else
			{
				DEntity child = *(DEntity*)p0;
				QueueStaleParentCleanup(scene, child);
				GameLog.Instance.WarnOnce("character-parent-missing",
					$"keen guards: skipped CharacterComponent.PositionUpdate for entity {child} because parent {parentData.ParentEntity} is no longer alive; detaching stale EntityParentData");
			}
			if (i + 1 < loops)
			{
				p0 += strides[0];
				p1 += strides[1];
				p2 += strides[2];
				p3 += strides[3];
				p4++;
				p5++;
			}
		}
		return false;
	}

	private static unsafe bool GenericParentPositionUpdateInvocationPrefix([HarmonyArgument(0)] byte** dataPointers, [HarmonyArgument(1)] int loops, [HarmonyArgument(2)] Scene scene)
	{
		if (IsParentChunkHealthy(dataPointers, loops, scene)) return true;
		int* strides = (int*)dataPointers[-1];
		byte* p0 = dataPointers[0];
		byte* p1 = dataPointers[1];
		byte* p2 = dataPointers[2];
		var transforms = new ReadOnlyEntityData<WorldTransform>(scene);
		for (int i = 0; i < loops; i++)
		{
			ref readonly EntityParentData parentData = ref *(EntityParentData*)p1;
			if (IsValidParent(scene, parentData.ParentEntity))
			{
				EntityParentDataUpdate.PositionUpdate(in parentData, transforms, ref *(WorldTransform*)p2);
			}
			else
			{
				DEntity child = *(DEntity*)p0;
				QueueStaleParentCleanup(scene, child);
				GameLog.Instance.WarnOnce("entity-parent-missing",
					$"keen guards: skipped EntityParentDataUpdate.PositionUpdate for entity {child} because parent {parentData.ParentEntity} is no longer alive; detaching stale EntityParentData");
			}
			if (i + 1 < loops)
			{
				p0 += strides[0];
				p1 += strides[1];
				p2 += strides[2];
			}
		}
		return false;
	}

	internal static int DrainStaleParents(Scene? scene)
	{
		if (scene == null || System.Threading.Volatile.Read(ref _staleParentEverQueued) == 0) return 0;
		if (!_staleParentCleanup.TryGetValue(scene, out var queue) || queue.IsEmpty) return 0;
		int removed = 0;
		while (queue.TryDequeue(out DEntity child))
		{
			if (!scene.IsEntityAlive(child)) continue;
			var ctx = new DEntityContext(scene, child);
			if (ctx.TryGet<EntityParentData>(out var parentData) && !IsValidParent(scene, parentData.ParentEntity))
			{
				if (ctx.TryRemove<EntityParentData>()) removed++;
			}
		}
		return removed;
	}

	private static void SessionUpdateDrainStaleParentsPostfix(Session __instance)
		=> DrainStaleParents(__instance?.Scene);

	// =========================================================================
	// 2. WeatherEvent / WeatherModifier / CameraWeather & ClosestPlanetFinder guards
	// =========================================================================

	private static bool IsEntityUsableInScene(Entity? entity)
		=> entity != null && !EntityAllocator.IsStub(entity) && entity.Scene != null && entity.Scene.IsEntityAlive(entity.DEntity);

	private static bool IsWeatherPlanetAttachable(Entity? planet)
		=> IsEntityUsableInScene(planet) && planet!.Scene!.UserObject is Session;

	private static bool TryGetValidPlanetEnvironment(WeatherModifierRenderComponent comp, out PlanetEnvironmentRenderComponent? planetEnv)
	{
		planetEnv = null;
		var weatherEvent = comp._event;
		if (weatherEvent == null) return false;
		Entity? planet = weatherEvent.Planet;
		if (!IsEntityUsableInScene(planet)) return false;
		planetEnv = planet!.TryGet<PlanetEnvironmentRenderComponent>();
		return planetEnv != null;
	}

	private static bool WeatherEventOnBundleAddedPrefix(WeatherEventComponent __instance)
	{
		Entity? planet = __instance.Planet;
		if (planet == null || IsWeatherPlanetAttachable(planet)) return true;

		lock (_weatherPendingLock)
		{
			if (!_pendingWeatherEvents.Contains(__instance)) _pendingWeatherEvents.Add(__instance);
		}
		GameLog.Instance.WarnOnce("weather-event-stub-planet",
			$"keen guards: deferred WeatherEventComponent.OnBundleAddedToScene on {__instance.Entity} because its planet entity is not initialized in scene yet");
		return false;
	}

	private static bool WeatherEventBeforeRemovedPrefix(WeatherEventComponent __instance)
	{
		lock (_weatherPendingLock) _pendingWeatherEvents.Remove(__instance);
		WeakEntityReference? planetRef = _getWeatherEventPlanetRef?.Invoke(__instance);
		if (planetRef == null || !planetRef.IsActive) return true;
		Entity? planet = planetRef.Entity;
		if (planet == null || IsWeatherPlanetAttachable(planet)) return true;

		// Avoid WeakEntityReference.Detach() dereferencing planet.Scene.UserObject when planet is uninitialized/detached.
		_setWeakRefIsActive?.Invoke(planetRef, false);
		return false;
	}

	private static bool WeatherModifierOnAddedPrefix(WeatherModifierRenderComponent __instance)
	{
		if (TryGetValidPlanetEnvironment(__instance, out _)) return true;
		__instance._weatherModifierEntity?.Dispose();
		__instance._weatherModifierEntity = null;
		lock (_weatherPendingLock)
		{
			if (!_pendingWeatherModifiers.Contains(__instance)) _pendingWeatherModifiers.Add(__instance);
		}
		GameLog.Instance.WarnOnce("weather-modifier-missing-planet",
			$"keen guards: deferred WeatherModifierRenderComponent.OnAddedToScene on {__instance.Entity} because its planet entity is missing, uninitialized, or lacks PlanetEnvironmentRenderComponent");
		return false;
	}

	private static bool WeatherModifierSpawnEntityPrefix(WeatherModifierRenderComponent __instance)
	{
		if (TryGetValidPlanetEnvironment(__instance, out var planetEnv)
			&& planetEnv!.PlanetEnvironmentEntity.IsValid
			&& __instance._players?.LocalPlayerController?.CameraSystem?.RenderCameraEntity != null)
		{
			return true;
		}
		GameLog.Instance.WarnOnce("weather-modifier-spawn-missing",
			$"keen guards: skipped WeatherModifierRenderComponent.SpawnEntity on {__instance.Entity} because its planet environment or render camera is unavailable");
		return false;
	}

	private static bool WeatherModifierBeforeRemovedPrefix(WeatherModifierRenderComponent __instance)
	{
		lock (_weatherPendingLock) _pendingWeatherModifiers.Remove(__instance);
		if (TryGetValidPlanetEnvironment(__instance, out _)) return true;
		__instance._weatherModifierEntity?.Dispose();
		__instance._weatherModifierEntity = null;
		return false;
	}

	private static void PlanetEnvironmentOnAddedPostfix()
	{
		List<WeatherEventComponent>? readyEvents = null;
		List<WeatherModifierRenderComponent>? readyModifiers = null;
		lock (_weatherPendingLock)
		{
			for (int i = _pendingWeatherEvents.Count - 1; i >= 0; i--)
			{
				WeatherEventComponent ev = _pendingWeatherEvents[i];
				if (!IsEntityUsableInScene(ev.Entity))
				{
					_pendingWeatherEvents.RemoveAt(i);
					continue;
				}
				if (IsWeatherPlanetAttachable(ev.Planet))
				{
					_pendingWeatherEvents.RemoveAt(i);
					(readyEvents ??= new()).Add(ev);
				}
			}
			for (int i = _pendingWeatherModifiers.Count - 1; i >= 0; i--)
			{
				WeatherModifierRenderComponent mod = _pendingWeatherModifiers[i];
				if (!IsEntityUsableInScene(mod.Entity))
				{
					_pendingWeatherModifiers.RemoveAt(i);
					continue;
				}
				if (TryGetValidPlanetEnvironment(mod, out _))
				{
					_pendingWeatherModifiers.RemoveAt(i);
					(readyModifiers ??= new()).Add(mod);
				}
			}
		}

		if (readyEvents != null)
		{
			foreach (WeatherEventComponent ev in readyEvents)
			{
				try { ((IEntityBundleListener)ev).OnBundleAddedToScene(); }
				catch (Exception ex)
				{
					GameLog.Instance.WarnOnce("weather-event-recover-fail",
						$"keen guards: deferred WeatherEventComponent recovery failed ({ex.GetType().Name}: {ex.Message})");
				}
			}
		}

		if (readyModifiers != null)
		{
			foreach (WeatherModifierRenderComponent mod in readyModifiers)
			{
				try { mod.OnAddedToScene(); }
				catch (Exception ex)
				{
					GameLog.Instance.WarnOnce("weather-modifier-recover-fail",
						$"keen guards: deferred WeatherModifierRenderComponent recovery failed ({ex.GetType().Name}: {ex.Message})");
				}
			}
		}
	}

	private static bool IsCameraWeatherHealthy(CameraWeatherEffectsComponent inst)
	{
		IEntityTrigger? trigger = _getCameraWeatherTrigger?.Invoke(inst);
		if (trigger == null) return false;
		if (trigger.Entities.Count == 0) return true;
		Scene? scene = inst.Entity?.Scene;
		if (scene == null || !scene.IsEntityAlive(inst.Entity!.DEntity) || !inst.Data.Has<WorldTransform>())
			return false;
		DEntity first = trigger.Entities.First();
		if (!scene.IsEntityAlive(first)) return false;
		Entity? weatherEntity = Entity.TryGetFromDataEntity(new DEntityContext(scene, first));
		if (weatherEntity == null) return false;
		WeatherEventComponent? weatherEvent = weatherEntity.TryGet<WeatherEventComponent>();
		if (weatherEvent == null) return true;
		Entity? planet = weatherEvent.Planet;
		if (!IsEntityUsableInScene(planet) || !planet!.Data.Has<WorldTransform>())
			return false;
		return weatherEntity.TryGet<WeatherModifierRenderComponent>()?.CameraBasedEffects != null;
	}

	private static void HandleUnhealthyCameraWeather(CameraWeatherEffectsComponent inst)
	{
		if (_getCameraActiveWeather?.Invoke(inst) != null
			|| (inst.Entity?.Scene != null && inst.Entity.Scene.IsEntityAlive(inst.Entity.DEntity) && inst.Data.Has<CameraWeatherEffectsComponent.WeatherEffectData>()))
		{
			_invokeCameraClearActiveWeather?.Invoke(inst);
		}
		GameLog.Instance.WarnOnce("camera-weather-missing-planet",
			$"keen guards: skipped CameraWeatherEffectsComponent.UpdateActiveWeatherEvent on {inst.Entity} because the weather event's planet or definition is unavailable");
	}

	private static bool CameraWeatherUpdatePrefix(CameraWeatherEffectsComponent __instance)
	{
		if (IsCameraWeatherHealthy(__instance)) return true;
		HandleUnhealthyCameraWeather(__instance);
		return false;
	}

	private static unsafe bool CameraWeatherUpdateInvocationPrefix(
		[HarmonyArgument(0)] byte** dataPointers,
		[HarmonyArgument(1)] int loops)
	{
		if (loops <= 0 || dataPointers == null) return true;
		int* strides = (int*)dataPointers[-1];
		byte* scanPtr = dataPointers[1];
		int stride = strides[1];
		bool allHealthy = true;
		for (int i = 0; i < loops; i++)
		{
			var bind = (InstanceBind<CameraWeatherEffectsComponent>*)scanPtr;
			if (!bind->IsEmpty && bind->Instance is { } inst && !IsCameraWeatherHealthy(inst))
			{
				allHealthy = false;
				break;
			}
			if (i + 1 < loops) scanPtr += stride;
		}
		if (allHealthy) return true;

		byte* elemPtr = dataPointers[1];
		for (int i = 0; i < loops; i++)
		{
			var bind = (InstanceBind<CameraWeatherEffectsComponent>*)elemPtr;
			if (!bind->IsEmpty && bind->Instance is { } inst)
			{
				if (IsCameraWeatherHealthy(inst)) _invokeCameraUpdateActiveWeather?.Invoke(inst);
				else HandleUnhealthyCameraWeather(inst);
			}
			if (i + 1 < loops) elemPtr += stride;
		}
		return false;
	}

	private static bool ClosestPlanetBeforeRemovedPrefix(ClosestPlanetFinderComponent __instance)
	{
		if (_getPlanetsTrigger?.Invoke(__instance) != null) return true;
		GameLog.Instance.WarnOnce("closest-planet-null-trigger-remove",
			$"keen guards: skipped ClosestPlanetFinderComponent.OnBeforeRemovedFromScene on {__instance.Entity} because _planetsTrigger was never initialized");
		return false;
	}

	private static bool IsClosestPlanetHealthy(ClosestPlanetFinderComponent inst)
	{
		IEntityTrigger? trigger = _getPlanetsTrigger?.Invoke(inst);
		if (trigger == null) return false;
		if (trigger.Entities.Count == 0) return true;
		Scene? scene = inst.Entity?.Scene;
		if (scene == null || !scene.IsEntityAlive(inst.Entity!.DEntity) || !inst.Data.Has<WorldTransform>())
			return false;
		foreach (DEntity planet in trigger.Entities)
		{
			if (!scene.IsEntityAlive(planet)) return false;
			var ctx = new DEntityContext(scene, planet);
			if (!ctx.Has<WorldTransform>() || Entity.TryGetFromDataEntity(ctx) == null)
				return false;
		}
		return true;
	}

	private static void RunSafeClosestPlanetFind(ClosestPlanetFinderComponent inst)
	{
		IEntityTrigger? trigger = _getPlanetsTrigger?.Invoke(inst);
		if (trigger == null)
		{
			_setClosestPlanet?.Invoke(inst, null);
			GameLog.Instance.WarnOnce("closest-planet-null-trigger",
				$"keen guards: skipped ClosestPlanetFinderComponent.OnFindClosestPlanet on {inst.Entity} because _planetsTrigger is null");
			return;
		}
		Scene? scene = inst.Entity?.Scene;
		if (trigger.Entities.Count == 0 || scene == null || !scene.IsEntityAlive(inst.Entity!.DEntity) || !inst.Data.Has<WorldTransform>())
		{
			_setClosestPlanet?.Invoke(inst, null);
			return;
		}
		double bestDistSq = double.MaxValue;
		Entity? bestPlanet = null;
		Vector3D myPos = inst.Data.GetWorldTransform().Position;
		foreach (DEntity current in trigger.Entities)
		{
			if (!scene.IsEntityAlive(current)) continue;
			var ctx = new DEntityContext(scene, current);
			if (!ctx.Has<WorldTransform>()) continue;
			Entity? planetEntity = Entity.TryGetFromDataEntity(ctx);
			if (planetEntity == null) continue;
			double distSq = Vector3D.DistanceSquared(myPos, ctx.GetWorldTransform().Position);
			if (distSq < bestDistSq)
			{
				bestDistSq = distSq;
				bestPlanet = planetEntity;
			}
		}
		if (bestPlanet == null)
		{
			_setClosestPlanet?.Invoke(inst, null);
			return;
		}
		WeakEntityReference? existing = _getClosestPlanet?.Invoke(inst);
		if (existing == null || existing.Entity != bestPlanet)
		{
			_setClosestPlanet?.Invoke(inst, new WeakEntityReference(bestPlanet));
		}
	}

	private static bool ClosestPlanetFindPrefix(ClosestPlanetFinderComponent __instance)
	{
		if (IsClosestPlanetHealthy(__instance)) return true;
		RunSafeClosestPlanetFind(__instance);
		return false;
	}

	private static unsafe bool ClosestPlanetFindInvocationPrefix(
		[HarmonyArgument(0)] byte** dataPointers,
		[HarmonyArgument(1)] int loops)
	{
		if (loops <= 0 || dataPointers == null) return true;
		int* strides = (int*)dataPointers[-1];
		byte* scanPtr = dataPointers[1];
		int stride = strides[1];
		bool allHealthy = true;
		for (int i = 0; i < loops; i++)
		{
			var bind = (InstanceBind<ClosestPlanetFinderComponent>*)scanPtr;
			if (!bind->IsEmpty && bind->Instance is { } inst && !IsClosestPlanetHealthy(inst))
			{
				allHealthy = false;
				break;
			}
			if (i + 1 < loops) scanPtr += stride;
		}
		if (allHealthy) return true;

		byte* elemPtr = dataPointers[1];
		for (int i = 0; i < loops; i++)
		{
			var bind = (InstanceBind<ClosestPlanetFinderComponent>*)elemPtr;
			if (!bind->IsEmpty && bind->Instance is { } inst)
			{
				if (IsClosestPlanetHealthy(inst)) _invokeOnFindClosestPlanet?.Invoke(inst);
				else RunSafeClosestPlanetFind(inst);
			}
			if (i + 1 < loops) elemPtr += stride;
		}
		return false;
	}

	// =========================================================================
	// 3. Render12 LocalShadowsStreamingRoot / LocalEnvironmentRoot lifetime guard
	// =========================================================================

	private static bool IsValidRenderRootEntity(object sceneManager, RenderId renderId)
	{
		Entity? entity = null;
		bool found = _tryGetRenderEntity != null && _tryGetRenderEntity(sceneManager, renderId, out entity);
		if (!found && _getStagedRenderEntities?.Invoke(sceneManager) is { } staged)
		{
			DEntity dEntity = Keen.VRage.Library.Reflection.TypeExtensions.Bitcast<RenderId, DEntity>(in renderId);
			found = staged.TryGetValue(dEntity, out entity);
		}
		return found
			&& entity != null
			&& !EntityAllocator.IsStub(entity)
			&& entity.Scene != null
			&& entity.Scene.IsEntityAlive(entity.DEntity)
			&& _tryGetRootEntityComponent?.Invoke(entity) != null;
	}

	private static void RootEntityRemovedPostfix(Component __instance)
	{
		if (__instance?.Entity == null) return;
		object? settings = _getRenderSettings?.Invoke();
		if (settings == null) return;
		DEntity dEntity = __instance.Entity.DEntity;
		RenderId removedId = Keen.VRage.Library.Reflection.TypeExtensions.Bitcast<DEntity, RenderId>(in dEntity);
		if (_getShadowStreamingRoot?.Invoke(settings) is { } shadowRoot && shadowRoot.Id.Equals(removedId))
		{
			_setShadowStreamingRoot?.Invoke(settings, null, default(Vector3));
		}
		if (_getLocalEnvironmentRoot?.Invoke(settings) is { } envRoot && envRoot.Id.Equals(removedId))
		{
			_setLocalEnvironmentRoot?.Invoke(settings, null, null);
		}
	}

	/// <summary>
	/// Render-thread sanitizer called once per frame before SceneManager._scene.Tick(doSync: false) and before
	/// Cascade.ComputeCascadeView. Clears stale LocalShadowsStreamingRoot and LocalEnvironmentRoot on the single render
	/// thread so DCS worker threads never dereference a recycled slot or mutate SettingsManager._renderView concurrently.
	/// </summary>
	internal static bool SanitizeRenderViewRoots()
	{
		object? settings = _getRenderSettings?.Invoke();
		object? sceneManager = _getRenderScene?.Invoke();
		if (settings == null || sceneManager == null) return false;
		bool cleared = false;

		if (_getShadowStreamingRoot?.Invoke(settings) is { } shadowRoot
			&& !IsValidRenderRootEntity(sceneManager, shadowRoot.Id))
		{
			_setShadowStreamingRoot?.Invoke(settings, null, default(Vector3));
			GameLog.Instance.WarnOnce("render-stale-shadow-root",
				$"keen guards: cleared stale RenderView.LocalShadowsStreamingRoot ({shadowRoot.Id}) because that render entity is gone or no longer a RootEntityComponent");
			cleared = true;
		}

		if (_getLocalEnvironmentRoot?.Invoke(settings) is { } envRoot
			&& !IsValidRenderRootEntity(sceneManager, envRoot.Id))
		{
			_setLocalEnvironmentRoot?.Invoke(settings, null, null);
			GameLog.Instance.WarnOnce("render-stale-env-root",
				$"keen guards: cleared stale RenderView.LocalEnvironmentRoot ({envRoot.Id}) because that render entity is gone or no longer a RootEntityComponent");
			cleared = true;
		}

		return cleared;
	}

	private static void SceneManagerTickPrefix() => SanitizeRenderViewRoots();

	private static void CascadeComputeViewPrefix() => SanitizeRenderViewRoots();

	// Read-only defense-in-depth if BeginWarp is ever invoked outside SceneManager.Tick():
	// never mutates SettingsManager._renderView from a DCS worker thread; returning false yields default(ShadowPriorityUpdateData) (ShadowStreamingPosition == null).
	private static bool ShadowPriorityBeginWarpPrefix()
	{
		object? settings = _getRenderSettings?.Invoke();
		object? sceneManager = _getRenderScene?.Invoke();
		if (settings == null || sceneManager == null) return true;
		if (_getShadowStreamingRoot?.Invoke(settings) is not { } shadowRoot) return true;
		if (IsValidRenderRootEntity(sceneManager, shadowRoot.Id)) return true;
		GameLog.Instance.WarnOnce("render-stale-shadow-root",
			$"keen guards: skipped ShadowPriorityUpdateContext.BeginWarp for stale RenderView.LocalShadowsStreamingRoot ({shadowRoot.Id})");
		return false;
	}

	// =========================================================================
	// Reflection / compiled delegate helpers
	// =========================================================================

	private static Type RequireType(string fullName)
		=> AccessTools.TypeByName(fullName) ?? throw new MissingMemberException(fullName);

	private static MethodInfo RequireMethod(Type type, string name, Type[]? parameters = null)
		=> (parameters == null ? AccessTools.Method(type, name) : AccessTools.Method(type, name, parameters))
			?? throw new MissingMemberException(type.FullName, name);

	private static FieldInfo RequireField(Type type, string name)
		=> AccessTools.Field(type, name) ?? throw new MissingMemberException(type.FullName, name);

	private static Func<TTarget, TField> CompileFieldGetter<TTarget, TField>(string fieldName)
	{
		FieldInfo field = RequireField(typeof(TTarget), fieldName);
		ParameterExpression target = Expression.Parameter(typeof(TTarget), "target");
		Expression access = Expression.Field(target, field);
		if (access.Type != typeof(TField)) access = Expression.Convert(access, typeof(TField));
		return Expression.Lambda<Func<TTarget, TField>>(access, target).Compile();
	}

	private static Func<object, TField> CompileObjectFieldGetter<TField>(Type targetType, string fieldName)
	{
		FieldInfo field = RequireField(targetType, fieldName);
		ParameterExpression target = Expression.Parameter(typeof(object), "target");
		Expression access = Expression.Field(Expression.Convert(target, targetType), field);
		if (access.Type != typeof(TField)) access = Expression.Convert(access, typeof(TField));
		return Expression.Lambda<Func<object, TField>>(access, target).Compile();
	}

	private static Action<TTarget, TField> CompileFieldSetter<TTarget, TField>(string fieldName)
	{
		FieldInfo field = RequireField(typeof(TTarget), fieldName);
		ParameterExpression target = Expression.Parameter(typeof(TTarget), "target");
		ParameterExpression value = Expression.Parameter(typeof(TField), "value");
		Expression converted = value.Type == field.FieldType ? (Expression)value : Expression.Convert(value, field.FieldType);
		return Expression.Lambda<Action<TTarget, TField>>(Expression.Assign(Expression.Field(target, field), converted), target, value).Compile();
	}

	private static Action<TTarget> CompileInstanceAction<TTarget>(MethodInfo method)
	{
		ParameterExpression target = Expression.Parameter(typeof(TTarget), "target");
		return Expression.Lambda<Action<TTarget>>(Expression.Call(target, method), target).Compile();
	}

	private static Func<object?> CompileStaticFieldGetter(Type ownerType, string fieldName)
	{
		FieldInfo field = RequireField(ownerType, fieldName);
		return Expression.Lambda<Func<object?>>(Expression.Convert(Expression.Field(null, field), typeof(object))).Compile();
	}

	// Read SettingsManager._renderView.<propName> directly by address without copying the ~1.5 KB RenderView struct.
	private static Func<object, RootEntity?> CompileRenderViewRootGetter(Type settingsManagerType, Type renderViewType, string propName)
	{
		FieldInfo renderViewField = RequireField(settingsManagerType, "_renderView");
		PropertyInfo rootProp = AccessTools.Property(renderViewType, propName)
			?? throw new MissingMemberException(renderViewType.FullName, propName);
		ParameterExpression settings = Expression.Parameter(typeof(object), "settings");
		Expression rvField = Expression.Field(Expression.Convert(settings, settingsManagerType), renderViewField);
		Expression root = Expression.Property(rvField, rootProp);
		return Expression.Lambda<Func<object, RootEntity?>>(root, settings).Compile();
	}

	private static Action<object, TArg1, TArg2> CompileSettingsAction<TArg1, TArg2>(Type settingsManagerType, string methodName)
	{
		MethodInfo method = RequireMethod(settingsManagerType, methodName, new[] { typeof(TArg1), typeof(TArg2) });
		ParameterExpression settings = Expression.Parameter(typeof(object), "settings");
		ParameterExpression a1 = Expression.Parameter(typeof(TArg1), "a1");
		ParameterExpression a2 = Expression.Parameter(typeof(TArg2), "a2");
		Expression call = Expression.Call(Expression.Convert(settings, settingsManagerType), method, a1, a2);
		return Expression.Lambda<Action<object, TArg1, TArg2>>(call, settings, a1, a2).Compile();
	}

	private static TryGetRenderEntityDelegate CompileTryGetRenderEntity(Type sceneManagerType)
	{
		MethodInfo method = RequireMethod(sceneManagerType, "TryGetEntity", new[] { typeof(RenderId), typeof(Entity).MakeByRefType() });
		ParameterExpression mgr = Expression.Parameter(typeof(object), "mgr");
		ParameterExpression id = Expression.Parameter(typeof(RenderId), "id");
		ParameterExpression ent = Expression.Parameter(typeof(Entity).MakeByRefType(), "entity");
		Expression call = Expression.Call(Expression.Convert(mgr, sceneManagerType), method, id, ent);
		return Expression.Lambda<TryGetRenderEntityDelegate>(call, mgr, id, ent).Compile();
	}

	private static Func<Entity, object?> CompileTryGetComponent(Type componentType)
	{
		MethodInfo tryGetDef = typeof(Entity).GetMethods(BindingFlags.Public | BindingFlags.Instance)
			.Single(m => m.Name == nameof(Entity.TryGet) && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
		MethodInfo closed = tryGetDef.MakeGenericMethod(componentType);
		ParameterExpression entity = Expression.Parameter(typeof(Entity), "entity");
		Expression call = Expression.Call(entity, closed, Expression.Default(typeof(StringId)));
		return Expression.Lambda<Func<Entity, object?>>(Expression.Convert(call, typeof(object)), entity).Compile();
	}
}
