using System;
using System.Drawing;

namespace MediaPlayer
{
	public readonly struct ThemeColors
	{
		public Color Background { get; init; }
		public Color Foreground { get; init; }
		public Color Accent { get; init; }
		public Color Highlight { get; init; }
		public Color MenuBackground { get; init; }
		public Color ToolbarBackground { get; init; }
		public Color ControlBackground { get; init; }
		public Color ListBackground { get; init; }
		public Color VideoBackground { get; init; }
		public Color ButtonForeground { get; init; }
		public Color InputBackground { get; init; }
		public Color ProgressBar { get; init; }

		/// <summary>True when the background is dark enough to need light text and dark native chrome.</summary>
		public bool IsDark => Background.GetBrightness() < 0.5f;
	}

	public static class ThemeManager
	{
		/// <summary>Name shown in View > Theme. The enum names are persisted in settings, so they stay put.</summary>
		public static string DisplayName(UITheme theme) => theme switch
		{
			UITheme.ModernDark => "Dark",
			UITheme.LightMinimal => "Light",
			UITheme.Cyberpunk => "Cyberpunk",
			UITheme.Retro => "Retro",
			UITheme.GlassMorphism => "Frost",
			_ => theme.ToString()
		};

		/// <summary>Linear blend from <paramref name="from"/> toward <paramref name="to"/> (0 = from, 1 = to).</summary>
		public static Color Blend(Color from, Color to, float amount) => Color.FromArgb(
			(int)Math.Round(from.R + (to.R - from.R) * amount),
			(int)Math.Round(from.G + (to.G - from.G) * amount),
			(int)Math.Round(from.B + (to.B - from.B) * amount));

		/// <summary>White or near-black, whichever has the higher WCAG contrast against <paramref name="background"/>.</summary>
		public static Color ReadableOn(Color background)
		{
			var dark = Color.FromArgb(24, 24, 24);
			var luminance = RelativeLuminance(background);
			var withWhite = 1.05 / (luminance + 0.05);
			var withDark = (luminance + 0.05) / (RelativeLuminance(dark) + 0.05);
			return withWhite >= withDark ? Color.White : dark;
		}

		/// <summary>Returns <paramref name="color"/>, darkened or lightened just enough to reach
		/// <paramref name="minimumRatio"/> contrast against <paramref name="background"/> (WCAG 1.4.11 asks 3:1
		/// for icons).</summary>
		public static Color EnsureContrast(Color color, Color background, double minimumRatio = 3.0)
		{
			var target = RelativeLuminance(background) > 0.5 ? Color.Black : Color.White;
			var result = color;
			for (var amount = 0.1f; ContrastRatio(result, background) < minimumRatio && amount <= 1f; amount += 0.1f)
			{
				result = Blend(color, target, amount);
			}
			return result;
		}

		public static double ContrastRatio(Color a, Color b)
		{
			var la = RelativeLuminance(a);
			var lb = RelativeLuminance(b);
			return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
		}

		private static double RelativeLuminance(Color c)
		{
			static double Channel(int value)
			{
				var v = value / 255.0;
				return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
			}
			return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
		}

		public static ThemeColors GetThemeColors(UITheme theme)
		{
			return theme switch
			{
				UITheme.ModernDark => new ThemeColors
				{
					Background = Color.FromArgb(30, 30, 30),
					Foreground = Color.FromArgb(240, 240, 240),
					Accent = Color.FromArgb(0, 120, 215),
					Highlight = Color.FromArgb(0, 100, 180),
					MenuBackground = Color.FromArgb(45, 45, 48),
					ToolbarBackground = Color.FromArgb(45, 45, 48),
					ControlBackground = Color.FromArgb(37, 37, 38),
					ListBackground = Color.FromArgb(37, 37, 38),
					VideoBackground = Color.Black,
					ButtonForeground = Color.White,
					InputBackground = Color.FromArgb(51, 51, 55),
					ProgressBar = Color.FromArgb(0, 120, 215)
				},
				UITheme.LightMinimal => new ThemeColors
				{
					Background = Color.FromArgb(250, 250, 250),
					Foreground = Color.FromArgb(30, 30, 30),
					Accent = Color.FromArgb(0, 120, 215),
					Highlight = Color.FromArgb(229, 243, 255),
					MenuBackground = Color.White,
					ToolbarBackground = Color.FromArgb(243, 243, 243),
					ControlBackground = Color.FromArgb(248, 248, 248),
					ListBackground = Color.White,
					VideoBackground = Color.Black,
					ButtonForeground = Color.FromArgb(30, 30, 30),
					InputBackground = Color.White,
					ProgressBar = Color.FromArgb(0, 120, 215)
				},
				UITheme.Cyberpunk => new ThemeColors
				{
					Background = Color.FromArgb(15, 15, 35),
					Foreground = Color.FromArgb(0, 255, 255),
					Accent = Color.FromArgb(255, 0, 255),
					Highlight = Color.FromArgb(255, 20, 147),
					MenuBackground = Color.FromArgb(25, 25, 50),
					ToolbarBackground = Color.FromArgb(20, 20, 45),
					ControlBackground = Color.FromArgb(25, 25, 50),
					ListBackground = Color.FromArgb(20, 20, 40),
					VideoBackground = Color.Black,
					ButtonForeground = Color.FromArgb(0, 255, 255),
					InputBackground = Color.FromArgb(30, 30, 60),
					ProgressBar = Color.FromArgb(255, 0, 255)
				},
				UITheme.Retro => new ThemeColors
				{
					Background = Color.FromArgb(61, 43, 31),
					Foreground = Color.FromArgb(255, 243, 224),
					Accent = Color.FromArgb(255, 183, 77),
					Highlight = Color.FromArgb(255, 160, 0),
					MenuBackground = Color.FromArgb(78, 52, 46),
					ToolbarBackground = Color.FromArgb(93, 64, 55),
					ControlBackground = Color.FromArgb(78, 52, 46),
					ListBackground = Color.FromArgb(93, 64, 55),
					VideoBackground = Color.Black,
					ButtonForeground = Color.FromArgb(255, 243, 224),
					InputBackground = Color.FromArgb(93, 64, 55),
					ProgressBar = Color.FromArgb(255, 183, 77)
				},
				UITheme.GlassMorphism => new ThemeColors
				{
					Background = Color.FromArgb(240, 248, 255),
					Foreground = Color.FromArgb(50, 50, 70),
					Accent = Color.FromArgb(100, 149, 237),
					Highlight = Color.FromArgb(135, 206, 250),
					MenuBackground = Color.FromArgb(220, 235, 255),
					ToolbarBackground = Color.FromArgb(230, 240, 255),
					ControlBackground = Color.FromArgb(235, 245, 255),
					ListBackground = Color.FromArgb(245, 250, 255),
					VideoBackground = Color.Black,
					ButtonForeground = Color.FromArgb(40, 40, 60),
					InputBackground = Color.FromArgb(250, 253, 255),
					ProgressBar = Color.FromArgb(100, 149, 237)
				},
				_ => GetThemeColors(UITheme.ModernDark)
			};
		}
	}
}
