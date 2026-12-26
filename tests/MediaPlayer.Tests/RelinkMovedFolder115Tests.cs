using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class RelinkMovedFolder115Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_relink_{prefix}_{Guid.NewGuid():N}");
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

		[Fact]
		public void FolderRelinkPlanner_RewriteAndCandidateDetection_HandleBoundariesAndDriveMoves()
		{
			// Prefix boundary: C:\Vid must NOT match C:\Videos\clip.mp4.
			Assert.False(FolderRelinkPlanner.TryRewritePath(@"C:\Videos\clip.mp4", @"C:\Vid", @"D:\New", out _));
			// Non-local / UNC paths rejected.
			Assert.False(FolderRelinkPlanner.TryRewritePath(@"\\server\share\a.mp4", @"\\server\share", @"D:\New", out _));
			Assert.False(FolderRelinkPlanner.TryRewritePath(@"C:\Old\a.mp4", @"\\server\share", @"D:\New", out _));
			Assert.Null(FolderRelinkPlanner.NormalizeFolderRoot(@"\\server\share"));

			// Cross-drive rewrites.
			Assert.True(FolderRelinkPlanner.TryRewritePath(@"Z:\OldLib\Sub\a.mp4", @"Z:\OldLib", @"D:\NewLib", out var r1));
			Assert.Equal(@"D:\NewLib\Sub\a.mp4", r1);
			Assert.True(FolderRelinkPlanner.TryRewritePath(@"D:\clip.mp4", @"D:\", @"E:\Backup", out var r2));
			Assert.Equal(@"E:\Backup\clip.mp4", r2);
			Assert.True(FolderRelinkPlanner.TryRewritePath(@"C:\Old\sub\clip.mp4", @"C:\Old\", @"E:\", out var r3));
			Assert.Equal(@"E:\sub\clip.mp4", r3);

			// Drive-gone candidate collapsing: 500 missing files under Z:\OldLib\Sub0..Sub9 -> single Z:\OldLib candidate.
			var missing500 = Enumerable.Range(0, 500)
				.Select(i => $@"Z:\OldLib\Sub{i % 10}\clip_{i:D3}.mp4")
				.ToList();
			var cands = FolderRelinkPlanner.FindMissingFolderCandidates(
				missing500,
				fileExists: _ => false,
				directoryExists: _ => false);
			var single = Assert.Single(cands);
			Assert.Equal(@"Z:\OldLib", single.FolderPath);
			Assert.Equal(500, single.MissingFileCount);

			// Multiple missing folders under an existing parent sort descending by count.
			var multi = new List<string>();
			for (int i = 0; i < 200; i++) multi.Add($@"C:\Lib\FolderA\Sub{i % 4}\a_{i}.mp4");
			for (int i = 0; i < 100; i++) multi.Add($@"C:\Lib\FolderB\b_{i}.mp4");
			var existingDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\", @"C:\Lib" };
			var multiCands = FolderRelinkPlanner.FindMissingFolderCandidates(
				multi,
				fileExists: _ => false,
				directoryExists: d => existingDirs.Contains(d));
			Assert.Equal(2, multiCands.Count);
			Assert.Equal(@"C:\Lib\FolderA", multiCands[0].FolderPath);
			Assert.Equal(200, multiCands[0].MissingFileCount);
			Assert.Equal(@"C:\Lib\FolderB", multiCands[1].FolderPath);
			Assert.Equal(100, multiCands[1].MissingFileCount);

			// Wrong destination folder returns 0 mappings.
			var noMatches = FolderRelinkPlanner.BuildRelinkMappings(missing500, @"Z:\OldLib", @"D:\WrongPlace", fileExists: _ => false);
			Assert.Empty(noMatches);
		}

		[Trait("Category", "Program")]
		[Fact]
		public async Task RelinkMovedFolder_500FilesMovedAcrossFolders_RestoresEveryEntryBookmarkPositionAndTrackPref()
		{
			var root = CreateTempDir("500");
			try
			{
				var oldRoot = Path.Combine(root, "old_lib_500");
				var newRoot = Path.Combine(root, "relocated_500");
				Directory.CreateDirectory(oldRoot);

				var dbPath = Path.Combine(root, "playlist.db");
				using var _ = AppPaths.OverrideDataDirectoryForTests(root);
				using var db = new PlaylistDatabase(dbPath);

				var oldFiles = new List<VideoFileInfo>(500);
				for (int i = 0; i < 500; i++)
				{
					var sub = Path.Combine(oldRoot, $"sub_{i % 10}");
					Directory.CreateDirectory(sub);
					var path = Path.Combine(sub, $"clip_{i:D3}.mp4");
					File.WriteAllBytes(path, new byte[] { 1, 2, 3, (byte)(i & 0xFF) });
					var info = new VideoFileInfo
					{
						FilePath = path,
						Filename = Path.GetFileName(path),
						Extension = ".mp4",
						Directory = sub,
						DurationMs = 60_000
					};
					oldFiles.Add(info);
					Assert.True(await db.UpsertFileAsync(info));
					Assert.NotNull(await db.AddBookmarkAsync(path, $"BM_{i:D3}", 10_000L + i * 50L));
					await db.SavePlaybackPositionAsync(path, 5_000L + i * 20L, 60_000L);
				}

				// Save a track preference with an external subtitle inside oldRoot.
				var extSubOld = Path.Combine(oldRoot, "sub_3", "clip_153.en.srt");
				File.WriteAllText(extSubOld, "1\n00:00:00,000 --> 00:00:05,000\nHello\n");
				await db.SaveTrackPreferenceAsync(new MediaTrackPreference(
					oldFiles[153].FilePath, 2, 1, "French", 4, 1, "Spanish", extSubOld, 100, -50, DateTime.UtcNow.ToString("O")));

				// Also seed a duplicate collision on clip_000 new path (older timestamp) to verify merge.
				var clip0NewPath = Path.Combine(newRoot, "sub_0", "clip_000.mp4");
				await db.SavePlaybackPositionAsync(clip0NewPath, 7_000L, 60_000L);
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;"))
				{
					conn.Open();
					using var older = new SqliteCommand("UPDATE PlaybackPositions SET UpdatedUtc = '2020-01-01T00:00:00Z' WHERE FilePath = @P;", conn);
					older.Parameters.AddWithValue("@P", clip0NewPath);
					older.ExecuteNonQuery();
				}

				// Move the entire 500-file folder (oldRoot no longer exists!).
				Directory.Move(oldRoot, newRoot);
				Assert.False(Directory.Exists(oldRoot));
				Assert.True(Directory.Exists(newRoot));

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(oldFiles);

					var relinkTask = form.RelinkMovedFolderAsync(oldRoot, newRoot);
					StaTestHelper.WaitPumping(relinkTask);
					var res = relinkTask.Result;
					Assert.Equal(500, res.RelinkedMediaFiles);
					Assert.Equal(500, res.RelinkedBookmarks);
					Assert.Equal(500, res.RelinkedPlaybackPositions);
					Assert.Equal(1, res.RelinkedTrackPreferences);

					// Verify in-memory playlist order and zero old paths.
					var snap = form.GetPlaylistSnapshotForTests();
					Assert.Equal(500, snap.Count);
					Assert.All(snap, f => Assert.StartsWith(newRoot, f.FilePath, StringComparison.OrdinalIgnoreCase));
					Assert.Equal(Path.Combine(newRoot, "sub_0", "clip_000.mp4"), snap[0].FilePath);
					Assert.Equal(Path.Combine(newRoot, "sub_9", "clip_499.mp4"), snap[499].FilePath);

					// Verify playing a relinked item loads its saved resume position & bookmark.
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(153, allowResume: true));
					Assert.Equal(5_000L + 153 * 20L, backend.Time);
				});

				// Verify DB has 0 old paths and all 500 rows intact under newRoot.
				var tracked = await db.GetAllTrackedFilePathsAsync();
				Assert.Equal(500, tracked.Count);
				Assert.DoesNotContain(tracked, p => p.StartsWith(oldRoot, StringComparison.OrdinalIgnoreCase));
				Assert.All(tracked, p => Assert.StartsWith(newRoot, p, StringComparison.OrdinalIgnoreCase));

				var tp = await db.GetTrackPreferenceAsync(Path.Combine(newRoot, "sub_3", "clip_153.mp4"));
				Assert.NotNull(tp);
				Assert.Equal(Path.Combine(newRoot, "sub_3", "clip_153.en.srt"), tp!.ExternalSubtitlePath);

				var bm250 = await db.GetBookmarksAsync(Path.Combine(newRoot, "sub_0", "clip_250.mp4"));
				Assert.Single(bm250);
				Assert.Equal("BM_250", bm250[0].Name);
				Assert.Equal(10_000L + 250 * 50L, bm250[0].PositionMs);

				// Verify simulated cross-drive relink (Z:\OldLib -> newRoot) updates DB paths too.
				var zOld = @"Z:\OldLib\sub_5\clip_005.mp4";
				var zNew = Path.Combine(newRoot, "sub_5", "clip_005.mp4");
				Assert.NotNull(await db.AddBookmarkAsync(zOld, "CrossDriveBM", 22_000L));
				var zMappings = FolderRelinkPlanner.BuildRelinkMappings(new[] { zOld }, @"Z:\OldLib", newRoot);
				Assert.Single(zMappings);
				var zRes = await db.RelinkPathsAsync(zMappings, @"Z:\OldLib", newRoot);
				Assert.Equal(1, zRes.RelinkedBookmarks);
				Assert.Contains(await db.GetBookmarksAsync(zNew), b => b.Name == "CrossDriveBM" && b.PositionMs == 22_000L);
			}
			finally
			{
				SafeDeleteDir(root);
			}
		}

		[Trait("Category", "Program")]
		[Fact]
		public async Task RelinkMovedFolder_FileAlreadyListedAtItsNewPlace_KeepsOneEntryAndTheCurrentFile()
		{
			var root = CreateTempDir("dup");
			try
			{
				var oldRoot = Path.Combine(root, "old");
				var newRoot = Path.Combine(root, "new");
				Directory.CreateDirectory(newRoot);
				foreach (var name in new[] { "a.mp4", "b.mp4", "c.mp4", "d.mp4", "history.mp4" })
				{
					File.WriteAllBytes(Path.Combine(newRoot, name), new byte[] { 1 });
				}

				using var _ = AppPaths.OverrideDataDirectoryForTests(root);
				using var db = new PlaylistDatabase(Path.Combine(root, "playlist.db"));
				VideoFileInfo Entry(string dir, string name) =>
					new() { FilePath = Path.Combine(dir, name), Filename = name, Directory = dir, DurationMs = 60_000 };
				// "a" is listed at both places. "d" plays, and moves up by one when the second "a" goes.
				var entries = new List<VideoFileInfo>
				{
					Entry(oldRoot, "a.mp4"), Entry(oldRoot, "b.mp4"), Entry(newRoot, "a.mp4"), Entry(oldRoot, "c.mp4"),
					Entry(newRoot, "d.mp4")
				};
				foreach (var entry in entries) Assert.True(await db.UpsertFileAsync(entry));
				// Removed from the playlist at both places: relinking must not bring it back.
				var removed = new[] { Entry(oldRoot, "history.mp4"), Entry(newRoot, "history.mp4") };
				foreach (var entry in removed) Assert.True(await db.UpsertFileAsync(entry));
				using (var conn = new SqliteConnection($"Data Source={Path.Combine(root, "playlist.db")};Pooling=False;"))
				{
					conn.Open();
					using var cmd = new SqliteCommand("UPDATE MediaFiles SET InPlaylist = 0 WHERE Filename = 'history.mp4';", conn);
					Assert.Equal(2, cmd.ExecuteNonQuery());
				}
				// The same old path in other letters, as another program may have written it.
				Assert.NotNull(await db.AddBookmarkAsync(Path.Combine(oldRoot, "B.MP4"), "other spelling", 1_000L));

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(entries);
					form.SetShuffleModeForTests(ShuffleMode.All);
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(4, allowResume: false));
					Assert.Equal(4, form.CurrentIndexForTests);

					StaTestHelper.WaitPumping(form.RelinkMovedFolderAsync(oldRoot, newRoot));

					var expected = new[] { "a.mp4", "b.mp4", "c.mp4", "d.mp4" }.Select(n => Path.Combine(newRoot, n));
					Assert.Equal(expected, form.GetPlaylistSnapshotForTests().Select(f => f.FilePath));
					Assert.Equal(3, form.CurrentIndexForTests);
					Assert.Equal(new[] { 0, 1, 2, 3 }, form.ShuffledIndicesForTests.OrderBy(i => i));
				});

				var stored = await db.GetAllFilesAsync();
				Assert.Equal(new[] { "a.mp4", "b.mp4", "c.mp4", "d.mp4" }, stored.Select(f => Path.GetFileName(f.FilePath)));
				Assert.All(stored, f => Assert.StartsWith(newRoot, f.FilePath, StringComparison.Ordinal));
				Assert.Contains(await db.GetBookmarksAsync(Path.Combine(newRoot, "b.mp4")), b => b.Name == "other spelling");
				Assert.DoesNotContain(await db.GetAllTrackedFilePathsAsync(), p => p.StartsWith(oldRoot, StringComparison.OrdinalIgnoreCase));
			}
			finally
			{
				SafeDeleteDir(root);
			}
		}

		[Trait("Category", "Program")]
		[Theory]
		[InlineData(false)] // a delay was changed before relinking, and is saved again when playback stops
		[InlineData(true)] // a delay is changed after relinking
		public async Task RelinkMovedFolder_WhileTheFilePlays_MovesItsTrackChoicesAndKeptFaceLinks(bool changeAfterRelink)
		{
			var root = CreateTempDir("playing");
			try
			{
				var oldRoot = Path.Combine(root, "old");
				var newRoot = Path.Combine(root, "new");
				Directory.CreateDirectory(oldRoot);
				Directory.CreateDirectory(newRoot);
				string oldClip = Path.Combine(oldRoot, "a.mp4"), newClip = Path.Combine(newRoot, "a.mp4");
				string oldSubtitle = Path.Combine(oldRoot, "chosen.srt"), newSubtitle = Path.Combine(newRoot, "chosen.srt");
				string oldFaces = Path.Combine(oldRoot, "removed.mp4"), newFaces = Path.Combine(newRoot, "removed.mp4");
				foreach (var path in new[] { oldClip, newClip, newFaces }) File.WriteAllBytes(path, new byte[] { 1 });
				foreach (var path in new[] { oldSubtitle, newSubtitle }) File.WriteAllText(path, "1\n00:00:00,000 --> 00:00:05,000\nHello\n");

				using var _ = AppPaths.OverrideDataDirectoryForTests(root);
				var dbPath = Path.Combine(root, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				var entry = new VideoFileInfo { FilePath = oldClip, Filename = "a.mp4", Directory = oldRoot, DurationMs = 60_000 };
				Assert.True(await db.UpsertFileAsync(entry));
				await db.SaveTrackPreferenceAsync(new MediaTrackPreference(
					oldClip, null, null, string.Empty, null, null, string.Empty, oldSubtitle, 0, 0, DateTime.UtcNow.ToString("O")));
				// The links between a video and its faces stay when the video leaves the playlist.
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;"))
				{
					conn.Open();
					using var cmd = new SqliteCommand("INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey) VALUES (@P, 0, 'k0');", conn);
					cmd.Parameters.AddWithValue("@P", oldFaces);
					Assert.Equal(1, cmd.ExecuteNonQuery());
				}

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(new List<VideoFileInfo> { entry });
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));

					if (!changeAfterRelink) form.AdjustAudioDelayForTests(1);
					StaTestHelper.WaitPumping(form.RelinkMovedFolderAsync(oldRoot, newRoot));
					if (changeAfterRelink) form.AdjustAudioDelayForTests(1);
					StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
				});

				Assert.Null(await db.GetTrackPreferenceAsync(oldClip));
				var preference = await db.GetTrackPreferenceAsync(newClip);
				Assert.NotNull(preference);
				Assert.NotEqual(0, preference!.AudioDelayMs);
				Assert.Equal(newSubtitle, preference.ExternalSubtitlePath);
				Assert.Empty(await db.GetVideoFaceSubjectsAsync(oldFaces));
				Assert.Equal("k0", Assert.Single(await db.GetVideoFaceSubjectsAsync(newFaces)).SubjectKey);
			}
			finally
			{
				SafeDeleteDir(root);
			}
		}

		[Trait("Category", "Program")]
		[Fact]
		public async Task RelinkMovedFolder_WhenTheLibraryCannotBeUpdated_ChangesNothing_AndWorksAfterwards()
		{
			var root = CreateTempDir("fails");
			try
			{
				var oldRoot = Path.Combine(root, "old");
				var newRoot = Path.Combine(root, "new");
				Directory.CreateDirectory(Path.Combine(newRoot, "Subs"));
				Directory.CreateDirectory(Path.Combine(newRoot, "Stills"));
				string oldClip = Path.Combine(oldRoot, "a.mp4"), newClip = Path.Combine(newRoot, "a.mp4");
				File.WriteAllBytes(newClip, new byte[] { 1 });

				using var _ = AppPaths.OverrideDataDirectoryForTests(root);
				var dbPath = Path.Combine(root, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				var entry = new VideoFileInfo { FilePath = oldClip, Filename = "a.mp4", Directory = oldRoot, DurationMs = 60_000 };
				Assert.True(await db.UpsertFileAsync(entry));
				await db.SavePlaybackPositionAsync(oldClip, 20_000, 60_000);
				void Execute(string sql)
				{
					using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;");
					conn.Open();
					using var cmd = new SqliteCommand(sql, conn);
					cmd.ExecuteNonQuery();
				}
				// MediaFiles is updated first, so this fails in the middle of the transaction.
				Execute("CREATE TRIGGER refuse BEFORE UPDATE ON PlaybackPositions BEGIN SELECT RAISE(ABORT, 'refused'); END;");

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(new List<VideoFileInfo> { entry });
					form.SetExtraSubtitleFoldersForTests(new[] { Path.Combine(oldRoot, "Subs") });
					form.SnapshotDirectoryForTests = Path.Combine(oldRoot, "Stills");

					var failed = form.RelinkMovedFolderAsync(oldRoot, newRoot);
					StaTestHelper.WaitPumping(failed);
					Assert.True(failed.Result.Failed);
					Assert.Equal(oldClip, Assert.Single(form.GetPlaylistSnapshotForTests()).FilePath);
					Assert.Equal(Path.Combine(oldRoot, "Stills"), form.SnapshotDirectoryForTests);

					Execute("DROP TRIGGER refuse;");
					var relinked = form.RelinkMovedFolderAsync(oldRoot, newRoot);
					StaTestHelper.WaitPumping(relinked);
					Assert.False(relinked.Result.Failed);
					Assert.Equal(1, relinked.Result.RelinkedPlaybackPositions);
					Assert.Equal(newClip, Assert.Single(form.GetPlaylistSnapshotForTests()).FilePath);
					Assert.Equal(Path.Combine(newRoot, "Subs"), Assert.Single(form.ExtraSubtitleFoldersForTests));
					Assert.Equal(Path.Combine(newRoot, "Stills"), form.SnapshotDirectoryForTests);
				});
				Assert.Equal(newClip, Assert.Single(await db.GetAllTrackedFilePathsAsync()));
			}
			finally
			{
				SafeDeleteDir(root);
			}
		}

		[Trait("Category", "Program")]
		[Fact]
		public async Task RelinkMovedFolderForm_AutoDetectsMissingFolder_PreviewsAndExecutesRelink_WithContrast()
		{
			var root = CreateTempDir("dlg");
			try
			{
				var oldRoot = Path.Combine(root, "old_folder");
				var newRoot = Path.Combine(root, "new_folder");
				Directory.CreateDirectory(oldRoot);
				for (int i = 0; i < 5; i++)
				{
					File.WriteAllBytes(Path.Combine(oldRoot, $"c_{i}.mp4"), new byte[] { 1 });
				}

				using var _ = AppPaths.OverrideDataDirectoryForTests(root);
				using var db = new PlaylistDatabase(Path.Combine(root, "playlist.db"));
				var paths = new List<string>();
				for (int i = 0; i < 5; i++)
				{
					var p = Path.Combine(oldRoot, $"c_{i}.mp4");
					paths.Add(p);
					await db.UpsertFileAsync(new VideoFileInfo { FilePath = p, Filename = $"c_{i}.mp4", Directory = oldRoot });
				}
				Directory.Move(oldRoot, newRoot);

				StaTestHelper.Run(() =>
				{
					FolderRelinkResult? callbackResult = null;
					bool failNext = false;
					var colors = ThemeManager.GetThemeColors(UITheme.ModernDark);
					using var form = new RelinkMovedFolderForm(db, paths, colors, async (oldR, newR) =>
					{
						if (failNext)
						{
							failNext = false;
							return new FolderRelinkResult { Failed = true };
						}
						var mappings = FolderRelinkPlanner.BuildRelinkMappings(paths, oldR, newR);
						var res = await db.RelinkPathsAsync(mappings, oldR, newR);
						callbackResult = res;
						return res;
					});
					form.Show();
					Assert.True(WaitUntil(() => form.OldFolderComboBoxForTests.Items.Count == 1));
					Assert.Equal(oldRoot, form.OldFolderComboBoxForTests.Text);
					Assert.False(form.RelinkButtonForTests.Enabled);

					// Accessibility & contrast across all 5 themes + High Contrast.
					Assert.False(string.IsNullOrWhiteSpace(form.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.OldFolderComboBoxForTests.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.NewFolderTextBoxForTests.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.BrowseButtonForTests.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.RelinkButtonForTests.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.CancelButtonForTests.AccessibleName));
					foreach (UITheme theme in Enum.GetValues<UITheme>())
					{
						form.ApplyTheme(ThemeManager.GetThemeColors(theme));
						Assert.True(ThemeManager.ContrastRatio(form.RelinkButtonForTests.ForeColor, form.RelinkButtonForTests.BackColor) >= 4.5);
						Assert.True(ThemeManager.ContrastRatio(form.BrowseButtonForTests.ForeColor, form.BrowseButtonForTests.BackColor) >= 4.5);
						Assert.True(ThemeManager.ContrastRatio(form.CancelButtonForTests.ForeColor, form.CancelButtonForTests.BackColor) >= 4.5);
					}
					form.ApplyTheme(ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, ThemeManager.GetCurrentSystemColors()));
					Assert.True(ThemeManager.ContrastRatio(form.RelinkButtonForTests.ForeColor, form.RelinkButtonForTests.BackColor) >= 4.5);

					form.NewFolderTextBoxForTests.Text = newRoot;
					Assert.True(WaitUntil(() => form.RelinkButtonForTests.Enabled));
					Assert.Contains("5", form.PreviewLabelForTests.Text);

					// Another path withdraws the offer at once, before anything is looked up.
					form.NewFolderTextBoxForTests.Text = newRoot + "_missing";
					Assert.False(form.RelinkButtonForTests.Enabled);
					Assert.True(WaitUntil(() => form.PreviewLabelForTests.Text == UiStrings.Get("RelinkFolder_NewFolderNotFound")));
					form.NewFolderTextBoxForTests.Text = newRoot;
					Assert.True(WaitUntil(() => form.RelinkButtonForTests.Enabled));

					failNext = true;
					var failedTask = form.ExecuteRelinkAsync();
					StaTestHelper.WaitPumping(failedTask);
					Assert.False(failedTask.Result);
					Assert.True(form.Visible);
					Assert.Equal(UiStrings.Get("Status_RelinkFailed"), form.PreviewLabelForTests.Text);
					Assert.True(form.RelinkButtonForTests.Enabled);
					Assert.True(form.NewFolderTextBoxForTests.Enabled);

					var execTask = form.ExecuteRelinkAsync();
					StaTestHelper.WaitPumping(execTask);
					bool ok = execTask.Result;
					Assert.True(ok);
					Assert.NotNull(callbackResult);
					Assert.Equal(5, callbackResult!.Value.RelinkedMediaFiles);
					Assert.Equal(DialogResult.OK, form.DialogResult);
				});
			}
			finally
			{
				SafeDeleteDir(root);
			}
		}

		[Fact]
		public void PlayNextQueue_RelinkPaths_UpdatesOrderAndDeduplicates()
		{
			var queue = new PlayNextQueue();
			queue.Enqueue(@"C:\Old\a.mp4");
			queue.Enqueue(@"C:\Other\b.mp4");
			queue.Enqueue(@"C:\Old\c.mp4");
			var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				[@"C:\Old\a.mp4"] = @"D:\New\a.mp4",
				[@"C:\Old\c.mp4"] = @"C:\Other\b.mp4"
			};
			Assert.Equal(2, queue.RelinkPaths(map));
			Assert.Equal(new[] { @"D:\New\a.mp4", @"C:\Other\b.mp4" }, queue.Snapshot());
		}
	}
}
