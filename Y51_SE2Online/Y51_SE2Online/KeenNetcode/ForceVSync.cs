using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using HarmonyLib;
using Keen.VRage.Core.Render;
using Keen.VRage.Library.Localization;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>Historically held VSync on to mask split-second character and ship jitter on joined clients (ship pulled in
/// or cockpit missing for a frame). The root cause (stuck <c>SystemSettings.AllowIncompleteFrames</c> on network
/// clients without an in-process server) is now fixed in <see cref="ClientRenderFlags"/>, so VSync is left to the
/// user's options menu by default.
/// -y51online:vsync:force re-enables forced VSync as a fallback; -y51online:vsync:free remains accepted as a no-op.</summary>
internal static class ForceVSync
{
	private const string Label = "On (Forced ON by SE2 Online)";
	private static readonly bool Forced = MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "vsync:force")
		&& !MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "vsync:free");
	private static int _logged;

	public static void Install(Harmony harmony)
	{
		if (!Forced || Dedicated.DedicatedRuntime.Headless) return;
		var system = typeof(Keen.VRage.Render.Contracts.RenderSystem);
		harmony.Patch(AccessTools.Method(system, nameof(Keen.VRage.Render.Contracts.RenderSystem.SetDisplaySettings)), prefix: new HarmonyMethod(typeof(ForceVSync), nameof(SettingsPrefix)));
		harmony.Patch(AccessTools.Method(system, nameof(Keen.VRage.Render.Contracts.RenderSystem.SetFacadeDisplaySettings)), prefix: new HarmonyMethod(typeof(ForceVSync), nameof(SettingsPrefix)));
		if (AccessTools.Method(AccessTools.TypeByName("Keen.VRage.Render12.EngineComponents.Render12EngineComponent"), "CreateRenderDisplaySettings") is { } create)
			harmony.Patch(create, postfix: new HarmonyMethod(typeof(ForceVSync), nameof(CreatePostfix)));
		// Options menu: every VSync entry reads as forced (the selector's index is the enum value, so the entries stay as
		// the game builds them) and the selector is disabled once the view is up, which greys its arrows out.
		harmony.Patch(AccessTools.PropertyGetter(typeof(LocalizedEnum<VSyncMode>), nameof(LocalizedEnum<VSyncMode>.Localized)), postfix: new HarmonyMethod(typeof(ForceVSync), nameof(LabelPostfix)));
		harmony.Patch(AccessTools.Constructor(AccessTools.TypeByName("Keen.Game2.Client.UI.Menu.Options.DisplayView")), postfix: new HarmonyMethod(typeof(ForceVSync), nameof(ViewPostfix)));
	}

	private static void LabelPostfix(ref string __result) => __result = Label;

	private static void ViewPostfix(UserControl __instance) => __instance.Loaded += (_, _) => Dispatcher.UIThread.Post(() => Lock(__instance));

	private static void Lock(UserControl view)
	{
		foreach (var selector in view.GetLogicalDescendants().OfType<SelectingItemsControl>())
			if (selector.ItemsSource is IEnumerable<LocalizedEnum<VSyncMode>>) selector.IsEnabled = false;
	}

	private static void SettingsPrefix(ref RenderDisplaySettings settings) => Hold(ref settings);

	private static void CreatePostfix(ref RenderDisplaySettings __result) => Hold(ref __result);

	private static void Hold(ref RenderDisplaySettings settings)
	{
		if (settings.VSync == VSyncMode.VSync) return;
		settings.VSync = VSyncMode.VSync;
		if (System.Threading.Interlocked.Exchange(ref _logged, 1) == 0)
			GameLog.Instance.Info("display: VSync held on by launch option (-y51online:vsync:force)");
	}
}
