using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Keen.VRage.Library.Utils;
using Keen.VRage.UI.Screens;
using Y51_SE2Online.Core;
using Y51_SE2Online.Sync;
using S = Y51_SE2Online.SyncEngine.JoinUiStyle;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// Unified SE2-styled menu modal for pre-world join steps: Stage 1 (Workshop mod downloads) and
/// Stage 2 (server join queue with pure slot blocks). Stays at the menu with a Cancel button so
/// players know the fullscreen loading screen only starts once their world actually loads.
/// </summary>
public sealed class JoinMenuScreen : ScreenView
{
	private const double CardW = 1032, CardH = 536, CardBevel = 32;
	private const int MaxVisibleSlots = 8;

	private static IObservableDisposable _handle;
	private static JoinMenuScreen _instance;
	private static JoinMenuView _latest;
	private static bool _hasLatest;
	private static bool _failed;

	private TextBlock _headerTitle;
	private TextBlock _step1, _step2, _step3;

	// Stage 1: Workshop Mods
	private StackPanel _modsPanel;
	private TextBlock _modsTitle, _modsPercent, _modItemName, _modItemRate;
	private S.SheenBar _modsBar;
	private Border _modSubFill;
	private double _modSubTrackW;

	// Stage 2: Join Queue (pure queue slots only, no separate Active bar)
	private StackPanel _queuePanel;
	private TextBlock _queueTitle, _queuePosMain, _queuePosTotal, _queueDetail, _queueWaited;
	private Grid _slotsRow;
	private Border _firstSlotHighlight;
	private int _builtPos = -1, _builtTotal = -1;

	// Shared tip + footer
	private TextBlock _tip, _footerHint;
	private S.OrbitalSpinner _spinner;
	private DispatcherTimer _animTimer;
	private double _animTime;

	internal static bool Failed => _failed;

	internal static bool IsOpen => _handle != null;

	private sealed class JoinMenuViewModel : ScreenViewModel
	{
		public JoinMenuViewModel()
		{
			// Hides underlying main menu buttons so only the clean space/asteroid backdrop shows behind the modal.
			KeepsOtherScreensVisible = false;
			AllowsInputFromLowerScreens = false;
			InitializeInputContext();
		}
	}

	internal static bool ShowOrUpdate(Keen.Game2.Client.UI.Library.SharedUIComponent shared, JoinMenuView view)
	{
		if (_failed || LoadScreenOverlay.Disabled) return false;
		_latest = view;
		_hasLatest = true;
		try
		{
			if (_handle == null)
			{
				_handle = shared.CreateScreen<JoinMenuScreen>(new JoinMenuViewModel(), showCursor: true, ScreenLayer.Top);
				var created = _handle;
				created.OnDisposed += _ =>
				{
					if (ReferenceEquals(_handle, created)) _handle = null;
				};
			}
			else if (_instance != null)
			{
				var target = _instance;
				Dispatcher.UIThread.Post(() =>
				{
					if (ReferenceEquals(_instance, target) && _hasLatest) target.Apply(_latest);
				});
			}
			return true;
		}
		catch (Exception ex)
		{
			Fail(ex);
			return false;
		}
	}

	internal static void Close()
	{
		_hasLatest = false;
		var h = _handle;
		_handle = null;
		if (h == null) return;
		try { h.Dispose(); }
		catch (Exception ex) { GameLog.Instance.WarnOnce("join-menu-close", $"join ui: closing menu modal failed ({ex.GetType().Name}: {ex.Message})"); }
	}

	private static void Fail(Exception ex)
	{
		_failed = true;
		Close();
		GameLog.Instance.Warn($"join ui: custom menu dialog could not be shown ({ex.GetType().Name}: {ex.Message}); falling back to native dialog");
	}

	public JoinMenuScreen()
	{
		_instance = this;
		try
		{
			Build();
			if (_hasLatest) Apply(_latest);
		}
		catch (Exception ex)
		{
			Fail(ex);
		}
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		if (_animTimer == null)
		{
			_animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
			_animTimer.Tick += (_, _) => StepAnimation();
		}
		_animTimer.Start();
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnDetachedFromVisualTree(e);
		_animTimer?.Stop();
		if (ReferenceEquals(_instance, this)) _instance = null;
	}

	private void StepAnimation()
	{
		_animTime += 0.033;
		_spinner?.Step(_animTime * 2.6);
		if (_modsPanel != null && _modsPanel.IsVisible)
		{
			_modsBar?.StepSheen(_animTime / 1.45);
		}
		if (_queuePanel != null && _queuePanel.IsVisible && _firstSlotHighlight != null)
		{
			double pulse = 0.5 + 0.5 * Math.Sin(_animTime * 3.4);
			byte alpha = (byte)Math.Clamp((int)(168 + 64 * pulse), 0, 255);
			_firstSlotHighlight.Background = new SolidColorBrush(Color.FromArgb(alpha, 0xF0, 0xA0, 0x1E));
		}
	}

	private void Build()
	{
		// Escape cancels the join just like the native LoadingDialog.
		AddHandler(KeyDownEvent, (_, args) =>
		{
			if (args.Key == Key.Escape)
			{
				args.Handled = true;
				MpMenu.Leave();
			}
		}, Avalonia.Interactivity.RoutingStrategies.Tunnel);

		var root = new Grid { Background = S.Brush(S.Scrim) };
		var canvas = new Canvas { Width = S.DesignW, Height = S.DesignH };

		double left = (S.DesignW - CardW) * 0.5;
		double top = (S.DesignH - CardH) * 0.5 + 12;

		var cardHost = new Grid { Width = CardW, Height = CardH };
		Canvas.SetLeft(cardHost, left);
		Canvas.SetTop(cardHost, top);

		cardHost.Children.Add(S.BuildChamferChrome(CardW, CardH, CardBevel));

		// Inner layout: Header (104) | Body (*) | Footer (116)
		double padX = 44;
		double innerW = CardW - padX * 2;
		var content = new Grid
		{
			Width = CardW,
			Height = CardH,
			RowDefinitions = new RowDefinitions("104,*,116")
		};

		// --- Header Row ---
		var header = new Grid
		{
			Margin = new Thickness(padX, 0, padX, 0),
			ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
		};
		if (S.Logo() is { } logo)
		{
			var img = new Image { Source = logo, Width = 48, Height = 48, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
			Grid.SetColumn(img, 0);
			header.Children.Add(img);
		}
		_headerTitle = S.Text("Joining server...", 36, S.TextMain, FontWeight.SemiBold);
		_headerTitle.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(_headerTitle, 1);
		header.Children.Add(_headerTitle);

		var stepper = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 12 };
		_step1 = S.Text("1 MODS", 18, S.Amber, FontWeight.Bold);
		var sep1 = S.Text("›", 18, S.StepDim, FontWeight.Bold);
		_step2 = S.Text("2 QUEUE", 18, S.StepDim, FontWeight.Bold);
		var sep2 = S.Text("›", 18, S.StepDim, FontWeight.Bold);
		_step3 = S.Text("3 WORLD", 18, S.StepDim, FontWeight.Bold);
		stepper.Children.Add(_step1);
		stepper.Children.Add(sep1);
		stepper.Children.Add(_step2);
		stepper.Children.Add(sep2);
		stepper.Children.Add(_step3);
		Grid.SetColumn(stepper, 2);
		header.Children.Add(stepper);

		var headerDivider = new Border { Height = 1.5, Background = S.Brush(S.Divider), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(padX, 0, padX, 0) };
		Grid.SetRow(header, 0);
		Grid.SetRow(headerDivider, 0);
		content.Children.Add(header);
		content.Children.Add(headerDivider);

		// --- Body Row (swaps cleanly between Stage 1 Mods and Stage 2 Queue + shared tip) ---
		var bodyGrid = new Grid
		{
			Margin = new Thickness(padX, 24, padX, 12),
			RowDefinitions = new RowDefinitions("*,Auto")
		};

		// Stage 1: Workshop Mods
		_modsPanel = new StackPanel { Spacing = 18, IsVisible = false };
		var modsHead = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
		var modsTag = S.Text("[WORKSHOP MODS]", 22, S.Amber, FontWeight.Bold);
		modsTag.VerticalAlignment = VerticalAlignment.Center;
		modsTag.Margin = new Thickness(0, 0, 18, 0);
		_modsTitle = S.Text("Checking Workshop mods...", 28, S.TextMain, FontWeight.SemiBold);
		_modsTitle.VerticalAlignment = VerticalAlignment.Center;
		_modsPercent = S.Text("", 32, S.Amber, FontWeight.Bold);
		_modsPercent.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(modsTag, 0);
		Grid.SetColumn(_modsTitle, 1);
		Grid.SetColumn(_modsPercent, 2);
		modsHead.Children.Add(modsTag);
		modsHead.Children.Add(_modsTitle);
		modsHead.Children.Add(_modsPercent);
		_modsPanel.Children.Add(modsHead);

		_modsBar = new S.SheenBar(innerW, 16);
		_modsPanel.Children.Add(_modsBar.Root);

		var itemBox = new Border
		{
			Background = S.Brush(S.SubBoxBg),
			BorderBrush = S.Brush(S.SubBoxBorder),
			BorderThickness = new Thickness(1.5),
			Padding = new Thickness(24, 14, 24, 14)
		};
		var itemStack = new StackPanel { Spacing = 12 };
		var itemRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
		_modItemName = S.Text("", 22, S.TextSub);
		_modItemRate = S.Text("", 22, S.Muted);
		Grid.SetColumn(_modItemName, 0);
		Grid.SetColumn(_modItemRate, 1);
		itemRow.Children.Add(_modItemName);
		itemRow.Children.Add(_modItemRate);
		itemStack.Children.Add(itemRow);

		_modSubTrackW = innerW - 51;
		var subTrack = new Border { Width = _modSubTrackW, Height = 6, Background = S.Brush(S.Track), HorizontalAlignment = HorizontalAlignment.Left };
		_modSubFill = new Border { Width = 0, Height = 6, Background = S.Brush(S.CyanBar), HorizontalAlignment = HorizontalAlignment.Left };
		subTrack.Child = _modSubFill;
		itemStack.Children.Add(subTrack);
		itemBox.Child = itemStack;
		_modsPanel.Children.Add(itemBox);

		// Stage 2: Join Queue (pure queue slots only, no separate Active bar)
		_queuePanel = new StackPanel { Spacing = 22, IsVisible = false };
		var queueHead = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
		var queueTag = S.Text("[JOIN QUEUE]", 22, S.Amber, FontWeight.Bold);
		queueTag.VerticalAlignment = VerticalAlignment.Center;
		queueTag.Margin = new Thickness(0, 0, 18, 0);
		_queueTitle = S.Text("Waiting for transfer slot", 28, S.TextMain, FontWeight.SemiBold);
		_queueTitle.VerticalAlignment = VerticalAlignment.Center;

		var posWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		_queuePosMain = S.Text("#1", 32, S.Amber, FontWeight.Bold);
		_queuePosTotal = S.Text(" / 1", 26, S.Muted);
		_queuePosTotal.VerticalAlignment = VerticalAlignment.Bottom;
		_queuePosTotal.Margin = new Thickness(2, 0, 0, 2);
		posWrap.Children.Add(_queuePosMain);
		posWrap.Children.Add(_queuePosTotal);

		Grid.SetColumn(queueTag, 0);
		Grid.SetColumn(_queueTitle, 1);
		Grid.SetColumn(posWrap, 2);
		queueHead.Children.Add(queueTag);
		queueHead.Children.Add(_queueTitle);
		queueHead.Children.Add(posWrap);
		_queuePanel.Children.Add(queueHead);

		_slotsRow = new Grid { Width = innerW, MinHeight = 52 };
		_queuePanel.Children.Add(_slotsRow);

		var teleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
		_queueDetail = S.Text("Waiting for world transfer slot...", 22, S.Muted);
		_queueWaited = S.Text("Waited 0:00", 22, S.TextSub);
		Grid.SetColumn(_queueDetail, 0);
		Grid.SetColumn(_queueWaited, 1);
		teleRow.Children.Add(_queueDetail);
		teleRow.Children.Add(_queueWaited);
		_queuePanel.Children.Add(teleRow);

		Grid.SetRow(_modsPanel, 0);
		Grid.SetRow(_queuePanel, 0);
		bodyGrid.Children.Add(_modsPanel);
		bodyGrid.Children.Add(_queuePanel);

		_tip = new TextBlock { FontSize = 20, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 8, 0, 0) };
		Grid.SetRow(_tip, 1);
		bodyGrid.Children.Add(_tip);

		Grid.SetRow(bodyGrid, 1);
		content.Children.Add(bodyGrid);

		// --- Footer Row (Spinner + hint left, amber-bordered Cancel button right) ---
		var footerDivider = new Border { Height = 1.5, Background = S.Brush(S.Divider), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(padX, 0, padX, 0) };
		var footer = new Grid
		{
			Margin = new Thickness(padX, 0, padX, 16),
			ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
		};
		_spinner = new S.OrbitalSpinner(24);
		_spinner.Root.VerticalAlignment = VerticalAlignment.Center;
		_spinner.Root.Margin = new Thickness(0, 0, 18, 0);
		_footerHint = S.Text("", 22, S.Muted);
		_footerHint.VerticalAlignment = VerticalAlignment.Center;

		var cancel = BuildCancelButton();
		cancel.Click += (_, _) => MpMenu.Leave();

		Grid.SetColumn(_spinner.Root, 0);
		Grid.SetColumn(_footerHint, 1);
		Grid.SetColumn(cancel, 2);
		footer.Children.Add(_spinner.Root);
		footer.Children.Add(_footerHint);
		footer.Children.Add(cancel);

		Grid.SetRow(footerDivider, 2);
		Grid.SetRow(footer, 2);
		content.Children.Add(footerDivider);
		content.Children.Add(footer);

		cardHost.Children.Add(content);
		canvas.Children.Add(cardHost);

		// Strict 16:9 uniform scaling even on 21:9 ultrawide monitors.
		root.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = canvas });
		Content = root;
	}

	private Button BuildCancelButton()
	{
		var btn = new Button
		{
			Content = "Cancel",
			Width = 220,
			Height = 62,
			FontSize = 26,
			FontWeight = FontWeight.SemiBold,
			Foreground = S.Brush(S.TextMain),
			Background = S.Brush(S.CancelBg),
			BorderBrush = S.Brush(S.CancelBorder),
			BorderThickness = new Thickness(2),
			CornerRadius = new CornerRadius(0),
			HorizontalContentAlignment = HorizontalAlignment.Center,
			VerticalContentAlignment = VerticalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center
		};
		var hover = new Style(x => x.OfType<Button>().Class(":pointerover"));
		hover.Setters.Add(new Setter(BackgroundProperty, S.Brush(S.CancelHover)));
		hover.Setters.Add(new Setter(BorderBrushProperty, S.Brush(S.Amber)));
		btn.Styles.Add(hover);
		return btn;
	}

	private void Apply(JoinMenuView v)
	{
		string target = !string.IsNullOrEmpty(v.World) ? v.World : v.Server;
		_headerTitle.Text = "Joining " + target;

		if (v.HasModProgress)
		{
			_step1.Foreground = S.Brush(S.Amber);
			_step2.Foreground = S.Brush(S.StepDim);
			_step3.Foreground = S.Brush(S.StepDim);
			_modsPanel.IsVisible = true;
			_queuePanel.IsVisible = false;

			var m = v.Mod;
			_modsTitle.Text = m.Count > 0 && m.Index > 0 ? $"Downloading mod {m.Index} of {m.Count}" : m.Summary;
			double overall = m.OverallFraction >= 0 ? Math.Clamp(m.OverallFraction, 0, 1) : 0;
			_modsPercent.Text = m.OverallFraction >= 0 ? $"{(int)Math.Round(overall * 100)}%" : "";
			_modsBar.SetFraction(overall);
			_modItemName.Text = string.IsNullOrEmpty(m.Name) ? m.Summary : m.Name;

			if (m.ItemTotal > 0)
			{
				string rate = m.BytesPerSecond > 1024 ? $"  ·  {m.BytesPerSecond / 1048576.0:0.0} MiB/s" : "";
				_modItemRate.Text = $"{S.FormatMib(m.ItemReceived)} / {S.FormatMib(m.ItemTotal)} MiB{rate}";
				_modSubFill.Width = _modSubTrackW * Math.Clamp((double)m.ItemReceived / m.ItemTotal, 0, 1);
			}
			else
			{
				_modItemRate.Text = m.Index > 0 ? "Waiting for Steam..." : "";
				_modSubFill.Width = 0;
			}
			_footerHint.Text = "Syncing Steam Workshop mods before joining...";
		}
		else
		{
			_step1.Foreground = S.Brush(S.MintDone);
			_step2.Foreground = S.Brush(S.Amber);
			_step3.Foreground = S.Brush(S.StepDim);
			_modsPanel.IsVisible = false;
			_queuePanel.IsVisible = true;

			int pos = v.QueuePosition;
			int total = v.QueueTotal;
			if (pos > 0)
			{
				_queueTitle.Text = "Waiting for transfer slot";
				_queuePosMain.Text = $"#{pos}";
				_queuePosTotal.Text = $" / {total}";
				int ahead = pos - 1;
				string aheadText = ahead == 0 ? "Next up" : ahead == 1 ? "1 player ahead" : $"{ahead} players ahead";
				_queueDetail.Text = $"{aheadText}  ·  Server transfers one world at a time";
				RebuildQueueSlots(pos, total);
			}
			else
			{
				_queueTitle.Text = "Waiting for transfer slot...";
				_queuePosMain.Text = "Queued";
				_queuePosTotal.Text = "";
				_queueDetail.Text = "Server transfers one world at a time";
				RebuildQueueSlots(1, 1);
			}
			_queueWaited.Text = "Waited " + S.FormatClock(v.QueueElapsedMs);
			_footerHint.Text = "World loading starts automatically when your slot opens";
		}

		_tip.Inlines.Clear();
		_tip.Inlines.Add(new Run(v.TipKey) { Foreground = S.Brush(S.Amber), FontWeight = FontWeight.Bold });
		_tip.Inlines.Add(new Run("   " + v.TipText) { Foreground = S.Brush(S.Dim) });
	}

	/// <summary>
	/// Builds the pure queue slot strip (#1, YOU (#2), #3, #4) without any separate Active bar in front.
	/// </summary>
	private void RebuildQueueSlots(int pos, int total)
	{
		total = Math.Max(1, total);
		pos = Math.Clamp(pos, 1, total);
		if (pos == _builtPos && total == _builtTotal) return;
		_builtPos = pos;
		_builtTotal = total;
		_firstSlotHighlight = null;

		_slotsRow.Children.Clear();
		_slotsRow.ColumnDefinitions.Clear();

		// Compute visible slot indices (up to MaxVisibleSlots; always includes #1 and player's own slot)
		var indices = new List<int>(Math.Min(total, MaxVisibleSlots));
		int extraBehind = 0;
		if (total <= MaxVisibleSlots)
		{
			for (int i = 1; i <= total; i++) indices.Add(i);
		}
		else if (pos <= MaxVisibleSlots)
		{
			for (int i = 1; i <= MaxVisibleSlots; i++) indices.Add(i);
			extraBehind = total - MaxVisibleSlots;
		}
		else
		{
			for (int i = 1; i <= MaxVisibleSlots - 1; i++) indices.Add(i);
			indices.Add(pos);
			extraBehind = total - pos;
		}

		int col = 0;
		for (int i = 0; i < indices.Count; i++)
		{
			if (i > 0)
			{
				_slotsRow.ColumnDefinitions.Add(new ColumnDefinition(14, GridUnitType.Pixel));
				col++;
			}
			_slotsRow.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

			int slotNum = indices[i];
			var slotStack = new StackPanel { Spacing = 0 };
			bool isYou = slotNum == pos;
			bool isAhead = slotNum < pos;

			var bar = new Border
			{
				Height = 18,
				Background = isYou ? S.Brush(S.White) : isAhead ? S.Brush(slotNum == 1 ? S.Amber : S.AmberSoft) : S.Brush(S.Track)
			};
			if (isAhead && slotNum == 1) _firstSlotHighlight = bar;
			slotStack.Children.Add(bar);

			var underline = new Border
			{
				Height = 4,
				Margin = new Thickness(0, 4, 0, 0),
				Background = isYou ? S.Brush(S.Amber) : Brushes.Transparent
			};
			slotStack.Children.Add(underline);

			string label = isYou ? $"YOU (#{slotNum})"
				: (i == indices.Count - 1 && extraBehind > 0 ? $"#{slotNum} (+{extraBehind})" : $"#{slotNum}");
			var lbl = S.Text(label, 18, isYou ? S.White : isAhead ? 0xDCE0A84E : S.Dim, isYou ? FontWeight.Bold : FontWeight.Normal);
			lbl.HorizontalAlignment = HorizontalAlignment.Center;
			lbl.Margin = new Thickness(0, 8, 0, 0);
			slotStack.Children.Add(lbl);

			Grid.SetColumn(slotStack, col);
			_slotsRow.Children.Add(slotStack);
			col++;
		}
	}
}
