using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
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
					var tickSize = bar.GetBookmarkTickSizeForTests();
					int expectedPerMarker = tickSize.Width * tickSize.Height;
					int requiredPerMarker = (int)Math.Ceiling(expectedPerMarker * 0.80);

					// Visible without hovering and meets >= 80% of expected tick pixels at >= 3.0:1 WCAG contrast
					// with median contrast across EVERY changed pixel >= 3.0:1.
					using var onBmp = new Bitmap(bar.Width, bar.Height);
					bar.DrawToBitmap(onBmp, new Rectangle(Point.Empty, bar.Size));
					foreach (int mx in new[] { x1, x2 })
					{
						var (changed, passing, median) = MeasureTickRegion(baselineBmp, onBmp, mx);
						Assert.True(
							passing >= requiredPerMarker,
							$"Expected >= {requiredPerMarker}/{expectedPerMarker} (80%) bookmark tick pixels at >= 3.0:1 near x={mx} ({entry.Name}), got {passing} (changed={changed}, median={median:F2}:1).");
						Assert.True(
							median >= 3.0,
							$"Median contrast across all {changed} changed pixels below 3.0:1 for {entry.Name} at x={mx}: {median:F2}:1.");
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

					// Re-show ticks: visible again without hovering under the same strict gate
					bar.ShowBookmarkTicks = true;
					Application.DoEvents();
					using var onAgainBmp = new Bitmap(bar.Width, bar.Height);
					bar.DrawToBitmap(onAgainBmp, new Rectangle(Point.Empty, bar.Size));
					int expectedTotal = expectedPerMarker * marks.Length;
					int requiredTotal = (int)Math.Ceiling(expectedTotal * 0.80);
					var (reappearChanged, reappearPassing, reappearMedian) = MeasureFullBitmapDiff(offBmp, onAgainBmp);
					Assert.True(
						reappearPassing >= requiredTotal,
						$"Expected >= {requiredTotal}/{expectedTotal} (80%) bookmark tick pixels to reappear at >= 3.0:1 for {entry.Name}, got {reappearPassing} (changed={reappearChanged}, median={reappearMedian:F2}:1).");
					Assert.True(
						reappearMedian >= 3.0,
						$"Median contrast across all {reappearChanged} reappearing changed pixels below 3.0:1 for {entry.Name}: {reappearMedian:F2}:1.");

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

		[Fact]
		public void MeasureSeekBarTickContrastScript_Enforces80PercentCoverageAndAllChangedMedian()
		{
			var scriptPath = Path.Combine(FindRepoRoot(), "tools", "Measure-SeekBarTickContrast.ps1");
			Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_tick_gate_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var bg = Color.FromArgb(30, 30, 30);
				var goodTick = Color.FromArgb(0, 150, 230);      // > 4.0:1 against #1e1e1e
				var highContrast = Color.FromArgb(255, 255, 255);
				var lowContrast = Color.FromArgb(52, 52, 52);    // delta 22 (>= 12), contrast ~1.18:1

				void SaveCase(string name, Action<Bitmap> drawOn, out string onPath, out string offPath)
				{
					using var offBmp = new Bitmap(120, 36);
					using var onBmp = new Bitmap(120, 36);
					using (var g = Graphics.FromImage(offBmp)) g.Clear(bg);
					using (var g = Graphics.FromImage(onBmp)) g.Clear(bg);
					drawOn(onBmp);
					onPath = Path.Combine(tempDir, $"{name}_on.png");
					offPath = Path.Combine(tempDir, $"{name}_off.png");
					onBmp.Save(onPath, ImageFormat.Png);
					offBmp.Save(offPath, ImageFormat.Png);
				}

				(int ExitCode, string Output) RunScript(string onPath, string offPath, string ctx, string? expectedCenters = null, string? expectedYRanges = null, double? maxChangedFraction = null)
				{
					var psi = new ProcessStartInfo("powershell.exe")
					{
						UseShellExecute = false,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						CreateNoWindow = true
					};
					psi.ArgumentList.Add("-NoProfile");
					psi.ArgumentList.Add("-ExecutionPolicy");
					psi.ArgumentList.Add("Bypass");
					psi.ArgumentList.Add("-File");
					psi.ArgumentList.Add(scriptPath);
					psi.ArgumentList.Add("-OnBitmapPath");
					psi.ArgumentList.Add(onPath);
					psi.ArgumentList.Add("-OffBitmapPath");
					psi.ArgumentList.Add(offPath);
					psi.ArgumentList.Add("-BookmarkCount");
					psi.ArgumentList.Add("2");
					psi.ArgumentList.Add("-TickWidthPx");
					psi.ArgumentList.Add("3");
					psi.ArgumentList.Add("-TickHeightPx");
					psi.ArgumentList.Add("10");
					psi.ArgumentList.Add("-Context");
					psi.ArgumentList.Add(ctx);
					if (!string.IsNullOrWhiteSpace(expectedCenters))
					{
						psi.ArgumentList.Add("-ExpectedTickCentersPx");
						psi.ArgumentList.Add(expectedCenters);
					}
					if (!string.IsNullOrWhiteSpace(expectedYRanges))
					{
						psi.ArgumentList.Add("-ExpectedTickYRanges");
						psi.ArgumentList.Add(expectedYRanges);
					}
					if (maxChangedFraction.HasValue)
					{
						psi.ArgumentList.Add("-MaxChangedFraction");
						psi.ArgumentList.Add(maxChangedFraction.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
					}
					using var proc = Process.Start(psi)!;
					var stdout = proc.StandardOutput.ReadToEnd();
					var stderr = proc.StandardError.ReadToEnd();
					proc.WaitForExit();
					return (proc.ExitCode, stdout + stderr);
				}

				// 1. pass_full: 2 full 3x10 ticks (60 px) at > 3:1 in exact expected positions
				SaveCase("pass_full", onBmp =>
				{
					using var g = Graphics.FromImage(onBmp);
					using var b = new SolidBrush(goodTick);
					g.FillRectangle(b, 20, 10, 3, 10);
					g.FillRectangle(b, 80, 10, 3, 10);
				}, out var on1, out var off1);
				var r1 = RunScript(on1, off1, "pass_full", expectedCenters: "21,81", expectedYRanges: "10-19");
				Assert.True(r1.ExitCode == 0, $"pass_full failed: {r1.Output}");
				Assert.Contains("60/60 px (required>=48)", r1.Output, StringComparison.Ordinal);

				// 2. fail_invisible_track_color: 0 changed pixels (drawn in background/track color)
				SaveCase("fail_invisible_track_color", onBmp =>
				{
					using var g = Graphics.FromImage(onBmp);
					using var b = new SolidBrush(bg);
					g.FillRectangle(b, 20, 10, 3, 10);
					g.FillRectangle(b, 80, 10, 3, 10);
				}, out var on2, out var off2);
				var r2 = RunScript(on2, off2, "fail_invisible_track_color");
				Assert.NotEqual(0, r2.ExitCode);
				Assert.Contains("0 in-position changed pixels", r2.Output, StringComparison.Ordinal);

				// 3. fail_ten_pixel_decoy: only 10 changed pixels at high contrast (old >=10 gate passed)
				SaveCase("fail_ten_pixel_decoy", onBmp =>
				{
					for (int i = 0; i < 10; i++) onBmp.SetPixel(20 + i, 10, highContrast);
				}, out var on3, out var off3);
				var r3 = RunScript(on3, off3, "fail_ten_pixel_decoy");
				Assert.NotEqual(0, r3.ExitCode);
				Assert.Contains("10/60 px", r3.Output, StringComparison.Ordinal);

				// 4. fail_low_contrast_majority: 60 passing px + 80 low-contrast changed px (median across all 140 < 3:1)
				SaveCase("fail_low_contrast_majority", onBmp =>
				{
					using var g = Graphics.FromImage(onBmp);
					using var goodBrush = new SolidBrush(goodTick);
					using var lowBrush = new SolidBrush(lowContrast);
					g.FillRectangle(goodBrush, 20, 10, 3, 10);
					g.FillRectangle(goodBrush, 80, 10, 3, 10);
					g.FillRectangle(lowBrush, 35, 10, 8, 10);
				}, out var on4, out var off4);
				var r4 = RunScript(on4, off4, "fail_low_contrast_majority", maxChangedFraction: 5.0);
				Assert.NotEqual(0, r4.ExitCode);
				Assert.Contains("median contrast across all 140 changed pixels below 3.0:1", r4.Output, StringComparison.Ordinal);

				// 5. fail_off_position_ticks: 60 passing pixels, all outside expected tick X positions
				SaveCase("fail_off_position_ticks", onBmp =>
				{
					using var g = Graphics.FromImage(onBmp);
					using var b = new SolidBrush(goodTick);
					g.FillRectangle(b, 50, 10, 3, 10);
					g.FillRectangle(b, 100, 10, 3, 10);
				}, out var on5, out var off5);
				var r5 = RunScript(on5, off5, "fail_off_position_ticks", expectedCenters: "21,81", expectedYRanges: "10-19");
				Assert.NotEqual(0, r5.ExitCode);
				Assert.Contains("0 in-position changed pixels", r5.Output, StringComparison.Ordinal);

				// 6. fail_above_110_percent: 60 valid tick pixels + 10 extra changed pixels (70 > 66 max allowed)
				SaveCase("fail_above_110_percent", onBmp =>
				{
					using var g = Graphics.FromImage(onBmp);
					using var b = new SolidBrush(goodTick);
					g.FillRectangle(b, 20, 10, 3, 10);
					g.FillRectangle(b, 80, 10, 3, 10);
					g.FillRectangle(b, 50, 10, 1, 10);
				}, out var on6, out var off6);
				var r6 = RunScript(on6, off6, "fail_above_110_percent", expectedCenters: "21,81", expectedYRanges: "10-19");
				Assert.NotEqual(0, r6.ExitCode);
				Assert.Contains("exceeds max allowed 66 px", r6.Output, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void CleanProfileUiaScript_SeekBarPauseCheck_FailsOnEmptyValuePatternAndParsesCleanly()
		{
			var repoRoot = FindRepoRoot();
			var uiaScriptPath = Path.Combine(repoRoot, "tools", "Test-CleanProfileUia.ps1");
			var contrastScriptPath = Path.Combine(repoRoot, "tools", "Measure-SeekBarTickContrast.ps1");
			Assert.True(File.Exists(uiaScriptPath), $"Missing {uiaScriptPath}");
			Assert.True(File.Exists(contrastScriptPath), $"Missing {contrastScriptPath}");

			// Parse both scripts with PowerShell AST parser to ensure zero syntax errors.
			var psi = new ProcessStartInfo("powershell.exe")
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			psi.ArgumentList.Add("-NoProfile");
			psi.ArgumentList.Add("-Command");
			psi.ArgumentList.Add(
				"$ErrorActionPreference = 'Stop'; " +
				"foreach ($p in @('" + uiaScriptPath.Replace("'", "''") + "', '" + contrastScriptPath.Replace("'", "''") + "')) { " +
				"  $tokens = $null; $errs = $null; " +
				"  [void][System.Management.Automation.Language.Parser]::ParseFile($p, [ref]$tokens, [ref]$errs); " +
				"  if ($errs -and $errs.Count -gt 0) { throw \"Parse errors in ${p}: $($errs[0].Message)\" } " +
				"} " +
				"Write-Host 'AST_OK'");
			using (var proc = Process.Start(psi)!)
			{
				var stdout = proc.StandardOutput.ReadToEnd();
				var stderr = proc.StandardError.ReadToEnd();
				proc.WaitForExit();
				Assert.True(proc.ExitCode == 0 && stdout.Contains("AST_OK", StringComparison.Ordinal),
					$"PowerShell AST check failed (exit={proc.ExitCode}): {stdout} {stderr}");
			}

			var text = File.ReadAllText(uiaScriptPath);

			int fnStart = text.IndexOf("function Get-SeekBarRangeValue", StringComparison.Ordinal);
			Assert.True(fnStart >= 0, "Could not locate Get-SeekBarRangeValue.");
			int fnEnd = text.IndexOf("function Get-ExpectedBookmarkTickGeometry", fnStart, StringComparison.Ordinal);
			Assert.True(fnEnd > fnStart, "Could not locate end of Get-SeekBarRangeValue.");
			var fnBody = text.Substring(fnStart, fnEnd - fnStart);
			Assert.DoesNotContain("return $null", fnBody, StringComparison.Ordinal);
			Assert.Contains("throw \"[S4] Could not find 'Seek' slider", fnBody, StringComparison.Ordinal);
			Assert.Contains("ValuePattern returned empty or non-numeric value", fnBody, StringComparison.Ordinal);

			int pauseStart = text.IndexOf("function Ensure-SessionPaused", StringComparison.Ordinal);
			Assert.True(pauseStart >= 0, "Could not locate Ensure-SessionPaused.");
			int pauseEnd = text.IndexOf("Ensure-SessionPaused -MainEl $main4", pauseStart, StringComparison.Ordinal);
			Assert.True(pauseEnd > pauseStart, "Could not locate end of Ensure-SessionPaused.");
			var pauseBody = text.Substring(pauseStart, pauseEnd - pauseStart);
			Assert.DoesNotContain("$null -eq $rv", pauseBody, StringComparison.Ordinal);
			Assert.Contains("$null -ne $rv0 -and $null -ne $rv1 -and $rv0 -eq $rv1", pauseBody, StringComparison.Ordinal);
			Assert.Contains("$null -ne $rvFinal0 -and $null -ne $rvFinal1 -and $rvFinal0 -eq $rvFinal1", pauseBody, StringComparison.Ordinal);
		}

		private static string FindRepoRoot()
		{
			var dir = new DirectoryInfo(AppContext.BaseDirectory);
			while (dir != null)
			{
				if (File.Exists(Path.Combine(dir.FullName, "MediaPlayer.sln")))
				{
					return dir.FullName;
				}
				dir = dir.Parent;
			}
			throw new DirectoryNotFoundException("Could not locate repository root.");
		}

		private static (int Changed, int Passing, double Median) MeasureTickRegion(Bitmap beforeBmp, Bitmap afterBmp, int centerX)
		{
			var ratios = new List<double>();
			int passing = 0;
			int minX = Math.Clamp(centerX - 2, 0, beforeBmp.Width - 1);
			int maxX = Math.Clamp(centerX + 2, 0, beforeBmp.Width - 1);
			for (int px = minX; px <= maxX; px++)
			{
				for (int py = 0; py < beforeBmp.Height; py++)
				{
					var cBefore = beforeBmp.GetPixel(px, py);
					var cAfter = afterBmp.GetPixel(px, py);
					int delta = Math.Max(Math.Abs(cAfter.R - cBefore.R), Math.Max(Math.Abs(cAfter.G - cBefore.G), Math.Abs(cAfter.B - cBefore.B)));
					if (delta >= 12)
					{
						double ratio = ComputeIndependentWcagContrast(cAfter, cBefore);
						ratios.Add(ratio);
						if (ratio >= 3.0) passing++;
					}
				}
			}
			return (ratios.Count, passing, ComputeMedian(ratios));
		}

		private static (int Changed, int Passing, double Median) MeasureFullBitmapDiff(Bitmap beforeBmp, Bitmap afterBmp)
		{
			var ratios = new List<double>();
			int passing = 0;
			for (int py = 0; py < beforeBmp.Height; py++)
			{
				for (int px = 0; px < beforeBmp.Width; px++)
				{
					var cBefore = beforeBmp.GetPixel(px, py);
					var cAfter = afterBmp.GetPixel(px, py);
					int delta = Math.Max(Math.Abs(cAfter.R - cBefore.R), Math.Max(Math.Abs(cAfter.G - cBefore.G), Math.Abs(cAfter.B - cBefore.B)));
					if (delta >= 12)
					{
						double ratio = ComputeIndependentWcagContrast(cAfter, cBefore);
						ratios.Add(ratio);
						if (ratio >= 3.0) passing++;
					}
				}
			}
			return (ratios.Count, passing, ComputeMedian(ratios));
		}

		private static double ComputeMedian(List<double> ratios)
		{
			if (ratios.Count == 0) return 0.0;
			ratios.Sort();
			int mid = ratios.Count / 2;
			return ratios.Count % 2 == 0 ? (ratios[mid - 1] + ratios[mid]) / 2.0 : ratios[mid];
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
