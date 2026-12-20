using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PrivacyAndDataLossTests
	{
		private static float[] MakeUnitVector(int dim, int hotIndex)
		{
			var v = new float[dim];
			v[hotIndex % dim] = 1f;
			return v;
		}

		[Fact]
		public void D7_UpgradedV12SettingsWithFaceEnabled_SuppressesFlagsAndBlocksDownloadsAndLiveLoopUntilConsent()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_d7_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					// Simulate an upgraded v1.2 user whose settings.json had face analysis enabled before consent existed.
					var upgraded = new UserSettings
					{
						SettingsVersion = "3",
						FaceAnalysisEnabled = true,
						FaceAnalysisEstimateAgeGender = true,
						FaceAnalysisEstimateRace = true,
						FaceAnalysisAutoScanPlaylist = true,
						FaceAnalysisLinkAcrossVideos = true,
						FaceAnalysisConsentAccepted = false
					};

					form.ApplyUserSettingsForTests(upgraded);
					Assert.False(form.FaceConsentAccepted);
					Assert.False(form.FaceAnalysisEnabledForTests, "Restored FaceAnalysisEnabled must stay suppressed when FaceAnalysisConsentAccepted is false.");

					// Playback starting MUST NOT initiate model download/loading or live face loop without consent (D-7).
					form.OnPlaybackStartedForFaceAnalysis();
					Assert.False(form.FaceModelSetupStartedForTests, "Playback start must not trigger model preparation/download before consent.");
					Assert.False(form.FaceLiveWorkerRunningForTests, "Playback start must not launch live face loop before consent.");
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void D20_UserSettings_BumpsVersionTo11_AndPreservesNewerFileVersionWithoutDowngrade()
		{
			Assert.Equal(11, UserSettings.CurrentSettingsVersion);
			var defaults = new UserSettings();
			Assert.Equal("11", defaults.SettingsVersion);
			Assert.True(defaults.ShowSeekBarBookmarkTicks);
			Assert.True(defaults.AutoLoadSidecarSubtitles);
			Assert.Empty(defaults.ExtraSubtitleFolders);
			Assert.Null(defaults.SnapshotDirectory);
			Assert.Equal(VideoDeinterlaceMode.Off, defaults.Picture.DeinterlaceMode);

			var fromV4 = new UserSettings
			{
				SettingsVersion = "4",
				VolumePercent = 65
			};
			fromV4.MigrateLegacySettings();
			Assert.Equal("11", fromV4.SettingsVersion);
			Assert.Equal(65, fromV4.VolumePercent);

			var fromV6 = new UserSettings
			{
				SettingsVersion = "6",
				Picture = new PictureAdjustments { Brightness = 1.2f }
			};
			fromV6.MigrateLegacySettings();
			Assert.Equal("11", fromV6.SettingsVersion);
			Assert.Equal(VideoCropPreset.None, fromV6.Picture.CropPreset);
			Assert.False(fromV6.Picture.ZoomToFill);

			var fromV7 = new UserSettings
			{
				SettingsVersion = "7",
				SnapshotDirectory = @"\\server\share\snaps"
			};
			fromV7.MigrateLegacySettings();
			Assert.Equal("11", fromV7.SettingsVersion);
			Assert.True(fromV7.AutoLoadSidecarSubtitles);
			Assert.Null(fromV7.SnapshotDirectory);

			var fromV8 = new UserSettings
			{
				SettingsVersion = "8",
				Picture = new PictureAdjustments { CropPreset = VideoCropPreset.Ratio16x9, DeinterlaceMode = (VideoDeinterlaceMode)99 }
			};
			fromV8.MigrateLegacySettings();
			Assert.Equal("11", fromV8.SettingsVersion);
			Assert.Equal(VideoCropPreset.Ratio16x9, fromV8.Picture.CropPreset);
			Assert.Equal(VideoDeinterlaceMode.Off, fromV8.Picture.DeinterlaceMode);

			var fromV9 = new UserSettings
			{
				SettingsVersion = "9",
				VolumePercent = 55,
				AutoLoadSidecarSubtitles = false
			};
			fromV9.MigrateLegacySettings();
			Assert.Equal("11", fromV9.SettingsVersion);
			Assert.Equal(55, fromV9.VolumePercent);
			Assert.False(fromV9.AutoLoadSidecarSubtitles);
			Assert.Empty(fromV9.ExtraSubtitleFolders);

			var fromV10 = new UserSettings
			{
				SettingsVersion = "10",
				VolumePercent = 48,
				AutoLoadSidecarSubtitles = false
			};
			fromV10.MigrateLegacySettings();
			Assert.Equal("11", fromV10.SettingsVersion);
			Assert.Equal(48, fromV10.VolumePercent);
			Assert.False(fromV10.AutoLoadSidecarSubtitles);
			Assert.True(fromV10.ShowSeekBarBookmarkTicks);

			var newer = new UserSettings
			{
				SettingsVersion = "99",
				PlaybackRate = 12.0f,
				VolumePercent = 250
			};
			newer.MigrateLegacySettings();
			Assert.Equal("99", newer.SettingsVersion);
			Assert.Equal(4.0f, newer.PlaybackRate, precision: 4);
			Assert.Equal(100, newer.VolumePercent);
		}

		[Fact]
		public async Task D1_ClearAllMediaFilesAsync_PreservesStoredAndUserRenamedFaceSubjects()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_d1_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist.db");
			try
			{
				using var db = new PlaylistDatabase(dbPath);
				await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = @"C:\Videos\clip_d1.mp4",
					Filename = "clip_d1.mp4",
					Directory = @"C:\Videos"
				});
				var saved = await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\Videos\clip_d1.mp4",
					new[]
					{
						new ClassifiedFaceSubject
						{
							SubjectId = 1,
							AppearanceCount = 4,
							ScreenTimeMs = 4000,
							CentroidEmbedding = MakeUnitVector(128, 3)
						}
					},
					linkAcrossVideos: false);
				await db.RenameFaceSubjectAsync(saved[0].SubjectKey!, "Dr. Maya Lin");

				// Clear Playlist / Open Playlist (replace) clears MediaFiles ONLY — never destroys stored face subjects (D-1).
				int removed = await db.ClearAllMediaFilesAsync();
				Assert.Equal(1, removed);
				Assert.Empty(await db.GetAllFilesAsync());

				var subjectsAfterClear = await db.GetAllFaceSubjectsAsync();
				Assert.Single(subjectsAfterClear);
				Assert.Equal("Dr. Maya Lin", subjectsAfterClear[0].DisplayName);
				Assert.True(subjectsAfterClear[0].IsUserEdited);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task D8_ClearAllFaceDataCoreAsync_CancelsRunningFaceScanBeforeErasingSoDataDoesNotReappear()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_d8_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist.db");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var db = new PlaylistDatabase(dbPath);
				var scanStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				var scanWasCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

				await Task.Run(() => StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);

					form.BackgroundWorkForTests.Enqueue(BackgroundWorkKind.FaceScan, async (_, ct) =>
					{
						scanStarted.TrySetResult(true);
						try
						{
							// Wait for either cancellation (expected) or timeout (bug: not cancelled -> writes after clear!).
							await Task.Delay(TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false);
							scanWasCancelled.TrySetResult(false);
							await db.ResolveAndSaveVideoSubjectsAsync(
								@"C:\Videos\raced.mp4",
								new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 2, ScreenTimeMs = 2000, CentroidEmbedding = MakeUnitVector(128, 1) } },
								linkAcrossVideos: false).ConfigureAwait(false);
						}
						catch (OperationCanceledException)
						{
							scanWasCancelled.TrySetResult(true);
							throw;
						}
					});

					Assert.True(scanStarted.Task.Wait(TimeSpan.FromSeconds(5)), "Face scan job did not start.");
					var clearTask = form.ClearAllFaceDataCoreAsync();
					StaTestHelper.WaitPumping(clearTask, TimeSpan.FromSeconds(15));
					var (_, errors) = clearTask.GetAwaiter().GetResult();
					Assert.Empty(errors);
					Assert.True(scanWasCancelled.Task.Wait(TimeSpan.FromSeconds(5)), "Face scan job did not finish draining.");
				}));

				Assert.True(await scanWasCancelled.Task, "ClearAllFaceDataCoreAsync must cancel an in-flight FaceScan job before erasing (D-8).");
				Assert.Empty(await db.GetAllFaceSubjectsAsync());
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task D9_ClearAllFaceDataAsync_ThrowsWhenWalCheckpointIsBusy_AndErasesBytesWhileConnectionRemainsOpen()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_d9_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist.db");
			const string sentinelName = "WalCheckpointSentinel_D9_774411";
			try
			{
				using var db = new PlaylistDatabase(dbPath);
				var saved = await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\Videos\secret_d9.mp4",
					new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 2, ScreenTimeMs = 2000, CentroidEmbedding = MakeUnitVector(128, 2) } },
					linkAcrossVideos: false);
				await db.RenameFaceSubjectAsync(saved[0].SubjectKey!, sentinelName);

				// Hold a concurrent WAL read snapshot (deferred transaction) so writes commit cleanly
				// while PRAGMA wal_checkpoint(TRUNCATE) MUST report busy=1 (D-9).
				using (var blocker = new SqliteConnection($"Data Source={dbPath};Pooling=False;"))
				{
					blocker.Open();
					using var readTxn = blocker.BeginTransaction(deferred: true);
					using (var sel = new SqliteCommand("SELECT COUNT(*) FROM FaceSubjects;", blocker, readTxn))
					{
						_ = sel.ExecuteScalar();
					}

					await Assert.ThrowsAsync<IOException>(() => db.ClearAllFaceDataAsync());
					readTxn.Commit();
				}

				// Once the concurrent reader releases its snapshot, ClearAllFaceDataAsync succeeds and truncates WAL WHILE db stays open!
				await db.ClearAllFaceDataAsync();

				var sentinelBytes = Encoding.UTF8.GetBytes(sentinelName);
				// Read with FileShare.ReadWrite while db connection is STILL OPEN (non-vacuous WAL check).
				byte[] openDbBytes;
				using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
				using (var ms = new MemoryStream())
				{
					fs.CopyTo(ms);
					openDbBytes = ms.ToArray();
				}
				Assert.True(openDbBytes.AsSpan().IndexOf(sentinelBytes) < 0, "Cleared sentinel must be absent from playlist.db while connection is still open.");

				var walPath = dbPath + "-wal";
				if (File.Exists(walPath))
				{
					byte[] openWalBytes;
					using (var fs = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
					using (var ms = new MemoryStream())
					{
						fs.CopyTo(ms);
						openWalBytes = ms.ToArray();
					}
					Assert.True(openWalBytes.Length == 0 || openWalBytes.AsSpan().IndexOf(sentinelBytes) < 0,
						"Cleared sentinel must be absent from playlist.db-wal while connection is still open.");
				}
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void LegacyPlaintextEmbeddings_AreReencryptedWithDpapiAndVacuumedOnOpen()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_legacy_plain_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist.db");
			try
			{
				// Build a legacy v1.2 database with an unencrypted float32 embedding blob (no MPDP header).
				var rawFloats = new float[16];
				for (int i = 0; i < rawFloats.Length; i++) rawFloats[i] = 0.123456f + (i * 0.03125f);
				var plaintextBlob = MemoryMarshal.AsBytes(rawFloats.AsSpan()).ToArray();

				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, LastPlayed TEXT, FaceScanHash TEXT, FaceSubjectsSummary TEXT, Metadata TEXT);
						CREATE TABLE FaceSubjects (
							SubjectKey TEXT PRIMARY KEY, DisplayName TEXT NOT NULL DEFAULT '', MergedIntoKey TEXT,
							EmbeddingBlob BLOB, EmbeddingDim INTEGER NOT NULL DEFAULT 0, SampleCount INTEGER NOT NULL DEFAULT 0,
							IsUserEdited INTEGER NOT NULL DEFAULT 0, AttributesSummary TEXT NOT NULL DEFAULT '',
							CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL
						);
						CREATE TABLE VideoFaceSubjects (
							FilePath TEXT NOT NULL, LocalSubjectId INTEGER NOT NULL, SubjectKey TEXT NOT NULL,
							DisplayName TEXT NOT NULL DEFAULT '', EmbeddingBlob BLOB, AppearanceCount INTEGER NOT NULL DEFAULT 0,
							ScreenTimeMs INTEGER NOT NULL DEFAULT 0, FirstSeenMs INTEGER NOT NULL DEFAULT 0, LastSeenMs INTEGER NOT NULL DEFAULT 0,
							PRIMARY KEY (FilePath, LocalSubjectId)
						);", conn);
					cmd.ExecuteNonQuery();

					using var insFs = new SqliteCommand(
						"INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, CreatedUtc, UpdatedUtc) VALUES ('vid:abc:1', 'LegacyUser', @Blob, 16, 2, 1, '2026-12-06T00:00:00Z', '2026-12-06T00:00:00Z');",
						conn);
					insFs.Parameters.AddWithValue("@Blob", plaintextBlob);
					insFs.ExecuteNonQuery();

					using var insVfs = new SqliteCommand(
						"INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey, DisplayName, EmbeddingBlob, AppearanceCount) VALUES ('C:\\Videos\\leg.mp4', 1, 'vid:abc:1', 'LegacyUser', @Blob, 2);",
						conn);
					insVfs.Parameters.AddWithValue("@Blob", plaintextBlob);
					insVfs.ExecuteNonQuery();
				}

				using (var db = new PlaylistDatabase(dbPath))
				{
					// Inspect stored blobs directly in SQLite while db is open — both tables must now be DPAPI-protected.
					using var checkConn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False;");
					checkConn.Open();
					using var c1 = new SqliteCommand("SELECT EmbeddingBlob FROM FaceSubjects WHERE SubjectKey = 'vid:abc:1';", checkConn);
					var fsBlob = (byte[])c1.ExecuteScalar()!;
					Assert.True(FaceSubjectRegistry.IsProtectedEmbeddingBlob(fsBlob), "Legacy plaintext FaceSubjects.EmbeddingBlob must be re-encrypted with DPAPI on open.");
					Assert.Equal(rawFloats, FaceSubjectRegistry.DeserializeEmbedding(fsBlob));

					using var c2 = new SqliteCommand("SELECT EmbeddingBlob FROM VideoFaceSubjects WHERE SubjectKey = 'vid:abc:1';", checkConn);
					var vfsBlob = (byte[])c2.ExecuteScalar()!;
					Assert.True(FaceSubjectRegistry.IsProtectedEmbeddingBlob(vfsBlob), "Legacy plaintext VideoFaceSubjects.EmbeddingBlob must be re-encrypted with DPAPI on open.");
					Assert.Equal(rawFloats, FaceSubjectRegistry.DeserializeEmbedding(vfsBlob));
				}

				// Raw plaintext float byte pattern must also be absent from the database file after one-time VACUUM.
				var dbBytes = File.ReadAllBytes(dbPath);
				Assert.True(dbBytes.AsSpan().IndexOf(plaintextBlob) < 0, "Legacy plaintext embedding bytes must not remain in playlist.db free pages after migration VACUUM.");
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task D10_CrossModelRescan_ArcFace512ToSFace128_PreservesUserRenamedSubjectAndMigratesEmbedding()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_d10_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist.db");
			try
			{
				using var db = new PlaylistDatabase(dbPath);
				const string videoPath = @"C:\Videos\interview_upgrade.mp4";

				// v1.2 scan stored a 512-d ArcFace embedding and user renamed it.
				var v12Saved = await db.ResolveAndSaveVideoSubjectsAsync(
					videoPath,
					new[]
					{
						new ClassifiedFaceSubject
						{
							SubjectId = 1,
							AppearanceCount = 5,
							ScreenTimeMs = 8000,
							CentroidEmbedding = MakeUnitVector(512, 7)
						}
					},
					linkAcrossVideos: false);
				await db.RenameFaceSubjectAsync(v12Saved[0].SubjectKey!, "Dr. Maya Lin");

				// v1.3 rescan produces a 128-d SFace embedding for the same video (dimension mismatch!).
				var sfaceEmb = MakeUnitVector(128, 4);
				var v13Resolved = await db.ResolveAndSaveVideoSubjectsAsync(
					videoPath,
					new[]
					{
						new ClassifiedFaceSubject
						{
							SubjectId = 1,
							AppearanceCount = 6,
							ScreenTimeMs = 8200,
							CentroidEmbedding = sfaceEmb
						}
					},
					linkAcrossVideos: false);

				Assert.Single(v13Resolved);
				Assert.Equal("Dr. Maya Lin", v13Resolved[0].DisplayName);
				Assert.Equal(v12Saved[0].SubjectKey, v13Resolved[0].SubjectKey);

				var stored = await db.GetAllFaceSubjectsAsync();
				Assert.Single(stored);
				Assert.Equal("Dr. Maya Lin", stored[0].DisplayName);
				Assert.True(stored[0].IsUserEdited);
				Assert.Equal(128, stored[0].Embedding.Length);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task D2_D3_AddPersistsImmediatelyAndClearCancelsRunningMediaScanWithoutResurrection()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_d2_d3_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist.db");
			var mediaFile = Path.Combine(tempDir, "clip_d2.mp4");
			await File.WriteAllBytesAsync(mediaFile, new byte[] { 0, 1, 2, 3 });
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var db = new PlaylistDatabase(dbPath);
				var probeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				var releaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				using var scanner = new MediaScanner(null, async (_, ct) =>
				{
					probeEntered.TrySetResult(true);
					await releaseProbe.Task.WaitAsync(ct).ConfigureAwait(false);
					return new MediaProbeResult { DurationMs = 5000, VideoCodec = "h264" };
				});

				await Task.Run(() => StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachScannerForTests(scanner);
					form.AttachPlaylistDatabaseForTests(db);

					StaTestHelper.WaitPumping(form.ProcessPlaylistEntriesForTestsAsync(new[] { new PlaylistEntry { FilePath = mediaFile } }, replace: false));
					StaTestHelper.WaitPumping(probeEntered.Task, TimeSpan.FromSeconds(5));

					// D-3: File MUST already be persisted in playlist.db BEFORE the async probe scan completes!
					var duringScan = db.GetAllFilesAsync().GetAwaiter().GetResult();
					Assert.Single(duringScan);
					Assert.Equal(mediaFile, duringScan[0].FilePath, StringComparer.OrdinalIgnoreCase);

					// D-2: Clearing playlist mid-scan must cancel MediaScan and prevent cleared files from reappearing!
					var clearTask = form.ClearPlaylistForTestsAsync();
					releaseProbe.TrySetResult(true);
					StaTestHelper.WaitPumping(clearTask, TimeSpan.FromSeconds(15));
					StaTestHelper.WaitPumping(
						form.BackgroundWorkForTests.WaitForKindIdleAsync(BackgroundWorkKind.MediaScan, TimeSpan.FromSeconds(5)),
						TimeSpan.FromSeconds(10));
				}));

				Assert.Empty(await db.GetAllFilesAsync());
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task D4_Rule7_ExactV12SchemaMigrates13ColumnsAndDoesNotAutoRestoreUnprunedLegacyHistory()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_d4_v12_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist_v12.db");
			try
			{
				// Exact schema shipped in v1.2.0 (tag ead1457): user_version=0, no structured attribute columns on VideoFaceSubjects.
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE MediaFiles (
							FilePath TEXT PRIMARY KEY,
							Filename TEXT,
							Directory TEXT,
							DurationMs INTEGER,
							LastPlayed TEXT,
							FaceScanHash TEXT,
							FaceSubjectsSummary TEXT,
							Metadata TEXT
						);
						CREATE INDEX idx_media_filename ON MediaFiles(Filename);
						CREATE INDEX idx_media_facescanhash ON MediaFiles(FaceScanHash);
						CREATE INDEX idx_media_facesubjects ON MediaFiles(FaceSubjectsSummary);
						CREATE TABLE FaceSubjects (
							SubjectKey TEXT PRIMARY KEY,
							DisplayName TEXT NOT NULL DEFAULT '',
							MergedIntoKey TEXT,
							EmbeddingBlob BLOB,
							EmbeddingDim INTEGER NOT NULL DEFAULT 0,
							SampleCount INTEGER NOT NULL DEFAULT 0,
							IsUserEdited INTEGER NOT NULL DEFAULT 0,
							AttributesSummary TEXT NOT NULL DEFAULT '',
							CreatedUtc TEXT NOT NULL,
							UpdatedUtc TEXT NOT NULL
						);
						CREATE TABLE VideoFaceSubjects (
							FilePath TEXT NOT NULL,
							LocalSubjectId INTEGER NOT NULL,
							SubjectKey TEXT NOT NULL,
							DisplayName TEXT NOT NULL DEFAULT '',
							EmbeddingBlob BLOB,
							AppearanceCount INTEGER NOT NULL DEFAULT 0,
							ScreenTimeMs INTEGER NOT NULL DEFAULT 0,
							FirstSeenMs INTEGER NOT NULL DEFAULT 0,
							LastSeenMs INTEGER NOT NULL DEFAULT 0,
							PRIMARY KEY (FilePath, LocalSubjectId)
						);
						CREATE INDEX idx_vfs_subjectkey ON VideoFaceSubjects(SubjectKey);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata)
						VALUES ('C:\Videos\old_history_1.mp4', 'old_history_1.mp4', 'C:\Videos', 10000, '2026-12-06T00:00:00Z', 'h1', '1 subject', '{}');
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata)
						VALUES ('C:\Videos\old_history_2.mp4', 'old_history_2.mp4', 'C:\Videos', 20000, '2026-12-06T01:00:00Z', 'h2', '', '{}');",
						conn);
					cmd.ExecuteNonQuery();
				}

				using var db = new PlaylistDatabase(dbPath);
				Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, db.GetSchemaVersion());
				Assert.True(PlaylistDatabase.CurrentSchemaVersion >= 4);

				// D-4: Unpruned v1.0-v1.2 history rows must NOT auto-restore into the active playlist on first upgrade!
				Assert.Empty(await db.GetAllFilesAsync());

				// Historical metadata rows remain queryable via GetFileAsync.
				var legacyRow = await db.GetFileAsync(@"C:\Videos\old_history_1.mp4");
				Assert.NotNull(legacyRow);
				Assert.Equal("old_history_1.mp4", legacyRow!.Filename);

				// All 13 structured attribute columns on VideoFaceSubjects must be migrated and writable (Rule 7).
				var resolved = await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\Videos\old_history_1.mp4",
					new[]
					{
						new ClassifiedFaceSubject
						{
							SubjectId = 1,
							AppearanceCount = 3,
							ScreenTimeMs = 4500,
							EstimatedAge = 34,
							AgeMin = 26,
							AgeMax = 42,
							AgeBucket = "30-39",
							AgeConfidence = 0.82f,
							AgeUncertain = false,
							Gender = "Female",
							GenderConfidence = 0.96f,
							GenderUncertain = false,
							Race = "White",
							RaceConfidence = 0.91f,
							RaceUncertain = false,
							CentroidEmbedding = MakeUnitVector(128, 0)
						}
					},
					linkAcrossVideos: false);
				Assert.Single(resolved);

				// Newly added file IS restored by GetAllFilesAsync().
				await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = @"C:\Videos\new_active.mp4",
					Filename = "new_active.mp4",
					Directory = @"C:\Videos",
					DurationMs = 7000
				});
				var active = await db.GetAllFilesAsync();
				Assert.Single(active);
				Assert.Equal(@"C:\Videos\new_active.mp4", active[0].FilePath);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
