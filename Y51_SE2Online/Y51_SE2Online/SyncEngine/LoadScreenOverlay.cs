using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.Library;
using Keen.Game2.Client.UI.Overlays;
using Keen.VRage.UI.Screens;
using Y51_SE2Online.Core;
using Y51_SE2Online.Sync;
using L = Y51_SE2Online.Sync.LoadScreenLayout;
using S = Y51_SE2Online.SyncEngine.JoinUiStyle;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// Stage 3 of SE2 Online's unified join UI on the game's native loading screen: keeps Keen's own 16:9
/// artwork, world title and orbital spinner intact while replacing the center ASCII progress text with a
/// chamfered SE2 [WORLD SYNC] card docked bottom-center inside the 16:9 safe zone.
/// </summary>
internal static class LoadScreenOverlay
{
	private const double CardLeft = 644, CardTop = 840, CardW = 938, CardH = 200, CardBevel = 26;

	// Bisect switch: -y51online:loadscreen:off keeps the game's native ASCII progress text and dialogs.
	private static readonly bool Off = Array.Exists(MpPlugin.LaunchArgs, a => a == MpOptions.Prefix + "loadscreen:off");

	internal static bool Disabled => Off;
	internal static bool Active => _root != null && !_failed && !Off;

	private static Grid _root;
	private static Control _hiddenQuote;
	private static TextBlock _stage, _percent, _subLabel, _detail, _worldLabel;
	private static S.SheenBar _bar;
	private static DispatcherTimer _animTimer;
	private static double _animTime;
	private static L.View? _pending;
	private static volatile bool _posted;
	private static bool _failed;

	public static void Install(HarmonyLib.Harmony harmony)
	{
		if (Off) { GameLog.Instance.Info("loading screen: SE2 Online's look is off (launch option); the game's own screen shows the join"); return; }
		var open = HarmonyLib.AccessTools.Method(typeof(SharedUIComponent), nameof(SharedUIComponent.OpenLoadingTransitionScreenIfNeeded));
		harmony.Patch(open, prefix: new HarmonyLib.HarmonyMethod(typeof(LoadScreenOverlay), nameof(OpenPrefix)), postfix: new HarmonyLib.HarmonyMethod(typeof(LoadScreenOverlay), nameof(OpenPostfix)));
	}

	private static void OpenPrefix(SharedUIComponent __instance, out bool __state) => __state = __instance._loadingTransitionScreen != null;

	// Main thread, right after the game opened its loading screen (OnTransitionToGameBegin): only a screen this call made,
	// only for loading into an SE2 Online join (not the unloading screen when leaving).
	private static void OpenPostfix(SharedUIComponent __instance, TransitionKind transitionKind, bool __state)
	{
		try
		{
			if (_failed || __state || transitionKind != TransitionKind.Loading || MpPlugin.Controller?.Current?.Join != true
				|| __instance._loadingTransitionScreen is not ScreenHandle handle) return;
			_pending = null;
			var view = handle.ScreenView;
			// New ScreenView instances start with State == Closed until Avalonia opens them; track actual disposal instead.
			var token = new AttachToken();
			handle.OnDisposed += _ => token.Disposed = true;
			Dispatcher.UIThread.Post(() => Attach(view, token, 0));
		}
		catch (Exception ex) { Fail(ex); }
	}

	private sealed class AttachToken
	{
		public volatile bool Disposed;
	}

	private static void Attach(ScreenView view, AttachToken token, int tries)
	{
		try
		{
			if (token.Disposed) return;
			if (view.Content is not Grid grid)
			{
				// Its content is made with the screen; retried for 2 s on a timer (posts can all run in one dispatcher pass).
				if (tries < 40) DispatcherTimer.RunOnce(() => Attach(view, token, tries + 1), TimeSpan.FromMilliseconds(50));
				else GameLog.Instance.WarnOnce("loading-attach", "loading screen: the game's loading screen had no layout to draw into; it shows the join itself this time");
				return;
			}
			var root = Build();
			if (grid.RowDefinitions.Count > 1) Grid.SetRowSpan(root, grid.RowDefinitions.Count);
			if (grid.ColumnDefinitions.Count > 1) Grid.SetColumnSpan(root, grid.ColumnDefinitions.Count);
			grid.Children.Add(root);
			_root = root;
			if (view is LoadingTransitionScreen loadingScreen && loadingScreen.PART_Quote is Control quote)
			{
				_hiddenQuote = quote;
				quote.IsVisible = false;
			}
			StartAnim();
			view.OnDisposed += _ => Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_root, root)) Detach(); });
			GameLog.Instance.Info("loading screen: SE2 Online's world sync card is up");
			if (_pending is { } first) Apply(first);
		}
		catch (Exception ex) { Fail(ex); }
	}

	private static void StartAnim()
	{
		_animTime = 0;
		if (_animTimer == null)
		{
			_animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
			_animTimer.Tick += (_, _) =>
			{
				_animTime += 0.050;
				_bar?.StepSheen(_animTime / 1.35);
			};
		}
		_animTimer.Start();
	}

	private static void Detach()
	{
		_animTimer?.Stop();
		if (_hiddenQuote != null)
		{
			try { _hiddenQuote.IsVisible = true; } catch (Exception) { }
			_hiddenQuote = null;
		}
		_root = null;
		_pending = null;
		_stage = _percent = _subLabel = _detail = _worldLabel = null;
		_bar = null;
	}

	private static void Fail(Exception ex)
	{
		_failed = true;
		try { if (_root?.Parent is Panel parent) parent.Children.Remove(_root); } catch (Exception) { }
		Detach();
		GameLog.Instance.Warn($"loading screen: SE2 Online's look could not be shown ({ex.GetType().Name}: {ex.Message}); the game's own screen shows the join");
	}

	/// <summary>Any thread: what the screen shows now (applied on the UI thread, at most once per post).</summary>
	public static void Update(L.View view)
	{
		if (Off || _failed) return;
		_pending = view;
		if (_posted) return;
		_posted = true;
		Dispatcher.UIThread.Post(() =>
		{
			_posted = false;
			if (_pending is { } latest && _root != null)
			{
				try { Apply(latest); }
				catch (Exception ex) { Fail(ex); }
			}
		});
	}

	private static void Apply(L.View v)
	{
		if (_root == null) return;
		double pct = Math.Clamp(v.Percent, 0, 100);
		_stage.Text = v.Stage;
		_percent.Text = $"{(int)pct}%";
		_bar.SetFraction(pct / 100.0);
		_subLabel.Text = v.Stage.StartsWith("Receiving", StringComparison.OrdinalIgnoreCase) ? "TRANSFER ACTIVE"
			: v.Stage.StartsWith("Spawning", StringComparison.OrdinalIgnoreCase) ? "SPAWNING ENGINEER"
			: "SYNCING WORLD";
		string oneLine = string.IsNullOrWhiteSpace(v.Detail) ? "Synchronizing session state..." : StripEta(v.Detail.Replace("\n", "  ·  "));
		_detail.Text = oneLine;
		_worldLabel.Text = !string.IsNullOrEmpty(v.World) ? v.World : v.Server;
	}

	// Keeps MiB and transfer rate clean on the [WORLD SYNC] card without a fluctuating ETA countdown.
	private static string StripEta(string text)
	{
		int leftIdx = text.IndexOf(" left", StringComparison.OrdinalIgnoreCase);
		while (leftIdx >= 0)
		{
			int cutStart = text.LastIndexOf("·", leftIdx, StringComparison.Ordinal);
			int slashStart = text.LastIndexOf("  /  ", leftIdx, StringComparison.Ordinal);
			int start = Math.Max(cutStart, slashStart);
			if (start < 0) break;
			int end = leftIdx + " left".Length;
			text = (text.Substring(0, start).TrimEnd() + " " + text.Substring(end).TrimStart()).Trim();
			leftIdx = text.IndexOf(" left", StringComparison.OrdinalIgnoreCase);
		}
		return text;
	}

	private static Grid Build()
	{
		// Transparent overlay so Keen's 16:9 station artwork, logos, world name and orbital spinner stay untouched.
		var root = new Grid { IsHitTestVisible = false, Background = Brushes.Transparent };
		var canvas = new Canvas { Width = S.DesignW, Height = S.DesignH };

		var card = new Grid { Width = CardW, Height = CardH };
		Canvas.SetLeft(card, CardLeft);
		Canvas.SetTop(card, CardTop);

		card.Children.Add(S.BuildChamferChrome(CardW, CardH, CardBevel));

		double padX = 40;
		double innerW = CardW - padX * 2;
		var content = new Grid
		{
			Width = CardW,
			Height = CardH,
			RowDefinitions = new RowDefinitions("64,54,26,*")
		};

		// Header row: [WORLD SYNC]  Receiving world...          55%
		var head = new Grid
		{
			Margin = new Thickness(padX, 16, padX, 0),
			ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
		};
		var tag = S.Text("[WORLD SYNC]", 22, S.Amber, FontWeight.Bold);
		tag.VerticalAlignment = VerticalAlignment.Center;
		tag.Margin = new Thickness(0, 0, 18, 0);
		_stage = S.Text("Receiving world...", 28, S.TextMain, FontWeight.SemiBold);
		_stage.VerticalAlignment = VerticalAlignment.Center;
		_percent = S.Text("0%", 32, S.Amber, FontWeight.Bold);
		_percent.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(tag, 0);
		Grid.SetColumn(_stage, 1);
		Grid.SetColumn(_percent, 2);
		head.Children.Add(tag);
		head.Children.Add(_stage);
		head.Children.Add(_percent);
		Grid.SetRow(head, 0);
		content.Children.Add(head);

		// Amber sheen progress bar + status micro-label
		var barWrap = new StackPanel { Margin = new Thickness(padX, 8, padX, 0), Spacing = 10 };
		_bar = new S.SheenBar(innerW, 16);
		_subLabel = S.Text("TRANSFER ACTIVE", 18, S.AmberDim, FontWeight.Bold);
		barWrap.Children.Add(_bar.Root);
		barWrap.Children.Add(_subLabel);
		Grid.SetRow(barWrap, 1);
		Grid.SetRowSpan(barWrap, 2);
		content.Children.Add(barWrap);

		// Bottom divider + detail left + world name right
		var div = new Border { Height = 1.5, Background = S.Brush(S.Divider), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(padX, 0, padX, 0) };
		var foot = new Grid
		{
			Margin = new Thickness(padX, 6, padX, 8),
			ColumnDefinitions = new ColumnDefinitions("*,Auto")
		};
		_detail = S.Text("", 22, S.Muted);
		_detail.VerticalAlignment = VerticalAlignment.Center;
		_detail.Margin = new Thickness(0, 0, 20, 0);
		_worldLabel = S.Text("", 22, S.TextSub);
		_worldLabel.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(_detail, 0);
		Grid.SetColumn(_worldLabel, 1);
		foot.Children.Add(_detail);
		foot.Children.Add(_worldLabel);
		Grid.SetRow(div, 3);
		Grid.SetRow(foot, 3);
		content.Children.Add(div);
		content.Children.Add(foot);

		card.Children.Add(content);
		canvas.Children.Add(card);

		// Strict 16:9 safe barrier on 1080p, 1440p, 4K and 21:9 ultrawide alike.
		root.Children.Add(new Viewbox { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = canvas });
		return root;
	}
}
