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
		public void KeyboardShortcuts_ListsAllDocumentedShortcutsWithoutDuplicates()
		{
			var shortcuts = MainForm.KeyboardShortcuts;
			Assert.Equal(19, shortcuts.Count);
			Assert.All(shortcuts, s =>
			{
				Assert.False(string.IsNullOrWhiteSpace(s.Group));
				Assert.False(string.IsNullOrWhiteSpace(s.Keys));
				Assert.False(string.IsNullOrWhiteSpace(s.Action));
			});
			Assert.Contains(shortcuts, s => s.Keys == "Ctrl+F");
			Assert.Contains(shortcuts, s => s.Keys.Contains("F11", StringComparison.Ordinal));
			Assert.Contains(shortcuts, s => s.Keys == "Esc");
			Assert.Contains(shortcuts, s => s.Keys == "F1");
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
		public void PlaylistOperations_ScaleCleanlyOn25000Items()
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
