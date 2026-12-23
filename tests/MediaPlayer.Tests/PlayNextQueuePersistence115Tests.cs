using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PlayNextQueuePersistence115Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_pnpersist_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
		}

		[Fact]
		public void PlayNextQueue_SanitizeLoadMoveUpDownAndBoundaries()
		{
			Assert.Empty(PlayNextQueue.SanitizeEntries(null));
			var sanitized = PlayNextQueue.SanitizeEntries(new[]
			{
				"  ",
				null!,
				"  C:\\v\\beta.mp4  ",
				"c:\\v\\BETA.MP4",
				"C:\\v\\gamma.mp4",
				"C:\\v\\delta.mp4"
			});
			Assert.Equal(new[] { @"C:\v\beta.mp4", @"C:\v\gamma.mp4", @"C:\v\delta.mp4" }, sanitized);

			var q = new PlayNextQueue();
			q.Load(sanitized);
			Assert.Equal(sanitized, q.Snapshot());

			Assert.False(q.MoveUp(0));
			Assert.False(q.MoveDown(2));
			Assert.False(q.TryMove(-1, 1));
			Assert.False(q.TryMove(0, 3));
			Assert.False(q.TryMove(1, 1));

			Assert.True(q.MoveDown(0));
			Assert.Equal(new[] { @"C:\v\gamma.mp4", @"C:\v\beta.mp4", @"C:\v\delta.mp4" }, q.Snapshot());

			Assert.True(q.MoveUp(2));
			Assert.Equal(new[] { @"C:\v\gamma.mp4", @"C:\v\delta.mp4", @"C:\v\beta.mp4" }, q.Snapshot());

			Assert.True(q.TryMove(1, 0));
			Assert.Equal(new[] { @"C:\v\delta.mp4", @"C:\v\gamma.mp4", @"C:\v\beta.mp4" }, q.Snapshot());

			q.Load(null);
			Assert.Equal(0, q.Count);
		}

		[Fact]
		public void UserSettings_PlayNextQueue_SanitizesAndRoundTripsJson()
		{
			var dir = CreateTempDir("settings");
			try
			{
				var path = Path.Combine(dir, "settings.json");
				File.WriteAllText(path, """
					{
						"SettingsVersion": "11",
						"PlayNextQueue": ["  ", "  C:\\v\\delta.mp4  ", "c:\\v\\DELTA.MP4", "C:\\v\\gamma.mp4", "C:\\v\\beta.mp4"]
					}
					""");
				var loaded = UserSettings.LoadFromPath(path);
				Assert.Equal(new[] { @"C:\v\delta.mp4", @"C:\v\gamma.mp4", @"C:\v\beta.mp4" }, loaded.PlayNextQueue);

				var nullPath = Path.Combine(dir, "settings_null.json");
				File.WriteAllText(nullPath, """{"SettingsVersion":"11","PlayNextQueue":null}""");
				var loadedNull = UserSettings.LoadFromPath(nullPath);
				Assert.NotNull(loadedNull.PlayNextQueue);
				Assert.Empty(loadedNull.PlayNextQueue);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void ManagePlayNextQueueForm_KeyboardReorderDeleteButtonsAndThemes()
		{
			StaTestHelper.Run(() =>
			{
				var entries = new List<(string FilePath, string DisplayName)>
				{
					(@"C:\v\beta.mp4", "beta.mp4"),
					(@"C:\v\gamma.mp4", "gamma.mp4"),
					(@"C:\v\delta.mp4", "delta.mp4")
				};

				using var dlg = new ManagePlayNextQueueForm(
					() => entries,
					(from, to) =>
					{
						var item = entries[from];
						entries.RemoveAt(from);
						entries.Insert(to, item);
						return true;
					},
					idx =>
					{
						if (idx < 0 || idx >= entries.Count) return false;
						entries.RemoveAt(idx);
						return true;
					},
					() => entries.Clear(),
					_ => System.Threading.Tasks.Task.CompletedTask,
					ThemeManager.GetThemeColors(UITheme.ModernDark));

				dlg.Show();
				Application.DoEvents();

				Assert.Equal(3, dlg.QueueListForTests.Items.Count);
				Assert.Equal(0, dlg.QueueListForTests.SelectedIndex);
				Assert.False(dlg.MoveUpButtonForTests.Enabled);
				Assert.True(dlg.MoveDownButtonForTests.Enabled);
				Assert.Contains("3 queued files", dlg.StatusLabelForTests.Text, StringComparison.Ordinal);
				Assert.Equal(dlg.StatusLabelForTests.Text, dlg.StatusLabelForTests.AccessibleName);

				// Select delta (2) and press Alt+Up twice -> position 0.
				dlg.QueueListForTests.SelectedIndex = 2;
				Assert.True(dlg.SimulateProcessCmdKeyForTests(Keys.Alt | Keys.Up));
				Assert.True(dlg.SimulateProcessCmdKeyForTests(Keys.Alt | Keys.Up));
				Assert.Equal(new[] { "delta.mp4", "beta.mp4", "gamma.mp4" }, entries.Select(e => e.DisplayName).ToArray());
				Assert.Contains("delta.mp4", dlg.StatusLabelForTests.Text, StringComparison.Ordinal);
				Assert.Equal(dlg.StatusLabelForTests.Text, dlg.StatusLabelForTests.AccessibleName);

				// Move delta back down via Ctrl+Down, then back up via MoveUp button.
				Assert.True(dlg.SimulateProcessCmdKeyForTests(Keys.Control | Keys.Down));
				Assert.Equal(new[] { "beta.mp4", "delta.mp4", "gamma.mp4" }, entries.Select(e => e.DisplayName).ToArray());
				dlg.MoveUpButtonForTests.PerformClick();
				Assert.Equal(new[] { "delta.mp4", "beta.mp4", "gamma.mp4" }, entries.Select(e => e.DisplayName).ToArray());

				// Delete middle item (beta) with Delete key when list is focused.
				dlg.QueueListForTests.SelectedIndex = 1;
				dlg.QueueListForTests.Focus();
				Assert.True(dlg.SimulateProcessCmdKeyForTests(Keys.Delete));
				Assert.Equal(new[] { "delta.mp4", "gamma.mp4" }, entries.Select(e => e.DisplayName).ToArray());
				Assert.Contains("Removed beta.mp4", dlg.StatusLabelForTests.Text, StringComparison.Ordinal);

				// Apply every theme + forced High Contrast.
				foreach (UITheme theme in Enum.GetValues(typeof(UITheme)))
				{
					var expected = ThemeManager.GetThemeColors(theme);
					dlg.ApplyTheme(expected);
					Assert.Equal(expected.Background, dlg.ActiveThemeForTests.Background);
				}
				using (var hc = new ForcedHighContrastScope(true))
				{
					dlg.ApplyTheme(ThemeManager.GetThemeColors(UITheme.ModernDark));
					Assert.True(dlg.ActiveThemeForTests.IsHighContrast);
				}

				// Clear all updates button state and empty status.
				dlg.ClearButtonForTests.PerformClick();
				Assert.Empty(entries);
				Assert.False(dlg.ClearButtonForTests.Enabled);
				Assert.False(dlg.PlayButtonForTests.Enabled);
				Assert.False(dlg.RemoveButtonForTests.Enabled);
				dlg.Close();
			});
		}

		[Fact]
		public void MainForm_ReorderedQueue_PersistsAcrossRestartAndPrunesDeletedFiles()
		{
			var dir = CreateTempDir("restart");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				var dbPath = AppPaths.PlaylistDatabasePath;
				var files = new[] { "alpha.mp4", "beta.mp4", "gamma.mp4", "delta.mp4" }
					.Select(name =>
					{
						var p = Path.Combine(dir, name);
						File.WriteAllBytes(p, new byte[64]);
						return new VideoFileInfo { FilePath = p, Filename = name, Directory = dir, DurationMs = 10_000 };
					})
					.ToList();

				using (var seedDb = new PlaylistDatabase(dbPath))
				{
					StaTestHelper.Run(() => StaTestHelper.WaitPumping(seedDb.UpsertFilesAsync(files)));
				}

				StaTestHelper.Run(() =>
				{
					// Session 1: Queue beta, gamma, delta; reorder via ManagePlayNextQueueForm keyboard to delta, gamma, beta; save settings.
					var expectedOrder = new[] { files[3].FilePath, files[2].FilePath, files[1].FilePath };
					using (var db1 = new PlaylistDatabase(dbPath))
					{
						using var backend1 = new FakePlaybackBackend();
						using var form1 = new MainForm { SkipFileExistenceCheckForTests = false };
						form1.InitializeForTestsWithBackend(backend1);
						form1.AttachPlaylistDatabaseForTests(db1);
						form1.Show();
						Application.DoEvents();
						StaTestHelper.WaitPumping(form1.RestoreSavedPlaylistForTestsAsync(db1));

						for (int i = 1; i <= 3; i++)
						{
							form1.PlaylistViewForTests.SelectedIndices.Clear();
							form1.PlaylistViewForTests.Items[i].Selected = true;
							Assert.Equal(1, form1.QueueSelectedToPlayNextForTests());
						}

						using (var dlg = form1.CreateManagePlayNextQueueFormForTests())
						{
							dlg.Show();
							Application.DoEvents();
							// [beta, gamma, delta] -> move delta (2) up twice -> [delta, beta, gamma]
							dlg.QueueListForTests.SelectedIndex = 2;
							Assert.True(dlg.SimulateProcessCmdKeyForTests(Keys.Alt | Keys.Up));
							Assert.True(dlg.SimulateProcessCmdKeyForTests(Keys.Alt | Keys.Up));
							// move gamma (2) up once -> [delta, gamma, beta]
							dlg.QueueListForTests.SelectedIndex = 2;
							Assert.True(dlg.SimulateProcessCmdKeyForTests(Keys.Alt | Keys.Up));
							dlg.Close();
						}

						Assert.Equal(expectedOrder, form1.PlayNextQueueSnapshotForTests);
						form1.BuildUserSettingsSnapshotForTests().Save();
						form1.Close();
						Application.DoEvents();
					}

					// Session 2: Fresh MainForm loads saved settings and restores playlist; queue plays in exact reordered sequence.
					var loadedSettings = UserSettings.Load();
					Assert.Equal(expectedOrder, loadedSettings.PlayNextQueue);

					using (var db2 = new PlaylistDatabase(dbPath))
					{
						using var backend2 = new FakePlaybackBackend();
						using var form2 = new MainForm { SkipFileExistenceCheckForTests = false };
						form2.InitializeForTestsWithBackend(backend2);
						form2.ApplyUserSettingsForTests(loadedSettings);
						form2.AttachPlaylistDatabaseForTests(db2);
						form2.Show();
						Application.DoEvents();
						StaTestHelper.WaitPumping(form2.RestoreSavedPlaylistForTestsAsync(db2));

						Assert.Equal(expectedOrder, form2.PlayNextQueueSnapshotForTests);
						StaTestHelper.WaitPumping(form2.PlayNextForTestsAsync());
						StaTestHelper.WaitPumping(form2.PlayNextForTestsAsync());
						StaTestHelper.WaitPumping(form2.PlayNextForTestsAsync());
						Assert.Equal(expectedOrder, backend2.PlayedFiles.TakeLast(3).ToArray());
						Assert.Empty(form2.PlayNextQueueSnapshotForTests);
						Assert.Empty(form2.BuildUserSettingsSnapshotForTests().PlayNextQueue);

						// Re-save [delta, gamma, beta], delete gamma.mp4 from disk, restart Session 3 -> prunes gamma and plays [delta, beta].
						Assert.False(form2.MovePlayNextQueueEntryForTests(0, 0));
						for (int i = 3; i >= 1; i--)
						{
							form2.PlaylistViewForTests.SelectedIndices.Clear();
							form2.PlaylistViewForTests.Items[i].Selected = true;
							Assert.Equal(1, form2.QueueSelectedToPlayNextForTests());
						}
						form2.BuildUserSettingsSnapshotForTests().Save();
						form2.Close();
						Application.DoEvents();
					}

					File.Delete(files[2].FilePath);
					var settings3 = UserSettings.Load();
					using (var db3 = new PlaylistDatabase(dbPath))
					{
						using var backend3 = new FakePlaybackBackend();
						using var form3 = new MainForm { SkipFileExistenceCheckForTests = false };
						form3.InitializeForTestsWithBackend(backend3);
						form3.ApplyUserSettingsForTests(settings3);
						form3.AttachPlaylistDatabaseForTests(db3);
						form3.Show();
						Application.DoEvents();
						StaTestHelper.WaitPumping(form3.RestoreSavedPlaylistForTestsAsync(db3));

						Assert.Equal(new[] { files[3].FilePath, files[1].FilePath }, form3.PlayNextQueueSnapshotForTests);
						Assert.True(form3.RemovePlayNextQueueEntryAtForTests(0));
						Assert.Equal(new[] { files[1].FilePath }, form3.PlayNextQueueSnapshotForTests);
						form3.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		private sealed class ForcedHighContrastScope : IDisposable
		{
			private readonly string? _prev;
			public ForcedHighContrastScope(bool enabled)
			{
				_prev = Environment.GetEnvironmentVariable("MEDIAPLAYER_FORCE_HIGH_CONTRAST");
				Environment.SetEnvironmentVariable("MEDIAPLAYER_FORCE_HIGH_CONTRAST", enabled ? "1" : null);
			}
			public void Dispose()
			{
				Environment.SetEnvironmentVariable("MEDIAPLAYER_FORCE_HIGH_CONTRAST", _prev);
			}
		}
	}
}
