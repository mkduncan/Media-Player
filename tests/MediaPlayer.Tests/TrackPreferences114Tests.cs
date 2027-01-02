using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public class TrackPreferences114Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_trackprefs_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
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
		public void PlaybackDelayPolicy_Clamp_AndMediaTrackPreference_IsDefault()
		{
			Assert.Equal(PlaybackDelayPolicy.MinDelayMs, PlaybackDelayPolicy.Clamp(-999_999));
			Assert.Equal(PlaybackDelayPolicy.MaxDelayMs, PlaybackDelayPolicy.Clamp(999_999));
			Assert.Equal(150, PlaybackDelayPolicy.Clamp(150));
			Assert.Equal(PlaybackDelayPolicy.MaxDelayMs, PlaybackDelayPolicy.Step(PlaybackDelayPolicy.MaxDelayMs - 25, 1));
			Assert.Equal(PlaybackDelayPolicy.MinDelayMs, PlaybackDelayPolicy.Step(PlaybackDelayPolicy.MinDelayMs + 25, -1));

			var empty = new MediaTrackPreference("C:\\a.mkv", null, null, "", null, null, "", "", 0, 0, "t");
			Assert.True(empty.IsDefault);
			Assert.False(empty.HasAudioTrackPreference);
			Assert.False(empty.HasSubtitleTrackPreference);
			Assert.False(empty.HasExternalSubtitlePreference);

			Assert.False((empty with { AudioTrackId = 1 }).IsDefault);
			Assert.False((empty with { AudioTrackIndex = 0 }).IsDefault);
			Assert.False((empty with { AudioTrackName = "Eng" }).IsDefault);
			Assert.False((empty with { SubtitleTrackId = -1 }).IsDefault);
			Assert.False((empty with { SubtitleTrackIndex = 1 }).IsDefault);
			Assert.False((empty with { SubtitleTrackName = "Sub" }).IsDefault);
			Assert.False((empty with { ExternalSubtitlePath = @"C:\a.srt" }).IsDefault);
			Assert.False((empty with { AudioDelayMs = 50 }).IsDefault);
			Assert.False((empty with { SubtitleDelayMs = -50 }).IsDefault);
		}

		[Fact]
		public void MediaTrackSelectionHelper_CaptureAndResolve_AllTiersAndEdgeCases()
		{
			var tracks = new List<MediaTrackInfo>
			{
				new(-1, "Disable"),
				new(2, "English Stereo"),
				new(5, "Spanish 5.1"),
				new(8, "Director Commentary")
			};

			Assert.Equal((-1, null, string.Empty), MediaTrackSelectionHelper.CaptureTrackSelection(tracks, -1));
			Assert.Equal((2, 0, "English Stereo"), MediaTrackSelectionHelper.CaptureTrackSelection(tracks, 2));
			Assert.Equal((5, 1, "Spanish 5.1"), MediaTrackSelectionHelper.CaptureTrackSelection(tracks, 5));
			Assert.Equal((99, null, string.Empty), MediaTrackSelectionHelper.CaptureTrackSelection(tracks, 99));

			// Unset / empty returns null.
			Assert.Null(MediaTrackSelectionHelper.ResolveTrackId(tracks, null, null, ""));
			Assert.Null(MediaTrackSelectionHelper.ResolveTrackId(tracks, null, null, "   "));
			Assert.Null(MediaTrackSelectionHelper.ResolveTrackId(null, 2, 0, "English Stereo"));
			Assert.Null(MediaTrackSelectionHelper.ResolveTrackId(Array.Empty<MediaTrackInfo>(), 2, 0, "English Stereo"));
			Assert.Null(MediaTrackSelectionHelper.ResolveTrackId(new[] { new MediaTrackInfo(-1, "Disable") }, 2, 0, "English Stereo"));

			// Explicit disable (-1) returns -1 even when tracks list is empty.
			Assert.Equal(-1, MediaTrackSelectionHelper.ResolveTrackId(tracks, -1, null, ""));
			Assert.Equal(-1, MediaTrackSelectionHelper.ResolveTrackId(Array.Empty<MediaTrackInfo>(), -1, null, ""));

			// Priority 1: exact ID + name (case-insensitive, trimmed).
			Assert.Equal(5, MediaTrackSelectionHelper.ResolveTrackId(tracks, 5, 0, "  spanish 5.1  "));
			// Priority 2: name matches even when ID shifted.
			Assert.Equal(8, MediaTrackSelectionHelper.ResolveTrackId(tracks, 42, 0, "director commentary"));
			// Priority 3: ID matches even when label changed and name isn't found elsewhere.
			Assert.Equal(5, MediaTrackSelectionHelper.ResolveTrackId(tracks, 5, 2, "Renamed Track"));
			// Priority 4: ordinal index among non-disable tracks when ID & name don't match.
			Assert.Equal(8, MediaTrackSelectionHelper.ResolveTrackId(tracks, 42, 2, "Missing Label"));
			// Out-of-range index returns null.
			Assert.Null(MediaTrackSelectionHelper.ResolveTrackId(tracks, 42, 9, "Missing Label"));
			Assert.Null(MediaTrackSelectionHelper.ResolveTrackId(tracks, 42, -1, "Missing Label"));
		}

		[Fact]
		public async Task SchemaV8ToV9Upgrade_PreservesExistingData_AndCrudAndSyncWork()
		{
			var dir = CreateTempDir("schema9_crud");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				byte[] encryptedSeed = FaceSubjectRegistry.SerializeEmbedding(new[] { 0.1f, 0.2f, 0.3f, 0.4f });
				using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={dbPath}") { Pooling = false }.ConnectionString))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, LastPlayed TEXT, FaceScanHash TEXT, FaceSubjectsSummary TEXT, Metadata TEXT, InPlaylist INTEGER NOT NULL DEFAULT 1);
						CREATE TABLE FaceSubjects (SubjectKey TEXT PRIMARY KEY, DisplayName TEXT NOT NULL DEFAULT '', MergedIntoKey TEXT, EmbeddingBlob BLOB, EmbeddingDim INTEGER NOT NULL DEFAULT 0, SampleCount INTEGER NOT NULL DEFAULT 0, IsUserEdited INTEGER NOT NULL DEFAULT 0, AttributesSummary TEXT NOT NULL DEFAULT '', CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
						CREATE TABLE VideoFaceSubjects (FilePath TEXT NOT NULL, LocalSubjectId INTEGER NOT NULL, SubjectKey TEXT NOT NULL, DisplayName TEXT NOT NULL DEFAULT '', EmbeddingBlob BLOB, AppearanceCount INTEGER NOT NULL DEFAULT 0, ScreenTimeMs INTEGER NOT NULL DEFAULT 0, FirstSeenMs INTEGER NOT NULL DEFAULT 0, LastSeenMs INTEGER NOT NULL DEFAULT 0, EstimatedAge INTEGER, AgeMin INTEGER, AgeMax INTEGER, AgeBucket TEXT NOT NULL DEFAULT '', AgeConfidence REAL NOT NULL DEFAULT 0, AgeUncertain INTEGER NOT NULL DEFAULT 0, Gender TEXT NOT NULL DEFAULT '', GenderConfidence REAL NOT NULL DEFAULT 0, GenderUncertain INTEGER NOT NULL DEFAULT 0, Race TEXT NOT NULL DEFAULT '', RaceConfidence REAL NOT NULL DEFAULT 0, RaceUncertain INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (FilePath, LocalSubjectId));
						CREATE TABLE PlaybackPositions (FilePath TEXT PRIMARY KEY, PositionMs INTEGER NOT NULL DEFAULT 0, DurationMs INTEGER NOT NULL DEFAULT 0, UpdatedUtc TEXT NOT NULL, ContentFingerprint TEXT NOT NULL DEFAULT '');
						CREATE TABLE Bookmarks (Id INTEGER PRIMARY KEY AUTOINCREMENT, FilePath TEXT NOT NULL, Name TEXT NOT NULL, PositionMs INTEGER NOT NULL DEFAULT 0, CreatedUtc TEXT NOT NULL, ContentFingerprint TEXT NOT NULL DEFAULT '');
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES ('C:\v\old.mkv', 'old.mkv', 'C:\v', 120000, '', '', '', '', 1);
						INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES ('C:\v\old.mkv', 33000, 120000, '2026-12-20T00:00:00Z', 'v2:100:old');
						INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES ('C:\v\old.mkv', 'Intro', 12000, '2026-12-20T00:00:00Z', 'v2:100:old');
						INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc) VALUES ('s1', 'Dana', @Blob, 4, 2, 1, '', '2026-12-20T00:00:00Z', '2026-12-20T00:00:00Z');
						PRAGMA user_version = 8;", conn);
					cmd.Parameters.AddWithValue("@Blob", encryptedSeed);
					cmd.ExecuteNonQuery();
				}

				using (var db = new PlaylistDatabase(dbPath))
				{
					Assert.Equal(10, PlaylistDatabase.CurrentSchemaVersion);
					Assert.Equal(10, db.GetSchemaVersion());
					Assert.Single(await db.GetAllFilesAsync());
					Assert.Equal(33_000L, await db.GetPlaybackPositionAsync(@"C:\v\old.mkv"));
					Assert.Single(await db.GetBookmarksAsync(@"C:\v\old.mkv"));
					Assert.Single(await db.GetAllFaceSubjectsAsync());

					// Null/blank guards.
					Assert.Null(await db.GetTrackPreferenceAsync(""));
					Assert.Null(await db.GetTrackPreferenceAsync("   "));
					Assert.Null(await db.GetTrackPreferenceAsync(@"C:\v\missing.mkv"));
					await db.SaveTrackPreferenceAsync(null);
					await db.SaveTrackPreferenceAsync(new MediaTrackPreference("   ", 2, 0, "A", null, null, "", "", 0, 0, ""));
					db.SaveTrackPreferenceSync(null);
					db.SaveTrackPreferenceSync(new MediaTrackPreference("", 2, 0, "A", null, null, "", "", 0, 0, ""));

					// Save full preference with trimming & delay clamping.
					var pref = new MediaTrackPreference(
						@"C:\v\old.mkv",
						AudioTrackId: 5,
						AudioTrackIndex: 1,
						AudioTrackName: "  Spanish Audio  ",
						SubtitleTrackId: 3,
						SubtitleTrackIndex: 0,
						SubtitleTrackName: "  English Sub  ",
						ExternalSubtitlePath: @"  C:\v\old.srt  ",
						AudioDelayMs: 99_999,
						SubtitleDelayMs: -99_999,
						UpdatedUtc: "2026-12-22T00:00:00Z",
						ContentFingerprint: "  v2:100:abc  ");
					await db.SaveTrackPreferenceAsync(pref);

					var loaded = await db.GetTrackPreferenceAsync(@"C:\v\old.mkv");
					Assert.NotNull(loaded);
					Assert.Equal(5, loaded!.AudioTrackId);
					Assert.Equal(1, loaded.AudioTrackIndex);
					Assert.Equal("Spanish Audio", loaded.AudioTrackName);
					Assert.Equal(3, loaded.SubtitleTrackId);
					Assert.Equal(0, loaded.SubtitleTrackIndex);
					Assert.Equal("English Sub", loaded.SubtitleTrackName);
					Assert.Equal(@"C:\v\old.srt", loaded.ExternalSubtitlePath);
					Assert.Equal(PlaybackDelayPolicy.MaxDelayMs, loaded.AudioDelayMs);
					Assert.Equal(PlaybackDelayPolicy.MinDelayMs, loaded.SubtitleDelayMs);
					Assert.Equal("v2:100:abc", loaded.ContentFingerprint);

					// Upsert with empty fingerprint preserves existing fingerprint.
					await db.SaveTrackPreferenceAsync(loaded with
					{
						AudioTrackId = 6,
						SubtitleTrackId = -1,
						SubtitleTrackIndex = null,
						SubtitleTrackName = "",
						ExternalSubtitlePath = "",
						AudioDelayMs = 150,
						SubtitleDelayMs = -100,
						ContentFingerprint = ""
					});
					var updated = await db.GetTrackPreferenceAsync(@"C:\v\old.mkv");
					Assert.NotNull(updated);
					Assert.Equal(6, updated!.AudioTrackId);
					Assert.Equal(-1, updated.SubtitleTrackId);
					Assert.Null(updated.SubtitleTrackIndex);
					Assert.Equal("v2:100:abc", updated.ContentFingerprint);
					Assert.Equal(150, updated.AudioDelayMs);
					Assert.Equal(-100, updated.SubtitleDelayMs);

					// SaveTrackPreferenceSync updates with new non-empty fingerprint and supports nullable track IDs.
					db.SaveTrackPreferenceSync(new MediaTrackPreference(
						@"C:\v\old.mkv",
						null, null, "",
						null, null, "",
						"",
						AudioDelayMs: 200,
						SubtitleDelayMs: 0,
						UpdatedUtc: "2026-12-22T01:00:00Z",
						ContentFingerprint: "v2:100:def"));
					var synced = await db.GetTrackPreferenceAsync(@"C:\v\old.mkv");
					Assert.NotNull(synced);
					Assert.Null(synced!.AudioTrackId);
					Assert.Null(synced.SubtitleTrackId);
					Assert.Equal(200, synced.AudioDelayMs);
					Assert.Equal("v2:100:def", synced.ContentFingerprint);

					// Saving default preference deletes row.
					await db.SaveTrackPreferenceAsync(new MediaTrackPreference(
						@"C:\v\old.mkv", null, null, "", null, null, "", "", 0, 0, "", ""));
					Assert.Null(await db.GetTrackPreferenceAsync(@"C:\v\old.mkv"));

					// ClearAllTrackPreferencesAsync removes all rows and returns exact count.
					await db.SaveTrackPreferenceAsync(pref with { FilePath = @"C:\v\one.mkv", AudioDelayMs = 50, SubtitleDelayMs = 0 });
					await db.SaveTrackPreferenceAsync(pref with { FilePath = @"C:\v\two.mkv", AudioDelayMs = -50, SubtitleDelayMs = 0 });
					Assert.Equal(2, await db.ClearAllTrackPreferencesAsync());
					Assert.Null(await db.GetTrackPreferenceAsync(@"C:\v\one.mkv"));
					Assert.Null(await db.GetTrackPreferenceAsync(@"C:\v\two.mkv"));
				}

				// Disposed database guards.
				var disposedDb = new PlaylistDatabase(dbPath);
				disposedDb.Dispose();
				Assert.Null(await disposedDb.GetTrackPreferenceAsync(@"C:\v\old.mkv"));
				disposedDb.SaveTrackPreferenceSync(new MediaTrackPreference(@"C:\v\old.mkv", 1, 0, "A", null, null, "", "", 50, 0, ""));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task ReattachByFingerprintAsync_MovesCopiesBackfillsAndUpgradesTrackPreferences()
		{
			var dir = CreateTempDir("reattach_prefs");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				var existingA = Path.Combine(dir, "existingA.mkv");
				var existingB = Path.Combine(dir, "existingB.mkv");
				var copyDest = Path.Combine(dir, "copyDest.mkv");
				var missingOld = Path.Combine(dir, "missingOld.mkv");
				var movedNew = Path.Combine(dir, "movedNew.mkv");
				var legacyOld = Path.Combine(dir, "legacyOld.mkv");
				var legacyNew = Path.Combine(dir, "legacyNew.mkv");
				File.WriteAllBytes(existingA, Encoding.ASCII.GetBytes("aaa"));
				File.WriteAllBytes(existingB, Encoding.ASCII.GetBytes("bbb"));
				File.WriteAllBytes(copyDest, Encoding.ASCII.GetBytes("ccc"));
				File.WriteAllBytes(movedNew, Encoding.ASCII.GetBytes("mmm"));
				File.WriteAllBytes(legacyNew, Encoding.ASCII.GetBytes("lll"));

				using var db = new PlaylistDatabase(dbPath);

				// 1. Backfill empty fingerprint on existing path.
				var backfillPath = existingA;
				await db.SaveTrackPreferenceAsync(new MediaTrackPreference(
					backfillPath, 2, 1, "Alt", null, null, "", "", 100, 0, "2026-12-22T00:00:00Z", ""));
				Assert.False(await db.ReattachByFingerprintAsync(backfillPath, "v2:10:bf"));
				Assert.Equal("v2:10:bf", (await db.GetTrackPreferenceAsync(backfillPath))!.ContentFingerprint);

				// 2. Copy semantics: both sources exist -> copy from most recent UpdatedUtc without deleting sources.
				await db.SaveTrackPreferenceAsync(new MediaTrackPreference(
					existingA, 2, 1, "Older", null, null, "", "", 100, 0, "2026-12-22T00:00:00Z", "v2:20:copy"));
				await Task.Delay(20);
				await db.SaveTrackPreferenceAsync(new MediaTrackPreference(
					existingB, 3, 2, "Newer", -1, null, "", "", 250, -50, "2026-12-22T00:01:00Z", "v2:20:copy"));
				Assert.True(await db.ReattachByFingerprintAsync(copyDest, "v2:20:copy"));
				var copied = await db.GetTrackPreferenceAsync(copyDest);
				Assert.NotNull(copied);
				Assert.Equal(3, copied!.AudioTrackId);
				Assert.Equal("Newer", copied.AudioTrackName);
				Assert.Equal(-1, copied.SubtitleTrackId);
				Assert.Equal(250, copied.AudioDelayMs);
				Assert.Equal(-50, copied.SubtitleDelayMs);
				Assert.NotNull(await db.GetTrackPreferenceAsync(existingA));
				Assert.NotNull(await db.GetTrackPreferenceAsync(existingB));

				// Existing preference at destination is never overwritten.
				Assert.False(await db.ReattachByFingerprintAsync(copyDest, "v2:20:copy"));

				// 3. Move semantics: missing source takes priority and removes old row.
				await db.SaveTrackPreferenceAsync(new MediaTrackPreference(
					missingOld, 7, 1, "Commentary", 4, 1, "French", "", 150, -100, "2026-12-22T00:02:00Z", "v2:30:move"));
				Assert.True(await db.ReattachByFingerprintAsync(movedNew, "v2:30:move"));
				Assert.Null(await db.GetTrackPreferenceAsync(missingOld));
				var moved = await db.GetTrackPreferenceAsync(movedNew);
				Assert.NotNull(moved);
				Assert.Equal(7, moved!.AudioTrackId);
				Assert.Equal("French", moved.SubtitleTrackName);
				Assert.Equal(150, moved.AudioDelayMs);
				Assert.Equal(-100, moved.SubtitleDelayMs);

				// 4. Legacy v1 -> v2 reattach upgrades fingerprint in place.
				await db.SaveTrackPreferenceAsync(new MediaTrackPreference(
					legacyOld, 9, 1, "LegacyAudio", null, null, "", "", 50, 0, "2026-12-22T00:03:00Z", "v1:40:old"));
				Assert.True(await db.ReattachByFingerprintAsync(legacyNew, "v2:40:new", legacyFingerprint: "v1:40:old"));
				Assert.Null(await db.GetTrackPreferenceAsync(legacyOld));
				var upgraded = await db.GetTrackPreferenceAsync(legacyNew);
				Assert.NotNull(upgraded);
				Assert.Equal(9, upgraded!.AudioTrackId);
				Assert.Equal("v2:40:new", upgraded.ContentFingerprint);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task MainForm_FakeBackend_PersistsTracksDisableExternalSubDelaysAndCleanCache()
		{
			var dir = CreateTempDir("fake_backend");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			var clip = Path.Combine(dir, "movie.mkv");
			var sidecarSrt = Path.Combine(dir, "movie.srt");
			var externalSrt = Path.Combine(dir, "custom_sub.srt");
			File.WriteAllBytes(clip, Encoding.ASCII.GetBytes("fake-video-payload-123456"));
			File.WriteAllText(sidecarSrt, "1\r\n00:00:00,000 --> 00:00:02,000\r\nSidecar\r\n");
			File.WriteAllText(externalSrt, "1\r\n00:00:00,000 --> 00:00:02,000\r\nExternal\r\n");

			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);

				// Session 1: pick audio 2, subtitle -1 (disable), delays +150 / -100.
				StaTestHelper.Run(() =>
				{
					using var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clip, Filename = "movie.mkv", Directory = dir, DurationMs = 120_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						form.SelectAudioTrack(2);
						form.SelectSubtitleTrack(-1);
						form.AdjustAudioDelayForTests(3);    // +150 ms
						form.AdjustSubtitleDelayForTests(-2); // -100 ms
						Assert.Equal(2, backend.AudioTrackId);
						Assert.Equal(-1, backend.SubtitleTrackId);
						Assert.Equal(150_000L, backend.AudioDelayUs);
						Assert.Equal(-100_000L, backend.SubtitleDelayUs);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				// Session 2: reopen with sidecar auto-load enabled -> explicit subtitle disable (-1) wins,
				// audio track 2 and delays are restored; then load external subtitle and save.
				StaTestHelper.Run(() =>
				{
					using var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clip, Filename = "movie.mkv", Directory = dir, DurationMs = 120_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						Assert.Equal(2, backend.AudioTrackId);
						Assert.Equal(-1, backend.SubtitleTrackId);
						Assert.Equal(150, form.AudioDelayMsForTests);
						Assert.Equal(-100, form.SubtitleDelayMsForTests);
						Assert.Equal(150_000L, backend.AudioDelayUs);
						Assert.Equal(-100_000L, backend.SubtitleDelayUs);

						Assert.True(form.LoadExternalSubtitleForTests(externalSrt));
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				// Session 3: reopen -> external subtitle is reattached & selected; then explicitly load matching sidecar movie.srt.
				StaTestHelper.Run(() =>
				{
					using var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clip, Filename = "movie.mkv", Directory = dir, DurationMs = 120_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						Assert.Contains(externalSrt, backend.AddedSubtitleFiles, StringComparer.OrdinalIgnoreCase);
						var extTrack = Assert.Single(backend.SubtitleTracks, t => string.Equals(t.Name, Path.GetFileName(externalSrt), StringComparison.OrdinalIgnoreCase));
						Assert.Equal(extTrack.Id, backend.SubtitleTrackId);

						// Explicitly load sidecarSrt (matches auto-sidecar discovery) to verify reopen selects it.
						Assert.True(form.LoadExternalSubtitleForTests(sidecarSrt));
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				// Session 4: reopen -> matching sidecar movie.srt is actively selected; then switch to embedded, reset delays, Clean Cache.
				StaTestHelper.Run(() =>
				{
					using var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clip, Filename = "movie.mkv", Directory = dir, DurationMs = 120_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						Assert.Contains(sidecarSrt, backend.AddedSubtitleFiles, StringComparer.OrdinalIgnoreCase);
						var sidecarTrack = Assert.Single(backend.SubtitleTracks, t => string.Equals(t.Name, Path.GetFileName(sidecarSrt), StringComparison.OrdinalIgnoreCase));
						Assert.Equal(sidecarTrack.Id, backend.SubtitleTrackId);

						// Switching to embedded subtitle clears external subtitle path.
						form.SelectSubtitleTrack(3);
						form.ResetDelaysForTests();
						Assert.Equal(0, form.AudioDelayMsForTests);
						Assert.Equal(0, form.SubtitleDelayMsForTests);

						// Clean Cache clears stored track preferences and closing does not re-write them.
						StaTestHelper.WaitPumping(form.ClearStoredPlaybackPositionsForTestsAsync());
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				using (var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db")))
				{
					Assert.Null(await db.GetTrackPreferenceAsync(clip));
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task LibVlcPlayback_MultiTrackClip_RemembersSecondAudioSubtitleAndDelays_AcrossRestartAndMove()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var dir = CreateTempDir("live_multitrack");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			var subEng = Path.Combine(dir, "eng_track.srt");
			var subSpa = Path.Combine(dir, "spa_track.srt");
			File.WriteAllText(subEng, "1\r\n00:00:00,000 --> 00:00:18,000\r\nEnglish Subtitle\r\n");
			File.WriteAllText(subSpa, "1\r\n00:00:00,000 --> 00:00:18,000\r\nSpanish Subtitle\r\n");

			var origClip = Path.Combine(dir, "dual_audio.mkv");
			try
			{
				RunFfmpeg(ffmpegExe!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "testsrc=size=320x240:rate=5:duration=20",
					"-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100:duration=20",
					"-f", "lavfi", "-i", "sine=frequency=880:sample_rate=44100:duration=20",
					"-i", subEng,
					"-i", subSpa,
					"-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s",
					"-c:v", "libx264", "-preset", "ultrafast", "-g", "1", "-pix_fmt", "yuv420p",
					"-c:a", "aac",
					"-c:s", "srt",
					"-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=English Tone",
					"-metadata:s:a:1", "language=spa", "-metadata:s:a:1", "title=Spanish Tone",
					"-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=English Sub",
					"-metadata:s:s:1", "language=spa", "-metadata:s:s:1", "title=Spanish Sub",
					"-disposition:a:0", "default", "-disposition:a:1", "0",
					origClip);

				string? origFp = ContentFingerprintHelper.ComputeForFile(origClip);
				Assert.NotNull(origFp);

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				int secondAudioId = -1;
				int secondSubId = -1;

				// Session 1: open dual-audio MKV, pick 2nd audio + 2nd subtitle + delays (+150 ms / -100 ms), close.
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = origClip, Filename = "dual_audio.mkv", Directory = dir, DurationMs = 20_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;

						Assert.True(WaitUntil(() =>
							backend.IsPlaying &&
							backend.GetAudioTracks().Count(t => t.Id >= 0) >= 2 &&
							backend.GetSubtitleTracks().Count(t => t.Id >= 0) >= 2, 15_000),
							"Expected LibVLC to enumerate 2 audio and 2 subtitle tracks.");

						var audioTracks = backend.GetAudioTracks().Where(t => t.Id >= 0).ToList();
						var subTracks = backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
						secondAudioId = audioTracks[1].Id;
						secondSubId = subTracks[1].Id;
						Assert.NotEqual(audioTracks[0].Id, secondAudioId);

						form.SelectAudioTrack(secondAudioId);
						form.SelectSubtitleTrack(secondSubId);
						form.AdjustAudioDelayForTests(3);     // +150 ms
						form.AdjustSubtitleDelayForTests(-2); // -100 ms

						Assert.True(WaitUntil(() =>
							backend.AudioTrackId == secondAudioId &&
							backend.SubtitleTrackId == secondSubId, 5_000),
							$"Failed to switch tracks in Session 1 (audio={backend.AudioTrackId}/{secondAudioId}, sub={backend.SubtitleTrackId}/{secondSubId}).");
						Thread.Sleep(200);
						Application.DoEvents();
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				using (var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db")))
				{
					var saved = await db.GetTrackPreferenceAsync(origClip);
					Assert.NotNull(saved);
					Assert.Equal(secondAudioId, saved!.AudioTrackId);
					Assert.Equal(1, saved.AudioTrackIndex);
					Assert.Equal(secondSubId, saved.SubtitleTrackId);
					Assert.Equal(1, saved.SubtitleTrackIndex);
					Assert.Equal(150, saved.AudioDelayMs);
					Assert.Equal(-100, saved.SubtitleDelayMs);
					Assert.Equal(origFp, saved.ContentFingerprint);
				}

				// Session 2 (restart): reopen same clip -> 2nd audio track, 2nd subtitle track, and delays restored.
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = origClip, Filename = "dual_audio.mkv", Directory = dir, DurationMs = 20_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;

						Assert.True(WaitUntil(() =>
							backend.IsPlaying &&
							backend.AudioTrackId == secondAudioId &&
							backend.SubtitleTrackId == secondSubId &&
							backend.AudioDelayUs == 150_000L &&
							backend.SubtitleDelayUs == -100_000L, 15_000),
							$"Session 2 restart did not restore track/delay prefs (audio={backend.AudioTrackId}/{secondAudioId}, sub={backend.SubtitleTrackId}/{secondSubId}, aDelay={backend.AudioDelayUs}, sDelay={backend.SubtitleDelayUs}).");
						Assert.Equal(150, form.AudioDelayMsForTests);
						Assert.Equal(-100, form.SubtitleDelayMsForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				// Move and rename file to a new folder.
				var movedDir = Path.Combine(dir, "relocated");
				Directory.CreateDirectory(movedDir);
				var movedClip = Path.Combine(movedDir, "moved_dual_audio.mkv");
				File.Move(origClip, movedClip);
				Assert.Equal(origFp, ContentFingerprintHelper.ComputeForFile(movedClip));

				// Session 3 (moved & renamed): reopen moved clip -> 2nd audio, 2nd subtitle, and delays STILL restored.
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = movedClip, Filename = "moved_dual_audio.mkv", Directory = movedDir, DurationMs = 20_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;

						Assert.True(WaitUntil(() =>
							backend.IsPlaying &&
							backend.AudioTrackId == secondAudioId &&
							backend.SubtitleTrackId == secondSubId &&
							backend.AudioDelayUs == 150_000L &&
							backend.SubtitleDelayUs == -100_000L, 15_000),
							$"Session 3 moved file did not restore track/delay prefs (audio={backend.AudioTrackId}/{secondAudioId}, sub={backend.SubtitleTrackId}/{secondSubId}, aDelay={backend.AudioDelayUs}, sDelay={backend.SubtitleDelayUs}).");
						Assert.Equal(150, form.AudioDelayMsForTests);
						Assert.Equal(-100, form.SubtitleDelayMsForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				using (var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db")))
				{
					Assert.Null(await db.GetTrackPreferenceAsync(origClip));
					var movedSaved = await db.GetTrackPreferenceAsync(movedClip);
					Assert.NotNull(movedSaved);
					Assert.Equal(secondAudioId, movedSaved!.AudioTrackId);
					Assert.Equal(secondSubId, movedSaved.SubtitleTrackId);
					Assert.Equal(150, movedSaved.AudioDelayMs);
					Assert.Equal(-100, movedSaved.SubtitleDelayMs);
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task CleanCache_ClearPositions_AndWipe_RespectKeepRememberedTracksChoice()
		{
			var dir = CreateTempDir("cleancache_keep");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			var clip = Path.Combine(dir, "movie.mkv");
			File.WriteAllBytes(clip, Encoding.ASCII.GetBytes("fake-media-bytes"));

			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				var dbPath = Path.Combine(dataDir, "playlist.db");

				using (var db = new PlaylistDatabase(dbPath))
				{
					StaTestHelper.Run(() =>
					{
						using var backend = new FakePlaybackBackend();
						using var form = new MainForm();
						form.InitializeForTestsWithBackend(backend);
						form.AttachPlaylistDatabaseForTests(db);

						var pref = new MediaTrackPreference(clip, 2, 1, "Spanish", 3, 0, "English", "", 150, -100, "2026-12-24T00:00:00Z", "v2:1:a");
						StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(clip, 12_000, 60_000));
						StaTestHelper.WaitPumping(db.AddBookmarkAsync(clip, "Mark", 5_000));
						StaTestHelper.WaitPumping(db.SaveTrackPreferenceAsync(pref));

						// 1. Clear positions keeping remembered tracks.
						StaTestHelper.WaitPumping(form.ClearStoredPlaybackPositionsForTestsAsync(clearTrackPreferences: false));
						Assert.Equal(0L, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(clip)));
						Assert.Empty(StaTestHelper.WaitPumping(db.GetBookmarksAsync(clip)));
						Assert.NotNull(StaTestHelper.WaitPumping(db.GetTrackPreferenceAsync(clip)));

						// 2. Wipe cache keeping remembered tracks.
						StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(clip, 20_000, 60_000));
						StaTestHelper.WaitPumping(db.AddBookmarkAsync(clip, "Mark 2", 8_000));
						StaTestHelper.WaitPumping(form.WipeCacheDataForTestsAsync(clearTrackPreferences: false));
						Assert.Equal(0L, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(clip)));
						Assert.Empty(StaTestHelper.WaitPumping(db.GetBookmarksAsync(clip)));
						Assert.NotNull(StaTestHelper.WaitPumping(db.GetTrackPreferenceAsync(clip)));

						// 3. Clear positions with default (clearTrackPreferences: true) clears tracks too.
						StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(clip, 25_000, 60_000));
						StaTestHelper.WaitPumping(form.ClearStoredPlaybackPositionsForTestsAsync(clearTrackPreferences: true));
						Assert.Null(StaTestHelper.WaitPumping(db.GetTrackPreferenceAsync(clip)));

						// 4. Wipe cache with default (clearTrackPreferences: true) clears tracks too.
						StaTestHelper.WaitPumping(db.SaveTrackPreferenceAsync(pref));
						StaTestHelper.WaitPumping(form.WipeCacheDataForTestsAsync(clearTrackPreferences: true));
						Assert.Null(StaTestHelper.WaitPumping(db.GetTrackPreferenceAsync(clip)));
					});
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void CleanCache_Dialogs_DescribeRememberedTracks_ExposeKeepCheckbox_AndPseudoLocalize()
		{
			var di = new DirectoryInfo(AppContext.BaseDirectory);
			while (di != null && !File.Exists(Path.Combine(di.FullName, "MediaPlayer.sln"))) di = di.Parent;
			Assert.NotNull(di);
			var resxPath = Path.Combine(di!.FullName, "src", "MediaPlayer", "Resources", "Strings.resx");
			var neutral = System.Xml.Linq.XDocument.Load(resxPath).Root!.Elements("data")
				.ToDictionary(e => (string)e.Attribute("name")!, e => e.Element("value")!.Value, StringComparer.Ordinal);

			static bool IsPseudo(string? s) => !string.IsNullOrWhiteSpace(s) && s.StartsWith('[') && s.EndsWith(']') && s.Any(c => c >= '\u00C0' && c <= '\u024F');

			StaTestHelper.Run(() =>
			{
				using var backend = new FakePlaybackBackend();
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);

				var cleanPage = form.BuildCleanCacheDialogPageForTests(1024, 3, 2048);
				Assert.NotNull(cleanPage.Verification);
				Assert.False(cleanPage.Verification!.Checked);
				Assert.Contains("remembered", cleanPage.Verification.Text, StringComparison.OrdinalIgnoreCase);
				var clearLink = cleanPage.Buttons.OfType<TaskDialogCommandLinkButton>().ElementAt(1);
				var deleteLink = cleanPage.Buttons.OfType<TaskDialogCommandLinkButton>().ElementAt(2);
				Assert.Contains("remembered", clearLink.Text, StringComparison.OrdinalIgnoreCase);
				Assert.Contains("remembered", clearLink.DescriptionText, StringComparison.OrdinalIgnoreCase);
				Assert.Contains("remembered", deleteLink.DescriptionText, StringComparison.OrdinalIgnoreCase);

				var confirmPage = form.BuildConfirmDeleteAllDialogPageForTests(3072, keepRememberedTracks: true);
				Assert.NotNull(confirmPage.Verification);
				Assert.True(confirmPage.Verification!.Checked);
				Assert.Contains("remembered", confirmPage.Text, StringComparison.OrdinalIgnoreCase);
				Assert.Contains("remembered", confirmPage.Verification.Text, StringComparison.OrdinalIgnoreCase);

				using var resOverride = UiStrings.OverrideResolverForTests(k =>
					neutral.TryGetValue(k, out var val) ? PseudoLocalizer.Transform(val) : k);

				var pClean = form.BuildCleanCacheDialogPageForTests(1024, 3, 2048);
				Assert.True(IsPseudo(pClean.Caption));
				Assert.True(IsPseudo(pClean.Heading));
				Assert.True(IsPseudo(pClean.Text));
				Assert.True(IsPseudo(pClean.Verification!.Text));
				foreach (var link in pClean.Buttons.OfType<TaskDialogCommandLinkButton>())
				{
					Assert.True(IsPseudo(link.Text));
					Assert.True(IsPseudo(link.DescriptionText));
				}

				var pConfirm = form.BuildConfirmDeleteAllDialogPageForTests(3072, keepRememberedTracks: false);
				Assert.True(IsPseudo(pConfirm.Caption));
				Assert.True(IsPseudo(pConfirm.Heading));
				Assert.True(IsPseudo(pConfirm.Text));
				Assert.True(IsPseudo(pConfirm.Verification!.Text));
				Assert.True(IsPseudo(pConfirm.Buttons.OfType<TaskDialogButton>().First().Text));
			});
		}
	}
}
