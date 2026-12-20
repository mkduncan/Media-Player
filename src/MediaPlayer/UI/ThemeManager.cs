using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	internal interface IThemeAwareForm
	{
		void ApplyTheme(ThemeColors theme);
	}

	public readonly record struct SystemColorPalette(
		Color Window,
		Color WindowText,
		Color Control,
		Color ControlText,
		Color Highlight,
		Color HighlightText,
		Color GrayText,
		Color HotTrack,
		Color Menu,
		Color MenuText,
		Color ButtonFace,
		Color ButtonHighlight)
	{
		public static SystemColorPalette Current => new(
			SystemColors.Window,
			SystemColors.WindowText,
			SystemColors.Control,
			SystemColors.ControlText,
			SystemColors.Highlight,
			SystemColors.HighlightText,
			SystemColors.GrayText,
			SystemColors.HotTrack,
			SystemColors.Menu,
			SystemColors.MenuText,
			SystemColors.ButtonFace,
			SystemColors.ButtonHighlight);
	}

	public readonly struct ThemeColors
	{
		public Color Background { get; init; }
		public Color Foreground { get; init; }
		public Color Accent { get; init; }
		public Color Highlight { get; init; }
		public Color HighlightText { get; init; }
		public Color DisabledForeground { get; init; }
		public Color MenuBackground { get; init; }
		public Color ToolbarBackground { get; init; }
		public Color ControlBackground { get; init; }
		public Color ListBackground { get; init; }
		public Color VideoBackground { get; init; }
		public Color ButtonForeground { get; init; }
		public Color InputBackground { get; init; }
		public Color ProgressBar { get; init; }
		public Color Border { get; init; }
		public bool IsHighContrast { get; init; }

		/// <summary>True when the background is dark enough to need light text and dark native chrome.</summary>
		public bool IsDark => Background.GetBrightness() < 0.5f;
	}

	public static class ThemeManager
	{
		public const string ForceHighContrastEnvVar = "MEDIAPLAYER_FORCE_HIGH_CONTRAST";
		private static readonly AsyncLocal<bool?> TestHighContrastOverride = new();
		private static readonly AsyncLocal<SystemColorPalette?> TestSystemColorsOverride = new();

		internal static IDisposable OverrideHighContrastForTests(bool? highContrast, SystemColorPalette? systemColors = null)
		{
			var prevHc = TestHighContrastOverride.Value;
			var prevColors = TestSystemColorsOverride.Value;
			TestHighContrastOverride.Value = highContrast;
			TestSystemColorsOverride.Value = systemColors;
			return new HighContrastOverrideScope(prevHc, prevColors);
		}

		private sealed class HighContrastOverrideScope(bool? prevHc, SystemColorPalette? prevColors) : IDisposable
		{
			private int _disposed;

			public void Dispose()
			{
				if (Interlocked.Exchange(ref _disposed, 1) == 0)
				{
					TestHighContrastOverride.Value = prevHc;
					TestSystemColorsOverride.Value = prevColors;
				}
			}
		}

		internal static bool IsForceHighContrastEnvSet(string? envValue)
		{
			if (string.IsNullOrWhiteSpace(envValue)) return false;
			var trimmed = envValue.Trim();
			return trimmed == "1" || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase);
		}

		public static bool IsHighContrastActive()
		{
			if (TestHighContrastOverride.Value is { } testOverride)
			{
				return testOverride;
			}
			if (IsForceHighContrastEnvSet(Environment.GetEnvironmentVariable(ForceHighContrastEnvVar)))
			{
				return true;
			}
			return SystemInformation.HighContrast;
		}

		public static SystemColorPalette GetCurrentSystemColors() =>
			TestSystemColorsOverride.Value ?? SystemColorPalette.Current;

		public static bool ShouldRefreshThemeOnPreferenceChange(UserPreferenceCategory category) =>
			category is UserPreferenceCategory.Accessibility
				or UserPreferenceCategory.Color
				or UserPreferenceCategory.General
				or UserPreferenceCategory.VisualStyle
				or UserPreferenceCategory.Window;

		/// <summary>Pure color selection: returns <see cref="SystemColors"/>-mapped palette when High Contrast is active, or the selected custom theme otherwise.</summary>
		public static ThemeColors ResolveThemeColors(UITheme theme, bool highContrast, SystemColorPalette systemColors)
		{
			if (!highContrast)
			{
				return GetThemeColors(theme);
			}

			return new ThemeColors
			{
				IsHighContrast = true,
				Background = systemColors.Window,
				Foreground = systemColors.WindowText,
				Accent = systemColors.Highlight,
				Highlight = systemColors.Highlight,
				HighlightText = systemColors.HighlightText,
				DisabledForeground = systemColors.GrayText,
				MenuBackground = systemColors.Menu,
				ToolbarBackground = systemColors.Control,
				ControlBackground = systemColors.ButtonFace,
				ListBackground = systemColors.Window,
				VideoBackground = systemColors.Window,
				ButtonForeground = systemColors.ControlText,
				InputBackground = systemColors.Window,
				ProgressBar = systemColors.Highlight,
				Border = systemColors.WindowText
			};
		}

		public static ThemeColors GetEffectiveThemeColors(UITheme theme) =>
			ResolveThemeColors(theme, IsHighContrastActive(), GetCurrentSystemColors());

		/// <summary>Name shown in View > Theme. The enum names are persisted in settings, so they stay put.</summary>
		public static string DisplayName(UITheme theme) => theme switch
		{
			UITheme.ModernDark => UiStrings.Get("Theme_Dark"),
			UITheme.LightMinimal => UiStrings.Get("Theme_Light"),
			UITheme.Cyberpunk => UiStrings.Get("Theme_Cyberpunk"),
			UITheme.Retro => UiStrings.Get("Theme_Retro"),
			UITheme.GlassMorphism => UiStrings.Get("Theme_Frost"),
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
					HighlightText = Color.White,
					DisabledForeground = Color.FromArgb(133, 133, 134),
					MenuBackground = Color.FromArgb(45, 45, 48),
					ToolbarBackground = Color.FromArgb(45, 45, 48),
					ControlBackground = Color.FromArgb(37, 37, 38),
					ListBackground = Color.FromArgb(37, 37, 38),
					VideoBackground = Color.Black,
					ButtonForeground = Color.White,
					InputBackground = Color.FromArgb(51, 51, 55),
					ProgressBar = Color.FromArgb(0, 120, 215),
					Border = Color.FromArgb(88, 88, 89)
				},
				UITheme.LightMinimal => new ThemeColors
				{
					Background = Color.FromArgb(250, 250, 250),
					Foreground = Color.FromArgb(30, 30, 30),
					Accent = Color.FromArgb(0, 120, 215),
					Highlight = Color.FromArgb(229, 243, 255),
					HighlightText = Color.FromArgb(30, 30, 30),
					DisabledForeground = Color.FromArgb(154, 154, 154),
					MenuBackground = Color.White,
					ToolbarBackground = Color.FromArgb(243, 243, 243),
					ControlBackground = Color.FromArgb(248, 248, 248),
					ListBackground = Color.White,
					VideoBackground = Color.Black,
					ButtonForeground = Color.FromArgb(30, 30, 30),
					InputBackground = Color.White,
					ProgressBar = Color.FromArgb(0, 120, 215),
					Border = Color.FromArgb(194, 194, 194)
				},
				UITheme.Cyberpunk => new ThemeColors
				{
					Background = Color.FromArgb(15, 15, 35),
					Foreground = Color.FromArgb(0, 255, 255),
					Accent = Color.FromArgb(255, 0, 255),
					Highlight = Color.FromArgb(255, 20, 147),
					HighlightText = Color.FromArgb(15, 15, 35),
					DisabledForeground = Color.FromArgb(14, 129, 143),
					MenuBackground = Color.FromArgb(25, 25, 50),
					ToolbarBackground = Color.FromArgb(20, 20, 45),
					ControlBackground = Color.FromArgb(25, 25, 50),
					ListBackground = Color.FromArgb(20, 20, 40),
					VideoBackground = Color.Black,
					ButtonForeground = Color.FromArgb(0, 255, 255),
					InputBackground = Color.FromArgb(30, 30, 60),
					ProgressBar = Color.FromArgb(255, 0, 255),
					Border = Color.FromArgb(19, 83, 101)
				},
				UITheme.Retro => new ThemeColors
				{
					Background = Color.FromArgb(61, 43, 31),
					Foreground = Color.FromArgb(255, 243, 224),
					Accent = Color.FromArgb(255, 183, 77),
					Highlight = Color.FromArgb(255, 160, 0),
					HighlightText = Color.FromArgb(24, 24, 24),
					DisabledForeground = Color.FromArgb(158, 138, 126),
					MenuBackground = Color.FromArgb(78, 52, 46),
					ToolbarBackground = Color.FromArgb(93, 64, 55),
					ControlBackground = Color.FromArgb(78, 52, 46),
					ListBackground = Color.FromArgb(93, 64, 55),
					VideoBackground = Color.Black,
					ButtonForeground = Color.FromArgb(255, 243, 224),
					InputBackground = Color.FromArgb(93, 64, 55),
					ProgressBar = Color.FromArgb(255, 183, 77),
					Border = Color.FromArgb(122, 100, 91)
				},
				UITheme.GlassMorphism => new ThemeColors
				{
					Background = Color.FromArgb(240, 248, 255),
					Foreground = Color.FromArgb(50, 50, 70),
					Accent = Color.FromArgb(55, 112, 214),
					Highlight = Color.FromArgb(135, 206, 250),
					HighlightText = Color.FromArgb(24, 24, 24),
					DisabledForeground = Color.FromArgb(144, 152, 172),
					MenuBackground = Color.FromArgb(220, 235, 255),
					ToolbarBackground = Color.FromArgb(230, 240, 255),
					ControlBackground = Color.FromArgb(235, 245, 255),
					ListBackground = Color.FromArgb(245, 250, 255),
					VideoBackground = Color.Black,
					ButtonForeground = Color.FromArgb(40, 40, 60),
					InputBackground = Color.FromArgb(250, 253, 255),
					ProgressBar = Color.FromArgb(55, 112, 214),
					Border = Color.FromArgb(189, 196, 209)
				},
				_ => GetThemeColors(UITheme.ModernDark)
			};
		}
	}
}
