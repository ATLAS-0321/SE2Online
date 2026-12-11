using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HarmonyLib;
using Keen.Game2.Client.UI.Menu.LoadMenu;
using Keen.Game2.Client.UI.Shared.UGC.Detail.DetailActions;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// Hosting lives on every world's details page, as the owner asked: a saved world's (under Make Persistent) and a new
/// game's (above Manage Mods and Start New Game). Quick options sit there; Multiplayer Settings opens SE2 Online's Host,
/// Settings and Rules pages.
/// </summary>
internal static class WorldDetailsHosting
{
	private const string BlockTag = "Y51WorldHosting";

	public static void Install(Harmony harmony)
	{
		harmony.Patch(AccessTools.Constructor(typeof(LoadMenuScreen)), postfix: new HarmonyMethod(typeof(WorldDetailsHosting), nameof(LoadScreenPostfix)));
		harmony.Patch(AccessTools.Constructor(typeof(DetailActionsControl)), postfix: new HarmonyMethod(typeof(WorldDetailsHosting), nameof(DetailActionsPostfix)));
	}

	private static void LoadScreenPostfix(LoadMenuScreen __instance)
	{
		if (__instance.PART_MakePersistentButton is { Parent: Panel panel } persistent) Insert(panel, panel.Children.IndexOf(persistent) + 1);
	}

	// Manage Mods and Start New Game come from a template, so they exist only once the control is in the visual tree.
	private static void DetailActionsPostfix(DetailActionsControl __instance)
		=> __instance.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
		{
			if (__instance.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Name == "PART_ManageMods") is { Parent: Panel panel } mods)
				Insert(panel, panel.Children.IndexOf(mods));
		});

	private static void Insert(Panel panel, int index)
	{
		if (panel.Children.Any(c => c.Tag as string == BlockTag)) return;
		panel.Children.Insert(System.Math.Clamp(index, 0, panel.Children.Count), Block());
	}

	private static Control Block()
	{
		var host = new OnlineToggle("Host with SE2 Online", "Players join this world through SE2 Online's server browser, a Steam invite or its join code once it loads.");
		var summary = OnlineUi.Text("", "SubtleNotice", 20);
		void Refresh()
		{
			host.IsChecked = MpMenu.HostingWanted;
			var s = MpMenu.Settings;
			summary.Text = s == null ? "" : $"{s.SessionName}  /  up to {s.MaxPlayers} players  /  {(string.IsNullOrEmpty(s.Password) ? "no password" : "password set")}  /  {(s.Advertise ? "listed" : "unlisted")}";
		}
		Refresh();
		host.IsCheckedChanged += (_, _) => { if (host.IsChecked != MpMenu.HostingWanted) MpMenu.WantHosting(host.IsChecked); };
		var block = OnlineUi.Stack(host, summary, OnlineUi.Button("Multiplayer Settings", MpMenu.OpenHostSettings, "WorldMultiplayerSettings"));
		block.Tag = BlockTag;
		block.AttachedToVisualTree += (_, _) => Refresh();
		return block;
	}
}
