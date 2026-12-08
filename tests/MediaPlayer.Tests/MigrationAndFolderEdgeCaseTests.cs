using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class MigrationAndFolderEdgeCaseTests
	{
		// ----------------------------------------------------------------
		// Schema, settings, and playlist migrations (v1.0 / v1.1 -> v1.2)
		// ----------------------------------------------------------------

		[Fact]
		public async Task PlaylistDatabase_MigratesV10AndV11SchemasPreservingExistingRows()
		{
			var tempDir = CreateTempDir();
			try
			{
				// 1. Exact schema shipped in v1.0.0 and v1.1.0:
				//    MediaFiles(FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, LastPlayed TEXT)
				//    with no user_version, no Face* columns, and no FaceSubjects / VideoFaceSubjects tables.
				var v10Path = Path.Combine(tempDir, "playlist_v10_v11.db");
				using (var conn = new SqliteConnection($"Data Source={v10Path};Pooling=False;"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE MediaFiles (
							FilePath TEXT PRIMARY KEY,
							Filename TEXT,
							Directory TEXT,
							DurationMs INTEGER,
							LastPlayed TEXT
						);
						CREATE INDEX idx_media_filename ON MediaFiles(Filename);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed)
						VALUES ('C:\Videos\legacy_v10.mp4', 'legacy_v10.mp4', 'C:\Videos', 12000, '2026-01-01T00:00:00Z');",
						conn);
					cmd.ExecuteNonQuery();
				}

				using (var db = new PlaylistDatabase(v10Path))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, db.GetSchemaVersion());

					var loaded = await db.GetFileAsync(@"C:\Videos\legacy_v10.mp4");
					Assert.NotNull(loaded);
					Assert.Equal("legacy_v10.mp4", loaded!.Filename);
					Assert.Equal(@"C:\Videos", loaded.Directory);
					Assert.Equal(12000, loaded.DurationMs);

					// UpsertFileAsync must succeed against the migrated table (writes LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata).
					Assert.True(await db.UpsertFileAsync(new VideoFileInfo
					{
						FilePath = @"C:\Videos\post_migration_write.mp4",
						Filename = "post_migration_write.mp4",
						Directory = @"C:\Videos",
						DurationMs = 9500,
						Metadata = new Dictionary<string, string> { ["director"] = "Test" }
					}));
					var written = await db.GetFileAsync(@"C:\Videos\post_migration_write.mp4");
					Assert.NotNull(written);
					Assert.Equal("Test", written!.Metadata["director"]);

					// New FaceSubjects / VideoFaceSubjects tables must be ready immediately.
					var emb = new float[16];
					emb[0] = 1f;
					var resolved = await db.ResolveAndSaveVideoSubjectsAsync(
						loaded.FilePath,
						new[]
						{
							new ClassifiedFaceSubject
							{
								SubjectId = 1,
								AppearanceCount = 3,
								EstimatedAge = 35,
								AgeMin = 30,
								AgeMax = 39,
								Gender = "Female",
								Race = "White",
								CentroidEmbedding = emb
							}
						},
						linkAcrossVideos: false);
					Assert.Single(resolved);
					var stored = await db.GetAllFaceSubjectsAsync();
					Assert.Single(stored);
				}

				// 2. Pre-v1.2 schema carrying legacy face columns (with LastPlayed) and v1 demographic labels ("SE Asian", "Latino/Hispanic").
				var v11FacePath = Path.Combine(tempDir, "playlist_v11_face.db");
				using (var conn = new SqliteConnection($"Data Source={v11FacePath};Pooling=False;"))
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
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata)
						VALUES (
							'C:\Videos\legacy_v11.mp4',
							'legacy_v11.mp4',
							'C:\Videos',
							18000,
							'2026-06-01T00:00:00Z',
							'legacyv1hash',
							'Subject 1 (Age 29, Female, SE Asian); Subject 2 (Age 44, Male, Latino/Hispanic)',
							'{""face_scan_hash"":""legacyv1hash"",""face_races"":""SE Asian, Latino/Hispanic"",""face_genders"":""Female, Male"",""face_ages"":""29, 44"",""face_subjects_count"":""2""}'
						);",
						conn);
					cmd.ExecuteNonQuery();
				}

				using (var db = new PlaylistDatabase(v11FacePath))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, db.GetSchemaVersion());
					var loaded = await db.GetFileAsync(@"C:\Videos\legacy_v11.mp4");
					Assert.NotNull(loaded);
					Assert.Equal("SE Asian, Latino/Hispanic", loaded!.Metadata[FaceScanMetadata.RacesKey]);

					// UpsertFileAsync must also succeed on migrated pre-v1.2 face DBs.
					Assert.True(await db.UpsertFileAsync(loaded));

					// Both legacy and canonical names must match without needing re-scan first.
					Assert.True(PlaylistColumns.MatchesFilter(loaded, "race:southeast asian", PlaylistFilterField.All));
					Assert.True(PlaylistColumns.MatchesFilter(loaded, "race:se asian", PlaylistFilterField.All));
					Assert.True(PlaylistColumns.MatchesFilter(loaded, "race:latino", PlaylistFilterField.All));

					// Legacy v1 scan hash must cleanly trigger an upgrade re-scan.
					var v2Options = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true);
					Assert.True(FaceScanMetadata.NeedsScan(loaded.Metadata, "any-current-file-hash", v2Options));
				}
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public void UserSettings_MigratesV10AndV11JsonWithSafeV12Defaults()
		{
			var tempDir = CreateTempDir();
			try
			{
				// v1.0 settings with combined FaceAnalysisEstimateAttributes=true and no v1.2 keys
				var v10SettingsPath = Path.Combine(tempDir, "settings_v10.json");
				File.WriteAllText(v10SettingsPath, @"{
  ""SettingsVersion"": ""1"",
  ""VolumePercent"": 72,
  ""FaceAnalysisEnabled"": false,
  ""FaceAnalysisEstimateAttributes"": true
}");
				var loadedV10 = UserSettings.LoadFromPath(v10SettingsPath);
				Assert.Equal(UserSettings.CurrentSettingsVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), loadedV10.SettingsVersion);
				Assert.Equal(72, loadedV10.VolumePercent);
				Assert.True(loadedV10.FaceAnalysisEstimateAgeGender);
				Assert.True(loadedV10.FaceAnalysisEstimateRace);
				Assert.Null(loadedV10.FaceAnalysisEstimateAttributes);
				Assert.False(loadedV10.FaceAnalysisAutoScanPlaylist);
				Assert.False(loadedV10.FaceAnalysisLinkAcrossVideos);
				Assert.Equal(1.0f, loadedV10.PlaybackRate, precision: 4);

				// v1.1/v1.2 settings with removed legacy detector keys and out-of-range PlaybackRate/VolumePercent
				var v11SettingsPath = Path.Combine(tempDir, "settings_v11.json");
				File.WriteAllText(v11SettingsPath, @"{
  ""SettingsVersion"": ""2"",
  ""Theme"": 1,
  ""VolumePercent"": 180,
  ""PlaybackRate"": 9.5,
  ""FaceAnalysisEnabled"": false,
  ""FaceAnalysisEstimateAgeGender"": false,
  ""FaceAnalysisEstimateRace"": false,
  ""FaceDetectionInputSize"": 9999,
  ""FaceDetectionScoreThreshold"": 9.5,
  ""FaceScanMinFaceSizePx"": -5,
  ""FaceDetectionEnableSmallFaceTiling"": false
}");
				var loadedV11 = UserSettings.LoadFromPath(v11SettingsPath);
				Assert.Equal(UITheme.LightMinimal, loadedV11.Theme);
				Assert.False(loadedV11.FaceAnalysisLinkAcrossVideos);
				Assert.False(loadedV11.FaceAnalysisEstimateRace);
				Assert.Equal(100, loadedV11.VolumePercent);
				Assert.Equal(4.0f, loadedV11.PlaybackRate, precision: 4);
				Assert.Equal(UserSettings.CurrentSettingsVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), loadedV11.SettingsVersion);
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public void PlaylistFiles_ImportsLegacyJsonPlaylistAndRemainsSearchableWithV12Filters()
		{
			var tempDir = CreateTempDir();
			try
			{
				var jsonPath = Path.Combine(tempDir, "legacy_v11_playlist.json");
				File.WriteAllText(jsonPath, @"[
  {
    ""FilePath"": ""C:\\Media\\panel_legacy.mp4"",
    ""Title"": ""Panel 2025"",
    ""DurationMs"": 45000,
    ""Metadata"": {
      ""face_subjects_count"": ""2"",
      ""face_ages"": ""28, 52"",
      ""face_genders"": ""Female, Male"",
      ""face_races"": ""SE Asian, Latino/Hispanic"",
      ""face_subjects_summary"": ""Subject 1 (Age 28, Female, SE Asian); Subject 2 (Age 52, Male, Latino/Hispanic)""
    }
  }
]");

				var entries = PlaylistFiles.Load(jsonPath);
				var entry = Assert.Single(entries);
				Assert.Equal("Panel 2025", entry.Title);
				Assert.NotNull(entry.Metadata);
				Assert.Equal("SE Asian, Latino/Hispanic", entry.Metadata![FaceScanMetadata.RacesKey]);

				var video = new VideoFileInfo
				{
					FilePath = entry.FilePath,
					Filename = Path.GetFileName(entry.FilePath),
					Title = entry.Title ?? string.Empty,
					DurationMs = entry.DurationMs,
					Metadata = new Dictionary<string, string>(entry.Metadata!, StringComparer.OrdinalIgnoreCase)
				};

				Assert.True(PlaylistColumns.MatchesFilter(video, "race:southeast asian", PlaylistFilterField.All));
				Assert.True(PlaylistColumns.MatchesFilter(video, "race:latino_hispanic", PlaylistFilterField.All));
				Assert.True(PlaylistColumns.MatchesFilter(video, "age:25-30", PlaylistFilterField.All));
				Assert.True(PlaylistColumns.MatchesFilter(video, "gender:female", PlaylistFilterField.All));
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		// ----------------------------------------------------------------
		// Folder edge cases: missing, ACL-denied unreadable, disappearing mid-scan
		// ----------------------------------------------------------------

		[Fact]
		public async Task CollectVideoFilesRecursiveAsync_MissingFolder_ReturnsEmptyWithoutThrowing()
		{
			var missingDir = Path.Combine(Path.GetTempPath(), $"DoesNotExist_{Guid.NewGuid():N}");
			var result = await MainForm.CollectVideoFilesRecursiveAsync(missingDir, CancellationToken.None);

			Assert.Empty(result.Files);
			Assert.Equal(0, result.UnreadableDirectories);
			Assert.False(Directory.Exists(missingDir));
		}

		[Fact]
		public async Task CollectVideoFilesRecursiveAsync_AclDeniedSubfolderAndRoot_HandledCleanlyWithoutCrash()
		{
			var tempDir = CreateTempDir();
			var isolatedProfile = Path.Combine(tempDir, "profile");
			var scanRoot = Path.Combine(tempDir, "library");
			var readableDir = Path.Combine(scanRoot, "readable");
			var deniedDir = Path.Combine(scanRoot, "denied");
			Directory.CreateDirectory(isolatedProfile);
			Directory.CreateDirectory(readableDir);
			Directory.CreateDirectory(deniedDir);

			var readableClip = Path.Combine(readableDir, "ok.mp4");
			var hiddenClip = Path.Combine(deniedDir, "secret.mp4");
			File.WriteAllText(readableClip, "video");
			File.WriteAllText(hiddenClip, "video");

			var currentUser = WindowsIdentity.GetCurrent().User!;
			var denyRule = new FileSystemAccessRule(
				currentUser,
				FileSystemRights.ListDirectory | FileSystemRights.ReadData,
				InheritanceFlags.None,
				PropagationFlags.None,
				AccessControlType.Deny);

			void ApplyDeny(string dir)
			{
				var di = new DirectoryInfo(dir);
				var acl = di.GetAccessControl();
				acl.AddAccessRule(denyRule);
				di.SetAccessControl(acl);
			}

			void RemoveDeny(string dir)
			{
				try
				{
					if (!Directory.Exists(dir)) return;
					var di = new DirectoryInfo(dir);
					var acl = di.GetAccessControl();
					acl.RemoveAccessRule(denyRule);
					di.SetAccessControl(acl);
				}
				catch { }
			}

			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(isolatedProfile);
				ApplyDeny(deniedDir);

				// 1. Readable root with one ACL-denied subfolder: readable files discovered, denied subfolder skipped.
				var partial = await MainForm.CollectVideoFilesRecursiveAsync(scanRoot, CancellationToken.None);
				Assert.False(partial.RootUnreadable);
				Assert.Equal(1, partial.UnreadableDirectories);
				var found = Assert.Single(partial.Files);
				Assert.Equal(readableClip, found, ignoreCase: true);

				// 2. ACL-denied root itself: reports RootUnreadable without throwing.
				var rootDenied = await MainForm.CollectVideoFilesRecursiveAsync(deniedDir, CancellationToken.None);
				Assert.True(rootDenied.RootUnreadable);
				Assert.Equal(1, rootDenied.UnreadableDirectories);
				Assert.Empty(rootDenied.Files);
			}
			finally
			{
				RemoveDeny(deniedDir);
				PersistentDiskDatabase.CloseAllForCacheDirectory(Path.Combine(isolatedProfile, "DiskCache"));
				SqliteConnection.ClearAllPools();
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public async Task MediaScanner_FilesDisappearingMidScan_SkipsVanishedFilesAndScansSurvivors()
		{
			var tempDir = CreateTempDir();
			var isolatedProfile = Path.Combine(tempDir, "profile");
			var mediaDir = Path.Combine(tempDir, "media");
			Directory.CreateDirectory(isolatedProfile);
			Directory.CreateDirectory(mediaDir);

			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(isolatedProfile);

				var vanished = Path.Combine(mediaDir, "vanished.mp4");
				var survivor = Path.Combine(mediaDir, "survivor.mp4");
				File.WriteAllBytes(vanished, new byte[] { 0x00, 0x00, 0x00, 0x18 });
				File.WriteAllBytes(survivor, new byte[] { 0x00, 0x00, 0x00, 0x18 });

				// Collect both paths, then delete one before MediaScanner processes the batch (mid-scan removal).
				var discovered = await MainForm.CollectVideoFilesRecursiveAsync(mediaDir, CancellationToken.None);
				Assert.Equal(2, discovered.Files.Count);
				File.Delete(vanished);

				using var scanner = new MediaScanner(null, (_, _) => Task.FromResult(new MediaProbeResult
				{
					DurationMs = 5000,
					Width = 1280,
					Height = 720,
					VideoCodec = "h264"
				}));

				var scanned = await scanner.ScanFilesAsync(discovered.Files, progress: null, CancellationToken.None);
				var only = Assert.Single(scanned);
				Assert.Equal(survivor, only.FilePath, ignoreCase: true);
				Assert.Equal(5000, only.DurationMs);
			}
			finally
			{
				PersistentDiskDatabase.CloseAllForCacheDirectory(Path.Combine(isolatedProfile, "DiskCache"));
				SqliteConnection.ClearAllPools();
				CleanupTempDir(tempDir);
			}
		}

		private static string CreateTempDir()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"MediaPlayerMigration_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void CleanupTempDir(string dir)
		{
			try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
		}
	}
}
