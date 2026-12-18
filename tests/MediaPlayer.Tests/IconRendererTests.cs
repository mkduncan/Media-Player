using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class IconRendererTests
	{
		public static TheoryData<IconType> AllIcons()
		{
			var data = new TheoryData<IconType>();
			foreach (var type in Enum.GetValues<IconType>()) data.Add(type);
			return data;
		}

		[Theory]
		[MemberData(nameof(AllIcons))]
		public void Render_DrawsAVisibleGlyphInsideTheCanvas(IconType type)
		{
			foreach (var size in new[] { 16, 20, 24, 32 })
			{
				using var bmp = IconRenderer.Render(type, size, Color.White);
				Assert.Equal(size, bmp.Width);
				Assert.Equal(size, bmp.Height);

				var opaque = 0;
				for (int y = 0; y < size; y++)
				{
					for (int x = 0; x < size; x++)
					{
						if (bmp.GetPixel(x, y).A > 128) opaque++;
					}
				}
				// Something is drawn, and the glyph does not flood the canvas.
				Assert.InRange(opaque, size, size * size * 3 / 4);
			}
		}

		[Fact]
		public void GetIcon_CachesPerTypeSizeAndColor()
		{
			var a = IconRenderer.GetIcon(IconType.Play, 20, Color.White);
			Assert.Same(a, IconRenderer.GetIcon(IconType.Play, 20, Color.White));
			Assert.NotSame(a, IconRenderer.GetIcon(IconType.Play, 20, Color.Black));
			Assert.NotSame(a, IconRenderer.GetIcon(IconType.Play, 24, Color.White));
		}

		[Fact]
		public void CloneForMenu_ReturnsAnIndependentCopy()
		{
			using var clone = IconRenderer.CloneForMenu(IconType.Info, 16, Color.White);
			Assert.NotSame(IconRenderer.GetIcon(IconType.Info, 16, Color.White), clone);
		}

		[Theory]
		[InlineData(true, 80, IconType.Mute)]
		[InlineData(false, 0, IconType.VolumeOff)]
		[InlineData(false, 49, IconType.VolumeLow)]
		[InlineData(false, 50, IconType.VolumeHigh)]
		public void VolumeIcon_ReflectsMuteAndLevel(bool muted, int volume, IconType expected)
		{
			Assert.Equal(expected, MainForm.GetVolumeIconType(muted, volume));
		}

		[Theory]
		[InlineData(ShuffleMode.None, IconType.Shuffle)]
		[InlineData(ShuffleMode.All, IconType.Shuffle)]
		[InlineData(ShuffleMode.Random, IconType.ShuffleRandom)]
		public void ShuffleIcon_ShowsADieForRandom(ShuffleMode mode, IconType expected)
		{
			Assert.Equal(expected, MainForm.GetShuffleIconType(mode));
		}

		[Theory]
		[MemberData(nameof(AllThemes))]
		public void EnsureContrast_KeepsActiveModeIconsLegibleInEveryTheme(UITheme theme)
		{
			var colors = ThemeManager.GetThemeColors(theme);
			var accent = ThemeManager.EnsureContrast(colors.Accent, colors.ControlBackground);
			Assert.True(ThemeManager.ContrastRatio(accent, colors.ControlBackground) >= 3.0);
		}

		/// <summary>Independent WCAG 2.2 relative-luminance contrast ratio (sRGB threshold 0.04045).</summary>
		internal static double IndependentWcag22ContrastRatio(Color a, Color b)
		{
			static double Linearize(byte channel)
			{
				double s = channel / 255.0;
				return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
			}
			static double Luminance(Color c) =>
				0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);
			double l1 = Luminance(a);
			double l2 = Luminance(b);
			return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
		}

		private static void AssertWcag22(UITheme theme, string label, Color fg, Color bg, double minRatio)
		{
			double actual = IndependentWcag22ContrastRatio(fg, bg);
			Assert.True(Math.Abs(actual - ThemeManager.ContrastRatio(fg, bg)) < 1e-9,
				$"ThemeManager.ContrastRatio diverged from independent WCAG 2.2 formula for {theme} {label}.");
			Assert.True(actual >= minRatio,
				$"Theme {theme} ({ThemeManager.DisplayName(theme)}) {label} contrast {actual:F2}:1 < {minRatio:F1}:1 (fg=#{fg.R:X2}{fg.G:X2}{fg.B:X2}, bg=#{bg.R:X2}{bg.G:X2}{bg.B:X2}).");
		}

		[Theory]
		[MemberData(nameof(AllThemes))]
		public void ThemePalette_MeetsWcagContrastTargetsInEveryTheme(UITheme theme)
		{
			var t = ThemeManager.GetThemeColors(theme);

			// Normal text surfaces: WCAG 2.2 AA >= 4.5:1 (inactive/disabled text is exempt under SC 1.4.3).
			AssertWcag22(theme, "Foreground/Background", t.Foreground, t.Background, 4.5);
			AssertWcag22(theme, "Foreground/MenuBackground", t.Foreground, t.MenuBackground, 4.5);
			AssertWcag22(theme, "Foreground/ToolbarBackground", t.Foreground, t.ToolbarBackground, 4.5);
			AssertWcag22(theme, "Foreground/ControlBackground", t.Foreground, t.ControlBackground, 4.5);
			AssertWcag22(theme, "Foreground/ListBackground", t.Foreground, t.ListBackground, 4.5);
			AssertWcag22(theme, "Foreground/InputBackground", t.Foreground, t.InputBackground, 4.5);
			AssertWcag22(theme, "ButtonForeground/ControlBackground", t.ButtonForeground, t.ControlBackground, 4.5);
			AssertWcag22(theme, "HighlightText/Highlight", t.HighlightText, t.Highlight, 4.5);
			AssertWcag22(theme, "Foreground/ListHover28", t.Foreground, ThemeManager.Blend(t.ListBackground, t.Accent, 0.28f), 4.5);
			AssertWcag22(theme, "Foreground/MenuHover28", t.Foreground, ThemeManager.Blend(t.MenuBackground, t.Accent, 0.28f), 4.5);
			AssertWcag22(theme, "Foreground/MenuHover35", t.Foreground, ThemeManager.Blend(t.MenuBackground, t.Accent, 0.35f), 4.5);
			AssertWcag22(theme, "Foreground/ControlHover32", t.Foreground, ThemeManager.Blend(t.ControlBackground, t.Accent, 0.32f), 4.5);

			var emptyHint = ThemeManager.EnsureContrast(ThemeManager.Blend(t.Foreground, t.ListBackground, 0.35f), t.ListBackground, 4.5);
			AssertWcag22(theme, "EmptyHint/ListBackground", emptyHint, t.ListBackground, 4.5);

			// Keyboard Shortcuts dialog group headers & FFmpeg missing notice banner: WCAG 2.2 AA >= 4.5:1.
			var (groupFore, groupBack) = MainForm.GetShortcutGroupHeaderColors(t);
			AssertWcag22(theme, "ShortcutGroupHeader", groupFore, groupBack, 4.5);

			var noticeBack = ThemeManager.Blend(t.ControlBackground, t.Accent, 0.14f);
			var noticeFore = ThemeManager.EnsureContrast(t.Foreground, noticeBack, 4.5);
			AssertWcag22(theme, "FfmpegNotice", noticeFore, noticeBack, 4.5);

			// Large text & non-text UI components: WCAG 2.2 >= 3.0:1.
			AssertWcag22(theme, "Accent/ControlBackground", t.Accent, t.ControlBackground, 3.0);
			AssertWcag22(theme, "Accent/Background", t.Accent, t.Background, 3.0);
			AssertWcag22(theme, "Accent/ToolbarBackground", t.Accent, t.ToolbarBackground, 3.0);
			AssertWcag22(theme, "Accent/ListBackground", t.Accent, t.ListBackground, 3.0);
			AssertWcag22(theme, "ProgressBar/ControlBackground", t.ProgressBar, t.ControlBackground, 3.0);
			AssertWcag22(theme, "ProgressBar/ToolbarBackground", t.ProgressBar, t.ToolbarBackground, 3.0);
			AssertWcag22(theme, "ReadableOn(Accent)/Accent", ThemeManager.ReadableOn(t.Accent), t.Accent, 3.0);
			AssertWcag22(theme, "ReadableOn(Highlight)/Highlight", ThemeManager.ReadableOn(t.Highlight), t.Highlight, 3.0);
			AssertWcag22(theme, "InputBorder/InputBackground", WindowTheming.GetInputBorderColor(t), t.InputBackground, 3.0);

			// Live ManageBookmarksForm controls meet WCAG 2.2 AA >= 4.5:1 in every theme.
			var dir = Path.Combine(Path.GetTempPath(), $"mp_wcag_bm_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			try
			{
				using var db = new PlaylistDatabase(Path.Combine(dir, "playlist.db"));
				StaTestHelper.Run(() =>
				{
					using var dlg = new ManageBookmarksForm(db, @"C:\v\a.mkv", t, _ => Task.CompletedTask);
					dlg.ApplyTheme(t);
					AssertWcag22(theme, "ManageBookmarks.List", dlg.BookmarksListViewForTests.ForeColor, dlg.BookmarksListViewForTests.BackColor, 4.5);
					AssertWcag22(theme, "ManageBookmarks.RenameBox", dlg.RenameTextBoxForTests.ForeColor, dlg.RenameTextBoxForTests.BackColor, 4.5);
					foreach (Button btn in new[] { dlg.JumpButtonForTests, dlg.RenameButtonForTests, dlg.DeleteButtonForTests, dlg.CloseButtonForTests })
					{
						AssertWcag22(theme, $"ManageBookmarks.{btn.AccessibleName}", btn.ForeColor, btn.BackColor, 4.5);
					}
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(dir, true); } catch { }
			}
		}

		public static TheoryData<UITheme> AllThemes()
		{
			var data = new TheoryData<UITheme>();
			foreach (var theme in Enum.GetValues<UITheme>()) data.Add(theme);
			return data;
		}

		[Theory]
		[InlineData(0, 120, 215, true)]
		[InlineData(255, 183, 77, false)]
		[InlineData(255, 255, 255, false)]
		[InlineData(20, 20, 20, true)]
		public void ReadableOn_PicksTheHigherContrastGlyphColor(int r, int g, int b, bool expectWhite)
		{
			var glyph = ThemeManager.ReadableOn(Color.FromArgb(r, g, b));
			Assert.Equal(expectWhite, glyph.ToArgb() == Color.White.ToArgb());
		}
	}
}
