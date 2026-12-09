using Keen.Game2;
using Keen.Game2.Bootstrap.Game;
using Keen.VRage.Core.Game.Systems;

namespace Y51_SE2Online;

/// <summary>SE2 4.2 moved the running worlds off GameAppComponent into its game bootstrap; these give the 4.0 views back.</summary>
internal static class AppState
{
	public static WorldTickComponent? Server(this GameAppComponent app) => app.GameBootstrap?.GameServer?.CoreEntity.TryGet<WorldTickComponent>();

	public static WorldTickComponent? Client(this GameAppComponent app) => app.GameBootstrap?.GameClient?.CoreEntity.TryGet<WorldTickComponent>();

	/// <summary>The game's app component from the engine's per-frame update (4.2 has no GameAppComponent.GameUpdate).</summary>
	public static GameAppComponent? AppOf(Keen.VRage.Core.VRageCore core)
		=> MpPlugin.App ?? (core as global::Keen.Game2.Game2)?.CoreScene?.SingleOrDefault<GameAppComponent>();

	public static Session? ServerSession(this GameAppComponent app) => app.Server()?.Session;

	public static Session? ClientSession(this GameAppComponent app) => app.Client()?.Session;

	/// <summary>The save the running world loads from and writes to (WorldSessionComponent.SaveContainerId on 4.0).</summary>
	public static Keen.VRage.Library.Filesystem.StorageManagers.ContainerId? SaveContainerId(this GameAppComponent app)
		=> app.Server()?.Entity.TryGet<Keen.Game2.Game.SessionComponents.WorldSessionComponent>()?.SaveContainerId()
			?? app.GameBootstrap?.CoreEntity.TryGet<GameWorldSaveProviderComponent>()?.ContainerId;

	/// <summary>The save this world writes to; it moves to a new container on its first save as.</summary>
	public static Keen.VRage.Library.Filesystem.StorageManagers.ContainerId? SaveContainerId(this Keen.Game2.Game.SessionComponents.WorldSessionComponent world)
		=> (world._saver as Keen.Game2.Simulation.RuntimeSystems.Saves.SaveGameContainerWorldSessionStorageComponent
			?? world.Entity.TryGet<Keen.Game2.Simulation.RuntimeSystems.Saves.SaveGameContainerWorldSessionStorageComponent>())?.SaveContainerId;

	public static string DisplayName(this Keen.Game2.Game.SessionComponents.WorldSessionComponent world)
		=> world.OwnedSession.SessionComponents.Get<Keen.Game2.Simulation.RuntimeSystems.Saves.GameSaveInfoSessionComponent>().WorldName.ToString();

	public static void SetDisplayName(this Keen.Game2.Game.SessionComponents.WorldSessionComponent world, string name)
		=> world.OwnedSession.SessionComponents.Get<Keen.Game2.Simulation.RuntimeSystems.Saves.GameSaveInfoSessionComponent>().WorldName = Keen.Game2.Simulation.RuntimeSystems.Saves.WorldName.FromPlainText(name);

	/// <summary>The running world's name (WorldSessionComponent.DisplayName on 4.0).</summary>
	public static string? WorldName(this GameAppComponent app)
		=> app.GameBootstrap?.CoreEntity.TryGet<GameWorldNameProviderComponent>()?.WorldName.ToString();

	public static Keen.Game2.Simulation.RuntimeSystems.GameData.GameDataLoaderComponent? GameData(this GameAppComponent app)
		=> ((Keen.Game2.Simulation.RuntimeSystems.CoreScenes.GameCoreScene)app.Entity.Scene.UserObject).SingleOrDefault<Keen.Game2.Simulation.RuntimeSystems.GameData.GameDataLoaderComponent>();

	// shortcut: 4.2 has no transition flag, so "a game bootstrap whose load has not finished" stands in; revisit if menu-to-menu transitions matter.
	public static bool IsTransitioning(this GameAppComponent app)
		=> app.GameBootstrap?.CoreEntity.TryGet<AwaitableGameLoadingComponent>() is { } loading && !loading.LoadTask.IsCompleted;
}
