using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Microsoft.Win32;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class HighContrastThemeTests
	{
		private static readonly SystemColorPalette HighContrastBlackPalette = new(
			Window: Color.FromArgb(0, 0, 0),
			WindowText: Color.FromArgb(255, 255, 255),
			Control: Color.FromArgb(0, 0, 0),
			ControlText: Color.FromArgb(255, 255, 255),
			Highlight: Color.FromArgb(26, 235, 255),
			HighlightText: Color.FromArgb(0, 0, 0),
			GrayText: Color.FromArgb(63, 242, 63),
			HotTrack: Color.FromArgb(255, 255, 0),
			Menu: Color.FromArgb(0, 0, 0),
			MenuText: Color.FromArgb(255, 255, 255),
			ButtonFace: Color.FromArgb(0, 0, 0),
			ButtonHighlight: Color.FromArgb(255, 255, 255));

		private static readonly SystemColorPalette HighContrastWhitePalette = new(
			Window: Color.FromArgb(255, 255, 255),
			WindowText: Color.FromArgb(0, 0, 0),
			Control: Color.FromArgb(255, 255, 255),
			ControlText: Color.FromArgb(0, 0, 0),
			Highlight: Color.FromArgb(55, 0, 110),
			HighlightText: Color.FromArgb(255, 255, 255),
			GrayText: Color.FromArgb(96, 0, 0),
			HotTrack: Color.FromArgb(0, 0, 159),
			Menu: Color.FromArgb(255, 255, 255),
			MenuText: Color.FromArgb(0, 0, 0),
			ButtonFace: Color.FromArgb(255, 255, 255),
			ButtonHighlight: Color.FromArgb(0, 0, 0));

		private static readonly SystemColorPalette HighContrastGreenPalette = new(
			Window: Color.FromArgb(0, 0, 0),
			WindowText: Color.FromArgb(0, 255, 0),
			Control: Color.FromArgb(0, 0, 0),
			ControlText: Color.FromArgb(0, 255, 0),
			Highlight: Color.FromArgb(0, 0, 255),
			HighlightText: Color.FromArgb(255, 255, 255),
			GrayText: Color.FromArgb(0, 192, 0),
			HotTrack: Color.FromArgb(255, 255, 0),
			Menu: Color.FromArgb(0, 0, 0),
			MenuText: Color.FromArgb(0, 255, 0),
			ButtonFace: Color.FromArgb(0, 0, 0),
			ButtonHighlight: Color.FromArgb(0, 255, 0));

		public static TheoryData<UITheme> AllThemes()
		{
			var data = new TheoryData<UITheme>();
			foreach (var theme in Enum.GetValues<UITheme>()) data.Add(theme);
			return data;
		}

		[Theory]
		[MemberData(nameof(AllThemes))]
		public void ResolveThemeColors_WhenHighContrastOff_ReturnsCustomThemePalette(UITheme theme)
		{
			var expected = ThemeManager.GetThemeColors(theme);
			var actual = ThemeManager.ResolveThemeColors(theme, highContrast: false, HighContrastBlackPalette);

			Assert.False(actual.IsHighContrast);
			Assert.Equal(expected.Background, actual.Background);
			Assert.Equal(expected.Foreground, actual.Foreground);
			Assert.Equal(expected.Accent, actual.Accent);
			Assert.Equal(expected.Highlight, actual.Highlight);
			Assert.Equal(expected.HighlightText, actual.HighlightText);
			Assert.Equal(expected.MenuBackground, actual.MenuBackground);
			Assert.Equal(expected.ControlBackground, actual.ControlBackground);
			Assert.Equal(expected.ListBackground, actual.ListBackground);
		}

		[Theory]
		[MemberData(nameof(AllThemes))]
		public void ResolveThemeColors_WhenHighContrastOn_MapsAllFieldsFromSystemColors(UITheme theme)
		{
			foreach (var sys in new[] { HighContrastBlackPalette, HighContrastWhitePalette, HighContrastGreenPalette })
			{
				var actual = ThemeManager.ResolveThemeColors(theme, highContrast: true, sys);

				Assert.True(actual.IsHighContrast);
				Assert.Equal(sys.Window, actual.Background);
				Assert.Equal(sys.WindowText, actual.Foreground);
				Assert.Equal(sys.Highlight, actual.Accent);
				Assert.Equal(sys.Highlight, actual.Highlight);
				Assert.Equal(sys.HighlightText, actual.HighlightText);
				Assert.Equal(sys.GrayText, actual.DisabledForeground);
				Assert.Equal(sys.Menu, actual.MenuBackground);
				Assert.Equal(sys.Control, actual.ToolbarBackground);
				Assert.Equal(sys.ButtonFace, actual.ControlBackground);
				Assert.Equal(sys.Window, actual.ListBackground);
				Assert.Equal(sys.Window, actual.VideoBackground);
				Assert.Equal(sys.ControlText, actual.ButtonForeground);
				Assert.Equal(sys.Window, actual.InputBackground);
				Assert.Equal(sys.Highlight, actual.ProgressBar);
				Assert.Equal(sys.WindowText, actual.Border);
			}
		}

		[Theory]
		[InlineData(null, false)]
		[InlineData("", false)]
		[InlineData("0", false)]
		[InlineData("false", false)]
		[InlineData("1", true)]
		[InlineData(" 1 ", true)]
		[InlineData("true", true)]
		[InlineData("TRUE", true)]
		public void IsForceHighContrastEnvSet_ParsesExpectedValues(string? value, bool expected)
		{
			Assert.Equal(expected, ThemeManager.IsForceHighContrastEnvSet(value));
		}

		[Theory]
		[InlineData(UserPreferenceCategory.Accessibility, true)]
		[InlineData(UserPreferenceCategory.Color, true)]
		[InlineData(UserPreferenceCategory.General, true)]
		[InlineData(UserPreferenceCategory.VisualStyle, true)]
		[InlineData(UserPreferenceCategory.Window, true)]
		[InlineData(UserPreferenceCategory.Locale, false)]
		[InlineData(UserPreferenceCategory.Keyboard, false)]
		public void ShouldRefreshThemeOnPreferenceChange_MatchesRelevantCategories(UserPreferenceCategory category, bool expected)
		{
			Assert.Equal(expected, ThemeManager.ShouldRefreshThemeOnPreferenceChange(category));
		}

		[Fact]
		public void HighContrastHelpers_UsePureSystemColorsAcrossOverlayRendererHeadersAndPlaceholders()
		{
			var hc = ThemeManager.ResolveThemeColors(UITheme.Cyberpunk, highContrast: true, HighContrastGreenPalette);

			Assert.Equal(HighContrastGreenPalette.WindowText, WindowTheming.GetInputBorderColor(hc));
			Assert.Equal((HighContrastGreenPalette.HighlightText, HighContrastGreenPalette.Highlight), MainForm.GetShortcutGroupHeaderColors(hc));

			var overlayColors = FaceOverlayForm.ResolveOverlayColors(hc);
			Assert.Equal(
				(HighContrastGreenPalette.Window, HighContrastGreenPalette.Highlight, HighContrastGreenPalette.Window, HighContrastGreenPalette.WindowText),
				overlayColors);

			var renderer = new ThemedToolStripRenderer(hc);
			Assert.Equal(HighContrastGreenPalette.WindowText, renderer.ResolveItemTextColor(enabled: true, selectedOrPressed: false));
			Assert.Equal(HighContrastGreenPalette.HighlightText, renderer.ResolveItemTextColor(enabled: true, selectedOrPressed: true));
			Assert.Equal(HighContrastGreenPalette.GrayText, renderer.ResolveItemTextColor(enabled: false, selectedOrPressed: false));

			using var placeholder = ThumbnailPlaceholder.CreateDefaultBitmap(hc);
			Assert.Equal(Constants.ThumbnailWidth, placeholder.Width);
			Assert.Equal(Constants.ThumbnailHeight, placeholder.Height);
			Assert.Equal(HighContrastGreenPalette.WindowText.ToArgb(), placeholder.GetPixel(0, 0).ToArgb());

			StaTestHelper.Run(() =>
			{
				using var overlay = new FaceOverlayForm();
				Assert.NotEqual(Color.FromArgb(255, 0, 255, 0).ToArgb(), overlay.TransparencyKey.ToArgb());
			});
		}

		[Fact]
		public void MainForm_LiveHighContrastSwitch_UpdatesControlsDialogsAndRestoresCustomThemeWithoutRestart()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_hc_live_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var dataScope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var hcScope = ThemeManager.OverrideHighContrastForTests(false, HighContrastBlackPalette);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SetThemeForTests(UITheme.Cyberpunk);
					var testItems = new List<VideoFileInfo>
					{
						new() { FilePath = @"C:\Videos\clip.mp4", Filename = "clip.mp4", Directory = @"C:\Videos" }
					};
					form.SetPlaylistForTests(testItems);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(testItems, clearFirst: true));
					form.EnsureOverlayFormForTests();

					Assert.False(form.ActiveThemeColorsForTests.IsHighContrast);
					Assert.Equal(ThemeManager.GetThemeColors(UITheme.Cyberpunk).Background, form.BackColor);

					using var shortcutsDialog = MainForm.CreateKeyboardShortcutsDialog(form.ActiveThemeColorsForTests);
					shortcutsDialog.Owner = form;
					using var dbViewer = new DatabaseViewerForm(form.ActiveThemeColorsForTests) { Owner = form };
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					using var subjectsForm = new ManageFaceSubjectsForm(db, form.ActiveThemeColorsForTests) { Owner = form };

					// Switch High Contrast ON while app is running.
					using (ThemeManager.OverrideHighContrastForTests(true, HighContrastBlackPalette))
					{
						form.HandleUserPreferenceChangedForTests(UserPreferenceCategory.Accessibility);

						Assert.True(form.ActiveThemeColorsForTests.IsHighContrast);
						Assert.Equal(HighContrastBlackPalette.Window, form.BackColor);
						Assert.Equal(HighContrastBlackPalette.WindowText, form.ForeColor);
						Assert.Equal(HighContrastBlackPalette.Window, form.PlaylistViewForTests.BackColor);
						Assert.Equal(HighContrastBlackPalette.WindowText, form.PlaylistViewForTests.ForeColor);
						Assert.Equal(HighContrastBlackPalette.ButtonFace, form.SeekBarForTests.BackColor);
						Assert.Equal(HighContrastBlackPalette.ButtonFace, form.VolumeBarForTests.BackColor);
						Assert.Equal(HighContrastBlackPalette.Highlight, form.FfmpegNoticeBarForTests.BackColor);
						Assert.Equal(HighContrastBlackPalette.HighlightText, form.FfmpegNoticeLabelForTests.ForeColor);
						Assert.Equal(HighContrastBlackPalette.Menu, form.StatusStripForTests.BackColor);
						Assert.Equal(HighContrastBlackPalette.WindowText, form.StatusLabelForTests.ForeColor);

						var renderer = Assert.IsType<ThemedToolStripRenderer>(ToolStripManager.Renderer);
						Assert.True(renderer.Theme.IsHighContrast);

						Assert.NotNull(form.FaceOverlayFormForTests);
						Assert.Equal(
							(HighContrastBlackPalette.Window, HighContrastBlackPalette.Highlight, HighContrastBlackPalette.Window, HighContrastBlackPalette.WindowText),
							form.FaceOverlayFormForTests!.ActiveOverlayColorsForTests);

						Assert.Equal(HighContrastBlackPalette.Window, shortcutsDialog.BackColor);
						Assert.Equal(HighContrastBlackPalette.Window, dbViewer.BackColor);
						Assert.Equal(HighContrastBlackPalette.Window, dbViewer.GridViewForTests.BackgroundColor);
						Assert.Equal(HighContrastBlackPalette.Window, subjectsForm.BackColor);
						Assert.Equal(HighContrastBlackPalette.Window, subjectsForm.SubjectsListView.BackColor);

						// Saved custom theme preference must remain Cyberpunk while HC is active.
						var snapshotDuringHc = form.BuildUserSettingsSnapshotForTests();
						Assert.Equal(UITheme.Cyberpunk, snapshotDuringHc.Theme);
					}

					// Switch High Contrast OFF while app is running -> Cyberpunk restores cleanly.
					form.HandleUserPreferenceChangedForTests(UserPreferenceCategory.Accessibility);
					var cyberpunk = ThemeManager.GetThemeColors(UITheme.Cyberpunk);
					Assert.False(form.ActiveThemeColorsForTests.IsHighContrast);
					Assert.Equal(cyberpunk.Background, form.BackColor);
					Assert.Equal(cyberpunk.ListBackground, form.PlaylistViewForTests.BackColor);
					Assert.Equal(cyberpunk.ControlBackground, form.SeekBarForTests.BackColor);
					Assert.Equal(cyberpunk.Background, shortcutsDialog.BackColor);
					Assert.Equal(cyberpunk.Background, dbViewer.BackColor);
					Assert.Equal(cyberpunk.Background, subjectsForm.BackColor);
				});
			}
			finally
			{
				Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void MainForm_WithForcedHighContrastEnv_RendersGridSeekBarAndDialogInSystemColors()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_hc_render_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var prevForceHc = Environment.GetEnvironmentVariable(ThemeManager.ForceHighContrastEnvVar);
			try
			{
				using var dataScope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var overrideClearScope = ThemeManager.OverrideHighContrastForTests(null, null);
				Environment.SetEnvironmentVariable(ThemeManager.ForceHighContrastEnvVar, "1");

				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						var deadline = Environment.TickCount64 + 60_000;
						while (Environment.TickCount64 < deadline && !form.IsDisposed && !form.IsReady)
						{
							Application.DoEvents();
							System.Threading.Thread.Sleep(25);
						}

						Assert.False(form.IsDisposed);
						Assert.True(form.IsReady);

						var testItems = new List<VideoFileInfo>
						{
							new() { FilePath = @"C:\Videos\clip.mp4", Filename = "clip.mp4", Directory = @"C:\Videos" }
						};
						form.SetPlaylistForTests(testItems);
						StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(testItems, clearFirst: true));
						form.Refresh();
						Application.DoEvents();

						Assert.True(form.ActiveThemeColorsForTests.IsHighContrast);
						Assert.Equal(SystemColors.Window, form.BackColor);
						Assert.Equal(SystemColors.WindowText, form.ForeColor);

						var grid = form.PlaylistViewForTests;
						Assert.Equal(SystemColors.Window, grid.BackColor);
						Assert.Equal(SystemColors.WindowText, grid.ForeColor);

						var seekBar = form.SeekBarForTests;
						Assert.Equal(SystemColors.ButtonFace, seekBar.BackColor);
						Assert.Equal(SystemColors.WindowText, seekBar.ForeColor);

						using (var formBmp = new Bitmap(Math.Max(1, form.Width), Math.Max(1, form.Height)))
							form.DrawToBitmap(formBmp, new Rectangle(0, 0, formBmp.Width, formBmp.Height));
						using (var gridBmp = new Bitmap(Math.Max(1, grid.Width), Math.Max(1, grid.Height)))
						{
							grid.DrawToBitmap(gridBmp, new Rectangle(0, 0, gridBmp.Width, gridBmp.Height));
							// Sample the empty lower playlist grid client area (excluding the header, single row, and horizontal scrollbar).
							int gridClientW = grid.ClientSize.Width;
							int gridClientH = grid.ClientSize.Height;
							Assert.True(gridClientW >= 40 && gridClientH >= 100, $"Unexpected grid client size {gridClientW}x{gridClientH}.");
							AssertPixelMatchesSystemColor(gridBmp, gridClientW / 2, gridClientH / 2, SystemColors.Window, "Playlist grid background (center)");
							AssertPixelMatchesSystemColor(gridBmp, gridClientW / 4, gridClientH - 12, SystemColors.Window, "Playlist grid background (left-bottom client)");
						}
						using (var seekBmp = new Bitmap(Math.Max(1, seekBar.Width), Math.Max(1, seekBar.Height)))
						{
							seekBar.DrawToBitmap(seekBmp, new Rectangle(0, 0, seekBmp.Width, seekBmp.Height));
							// Sample the seek bar background outside the centered track/thumb directly from the rendered bitmap.
							Assert.True(seekBmp.Width >= 40 && seekBmp.Height >= 16, $"Unexpected seek bar bitmap size {seekBmp.Width}x{seekBmp.Height}.");
							AssertPixelMatchesSystemColor(seekBmp, 2, 2, SystemColors.ButtonFace, "Seek bar background (top-left)");
							AssertPixelMatchesSystemColor(seekBmp, seekBmp.Width - 3, 2, SystemColors.ButtonFace, "Seek bar background (top-right)");
							AssertPixelMatchesSystemColor(seekBmp, seekBmp.Width / 2, seekBmp.Height - 2, SystemColors.ButtonFace, "Seek bar background (bottom-center)");
						}

						using var shortcutsDialog = MainForm.CreateKeyboardShortcutsDialog(form.ActiveThemeColorsForTests);
						shortcutsDialog.Owner = form;
						shortcutsDialog.Show();
						try
						{
							shortcutsDialog.Refresh();
							Application.DoEvents();

							Assert.Equal(SystemColors.Window, shortcutsDialog.BackColor);
							Assert.Equal(SystemColors.WindowText, shortcutsDialog.ForeColor);
							var dialogList = Assert.IsAssignableFrom<ListView>(Assert.Single(shortcutsDialog.Controls.Cast<Control>()));
							Assert.Equal(SystemColors.Window, dialogList.BackColor);
							Assert.Equal(SystemColors.WindowText, dialogList.ForeColor);

							using var dialogBmp = new Bitmap(Math.Max(1, shortcutsDialog.Width), Math.Max(1, shortcutsDialog.Height));
							shortcutsDialog.DrawToBitmap(dialogBmp, new Rectangle(0, 0, dialogBmp.Width, dialogBmp.Height));
							// Map named rows inside the dialog's client area into dialogBmp coordinates (avoiding non-client frame and scrollbar).
							var clientOrigin = shortcutsDialog.PointToScreen(Point.Empty);
							int clientX = clientOrigin.X - shortcutsDialog.Left;
							int clientY = clientOrigin.Y - shortcutsDialog.Top;
							var headerBounds = dialogList.Items[0].Bounds; // "Playback" group header -> SystemColors.Highlight
							var rowBounds = dialogList.Items[1].Bounds;    // First shortcut row -> SystemColors.Window
							int paintedRight = Math.Min(dialogList.ClientSize.Width, Math.Min(headerBounds.Right, rowBounds.Right));
							Assert.True(paintedRight > 40, $"Unexpected painted shortcut row width {paintedRight}.");
							int rowSampleX = Math.Clamp(clientX + paintedRight - 16, 0, dialogBmp.Width - 1);
							int headerSampleY = Math.Clamp(clientY + headerBounds.Top + headerBounds.Height / 2, 0, dialogBmp.Height - 1);
							int rowSampleY = Math.Clamp(clientY + rowBounds.Top + rowBounds.Height / 2, 0, dialogBmp.Height - 1);
							AssertPixelMatchesSystemColor(dialogBmp, rowSampleX, headerSampleY, SystemColors.Highlight, "Keyboard Shortcuts dialog group header background");
							AssertPixelMatchesSystemColor(dialogBmp, rowSampleX, rowSampleY, SystemColors.Window, "Keyboard Shortcuts dialog shortcut row background");
						}
						finally
						{
							if (!shortcutsDialog.IsDisposed)
								shortcutsDialog.Close();
						}
					}
					finally
					{
						if (!form.IsDisposed)
							form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				Environment.SetEnvironmentVariable(ThemeManager.ForceHighContrastEnvVar, prevForceHc);
				Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		private static void AssertPixelMatchesSystemColor(Bitmap bitmap, int x, int y, Color expected, string label, int tolerance = 4)
		{
			var actual = bitmap.GetPixel(x, y);
			int dr = Math.Abs(actual.R - expected.R);
			int dg = Math.Abs(actual.G - expected.G);
			int db = Math.Abs(actual.B - expected.B);
			Assert.True(
				dr <= tolerance && dg <= tolerance && db <= tolerance,
				$"{label} pixel at ({x},{y}) was RGB({actual.R},{actual.G},{actual.B}), expected RGB({expected.R},{expected.G},{expected.B}) within tolerance {tolerance}.");
		}
	}
}
