using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Keen.Game2;
using Keen.Game2.Bootstrap;
using Keen.Game2.Bootstrap.Game.DedicatedServer;
using Keen.Game2.Game.EngineComponents;
using Keen.Game2.Game.Helpers;
using Keen.Game2.Game.GameComponents;
using Keen.Game2.Game.Networking;
using Keen.Game2.Game.RuntimeSystems.GameSessions;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation.GameSystems.Missions;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.Game2.Simulation.RuntimeSystems.CoreConfigurations;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.Game2.Simulation.RuntimeSystems.GameData;
using Keen.Game2.Simulation.RuntimeSystems.Saves;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.Core.Extensions;
using Keen.VRage.Core.Game.Extensions;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Platform.CrashReporting;
using Keen.VRage.Core.Project;
using Keen.VRage.Core.StreamingResources;
using Keen.VRage.Core.Worlds;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Internal;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.Replications;
using Keen.VRage.Multiplayer.Transport;
using Y51_SE2Online.Core;
using Task = Keen.VRage.Library.Threading.Task;
using GameApp = global::Keen.Game2.Game2;

namespace Y51_SE2Online.Dedicated;

/// <summary>Composes SE2's engine for a dedicated server without renderer, window, UI, input or audio device, so it runs on GPU-less hosts.</summary>
internal static class HeadlessEngine
{
    private static bool _loggedAppMetadata;
    private const long HeadlessStatsIntervalMs = 1000;
    private static long _nextStatsMs;

    public static void Install(Harmony harmony)
    {
        if (!DedicatedRuntime.Headless) return;
        ServerPerf.Install(harmony, MpPlugin.LaunchArgs);
        AccessTools.Property(typeof(CrashHandler), "ShowMessageBox").SetValue(Singleton<CrashHandler>.Instance, false);
        harmony.Patch(AccessTools.Method(typeof(CrashHandler), "HandlePrimaryException"),
            prefix: new HarmonyMethod(typeof(HeadlessEngine), nameof(FatalPrefix)));
        harmony.Patch(AccessTools.Method(typeof(DiagnosticReporter), "ReportIfNeeded"),
            prefix: new HarmonyMethod(typeof(HeadlessEngine), nameof(DiagnosticPrefix)));
        if (AccessTools.Method(typeof(Keen.VRage.Core.VRageStats), "UpdateStats") is { } updateStats)
            harmony.Patch(updateStats, prefix: new HarmonyMethod(typeof(HeadlessEngine), nameof(UpdateStatsPrefix)));
        harmony.Patch(AccessTools.Method(typeof(RuntimeComponentInfo), nameof(RuntimeComponentInfo.For), new[] { typeof(Type) }),
            postfix: new HarmonyMethod(typeof(HeadlessEngine), nameof(ComponentInfoPostfix)));
        harmony.Patch(AccessTools.Method(typeof(GameApp), "CreateEngine"),
            prefix: new HarmonyMethod(typeof(HeadlessEngine), nameof(CreateEnginePrefix)));
        harmony.Patch(AccessTools.GetDeclaredMethods(typeof(DedicatedServerGameBuilderProviderComponent)).First(m => m.Name.EndsWith("GetGameBuilderAsync")),
            prefix: new HarmonyMethod(typeof(HeadlessEngine), nameof(GameBuilderPrefix)));
        harmony.Patch(AccessTools.Method(typeof(DedicatedServerGameAppAdapterComponent), "ShowDedicatedServerGameWindow"),
            prefix: new HarmonyMethod(typeof(HeadlessEngine), nameof(DiagnosticPrefix)));
        harmony.Patch(AccessTools.Method(typeof(Keen.VRage.Core.Worlds.DefaultWorldsComponent), "Init"),
            prefix: new HarmonyMethod(typeof(HeadlessEngine), nameof(RegisterSaveContainers)));
    }

    // SE2 4.2 registers its save containers in Game2EngineComponent, which needs a window, so the headless engine leaves it
    // out; the worlds component then fails to mount any save. Same registrations, without the window.
    private static bool _saveContainersRegistered;
    private static void RegisterSaveContainers()
    {
        if (!DedicatedRuntime.Headless || _saveContainersRegistered) return;
        _saveContainersRegistered = true;
        var appData = Keen.VRage.Library.Filesystem.FileSystem.AppData;
        appData.RegisterContainerType<Keen.VRage.Core.Worlds.WorldSessionSaveGameMetaData>("SaveGames", singleton: false, new Keen.VRage.Library.Filesystem.StorageManagers.MaxCountBackupPolicy(5));
        appData.RegisterContainerType<Keen.Game2.Bootstrap.Game.CloudWorld.Host.CloudSaveGameMetaData>("CloudWorldSaveGames", singleton: false, new Keen.VRage.Library.Filesystem.StorageManagers.MaxCountBackupPolicy(5));
    }

    // Headless servers have no F11 stats overlay; polling OS CPU/GC/JIT counters at 60 Hz costs ~1 ms/tick under Wine.
    private static bool UpdateStatsPrefix()
    {
        if (!DedicatedRuntime.Headless) return true;
        long now = MpClock.NowMs();
        if (now < _nextStatsMs) return false;
        _nextStatsMs = now + HeadlessStatsIntervalMs;
        return true;
    }

    private static void FatalPrefix(Exception ex, ref bool userReport)
    {
        if (!DedicatedRuntime.Headless) return;
        userReport = false;
        DedicatedRuntime.ReportNativeFailure(ex);
    }

    private static bool DiagnosticPrefix() => !DedicatedRuntime.Headless;

    private static void ComponentInfoPostfix(Type __0, RuntimeComponentInfo __result)
    {
        if (!DedicatedRuntime.Headless || __result == null) return;
        if (__0.FullName == "Keen.Game2.GameAppComponent")
        {
            if (!_loggedAppMetadata)
            {
                _loggedAppMetadata = true;
                GameLog.Instance.Info("dedicated: GameApp metadata dependencies: " + string.Join(", ", __result.BuildDependencies.Select(d => d.Field.Name + "=" + d.Tag)));
            }
            if (__result.BuildDependencies.Any(d => IsPresentationDependency(d.Field)))
                __result.BuildDependencies = __result.BuildDependencies
                    .Where(d => !IsPresentationDependency(d.Field)).ToArray();
            if (__result.Services.Any(s => s.Field.Name == "_contentIntegrityReporter" || IsPresentationDependency(s.Field)))
                __result.Services = __result.Services.Where(s => s.Field.Name != "_contentIntegrityReporter" && !IsPresentationDependency(s.Field)).ToArray();
        }
        else if (__0.FullName == "Keen.VRage.Platform.Windows.EngineComponents.WinSystemEngineComponent"
            && __result.BuildDependencies.Any(d => d.Field.Name == "_platformWindows"))
            __result.BuildDependencies = __result.BuildDependencies.Where(d => d.Field.Name != "_platformWindows").ToArray();
        if (typeof(WorldTickComponent).IsAssignableFrom(__0))
            __result.Services = __result.Services.Where(s => s.Field.FieldType.FullName != "Keen.VRage.Render.EngineComponents.RenderEngineComponent").ToArray();
        if (__0 == typeof(Keen.Game2.Bootstrap.Game.DedicatedServer.DedicatedServerGameAppAdapterComponent))
            __result.Services = __result.Services.Where(s => !IsPresentationDependency(s.Field)).ToArray();
    }

    private static bool IsPresentationDependency(FieldInfo field) => field.Name == "_windows" || field.Name == "_ui" || field.Name == "_sharedUI" || field.Name == "_gameRender"
        || field.FieldType.FullName == "Keen.VRage.Core.Platform.IPlatformWindows"
        || field.FieldType.FullName == "Keen.VRage.UI.EngineComponents.UIEngineComponent"
        || field.FieldType.FullName == "Keen.Game2.GameRenderComponent";

    private static bool CreateEnginePrefix(GameApp __instance, string[] args)
    {
        if (!DedicatedRuntime.Headless) return true;
       
        __instance.ApplicationLoop.TargetFrequency = 60;
        __instance.ApplicationLoop.WaitForInterval = true;
        var engine = new EngineBuilder(__instance, args);
        ServerPerf.Configure(__instance.ApplicationLoop, engine);
        var scene = new GameCoreScene(new GameCoreSerializer(engine));
        __instance.CoreScene = scene;
        engine.EntitySerializer = scene.Serializer;
        engine.SceneBuilder.UserObject = scene;
        KeenDedicated.AddServerNetworkingJobs(engine.SceneBuilder);
        engine.AddService(VersionExt.FromAssembly(typeof(GameApp).Assembly));
        var projects = ((IEnumerable<VRageProject>)AccessTools.Method(typeof(GameApp), "GetProjects")
            .Invoke(null, new object[] { args })).ToList();
        __instance._plugins?.InvokeOnBeforeProjectsLoaded(projects);
        var locator = new LocalProjectLocator
        {
            GlobalSearchPaths = (string[])AccessTools.Method(typeof(GameApp), "TryGetGlobalProjectDirs")
                .Invoke(null, new object[] { args })
        };
        projects.ForEach(locator.CacheProjectPaths);
        LocalMods.Mount(locator);
        engine.AddLibrary(new LibraryEngineComponent.ObjectBuilder
        {
            ContentSetup = GameContent.MountDefaultContent(),
            ValidateContentIntegrity = true,
            CrashReportingSetup = new CrashReportingSetup
            {
                GameID = "SpaceEngineers2", Options = CrashReportingOptions.Disabled,
                GameVersion = typeof(GameApp).Assembly.GetName().Version?.ToString()
            }
        });
        engine.AddWatchdog();
        engine.AddOptionsStorage();
        engine.AddProjectManager(new ProjectManagerEngineComponent.ObjectBuilder
        {
            ProjectLocators = new Dictionary<string, IProjectLocator> { { "", locator } }
        });
        engine.AddDefinitionSetManager();
        engine.AddEngineDataLoader(new EngineDataLoaderComponent.ObjectBuilder { Projects = projects });
        engine.Add<StreamingResourceManagerEngineComponent>(new StreamingResourceManagerEngineComponentObjectBuilder
        {
            MemoryPoolBudgets = new MemoryPoolSize(1_000_000_000L, 0L)
        });
        Extend(engine, "VRage.Animation.Client", "Keen.VRage.Animation.Client.Resources.Extensions.EngineBuilderExtensions", "AddAnimationsStreaming");
        Add(engine, "VRage.Game", "Keen.VRage.Game.ProceduralGeneration.ProceduralGeneratorEngineComponent");
        Add(engine, "Game2.Simulation", "Keen.Game2.Simulation.GameSystems.ProceduralGeneration.ProceduralGeneratorGameEngineComponent");
        Add(engine, "VRage.Game", "Keen.VRage.Game.Multiplayer.MotionParentEngineComponent");
        Add(engine, "VRage.Game", "Keen.VRage.Game.Multiplayer.Prediction.TickStreamEngineComponent");
        Add(engine, "Game2.Simulation", "Keen.Game2.Simulation.Replication.ControlCommandsEngineComponent");
        Add(engine, "Game2.Simulation", "Keen.Game2.Simulation.GameSystems.Water.WaterSessionServerConfiguratorComponent");
        engine.AddLocalization();
        engine.AddDebugDrawServer(new DebugDrawServerEngineComponent.ObjectBuilder
        {
            RenderMeshBuilderFactoryFunc = () => new HeadlessMeshFactory()
        });
        engine.Add<Keen.VRage.Audio.EngineComponents.MinimalAudioEngineComponent>();
        engine.AddUgcArbiterService();
        AddSteam(engine, __instance);
        engine.AddOfflineGameServiceFallbacks();
        Extend(engine, "VRage.Voxels", "Keen.VRage.Voxels.Extensions.EngineBuilderExtensions", "AddVoxelsServer", (object)args);
        Extend(engine, "VRage.Voxels", "Keen.VRage.Voxels.Extensions.EngineBuilderExtensions", "AddStreamedStorages");
        Extend(engine, "VRage.Voxels", "Keen.VRage.Voxels.Extensions.EngineBuilderExtensions", "AddPlanetTextureStreaming");
        Add(engine, "Game2.Simulation", "Keen.Game2.Simulation.GameSystems.Physicss.DefaultPhysicsSettingsComponent");
        Extend(engine, "VRage.Physics", "Keen.VRage.Physics.Extensions.EngineBuilderExtensions", "AddPhysicsServer", (object)null);
        Extend(engine, "VRage.AI", "Keen.VRage.AI.Extensions.EngineBuilderExtensions", "AddAI");
        if (OperatingSystem.IsLinux())
        {
            // LinuxCompat (loaded by the Linux runner) replaces the Win32 platform; WinPlatform only holds Windows profile optimization.
            Add(engine, "LinuxCompat", "ClientPlugin.Platform.LinuxSystemEngineComponent");
            Add(engine, "LinuxCompat", "ClientPlugin.Platform.LinuxMemoryEngineComponent");
        }
        else
        {
            Add(engine, "VRage.Platform.Windows", "Keen.VRage.Platform.Windows.EngineComponents.WinPlatformEngineComponent");
            Add(engine, "VRage.Platform.Windows", "Keen.VRage.Platform.Windows.EngineComponents.WinSystemEngineComponent");
            Add(engine, "VRage.Platform.Windows", "Keen.VRage.Platform.Windows.EngineComponents.WinMemoryEngineComponent");
        }
        engine.Add<WallTimeProviderComponent>(__instance.ApplicationLoop);
        string maxPlayers = args.FirstOrDefault(a => a.StartsWith("-maxPlayers:", StringComparison.Ordinal));
        if (maxPlayers != null && int.TryParse(maxPlayers.Substring("-maxPlayers:".Length), out int max) && max >= 1)
            engine.Configure<GameCoreConfigurationObjectBuilder>().MaxPlayers = max;
        engine.AddGameBootstrapping();
        if (args.Contains("-loadScripts")) AccessTools.Method(typeof(GameApp), "AddScripting").Invoke(null, new object[] { engine });
        __instance._plugins?.InvokeOnBeforeEngineInstantiated(engine);
        var graphical = engine.EntityBuilder.Components.Where(c => IsGraphical(c.Type)).Select(c => c.Type.FullName).ToArray();
        if (graphical.Length > 0)
            throw new InvalidOperationException("A plugin added graphics or client components to the headless server engine: " + string.Join(", ", graphical));
        foreach (var component in engine.EntityBuilder.Components)
            ComponentInfoPostfix(component.Type, RuntimeComponentInfo.For(component.Type));
        engine.EntityBuilder.CompileObjectBuilder();
        engine.EntityBuilder.OnEntityAllocatedCallback += entity => PostEngineInit(scene);
        if (__instance._plugins != null) engine.EntityBuilder.OnEntityAllocatedCallback += __instance._plugins.PostEngineInit;
        engine.Dispose();
        GameLog.Instance.Info("dedicated: headless server engine composed without renderer, window, UI, input, audio device, or game client; 60 Hz loop");
        return false;
    }

    private static void PostEngineInit(GameCoreScene scene)
    {
        scene.Dynamic().Create("Dedicated Core Game Systems",
            typeof(LoadStatsLoggerComponent),
            typeof(TickManagementComponent),
            new EntityBuilder.ComponentBuildInfo
            {
                Type = Resolve("VRage.Game", "Keen.VRage.Game.ReplayTool.RecorderProviderComponent"),
                ObjectBuilder = Activator.CreateInstance(Resolve("VRage.Game", "Keen.VRage.Game.ReplayTool.RecorderProviderComponentObjectBuilder"))
            },
            typeof(HeadlessParallelInitComponent));
        scene.Dynamic().Create("Dedicated Core Game Data",
            typeof(SceneWideServiceProviderComponent),
            Resolve("Game2.Simulation", "Keen.Game2.Simulation.RuntimeSystems.Serialization.GameWorldsComponent"),
            typeof(GameDataLoaderComponent));
        scene.Single<GameDataLoaderComponent>().AdditionalWorldServiceComponents.Add(
            (ComponentType: typeof(Keen.VRage.Game.Armor.Components.ArmorMesherComponent), ObjectBuilder: new Keen.VRage.Game.Armor.Components.ArmorMesherObjectBuilder()));
        scene.Dynamic().Create("Dedicated Game App", new EntityBuilder.ComponentBuildInfo { Type = typeof(GameAppComponent), ObjectBuilder = new GameAppComponentObjectBuilder() });
        Singleton<TextManager>.Instance.InitializeBaseCulture();
    }

    // SE2 4.2 loads a dedicated world through its own bootstrap (GameAppComponent.LoadDedicatedServerAsync ->
    // DedicatedServerGameLoaderComponent). Its game builder adds AutoPauseWorldComponent, which needs the UI and the
    // renderer, so the headless server builds the same world without it; SE2 Online's netcode replaces Keen's (KeenOff).
    private static bool GameBuilderPrefix(DedicatedServerGameBuilderProviderComponent __instance, ref Keen.VRage.Library.Threading.Task<EntityBuilder> __result)
    {
        if (!DedicatedRuntime.Headless) return true;
        EntityBuilder builder = __instance.Scene.Dynamic(autoDispose: false);
        builder.WithComponent<Keen.Game2.OutOfProcess.DedicatedServerWorldTickMockComponent>();
        builder.WithComponent<ReplicationServerCoreComponent>();
        KeenDedicated.AddServerNetworking(ref builder);
        var world = GameWorldBuilder.CreateBaseGame(ref builder, isServer: true);
        GameWorldBuilder.BuildGameServer(ref builder);
        world.ResolvedWorldName = __instance._worldNameProvider.WorldName;
        var save = __instance._worldToLoad;
        GameWorldBuilder.AddSaveGameStorage(ref builder, new SaveGameContainerWorldSessionStorageComponent.ObjectBuilder
        {
            Container = save?.ContainerId,
            Backup = save?.BackupId,
            DetachAfterLoad = save?.DetachFromContainerAfterLoad ?? false
        });
        __result = Task.FromResult(builder);
        return false;
    }

    private static void AddSteam(EngineBuilder engine, GameApp app)
    {
        var type = Resolve("VRage.Steam", "Keen.VRage.Steam.Data.SteamServicesObjectBuilder");
        var ob = Activator.CreateInstance(type);
        void Set(string name, object value) => type.GetProperty(name).SetValue(ob, value);
        Set("IsDedicatedServer", true);
        Set("ApplicationName", "Space Engineers 2");
        Set("ApplicationId", Y51_SE2Online.Sync.WorldMods.SteamAppId);
        Set("ApplicationVersion", typeof(GameApp).Assembly.GetName().Version);
        Set("ApplicationGuid", new Guid("D02B4B3F-6D9F-4F70-8F0D-7F9F4C5C6B6A"));
        Set("DlcSteamIdToGuidMap", new Dictionary<Guid, uint>());
        var achievements = type.GetProperty("Achievements").PropertyType;
        Set("Achievements", achievements.GetField("Empty").GetValue(null));
        Set("PlatformHttp", app.PlatformCore.Http);
        Extend(engine, "VRage.Steam", "Keen.VRage.Steam.Extensions.EngineBuilderExtensions", "AddSteamServices", ob);
    }

    internal static bool IsGraphical(Type type)
    {
        string name = type.FullName ?? string.Empty;
        if (type == typeof(Keen.VRage.Audio.EngineComponents.MinimalAudioEngineComponent)
            || name == "Keen.VRage.Animation.Client.Resources.AnimationStreamingManagerComponent") return false;
        return name.StartsWith("Keen.VRage.Render", StringComparison.Ordinal)
            || name.StartsWith("Keen.VRage.UI", StringComparison.Ordinal)
            || name.StartsWith("Keen.VRage.Input", StringComparison.Ordinal)
            || name.StartsWith("Keen.VRage.Audio", StringComparison.Ordinal)
            || name.StartsWith("Keen.Game2.Client", StringComparison.Ordinal)
            || name.Contains(".Client.", StringComparison.Ordinal)
            || name.EndsWith("WinWindowsEngineComponent", StringComparison.Ordinal)
            || name.EndsWith("WinInputEngineComponent", StringComparison.Ordinal)
            || name.EndsWith("WinRenderEngineComponent", StringComparison.Ordinal)
            || name.EndsWith("GameRenderComponent", StringComparison.Ordinal);
    }

    private static Type Resolve(string assembly, string name) => Assembly.Load(assembly).GetType(name, true);

    private static void Add(EngineBuilder engine, string assembly, string name) =>
        engine.Add(new EntityBuilder.ComponentBuildInfo { Type = Resolve(assembly, name) });

    private static void Extend(EngineBuilder engine, string assembly, string type, string method, params object[] values)
    {
        var arguments = new object[values.Length + 1];
        arguments[0] = engine;
        Array.Copy(values, 0, arguments, 1, values.Length);
        var selected = Resolve(assembly, type).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .SingleOrDefault(m => m.Name == method && m.GetParameters().Length == arguments.Length
                && m.GetParameters()[0].ParameterType == typeof(EngineBuilder))
            ?? throw new MissingMethodException(type, method + "(" + arguments.Length + " arguments)");
        selected.Invoke(null, arguments);
    }

    public sealed class HeadlessParallelInitComponent : CoreSceneComponent, ISessionConfigurator
    {
        public void ConfigureSession(SessionBuilder builder)
        {
            var debug = Scene.Single<DebugDrawServerEngineComponent>();
            builder.ExternalServices.Add((Keen.VRage.Core.Render.IDebugDraw)debug);
            builder.ExternalServices.Add(debug.MeshBuilderFactory);
            if (builder.IsServer) builder.SessionComponents.WithComponent<ServerParallelInitComponent>();
        }
    }

    public sealed class ServerParallelInitComponent : Component, ISingleKeyService<IParallelEntityInitSystems>, IParallelEntityInitSystems
    {
        public object OpenAsyncEntitySpawn() => null;
        public Keen.VRage.Library.Threading.Task FinishAsyncEntitySpawn(object context) => default;
        public void ActivateContextForThread(object context) { }
        public void DeactivateContextForThread(object context) { }
    }
}
