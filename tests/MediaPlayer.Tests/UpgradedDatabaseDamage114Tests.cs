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
	public sealed class UpgradedDatabaseDamage114Tests
	{
		private sealed record BookmarkSnapshot(long Id, string FilePath, string Name, long PositionMs, string CreatedUtc, string ContentFingerprint);
		private sealed record PositionSnapshot(string FilePath, long PositionMs, long DurationMs, string UpdatedUtc, string ContentFingerprint);
		private sealed record RecoveryOutcome(int BmCount, int PosCount, List<BookmarkSnapshot> Bookmarks, List<PositionSnapshot> Positions, bool HasNotice);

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
			var dir = Path.Combine(Path.GetTempPath(), $"mp_upgdmg_{prefix}_{Guid.NewGuid():N}");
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

		private static byte ReadPage1Type(string dbPath)
		{
			var bytes = File.ReadAllBytes(dbPath);
			Assert.True(bytes.Length >= 4096);
			return bytes[100];
		}

		private static void SeedCommonRows(string dbPath)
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

			using (var insBm = new SqliteCommand(
				"INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@id, @p, @n, @pos, @c, @fp);",
				conn, txn))
			{
				insBm.Parameters.AddWithValue("@id", 1L);
				insBm.Parameters.AddWithValue("@p", @"C:\media\clip_0001.mp4");
				insBm.Parameters.AddWithValue("@n", "Intro Mark");
				insBm.Parameters.AddWithValue("@pos", 2_345L);
				insBm.Parameters.AddWithValue("@c", "2026-12-22T10:00:00.0000000Z");
				insBm.Parameters.AddWithValue("@fp", "v2:100:aaaa");
				insBm.ExecuteNonQuery();
			}

			using (var insBm2 = new SqliteCommand(
				"INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@id, @p, @n, @pos, @c, @fp);",
				conn, txn))
			{
				insBm2.Parameters.AddWithValue("@id", 2L);
				insBm2.Parameters.AddWithValue("@p", @"C:\media\clip_0001.mp4");
				insBm2.Parameters.AddWithValue("@n", new string('L', 200) + "_END");
				insBm2.Parameters.AddWithValue("@pos", 18_765L);
				insBm2.Parameters.AddWithValue("@c", "2026-12-22T10:05:00.0000000Z");
				insBm2.Parameters.AddWithValue("@fp", "v2:100:aaaa");
				insBm2.ExecuteNonQuery();
			}

			using (var insPos = new SqliteCommand(
				"INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (@p, @pos, @dur, @u, @fp);",
				conn, txn))
			{
				insPos.Parameters.AddWithValue("@p", @"C:\media\clip_0001.mp4");
				insPos.Parameters.AddWithValue("@pos", 12_345L);
				insPos.Parameters.AddWithValue("@dur", 60_001L);
				insPos.Parameters.AddWithValue("@u", "2026-12-22T10:10:00.0000000Z");
				insPos.Parameters.AddWithValue("@fp", "v2:100:aaaa");
				insPos.ExecuteNonQuery();
			}

			txn.Commit();
		}

		private static string CreateUpgradedDatabase(string dir, string name, int sourceUserVersion)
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
			SeedCommonRows(dbPath);
			CheckpointAndClose(dbPath);

			using (var upgraded = new PlaylistDatabase(dbPath))
			{
				Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, upgraded.GetSchemaVersion());
				Assert.Null(upgraded.StartupQuarantineNotice);
			}
			CheckpointAndClose(dbPath);
			return dbPath;
		}

		private static string CreateFreshDatabase(string dir, string name)
		{
			var dbPath = Path.Combine(dir, name);
			using (var fresh = new PlaylistDatabase(dbPath))
			{
				Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, fresh.GetSchemaVersion());
			}
			SeedCommonRows(dbPath);
			CheckpointAndClose(dbPath);
			return dbPath;
		}

		private static void OverwritePageWithFF(string dbPath, int oneBasedPage, int pageSize)
		{
			using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			long offset = (long)(oneBasedPage - 1) * pageSize;
			Assert.True(fs.Length >= offset + pageSize, $"DB {dbPath} too small ({fs.Length}) for page {oneBasedPage}.");
			var junk = new byte[pageSize];
			Array.Fill(junk, (byte)0xFF);
			fs.Seek(offset, SeekOrigin.Begin);
			fs.Write(junk, 0, junk.Length);
			fs.Flush();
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

		private static void InflictDamage(string dbPath, string mode)
		{
			switch (mode)
			{
				case "file_list":
				{
					var (ps, roots) = ReadSchemaRoots(dbPath);
					OverwritePageWithFF(dbPath, roots["MediaFiles"], ps);
					break;
				}
				case "bookmarks":
				{
					var (ps, roots) = ReadSchemaRoots(dbPath);
					OverwritePageWithFF(dbPath, roots["Bookmarks"], ps);
					break;
				}
				case "both":
				{
					var (ps, roots) = ReadSchemaRoots(dbPath);
					OverwritePageWithFF(dbPath, roots["MediaFiles"], ps);
					OverwritePageWithFF(dbPath, roots["Bookmarks"], ps);
					break;
				}
				case "all_tables":
				{
					var (ps, roots) = ReadSchemaRoots(dbPath);
					OverwritePageWithFF(dbPath, roots["MediaFiles"], ps);
					OverwritePageWithFF(dbPath, roots["Bookmarks"], ps);
					OverwritePageWithFF(dbPath, roots["PlaybackPositions"], ps);
					break;
				}
				case "truncated":
				{
					var (ps, _) = ReadSchemaRoots(dbPath);
					var raw = File.ReadAllBytes(dbPath);
					Assert.True(raw.Length >= ps * 4);
					// Cut off the last 2 pages (on upgraded DBs this cuts off sqlite_master's second leaf page!).
					File.WriteAllBytes(dbPath, raw.Take(raw.Length - ps * 2).ToArray());
					break;
				}
				case "header":
				{
					using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
					var badMagic = Encoding.ASCII.GetBytes("CORRUPT_HEADER!!");
					fs.Seek(0, SeekOrigin.Begin);
					fs.Write(badMagic, 0, badMagic.Length);
					fs.Flush();
					break;
				}
				case "wal":
				{
					CreateUncheckpointedWalSnapshot(dbPath);
					using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
					var badMagic = Encoding.ASCII.GetBytes("CORRUPT_WAL_HDR!");
					fs.Seek(0, SeekOrigin.Begin);
					fs.Write(badMagic, 0, badMagic.Length);
					fs.Flush();
					break;
				}
				default:
					throw new ArgumentOutOfRangeException(nameof(mode), mode);
			}
		}

		private static async Task<RecoveryOutcome> TriggerAndReadRecoveryAsync(string dbPath, string mode)
		{
			string? eventNotice = null;
			int bmCount;
			int posCount;
			string? notice;

			using (var db = new PlaylistDatabase(dbPath))
			{
				db.DatabaseQuarantined += msg => eventNotice = msg;

				// Read tables so post-open corruption is deterministically triggered across every mode.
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
					_ = await db.GetPlaybackPositionAsync(@"C:\media\clip_0001.mp4");
				}

				(bmCount, posCount) = db.LastRecoveryCountsForTests;
				notice = db.StartupQuarantineNotice ?? eventNotice;
			}

			var bms = new List<BookmarkSnapshot>();
			var positions = new List<PositionSnapshot>();
			using (var verify = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
			{
				verify.Open();
				using (var cmd = new SqliteCommand("SELECT Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint FROM Bookmarks ORDER BY Id ASC;", verify))
				using (var r = cmd.ExecuteReader())
				{
					while (r.Read())
					{
						bms.Add(new BookmarkSnapshot(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5)));
					}
				}
				using (var cmd = new SqliteCommand("SELECT FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint FROM PlaybackPositions ORDER BY FilePath ASC;", verify))
				using (var r = cmd.ExecuteReader())
				{
					while (r.Read())
					{
						positions.Add(new PositionSnapshot(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetString(4)));
					}
				}
			}

			return new RecoveryOutcome(bmCount, posCount, bms, positions, !string.IsNullOrWhiteSpace(notice));
		}

		[Theory]
		[InlineData("file_list")]
		[InlineData("bookmarks")]
		[InlineData("both")]
		[InlineData("all_tables")]
		[InlineData("truncated")]
		[InlineData("header")]
		[InlineData("wal")]
		public async Task UpgradedDatabases_V1100_And_V1130_MatchFreshDbRecovery_AcrossAllDamageModes(string mode)
		{
			var dir = CreateTempDir(mode);
			try
			{
				var seed113 = CreateUpgradedDatabase(dir, "seed_113.db", sourceUserVersion: 8);
				var seed110 = CreateUpgradedDatabase(dir, "seed_110.db", sourceUserVersion: 7);
				var seedNew = CreateFreshDatabase(dir, "seed_new.db");

				// Confirm both upgraded databases genuinely have the 2-page sqlite_master layout (0x05).
				Assert.Equal(0x05, ReadPage1Type(seed113));
				Assert.Equal(0x05, ReadPage1Type(seed110));

				var work113 = Path.Combine(dir, "work_113.db");
				var work110 = Path.Combine(dir, "work_110.db");
				var workNew = Path.Combine(dir, "work_new.db");
				File.Copy(seed113, work113, overwrite: true);
				File.Copy(seed110, work110, overwrite: true);
				File.Copy(seedNew, workNew, overwrite: true);

				InflictDamage(work113, mode);
				InflictDamage(work110, mode);
				InflictDamage(workNew, mode);

				var resNew = await TriggerAndReadRecoveryAsync(workNew, mode);
				var res113 = await TriggerAndReadRecoveryAsync(work113, mode);
				var res110 = await TriggerAndReadRecoveryAsync(work110, mode);

				Assert.True(resNew.HasNotice, $"Expected quarantine notice on fresh DB ({mode}).");
				Assert.True(res113.HasNotice, $"Expected quarantine notice on upgraded v1.13.0 DB ({mode}).");
				Assert.True(res110.HasNotice, $"Expected quarantine notice on upgraded v1.10.0 DB ({mode}).");

				// Sanity: ensure non-vacuous recovery on every recoverable mode.
				if (mode is "file_list" or "truncated" or "header" or "wal")
				{
					int expectedBm = mode == "wal" ? 3 : 2;
					Assert.Equal(expectedBm, resNew.Bookmarks.Count);
					Assert.Single(resNew.Positions);
				}

				Assert.Equal(resNew.BmCount, res113.BmCount);
				Assert.Equal(resNew.PosCount, res113.PosCount);
				Assert.Equal(resNew.Bookmarks, res113.Bookmarks);
				Assert.Equal(resNew.Positions, res113.Positions);

				Assert.Equal(resNew.BmCount, res110.BmCount);
				Assert.Equal(resNew.PosCount, res110.PosCount);
				Assert.Equal(resNew.Bookmarks, res110.Bookmarks);
				Assert.Equal(resNew.Positions, res110.Positions);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		private static void CopyFileShared(string source, string destination)
		{
			using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
			src.CopyTo(dst);
		}

		private static void CreateUncheckpointedWalSnapshot(string dbPath)
		{
			var stageDir = CreateTempDir("wal_stage");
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
					using (var bm = new SqliteCommand(
						"INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (3, 'C:\\media\\clip_0002.mp4', 'WAL Mark', 9999, '2026-12-22T10:15:00.0000000Z', 'v2:200:bbbb');",
						conn))
					{
						bm.ExecuteNonQuery();
					}
					using (var pos = new SqliteCommand(
						"UPDATE PlaybackPositions SET PositionMs = 22222 WHERE FilePath = 'C:\\media\\clip_0001.mp4';",
						conn))
					{
						pos.ExecuteNonQuery();
					}

					// Snapshot main DB and companion -wal while the connection is still open so close-time checkpoint cannot erase WAL frames.
					CopyFileShared(stageDb, dbPath);
					CopyFileShared(stageDb + "-wal", dbPath + "-wal");
				}
				var staleShm = dbPath + "-shm";
				if (File.Exists(staleShm))
				{
					File.Delete(staleShm);
				}

				Assert.True(File.Exists(dbPath + "-wal") && new FileInfo(dbPath + "-wal").Length > 32,
					"Expected live uncheckpointed WAL file (>32 bytes) before corruption.");

				// Prove the extra bookmark and updated position exist only in the WAL, not in the base DB.
				var probeDb = Path.Combine(stageDir, "probe_no_wal.db");
				File.Copy(dbPath, probeDb, overwrite: true);
				using (var probe = new SqliteConnection($"Data Source={probeDb};Pooling=False"))
				{
					probe.Open();
					using var bmCnt = new SqliteCommand("SELECT COUNT(*) FROM Bookmarks;", probe);
					Assert.Equal(2L, Convert.ToInt64(bmCnt.ExecuteScalar()));
					using var walBmCnt = new SqliteCommand("SELECT COUNT(*) FROM Bookmarks WHERE Name = 'WAL Mark';", probe);
					Assert.Equal(0L, Convert.ToInt64(walBmCnt.ExecuteScalar()));
					using var posCmd = new SqliteCommand("SELECT PositionMs FROM PlaybackPositions WHERE FilePath = 'C:\\media\\clip_0001.mp4';", probe);
					Assert.Equal(12_345L, Convert.ToInt64(posCmd.ExecuteScalar()));
				}
			}
			finally
			{
				SafeDeleteDir(stageDir);
			}
		}

		[Fact]
		public void SqliteBtreeFallbackReader_ValidatesWalChecksums_RejectsCorruptFrameAndCorruptHeader()
		{
			var dir = CreateTempDir("wal_cksum");
			try
			{
				var dbPath = CreateUpgradedDatabase(dir, "wal_cksum.db", sourceUserVersion: 8);
				Assert.Equal(0x05, ReadPage1Type(dbPath));
				var (ps, _) = ReadSchemaRoots(dbPath);
				CreateUncheckpointedWalSnapshot(dbPath);

				// Also verify direct B-tree fallback against valid uncheckpointed WAL frames.
				var rawDb = File.ReadAllBytes(dbPath);
				var truncDb = Path.Combine(dir, "wal_trunc.db");
				File.WriteAllBytes(truncDb, rawDb.Take(rawDb.Length - ps * 2).ToArray());
				var truncWal = truncDb + "-wal";
				var validWalBytes = File.ReadAllBytes(dbPath + "-wal");
				File.WriteAllBytes(truncWal, validWalBytes);

				var validBms = new List<PlaylistDatabase.RecoveredBookmarkRow>();
				var validPos = new List<PlaylistDatabase.RecoveredPositionRow>();
				SqliteBtreeFallbackReader.TryScanBookmarksAndPositions(truncDb, validBms, validPos);
				Assert.Contains(validBms, b => b.Name == "WAL Mark" && b.PositionMs == 9_999L);
				Assert.Contains(validPos, p => p.PositionMs == 22_222L);

				// Flip 1 byte in a WAL frame payload while keeping text record structure completely valid ('WAL Mark' -> 'XAL Mark').
				var badFrameWal = (byte[])validWalBytes.Clone();
				var needle = Encoding.UTF8.GetBytes("WAL Mark");
				int hit = -1;
				for (int i = 32; i + needle.Length <= badFrameWal.Length; i++)
				{
					if (badFrameWal.AsSpan(i, needle.Length).SequenceEqual(needle))
					{
						hit = i;
						break;
					}
				}
				Assert.True(hit >= 32, "Expected 'WAL Mark' text inside uncheckpointed WAL frame.");
				badFrameWal[hit] = (byte)'X';
				File.WriteAllBytes(truncWal, badFrameWal);

				var badFrameBms = new List<PlaylistDatabase.RecoveredBookmarkRow>();
				var badFramePos = new List<PlaylistDatabase.RecoveredPositionRow>();
				SqliteBtreeFallbackReader.TryScanBookmarksAndPositions(truncDb, badFrameBms, badFramePos);
				Assert.DoesNotContain(badFrameBms, b => b.Name == "XAL Mark" || b.Name == "WAL Mark");
				Assert.Equal(2, badFrameBms.Count);
				Assert.Single(badFramePos);
				Assert.Equal(12_345L, badFramePos[0].PositionMs);

				// Flip 1 byte in the WAL header checksum (offset 24): entire WAL must be rejected.
				var badHdrWal = (byte[])validWalBytes.Clone();
				badHdrWal[24] ^= 0xFF;
				File.WriteAllBytes(truncWal, badHdrWal);

				var badHdrBms = new List<PlaylistDatabase.RecoveredBookmarkRow>();
				var badHdrPos = new List<PlaylistDatabase.RecoveredPositionRow>();
				SqliteBtreeFallbackReader.TryScanBookmarksAndPositions(truncDb, badHdrBms, badHdrPos);
				Assert.DoesNotContain(badHdrBms, b => b.Name == "WAL Mark");
				Assert.Equal(2, badHdrBms.Count);
				Assert.Single(badHdrPos);
				Assert.Equal(12_345L, badHdrPos[0].PositionMs);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void SqliteBtreeFallbackReader_RecoversLongOverflowBookmarksAndIgnoresMalformedFiles()
		{
			var dir = CreateTempDir("fallback_unit");
			try
			{
				var small = Path.Combine(dir, "small.db");
				File.WriteAllBytes(small, new byte[128]);
				var bms = new List<PlaylistDatabase.RecoveredBookmarkRow>();
				var pos = new List<PlaylistDatabase.RecoveredPositionRow>();
				SqliteBtreeFallbackReader.TryScanBookmarksAndPositions(small, bms, pos);
				Assert.Empty(bms);
				Assert.Empty(pos);

				// Invalid page size header
				var badPs = Path.Combine(dir, "badps.db");
				var junk = new byte[4096];
				junk[16] = 0x00;
				junk[17] = 0x03; // non-power-of-two
				File.WriteAllBytes(badPs, junk);
				SqliteBtreeFallbackReader.TryScanBookmarksAndPositions(badPs, bms, pos);
				Assert.Empty(bms);
				Assert.Empty(pos);

				// Real upgraded DB with 200-char bookmark name + missing tail pages: fallback recovers exact rows.
				var seed113 = CreateUpgradedDatabase(dir, "ov_seed.db", sourceUserVersion: 8);
				Assert.Equal(0x05, ReadPage1Type(seed113));
				var raw = File.ReadAllBytes(seed113);
				var trunc = Path.Combine(dir, "ov_trunc.db");
				File.WriteAllBytes(trunc, raw.Take(raw.Length - 8192).ToArray());

				SqliteBtreeFallbackReader.TryScanBookmarksAndPositions(trunc, bms, pos);
				Assert.Equal(2, bms.Count);
				Assert.Equal("Intro Mark", bms[0].Name);
				Assert.Equal(2_345L, bms[0].PositionMs);
				Assert.Equal(new string('L', 200) + "_END", bms[1].Name);
				Assert.Equal(18_765L, bms[1].PositionMs);
				Assert.Single(pos);
				Assert.Equal(12_345L, pos[0].PositionMs);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
