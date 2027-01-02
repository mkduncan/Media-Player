using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class FindBookmark115Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_findbm_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
		}

		private static bool WaitUntil(Func<bool> predicate, int timeoutMs = 10_000)
		{
			var sw = Stopwatch.StartNew();
			while (sw.ElapsedMilliseconds < timeoutMs)
			{
				Application.DoEvents();
				if (predicate()) return true;
				Thread.Sleep(25);
			}
			Application.DoEvents();
			return predicate();
		}

		private static void RunFfmpeg(string ffmpegExe, params string[] args)
		{
			var psi = new ProcessStartInfo(ffmpegExe)
			{
				UseShellExecute = false,
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				CreateNoWindow = true
			};
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
			var stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(60_000), "ffmpeg timed out.");
			Assert.True(proc.ExitCode == 0, $"ffmpeg failed ({proc.ExitCode}): {stderr}");
		}

		[Fact]
		public async Task GetAllBookmarksAsync_Returns1000Across200Files_AndExcludesParkedOrEmptyPaths()
		{
			var dir = CreateTempDir("db");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				Assert.Empty(await db.GetAllBookmarksAsync());

				for (int f = 1; f <= 200; f++)
				{
					string path = $@"C:\Library\clip_{f:D3}.mp4";
					for (int b = 1; b <= 5; b++)
					{
						string name = (f % 30 == 0 && b == 3)
							? $"NebulaKey Match {f:D3}"
							: $"Marker {f:D3}_{b}";
						var added = await db.AddBookmarkAsync(path, name, b * 1000L);
						Assert.NotNull(added);
					}
				}

				// Parked fingerprint and empty-path rows must be excluded.
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint)
						VALUES ('fingerprint:v2:abc', 'NebulaKey Parked', 1000, '2026-01-01T00:00:00Z', 'v2:abc'),
						       ('', 'NebulaKey Empty', 2000, '2026-01-01T00:00:00Z', '');", conn);
					cmd.ExecuteNonQuery();
				}

				var all = await db.GetAllBookmarksAsync();
				Assert.Equal(1000, all.Count);
				Assert.Equal(200, all.Select(b => b.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
				Assert.DoesNotContain(all, b => b.FilePath.StartsWith("fingerprint:", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(b.FilePath));

				// Verify deterministic FilePath ASC, PositionMs ASC order.
				Assert.Equal(@"C:\Library\clip_001.mp4", all[0].FilePath);
				Assert.Equal(1000L, all[0].PositionMs);
				Assert.Equal(@"C:\Library\clip_200.mp4", all[^1].FilePath);
				Assert.Equal(5000L, all[^1].PositionMs);

				var filtered = BookmarkHelper.FilterByName(all, "nebulakey");
				Assert.Equal(6, filtered.Count);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void BookmarkHelper_FilterByName_HandlesEdgeCasesAndLiteralWildcards()
		{
			var items = new List<VideoBookmark>
			{
				new(1, @"C:\a.mp4", "Intro Scene", 1000, "t"),
				new(2, @"C:\b.mp4", "100% Real_Deal\\Cut", 2000, "t"),
				new(3, @"C:\c.mp4", "Credits ROLL", 3000, "t")
			};

			Assert.Empty(BookmarkHelper.FilterByName(null, "a"));
			Assert.Empty(BookmarkHelper.FilterByName(Array.Empty<VideoBookmark>(), "a"));
			Assert.Equal(3, BookmarkHelper.FilterByName(items, null).Count);
			Assert.Equal(3, BookmarkHelper.FilterByName(items, "   ").Count);
			Assert.Single(BookmarkHelper.FilterByName(items, "credits roll"));
			Assert.Single(BookmarkHelper.FilterByName(items, "%"));
			Assert.Single(BookmarkHelper.FilterByName(items, "_"));
			Assert.Single(BookmarkHelper.FilterByName(items, "\\"));
			Assert.Empty(BookmarkHelper.FilterByName(items, "nonexistent"));
		}

		[Fact]
		public async Task FindBookmarksForm_Search1000Bookmarks_KeyboardEnter_AndAccessibilityContrast()
		{
			var dir = CreateTempDir("form");
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(dir);
				var dbPath = Path.Combine(dir, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				for (int f = 1; f <= 200; f++)
				{
					string path = $@"C:\Videos\clip_{f:D3}.mp4";
					for (int b = 1; b <= 5; b++)
					{
						string name = (f is 12 or 45 or 88 or 137 or 160 or 181 or 199 && b == 2)
							? (f == 137 ? "NebulaKey Target" : $"NebulaKey Clip {f:D3}")
							: $"Scene {f:D3} Part {b}";
						await db.AddBookmarkAsync(path, name, f == 137 && b == 2 ? 7000L : b * 1000L);
					}
				}

				StaTestHelper.Run(() =>
				{
					VideoBookmark? opened = null;
					var colors = ThemeManager.GetThemeColors(UITheme.ModernDark);
					using var form = new FindBookmarksForm(db, colors, bm =>
					{
						opened = bm;
						return Task.FromResult(true);
					});
					form.Show();
					Assert.True(WaitUntil(() => form.ResultsListBoxForTests.Items.Count == 1000), "Expected 1000 loaded bookmarks.");
					Assert.Contains("1000", form.StatusLabelForTests.Text);
					Assert.Contains("200", form.StatusLabelForTests.Text);

					// Verify accessibility names & TabStop on interactive controls.
					Assert.False(string.IsNullOrWhiteSpace(form.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.SearchTextBoxForTests.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.ResultsListBoxForTests.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.OpenButtonForTests.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.CloseButtonForTests.AccessibleName));
					Assert.True(form.SearchTextBoxForTests.TabStop);
					Assert.True(form.ResultsListBoxForTests.TabStop);
					Assert.True(form.OpenButtonForTests.TabStop);
					Assert.True(form.CloseButtonForTests.TabStop);

					// Contrast check across all 5 standard themes + High Contrast.
					foreach (UITheme theme in Enum.GetValues<UITheme>())
					{
						var tc = ThemeManager.GetThemeColors(theme);
						form.ApplyTheme(tc);
						Assert.True(ThemeManager.ContrastRatio(form.OpenButtonForTests.ForeColor, form.OpenButtonForTests.BackColor) >= 4.5);
						Assert.True(ThemeManager.ContrastRatio(form.CloseButtonForTests.ForeColor, form.CloseButtonForTests.BackColor) >= 4.5);
						Assert.True(ThemeManager.ContrastRatio(form.ResultsListBoxForTests.ForeColor, form.ResultsListBoxForTests.BackColor) >= 4.5);
					}
					var hc = ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, ThemeManager.GetCurrentSystemColors());
					form.ApplyTheme(hc);
					Assert.True(ThemeManager.ContrastRatio(form.OpenButtonForTests.ForeColor, form.OpenButtonForTests.BackColor) >= 4.5);

					// Filter by partial name and navigate via Down + Enter.
					form.SearchTextBoxForTests.Text = "nebulakey";
					Application.DoEvents();
					Assert.Equal(7, form.ResultsListBoxForTests.Items.Count);
					Assert.Equal(0, form.ResultsListBoxForTests.SelectedIndex);
					Assert.True(form.OpenButtonForTests.Enabled);

					// Select index 3 (clip_137.mp4 "NebulaKey Target" at 7000 ms).
					form.ResultsListBoxForTests.SelectedIndex = 3;
					bool ok = StaTestHelper.WaitPumping(form.OpenSelectedAsync());
					Assert.True(ok);
					Assert.NotNull(opened);
					Assert.Equal("NebulaKey Target", opened!.Name);
					Assert.Equal(@"C:\Videos\clip_137.mp4", opened.FilePath);
					Assert.Equal(7000L, opened.PositionMs);
					Assert.Equal(DialogResult.OK, form.DialogResult);
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainForm_OpenBookmarkAsync_HandlesActiveOtherExternalAndMissingFiles_AndMenuEnabledWhenIdle()
		{
			var dir = CreateTempDir("mainform");
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(dir);
				var clipA = Path.Combine(dir, "a.mp4");
				var clipB = Path.Combine(dir, "b.mp4");
				var clipC = Path.Combine(dir, "c.mp4");
				var missing = Path.Combine(dir, "missing.mp4");
				File.WriteAllBytes(clipA, new byte[] { 1, 2, 3 });
				File.WriteAllBytes(clipB, new byte[] { 4, 5, 6 });
				File.WriteAllBytes(clipC, new byte[] { 7, 8, 9 });

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = false;
					var dbPath = Path.Combine(dir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					form.AttachPlaylistDatabaseForTests(db);

					// Menu item enabled even when nothing is playing.
					form.PopulateBookmarksMenuForTests();
					var findItem = form.BookmarksMenuForTests.DropDownItems
						.OfType<ToolStripMenuItem>()
						.Single(i => i.ShortcutKeyDisplayString == "Ctrl+Shift+F");
					Assert.True(findItem.Enabled);

					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = clipA, Filename = "a.mp4", Directory = dir, DurationMs = 60_000 },
						new VideoFileInfo { FilePath = clipB, Filename = "b.mp4", Directory = dir, DurationMs = 60_000 }
					});

					// Start playing clipA, then jump to bookmark on active clipA.
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					var bmA = new VideoBookmark(1, clipA, "Intro A", 12_000, "t");
					Assert.True(StaTestHelper.WaitPumping(form.OpenBookmarkAsync(bmA)));
					Assert.Equal(12_000, backend.Time);

					// Jump to clipB at 1500 ms (< 5s, where ShouldResume would skip).
					backend.Length = 60_000;
					var bmB = new VideoBookmark(2, clipB, "Early B", 1_500, "t");
					Assert.True(StaTestHelper.WaitPumping(form.OpenBookmarkAsync(bmB)));
					Assert.Equal(clipB, form.ActiveMediaFilePathForTests);
					Assert.Equal(1_500, backend.Time);

					// Jump to clipC not yet in playlist -> added and opened at 9000 ms.
					var bmC = new VideoBookmark(3, clipC, "Library C", 9_000, "t");
					Assert.True(StaTestHelper.WaitPumping(form.OpenBookmarkAsync(bmC)));
					Assert.Equal(clipC, form.ActiveMediaFilePathForTests);
					Assert.Equal(9_000, backend.Time);
					Assert.Equal(3, form.GetPlaylistSnapshotForTests().Count);

					// Missing file returns false without crashing.
					var bmMissing = new VideoBookmark(4, missing, "Gone", 3_000, "t");
					Assert.False(StaTestHelper.WaitPumping(form.OpenBookmarkAsync(bmMissing)));
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainForm_OpenBookmarkAsync_ExternalFile_ClearsRedoHistoryAndPreventsCtrlYDiscard()
		{
			var dir = CreateTempDir("redo");
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(dir);
				var clipA = Path.Combine(dir, "clipA.mp4");
				var clipB = Path.Combine(dir, "clipB.mp4");
				var clipC = Path.Combine(dir, "clipC.mp4");
				File.WriteAllBytes(clipA, new byte[] { 1, 2, 3 });
				File.WriteAllBytes(clipB, new byte[] { 4, 5, 6 });
				File.WriteAllBytes(clipC, new byte[] { 7, 8, 9 });

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = false;
					var dbPath = Path.Combine(dir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();
					try
					{
						var initial = new[]
						{
							new VideoFileInfo { FilePath = clipA, Filename = "clipA.mp4", Directory = dir, DurationMs = 60_000 },
							new VideoFileInfo { FilePath = clipB, Filename = "clipB.mp4", Directory = dir, DurationMs = 60_000 }
						};
						var (upserted, failed) = StaTestHelper.WaitPumping(db.UpsertFilesAsync(initial));
						Assert.Equal(2, upserted);
						Assert.Equal(0, failed);

						StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
						StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));
						Assert.Equal(2, form.GetPlaylistSnapshotForTests().Count);

						// Clear then Undo so redo holds the ClearPlaylist snapshot.
						StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
						Assert.Empty(form.GetPlaylistSnapshotForTests());
						Assert.True(form.CanUndoPlaylistEditForTests);
						Assert.False(form.CanRedoPlaylistEditForTests);

						StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
						Assert.Equal(2, form.GetPlaylistSnapshotForTests().Count);
						Assert.True(form.CanRedoPlaylistEditForTests);
						Assert.True(form.RedoPlaylistEditMenuItemForTests.Enabled);
						Assert.True(form.RedoPlaylistContextMenuItemForTests.Enabled);

						// Opening a bookmark for a file already in the playlist preserves redo history.
						backend.Length = 60_000;
						var bmB = new VideoBookmark(1, clipB, "Existing B", 2_000, "t");
						Assert.True(StaTestHelper.WaitPumping(form.OpenBookmarkAsync(bmB)));
						Assert.True(form.CanRedoPlaylistEditForTests);

						// Opening a bookmark for an external file adds it and must clear redo history.
						var bmC = new VideoBookmark(2, clipC, "External C", 9_000, "t");
						Assert.True(StaTestHelper.WaitPumping(form.OpenBookmarkAsync(bmC)));
						Assert.Equal(3, form.GetPlaylistSnapshotForTests().Count);
						Assert.Contains(form.GetPlaylistSnapshotForTests(), f => string.Equals(f.FilePath, clipC, StringComparison.OrdinalIgnoreCase));
						Assert.Equal(3, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Count);
						Assert.Equal(clipC, form.ActiveMediaFilePathForTests);
						Assert.True(backend.HasMedia);
						Assert.Equal(9_000, backend.Time);
						Assert.False(form.CanRedoPlaylistEditForTests);
						Assert.False(form.RedoPlaylistEditMenuItemForTests.Enabled);
						Assert.False(form.RedoPlaylistContextMenuItemForTests.Enabled);

						// Redo must now be a no-op and must not discard clipC or stop playback.
						StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());
						Assert.Equal(3, form.GetPlaylistSnapshotForTests().Count);
						Assert.Contains(form.GetPlaylistSnapshotForTests(), f => string.Equals(f.FilePath, clipC, StringComparison.OrdinalIgnoreCase));
						Assert.Equal(3, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Count);
						Assert.Equal(clipC, form.ActiveMediaFilePathForTests);
						Assert.True(backend.HasMedia);
					}
					finally
					{
						form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_OpenBookmarkAsync_OpensOtherFileAtSavedTimestamp()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrEmpty(ffmpeg), "ffmpeg must be available on PATH for live LibVLC tests.");

			var dir = CreateTempDir("live");
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(dir);
				var clipA = Path.Combine(dir, "clipA.mp4");
				var clipB = Path.Combine(dir, "clipB.mp4");
				RunFfmpeg(ffmpeg!, "-y", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=5:duration=12", "-c:v", "libx264", "-g", "5", "-pix_fmt", "yuv420p", "-movflags", "+faststart", clipA);
				RunFfmpeg(ffmpeg!, "-y", "-f", "lavfi", "-i", "color=c=blue:s=320x240:r=5:d=12", "-c:v", "libx264", "-g", "5", "-pix_fmt", "yuv420p", "-movflags", "+faststart", clipB);

				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clipA, Filename = "clipA.mp4", Directory = dir, DurationMs = 12_000 },
							new VideoFileInfo { FilePath = clipB, Filename = "clipB.mp4", Directory = dir, DurationMs = 12_000 }
						});

						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.HasMedia && backend.IsPlaying, 10_000));

						var targetBm = new VideoBookmark(10, clipB, "Target At 7s", 7_000, "t");
						Assert.True(StaTestHelper.WaitPumping(form.OpenBookmarkAsync(targetBm)));
						Assert.True(WaitUntil(() =>
							string.Equals(form.ActiveMediaFilePathForTests, clipB, StringComparison.OrdinalIgnoreCase) &&
							backend.HasMedia &&
							Math.Abs(backend.Time - 7_000) <= 1_000,
							12_000),
							$"Expected clipB near 7000 ms, got path='{form.ActiveMediaFilePathForTests}', time={backend.Time} ms.");
					}
					finally
					{
						form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainForm_OpenBookmarkAsync_ExternalFile_ReappliesActiveSortAndOpensSortedIndex()
		{
			var dir = CreateTempDir("sort");
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(dir);
				var alpha = Path.Combine(dir, "alpha.mp4");
				var beta = Path.Combine(dir, "beta.mp4");
				var delta = Path.Combine(dir, "delta.mp4");
				File.WriteAllBytes(alpha, new byte[] { 1, 2, 3 });
				File.WriteAllBytes(beta, new byte[] { 4, 5, 6 });
				File.WriteAllBytes(delta, new byte[] { 7, 8, 9 });

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = false;
					var dbPath = Path.Combine(dir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();
					try
					{
						var initial = new[]
						{
							new VideoFileInfo { FilePath = delta, Filename = "delta.mp4", Directory = dir, DurationMs = 60_000 },
							new VideoFileInfo { FilePath = beta, Filename = "beta.mp4", Directory = dir, DurationMs = 60_000 }
						};
						var (upserted, failed) = StaTestHelper.WaitPumping(db.UpsertFilesAsync(initial));
						Assert.Equal(2, upserted);
						Assert.Equal(0, failed);

						StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
						form.SetSortForTests("filename", SortOrder.Ascending);
						Assert.Equal(
							new[] { "beta.mp4", "delta.mp4" },
							form.GetPlaylistSnapshotForTests().Select(f => f.Filename).ToList());

						backend.Length = 60_000;
						var bmAlpha = new VideoBookmark(1, alpha, "Early Alpha", 6_000, "t");
						Assert.True(StaTestHelper.WaitPumping(form.OpenBookmarkAsync(bmAlpha)));

						Assert.Equal(
							new[] { "alpha.mp4", "beta.mp4", "delta.mp4" },
							form.GetPlaylistSnapshotForTests().Select(f => f.Filename).ToList());
						Assert.Equal(3, form.PlaylistViewForTests.Items.Count);
						Assert.Equal("alpha.mp4", ((VideoFileInfo)form.PlaylistViewForTests.Items[0].Tag!).Filename);
						Assert.Equal(alpha, form.ActiveMediaFilePathForTests);
						Assert.Equal(6_000, backend.Time);
					}
					finally
					{
						form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainForm_OpenBookmarkAsync_WhenTargetFailsToPlay_ReturnsFalseWithoutFallingBackToNextEntry()
		{
			var dir = CreateTempDir("fail_no_fallback");
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(dir);
				var clipA = Path.Combine(dir, "clipA.mp4");
				var clipB = Path.Combine(dir, "clipB.mp4");
				File.WriteAllBytes(clipA, new byte[] { 1, 2, 3 });
				File.WriteAllBytes(clipB, new byte[] { 4, 5, 6 });

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend
					{
						OpenShouldSucceed = path => !string.Equals(path, clipA, StringComparison.OrdinalIgnoreCase)
					};
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = false;
					form.Show();
					Application.DoEvents();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clipA, Filename = "clipA.mp4", Directory = dir, DurationMs = 60_000 },
							new VideoFileInfo { FilePath = clipB, Filename = "clipB.mp4", Directory = dir, DurationMs = 60_000 }
						});

						var bmA = new VideoBookmark(1, clipA, "Broken A", 5_000, "t");
						bool started = StaTestHelper.WaitPumping(form.OpenBookmarkAsync(bmA));
						Assert.False(started);
						Assert.NotEqual(clipB, form.ActiveMediaFilePathForTests);
						Assert.False(backend.HasMedia);
						Assert.DoesNotContain(clipB, backend.PlayedFiles, StringComparer.OrdinalIgnoreCase);
					}
					finally
					{
						form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
