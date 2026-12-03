using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// Shared Space Engineers 2 chamfered panel chrome, palette, amber sheen bar and orbital spinner used by
/// <see cref="JoinMenuScreen"/> (mods and join queue at the menu) and <see cref="LoadScreenOverlay"/> (world sync).
/// </summary>
internal static class JoinUiStyle
{
	public const double DesignW = 1920, DesignH = 1080;

	public const uint Amber = 0xFFF0A01E;
	public const uint AmberSoft = 0x76F0A01E;
	public const uint AmberDim = 0x9BF0A01E;
	public const uint AmberCap = 0xFFFFEAB6;
	public const uint CyanBar = 0xFF64C6DE;
	public const uint MintDone = 0xE07DCDA8;
	public const uint White = 0xFFFFFFFF;
	public const uint TextMain = 0xFFF4F8FC;
	public const uint TextSub = 0xFFE2ECF2;
	public const uint Muted = 0xFFA8BCC8;
	public const uint Dim = 0xFF8C9EAE;
	public const uint StepDim = 0xB0708494;
	public const uint SteelBorder = 0x7688B4CE;
	public const uint Divider = 0x3688B4CE;
	public const uint Track = 0x2EAAC8DC;
	public const uint PanelTop = 0xEC0D1E2A;
	public const uint PanelBot = 0xF6071119;
	public const uint SubBoxBg = 0xA80A1620;
	public const uint SubBoxBorder = 0x3488B4CE;
	public const uint CancelBg = 0xE811222E;
	public const uint CancelHover = 0xF21D384B;
	public const uint CancelBorder = 0xB9E09822;
	public const uint Scrim = 0x38050A10;

	private static WriteableBitmap _logo;
	private static bool _logoTried;

	public static IBrush Brush(uint argb) => new SolidColorBrush(Color.FromUInt32(argb));

	public static TextBlock Text(string text, double size, uint color, FontWeight weight = FontWeight.Normal)
		=> new()
		{
			Text = text,
			FontSize = size,
			Foreground = Brush(color),
			FontWeight = weight,
			TextWrapping = TextWrapping.NoWrap,
			TextTrimming = TextTrimming.CharacterEllipsis
		};

	public static WriteableBitmap Logo()
	{
		if (_logoTried) return _logo;
		_logoTried = true;
		try
		{
			string file = System.IO.Path.Combine(PluginPaths.ContentDir ?? "", "Textures/GUI/Loading", "Logo.png");
			if (!File.Exists(file)) return null;
			var (width, height, rgba) = Countries.DecodePng(File.ReadAllBytes(file));
			var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
			using (var frame = bitmap.Lock()) Marshal.Copy(rgba, 0, frame.Address, rgba.Length);
			return _logo = bitmap;
		}
		catch (Exception ex)
		{
			GameLog.Instance.WarnOnce("join-ui-logo", $"join ui: logo could not be loaded ({ex.GetType().Name}: {ex.Message})");
			return null;
		}
	}

	/// <summary>
	/// Builds the 45-degree chamfered SE2 slate glass backdrop with steel border, top-left amber L-bracket,
	/// and bottom-right reticle corner tick.
	/// </summary>
	public static Canvas BuildChamferChrome(double w, double h, double bevel)
	{
		var layer = new Canvas { Width = w, Height = h, IsHitTestVisible = false };
		var fill = new LinearGradientBrush
		{
			StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
			EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
			GradientStops =
			{
				new GradientStop(Color.FromUInt32(PanelTop), 0),
				new GradientStop(Color.FromUInt32(PanelBot), 1)
			}
		};

		var body = new Polygon
		{
			Points = new Points
			{
				new Point(0, 0),
				new Point(w - bevel, 0),
				new Point(w, bevel),
				new Point(w, h),
				new Point(bevel, h),
				new Point(0, h - bevel)
			},
			Fill = fill,
			Stroke = Brush(SteelBorder),
			StrokeThickness = 2
		};
		layer.Children.Add(body);

		// SE2 Prototype-Hub amber top-left L-bracket
		var bracket = new Polyline
		{
			Points = new Points { new Point(0, 56), new Point(0, 0), new Point(168, 0) },
			Stroke = Brush(Amber),
			StrokeThickness = 5
		};
		layer.Children.Add(bracket);

		// Inner bottom-right reticle corner tick
		var tick = new Polyline
		{
			Points = new Points { new Point(w - 28, h - 14), new Point(w - 14, h - 14), new Point(w - 14, h - 28) },
			Stroke = Brush(AmberDim),
			StrokeThickness = 2
		};
		layer.Children.Add(tick);

		return layer;
	}

	/// <summary>
	/// An SE2 amber progress bar with a moving golden sheen inside the filled region and a bright leading cap.
	/// Uses render-only TranslateTransform so animation never triggers Avalonia Measure/Arrange layout passes.
	/// </summary>
	public sealed class SheenBar
	{
		public Grid Root { get; }
		private readonly Canvas _fillClip;
		private readonly Border _fillRect;
		private readonly Border _sheen;
		private readonly TranslateTransform _sheenShift;
		private readonly Border _cap;
		private readonly TranslateTransform _capShift;
		private readonly double _width;
		private readonly double _height;
		private double _fraction;
		private double _sheenW;

		public SheenBar(double width, double height, uint trackColor = Track, uint fillColor = Amber)
		{
			_width = width;
			_height = height;
			_sheenW = Math.Clamp(width * 0.22, 64, 200);
			Root = new Grid { Width = width, Height = height, Background = Brush(trackColor), ClipToBounds = true };
			_fillClip = new Canvas { Width = 0, Height = height, HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
			_fillRect = new Border { Width = width, Height = height, Background = Brush(fillColor) };
			_sheenShift = new TranslateTransform();
			_sheen = new Border
			{
				Width = _sheenW,
				Height = height,
				RenderTransform = _sheenShift,
				Background = new LinearGradientBrush
				{
					StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
					EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
					GradientStops =
					{
						new GradientStop(Color.FromArgb(0, 255, 236, 185), 0),
						new GradientStop(Color.FromArgb(185, 255, 240, 196), 0.5),
						new GradientStop(Color.FromArgb(0, 255, 236, 185), 1)
					}
				}
			};
			_capShift = new TranslateTransform();
			_cap = new Border { Width = 6, Height = height, Background = Brush(AmberCap), RenderTransform = _capShift, IsVisible = false };
			_fillClip.Children.Add(_fillRect);
			_fillClip.Children.Add(_sheen);
			_fillClip.Children.Add(_cap);
			Root.Children.Add(_fillClip);
		}

		public void SetFraction(double fraction)
		{
			_fraction = Math.Clamp(fraction, 0, 1);
			double fw = _width * _fraction;
			_fillClip.Width = fw;
			_cap.IsVisible = fw >= 8;
			if (fw >= 8) _capShift.X = fw - _cap.Width;
		}

		public void StepSheen(double phase01)
		{
			double fw = _width * _fraction;
			if (fw <= 4)
			{
				_sheen.IsVisible = false;
				return;
			}
			_sheen.IsVisible = true;
			_sheenShift.X = -_sheenW + (fw + _sheenW) * (phase01 - Math.Floor(phase01));
		}
	}

	/// <summary>Compact vector replica of SE2's concentric orbital spinner using render-only transforms.</summary>
	public sealed class OrbitalSpinner
	{
		public Canvas Root { get; }
		private readonly TranslateTransform _outerShift;
		private readonly TranslateTransform _innerShift;
		private readonly double _cx;
		private readonly double _cy;
		private readonly double _rOuter;
		private readonly double _rInner;

		public OrbitalSpinner(double radius)
		{
			double size = radius * 2 + 12;
			_cx = size * 0.5;
			_cy = size * 0.5;
			_rOuter = radius;
			_rInner = radius * 0.65;

			Root = new Canvas { Width = size, Height = size, IsHitTestVisible = false };
			AddRing(_rOuter, 0xDCE8F0F6);
			AddRing(_rInner, 0xAAE8F0F6);
			AddRing(radius * 0.35, 0x8CE8F0F6);

			var core = new Ellipse { Width = 6, Height = 6, Fill = Brush(0xF5F0F6FC) };
			Canvas.SetLeft(core, _cx - 3);
			Canvas.SetTop(core, _cy - 3);
			Root.Children.Add(core);

			_outerShift = new TranslateTransform();
			_innerShift = new TranslateTransform();
			var outerDot = new Ellipse { Width = 8, Height = 8, Fill = Brush(White), RenderTransform = _outerShift };
			var innerDot = new Ellipse { Width = 6, Height = 6, Fill = Brush(0xE6D2E2EE), RenderTransform = _innerShift };
			Root.Children.Add(outerDot);
			Root.Children.Add(innerDot);
			Step(0);
		}

		private void AddRing(double r, uint argb)
		{
			var e = new Ellipse { Width = r * 2, Height = r * 2, Stroke = Brush(argb), StrokeThickness = 1.8 };
			Canvas.SetLeft(e, _cx - r);
			Canvas.SetTop(e, _cy - r);
			Root.Children.Add(e);
		}

		public void Step(double angleRad)
		{
			_outerShift.X = _cx + _rOuter * Math.Cos(angleRad) - 4;
			_outerShift.Y = _cy + _rOuter * Math.Sin(angleRad) - 4;

			double ia = -angleRad * 1.45 + 1.1;
			_innerShift.X = _cx + _rInner * Math.Cos(ia) - 3;
			_innerShift.Y = _cy + _rInner * Math.Sin(ia) - 3;
		}
	}

	public static string FormatClock(long ms)
	{
		long seconds = Math.Max(0L, ms) / 1000;
		return $"{seconds / 60}:{seconds % 60:00}";
	}

	public static string FormatMib(ulong bytes)
	{
		double mib = bytes / 1048576.0;
		return mib < 10 ? mib.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
			: mib.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
	}
}
