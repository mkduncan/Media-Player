using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MediaPlayer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class TrackPreferenceRecovery114Tests
	{
		private sealed record TpSnapshot(
			string FilePath,
			int? AudioTrackId,
			int? AudioTrackIndex,
			string AudioTrackName,
			int? SubtitleTrackId,
			int? SubtitleTrackIndex,
			string SubtitleTrackName,
			string ExternalSubtitlePath,
			int AudioDelayMs,
			int SubtitleDelayMs,
			string ContentFingerprint);

		private const string LegacyMediaDdl = @"
			CREATE TABLE IF NOT EXISTS MediaFiles (
				FilePath TEXT PRIMARY KEY,
				Filename TEXT,
				Directory TEXT,
				DurationMs INTEGER,
				LastPlayed TEXT,
				FaceScanHash TEXT,
				FaceSubjectsSummary TEXT,
				Metadata TEXT,
				InPlaylist INTEGER NOT NULL DEFAULT 1
			);
			CREATE INDEX IF NOT EXISTS idx_media_filename ON MediaFiles(Filename);
			CREATE INDEX IF NOT EXISTS idx_media_facescanhash ON MediaFiles(FaceScanHash);
			CREATE INDEX IF NOT EXISTS idx_media_facesubjects ON MediaFiles(FaceSubjectsSummary);
			CREATE TABLE IF NOT EXISTS FaceSubjects (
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
			CREATE TABLE IF NOT EXISTS VideoFaceSubjects (
				FilePath TEXT NOT NULL,
				LocalSubjectId INTEGER NOT NULL,
				SubjectKey TEXT NOT NULL,
				DisplayName TEXT NOT NULL DEFAULT '',
				EmbeddingBlob BLOB,
				AppearanceCount INTEGER NOT NULL DEFAULT 0,
				ScreenTimeMs INTEGER NOT NULL DEFAULT 0,
				FirstSeenMs INTEGER NOT NULL DEFAULT 0,
				LastSeenMs INTEGER NOT NULL DEFAULT 0,
				EstimatedAge INTEGER,
				AgeMin INTEGER,
				AgeMax INTEGER,
				AgeBucket TEXT NOT NULL DEFAULT '',
				AgeConfidence REAL NOT NULL DEFAULT 0,
				AgeUncertain INTEGER NOT NULL DEFAULT 0,
				Gender TEXT NOT NULL DEFAULT '',
				GenderConfidence REAL NOT NULL DEFAULT 0,
				GenderUncertain INTEGER NOT NULL DEFAULT 0,
				Race TEXT NOT NULL DEFAULT '',
				RaceConfidence REAL NOT NULL DEFAULT 0,
				RaceUncertain INTEGER NOT NULL DEFAULT 0,
				PRIMARY KEY (FilePath, LocalSubjectId)
			);
			CREATE INDEX IF NOT EXISTS idx_vfs_subjectkey ON VideoFaceSubjects(SubjectKey);
			CREATE TABLE IF NOT EXISTS PlaybackPositions (
				FilePath TEXT PRIMARY KEY,
				PositionMs INTEGER NOT NULL DEFAULT 0,
				DurationMs INTEGER NOT NULL DEFAULT 0,
				UpdatedUtc TEXT NOT NULL
			);
			CREATE TABLE IF NOT EXISTS Bookmarks (
				Id INTEGER PRIMARY KEY AUTOINCREMENT,
				FilePath TEXT NOT NULL,
				Name TEXT NOT NULL,
				PositionMs INTEGER NOT NULL DEFAULT 0,
				CreatedUtc TEXT NOT NULL
			);
			CREATE INDEX IF NOT EXISTS idx_bookmarks_filepath ON Bookmarks(FilePath, PositionMs ASC);";

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_tprec_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
		}

		private static void CheckpointAndClose(string dbPath)
		{
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using var cmd = new SqliteCommand("PRAGMA wal_checkpoint(TRUNCATE);", conn);
			cmd.ExecuteNonQuery();
		}

		private static void CopyFileShared(string source, string destination)
		{
			using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
			src.CopyTo(dst);
		}

		private static void SeedMediaAndTrackPrefs(string dbPath, string extSubPath)
		{
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using var txn = conn.BeginTransaction();
			using (var insMedia = new SqliteCommand(
				"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES (@p, @n, @d, @dur, 1);",
				conn, txn))
			{
				var pP = insMedia.Parameters.Add("@p", SqliteType.Text);
				var pN = insMedia.Parameters.Add("@n", SqliteType.Text);
				var pD = insMedia.Parameters.Add("@d", SqliteType.Text);
				var pDur = insMedia.Parameters.Add("@dur", SqliteType.Integer);
				for (int i = 0; i < 60; i++)
				{
					pP.Value = $@"C:\media\clip_{i:D4}.mp4";
					pN.Value = $"clip_{i:D4}.mp4";
					pD.Value = @"C:\media";
					pDur.Value = 60_000L + i;
					insMedia.ExecuteNonQuery();
				}
			}

			using (var insTp1 = new SqliteCommand(@"
				INSERT INTO MediaTrackPreferences (
					FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName,
					SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath,
					AudioDelayMs, SubtitleDelayMs, UpdatedUtc, ContentFingerprint)
				VALUES (
					'C:\media\clip_0001.mp4', 2, 1, 'French',
					4, 2, 'English', @extSub,
					-150, 250, '2026-12-22T10:12:00.0000000Z', 'v2:100:aaaa');",
				conn, txn))
			{
				insTp1.Parameters.AddWithValue("@extSub", extSubPath);
				insTp1.ExecuteNonQuery();
			}

			using (var insTp2 = new SqliteCommand(@"
				INSERT INTO MediaTrackPreferences (
					FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName,
					SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath,
					AudioDelayMs, SubtitleDelayMs, UpdatedUtc, ContentFingerprint)
				VALUES (
					'C:\media\clip_0002.mp4', NULL, NULL, '',
					-1, NULL, 'Disabled', '',
					0, -400, '2026-12-22T10:14:00.0000000Z', '');",
				conn, txn))
			{
				insTp2.ExecuteNonQuery();
			}

			txn.Commit();
		}

		private static string CreateUpgradedDb(string dir, string name, int sourceUserVersion, string extSubPath)
		{
			var dbPath = Path.Combine(dir, name);
			using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
			{
				conn.Open();
				using (var wal = new SqliteCommand("PRAGMA journal_mode=WAL;", conn)) wal.ExecuteNonQuery();
				using (var ddl = new SqliteCommand(LegacyMediaDdl, conn)) ddl.ExecuteNonQuery();
				using (var a1 = new SqliteCommand("ALTER TABLE PlaybackPositions ADD COLUMN ContentFingerprint TEXT NOT NULL DEFAULT '';", conn)) a1.ExecuteNonQuery();
				using (var a2 = new SqliteCommand("ALTER TABLE Bookmarks ADD COLUMN ContentFingerprint TEXT NOT NULL DEFAULT '';", conn)) a2.ExecuteNonQuery();
				using (var idx = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_playbackpos_fp ON PlaybackPositions(ContentFingerprint); CREATE INDEX IF NOT EXISTS idx_bookmarks_fp ON Bookmarks(ContentFingerprint);", conn)) idx.ExecuteNonQuery();
				using (var ver = new SqliteCommand($"PRAGMA user_version = {sourceUserVersion};", conn)) ver.ExecuteNonQuery();
			}
			CheckpointAndClose(dbPath);

			using (var upgraded = new PlaylistDatabase(dbPath))
			{
				Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, upgraded.GetSchemaVersion());
				Assert.Null(upgraded.StartupQuarantineNotice);
			}
			SeedMediaAndTrackPrefs(dbPath, extSubPath);
			CheckpointAndClose(dbPath);
			return dbPath;
		}

		private static string CreateFreshDb(string dir, string name, string extSubPath)
		{
			var dbPath = Path.Combine(dir, name);
			using (var fresh = new PlaylistDatabase(dbPath))
			{
				Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, fresh.GetSchemaVersion());
			}
			SeedMediaAndTrackPrefs(dbPath, extSubPath);
			CheckpointAndClose(dbPath);
			return dbPath;
		}

		private static (int PageSize, Dictionary<string, int> RootPages) ReadSchemaRoots(string dbPath)
		{
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			int pageSize;
			using (var ps = new SqliteCommand("PRAGMA page_size;", conn))
			{
				pageSize = Convert.ToInt32(ps.ExecuteScalar());
			}
			var roots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			using var cmd = new SqliteCommand("SELECT name, rootpage FROM sqlite_master WHERE rootpage IS NOT NULL;", conn);
			using var r = cmd.ExecuteReader();
			while (r.Read())
			{
				roots[r.GetString(0)] = r.GetInt32(1);
			}
			return (pageSize, roots);
		}

		private static void OverwritePageWithFF(string dbPath, int oneBasedPage, int pageSize)
		{
			using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			var junk = new byte[pageSize];
			Array.Fill(junk, (byte)0xFF);
			fs.Seek((long)(oneBasedPage - 1) * pageSize, SeekOrigin.Begin);
			fs.Write(junk, 0, junk.Length);
			fs.Flush();
		}

		private static void CreateUncheckpointedTrackPrefWal(string dbPath)
		{
			var stageDir = CreateTempDir("tp_wal_stage");
			try
			{
				var stageDb = Path.Combine(stageDir, "stage.db");
				File.Copy(dbPath, stageDb, overwrite: true);
				using (var conn = new SqliteConnection($"Data Source={stageDb};Pooling=False"))
				{
					conn.Open();
					using (var wal = new SqliteCommand("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;", conn))
					{
						wal.ExecuteNonQuery();
					}
					using (var upd = new SqliteCommand(@"
						UPDATE MediaTrackPreferences
						SET AudioTrackId = 3, AudioTrackIndex = 2, AudioTrackName = 'Japanese', AudioDelayMs = -350, SubtitleDelayMs = 450
						WHERE FilePath = 'C:\media\clip_0001.mp4';", conn))
					{
						upd.ExecuteNonQuery();
					}
					CopyFileShared(stageDb, dbPath);
					CopyFileShared(stageDb + "-wal", dbPath + "-wal");
				}
				var staleShm = dbPath + "-shm";
				if (File.Exists(staleShm)) File.Delete(staleShm);

				Assert.True(File.Exists(dbPath + "-wal") && new FileInfo(dbPath + "-wal").Length > 32);

				var probeDb = Path.Combine(stageDir, "probe_no_wal.db");
				File.Copy(dbPath, probeDb, overwrite: true);
				using var probe = new SqliteConnection($"Data Source={probeDb};Pooling=False");
				probe.Open();
				using var cmd = new SqliteCommand("SELECT AudioTrackName, AudioDelayMs FROM MediaTrackPreferences WHERE FilePath = 'C:\\media\\clip_0001.mp4';", probe);
				using var r = cmd.ExecuteReader();
				Assert.True(r.Read());
				Assert.Equal("French", r.GetString(0));
				Assert.Equal(-150L, r.GetInt64(1));
			}
			finally
			{
				SafeDeleteDir(stageDir);
			}
		}

		private static async Task<(int RecoveredTp, string? Notice, List<TpSnapshot> Prefs)> RecoverAndReadPrefsAsync(string dbPath, string mode)
		{
			string? eventNotice = null;
			int recoveredTp;
			string? notice;
			var prefs = new List<TpSnapshot>();

			using (var db = new PlaylistDatabase(dbPath))
			{
				db.DatabaseQuarantined += msg => eventNotice = msg;
				if (db.StartupQuarantineNotice == null)
				{
					_ = await db.GetAllFilesAsync();
				}
				if (db.StartupQuarantineNotice == null && eventNotice == null && mode is "bookmarks")
				{
					_ = await db.GetBookmarksAsync(@"C:\media\clip_0001.mp4");
				}
				if (db.StartupQuarantineNotice == null && eventNotice == null && mode is "all_tables")
				{
					_ = await db.GetBookmarksAsync(@"C:\media\clip_0001.mp4");
				}
				if (db.StartupQuarantineNotice == null && eventNotice == null && mode is "all_tables")
				{
					_ = await db.GetPlaybackPositionAsync(@"C:\media\clip_0001.mp4");
				}

				notice = db.StartupQuarantineNotice ?? eventNotice;
				recoveredTp = db.LastRecoveredTrackPreferencesCountForTests;

				foreach (var path in new[] { @"C:\media\clip_0001.mp4", @"C:\media\clip_0002.mp4" })
				{
					var tp = await db.GetTrackPreferenceAsync(path);
					if (tp != null)
					{
						prefs.Add(new TpSnapshot(
							tp.FilePath,
							tp.AudioTrackId,
							tp.AudioTrackIndex,
							tp.AudioTrackName,
							tp.SubtitleTrackId,
							tp.SubtitleTrackIndex,
							tp.SubtitleTrackName,
							tp.ExternalSubtitlePath,
							tp.AudioDelayMs,
							tp.SubtitleDelayMs,
							tp.ContentFingerprint));
					}
				}
			}

			return (recoveredTp, notice, prefs);
		}

		[Fact]
		public void BuildQuarantineNotice_FormatsTrackPreferencesSingularPluralAndLegacyZero()
		{
			var none = PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 0, 0, 0);
			Assert.Equal("Playlist database was corrupted and recreated (playlist.db)", none);

			var zeroTp = PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 2, 1, 0);
			Assert.Equal("Playlist database was corrupted and recreated (playlist.db); recovered 2 bookmarks and 1 resume position", zeroTp);
			Assert.Equal(PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 2, 1), zeroTp);

			var oneTp = PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 0, 0, 1);
			Assert.Equal("Playlist database was corrupted and recreated (playlist.db); recovered 0 bookmarks, 0 resume positions, and 1 track preference", oneTp);

			var twoTp = PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 1, 2, 2);
			Assert.Equal("Playlist database was corrupted and recreated (playlist.db); recovered 1 bookmark, 2 resume positions, and 2 track preferences", twoTp);
		}

		[Theory]
		[InlineData("file_list")]
		[InlineData("truncated")]
		[InlineData("header")]
		[InlineData("wal")]
		public async Task TrackPreferences_RecoverIdenticallyAcrossFreshV110AndV113(string mode)
		{
			var dir = CreateTempDir(mode);
			try
			{
				const string extSub = @"C:\subs\clip.srt";
				var freshDb = CreateFreshDb(dir, "fresh.db", extSub);
				var v110Db = CreateUpgradedDb(dir, "v110.db", 4, extSub);
				var v113Db = CreateUpgradedDb(dir, "v113.db", 8, extSub);

				foreach (var path in new[] { freshDb, v110Db, v113Db })
				{
					if (mode == "file_list")
					{
						var (ps, roots) = ReadSchemaRoots(path);
						OverwritePageWithFF(path, roots["MediaFiles"], ps);
					}
					else if (mode == "truncated")
					{
						var (ps, _) = ReadSchemaRoots(path);
						var raw = File.ReadAllBytes(path);
						File.WriteAllBytes(path, raw.Take(raw.Length - ps * 2).ToArray());
					}
					else if (mode == "header")
					{
						using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
						var bad = Encoding.ASCII.GetBytes("CORRUPT_HEADER!!");
						fs.Write(bad, 0, bad.Length);
					}
					else if (mode == "wal")
					{
						CreateUncheckpointedTrackPrefWal(path);
						using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
						var bad = Encoding.ASCII.GetBytes("CORRUPT_WAL_HDR!");
						fs.Write(bad, 0, bad.Length);
					}
				}

				var resFresh = await RecoverAndReadPrefsAsync(freshDb, mode);
				var res110 = await RecoverAndReadPrefsAsync(v110Db, mode);
				var res113 = await RecoverAndReadPrefsAsync(v113Db, mode);

				Assert.NotNull(resFresh.Notice);
				Assert.Contains("2 track preferences", resFresh.Notice, StringComparison.Ordinal);
				Assert.Equal(2, resFresh.RecoveredTp);
				Assert.Equal(2, resFresh.Prefs.Count);

				string expectedAudioName = mode == "wal" ? "Japanese" : "French";
				int expectedAudioDelay = mode == "wal" ? -350 : -150;
				int expectedSubDelay = mode == "wal" ? 450 : 250;

				Assert.Equal(expectedAudioName, resFresh.Prefs[0].AudioTrackName);
				Assert.Equal(expectedAudioDelay, resFresh.Prefs[0].AudioDelayMs);
				Assert.Equal(expectedSubDelay, resFresh.Prefs[0].SubtitleDelayMs);
				Assert.Equal(extSub, resFresh.Prefs[0].ExternalSubtitlePath);
				Assert.Equal("v2:100:aaaa", resFresh.Prefs[0].ContentFingerprint);

				// Null track IDs and negative subtitle delay survive recovery verbatim.
				Assert.Null(resFresh.Prefs[1].AudioTrackId);
				Assert.Null(resFresh.Prefs[1].AudioTrackIndex);
				Assert.Equal(-1, resFresh.Prefs[1].SubtitleTrackId);
				Assert.Equal("Disabled", resFresh.Prefs[1].SubtitleTrackName);
				Assert.Equal(-400, resFresh.Prefs[1].SubtitleDelayMs);

				Assert.Equal(resFresh.Prefs, res110.Prefs);
				Assert.Equal(resFresh.Prefs, res113.Prefs);
				Assert.Equal(2, res110.RecoveredTp);
				Assert.Equal(2, res113.RecoveredTp);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void SqliteBtreeFallbackReader_RecoversOverflowTrackPrefAndValidatesWalChecksums()
		{
			var dir = CreateTempDir("tp_fallback");
			try
			{
				var longSubPath = @"C:\subs\" + new string('S', 220) + @"\track.srt";
				var dbPath = CreateUpgradedDb(dir, "tp_fb.db", 8, longSubPath);
				var (ps, _) = ReadSchemaRoots(dbPath);
				CreateUncheckpointedTrackPrefWal(dbPath);

				var raw = File.ReadAllBytes(dbPath);
				var truncDb = Path.Combine(dir, "tp_trunc.db");
				File.WriteAllBytes(truncDb, raw.Take(raw.Length - ps * 2).ToArray());
				var walBytes = File.ReadAllBytes(dbPath + "-wal");
				File.WriteAllBytes(truncDb + "-wal", walBytes);

				var bms = new List<PlaylistDatabase.RecoveredBookmarkRow>();
				var pos = new List<PlaylistDatabase.RecoveredPositionRow>();
				var tps = new List<PlaylistDatabase.RecoveredTrackPreferenceRow>();
				SqliteBtreeFallbackReader.TryScanRecoverableRows(truncDb, bms, pos, tps);

				var tp1 = Assert.Single(tps, t => t.FilePath == @"C:\media\clip_0001.mp4");
				Assert.Equal("Japanese", tp1.AudioTrackName);
				Assert.Equal(-350, tp1.AudioDelayMs);
				Assert.Equal(450, tp1.SubtitleDelayMs);
				Assert.Equal(longSubPath, tp1.ExternalSubtitlePath);

				var tp2 = Assert.Single(tps, t => t.FilePath == @"C:\media\clip_0002.mp4");
				Assert.Null(tp2.AudioTrackId);
				Assert.Equal(-400, tp2.SubtitleDelayMs);

				// Flip 'Japanese' -> 'Xapanese' inside the WAL frame payload: checksum must reject the tampered frame.
				var badWal = (byte[])walBytes.Clone();
				var needle = Encoding.UTF8.GetBytes("Japanese");
				int hit = -1;
				for (int i = 32; i + needle.Length <= badWal.Length; i++)
				{
					if (badWal.AsSpan(i, needle.Length).SequenceEqual(needle))
					{
						hit = i;
						break;
					}
				}
				Assert.True(hit >= 32);
				badWal[hit] = (byte)'X';
				File.WriteAllBytes(truncDb + "-wal", badWal);

				var badTps = new List<PlaylistDatabase.RecoveredTrackPreferenceRow>();
				SqliteBtreeFallbackReader.TryScanRecoverableRows(
					truncDb,
					new List<PlaylistDatabase.RecoveredBookmarkRow>(),
					new List<PlaylistDatabase.RecoveredPositionRow>(),
					badTps);

				var baseTp1 = Assert.Single(badTps, t => t.FilePath == @"C:\media\clip_0001.mp4");
				Assert.Equal("French", baseTp1.AudioTrackName);
				Assert.Equal(-150, baseTp1.AudioDelayMs);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task MalformedTrackPreferenceRows_AreSkippedWithoutDiscardingBookmarksPositionsOrValidPrefs()
		{
			var dir = CreateTempDir("malformed_tp");
			try
			{
				const string extSub = @"C:\subs\clip.srt";
				const string bmFile = @"C:\media\clip_0001.mp4";
				const string boundaryFile = @"C:\media\clip_boundary.mp4";
				var dbPath = CreateFreshDb(dir, "malformed_tp.db", extSub);

				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					// Relax NOT NULL constraints on MediaTrackPreferences to simulate damaged/nullable rows
					// so DBNull branches for string and non-nullable int columns are exercised alongside overflows.
					using (var sql = new SqliteCommand(@"
						INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint)
						VALUES ('C:\media\clip_0001.mp4', 'Intact Marker', 12345, '2026-12-22T10:00:00.0000000Z', 'v2:100:aaaa');

						INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint)
						VALUES ('C:\media\clip_0001.mp4', 22222, 60001, '2026-12-22T10:05:00.0000000Z', 'v2:100:aaaa');

						CREATE TABLE MediaTrackPreferences_Relaxed (
							FilePath TEXT,
							AudioTrackId INTEGER,
							AudioTrackIndex INTEGER,
							AudioTrackName TEXT,
							SubtitleTrackId INTEGER,
							SubtitleTrackIndex INTEGER,
							SubtitleTrackName TEXT,
							ExternalSubtitlePath TEXT,
							AudioDelayMs INTEGER,
							SubtitleDelayMs INTEGER,
							UpdatedUtc TEXT,
							ContentFingerprint TEXT
						);
						INSERT INTO MediaTrackPreferences_Relaxed SELECT * FROM MediaTrackPreferences;
						DROP TABLE MediaTrackPreferences;
						ALTER TABLE MediaTrackPreferences_Relaxed RENAME TO MediaTrackPreferences;

						INSERT INTO MediaTrackPreferences VALUES ('C:\media\bad_audio_id_high.mp4', 2147483648, 1, 'A', 1, 1, 'S', '', 0, 0, '2026-01-01T00:00:00Z', '');
						INSERT INTO MediaTrackPreferences VALUES ('C:\media\bad_audio_idx_low.mp4', 1, -2147483649, 'A', 1, 1, 'S', '', 0, 0, '2026-01-01T00:00:00Z', '');
						INSERT INTO MediaTrackPreferences VALUES ('C:\media\bad_sub_id_text.mp4', 1, 1, 'A', 'not_an_int', 1, 'S', '', 0, 0, '2026-01-01T00:00:00Z', '');
						INSERT INTO MediaTrackPreferences VALUES ('C:\media\bad_audio_delay_high.mp4', 1, 1, 'A', 1, 1, 'S', '', 2147483648, 0, '2026-01-01T00:00:00Z', '');
						INSERT INTO MediaTrackPreferences VALUES ('C:\media\bad_sub_delay_low.mp4', 1, 1, 'A', 1, 1, 'S', '', 0, -2147483649, '2026-01-01T00:00:00Z', '');
						INSERT INTO MediaTrackPreferences VALUES ('C:\media\bad_audio_delay_text.mp4', 1, 1, 'A', 1, 1, 'S', '', 'bad', 0, '2026-01-01T00:00:00Z', '');
						INSERT INTO MediaTrackPreferences VALUES ('C:\media\bad_audio_name_blob.mp4', 1, 1, X'DEADBEEF', 1, 1, 'S', '', 0, 0, '2026-01-01T00:00:00Z', '');
						INSERT INTO MediaTrackPreferences VALUES (X'CAFEBABE', 1, 1, 'A', 1, 1, 'S', '', 0, 0, '2026-01-01T00:00:00Z', '');
						INSERT INTO MediaTrackPreferences VALUES ('C:\media\clip_boundary.mp4', 2147483647, -2147483648, NULL, -2147483648, 2147483647, 'Sub', '', NULL, -2147483648, '2026-01-01T00:00:00Z', '');",
						conn))
					{
						sql.ExecuteNonQuery();
					}
				}
				CheckpointAndClose(dbPath);

				// Also verify raw B-tree fallback reader skips the overflow row while keeping valid rows.
				var headerCorruptCopy = Path.Combine(dir, "header_corrupt.db");
				File.Copy(dbPath, headerCorruptCopy, overwrite: true);
				using (var fs = new FileStream(headerCorruptCopy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
				{
					var bad = Encoding.ASCII.GetBytes("CORRUPT_HEADER!!");
					fs.Write(bad, 0, bad.Length);
				}
				var fbBms = new List<PlaylistDatabase.RecoveredBookmarkRow>();
				var fbPos = new List<PlaylistDatabase.RecoveredPositionRow>();
				var fbTps = new List<PlaylistDatabase.RecoveredTrackPreferenceRow>();
				SqliteBtreeFallbackReader.TryScanRecoverableRows(headerCorruptCopy, fbBms, fbPos, fbTps);
				Assert.Contains(fbTps, t => t.FilePath == bmFile);
				Assert.Contains(fbTps, t => t.FilePath == @"C:\media\clip_0002.mp4");
				Assert.DoesNotContain(fbTps, t => t.FilePath == @"C:\media\bad_audio_id_high.mp4");

				// Corrupt MediaFiles root page so SQLite recovery path (ReadTrackPreferenceScan) runs.
				var (ps, roots) = ReadSchemaRoots(dbPath);
				OverwritePageWithFF(dbPath, roots["MediaFiles"], ps);

				using (var db = new PlaylistDatabase(dbPath))
				{
					string? eventNotice = null;
					db.DatabaseQuarantined += msg => eventNotice = msg;
					if (db.StartupQuarantineNotice == null)
					{
						_ = await db.GetAllFilesAsync();
					}

					var notice = db.StartupQuarantineNotice ?? eventNotice;
					Assert.NotNull(notice);
					Assert.Contains("1 bookmark, 1 resume position, and 3 track preferences", notice, StringComparison.Ordinal);
					Assert.Equal(3, db.LastRecoveredTrackPreferencesCountForTests);

					var bms = await db.GetBookmarksAsync(bmFile);
					var bm = Assert.Single(bms);
					Assert.Equal("Intact Marker", bm.Name);
					Assert.Equal(12345L, bm.PositionMs);

					var pos = await db.GetPlaybackPositionAsync(bmFile);
					Assert.Equal(22222L, pos);

					var tp1 = await db.GetTrackPreferenceAsync(bmFile);
					Assert.NotNull(tp1);
					Assert.Equal("French", tp1!.AudioTrackName);
					Assert.Equal(-150, tp1.AudioDelayMs);
					Assert.Equal(250, tp1.SubtitleDelayMs);
				}

				// Inspect raw SQLite rows so exact boundary values (including unclamped SubtitleDelayMs) are verified.
				using (var verifyConn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					verifyConn.Open();
					using var countCmd = new SqliteCommand("SELECT COUNT(*) FROM MediaTrackPreferences;", verifyConn);
					Assert.Equal(3L, Convert.ToInt64(countCmd.ExecuteScalar()));

					using var rowCmd = new SqliteCommand(@"
						SELECT AudioTrackId, AudioTrackIndex, AudioTrackName,
							   SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName,
							   AudioDelayMs, SubtitleDelayMs
						FROM MediaTrackPreferences
						WHERE FilePath = @fp;", verifyConn);
					rowCmd.Parameters.AddWithValue("@fp", boundaryFile);
					using var r = rowCmd.ExecuteReader();
					Assert.True(r.Read());
					Assert.Equal((long)int.MaxValue, r.GetInt64(0));
					Assert.Equal((long)int.MinValue, r.GetInt64(1));
					Assert.Equal(string.Empty, r.GetString(2));
					Assert.Equal((long)int.MinValue, r.GetInt64(3));
					Assert.Equal((long)int.MaxValue, r.GetInt64(4));
					Assert.Equal("Sub", r.GetString(5));
					Assert.Equal(0L, r.GetInt64(6));
					Assert.Equal((long)int.MinValue, r.GetInt64(7));

					using var badCmd = new SqliteCommand("SELECT COUNT(*) FROM MediaTrackPreferences WHERE FilePath LIKE '%bad_%';", verifyConn);
					Assert.Equal(0L, Convert.ToInt64(badCmd.ExecuteScalar()));
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
