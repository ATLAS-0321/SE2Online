using System;
using HarmonyLib;
using Keen.Game2.Bootstrap.Game.CloudWorld.Host;
using Y51_SE2Online.Core;
using Y51_SE2Online.Sync;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>
/// Persistent (cloud) worlds: any member may take the lease and host the world, so SE2 Online's host state goes with it.
/// The world is keyed by its backend id on every PC; its admins, bans, whitelist and choices ride in the world's save
/// container (whose non-hidden files are the snapshot) and seed the host's own copy. The game makes every player who
/// connects a member, so a ban also removes the membership: a banned player would otherwise host it while the host is away.
/// </summary>
internal static class CloudWorldAccess
{
	private const string AccessFile = "Y51_SE2Online.access.json";
	private static WeakReference<CloudWorldHostComponent>? _host;
	private static WeakReference<CloudWorldSessionStorageComponent>? _storage;

	public static void Install(Harmony harmony)
	{
		harmony.Patch(AccessTools.Method(typeof(CloudWorldHostComponent), "Init"), postfix: new HarmonyMethod(typeof(CloudWorldAccess), nameof(HostInitPostfix)));
		harmony.Patch(AccessTools.Method(typeof(CloudWorldSessionStorageComponent), nameof(CloudWorldSessionStorageComponent.OpenAsync)), postfix: new HarmonyMethod(typeof(CloudWorldAccess), nameof(StorageOpenPostfix)));
		harmony.Patch(AccessTools.Method(typeof(CloudWorldSessionStorageComponent), nameof(CloudWorldSessionStorageComponent.SaveAsync)), prefix: new HarmonyMethod(typeof(CloudWorldAccess), nameof(SavePrefix)));
		// 4.2.0.1559 autosaves write and upload the main state like a manual save (no longer autosave slots): the file goes with it.
		harmony.Patch(AccessTools.Method(typeof(CloudWorldSessionStorageComponent), nameof(CloudWorldSessionStorageComponent.AutosaveAsync)), prefix: new HarmonyMethod(typeof(CloudWorldAccess), nameof(AutosavePrefix)));
		HostSession.AccountBanned = steamId => SyncEngine.MpMenu.Queue(() => RemoveMember(steamId));
	}

	/// <summary>The backend world id of a persistent world being played, as a per-world file key; null for any other world.</summary>
	public static string? WorldKey(Keen.VRage.Core.Game.Systems.Session? session)
		=> session?.ExternalServices?.TryGet<Keen.Game2.Simulation.RuntimeSystems.GameSessions.CloudWorldSessionInfo>() is { } info ? "cloud-" + info.WorldId : null;

	/// <summary>Hosting starts on a persistent world: the world's copy of SE2 Online's access file replaces this PC's.</summary>
	public static void SeedAccess(string localPath)
	{
		try
		{
			if (_storage == null || !_storage.TryGetTarget(out var storage) || storage._container is not { } container) return;
			var handle = container.GetFileHandle(AccessFile);
			if (!handle.Exists()) return;
			using (var source = handle.OpenRead())
			using (var target = System.IO.File.Create(localPath))
				source.CopyTo(target);
			GameLog.Instance.Info("persistent world: admins, bans and whitelist from the world's own copy");
		}
		catch (Exception ex) { GameLog.Instance.Warn("persistent world: could not read the world's access file: " + ex.Message); }
	}

	private static void HostInitPostfix(CloudWorldHostComponent __instance) => _host = new WeakReference<CloudWorldHostComponent>(__instance);

	private static void StorageOpenPostfix(CloudWorldSessionStorageComponent __instance) => _storage = new WeakReference<CloudWorldSessionStorageComponent>(__instance);

	// shortcut: written before the game's world writer runs; if a game build clears the container first, move this after WriteAsync.
	private static void SavePrefix(CloudWorldSessionStorageComponent __instance, string? requestedName)
	{
		if (requestedName == null) StoreAccess(__instance);
	}

	private static void AutosavePrefix(CloudWorldSessionStorageComponent __instance) => StoreAccess(__instance);

	private static void StoreAccess(CloudWorldSessionStorageComponent __instance)
	{
		try
		{
			if (__instance._container is not { } container) return;
			string local = Y51_SE2Online.NetHost.NetSession.AccessPath(false);
			if (!System.IO.File.Exists(local)) return;
			var handle = container.GetWritableFileHandle(AccessFile);
			handle.CreateDirectories();
			handle.WriteAllText(System.IO.File.ReadAllText(local));
		}
		catch (Exception ex) { GameLog.Instance.Warn("persistent world: could not store the access file in the world: " + ex.Message); }
	}

	/// <summary>The cloud world service and world id while this PC hosts a persistent world.</summary>
	internal static bool TryHost(out Keen.VRage.Core.Services.CloudBasedWorlds.ICloudBasedWorldsService service, out Keen.VRage.Core.Services.CloudBasedWorlds.WorldId world)
	{
		service = null!;
		world = default;
		if (_host == null || !_host.TryGetTarget(out var host) || host.Lease is not { } lease || host._cbwService is not { } cbw) return false;
		(service, world) = (cbw, lease.WorldId);
		return true;
	}

	internal static async void RemoveMember(ulong steamId)
	{
		if (_host == null || !_host.TryGetTarget(out var host) || host.Lease is not { } lease || host._cbwService is not { } service) return;
		try
		{
			await service.RemoveMemberFromWorldAsync(lease.WorldId, SteamUsers.UserOf(steamId));
			GameLog.Instance.Info($"persistent world: banned {steamId} is no longer a member of {lease.WorldId}");
		}
		catch (Exception ex)
		{
			GameLog.Instance.Warn($"persistent world: could not remove banned {steamId} from the members of {lease.WorldId}: {ex.Message}");
		}
	}
}
