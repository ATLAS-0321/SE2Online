using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HarmonyLib;
using Keen.Game2.Client.UI.Menu.LoadMenu;
using Keen.Game2.Client.UI.Shared.UGC.Detail.DetailActions;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// Multiplayer lives on every world's details page, as the owner asked: a saved world's (under Make Persistent) and a new
/// game's (above Manage Mods and Start New Game). Two buttons styled like the page's own: Multiplayer Enabled/Disabled and
/// Multiplayer Settings (SE2 Online's Host, Settings and Rules pages).
/// </summary>
internal static class WorldDetailsHosting
{
	private const string ButtonTag = "Y51WorldMultiplayer";

	public static void Install(Harmony harmony)
	{
		harmony.Patch(AccessTools.Constructor(typeof(LoadMenuScreen)), postfix: new HarmonyMethod(typeof(WorldDetailsHosting), nameof(LoadScreenPostfix)));
		harmony.Patch(AccessTools.Constructor(typeof(DetailActionsControl)), postfix: new HarmonyMethod(typeof(WorldDetailsHosting), nameof(DetailActionsPostfix)));
	}

	private static void LoadScreenPostfix(LoadMenuScreen __instance)
	{
		if (__instance.PART_MakePersistentButton is { Parent: Panel panel } persistent) Insert(panel, persistent, panel.Children.IndexOf(persistent) + 1);
	}

	// Manage Mods and Start New Game come from a template, so they exist only once the control is in the visual tree.
	private static void DetailActionsPostfix(DetailActionsControl __instance)
		=> __instance.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
		{
			if (__instance.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "PART_ManageMods") is { Parent: Panel panel } mods)
				Insert(panel, mods, panel.Children.IndexOf(mods));
		});

	private static void Insert(Panel panel, Button style, int index)
	{
		if (panel.Children.Any(c => c.Tag as string == ButtonTag)) return;
		var toggle = Like(style);
		var settings = Like(style);
		settings.Content = "Multiplayer Settings";
		settings.Click += (_, _) => MpMenu.OpenHostSettings();
		void Refresh()
		{
			toggle.Content = MpMenu.HostingWanted ? "Multiplayer: Enabled" : "Multiplayer: Disabled";
			var s = MpMenu.Settings;
			ToolTip.SetTip(toggle, s == null ? null : $"{s.SessionName}: up to {s.MaxPlayers} players, {(string.IsNullOrEmpty(s.Password) ? "no password" : "password set")}, {(s.Advertise ? "listed in the server browser" : "unlisted")}");
		}
		toggle.Click += (_, _) => { MpMenu.WantHosting(!MpMenu.HostingWanted); MpMenu.HostingWanted = !MpMenu.HostingWanted; Refresh(); };
		toggle.AttachedToVisualTree += (_, _) => Refresh();
		Refresh();
		index = System.Math.Clamp(index, 0, panel.Children.Count);
		panel.Children.Insert(index, settings);
		panel.Children.Insert(index, toggle);
	}

	// A button that looks like the page's own: same classes (theme), size, margins and alignment.
	private static Button Like(Button style)
	{
		var button = new Button { Tag = ButtonTag };
		button.Classes.AddRange(style.Classes.Where(c => !c.StartsWith(":")));
		// Size and font come from the theme's class style; copying them as local values would pin pre-style defaults.
		foreach (var p in new AvaloniaProperty[] { Layoutable.MarginProperty, Layoutable.HorizontalAlignmentProperty, TemplatedControl.PaddingProperty,
			ContentControl.HorizontalContentAlignmentProperty, ContentControl.VerticalContentAlignmentProperty })
			if (style.IsSet(p)) button.SetValue(p, style.GetValue(p));
		return button;
	}
}
