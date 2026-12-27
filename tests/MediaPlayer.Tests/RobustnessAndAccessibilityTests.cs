using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class RobustnessAndAccessibilityTests
	{
		[Fact]
		public async Task PlaylistDatabase_CorruptFile_RecoversAutomatically()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"CorruptPlaylistDb_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				await File.WriteAllTextAsync(dbPath, "not a valid sqlite database header!!!");

				using var db = new PlaylistDatabase(dbPath);
				var clip = new VideoFileInfo
				{
					FilePath = @"C:\Videos\recovered.mp4",
					Filename = "recovered.mp4",
					Directory = @"C:\Videos",
					DurationMs = 5000
				};
				Assert.True(await db.UpsertFileAsync(clip));
				var loaded = await db.GetFileAsync(clip.FilePath);
				Assert.NotNull(loaded);
				Assert.Equal(5000, loaded.DurationMs);
				Assert.Contains(Directory.GetFiles(dir), f => Path.GetFileName(f).StartsWith("playlist.db.corrupt.", StringComparison.OrdinalIgnoreCase));
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void DatabaseViewerForm_AllInteractiveControlsHaveAccessibleNames()
		{
			var isolatedProfile = Path.Combine(Path.GetTempPath(), $"DbViewerA11y_{Guid.NewGuid():N}");
			Directory.CreateDirectory(isolatedProfile);
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(isolatedProfile);
				StaTestHelper.Run(() =>
				{
					using var form = new DatabaseViewerForm(ThemeManager.GetThemeColors(UITheme.ModernDark));
					var interactive = EnumerateControls(form)
						.Where(c => c is Button or TextBox or ComboBox or DataGridView)
						.ToList();

					Assert.NotEmpty(interactive);
					Assert.All(interactive, ctrl =>
						Assert.False(string.IsNullOrWhiteSpace(ctrl.AccessibleName),
							$"Control {ctrl.GetType().Name} ('{ctrl.Text}') is missing AccessibleName."));
				});
			}
			finally
			{
				PersistentDiskDatabase.CloseAllForCacheDirectory(Path.Combine(isolatedProfile, "DiskCache"));
				try { Directory.Delete(isolatedProfile, recursive: true); } catch { }
			}
		}

		[Fact]
		public void KeyboardShortcuts_ListsAllDocumentedShortcutsWithoutDuplicates_AndMatchesReadmeTable()
		{
			var shortcuts = MainForm.KeyboardShortcuts;
			Assert.Equal(49, shortcuts.Count);
			Assert.All(shortcuts, s =>
			{
				Assert.False(string.IsNullOrWhiteSpace(s.Group));
				Assert.False(string.IsNullOrWhiteSpace(s.Keys));
				Assert.False(string.IsNullOrWhiteSpace(s.Action));
			});
			// No duplicate normalized key descriptions.
			var normalizedKeys = shortcuts.Select(s => NormalizeShortcutText(s.Keys)).ToList();
			Assert.Equal(normalizedKeys.Count, normalizedKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count());

			// Verify 1-to-1 sync with README.md ## Keyboard Shortcuts table.
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var readmeLines = File.ReadAllLines(Path.Combine(repoRoot, "README.md"));
			int tableStart = Array.FindIndex(readmeLines, l => l.Trim() == "| Group | Keys | Action |");
			Assert.True(tableStart >= 0, "Could not locate Keyboard Shortcuts table in README.md.");
			var readmeRows = new List<(string Group, string Keys, string Action)>();
			for (int i = tableStart + 2; i < readmeLines.Length; i++)
			{
				var line = readmeLines[i].Trim();
				if (!line.StartsWith('|')) break;
				var parts = line.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToArray();
				if (parts.Length >= 3)
				{
					readmeRows.Add((parts[0], NormalizeShortcutText(parts[1]), NormalizeShortcutText(parts[2])));
				}
			}

			Assert.Equal(shortcuts.Count, readmeRows.Count);
			for (int i = 0; i < shortcuts.Count; i++)
			{
				Assert.Equal(shortcuts[i].Group, readmeRows[i].Group);
				Assert.Equal(NormalizeShortcutText(shortcuts[i].Keys), readmeRows[i].Keys);
				Assert.Equal(NormalizeShortcutText(shortcuts[i].Action), readmeRows[i].Action);
			}
		}

		[Fact]
		public void Documentation_SchemaVersionAndShortcutCount_MatchCode()
		{
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var expectedSchema = PlaylistDatabase.CurrentSchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
			var expectedShortcuts = MainForm.KeyboardShortcuts.Count;

			var readmeText = File.ReadAllText(Path.Combine(repoRoot, "README.md"));
			var readmeSchemaMatches = System.Text.RegularExpressions.Regex.Matches(
				readmeText,
				@"(?:`playlist\.db`|SQLite)\s*\(`user_version\s*=\s*(\d+)`\)");
			Assert.True(readmeSchemaMatches.Count >= 2, $"Expected at least 2 current schema-version declarations in README.md, found {readmeSchemaMatches.Count}.");
			Assert.All(readmeSchemaMatches.Cast<System.Text.RegularExpressions.Match>(), m =>
				Assert.Equal(expectedSchema, m.Groups[1].Value));

			var archText = File.ReadAllText(Path.Combine(repoRoot, "docs", "architecture.md"));
			var archSchemaMatches = System.Text.RegularExpressions.Regex.Matches(
				archText,
				@"`(?:PRAGMA\s+)?user_version\s*=\s*(\d+)`");
			Assert.True(archSchemaMatches.Count >= 2, $"Expected at least 2 schema-version declarations in docs/architecture.md, found {archSchemaMatches.Count}.");
			Assert.All(archSchemaMatches.Cast<System.Text.RegularExpressions.Match>(), m =>
				Assert.Equal(expectedSchema, m.Groups[1].Value));

			var agentsText = File.ReadAllText(Path.Combine(repoRoot, "AGENTS.md"));
			var agentsSchemaMatches = System.Text.RegularExpressions.Regex.Matches(
				agentsText,
				@"`PRAGMA user_version`\s*\(currently\s*`(\d+)`");
			var agentsMatch = Assert.Single(agentsSchemaMatches.Cast<System.Text.RegularExpressions.Match>());
			Assert.Equal(expectedSchema, agentsMatch.Groups[1].Value);

			var captionMatches = System.Text.RegularExpressions.Regex.Matches(
				readmeText,
				@"list all (\d+)");
			var captionMatch = Assert.Single(captionMatches.Cast<System.Text.RegularExpressions.Match>());
			Assert.Equal(expectedShortcuts, int.Parse(captionMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));

			var readmeLines = File.ReadAllLines(Path.Combine(repoRoot, "README.md"));
			int tableStart = Array.FindIndex(readmeLines, l => l.Trim() == "| Group | Keys | Action |");
			Assert.True(tableStart >= 0, "Could not locate Keyboard Shortcuts table in README.md.");
			int rowCount = 0;
			for (int i = tableStart + 2; i < readmeLines.Length; i++)
			{
				var line = readmeLines[i].Trim();
				if (!line.StartsWith('|')) break;
				rowCount++;
			}
			Assert.Equal(expectedShortcuts, rowCount);
		}

		[Fact]
		public void KeyboardShortcuts_AllKeysAppearInAccessibilityDocTable()
		{
			var shortcuts = MainForm.KeyboardShortcuts;
			Assert.Equal(49, shortcuts.Count);

			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var docPath = Path.Combine(repoRoot, "docs", "accessibility.md");
			var docText = File.ReadAllText(docPath);
			Assert.DoesNotContain("`Shift+F2`/`F2` (next/previous", docText, StringComparison.OrdinalIgnoreCase);

			var docLines = docText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
			int sectionStart = Array.FindIndex(docLines, l => l.Trim() == "## Keyboard-Only Operation");
			Assert.True(sectionStart >= 0, "Could not locate '## Keyboard-Only Operation' section in docs/accessibility.md.");

			int tableStart = Array.FindIndex(docLines, sectionStart, l => l.Trim() == "| Area | Keys | Behavior |");
			Assert.True(tableStart >= 0, "Could not locate '| Area | Keys | Behavior |' table in docs/accessibility.md.");

			var tableRows = new List<string[]>();
			for (int i = tableStart + 2; i < docLines.Length; i++)
			{
				var line = docLines[i].Trim();
				if (!line.StartsWith('|')) break;
				var parts = line.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToArray();
				if (parts.Length >= 3)
				{
					tableRows.Add(parts);
				}
			}

			Assert.True(tableRows.Count >= 8, $"Expected at least 8 rows in docs/accessibility.md keyboard table, found {tableRows.Count}.");

			var documentedKeyTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var row in tableRows)
			{
				var keysCell = row[1];
				foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(keysCell, "`([^`]+)`"))
				{
					var token = match.Groups[1].Value.Trim();
					if (!string.IsNullOrEmpty(token))
					{
						documentedKeyTokens.Add(token);
					}
				}
			}

			Assert.True(documentedKeyTokens.Count >= 48, $"Expected at least 48 documented key tokens in docs/accessibility.md keyboard table, found {documentedKeyTokens.Count}.");

			foreach (var shortcut in shortcuts)
			{
				var orParts = shortcut.Keys.Split(new[] { " or " }, StringSplitOptions.RemoveEmptyEntries);
				var tokens = orParts
					.SelectMany(p => p.Split('/', StringSplitOptions.RemoveEmptyEntries))
					.Select(t => t.Trim())
					.Where(t => t.Length > 0)
					.ToList();
				Assert.NotEmpty(tokens);
				foreach (var token in tokens)
				{
					Assert.True(
						documentedKeyTokens.Contains(token),
						$"Key '{token}' from MainForm.KeyboardShortcuts ({shortcut.Group}: {shortcut.Action}) is missing from docs/accessibility.md ## Keyboard-Only Operation table.");
				}
			}
		}

		private static string NormalizeShortcutText(string text) =>
			string.Join(" ", text.Replace("`", string.Empty, StringComparison.Ordinal)
				.Split(' ', StringSplitOptions.RemoveEmptyEntries));

		[Fact]
		public void MainForm_KeyDownAndMenuShortcuts_HandleAllDocumentedShortcuts()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_keys_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 100_000, Time = 50_000, HasMedia = true, IsPlaying = true };
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);

					// Single-key and modifier shortcuts handled by OnMainFormKeyDown:
					void AssertKeyHandled(Keys key)
					{
						var args = new KeyEventArgs(key);
						form.InvokeKeyDownForTests(args);
						Assert.True(args.Handled, $"Expected OnMainFormKeyDown to handle {key}.");
					}

					AssertKeyHandled(Keys.Space);
					AssertKeyHandled(Keys.N);
					AssertKeyHandled(Keys.P);

					// App1-E5: Assert real playback state transitions (not only e.Handled) for seek, speed, volume, and mute.
					backend.Time = 50_000;
					AssertKeyHandled(Keys.Right);
					StaTestHelper.WaitPumping(Task.Delay(40));
					Assert.Equal(55_000, backend.Time);
					AssertKeyHandled(Keys.Left);
					StaTestHelper.WaitPumping(Task.Delay(40));
					Assert.Equal(50_000, backend.Time);
					AssertKeyHandled(Keys.Shift | Keys.Right);
					StaTestHelper.WaitPumping(Task.Delay(40));
					Assert.Equal(80_000, backend.Time);
					AssertKeyHandled(Keys.Shift | Keys.Left);
					StaTestHelper.WaitPumping(Task.Delay(40));
					Assert.Equal(50_000, backend.Time);
					AssertKeyHandled(Keys.Control | Keys.Shift | Keys.Right);
					AssertKeyHandled(Keys.Control | Keys.Shift | Keys.Left);

					float rateBefore = form.PlaybackRateForTests;
					AssertKeyHandled(Keys.OemCloseBrackets);
					Assert.True(form.PlaybackRateForTests > rateBefore, "Expected ']' to increase playback speed.");
					AssertKeyHandled(Keys.OemOpenBrackets);
					Assert.Equal(rateBefore, form.PlaybackRateForTests, precision: 2);

					int volStart = form.VolumeForTests;
					AssertKeyHandled(Keys.Down);
					Assert.True(form.VolumeForTests < volStart, "Expected Down Arrow to lower volume.");
					AssertKeyHandled(Keys.Up);
					Assert.Equal(volStart, form.VolumeForTests);
					AssertKeyHandled(Keys.Control | Keys.Down);
					Assert.True(form.VolumeForTests < volStart);
					AssertKeyHandled(Keys.Control | Keys.Up);
					Assert.Equal(volStart, form.VolumeForTests);

					AssertKeyHandled(Keys.M);
					Assert.True(form.IsMutedForTests);
					AssertKeyHandled(Keys.M);
					Assert.False(form.IsMutedForTests);
					AssertKeyHandled(Keys.F);
					Assert.True(form.IsFullscreenForTests);
					AssertKeyHandled(Keys.Escape);
					Assert.False(form.IsFullscreenForTests);
					AssertKeyHandled(Keys.F11);
					Assert.True(form.IsFullscreenForTests);
					AssertKeyHandled(Keys.Escape);

					Assert.Equal(VideoCropPreset.None, form.PictureAdjustmentsForTests.CropPreset);
					AssertKeyHandled(Keys.C);
					Assert.Equal(VideoCropPreset.Ratio16x9, form.PictureAdjustmentsForTests.CropPreset);
					Assert.Equal("16:9", backend.CropGeometry);
					for (int i = 0; i < 4; i++) AssertKeyHandled(Keys.C);
					Assert.Equal(VideoCropPreset.None, form.PictureAdjustmentsForTests.CropPreset);
					Assert.Null(backend.CropGeometry);

					Assert.False(form.PictureAdjustmentsForTests.ZoomToFill);
					AssertKeyHandled(Keys.Z);
					Assert.True(form.PictureAdjustmentsForTests.ZoomToFill);
					AssertKeyHandled(Keys.Z);
					Assert.False(form.PictureAdjustmentsForTests.ZoomToFill);

					// 1.7.0 playback tool shortcuts: E, Shift+A/B/C, G/H, J/K, Shift+D
					backend.IsPlaying = false;
					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(-40));
					Assert.Equal(10_000, backend.Time);
					AssertKeyHandled(Keys.E);
					StaTestHelper.WaitPumping(Task.Delay(40));
					Assert.Equal(1, backend.NextFrameCalls);
					Assert.True(backend.Time > 10_000);

					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(2));
					AssertKeyHandled(Keys.Shift | Keys.A);
					Assert.Equal(12_033, form.AbRepeatLoopForTests.PointAMs);
					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(6));
					AssertKeyHandled(Keys.Shift | Keys.B);
					Assert.True(form.AbRepeatLoopForTests.IsActive);
					AssertKeyHandled(Keys.Shift | Keys.C);
					Assert.False(form.AbRepeatLoopForTests.IsActive);

					AssertKeyHandled(Keys.H);
					Assert.Equal(50, form.SubtitleDelayMsForTests);
					AssertKeyHandled(Keys.G);
					Assert.Equal(0, form.SubtitleDelayMsForTests);
					AssertKeyHandled(Keys.K);
					Assert.Equal(50, form.AudioDelayMsForTests);
					AssertKeyHandled(Keys.J);
					Assert.Equal(0, form.AudioDelayMsForTests);
					AssertKeyHandled(Keys.H);
					AssertKeyHandled(Keys.K);
					AssertKeyHandled(Keys.Shift | Keys.D);
					Assert.Equal(0, form.SubtitleDelayMsForTests);
					Assert.Equal(0, form.AudioDelayMsForTests);

					// Menu-bound ShortcutKeys (including Ctrl+F filter focus):
					var menuKeys = EnumerateMenuItems(form).Select(m => m.ShortcutKeys).Where(k => k != Keys.None).ToHashSet();
					Assert.Contains(Keys.Control | Keys.P, menuKeys);
					Assert.Contains(Keys.Control | Keys.Shift | Keys.S, menuKeys);
					Assert.Contains(Keys.Control | Keys.N, menuKeys);
					Assert.Contains(Keys.Control | Keys.B, menuKeys);
					Assert.Contains(Keys.Control | Keys.O, menuKeys);
					Assert.Contains(Keys.Control | Keys.Shift | Keys.O, menuKeys);
					Assert.Contains(Keys.Control | Keys.L, menuKeys);
					Assert.Contains(Keys.Control | Keys.S, menuKeys);
					Assert.Contains(Keys.Control | Keys.E, menuKeys);
					Assert.Contains(Keys.F11, menuKeys);
					Assert.Contains(Keys.F1, menuKeys);

					AssertKeyHandled(Keys.Control | Keys.Shift | Keys.N);
					AssertKeyHandled(Keys.Control | Keys.Shift | Keys.P);

					// Ctrl+F focuses the filter search input (handled in OnMainFormKeyDown or ProcessCmdKey).
					var ctrlF = new KeyEventArgs(Keys.Control | Keys.F);
					form.InvokeKeyDownForTests(ctrlF);
					Assert.True(ctrlF.Handled, "Expected Ctrl+F to be handled.");
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_LiveControlColorsPanelsAndTabOrder_MeetAccessibilityRequirements()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_live_a11y_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					// Check live control contrast directly from constructed controls across every theme (App1-E10).
					foreach (var theme in Enum.GetValues<UITheme>())
					{
						form.SetThemeForTests(theme);
						var noticeRatio = ThemeManager.ContrastRatio(form.FfmpegNoticeLabelForTests.ForeColor, form.FfmpegNoticeBarForTests.BackColor);
						Assert.True(noticeRatio >= 4.5, $"FFmpeg notice bar failed 4.5:1 contrast in {theme}: {noticeRatio:F2}:1");

						var filterRatio = ThemeManager.ContrastRatio(form.FilterSearchTextBoxForTests.ForeColor, form.FilterSearchTextBoxForTests.BackColor);
						Assert.True(filterRatio >= 4.5, $"Filter input failed 4.5:1 contrast in {theme}: {filterRatio:F2}:1");

						var statusRatio = ThemeManager.ContrastRatio(form.StatusLabelForTests.ForeColor, form.StatusStripForTests.BackColor);
						Assert.True(statusRatio >= 4.5, $"Status label failed 4.5:1 contrast in {theme}: {statusRatio:F2}:1");

						var listRatio = ThemeManager.ContrastRatio(form.PlaylistViewForTests.ForeColor, form.PlaylistViewForTests.BackColor);
						Assert.True(listRatio >= 4.5, $"Playlist list failed 4.5:1 contrast in {theme}: {listRatio:F2}:1");
					}

					// Include Panel controls with AccessibleName in the checked control set.
					var namedPanels = EnumerateControls(form).OfType<Panel>().Where(p => !string.IsNullOrWhiteSpace(p.AccessibleName)).ToList();
					Assert.NotEmpty(namedPanels);
					Assert.Contains(namedPanels, p => p.AccessibleName == "Playback controls");
					Assert.Contains(namedPanels, p => p.AccessibleName == "Playlist container");
					Assert.Contains(namedPanels, p => p.AccessibleName == "Video container");

					// Verify TabStop controls are reachable in deterministic order: Playlist -> Transport -> Seek -> Volume (App1-E10).
					var tabStops = EnumerateTabOrder(form).ToList();
					int idxPlaylist = tabStops.IndexOf(form.PlaylistViewForTests);
					int idxPlay = tabStops.IndexOf(form.PlayPauseButtonForTests);
					int idxSeek = tabStops.IndexOf(form.SeekBarForTests);
					int idxVolume = tabStops.IndexOf(form.VolumeBarForTests);
					Assert.True(idxPlaylist >= 0, "PlaylistView missing from tab order.");
					Assert.True(idxPlay > idxPlaylist, $"Expected Transport ({idxPlay}) after Playlist ({idxPlaylist}).");
					Assert.True(idxSeek > idxPlay, $"Expected Seek ({idxSeek}) after Transport ({idxPlay}).");
					Assert.True(idxVolume > idxSeek, $"Expected Volume ({idxVolume}) after Seek ({idxSeek}).");
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		private static IEnumerable<Control> EnumerateTabOrder(Control container)
		{
			foreach (var child in container.Controls.Cast<Control>().OrderBy(c => c.TabIndex))
			{
				if (child.TabStop && child.Enabled)
				{
					yield return child;
				}
				if (child.HasChildren)
				{
					foreach (var nested in EnumerateTabOrder(child))
					{
						yield return nested;
					}
				}
			}
		}

		[Fact]
		public void CorruptPlaylists_ThrowCleanExpectedExceptionsWithoutCrash()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"CorruptPlaylists_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			try
			{
				var badJson = Path.Combine(dir, "broken.json");
				File.WriteAllText(badJson, "{ not valid json");
				Assert.ThrowsAny<Newtonsoft.Json.JsonException>(() => PlaylistFiles.Load(badJson));

				var badXml = Path.Combine(dir, "broken.xspf");
				File.WriteAllText(badXml, "<playlist><broken");
				Assert.Throws<System.Xml.XmlException>(() => PlaylistFiles.Load(badXml));

				var garbageM3u = Path.Combine(dir, "garbage.m3u");
				File.WriteAllBytes(garbageM3u, new byte[] { 0x00, 0x01, 0xFF, 0xFE, 0x00 });
				var entries = PlaylistFiles.Load(garbageM3u);
				Assert.Empty(entries);
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void AppPaths_ResolveDataDirectory_HonorsOverrideAndFallsBack()
		{
			var localAppData = Path.Combine(Path.GetTempPath(), "FakeLocalAppData");
			var customDir = Path.Combine(Path.GetTempPath(), "CustomMediaPlayerData");

			Assert.Equal(Path.Combine(localAppData, AppPaths.DataFolderName), AppPaths.ResolveDataDirectory(null, localAppData));
			Assert.Equal(Path.Combine(localAppData, AppPaths.DataFolderName), AppPaths.ResolveDataDirectory("   ", localAppData));
			Assert.Equal(Path.GetFullPath(customDir), AppPaths.ResolveDataDirectory($" {customDir} ", localAppData));
		}

		[Fact]
		public async Task AppPaths_OverrideDataDirectoryForTests_IsolatesExecutionContextAndRestores()
		{
			var defaultDir = AppPaths.DataDirectory;
			var customDir = Path.Combine(Path.GetTempPath(), $"MediaPlayerOverride_{Guid.NewGuid():N}");

			using (AppPaths.OverrideDataDirectoryForTests(customDir))
			{
				Assert.Equal(Path.GetFullPath(customDir), AppPaths.DataDirectory);
				Assert.StartsWith(Path.GetFullPath(customDir), AppPaths.PlaylistDatabasePath, StringComparison.OrdinalIgnoreCase);
				Assert.StartsWith(Path.GetFullPath(customDir), AppPaths.DiskCacheDirectory, StringComparison.OrdinalIgnoreCase);
				var fromWorker = await Task.Run(() => AppPaths.SettingsFilePath);
				Assert.StartsWith(Path.GetFullPath(customDir), fromWorker, StringComparison.OrdinalIgnoreCase);
			}

			Assert.Equal(defaultDir, AppPaths.DataDirectory);
		}

		[Fact]
		public void Program_BuildSingleInstanceName_ScopesToCustomDataDirectory()
		{
			Assert.Equal("MediaPlayer_SID1", Program.BuildSingleInstanceName("SID1", null));
			Assert.Equal("MediaPlayer_SID1", Program.BuildSingleInstanceName("SID1", "   "));

			var dirA = Path.Combine(Path.GetTempPath(), "ProfileA");
			var dirATrailing = dirA + Path.DirectorySeparatorChar;
			var dirB = Path.Combine(Path.GetTempPath(), "ProfileB");

			var nameA = Program.BuildSingleInstanceName("SID1", dirA);
			var nameATrailing = Program.BuildSingleInstanceName("SID1", dirATrailing.ToLowerInvariant());
			var nameB = Program.BuildSingleInstanceName("SID1", dirB);

			Assert.StartsWith("MediaPlayer_SID1_", nameA, StringComparison.Ordinal);
			Assert.Equal(nameA, nameATrailing);
			Assert.NotEqual(nameA, nameB);
			Assert.NotEqual("MediaPlayer_SID1", nameA);
		}

		[Fact]
		public void KeyboardShortcutsDialog_RendersAllGroupsAndShortcutsWithAccessibleContrast()
		{
			StaTestHelper.Run(() =>
			{
				foreach (var theme in Enum.GetValues<UITheme>())
				{
					var colors = ThemeManager.GetThemeColors(theme);
					using var dialog = MainForm.CreateKeyboardShortcutsDialog(colors);
					var list = Assert.IsAssignableFrom<ListView>(Assert.Single(dialog.Controls.OfType<ListView>()));
					Assert.False(list.ShowGroups);
					Assert.False(string.IsNullOrWhiteSpace(list.AccessibleName));

					var expectedGroups = MainForm.KeyboardShortcuts.Select(s => s.Group).Distinct().Count();
					Assert.Equal(expectedGroups + MainForm.KeyboardShortcuts.Count, list.Items.Count);
					foreach (ListViewItem item in list.Items)
					{
						Assert.True(ThemeManager.ContrastRatio(item.ForeColor, item.BackColor) >= 4.5,
							$"Item '{item.Text}' in theme {theme} failed 4.5:1 contrast ({ThemeManager.ContrastRatio(item.ForeColor, item.BackColor):F2}:1).");
					}

					var borderColor = WindowTheming.GetInputBorderColor(colors);
					Assert.True(ThemeManager.ContrastRatio(borderColor, colors.InputBackground) >= 3.0,
						$"Input border color in theme {theme} failed WCAG 1.4.11 3.0:1 contrast.");
				}
			});
		}

		[Fact]
		public async Task MediaScanner_MissingFfmpeg_RaisesEventOnceAcrossMultipleFiles()
		{
			var isolatedProfile = Path.Combine(Path.GetTempPath(), $"ScannerMissingFfmpeg_{Guid.NewGuid():N}");
			var mediaDir = Path.Combine(isolatedProfile, "media");
			Directory.CreateDirectory(mediaDir);
			try
			{
				var f1 = Path.Combine(mediaDir, "clip1.mp4");
				var f2 = Path.Combine(mediaDir, "clip2.mp4");
				await File.WriteAllBytesAsync(f1, new byte[] { 0x00, 0x00, 0x00, 0x18 });
				await File.WriteAllBytesAsync(f2, new byte[] { 0x00, 0x00, 0x00, 0x18 });

				using var _ = AppPaths.OverrideDataDirectoryForTests(isolatedProfile);
				var notifications = 0;
				using var scanner = new MediaScanner(null, (_, _) => throw new FileNotFoundException("ffprobe not found"));
				scanner.FfmpegMissing += () => System.Threading.Interlocked.Increment(ref notifications);

				var results = await scanner.ScanFilesAsync(new[] { f1, f2 }, progress: null, System.Threading.CancellationToken.None);
				Assert.Equal(2, results.Count);
				Assert.All(results, r => Assert.True(r.ProbingError));
				Assert.Equal(1, notifications);
			}
			finally
			{
				PersistentDiskDatabase.CloseAllForCacheDirectory(Path.Combine(isolatedProfile, "DiskCache"));
				Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
				try { Directory.Delete(isolatedProfile, recursive: true); } catch { }
			}
		}

		[Fact]
		public void MainForm_AllInteractiveControlsHaveAccessibleNames_AndFfmpegNoticeDismisses()
		{
			var isolatedProfile = Path.Combine(Path.GetTempPath(), $"MainFormA11y_{Guid.NewGuid():N}");
			Directory.CreateDirectory(isolatedProfile);
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(isolatedProfile);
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
							System.Threading.Thread.Sleep(50);
						}

						Assert.True(form.IsReady, "MainForm did not become ready.");

						var interactive = EnumerateControls(form)
							.Where(c => c is Button or TransportButton or TrackBar or ListView or TextBox or ComboBox or ProgressBar or MenuStrip or StatusStrip)
							.ToList();
						Assert.NotEmpty(interactive);
						Assert.All(interactive, ctrl =>
							Assert.False(string.IsNullOrWhiteSpace(ctrl.AccessibleName),
								$"MainForm control {ctrl.GetType().Name} ('{ctrl.Text}') is missing AccessibleName."));

						// Verify all v1.2 face-analysis menu items exist, have labels, and opt-in toggles default OFF.
						var menuItems = EnumerateMenuItems(form).ToList();
						var requiredMenuTexts = new[]
						{
							"Enable Face Detection",
							"Estimate Age and Gender",
							"Estimate Race / Ethnicity",
							"Auto-Scan Added Videos for Faces",
							"Link Face Subjects Across Videos",
							"Scan Playlist for Faces",
							"Manage Face Subjects",
							"Clear Face Data"
						};
						foreach (var expectedText in requiredMenuTexts)
						{
							var match = menuItems.FirstOrDefault(m =>
								m.Text != null && m.Text.Replace("&", string.Empty, StringComparison.Ordinal)
									.Contains(expectedText, StringComparison.OrdinalIgnoreCase));
							Assert.NotNull(match);
							Assert.False(string.IsNullOrWhiteSpace(match!.Text));
						}

						foreach (var optInToggle in new[]
						{
							"Enable Face Detection",
							"Estimate Age and Gender",
							"Estimate Race / Ethnicity",
							"Auto-Scan Added Videos for Faces",
							"Link Face Subjects Across Videos"
						})
						{
							var item = menuItems.First(m =>
								m.Text != null && m.Text.Replace("&", string.Empty, StringComparison.Ordinal)
									.Contains(optInToggle, StringComparison.OrdinalIgnoreCase));
							Assert.False(item.Checked, $"Opt-in toggle '{optInToggle}' must default to off.");
						}

						// Verify dismissible FFmpeg notice lifecycle.
						Assert.False(form.IsFfmpegNoticeVisible);
						form.ShowFfmpegMissingNotice();
						Assert.True(form.IsFfmpegNoticeVisible);
						form.DismissFfmpegMissingNotice();
						Assert.False(form.IsFfmpegNoticeVisible);
						// Re-triggering after user dismissal must stay dismissed.
						form.ShowFfmpegMissingNotice();
						Assert.False(form.IsFfmpegNoticeVisible);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
					}
				}, TimeSpan.FromSeconds(90));
			}
			finally
			{
				PersistentDiskDatabase.CloseAllForCacheDirectory(Path.Combine(isolatedProfile, "DiskCache"));
				Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
				try { Directory.Delete(isolatedProfile, recursive: true); } catch { }
			}
		}

		[Fact]
		public void PlaylistInMemorySortIndexAndFilter_ScaleCleanlyOn25000Items()
		{
			const int count = 25_000;
			var items = new List<VideoFileInfo>(count);
			for (int i = 0; i < count; i++)
			{
				items.Add(new VideoFileInfo
				{
					FilePath = $@"C:\Library\Sub{i / 500}\clip_{i:D5}.mp4",
					Filename = $"clip_{i:D5}.mp4",
					Extension = ".mp4",
					Directory = $@"C:\Library\Sub{i / 500}",
					DurationMs = (i % 600) * 1000L,
					VideoCodec = (i % 3) switch { 0 => "h264", 1 => "hevc", _ => "vp9" },
					Width = i % 2 == 0 ? 1920 : 1280,
					Height = i % 2 == 0 ? 1080 : 720
				});
			}

			var stack = new PlaylistSortStack();
			stack.SetLevel(1, "videoCodec", SortOrder.Ascending);
			stack.SetLevel(2, "duration", SortOrder.Descending);
			var sorted = stack.Apply(items, extended: false);

			var pathIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			PlaylistPathIndex.Rebuild(sorted, pathIndex);
			Assert.Equal(count, pathIndex.Count);
			Assert.True(PlaylistPathIndex.TryGetIndex(pathIndex, sorted[count - 1].FilePath, out var lastIdx));
			Assert.Equal(count - 1, lastIdx);

			var filtered = sorted.Where(f => PlaylistColumns.MatchesFilter(f, "codec:hevc", PlaylistFilterField.All)).ToList();
			Assert.Equal(count / 3, filtered.Count);
		}

		[Fact]
		[Trait("Category", "Scale")]
		public void PlaylistListView_RefreshPlaylistViewAsync_ScalesCleanlyOn25000Items()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_scale25k_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					const int count = 25_000;
					var items = new List<VideoFileInfo>(count);
					for (int i = 0; i < count; i++)
					{
						items.Add(new VideoFileInfo
						{
							FilePath = $@"C:\Library\Sub{i / 500}\clip_{i:D5}.mp4",
							Filename = $"clip_{i:D5}.mp4",
							Extension = ".mp4",
							Directory = $@"C:\Library\Sub{i / 500}",
							DurationMs = (i % 600) * 1000L,
							VideoCodec = (i % 3) switch { 0 => "h264", 1 => "hevc", _ => "vp9" },
							Width = 1920,
							Height = 1080
						});
					}

					// Exercise real PlaylistDatabase batch upsert + real PlaylistListView RefreshPlaylistViewAsync.
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					var dbSw = System.Diagnostics.Stopwatch.StartNew();
					var (succeeded, failed) = db.UpsertFilesAsync(items).GetAwaiter().GetResult();
					dbSw.Stop();
					Assert.Equal(count, succeeded);
					Assert.Equal(0, failed);

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					var uiSw = System.Diagnostics.Stopwatch.StartNew();
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true), TimeSpan.FromSeconds(45));
					uiSw.Stop();

					Assert.Equal(count, form.PlaylistViewForTests.Items.Count);
					Assert.True(uiSw.Elapsed < TimeSpan.FromSeconds(30),
						$"RefreshPlaylistViewAsync for {count} items took {uiSw.Elapsed.TotalSeconds:F2}s (limit 30s).");
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			}, TimeSpan.FromSeconds(60));
		}

		[Fact]
		public void ManageFaceSubjectsForm_AllInteractiveControlsHaveAccessibleNamesAndContrast()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"ManageSubjectsA11y_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var dbPath = Path.Combine(tempDir, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				StaTestHelper.Run(() =>
				{
					foreach (var theme in new[] { UITheme.ModernDark, UITheme.LightMinimal })
					{
						var colors = ThemeManager.GetThemeColors(theme);
						using var form = new ManageFaceSubjectsForm(db, colors);
						Assert.False(string.IsNullOrWhiteSpace(form.AccessibleName));
						var interactive = EnumerateControls(form)
							.Where(c => c is Button or TextBox or ListView or Label)
							.ToList();
						Assert.NotEmpty(interactive);
						Assert.All(interactive, ctrl =>
							Assert.False(string.IsNullOrWhiteSpace(ctrl.AccessibleName),
								$"ManageFaceSubjectsForm control {ctrl.GetType().Name} ('{ctrl.Text}') is missing AccessibleName."));

						foreach (var btn in new[] { form.RenameButton, form.MergeButton, form.CloseButton })
						{
							Assert.True(ThemeManager.ContrastRatio(btn.ForeColor, btn.BackColor) >= 4.5,
								$"Button '{btn.Text}' in theme {theme} failed 4.5:1 contrast.");
						}
					}
				});
			}
			finally
			{
				Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		private static IEnumerable<ToolStripMenuItem> EnumerateMenuItems(Form form)
		{
			foreach (var strip in EnumerateControls(form).OfType<MenuStrip>())
			{
				foreach (ToolStripItem item in strip.Items)
				{
					foreach (var menu in FlattenMenuItems(item))
					{
						yield return menu;
					}
				}
			}
		}

		private static IEnumerable<ToolStripMenuItem> FlattenMenuItems(ToolStripItem item)
		{
			if (item is ToolStripMenuItem menu)
			{
				yield return menu;
				foreach (ToolStripItem child in menu.DropDownItems)
				{
					foreach (var sub in FlattenMenuItems(child))
					{
						yield return sub;
					}
				}
			}
		}

		private static IEnumerable<Control> EnumerateControls(Control root)
		{
			foreach (Control child in root.Controls)
			{
				yield return child;
				foreach (var nested in EnumerateControls(child))
				{
					yield return nested;
				}
			}
		}
	}
}
