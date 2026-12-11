using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HarmonyLib;
using Keen.Game2.Client.UI.TerminalScreen.Multiplayer;
using Y51_SE2Online.KeenNetcode;
using Y51_SE2Online.Sync;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// F3 is the game's own Players screen on 4.2, merged with SE2 Online's: the game lists the players (now with their Steam
/// pictures), its join code, invites and friends setting; <see cref="PlayersPanel"/> under the selected player carries the
/// rest of SE2 Online's (server line, moderation, bans and whitelist, friend invitations, server info, admin panel).
/// </summary>
internal static class KeenPlayersPanel
{
	public static void Install(Harmony harmony)
		=> harmony.Patch(AccessTools.Constructor(typeof(PlayersView)), postfix: new HarmonyMethod(typeof(KeenPlayersPanel), nameof(ViewPostfix)));

	private static void ViewPostfix(PlayersView __instance)
	{
		if (__instance.PART_SelectedPlayer is not { Parent: Panel parent } selected) return;
		var panel = new PlayersPanel { SelectedProvider = () => Match(__instance.DataContext as PlayersViewModel) };
		// The selected player's details keep their place in the screen's grid; SE2 Online's panel goes right under them.
		int index = parent.Children.IndexOf(selected);
		parent.Children.RemoveAt(index);
		var column = new StackPanel { Spacing = 16 };
		var scroll = new ScrollViewer { Content = column };
		Grid.SetRow(scroll, Grid.GetRow(selected)); Grid.SetColumn(scroll, Grid.GetColumn(selected));
		Grid.SetRowSpan(scroll, Grid.GetRowSpan(selected)); Grid.SetColumnSpan(scroll, Grid.GetColumnSpan(selected));
		column.Children.Add(selected);
		column.Children.Add(panel);
		parent.Children.Insert(index, scroll);

		var avatars = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
		avatars.Tick += (_, _) => PaintAvatars(__instance);
		__instance.AttachedToVisualTree += (_, _) => avatars.Start();
		__instance.DetachedFromVisualTree += (_, _) => avatars.Stop();
	}

	// Each row's circle shows the player's initial; it gets the Steam profile picture once Steam has it.
	private static void PaintAvatars(PlayersView view)
	{
		foreach (var item in view.GetVisualDescendants().OfType<ListBoxItem>())
		{
			if (item.DataContext is not PlayerViewModel row || SteamOf(row) is not ulong id || SteamAvatars.Get(id) is not { } picture) continue;
			var initial = item.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == row.Initial);
			if (initial?.GetVisualParent() is not Border circle || circle.Background is ImageBrush) continue;
			circle.Background = new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
			initial.IsVisible = false;
		}
	}

	private static ulong? SteamOf(PlayerViewModel row)
		=> SteamUsers.SteamIdOf(row.User) ?? AdminAccess.State.Players.FirstOrDefault(p => p.SteamId != 0 && string.Equals(p.Name, row.Row.Name, StringComparison.Ordinal))?.SteamId;

	// The game's row is a game service user: its Steam account, else the same name (SE2 Online's own netcode users).
	private static AccessPlayer? Match(PlayersViewModel? model)
	{
		if (model?.SelectedPlayer is not { } row) return null;
		var players = AdminAccess.State.Players;
		return (SteamUsers.SteamIdOf(row.User) is ulong id ? players.FirstOrDefault(p => p.SteamId == id) : null)
			?? players.FirstOrDefault(p => string.Equals(p.Name, row.Row.Name, StringComparison.Ordinal));
	}
}
