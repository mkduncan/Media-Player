using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaPlayer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class FingerprintV2Schema8Tests
	{
		private static byte[] MakeBytes(int seed, int length)
		{
			var buf = new byte[length];
			new Random(seed).NextBytes(buf);
			return buf;
		}

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try { Directory.Delete(dir, recursive: true); } catch { }
		}

		private static string QuerySingleString(string dbPath, string sql, params (string Name, object Value)[] parameters)
		{
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
			return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
		}

		[Fact]
		public async Task ContentFingerprintHelper_V2_Samples25_50_75Percent_AndSeparatesMiddleOnlyDifferences()
		{
			var dir = CreateTempDir("fpv2_samples");
			try
			{
				Assert.Equal((null, null), ContentFingerprintHelper.ComputeFingerprintsForFile(null));
				Assert.Equal((null, null), ContentFingerprintHelper.ComputeFingerprintsForFile("   "));
				Assert.Equal((null, null), ContentFingerprintHelper.ComputeFingerprintsForFile(@"\\server\share\v.mkv"));
				Assert.Equal((null, null), ContentFingerprintHelper.ComputeFingerprintsForFile(Path.Combine(dir, "missing.mkv")));

				var emptyPath = Path.Combine(dir, "empty.bin");
				File.WriteAllBytes(emptyPath, Array.Empty<byte>());
				Assert.Null(ContentFingerprintHelper.ComputeForFile(emptyPath));
				Assert.Null(ContentFingerprintHelper.ComputeV1ForFile(emptyPath));

				// Boundary sizes: <= 64 KiB, exact 64 KiB, 64 KiB + 1, 100 KiB
				foreach (int size in new[] { 1024, ContentFingerprintHelper.ChunkSizeBytes, ContentFingerprintHelper.ChunkSizeBytes + 1, 100 * 1024 })
				{
					var p = Path.Combine(dir, $"sz_{size}.bin");
					File.WriteAllBytes(p, MakeBytes(size, size));
					var (v2, v1) = await ContentFingerprintHelper.ComputeFingerprintsForFileAsync(p);
					Assert.NotNull(v2);
					Assert.NotNull(v1);
					Assert.StartsWith($"v2:{size}:", v2, StringComparison.Ordinal);
					Assert.StartsWith($"v1:{size}:", v1, StringComparison.Ordinal);
					Assert.Equal(v2, ContentFingerprintHelper.ComputeForFile(p));
					Assert.Equal(v1, ContentFingerprintHelper.ComputeV1ForFile(p));
				}

				// 512 KiB files differing ONLY at 25%, 50%, or 75% share identical v1 yet get distinct v2 fingerprints
				const int size512 = 512 * 1024;
				var baseBytes = MakeBytes(42, size512);
				var basePath = Path.Combine(dir, "base.mkv");
				File.WriteAllBytes(basePath, baseBytes);
				var (baseV2, baseV1) = ContentFingerprintHelper.ComputeFingerprintsForFile(basePath);
				Assert.StartsWith($"v2:{size512}:", baseV2, StringComparison.Ordinal);
				Assert.StartsWith($"v1:{size512}:", baseV1, StringComparison.Ordinal);

				foreach (int offset in new[] { size512 / 4, size512 / 2, (size512 / 4) * 3 })
				{
					var mutated = (byte[])baseBytes.Clone();
					mutated[offset] ^= 0x5A;
					var mutPath = Path.Combine(dir, $"diff_{offset}.mkv");
					File.WriteAllBytes(mutPath, mutated);
					var (mutV2, mutV1) = ContentFingerprintHelper.ComputeFingerprintsForFile(mutPath);
					Assert.Equal(baseV1, mutV1);
					Assert.NotEqual(baseV2, mutV2);
				}

				// Identical content produces identical v2 fingerprint even with different filename
				var copyPath = Path.Combine(dir, "base_copy.mkv");
				File.WriteAllBytes(copyPath, baseBytes);
				Assert.Equal(baseV2, ContentFingerprintHelper.ComputeForFile(copyPath));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void TwoFilesDifferingOnlyInMiddle_KeepSeparateBookmarks_AndIdenticalCopyKeepsItsOwn()
		{
			var dir = CreateTempDir("fpv2_sep");
			var dataDir = Path.Combine(dir, "profile");
			Directory.CreateDirectory(dataDir);
			try
			{
				const int size512 = 512 * 1024;
				var bytesA = MakeBytes(77, size512);
				var bytesB = (byte[])bytesA.Clone();
				bytesB[size512 / 2] ^= 0xFF;

				var fileA = Path.Combine(dir, "fileA.mkv");
				var fileB = Path.Combine(dir, "fileB.mkv");
				var fileACopy = Path.Combine(dir, "fileA_copy.mkv");
				File.WriteAllBytes(fileA, bytesA);
				File.WriteAllBytes(fileB, bytesB);
				File.WriteAllBytes(fileACopy, bytesA);

				Assert.Equal(ContentFingerprintHelper.ComputeV1ForFile(fileA), ContentFingerprintHelper.ComputeV1ForFile(fileB));
				Assert.NotEqual(ContentFingerprintHelper.ComputeForFile(fileA), ContentFingerprintHelper.ComputeForFile(fileB));
				Assert.Equal(ContentFingerprintHelper.ComputeForFile(fileA), ContentFingerprintHelper.ComputeForFile(fileACopy));

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					using var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db"));
					using var backend = new FakePlaybackBackend { Length = 120_000, HasMedia = true };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = fileA, Filename = "fileA.mkv", Directory = dir, DurationMs = 120_000 },
						new VideoFileInfo { FilePath = fileB, Filename = "fileB.mkv", Directory = dir, DurationMs = 120_000 },
						new VideoFileInfo { FilePath = fileACopy, Filename = "fileA_copy.mkv", Directory = dir, DurationMs = 120_000 }
					});

					// Open fileA and add a bookmark
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Alpha Mark", 12_000)));

					// Open fileB (identical size & head/tail, differs only in middle) -> MUST NOT inherit Alpha Mark
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
					var bInitial = StaTestHelper.WaitPumping(db.GetBookmarksAsync(fileB));
					Assert.Empty(bInitial);
					Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Beta Mark", 30_000)));

					// Open fileA_copy (identical bytes, fileA still exists) -> gets its own independent copy of Alpha Mark
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(2));
					var copyInitial = StaTestHelper.WaitPumping(db.GetBookmarksAsync(fileACopy));
					Assert.Single(copyInitial);
					Assert.Equal("Alpha Mark", copyInitial[0].Name);
					Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Copy Only", 45_000)));
					Assert.True(StaTestHelper.WaitPumping(db.DeleteBookmarkAsync(copyInitial[0].Id)));

					// Verify complete independence across all three files
					var aFinal = StaTestHelper.WaitPumping(db.GetBookmarksAsync(fileA));
					var bFinal = StaTestHelper.WaitPumping(db.GetBookmarksAsync(fileB));
					var copyFinal = StaTestHelper.WaitPumping(db.GetBookmarksAsync(fileACopy));

					Assert.Equal(new[] { "Alpha Mark" }, aFinal.Select(x => x.Name).ToArray());
					Assert.Equal(new[] { "Beta Mark" }, bFinal.Select(x => x.Name).ToArray());
					Assert.Equal(new[] { "Copy Only" }, copyFinal.Select(x => x.Name).ToArray());
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task V1100DatabaseWithBookmarks_OpensUnderSchema8Intact_RekeysOnNextOpen_AndHandlesLegacyMoveCopyParkImport()
		{
			var dir = CreateTempDir("fpv2_mig8");
			var dataDir = Path.Combine(dir, "profile");
			Directory.CreateDirectory(dataDir);
			var dbPath = Path.Combine(dataDir, "playlist.db");

			try
			{
				const int size512 = 512 * 1024;
				var unmovedFile = Path.Combine(dir, "unmoved.mkv");
				var oldMovedFile = Path.Combine(dir, "was_here.mkv");
				var newMovedFile = Path.Combine(dir, "moved_after_upgrade.mkv");
				var copySrcFile = Path.Combine(dir, "copy_src.mkv");
				var copyDstFile = Path.Combine(dir, "copy_dst.mkv");
				var parkedFile = Path.Combine(dir, "parked_clip.mkv");
				var importMatchFile = Path.Combine(dir, "import_match.mkv");
				var importMismatchFile = Path.Combine(dir, "import_mismatch.mkv");

				File.WriteAllBytes(unmovedFile, MakeBytes(1, size512));
				var movedBytes = MakeBytes(2, size512);
				File.WriteAllBytes(newMovedFile, movedBytes); // oldMovedFile intentionally missing
				var copyBytes = MakeBytes(3, size512);
				File.WriteAllBytes(copySrcFile, copyBytes);
				File.WriteAllBytes(copyDstFile, copyBytes);
				var parkedBytes = MakeBytes(4, size512);
				File.WriteAllBytes(parkedFile, parkedBytes);
				var importMatchBytes = MakeBytes(5, size512);
				File.WriteAllBytes(importMatchFile, importMatchBytes);
				var importMismatchBytes = MakeBytes(6, size512);
				File.WriteAllBytes(importMismatchFile, importMismatchBytes);

				var (unmovedV2, unmovedV1) = ContentFingerprintHelper.ComputeFingerprintsForFile(unmovedFile);
				var (movedV2, movedV1) = ContentFingerprintHelper.ComputeFingerprintsForFile(newMovedFile);
				var (copyV2, copyV1) = ContentFingerprintHelper.ComputeFingerprintsForFile(copySrcFile);
				var (parkedV2, parkedV1) = ContentFingerprintHelper.ComputeFingerprintsForFile(parkedFile);
				var (importMatchV2, importMatchV1) = ContentFingerprintHelper.ComputeFingerprintsForFile(importMatchFile);
				var wrongV1 = ContentFingerprintHelper.ComputeV1ForFile(unmovedFile)!;

				// Build exact v1.10.0 schema v7 playlist.db with v1 fingerprints
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = conn.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, LastPlayed TEXT, FaceScanHash TEXT, FaceSubjectsSummary TEXT, Metadata TEXT, InPlaylist INTEGER NOT NULL DEFAULT 1);
						CREATE TABLE FaceSubjects (SubjectKey TEXT PRIMARY KEY, DisplayName TEXT NOT NULL DEFAULT '', MergedIntoKey TEXT, EmbeddingBlob BLOB, EmbeddingDim INTEGER NOT NULL DEFAULT 0, SampleCount INTEGER NOT NULL DEFAULT 0, IsUserEdited INTEGER NOT NULL DEFAULT 0, AttributesSummary TEXT NOT NULL DEFAULT '', CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
						CREATE TABLE VideoFaceSubjects (FilePath TEXT NOT NULL, LocalSubjectId INTEGER NOT NULL, SubjectKey TEXT NOT NULL, DisplayName TEXT NOT NULL DEFAULT '', EmbeddingBlob BLOB, AppearanceCount INTEGER NOT NULL DEFAULT 0, ScreenTimeMs INTEGER NOT NULL DEFAULT 0, FirstSeenMs INTEGER NOT NULL DEFAULT 0, LastSeenMs INTEGER NOT NULL DEFAULT 0, EstimatedAge INTEGER, AgeMin INTEGER, AgeMax INTEGER, AgeBucket TEXT NOT NULL DEFAULT '', AgeConfidence REAL NOT NULL DEFAULT 0, AgeUncertain INTEGER NOT NULL DEFAULT 0, Gender TEXT NOT NULL DEFAULT '', GenderConfidence REAL NOT NULL DEFAULT 0, GenderUncertain INTEGER NOT NULL DEFAULT 0, Race TEXT NOT NULL DEFAULT '', RaceConfidence REAL NOT NULL DEFAULT 0, RaceUncertain INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (FilePath, LocalSubjectId));
						CREATE TABLE PlaybackPositions (FilePath TEXT PRIMARY KEY, PositionMs INTEGER NOT NULL DEFAULT 0, DurationMs INTEGER NOT NULL DEFAULT 0, UpdatedUtc TEXT NOT NULL, ContentFingerprint TEXT NOT NULL DEFAULT '');
						CREATE TABLE Bookmarks (Id INTEGER PRIMARY KEY AUTOINCREMENT, FilePath TEXT NOT NULL, Name TEXT NOT NULL, PositionMs INTEGER NOT NULL DEFAULT 0, CreatedUtc TEXT NOT NULL, ContentFingerprint TEXT NOT NULL DEFAULT '');
						CREATE INDEX idx_bookmarks_filepath ON Bookmarks(FilePath, PositionMs ASC);
						CREATE INDEX idx_playbackpos_fp ON PlaybackPositions(ContentFingerprint);
						CREATE INDEX idx_bookmarks_fp ON Bookmarks(ContentFingerprint);
						PRAGMA user_version = 7;";
					cmd.ExecuteNonQuery();

					using var insPos = conn.CreateCommand();
					insPos.CommandText = "INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (@P, @Pos, 120000, '2026-12-19T12:00:00Z', @Fp);";
					var pPath = insPos.Parameters.Add("@P", SqliteType.Text);
					var pPos = insPos.Parameters.Add("@Pos", SqliteType.Integer);
					var pFp = insPos.Parameters.Add("@Fp", SqliteType.Text);

					pPath.Value = unmovedFile; pPos.Value = 20_000L; pFp.Value = unmovedV1!; insPos.ExecuteNonQuery();
					pPath.Value = oldMovedFile; pPos.Value = 30_000L; pFp.Value = movedV1!; insPos.ExecuteNonQuery();
					pPath.Value = copySrcFile; pPos.Value = 40_000L; pFp.Value = copyV1!; insPos.ExecuteNonQuery();

					using var insBm = conn.CreateCommand();
					insBm.CommandText = "INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@P, @N, @Pos, '2026-12-19T12:00:00Z', @Fp);";
					var bPath = insBm.Parameters.Add("@P", SqliteType.Text);
					var bName = insBm.Parameters.Add("@N", SqliteType.Text);
					var bPos = insBm.Parameters.Add("@Pos", SqliteType.Integer);
					var bFp = insBm.Parameters.Add("@Fp", SqliteType.Text);

					bPath.Value = unmovedFile; bName.Value = "Unmoved 1"; bPos.Value = 10_000L; bFp.Value = unmovedV1!; insBm.ExecuteNonQuery();
					bPath.Value = unmovedFile; bName.Value = "Unmoved 2"; bPos.Value = 25_000L; bFp.Value = unmovedV1!; insBm.ExecuteNonQuery();
					bPath.Value = oldMovedFile; bName.Value = "Moved Mark"; bPos.Value = 15_000L; bFp.Value = movedV1!; insBm.ExecuteNonQuery();
					bPath.Value = copySrcFile; bName.Value = "Copy Mark"; bPos.Value = 18_000L; bFp.Value = copyV1!; insBm.ExecuteNonQuery();
					bPath.Value = $"fingerprint:{parkedV1}"; bName.Value = "Parked Mark"; bPos.Value = 22_000L; bFp.Value = parkedV1!; insBm.ExecuteNonQuery();
				}

				// Opening under schema 10 preserves EVERY bookmark and playback position intact
				using (var db = new PlaylistDatabase(dbPath))
				{
					Assert.Equal(10, PlaylistDatabase.CurrentSchemaVersion);
					Assert.Equal(10, db.GetSchemaVersion());
					Assert.Equal(2, (await db.GetBookmarksAsync(unmovedFile)).Count);
					Assert.Single(await db.GetBookmarksAsync(oldMovedFile));
					Assert.Single(await db.GetBookmarksAsync(copySrcFile));
					Assert.Single(await db.GetBookmarksAsync($"fingerprint:{parkedV1}"));
					Assert.Equal(20_000L, await db.GetPlaybackPositionAsync(unmovedFile));
					Assert.Equal(30_000L, await db.GetPlaybackPositionAsync(oldMovedFile));
					Assert.Equal(40_000L, await db.GetPlaybackPositionAsync(copySrcFile));
				}

				// Opening each file in MainForm re-keys its rows from v1 -> v2 without losing any data
				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					using var db = new PlaylistDatabase(dbPath);
					using var backend = new FakePlaybackBackend { Length = 120_000, HasMedia = true };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = unmovedFile, Filename = "unmoved.mkv", Directory = dir, DurationMs = 120_000 },
						new VideoFileInfo { FilePath = newMovedFile, Filename = "moved_after_upgrade.mkv", Directory = dir, DurationMs = 120_000 },
						new VideoFileInfo { FilePath = copyDstFile, Filename = "copy_dst.mkv", Directory = dir, DurationMs = 120_000 },
						new VideoFileInfo { FilePath = parkedFile, Filename = "parked_clip.mkv", Directory = dir, DurationMs = 120_000 }
					});

					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(2));
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(3));

					Assert.Equal(new[] { "Unmoved 1", "Unmoved 2" }, StaTestHelper.WaitPumping(db.GetBookmarksAsync(unmovedFile)).Select(b => b.Name));
					Assert.Equal(new[] { "Moved Mark" }, StaTestHelper.WaitPumping(db.GetBookmarksAsync(newMovedFile)).Select(b => b.Name));
					Assert.Empty(StaTestHelper.WaitPumping(db.GetBookmarksAsync(oldMovedFile)));
					Assert.Equal(new[] { "Copy Mark" }, StaTestHelper.WaitPumping(db.GetBookmarksAsync(copySrcFile)).Select(b => b.Name));
					Assert.Equal(new[] { "Copy Mark" }, StaTestHelper.WaitPumping(db.GetBookmarksAsync(copyDstFile)).Select(b => b.Name));
					Assert.Equal(new[] { "Parked Mark" }, StaTestHelper.WaitPumping(db.GetBookmarksAsync(parkedFile)).Select(b => b.Name));
					Assert.Empty(StaTestHelper.WaitPumping(db.GetBookmarksAsync($"fingerprint:{parkedV1}")));
				});

				// Confirm stored fingerprints in SQLite were re-keyed to v2
				Assert.Equal(unmovedV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P LIMIT 1;", ("@P", unmovedFile)));
				Assert.Equal(unmovedV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM PlaybackPositions WHERE FilePath = @P;", ("@P", unmovedFile)));
				Assert.Equal(movedV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P LIMIT 1;", ("@P", newMovedFile)));
				Assert.Equal(movedV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM PlaybackPositions WHERE FilePath = @P;", ("@P", newMovedFile)));
				Assert.Equal(copyV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P LIMIT 1;", ("@P", copyDstFile)));
				Assert.Equal(copyV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM PlaybackPositions WHERE FilePath = @P;", ("@P", copyDstFile)));
				Assert.Equal(parkedV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P LIMIT 1;", ("@P", parkedFile)));
				// Original copy_src remains intact with its bookmark
				Assert.Equal(copyV1, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P LIMIT 1;", ("@P", copySrcFile)));

				// Import v1.10.0-exported v1 bookmarks: matching file upgrades to v2, mismatch parks under fingerprint:v1:...
				using (var db = new PlaylistDatabase(dbPath))
				{
					int imported = await db.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(
							importMatchFile,
							importMatchV1,
							new List<PlaylistBookmarkEntry> { new() { Name = "V1 Export Match", PositionMs = 11_000 } }),
						new PlaylistDatabase.BookmarkImportItem(
							importMismatchFile,
							wrongV1,
							new List<PlaylistBookmarkEntry> { new() { Name = "V1 Export Mismatch", PositionMs = 12_000 } })
					});
					Assert.Equal(2, imported);
					Assert.Single(await db.GetBookmarksAsync(importMatchFile));
					Assert.Empty(await db.GetBookmarksAsync(importMismatchFile));
					Assert.Single(await db.GetBookmarksAsync($"fingerprint:{wrongV1}"));

					// Re-importing same bookmark upgrades any pre-existing v1 fingerprint row in place
					await db.AddBookmarkAsync(importMatchFile, "Already There", 5_000, importMatchV1);
					await db.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(
							importMatchFile,
							importMatchV1,
							new List<PlaylistBookmarkEntry> { new() { Name = "Already There", PositionMs = 5_000 } })
					});
				}
				Assert.Equal(importMatchV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P AND Name = 'V1 Export Match';", ("@P", importMatchFile)));
				Assert.Equal(importMatchV2, QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P AND Name = 'Already There';", ("@P", importMatchFile)));
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}
	}
}
