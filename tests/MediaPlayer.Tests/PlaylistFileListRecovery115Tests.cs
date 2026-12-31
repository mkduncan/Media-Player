using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PlaylistFileListRecovery115Tests
	{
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
			var dir = Path.Combine(Path.GetTempPath(), $"mp_plrec_{prefix}_{Guid.NewGuid():N}");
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

		private static string ReadLogShared(string logPath)
		{
			using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var reader = new StreamReader(fs, Encoding.UTF8);
			return reader.ReadToEnd();
		}

		private static (int PageSize, Dictionary<string, int> RootPages, HashSet<int> AllRootPages) InspectSchemaPages(string dbPath)
		{
			CheckpointAndClose(dbPath);
			int pageSize;
			var roots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var allRoots = new HashSet<int>();
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using (var psCmd = new SqliteCommand("PRAGMA page_size;", conn))
			{
				pageSize = Convert.ToInt32(psCmd.ExecuteScalar());
			}
			using (var smCmd = new SqliteCommand("SELECT name, rootpage FROM sqlite_master WHERE rootpage IS NOT NULL;", conn))
			using (var reader = smCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					var name = reader.GetString(0);
					int rp = reader.GetInt32(1);
					roots[name] = rp;
					allRoots.Add(rp);
				}
			}
			return (pageSize, roots, allRoots);
		}

		private static byte ReadPage1Type(string dbPath)
		{
			var bytes = File.ReadAllBytes(dbPath);
			Assert.True(bytes.Length >= 4096);
			return bytes[100];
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

		private static void CorruptHeaderMagic(string dbPath, string ascii16)
		{
			var bad = Encoding.ASCII.GetBytes(ascii16);
			Assert.Equal(16, bad.Length);
			using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			fs.Seek(0, SeekOrigin.Begin);
			fs.Write(bad, 0, bad.Length);
			fs.Flush();
		}

		private static List<string> BuildPermutedPaths(int count, string prefix = "PLREC")
		{
			var list = new List<string>(count);
			for (int k = 0; k < count; k++)
			{
				int permuted = ((k * 37) + 13) % count;
				list.Add($@"C:\media\{prefix}_{permuted:D4}_seq_{k:D4}.mp4");
			}
			return list;
		}

		private static void SeedNonAlphabeticalMedia(string dbPath, IReadOnlyList<string> paths, int metaPadLen = 200, bool includeBookmarksPosAndTp = true)
		{
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using var txn = conn.BeginTransaction();
			using (var ins = new SqliteCommand(
				@"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist)
				  VALUES (@p, @n, @d, @dur, @lp, @hash, @subj, @meta, 1);",
				conn, txn))
			{
				var pP = ins.Parameters.Add("@p", SqliteType.Text);
				var pN = ins.Parameters.Add("@n", SqliteType.Text);
				var pD = ins.Parameters.Add("@d", SqliteType.Text);
				var pDur = ins.Parameters.Add("@dur", SqliteType.Integer);
				var pLp = ins.Parameters.Add("@lp", SqliteType.Text);
				var pHash = ins.Parameters.Add("@hash", SqliteType.Text);
				var pSubj = ins.Parameters.Add("@subj", SqliteType.Text);
				var pMeta = ins.Parameters.Add("@meta", SqliteType.Text);
				for (int i = 0; i < paths.Count; i++)
				{
					pP.Value = paths[i];
					pN.Value = Path.GetFileName(paths[i]);
					pD.Value = Path.GetDirectoryName(paths[i]) ?? string.Empty;
					pDur.Value = 10_000L + i;
					pLp.Value = $"2026-12-23T01:{(i % 60):D2}:00.0000000Z";
					pHash.Value = $"hash_{i:D4}";
					pSubj.Value = i == 0 ? "Alice" : string.Empty;
					pMeta.Value = metaPadLen > 0 ? $"{{\"idx\":\"{i}\",\"pad\":\"{new string('M', metaPadLen)}\"}}" : string.Empty;
					ins.ExecuteNonQuery();
				}
			}

			if (includeBookmarksPosAndTp && paths.Count > 0)
			{
				using (var bm = new SqliteCommand(
					"INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (1, @p, 'First Mark', 2500, '2026-12-23T01:00:00.0000000Z', 'v2:100:aa');",
					conn, txn))
				{
					bm.Parameters.AddWithValue("@p", paths[0]);
					bm.ExecuteNonQuery();
				}
				using (var pos = new SqliteCommand(
					"INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (@p, 4500, 10000, '2026-12-23T01:05:00.0000000Z', 'v2:100:aa');",
					conn, txn))
				{
					pos.Parameters.AddWithValue("@p", paths[0]);
					pos.ExecuteNonQuery();
				}
				using (var tp = new SqliteCommand(
					@"INSERT INTO MediaTrackPreferences (
						FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName,
						SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath,
						AudioDelayMs, SubtitleDelayMs, UpdatedUtc, ContentFingerprint)
					  VALUES (@p, 2, 1, 'French', 3, 1, 'English', '', -100, 150, '2026-12-23T01:06:00.0000000Z', 'v2:100:aa');",
					conn, txn))
				{
					tp.Parameters.AddWithValue("@p", paths[0]);
					tp.ExecuteNonQuery();
				}
			}

			txn.Commit();
		}

		private static string CreateUpgradedDb(string dir, string name, int sourceUserVersion, IReadOnlyList<string> paths)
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
			SeedNonAlphabeticalMedia(dbPath, paths);
			CheckpointAndClose(dbPath);
			return dbPath;
		}

		private static List<int> FindMediaLeafPagesInOrder(string dbPath, IReadOnlyList<string> paths)
		{
			var (pageSize, _, allRoots) = InspectSchemaPages(dbPath);
			var bytes = File.ReadAllBytes(dbPath);
			int pageCount = bytes.Length / pageSize;
			var result = new List<int>();
			var seen = new HashSet<int>();
			foreach (var p in paths)
			{
				var marker = Encoding.ASCII.GetBytes(Path.GetFileName(p));
				for (int page = 2; page <= pageCount; page++)
				{
					if (allRoots.Contains(page) || seen.Contains(page)) continue;
					int start = (page - 1) * pageSize;
					if (bytes[start] != 0x0D) continue;
					if (bytes.AsSpan(start, pageSize).IndexOf(marker) >= 0)
					{
						seen.Add(page);
						result.Add(page);
						break;
					}
				}
			}
			return result;
		}

		[Fact]
		public void BuildQuarantineNotice_FormatsPlaylistEntriesSingularPluralAndAllCombinations()
		{
			Assert.Equal(
				"Playlist database was corrupted and recreated (playlist.db)",
				PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 0, 0, 0, 0));

			Assert.Equal(
				"Playlist database was corrupted and recreated (playlist.db); recovered 2 bookmarks and 1 resume position",
				PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 2, 1, 0, 0));

			Assert.Equal(
				"Playlist database was corrupted and recreated (playlist.db); recovered 1 bookmark, 2 resume positions, and 1 track preference",
				PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 1, 2, 1, 0));

			Assert.Equal(
				"Playlist database was corrupted and recreated (playlist.db); recovered 1 playlist entry, 0 bookmarks, and 0 resume positions",
				PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 0, 0, 0, 1));

			Assert.Equal(
				"Playlist database was corrupted and recreated (playlist.db); recovered 12 playlist entries, 2 bookmarks, and 1 resume position",
				PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 2, 1, 0, 12));

			Assert.Equal(
				"Playlist database was corrupted and recreated (playlist.db); recovered 1 playlist entry, 1 bookmark, 1 resume position, and 1 track preference",
				PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 1, 1, 1, 1));

			Assert.Equal(
				"Playlist database was corrupted and recreated (playlist.db); recovered 5 playlist entries, 2 bookmarks, 3 resume positions, and 4 track preferences",
				PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 2, 3, 4, 5));
		}

		[Fact]
		public async Task HeaderCorruption_RecoversExactNonAlphabeticalOrderAndAllMediaColumns()
		{
			var dir = CreateTempDir("header");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				var paths = BuildPermutedPaths(40);
				using (var seed = new PlaylistDatabase(dbPath))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, seed.GetSchemaVersion());
				}
				SeedNonAlphabeticalMedia(dbPath, paths, metaPadLen: 40);
				CheckpointAndClose(dbPath);
				CorruptHeaderMagic(dbPath, "CORRUPT_HEADER!!");

				using var db = new PlaylistDatabase(dbPath);
				Assert.Equal(40, db.LastRecoveredMediaFilesCountForTests);
				Assert.Equal((1, 1), db.LastRecoveryCountsForTests);
				Assert.Equal(1, db.LastRecoveredTrackPreferencesCountForTests);
				Assert.NotNull(db.StartupQuarantineNotice);
				Assert.Contains("40 playlist entries", db.StartupQuarantineNotice!, StringComparison.Ordinal);

				var recovered = await db.GetAllFilesAsync();
				Assert.Equal(paths, recovered.Select(f => f.FilePath).ToList());
				Assert.Equal(10_000L, recovered[0].DurationMs);
				Assert.Equal("0", recovered[0].Metadata["idx"]);

				using var verify = new SqliteConnection($"Data Source={dbPath};Pooling=False");
				verify.Open();
				using var cmd = new SqliteCommand(
					"SELECT LastPlayed, FaceScanHash, FaceSubjectsSummary, InPlaylist FROM MediaFiles WHERE FilePath = @p;",
					verify);
				cmd.Parameters.AddWithValue("@p", paths[0]);
				using var r = cmd.ExecuteReader();
				Assert.True(r.Read());
				Assert.Equal("2026-12-23T01:00:00.0000000Z", r.GetString(0));
				Assert.Equal("hash_0000", r.GetString(1));
				Assert.Equal("Alice", r.GetString(2));
				Assert.Equal(1L, r.GetInt64(3));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task WalRecovery_PreservesUncheckpointedAdditions_AndFallsBackWhenWalDropsMediaFiles()
		{
			var dir = CreateTempDir("wal");
			try
			{
				var basePaths = BuildPermutedPaths(10, "BASE");
				var extraPath = @"C:\media\WAL_EXTRA_ZZZZ.mp4";
				var seedPath = Path.Combine(dir, "seed.db");
				var baseCopy = Path.Combine(dir, "base.db");
				var walCopy = Path.Combine(dir, "wal.bin");
				var badHdrCopy = Path.Combine(dir, "badhdr.db");

				using (var seed = new PlaylistDatabase(seedPath))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, seed.GetSchemaVersion());
				}
				SeedNonAlphabeticalMedia(seedPath, basePaths, metaPadLen: 0, includeBookmarksPosAndTp: false);
				CheckpointAndClose(seedPath);

				// Hold a read txn so the WAL-only insert stays exclusively in -wal.
				using (var reader = new SqliteConnection($"Data Source={seedPath};Mode=ReadOnly;Pooling=False"))
				{
					reader.Open();
					using var rTxn = reader.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM MediaFiles;", reader, rTxn)) { _ = c.ExecuteScalar(); }

					using (var writer = new SqliteConnection($"Data Source={seedPath};Pooling=False"))
					{
						writer.Open();
						using var ins = new SqliteCommand(
							"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (@p, 'WAL_EXTRA_ZZZZ.mp4', 'C:\\media', 99000, '', '', '', '', 1);",
							writer);
						ins.Parameters.AddWithValue("@p", extraPath);
						ins.ExecuteNonQuery();
					}

					CopyFileShared(seedPath, baseCopy);
					CopyFileShared(seedPath + "-wal", walCopy);
				}

				// Attempt 1 with WAL: includes extraPath at end.
				using (var t1 = new PlaylistDatabase(Path.Combine(dir, "t1.db")))
				{
					var (_, _, _, mf) = t1.RecoverAllFromQuarantinedCopy(baseCopy, walCopy);
					Assert.Equal(11, mf);
					var files = await t1.GetAllFilesAsync();
					Assert.Equal(basePaths.Append(extraPath).ToList(), files.Select(f => f.FilePath).ToList());
				}

				// Attempt 3 with WAL: header damaged + uncheckpointed WAL.
				File.Copy(baseCopy, badHdrCopy, overwrite: true);
				CorruptHeaderMagic(badHdrCopy, "BROKEN_WAL_HDR!!");
				using (var t3 = new PlaylistDatabase(Path.Combine(dir, "t3.db")))
				{
					var (_, _, _, mf) = t3.RecoverAllFromQuarantinedCopy(badHdrCopy, walCopy);
					Assert.Equal(11, mf);
					var files = await t3.GetAllFilesAsync();
					Assert.Equal(basePaths.Append(extraPath).ToList(), files.Select(f => f.FilePath).ToList());
				}

				// Attempt 2 & Attempt 3 without WAL: WAL drops MediaFiles table.
				var dropSeed = Path.Combine(dir, "drop_seed.db");
				var dropBase = Path.Combine(dir, "drop_base.db");
				var dropWal = Path.Combine(dir, "drop_wal.bin");
				var dropBadHdr = Path.Combine(dir, "drop_badhdr.db");
				using (var seed = new PlaylistDatabase(dropSeed)) { }
				SeedNonAlphabeticalMedia(dropSeed, basePaths, metaPadLen: 0, includeBookmarksPosAndTp: false);
				CheckpointAndClose(dropSeed);

				using (var reader = new SqliteConnection($"Data Source={dropSeed};Mode=ReadOnly;Pooling=False"))
				{
					reader.Open();
					using var rTxn = reader.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM MediaFiles;", reader, rTxn)) { _ = c.ExecuteScalar(); }

					using (var writer = new SqliteConnection($"Data Source={dropSeed};Pooling=False"))
					{
						writer.Open();
						using var drop = new SqliteCommand("DROP TABLE MediaFiles;", writer);
						drop.ExecuteNonQuery();
					}

					CopyFileShared(dropSeed, dropBase);
					CopyFileShared(dropSeed + "-wal", dropWal);
				}

				using (var t2 = new PlaylistDatabase(Path.Combine(dir, "t2.db")))
				{
					var (_, _, _, mf) = t2.RecoverAllFromQuarantinedCopy(dropBase, dropWal);
					Assert.Equal(10, mf);
					Assert.Equal(basePaths, (await t2.GetAllFilesAsync()).Select(f => f.FilePath).ToList());
				}

				File.Copy(dropBase, dropBadHdr, overwrite: true);
				CorruptHeaderMagic(dropBadHdr, "BROKEN_HDR_DROP!");
				using (var t3NoWal = new PlaylistDatabase(Path.Combine(dir, "t3_nowal.db")))
				{
					var (_, _, _, mf) = t3NoWal.RecoverAllFromQuarantinedCopy(dropBadHdr, dropWal);
					Assert.Equal(10, mf);
					Assert.Equal(basePaths, (await t3NoWal.GetAllFilesAsync()).Select(f => f.FilePath).ToList());
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task MiddleLeafAndStrandedMiddleLeafCorruption_RecoverAllSurvivingEntriesInExactOrder()
		{
			var dir = CreateTempDir("leaves");
			try
			{
				var paths = BuildPermutedPaths(120);
				var seedPath = Path.Combine(dir, "seed.db");
				using (var seed = new PlaylistDatabase(seedPath)) { }
				SeedNonAlphabeticalMedia(seedPath, paths, metaPadLen: 200);
				CheckpointAndClose(seedPath);

				var (pageSize, _, _) = InspectSchemaPages(seedPath);
				var leafPages = FindMediaLeafPagesInOrder(seedPath, paths);
				Assert.True(leafPages.Count >= 5, $"Expected >=5 MediaFiles leaf pages, found {leafPages.Count}.");

				// Case A: Single middle leaf page damaged.
				var singleDb = Path.Combine(dir, "single.db");
				File.Copy(seedPath, singleDb, overwrite: true);
				var raw = File.ReadAllBytes(singleDb);
				int midLeaf = leafPages[leafPages.Count / 2];
				var wipedPageBytes = raw.AsSpan((midLeaf - 1) * pageSize, pageSize).ToArray();
				var expectedSingle = paths.Where(p => wipedPageBytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Path.GetFileName(p))) < 0).ToList();
				Assert.InRange(expectedSingle.Count, 50, 119);
				OverwritePageWithFF(singleDb, midLeaf, pageSize);

				using (var dbA = new PlaylistDatabase(singleDb))
				{
					var files = await dbA.GetAllFilesAsync();
					Assert.Equal(expectedSingle.Count, dbA.LastRecoveredMediaFilesCountForTests);
					Assert.Equal(expectedSingle, files.Select(f => f.FilePath).ToList());
					Assert.NotNull(dbA.StartupQuarantineNotice);
					Assert.Contains($"{expectedSingle.Count} playlist entries", dbA.StartupQuarantineNotice!, StringComparison.Ordinal);
				}

				// Case B: Two non-adjacent leaf pages damaged -> stranded leaf page between them MUST still be recovered!
				var strandedDb = Path.Combine(dir, "stranded.db");
				File.Copy(seedPath, strandedDb, overwrite: true);
				int leafLeft = leafPages[1];
				int leafMidStranded = leafPages[2];
				int leafRight = leafPages[3];
				var leftBytes = raw.AsSpan((leafLeft - 1) * pageSize, pageSize).ToArray();
				var rightBytes = raw.AsSpan((leafRight - 1) * pageSize, pageSize).ToArray();
				var strandedBytes = raw.AsSpan((leafMidStranded - 1) * pageSize, pageSize).ToArray();
				var expectedStranded = paths
					.Where(p =>
					{
						var m = Encoding.ASCII.GetBytes(Path.GetFileName(p));
						return leftBytes.AsSpan().IndexOf(m) < 0 && rightBytes.AsSpan().IndexOf(m) < 0;
					})
					.ToList();
				var strandedEntries = paths.Where(p => strandedBytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Path.GetFileName(p))) >= 0).ToList();
				Assert.NotEmpty(strandedEntries);

				OverwritePageWithFF(strandedDb, leafLeft, pageSize);
				OverwritePageWithFF(strandedDb, leafRight, pageSize);

				using (var dbB = new PlaylistDatabase(strandedDb))
				{
					var files = await dbB.GetAllFilesAsync();
					Assert.Equal(expectedStranded.Count, dbB.LastRecoveredMediaFilesCountForTests);
					Assert.Equal(expectedStranded, files.Select(f => f.FilePath).ToList());
					foreach (var s in strandedEntries)
					{
						Assert.Contains(s, files.Select(f => f.FilePath));
					}
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task InactiveRowsAndFreelistPages_AreNeverResurrectedDuringRecovery()
		{
			var dir = CreateTempDir("freelist");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				var activePaths = BuildPermutedPaths(30, "ACT");
				var deletedPaths = BuildPermutedPaths(25, "DEL");
				var inactivePaths = BuildPermutedPaths(10, "INACT");

				using (var seed = new PlaylistDatabase(dbPath)) { }
				SeedNonAlphabeticalMedia(dbPath, activePaths, metaPadLen: 200, includeBookmarksPosAndTp: true);
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					using var txn = conn.BeginTransaction();
					using (var ins = new SqliteCommand(
						"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (@p, @n, 'C:\\media', 5000, '', '', '', @m, @inPl);",
						conn, txn))
					{
						var pP = ins.Parameters.Add("@p", SqliteType.Text);
						var pN = ins.Parameters.Add("@n", SqliteType.Text);
						var pM = ins.Parameters.Add("@m", SqliteType.Text);
						var pIn = ins.Parameters.Add("@inPl", SqliteType.Integer);
						var pad = $"{{\"pad\":\"{new string('D', 200)}\"}}";
						foreach (var dp in deletedPaths)
						{
							pP.Value = dp;
							pN.Value = Path.GetFileName(dp);
							pM.Value = pad;
							pIn.Value = 1;
							ins.ExecuteNonQuery();
						}
						foreach (var ip in inactivePaths)
						{
							pP.Value = ip;
							pN.Value = Path.GetFileName(ip);
							pM.Value = pad;
							pIn.Value = 0;
							ins.ExecuteNonQuery();
						}
					}
					txn.Commit();
				}
				CheckpointAndClose(dbPath);

				// Delete the 25 deletedPaths so their pages move onto SQLite's freelist (without VACUUM).
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					using var del = new SqliteCommand("DELETE FROM MediaFiles WHERE FilePath LIKE '%DEL_%';", conn);
					Assert.Equal(25, del.ExecuteNonQuery());
				}
				CheckpointAndClose(dbPath);

				// Verify B-tree fallback directly skips freelist pages and InPlaylist=0 rows.
				var fbMf = new List<PlaylistDatabase.RecoveredMediaFileRow>();
				SqliteBtreeFallbackReader.AddMissingRows(dbPath, null, null, null, fbMf);
				Assert.Equal(activePaths, fbMf.Select(m => m.FilePath).ToList());

				// Corrupt MediaFiles root page and confirm recovery restores only activePaths in exact order.
				var (ps, roots, _) = InspectSchemaPages(dbPath);
				OverwritePageWithFF(dbPath, roots["MediaFiles"], ps);

				using var db = new PlaylistDatabase(dbPath);
				var recovered = await db.GetAllFilesAsync();
				Assert.Equal(activePaths, recovered.Select(f => f.FilePath).ToList());
				Assert.Equal(activePaths.Count, db.LastRecoveredMediaFilesCountForTests);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task LegacyMinimalAndMalformedMediaFilesRows_AreHandledSafely()
		{
			var dir = CreateTempDir("legacy_mf");
			try
			{
				// 1. Minimal legacy table with only FilePath.
				var minPath = Path.Combine(dir, "minimal.db");
				using (var conn = new SqliteConnection($"Data Source={minPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						PRAGMA user_version = 3;
						CREATE TABLE MediaFiles (FilePath TEXT);
						INSERT INTO MediaFiles VALUES ('C:\m\second.mp4');
						INSERT INTO MediaFiles VALUES ('C:\m\first.mp4');
						INSERT INTO MediaFiles VALUES ('   ');", conn);
					cmd.ExecuteNonQuery();
				}

				using (var tMin = new PlaylistDatabase(Path.Combine(dir, "t_min.db")))
				{
					var (_, _, _, mf) = tMin.RecoverAllFromQuarantinedCopy(minPath, null);
					Assert.Equal(2, mf);
					var files = await tMin.GetAllFilesAsync();
					Assert.Equal(new[] { @"C:\m\second.mp4", @"C:\m\first.mp4" }, files.Select(f => f.FilePath).ToArray());
					Assert.Equal("second.mp4", files[0].Filename);
					Assert.Equal(@"C:\m", files[0].Directory);
					Assert.Equal(0L, files[0].DurationMs);
				}

				// 2. Missing FilePath column -> 0 recovered.
				var noFpPath = Path.Combine(dir, "nofp.db");
				using (var conn = new SqliteConnection($"Data Source={noFpPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand("CREATE TABLE MediaFiles (Filename TEXT); INSERT INTO MediaFiles VALUES ('a.mp4');", conn);
					cmd.ExecuteNonQuery();
				}
				using (var tNoFp = new PlaylistDatabase(Path.Combine(dir, "t_nofp.db")))
				{
					var (_, _, _, mf) = tNoFp.RecoverAllFromQuarantinedCopy(noFpPath, null);
					Assert.Equal(0, mf);
				}

				// 3. Relaxed schema with malformed rows (blob FilePath, text DurationMs, negative DurationMs, non-int InPlaylist, duplicate FilePath).
				var badPath = Path.Combine(dir, "bad.db");
				using (var conn = new SqliteConnection($"Data Source={badPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE MediaFiles (
							FilePath TEXT, Filename TEXT, Directory TEXT, DurationMs INTEGER,
							LastPlayed TEXT, FaceScanHash TEXT, FaceSubjectsSummary TEXT, Metadata TEXT, InPlaylist INTEGER
						);
						INSERT INTO MediaFiles VALUES (X'DEADBEEF', 'blob.mp4', 'C:\m', 1000, '', '', '', '', 1);
						INSERT INTO MediaFiles VALUES ('C:\m\bad_dur.mp4', 'bad_dur.mp4', 'C:\m', 'not_int', '', '', '', '', 1);
						INSERT INTO MediaFiles VALUES ('C:\m\bad_inpl.mp4', 'bad_inpl.mp4', 'C:\m', 1000, '', '', '', '', 'yes');
						INSERT INTO MediaFiles VALUES ('C:\m\inactive.mp4', 'inactive.mp4', 'C:\m', 1000, '', '', '', '', 0);
						INSERT INTO MediaFiles VALUES ('C:\m\null_inpl.mp4', 'null_inpl.mp4', 'C:\m', 1000, '', '', '', '', NULL);
						INSERT INTO MediaFiles VALUES ('C:\m\good_neg.mp4', NULL, NULL, -500, NULL, NULL, NULL, NULL, 1);
						INSERT INTO MediaFiles VALUES ('C:\m\good_neg.mp4', 'dup.mp4', 'C:\m', 999, '', '', '', '', 1);
						INSERT INTO MediaFiles VALUES ('C:\m\good_ok.mp4', 'good_ok.mp4', 'C:\m', 12345, '', '', '', '', 1);", conn);
					cmd.ExecuteNonQuery();
				}

				using (var tBad = new PlaylistDatabase(Path.Combine(dir, "t_bad.db")))
				{
					var (_, _, _, mf) = tBad.RecoverAllFromQuarantinedCopy(badPath, null);
					Assert.Equal(2, mf);
					var files = await tBad.GetAllFilesAsync();
					Assert.Equal(new[] { @"C:\m\good_neg.mp4", @"C:\m\good_ok.mp4" }, files.Select(f => f.FilePath).ToArray());
					Assert.Equal("good_neg.mp4", files[0].Filename);
					Assert.Equal(@"C:\m", files[0].Directory);
					Assert.Equal(0L, files[0].DurationMs);
					Assert.Equal(12345L, files[1].DurationMs);
				}

				// 4. Empty playlist (SQL read succeeds with 0 rows) must NOT run B-tree scan on stale pages.
				var emptyDb = Path.Combine(dir, "empty.db");
				using (var seed = new PlaylistDatabase(emptyDb))
				{
					Assert.True(await seed.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\m\stale.mp4", Filename = "stale.mp4", Directory = @"C:\m", DurationMs = 1000 }));
					Assert.Equal(1, await seed.ClearAllMediaFilesAsync());
				}
				CheckpointAndClose(emptyDb);
				using (var tEmpty = new PlaylistDatabase(Path.Combine(dir, "t_empty.db")))
				{
					var (_, _, _, mf) = tEmpty.RecoverAllFromQuarantinedCopy(emptyDb, null);
					Assert.Equal(0, mf);
					Assert.Empty(await tEmpty.GetAllFilesAsync());
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void RecoverAllFromQuarantinedCopy_LogsMediaFilesCountsWithAndWithoutTrackPreferences()
		{
			var dir = CreateTempDir("logs");
			var log1 = Path.Combine(dir, "with_tp.log");
			var log2 = Path.Combine(dir, "no_tp.log");
			try
			{
				var paths = BuildPermutedPaths(3, "LOG");
				var srcWithTp = Path.Combine(dir, "src_with_tp.db");
				var srcNoTp = Path.Combine(dir, "src_no_tp.db");
				using (var s1 = new PlaylistDatabase(srcWithTp)) { }
				using (var s2 = new PlaylistDatabase(srcNoTp)) { }
				SeedNonAlphabeticalMedia(srcWithTp, paths, metaPadLen: 0, includeBookmarksPosAndTp: true);
				SeedNonAlphabeticalMedia(srcNoTp, paths, metaPadLen: 0, includeBookmarksPosAndTp: false);
				CheckpointAndClose(srcWithTp);
				CheckpointAndClose(srcNoTp);

				Logger.Initialize(log1);
				try
				{
					using var target = new PlaylistDatabase(Path.Combine(dir, "t1.db"));
					Assert.Equal((1, 1, 1, 3), target.RecoverAllFromQuarantinedCopy(srcWithTp, null));
					var text = ReadLogShared(log1);
					Assert.Contains("Recovered 3 playlist entry(ies), 1 bookmark(s), 1 resume position(s), and 1 track preference(s) from quarantined database copy.", text, StringComparison.Ordinal);
				}
				finally
				{
					Logger.Shutdown();
				}

				Logger.Initialize(log2);
				try
				{
					using var target = new PlaylistDatabase(Path.Combine(dir, "t2.db"));
					Assert.Equal((0, 0, 0, 3), target.RecoverAllFromQuarantinedCopy(srcNoTp, null));
					var text = ReadLogShared(log2);
					Assert.Contains("Recovered 3 playlist entry(ies), 0 bookmark(s), and 0 resume position(s) from quarantined database copy.", text, StringComparison.Ordinal);
				}
				finally
				{
					Logger.Shutdown();
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Theory]
		[InlineData("file_list")]
		[InlineData("bookmarks")]
		[InlineData("truncated")]
		[InlineData("header")]
		public async Task UpgradedDatabases_V1100_And_V1130_RecoverMatchingMediaFilesOrder(string mode)
		{
			var dir = CreateTempDir($"upg_{mode}");
			try
			{
				var paths = BuildPermutedPaths(60, "UPG");
				var fresh = Path.Combine(dir, "fresh.db");
				using (var s = new PlaylistDatabase(fresh)) { }
				SeedNonAlphabeticalMedia(fresh, paths);
				CheckpointAndClose(fresh);

				var v110 = CreateUpgradedDb(dir, "v110.db", 7, paths);
				var v113 = CreateUpgradedDb(dir, "v113.db", 8, paths);
				Assert.Equal(0x05, ReadPage1Type(v110));
				Assert.Equal(0x05, ReadPage1Type(v113));

				foreach (var path in new[] { fresh, v110, v113 })
				{
					if (mode == "file_list")
					{
						var (ps, roots, _) = InspectSchemaPages(path);
						OverwritePageWithFF(path, roots["MediaFiles"], ps);
					}
					else if (mode == "bookmarks")
					{
						var (ps, roots, _) = InspectSchemaPages(path);
						OverwritePageWithFF(path, roots["Bookmarks"], ps);
					}
					else if (mode == "truncated")
					{
						var (ps, _, _) = InspectSchemaPages(path);
						var raw = File.ReadAllBytes(path);
						File.WriteAllBytes(path, raw.Take(raw.Length - ps * 2).ToArray());
					}
					else if (mode == "header")
					{
						CorruptHeaderMagic(path, "CORRUPT_HEADER!!");
					}
				}

				async Task<List<string>> RecoverOrderAsync(string p, string m)
				{
					using var db = new PlaylistDatabase(p);
					var files = await db.GetAllFilesAsync();
					if (db.StartupQuarantineNotice == null && m == "bookmarks")
					{
						_ = await db.GetBookmarksAsync(paths[0]);
						files = await db.GetAllFilesAsync();
					}
					Assert.NotNull(db.StartupQuarantineNotice);
					Assert.True(db.LastRecoveredMediaFilesCountForTests > 0);
					return files.Select(f => f.FilePath).ToList();
				}

				var orderFresh = await RecoverOrderAsync(fresh, mode);
				var order110 = await RecoverOrderAsync(v110, mode);
				var order113 = await RecoverOrderAsync(v113, mode);

				if (mode is "file_list" or "bookmarks" or "header")
				{
					Assert.Equal(paths, orderFresh);
				}
				Assert.Equal(orderFresh, order110);
				Assert.Equal(orderFresh, order113);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainForm_Sta_RestoresDamagedPlaylistInExactOrderWithNoticeCount()
		{
			StaTestHelper.Run(() =>
			{
				var dir = CreateTempDir("sta_mf");
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
					var dbPath = Path.Combine(dir, "playlist.db");
					var paths = new List<string>();
					for (int k = 0; k < 25; k++)
					{
						int permuted = ((k * 7) + 3) % 25;
						var fp = Path.Combine(dir, $"sta_{permuted:D2}_seq_{k:D2}.mp4");
						File.WriteAllBytes(fp, new byte[64]);
						paths.Add(fp);
					}

					using (var seed = new PlaylistDatabase(dbPath)) { }
					SeedNonAlphabeticalMedia(dbPath, paths, metaPadLen: 20, includeBookmarksPosAndTp: true);
					CheckpointAndClose(dbPath);
					CorruptHeaderMagic(dbPath, "CORRUPT_HEADER!!");

					using var db = new PlaylistDatabase(dbPath);
					Assert.Equal(25, db.LastRecoveredMediaFilesCountForTests);
					Assert.NotNull(db.StartupQuarantineNotice);
					Assert.Contains("25 playlist entries", db.StartupQuarantineNotice!, StringComparison.Ordinal);

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
					var snapshot = form.GetPlaylistSnapshotForTests();
					Assert.Equal(paths, snapshot.Select(f => f.FilePath).ToList());
				}
				finally
				{
					SafeDeleteDir(dir);
				}
			});
		}

		[Fact]
		public async Task PreV3DatabaseWithoutInPlaylist_WithDamagedHeader_DoesNotAutoRestoreLegacyHistory()
		{
			var dir = CreateTempDir("prev3_policy");
			try
			{
				// 1. Exact v1.2 schema (user_version=0, no InPlaylist column) with damaged header:
				// must NOT auto-restore unpruned legacy history rows.
				var v12Db = Path.Combine(dir, "v12_damaged.db");
				using (var conn = new SqliteConnection($"Data Source={v12Db};Pooling=False"))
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
						INSERT INTO MediaFiles VALUES ('C:\Videos\old_history_1.mp4', 'old_history_1.mp4', 'C:\Videos', 10000, '2026-12-06T00:00:00Z', 'h1', '1 subject', '{}');
						INSERT INTO MediaFiles VALUES ('C:\Videos\old_history_2.mp4', 'old_history_2.mp4', 'C:\Videos', 20000, '2026-12-06T01:00:00Z', 'h2', '', '{}');",
						conn);
					cmd.ExecuteNonQuery();
				}
				CheckpointAndClose(v12Db);
				CorruptHeaderMagic(v12Db, "CORRUPT_HEADER!!");

				using (var db12 = new PlaylistDatabase(v12Db))
				{
					Assert.Equal(0, db12.LastRecoveredMediaFilesCountForTests);
					Assert.Empty(await db12.GetAllFilesAsync());
					Assert.NotNull(db12.StartupQuarantineNotice);
					Assert.DoesNotContain("playlist entr", db12.StartupQuarantineNotice!, StringComparison.OrdinalIgnoreCase);
				}

				// 2. user_version=2 without InPlaylist, WITH Bookmarks and PlaybackPositions, and damaged header:
				// MediaFiles must stay inactive while bookmarks and resume positions still recover.
				var v2NoColDb = Path.Combine(dir, "v2_nocol_damaged.db");
				using (var conn = new SqliteConnection($"Data Source={v2NoColDb};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						PRAGMA user_version = 2;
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
						CREATE TABLE Bookmarks (
							Id INTEGER PRIMARY KEY AUTOINCREMENT,
							FilePath TEXT NOT NULL,
							Name TEXT NOT NULL,
							PositionMs INTEGER NOT NULL DEFAULT 0,
							CreatedUtc TEXT NOT NULL
						);
						CREATE TABLE PlaybackPositions (
							FilePath TEXT PRIMARY KEY,
							PositionMs INTEGER NOT NULL DEFAULT 0,
							DurationMs INTEGER NOT NULL DEFAULT 0,
							UpdatedUtc TEXT NOT NULL
						);
						INSERT INTO MediaFiles VALUES ('C:\Videos\old_v2.mp4', 'old_v2.mp4', 'C:\Videos', 10000, '', '', '', '{}');
						INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc) VALUES (1, 'C:\Videos\old_v2.mp4', 'Keep Me', 2500, '2026-12-23T01:00:00.0000000Z');
						INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc) VALUES ('C:\Videos\old_v2.mp4', 4500, 10000, '2026-12-23T01:05:00.0000000Z');",
						conn);
					cmd.ExecuteNonQuery();
				}
				CheckpointAndClose(v2NoColDb);
				CorruptHeaderMagic(v2NoColDb, "CORRUPT_HEADER!!");

				using (var db2 = new PlaylistDatabase(v2NoColDb))
				{
					Assert.Equal(0, db2.LastRecoveredMediaFilesCountForTests);
					Assert.Equal((1, 1), db2.LastRecoveryCountsForTests);
					Assert.Empty(await db2.GetAllFilesAsync());
					Assert.NotNull(db2.StartupQuarantineNotice);
					Assert.DoesNotContain("playlist entr", db2.StartupQuarantineNotice!, StringComparison.OrdinalIgnoreCase);
				}

				// 3. user_version=2 WITH explicit InPlaylist column: recover only active rows (kills || -> &&).
				var v2WithColDb = Path.Combine(dir, "v2_withcol_damaged.db");
				using (var conn = new SqliteConnection($"Data Source={v2WithColDb};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						PRAGMA user_version = 2;
						CREATE TABLE MediaFiles (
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
						INSERT INTO MediaFiles VALUES ('C:\Videos\active_v2.mp4', 'active_v2.mp4', 'C:\Videos', 10000, '', '', '', '{}', 1);
						INSERT INTO MediaFiles VALUES ('C:\Videos\inactive_v2.mp4', 'inactive_v2.mp4', 'C:\Videos', 10000, '', '', '', '{}', 0);",
						conn);
					cmd.ExecuteNonQuery();
				}
				CheckpointAndClose(v2WithColDb);
				CorruptHeaderMagic(v2WithColDb, "CORRUPT_HEADER!!");

				using (var db2Col = new PlaylistDatabase(v2WithColDb))
				{
					Assert.Equal(1, db2Col.LastRecoveredMediaFilesCountForTests);
					var files = await db2Col.GetAllFilesAsync();
					Assert.Single(files);
					Assert.Equal(@"C:\Videos\active_v2.mp4", files[0].FilePath);
				}

				// 4. user_version=3 WITHOUT InPlaylist column: recovers rows (>= 3 boundary kills > 3).
				var v3NoColDb = Path.Combine(dir, "v3_nocol_damaged.db");
				using (var conn = new SqliteConnection($"Data Source={v3NoColDb};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						PRAGMA user_version = 3;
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
						INSERT INTO MediaFiles VALUES ('C:\Videos\v3_keep.mp4', 'v3_keep.mp4', 'C:\Videos', 10000, '', '', '', '{}');",
						conn);
					cmd.ExecuteNonQuery();
				}
				CheckpointAndClose(v3NoColDb);
				CorruptHeaderMagic(v3NoColDb, "CORRUPT_HEADER!!");

				using (var db3 = new PlaylistDatabase(v3NoColDb))
				{
					Assert.Equal(1, db3.LastRecoveredMediaFilesCountForTests);
					var files = await db3.GetAllFilesAsync();
					Assert.Single(files);
					Assert.Equal(@"C:\Videos\v3_keep.mp4", files[0].FilePath);
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		private static void CorruptWalFrameForPageAndFixChecksums(string walPath, int pageSize, uint targetPageNumber, int start = 0, int? length = null)
		{
			const int walHeaderSize = 32;
			const int walFrameHeaderSize = 24;
			const uint walMagicLe = 0x377F0682;
			const uint walMagicBe = 0x377F0683;

			var walBytes = File.ReadAllBytes(walPath);
			Assert.True(walBytes.Length >= walHeaderSize + walFrameHeaderSize + pageSize);

			uint magic = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(0, 4));
			Assert.True(magic == walMagicLe || magic == walMagicBe, $"Unexpected WAL magic 0x{magic:X8}");
			bool bigEndianWords = magic == walMagicBe;

			static (uint S0, uint S1) UpdateWalChecksum(ReadOnlySpan<byte> data, bool beWords, uint s0, uint s1)
			{
				unchecked
				{
					for (int i = 0; i + 8 <= data.Length; i += 8)
					{
						uint x0 = beWords
							? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4))
							: BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
						uint x1 = beWords
							? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i + 4, 4))
							: BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
						s0 += x0 + s1;
						s1 += x1 + s0;
					}
				}
				return (s0, s1);
			}

			var (s0, s1) = UpdateWalChecksum(walBytes.AsSpan(0, 24), bigEndianWords, 0u, 0u);
			int stride = walFrameHeaderSize + pageSize;
			int corruptedCount = 0;
			for (int offset = walHeaderSize; offset + stride <= walBytes.Length; offset += stride)
			{
				uint pageNumber = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(offset, 4));
				if (pageNumber == targetPageNumber)
				{
					walBytes.AsSpan(offset + walFrameHeaderSize + start, length ?? pageSize).Fill(0xFF);
					corruptedCount++;
				}

				(s0, s1) = UpdateWalChecksum(walBytes.AsSpan(offset, 8), bigEndianWords, s0, s1);
				(s0, s1) = UpdateWalChecksum(walBytes.AsSpan(offset + walFrameHeaderSize, pageSize), bigEndianWords, s0, s1);
				BinaryPrimitives.WriteUInt32BigEndian(walBytes.AsSpan(offset + 16, 4), s0);
				BinaryPrimitives.WriteUInt32BigEndian(walBytes.AsSpan(offset + 20, 4), s1);
			}

			Assert.True(corruptedCount > 0, $"No WAL frame found for page {targetPageNumber}");
			File.WriteAllBytes(walPath, walBytes);
		}

		[Fact]
		public async Task WalPartialTableCorruption_RetriesFailedTableWithoutWalWhilePreservingIntactWalRows()
		{
			var dir = CreateTempDir("wal_partial");
			try
			{
				var basePaths = BuildPermutedPaths(5, "WALP");
				var extraPath = @"C:\media\WAL_MEDIA_EXTRA.mp4";
				var seedPath = Path.Combine(dir, "seed.db");
				var baseCopy = Path.Combine(dir, "base.db");
				var walCopy = Path.Combine(dir, "wal.bin");
				var walBadBm = Path.Combine(dir, "wal_bad_bm.bin");
				var walBadMf = Path.Combine(dir, "wal_bad_mf.bin");
				var badHdrCopy = Path.Combine(dir, "badhdr.db");

				using (var seed = new PlaylistDatabase(seedPath))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, seed.GetSchemaVersion());
				}
				SeedNonAlphabeticalMedia(seedPath, basePaths, metaPadLen: 0, includeBookmarksPosAndTp: false);
				using (var conn = new SqliteConnection($"Data Source={seedPath};Pooling=False"))
				{
					conn.Open();
					using var bm1 = new SqliteCommand(
						"INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (1, @p, 'Mark 1', 1000, '2026-12-23T01:00:00.0000000Z', 'v2:10:a');",
						conn);
					bm1.Parameters.AddWithValue("@p", basePaths[0]);
					bm1.ExecuteNonQuery();
					using var bm2 = new SqliteCommand(
						"INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (2, @p, 'Mark 2', 2000, '2026-12-23T01:01:00.0000000Z', 'v2:10:a');",
						conn);
					bm2.Parameters.AddWithValue("@p", basePaths[0]);
					bm2.ExecuteNonQuery();
				}
				CheckpointAndClose(seedPath);

				var (pageSize, roots, _) = InspectSchemaPages(seedPath);
				uint mfRoot = (uint)roots["MediaFiles"];
				uint bmRoot = (uint)roots["Bookmarks"];
				Assert.NotEqual(mfRoot, bmRoot);

				// Hold a read transaction so both the new MediaFiles row and new Bookmarks row stay in -wal.
				using (var reader = new SqliteConnection($"Data Source={seedPath};Mode=ReadOnly;Pooling=False"))
				{
					reader.Open();
					using var rTxn = reader.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM MediaFiles;", reader, rTxn)) { _ = c.ExecuteScalar(); }

					using (var writer = new SqliteConnection($"Data Source={seedPath};Pooling=False"))
					{
						writer.Open();
						using var insMf = new SqliteCommand(
							"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (@p, 'WAL_MEDIA_EXTRA.mp4', 'C:\\media', 55000, '', '', '', '', 1);",
							writer);
						insMf.Parameters.AddWithValue("@p", extraPath);
						insMf.ExecuteNonQuery();

						using var insBm = new SqliteCommand(
							"INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (3, @p, 'Mark 3 WAL', 3000, '2026-12-23T01:02:00.0000000Z', 'v2:10:a');",
							writer);
						insBm.Parameters.AddWithValue("@p", basePaths[0]);
						insBm.ExecuteNonQuery();
					}

					CopyFileShared(seedPath, baseCopy);
					CopyFileShared(seedPath + "-wal", walCopy);
				}

				// Scenario A (Attempt 1 -> Attempt 2): corrupt Bookmarks frame in WAL while MediaFiles is intact.
				File.Copy(walCopy, walBadBm, overwrite: true);
				CorruptWalFrameForPageAndFixChecksums(walBadBm, pageSize, bmRoot);
				using (var tA = new PlaylistDatabase(Path.Combine(dir, "tA.db")))
				{
					var result = tA.RecoverAllFromQuarantinedCopy(baseCopy, walBadBm);
					Assert.Equal((2, 0, 0, 6), result);
					Assert.Equal(basePaths.Append(extraPath).ToList(), (await tA.GetAllFilesAsync()).Select(f => f.FilePath).ToList());
					var bms = await tA.GetBookmarksAsync(basePaths[0]);
					Assert.Equal(new[] { "Mark 1", "Mark 2" }, bms.Select(b => b.Name).ToArray());
				}

				// Scenario B (Attempt 3a -> 3b): damaged header + corrupt Bookmarks frame in WAL.
				File.Copy(baseCopy, badHdrCopy, overwrite: true);
				CorruptHeaderMagic(badHdrCopy, "CORRUPT_HEADER!!");
				using (var tB = new PlaylistDatabase(Path.Combine(dir, "tB.db")))
				{
					var result = tB.RecoverAllFromQuarantinedCopy(badHdrCopy, walBadBm);
					Assert.Equal((2, 0, 0, 6), result);
					Assert.Equal(basePaths.Append(extraPath).ToList(), (await tB.GetAllFilesAsync()).Select(f => f.FilePath).ToList());
					var bms = await tB.GetBookmarksAsync(basePaths[0]);
					Assert.Equal(new[] { "Mark 1", "Mark 2" }, bms.Select(b => b.Name).ToArray());
				}

				// Scenario C (Reverse): corrupt MediaFiles frame in WAL while Bookmarks is intact.
				File.Copy(walCopy, walBadMf, overwrite: true);
				CorruptWalFrameForPageAndFixChecksums(walBadMf, pageSize, mfRoot);
				using (var tC = new PlaylistDatabase(Path.Combine(dir, "tC.db")))
				{
					var result = tC.RecoverAllFromQuarantinedCopy(baseCopy, walBadMf);
					Assert.Equal((3, 0, 0, 5), result);
					Assert.Equal(basePaths, (await tC.GetAllFilesAsync()).Select(f => f.FilePath).ToList());
					var bms = await tC.GetBookmarksAsync(basePaths[0]);
					Assert.Equal(new[] { "Mark 1", "Mark 2", "Mark 3 WAL" }, bms.Select(b => b.Name).ToArray());
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task DamagedMediaFilesInteriorRoot_WithUncheckpointedWalAddition_RecoversWalAndMainRows()
		{
			var dir = CreateTempDir("wal_root_dmg");
			try
			{
				var basePaths = BuildPermutedPaths(60, "WROOT");
				var extraPath = @"C:\media\WAL_AFTER_ROOT_DAMAGE.mp4";
				var seedPath = Path.Combine(dir, "seed.db");
				var baseCopy = Path.Combine(dir, "base.db");
				var walCopy = Path.Combine(dir, "wal.bin");

				using (var seed = new PlaylistDatabase(seedPath))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, seed.GetSchemaVersion());
				}
				SeedNonAlphabeticalMedia(seedPath, basePaths, metaPadLen: 200, includeBookmarksPosAndTp: true);
				CheckpointAndClose(seedPath);

				var (pageSize, roots, _) = InspectSchemaPages(seedPath);
				int mfRootPage = roots["MediaFiles"];
				var rawSeed = File.ReadAllBytes(seedPath);
				Assert.Equal(0x05, rawSeed[(mfRootPage - 1) * pageSize]);

				// Hold a read txn so the new MediaFiles row writes only a leaf page (not the interior root) to -wal.
				using (var reader = new SqliteConnection($"Data Source={seedPath};Mode=ReadOnly;Pooling=False"))
				{
					reader.Open();
					using var rTxn = reader.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM MediaFiles;", reader, rTxn)) { _ = c.ExecuteScalar(); }

					using (var writer = new SqliteConnection($"Data Source={seedPath};Pooling=False"))
					{
						writer.Open();
						using var insMf = new SqliteCommand(
							"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES (@p, 'WAL_AFTER_ROOT_DAMAGE.mp4', 'C:\\media', 77000, '', '', '', '', 1);",
							writer);
						insMf.Parameters.AddWithValue("@p", extraPath);
						insMf.ExecuteNonQuery();
					}

					CopyFileShared(seedPath, baseCopy);
					CopyFileShared(seedPath + "-wal", walCopy);
				}

				OverwritePageWithFF(baseCopy, mfRootPage, pageSize);

				using var target = new PlaylistDatabase(Path.Combine(dir, "recovered.db"));
				var result = target.RecoverAllFromQuarantinedCopy(baseCopy, walCopy);
				Assert.Equal((1, 1, 1, 61), result);
				var recovered = await target.GetAllFilesAsync();
				Assert.Equal(basePaths.Append(extraPath).ToList(), recovered.Select(f => f.FilePath).ToList());
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task WalLeafBetweenTwoDamagedLeaves_IsRecovered_AndWinsOverTheOlderMainFile()
		{
			var dir = CreateTempDir("wal_stranded");
			try
			{
				var paths = BuildPermutedPaths(90, "WSTR");
				var seedPath = Path.Combine(dir, "seed.db");
				var baseCopy = Path.Combine(dir, "base.db");
				var walCopy = Path.Combine(dir, "wal.bin");

				using (var seed = new PlaylistDatabase(seedPath)) { }
				SeedNonAlphabeticalMedia(seedPath, paths.Take(30).ToList());
				CheckpointAndClose(seedPath);

				// 60 later entries exist only in the -wal file, because a read transaction holds back the checkpoint.
				// Between them, an entry of the main file is removed and added again, which moves it down the list.
				var moved = paths[5];
				var later = paths.Skip(30).ToList();
				var finalOrder = paths.Take(30).Where(p => p != moved).Concat(later.Take(30)).Append(moved).Concat(later.Skip(30)).ToList();
				using (var reader = new SqliteConnection($"Data Source={seedPath};Mode=ReadOnly;Pooling=False"))
				{
					reader.Open();
					using var rTxn = reader.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM MediaFiles;", reader, rTxn)) { _ = c.ExecuteScalar(); }
					SeedNonAlphabeticalMedia(seedPath, later.Take(30).ToList(), includeBookmarksPosAndTp: false);
					using (var writer = new SqliteConnection($"Data Source={seedPath};Pooling=False"))
					{
						writer.Open();
						using var del = new SqliteCommand("DELETE FROM MediaFiles WHERE FilePath = @p;", writer);
						del.Parameters.AddWithValue("@p", moved);
						Assert.Equal(1, del.ExecuteNonQuery());
					}
					SeedNonAlphabeticalMedia(seedPath, later.Skip(30).Prepend(moved).ToList(), includeBookmarksPosAndTp: false);
					CopyFileShared(seedPath, baseCopy);
					CopyFileShared(seedPath + "-wal", walCopy);
				}

				// A merged copy shows which pages the later entries are on.
				var merged = Path.Combine(dir, "merged.db");
				File.Copy(baseCopy, merged);
				File.Copy(walCopy, merged + "-wal");
				CheckpointAndClose(merged);
				var (pageSize, _, _) = InspectSchemaPages(merged);
				var mergedBytes = File.ReadAllBytes(merged);
				bool IsOnPage(string path, int page) =>
					mergedBytes.AsSpan((page - 1) * pageSize, pageSize).IndexOf(Encoding.ASCII.GetBytes(Path.GetFileName(path))) >= 0;
				var laterLeaves = FindMediaLeafPagesInOrder(merged, later);
				int stranded = laterLeaves.FindIndex(page => IsOnPage(moved, page));
				Assert.InRange(stranded, 1, laterLeaves.Count - 2);
				int damagedLeft = laterLeaves[stranded - 1];
				int damagedRight = laterLeaves[stranded + 1];
				Assert.True(Math.Min(damagedLeft, damagedRight) > new FileInfo(baseCopy).Length / pageSize, "The damaged pages must be absent from the main file.");
				var expected = finalOrder.Where(p => !IsOnPage(p, damagedLeft) && !IsOnPage(p, damagedRight)).ToList();

				CorruptWalFrameForPageAndFixChecksums(walCopy, pageSize, (uint)damagedLeft);
				CorruptWalFrameForPageAndFixChecksums(walCopy, pageSize, (uint)damagedRight);

				using var target = new PlaylistDatabase(Path.Combine(dir, "recovered.db"));
				var (_, _, _, mediaFiles) = target.RecoverAllFromQuarantinedCopy(baseCopy, walCopy);
				var recovered = (await target.GetAllFilesAsync()).Select(f => f.FilePath).ToList();
				Assert.Equal(expected, recovered);
				Assert.Equal(expected.Count, mediaFiles);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Theory]
		[InlineData(0, null)] // the whole page is damaged
		[InlineData(8, 6)] // only the places of its first three rows are damaged
		public async Task EntryRemovedInTheWal_StaysRemoved_WhenAnotherPageIsRestoredFromTheMainFile(int damageStart, int? damageLength)
		{
			var dir = CreateTempDir("wal_removed");
			try
			{
				var paths = BuildPermutedPaths(90, "WREM");
				var seedPath = Path.Combine(dir, "seed.db");
				var baseCopy = Path.Combine(dir, "base.db");
				var walCopy = Path.Combine(dir, "wal.bin");
				using (var seed = new PlaylistDatabase(seedPath)) { }
				SeedNonAlphabeticalMedia(seedPath, paths, includeBookmarksPosAndTp: false);
				CheckpointAndClose(seedPath);

				var (pageSize, _, _) = InspectSchemaPages(seedPath);
				var leaves = FindMediaLeafPagesInOrder(seedPath, paths);
				Assert.True(leaves.Count >= 3);
				var bytes = File.ReadAllBytes(seedPath);
				string FirstOnPage(int page) => paths.First(p =>
					bytes.AsSpan((page - 1) * pageSize, pageSize).IndexOf(Encoding.ASCII.GetBytes(Path.GetFileName(p))) >= 0);
				var removed = FirstOnPage(leaves[0]);
				var touched = FirstOnPage(leaves[1]);

				using (var writer = new SqliteConnection($"Data Source={seedPath};Pooling=False"))
				{
					writer.Open();
					using var change = new SqliteCommand("DELETE FROM MediaFiles WHERE FilePath = @removed; UPDATE MediaFiles SET DurationMs = DurationMs + 1 WHERE FilePath = @touched;", writer);
					change.Parameters.AddWithValue("@removed", removed);
					change.Parameters.AddWithValue("@touched", touched);
					Assert.Equal(2, change.ExecuteNonQuery());
					CopyFileShared(seedPath, baseCopy);
					CopyFileShared(seedPath + "-wal", walCopy);
				}
				CorruptWalFrameForPageAndFixChecksums(walCopy, pageSize, (uint)leaves[1], damageStart, damageLength);

				using var target = new PlaylistDatabase(Path.Combine(dir, "recovered.db"));
				var (_, _, _, mediaFiles) = target.RecoverAllFromQuarantinedCopy(baseCopy, walCopy);
				Assert.Equal(paths.Where(p => p != removed), (await target.GetAllFilesAsync()).Select(f => f.FilePath));
				Assert.Equal(paths.Count - 1, mediaFiles);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task WhatWasSeen_ComesFromTheMainFile_WhereTheWalIsDamaged_ButNotWhatWasRemovedInTheWal()
		{
			var dir = CreateTempDir("seen_wal");
			try
			{
				var paths = BuildPermutedPaths(300, "SEEN");
				var seedPath = Path.Combine(dir, "seed.db");
				var baseCopy = Path.Combine(dir, "base.db");
				var walCopy = Path.Combine(dir, "wal.bin");
				using (var seed = new PlaylistDatabase(seedPath)) await seed.MarkWatchedAsync(paths, isSeen: true);
				CheckpointAndClose(seedPath);

				var (pageSize, _, _) = InspectSchemaPages(seedPath);
				var leaves = FindMediaLeafPagesInOrder(seedPath, paths);
				Assert.True(leaves.Count >= 3);
				var bytes = File.ReadAllBytes(seedPath);
				string FirstOnPage(int page) => paths.First(p =>
					bytes.AsSpan((page - 1) * pageSize, pageSize).IndexOf(Encoding.ASCII.GetBytes(Path.GetFileName(p))) >= 0);
				var removed = FirstOnPage(leaves[0]);
				var touched = FirstOnPage(leaves[1]);

				using (var writer = new SqliteConnection($"Data Source={seedPath};Pooling=False"))
				{
					writer.Open();
					using var change = new SqliteCommand("DELETE FROM WatchHistory WHERE FilePath = @removed; UPDATE WatchHistory SET Seen = 0 WHERE FilePath = @touched;", writer);
					change.Parameters.AddWithValue("@removed", removed);
					change.Parameters.AddWithValue("@touched", touched);
					Assert.Equal(2, change.ExecuteNonQuery());
					CopyFileShared(seedPath, baseCopy);
					CopyFileShared(seedPath + "-wal", walCopy);
				}
				CorruptWalFrameForPageAndFixChecksums(walCopy, pageSize, (uint)leaves[1]);

				using var target = new PlaylistDatabase(Path.Combine(dir, "recovered.db"));
				target.RecoverAllFromQuarantinedCopy(baseCopy, walCopy);
				Assert.Equal(paths.Where(p => p != removed).Order(StringComparer.Ordinal), (await target.GetWatchEntriesAsync()).Keys.Order(StringComparer.Ordinal));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void HistoryClearedInTheWal_DoesNotComeBackFromTheMainFile()
		{
			var dir = CreateTempDir("cleared_wal");
			try
			{
				var seedPath = Path.Combine(dir, "seed.db");
				var baseCopy = Path.Combine(dir, "quarantined.db");
				var walCopy = Path.Combine(dir, "quarantined.db-wal");
				var paths = Enumerable.Range(0, 3).Select(i => $@"C:\media\cleared_{i}.mp4").ToList();
				using (var seed = new PlaylistDatabase(seedPath)) { }
				SeedNonAlphabeticalMedia(seedPath, paths);
				CheckpointAndClose(seedPath);

				using (var writer = new SqliteConnection($"Data Source={seedPath};Pooling=False"))
				{
					writer.Open();
					using var clear = new SqliteCommand("DELETE FROM MediaFiles; DELETE FROM Bookmarks; DELETE FROM PlaybackPositions; DELETE FROM MediaTrackPreferences;", writer);
					Assert.True(clear.ExecuteNonQuery() >= 6);
					CopyFileShared(seedPath, baseCopy);
					CopyFileShared(seedPath + "-wal", walCopy);
				}

				using var target = new PlaylistDatabase(Path.Combine(dir, "recovered.db"));
				Assert.Equal((3, true), (target.RecoverAllFromQuarantinedCopy(baseCopy, null).MediaFiles, new FileInfo(walCopy).Length > 0));
				using var cleared = new PlaylistDatabase(Path.Combine(dir, "recovered_with_wal.db"));
				Assert.Equal((0, 0, 0, 0), cleared.RecoverAllFromQuarantinedCopy(baseCopy, walCopy));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void BookmarksPositionsAndTracksBetweenTwoDamagedLeaves_AreRecovered()
		{
			var dir = CreateTempDir("stranded_other");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				var pad = new string('x', 280);
				using (var seed = new PlaylistDatabase(dbPath)) { }
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					using var txn = conn.BeginTransaction();
					for (int i = 0; i < 80; i++)
					{
						using var cmd = new SqliteCommand(@"
							INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@bm, @n, @i, '2026-01-01T00:00:00.0000000Z', '');
							INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (@pos, @i, 90000, '2026-01-01T00:00:00.0000000Z', '');
							INSERT INTO MediaTrackPreferences (FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName, SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath, AudioDelayMs, SubtitleDelayMs, UpdatedUtc, ContentFingerprint)
								VALUES (@tp, 2, 1, 'French', 3, 1, 'English', '', 0, 0, '2026-01-01T00:00:00.0000000Z', '');", conn, txn);
						cmd.Parameters.AddWithValue("@bm", $@"C:\media\BMROW_{i:D4}_{pad}.mp4");
						cmd.Parameters.AddWithValue("@n", $"Mark {i:D4}");
						cmd.Parameters.AddWithValue("@pos", $@"C:\media\POSROW_{i:D4}_{pad}.mp4");
						cmd.Parameters.AddWithValue("@tp", $@"C:\media\TPROW_{i:D4}_{pad}.mp4");
						cmd.Parameters.AddWithValue("@i", (i + 1) * 1000L);
						cmd.ExecuteNonQuery();
					}
					txn.Commit();
				}

				var (pageSize, _, allRoots) = InspectSchemaPages(dbPath);
				var bytes = File.ReadAllBytes(dbPath);
				var expected = new Dictionary<string, List<string>>();
				foreach (var (table, prefix) in new[] { ("Bookmarks", "BMROW"), ("PlaybackPositions", "POSROW"), ("MediaTrackPreferences", "TPROW") })
				{
					var pageOfRow = new int[80];
					for (int i = 0; i < 80; i++)
					{
						var marker = Encoding.ASCII.GetBytes($"{prefix}_{i:D4}_");
						pageOfRow[i] = Enumerable.Range(2, (bytes.Length / pageSize) - 1).Single(page =>
							!allRoots.Contains(page) && bytes[(page - 1) * pageSize] == 0x0D &&
							bytes.AsSpan((page - 1) * pageSize, pageSize).IndexOf(marker) >= 0);
					}

					var leaves = pageOfRow.Distinct().ToList();
					Assert.True(leaves.Count >= 5, $"Expected at least 5 {table} leaf pages, found {leaves.Count}.");
					OverwritePageWithFF(dbPath, leaves[1], pageSize);
					OverwritePageWithFF(dbPath, leaves[3], pageSize);
					expected[table] = Enumerable.Range(0, 80)
						.Where(i => pageOfRow[i] != leaves[1] && pageOfRow[i] != leaves[3])
						.Select(i => $@"C:\media\{prefix}_{i:D4}_{pad}.mp4")
						.ToList();
				}

				var recoveredPath = Path.Combine(dir, "recovered.db");
				using (var target = new PlaylistDatabase(recoveredPath))
				{
					var result = target.RecoverAllFromQuarantinedCopy(dbPath, null);
					Assert.Equal((expected["Bookmarks"].Count, expected["PlaybackPositions"].Count, expected["MediaTrackPreferences"].Count, 0), result);
				}

				using var verify = new SqliteConnection($"Data Source={recoveredPath};Pooling=False");
				verify.Open();
				foreach (var (table, paths) in expected)
				{
					var found = new List<string>();
					using var cmd = new SqliteCommand($"SELECT FilePath FROM {table} ORDER BY FilePath;", verify);
					using var rows = cmd.ExecuteReader();
					while (rows.Read()) found.Add(rows.GetString(0));
					Assert.Equal(paths, found);
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
