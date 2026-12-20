using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class SeekBarBookmarkTicks112Tests
	{
		private static double ComputeIndependentWcagContrast(Color a, Color b)
		{
			static double Linear(byte channel)
			{
				double s = channel / 255.0;
				return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
			}

			static double Lum(Color c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

			double l1 = Lum(a);
			double l2 = Lum(b);
			double lighter = Math.Max(l1, l2);
			double darker = Math.Min(l1, l2);
			return (lighter + 0.05) / (darker + 0.05);
		}

		private static bool CloseRgb(Color a, Color b, int tol = 2) =>
			Math.Abs(a.R - b.R) <= tol && Math.Abs(a.G - b.G) <= tol && Math.Abs(a.B - b.B) <= tol;

		[Fact]
		public async Task UserSettings_V10MigratesToV11_WithShowSeekBarBookmarkTicksDefaultTrue_AndRoundTripsFalse()
		{
			Assert.Equal(11, UserSettings.CurrentSettingsVersion);
			var defaults = new UserSettings();
			Assert.Equal("11", defaults.SettingsVersion);
			Assert.True(defaults.ShowSeekBarBookmarkTicks);

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_sbbt_settings_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var v10Path = Path.Combine(tempDir, "settings_v10.json");
				const string v10Json = """
				{
				  "SettingsVersion": "10",
				  "VolumePercent": 61,
				  "ResumePlayback": false,
				  "AutoLoadSidecarSubtitles": false,
				  "ExtraSubtitleFolders": ["C:\\Subs\\Shared"]
				}
				""";
				File.WriteAllText(v10Path, v10Json);

				var loaded = UserSettings.LoadFromPath(v10Path);
				Assert.Equal("11", loaded.SettingsVersion);
				Assert.Equal(61, loaded.VolumePercent);
				Assert.False(loaded.ResumePlayback);
				Assert.False(loaded.AutoLoadSidecarSubtitles);
				Assert.Equal(new[] { @"C:\Subs\Shared" }, loaded.ExtraSubtitleFolders);
				Assert.True(loaded.ShowSeekBarBookmarkTicks);

				loaded.ShowSeekBarBookmarkTicks = false;
				var rtPath = Path.Combine(tempDir, "settings_v11.json");
				await loaded.SaveToPathAsync(rtPath);

				var reloaded = UserSettings.LoadFromPath(rtPath);
				Assert.Equal("11", reloaded.SettingsVersion);
				Assert.False(reloaded.ShowSeekBarBookmarkTicks);
				Assert.Equal(61, reloaded.VolumePercent);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void SeekTrackBar_ShowsTicksWithoutHover_MeetsContrast_AndHidesTicksWhenDisabled_KeepingUiaDescription()
		{
			var marks = new[]
			{
				new VideoBookmark(1, @"C:\v\demo.mkv", "Intro", 20_000, "2026-12-20T00:00:00Z"),
				new VideoBookmark(2, @"C:\v\demo.mkv", "Middle", 75_000, "2026-12-20T00:00:00Z")
			};

			var palettes = Enum.GetValues<UITheme>()
				.Select(t => (Name: t.ToString(), Theme: ThemeManager.GetThemeColors(t)))
				.Concat(new (string Name, ThemeColors Theme)[]
				{
					(Name: "HC-Black", Theme: ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, new SystemColorPalette(
						Color.Black, Color.White, Color.Black, Color.White, Color.FromArgb(26, 235, 255), Color.Black, Color.FromArgb(63, 242, 63), Color.Yellow, Color.Black, Color.White, Color.Black, Color.White))),
					(Name: "HC-White", Theme: ThemeManager.ResolveThemeColors(UITheme.LightMinimal, true, new SystemColorPalette(
						Color.White, Color.Black, Color.White, Color.Black, Color.FromArgb(55, 0, 110), Color.White, Color.FromArgb(96, 0, 0), Color.Blue, Color.White, Color.Black, Color.White, Color.Black))),
					(Name: "HC-LowHighlight", Theme: ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, new SystemColorPalette(
						Color.Black, Color.White, Color.Black, Color.White, Color.FromArgb(0, 51, 128), Color.White, Color.Gray, Color.Yellow, Color.Black, Color.White, Color.Black, Color.White)))
				})
				.ToArray();

			StaTestHelper.Run(() =>
			{
				foreach (var entry in palettes)
				{
					using var host = new Form { Size = new Size(460, 90), StartPosition = FormStartPosition.Manual, Location = new Point(-2000, -2000) };
					using var bar = new SeekTrackBar
					{
						Minimum = 0,
						Maximum = Constants.SeekBarMaxValue,
						TickStyle = TickStyle.None,
						Value = 0,
						Location = new Point(10, 10),
						Size = new Size(400, 36)
					};
					bar.ApplyTheme(entry.Theme);
					host.Controls.Add(bar);
					host.Show();
					Application.DoEvents();

					Assert.True(bar.ShowBookmarkTicks);

					using var baselineBmp = new Bitmap(bar.Width, bar.Height);
					bar.DrawToBitmap(baselineBmp, new Rectangle(Point.Empty, bar.Size));

					bar.SetBookmarkMarkers(marks, 100_000);
					bar.SetAccessiblePlaybackPosition(20_000, 100_000);
					Application.DoEvents();

					int x1 = bar.GetMarkerClientX(20_000)!.Value;
					int x2 = bar.GetMarkerClientX(75_000)!.Value;
					var markerColor = bar.ResolveMarkerColor();

					// Visible without hovering and meets >= 3.0:1 WCAG contrast
					using var onBmp = new Bitmap(bar.Width, bar.Height);
					bar.DrawToBitmap(onBmp, new Rectangle(Point.Empty, bar.Size));
					foreach (int mx in new[] { x1, x2 })
					{
						int matched = 0;
						Color? renderedBg = null;
						for (int dx = -2; dx <= 2; dx++)
						{
							int px = Math.Clamp(mx + dx, 0, bar.Width - 1);
							for (int py = 0; py < bar.Height; py++)
							{
								var beforePx = baselineBmp.GetPixel(px, py);
								var afterPx = onBmp.GetPixel(px, py);
								if (beforePx.ToArgb() != afterPx.ToArgb() && CloseRgb(afterPx, markerColor))
								{
									matched++;
									if (renderedBg == null && CloseRgb(beforePx, entry.Theme.ControlBackground, tol: 8))
									{
										renderedBg = beforePx;
									}
								}
							}
						}
						Assert.True(matched >= 4, $"Expected visible bookmark tick pixels without hover near x={mx} ({entry.Name}), got {matched}.");
						double ratio = ComputeIndependentWcagContrast(markerColor, renderedBg ?? entry.Theme.ControlBackground);
						Assert.True(ratio >= 3.0, $"Contrast below 3.0:1 for {entry.Name} at x={mx}: {ratio:F2}:1.");
					}

					// Hide ticks: pixels return to baseline and hover tooltip/hit-test are suppressed,
					// while UIA AccessibleDescription still exposes the nearest bookmark.
					bar.ShowBookmarkTicks = false;
					Application.DoEvents();
					Assert.Null(bar.HitTestBookmarkMarker(x1));
					Assert.Null(bar.UpdateMarkerHoverForTests(x1));
					Assert.Contains("Nearest bookmark: Intro (00:20)", bar.AccessibleDescription ?? string.Empty, StringComparison.Ordinal);

					using var offBmp = new Bitmap(bar.Width, bar.Height);
					bar.DrawToBitmap(offBmp, new Rectangle(Point.Empty, bar.Size));
					int diffOff = CountDifferentPixels(baselineBmp, offBmp);
					Assert.Equal(0, diffOff);

					// Re-show ticks: visible again without hovering
					bar.ShowBookmarkTicks = true;
					Application.DoEvents();
					using var onAgainBmp = new Bitmap(bar.Width, bar.Height);
					bar.DrawToBitmap(onAgainBmp, new Rectangle(Point.Empty, bar.Size));
					Assert.True(CountDifferentPixels(offBmp, onAgainBmp) >= 16, $"Expected ticks to reappear for {entry.Name}.");

					host.Close();
				}
			});
		}

		[Fact]
		public void MainForm_BookmarksMenu_TogglesShowSeekBarBookmarkTicks_UpdatesSeekBarAndSettingsSnapshot()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_sbbt_ui_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					Assert.True(form.ShowSeekBarBookmarkTicksForTests);
					Assert.True(form.BuildUserSettingsSnapshotForTests().ShowSeekBarBookmarkTicks);

					form.PopulateBookmarksMenuForTests();
					var playbackMenu = form.MainMenuStrip!.Items.OfType<ToolStripMenuItem>().Single(m => m.Text == "&Playback");
					var bookmarksMenu = playbackMenu.DropDownItems.OfType<ToolStripMenuItem>().Single(m => m.Text == "Bookmarks");
					var toggleItem = bookmarksMenu.DropDownItems.OfType<ToolStripMenuItem>()
						.Single(i => i.Text == UiStrings.Get("Menu_Playback_ShowSeekBarBookmarkTicks"));
					Assert.True(toggleItem.Enabled);
					Assert.True(toggleItem.CheckOnClick);
					Assert.True(toggleItem.Checked);
					Assert.Equal(UiStrings.Get("Menu_Playback_ShowSeekBarBookmarkTicks"), toggleItem.AccessibleName);
					Assert.True((toggleItem.AccessibilityObject.State & AccessibleStates.Checked) == AccessibleStates.Checked);

					// Simulate clicking the menu item to hide ticks
					toggleItem.PerformClick();
					Assert.False(toggleItem.Checked);
					Assert.False(form.ShowSeekBarBookmarkTicksForTests);
					Assert.False(form.BuildUserSettingsSnapshotForTests().ShowSeekBarBookmarkTicks);
					Assert.False((toggleItem.AccessibilityObject.State & AccessibleStates.Checked) == AccessibleStates.Checked);

					// ApplyUserSettings propagates true/false
					form.ApplyUserSettingsForTests(new UserSettings { ShowSeekBarBookmarkTicks = true });
					Assert.True(form.ShowSeekBarBookmarkTicksForTests);
					form.PopulateBookmarksMenuForTests();
					var refreshed = bookmarksMenu.DropDownItems.OfType<ToolStripMenuItem>()
						.Single(i => i.Text == UiStrings.Get("Menu_Playback_ShowSeekBarBookmarkTicks"));
					Assert.True(refreshed.Checked);

					form.ApplyUserSettingsForTests(new UserSettings { ShowSeekBarBookmarkTicks = false });
					Assert.False(form.ShowSeekBarBookmarkTicksForTests);
					form.SetShowSeekBarBookmarkTicksForTests(true);
					Assert.True(form.ShowSeekBarBookmarkTicksForTests);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		private static int CountDifferentPixels(Bitmap a, Bitmap b)
		{
			int diff = 0;
			for (int y = 0; y < a.Height; y++)
			{
				for (int x = 0; x < a.Width; x++)
				{
					if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb())
					{
						diff++;
					}
				}
			}
			return diff;
		}
	}
}
