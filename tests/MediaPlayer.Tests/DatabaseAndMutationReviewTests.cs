using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class DatabaseAndMutationReviewTests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try
			{
				if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
			}
			catch
			{
				// Best-effort cleanup for Windows handle latency.
			}
		}

		private static SqliteConnection GetInternalConnection(PlaylistDatabase db)
		{
			var field = typeof(PlaylistDatabase).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic);
			Assert.NotNull(field);
			var conn = field!.GetValue(db) as SqliteConnection;
			Assert.NotNull(conn);
			return conn!;
		}

		private static SemaphoreSlim GetInternalSemaphore(PlaylistDatabase db)
		{
			var field = typeof(PlaylistDatabase).GetField("_semaphore", BindingFlags.Instance | BindingFlags.NonPublic);
			Assert.NotNull(field);
			var sem = field!.GetValue(db) as SemaphoreSlim;
			Assert.NotNull(sem);
			return sem!;
		}

		private static int QueryPragmaInt(SqliteConnection conn, string pragmaName)
		{
			using var cmd = new SqliteCommand($"PRAGMA {pragmaName};", conn);
			var val = cmd.ExecuteScalar();
			Assert.NotNull(val);
			return Convert.ToInt32(val, CultureInfo.InvariantCulture);
		}

		private static float[] UnitVector(int dim, int indexA, float weightA = 1f, int indexB = -1, float weightB = 0f)
		{
			var v = new float[dim];
			v[indexA] = weightA;
			if (indexB >= 0 && indexB != indexA) v[indexB] = weightB;
			float norm = MathF.Sqrt(v.Sum(x => x * x));
			if (norm > 0f)
			{
				for (int i = 0; i < v.Length; i++) v[i] /= norm;
			}
			return v;
		}

		private static void CorruptPagesAfterHeader(string dbPath)
		{
			using (var chk = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
			{
				chk.Open();
				using var c = new SqliteCommand("PRAGMA wal_checkpoint(TRUNCATE);", chk);
				c.ExecuteNonQuery();
			}
			using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			Assert.True(fs.Length >= 8192, $"Expected multi-page DB, got {fs.Length} bytes.");
			var bytes = new byte[fs.Length];
			fs.ReadExactly(bytes);
			// Preserve sqlite_master pages (page 1 plus any interior B-tree child leaf pages when
			// the multi-line DDL spans 2 pages) so the DB opens and hits post-open SQLITE_CORRUPT.
			var schemaPages = new HashSet<int> { 1 };
			const int pageSize = 4096;
			if (bytes[100] == 0x05)
			{
				int nCells = (bytes[103] << 8) | bytes[104];
				int rightChild = (bytes[108] << 24) | (bytes[109] << 16) | (bytes[110] << 8) | bytes[111];
				schemaPages.Add(rightChild);
				for (int i = 0; i < nCells; i++)
				{
					int off = (bytes[112 + 2 * i] << 8) | bytes[113 + 2 * i];
					int leftChild = (bytes[off] << 24) | (bytes[off + 1] << 16) | (bytes[off + 2] << 8) | bytes[off + 3];
					schemaPages.Add(leftChild);
				}
			}
			var garbage = new byte[pageSize];
			Array.Fill(garbage, (byte)0xFF);
			int totalPages = (int)(fs.Length / pageSize);
			for (int p = 2; p <= totalPages; p++)
			{
				if (schemaPages.Contains(p)) continue;
				fs.Seek((long)(p - 1) * pageSize, SeekOrigin.Begin);
				fs.Write(garbage, 0, garbage.Length);
			}
			fs.Flush();
		}

		private static byte[] ReadBytesShared(string path)
		{
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var ms = new MemoryStream();
			fs.CopyTo(ms);
			return ms.ToArray();
		}

		private static bool ContainsBytes(byte[] haystack, byte[] needle) =>
			haystack.AsSpan().IndexOf(needle) >= 0;

		private sealed class TrackingSynchronizationContext : SynchronizationContext
		{
			private int _postCount;
			public int PostCount => Volatile.Read(ref _postCount);

			public override void Post(SendOrPostCallback d, object? state)
			{
				Interlocked.Increment(ref _postCount);
				ThreadPool.QueueUserWorkItem(_ => d(state));
			}

			public override void Send(SendOrPostCallback d, object? state) => d(state);
		}

		[Fact]
		public async Task PlaylistDatabase_BusyTimeoutIsConfiguredAndWaitsForConcurrentWriterLock()
		{
			var dir = CreateTempDir("busy");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				var conn = GetInternalConnection(db);

				// Configured busy_timeout must equal DatabaseCommandTimeoutSeconds * 1000 ms (30,000 ms).
				Assert.Equal(Constants.DatabaseCommandTimeoutSeconds * 1000, QueryPragmaInt(conn, "busy_timeout"));

				// Hold a REAL SQLite write lock on a second connection briefly; PlaylistDatabase must wait and succeed
				// rather than failing immediately with SQLITE_BUSY (as busy_timeout=0 would).
				using var blocker = new SqliteConnection($"Data Source={dbPath};Pooling=False");
				blocker.Open();
				using var begin = new SqliteCommand("BEGIN IMMEDIATE;", blocker);
				begin.ExecuteNonQuery();

				var releaseTask = Task.Run(async () =>
				{
					await Task.Delay(200);
					using var commit = new SqliteCommand("COMMIT;", blocker);
					commit.ExecuteNonQuery();
				});

				var saved = await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = @"C:\Videos\after_lock.mp4",
					Filename = "after_lock.mp4",
					Directory = @"C:\Videos",
					DurationMs = 12_000
				});
				await releaseTask;

				Assert.True(saved);
				var loaded = await db.GetFileAsync(@"C:\Videos\after_lock.mp4");
				Assert.NotNull(loaded);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task CheckpointWalTruncateOrThrow_PreservesBusyTimeout_RetriesAndThrowsDetailedMessageWhenBusy()
		{
			var dir = CreateTempDir("walchk");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
				conn.Open();
				using (var setup = new SqliteCommand("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=4321; CREATE TABLE T(Id INTEGER PRIMARY KEY, V TEXT);", conn))
				{
					setup.ExecuteNonQuery();
				}

				// Clean checkpoint with pending WAL frames must truncate WAL and restore custom busy_timeout (4321 ms).
				using (var ins = new SqliteCommand("INSERT INTO T VALUES (1, $v);", conn))
				{
					ins.Parameters.AddWithValue("$v", new string('A', 2000));
					ins.ExecuteNonQuery();
				}
				PlaylistDatabase.CheckpointWalTruncateOrThrow(conn, maxAttempts: 0); // maxAttempts=0 still executes once via Math.Max(1, maxAttempts)
				Assert.Equal(4321, QueryPragmaInt(conn, "busy_timeout"));
				var walPath = dbPath + "-wal";
				Assert.True(!File.Exists(walPath) || new FileInfo(walPath).Length == 0);

				// Hold a read transaction on a second connection so TRUNCATE returns busy=1.
				using var readerConn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
				readerConn.Open();
				using (var beginRead = new SqliteCommand("BEGIN;", readerConn))
				{
					beginRead.ExecuteNonQuery();
				}
				using (var readCmd = new SqliteCommand("SELECT COUNT(*) FROM T;", readerConn))
				{
					_ = readCmd.ExecuteScalar();
				}

				using (var ins2 = new SqliteCommand("INSERT INTO T VALUES (2, $v);", conn))
				{
					ins2.Parameters.AddWithValue("$v", new string('B', 2000));
					ins2.ExecuteNonQuery();
				}

				var ex = Assert.Throws<IOException>(() => PlaylistDatabase.CheckpointWalTruncateOrThrow(conn, maxAttempts: 2));
				Assert.Contains("busy=1", ex.Message, StringComparison.Ordinal);
				Assert.Contains("log=", ex.Message, StringComparison.Ordinal);
				Assert.Contains("checkpointed=", ex.Message, StringComparison.Ordinal);
				// Even on failure, busy_timeout must be restored to 4321 ms (not left at 150 ms).
				Assert.Equal(4321, QueryPragmaInt(conn, "busy_timeout"));

				// Also test transient busy that clears during retry.
				var releaseReader = Task.Run(async () =>
				{
					await Task.Delay(80);
					using var endRead = new SqliteCommand("COMMIT;", readerConn);
					endRead.ExecuteNonQuery();
				});
				PlaylistDatabase.CheckpointWalTruncateOrThrow(conn, maxAttempts: 6);
				await releaseReader;
				Assert.Equal(4321, QueryPragmaInt(conn, "busy_timeout"));

				// Default fallback restore when PRAGMA busy_timeout starts at DatabaseCommandTimeoutSeconds * 1000.
				int expectedDefault = Constants.DatabaseCommandTimeoutSeconds * 1000;
				using (var setDef = new SqliteCommand($"PRAGMA busy_timeout={expectedDefault};", conn))
				{
					setDef.ExecuteNonQuery();
				}
				PlaylistDatabase.CheckpointWalTruncateOrThrow(conn, maxAttempts: 1);
				Assert.Equal(expectedDefault, QueryPragmaInt(conn, "busy_timeout"));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task SecureDeleteAndVacuum_ClearFaceData_DeleteFile_AndV4Migration_EraseBytesAndCompact()
		{
			var dir = CreateTempDir("secwipe");
			try
			{
				// 1. ClearAllFaceDataAsync enables secure_delete, wipes sensitive markers, VACUUMs to freelist_count=0 & shrinks file, and truncates WAL.
				var dbPath = Path.Combine(dir, "clear.db");
				const string uniqueName = "UNIQUE_SUBJECT_MARKER_9F8E7D6C5B4A";
				long sizeBefore;
				using (var db = new PlaylistDatabase(dbPath))
				{
					var conn = GetInternalConnection(db);
					Assert.Equal(0, QueryPragmaInt(conn, "secure_delete"));

					// Populate enough face subjects so deleting them frees many pages and VACUUM noticeably shrinks the file.
					var many = new List<ClassifiedFaceSubject>();
					for (int i = 0; i < 40; i++)
					{
						many.Add(new ClassifiedFaceSubject
						{
							SubjectId = i + 1,
							DisplayName = i == 0 ? uniqueName : $"Person_{i}_{new string('Z', 120)}",
							AppearanceCount = 5,
							ScreenTimeMs = 5000,
							CentroidEmbedding = UnitVector(128, i % 128)
						});
					}
					await db.ResolveAndSaveVideoSubjectsAsync(@"C:\Videos\crowd.mp4", many, linkAcrossVideos: false);
					PlaylistDatabase.CheckpointWalTruncateOrThrow(conn);
					sizeBefore = new FileInfo(dbPath).Length;

					var markerBytes = Encoding.UTF8.GetBytes(uniqueName);
					Assert.True(ContainsBytes(ReadBytesShared(dbPath), markerBytes), "Expected marker in raw DB bytes before clear.");

					await db.ClearAllFaceDataAsync();

					Assert.Equal(1, QueryPragmaInt(conn, "secure_delete"));
					Assert.Equal(0, QueryPragmaInt(conn, "freelist_count"));
					Assert.True(new FileInfo(dbPath).Length < sizeBefore, $"Expected VACUUM to shrink DB below {sizeBefore} bytes, got {new FileInfo(dbPath).Length}.");
					var wal = dbPath + "-wal";
					Assert.True(!File.Exists(wal) || new FileInfo(wal).Length == 0);
					Assert.False(ContainsBytes(ReadBytesShared(dbPath), markerBytes), "Marker must be absent from raw DB bytes after ClearAllFaceDataAsync.");
				}

				// 2. DeleteFileAsync enables PRAGMA secure_delete = ON and overwrites deleted bytes without VACUUM.
				var delDbPath = Path.Combine(dir, "delete.db");
				const string delMarker = "DELETE_FILE_SENSITIVE_MARKER_1234567890";
				using (var db = new PlaylistDatabase(delDbPath))
				{
					var conn = GetInternalConnection(db);
					await db.UpsertFileAsync(new VideoFileInfo
					{
						FilePath = @"C:\Videos\secret.mp4",
						Filename = "secret.mp4",
						Directory = @"C:\Videos",
						Metadata = new Dictionary<string, string> { ["note"] = delMarker + new string('Q', 4000) }
					});
					PlaylistDatabase.CheckpointWalTruncateOrThrow(conn);
					var markerBytes = Encoding.UTF8.GetBytes(delMarker);
					Assert.True(ContainsBytes(ReadBytesShared(delDbPath), markerBytes));

					var removed = await db.DeleteFileAsync(@"C:\Videos\secret.mp4");
					Assert.True(removed);
					Assert.Equal(1, QueryPragmaInt(conn, "secure_delete"));
					PlaylistDatabase.CheckpointWalTruncateOrThrow(conn);
					Assert.False(ContainsBytes(ReadBytesShared(delDbPath), markerBytes), "Deleted row bytes must be zeroed by PRAGMA secure_delete = ON.");

					// DeleteFileAsync returns true when only VideoFaceSubjects row existed (no MediaFiles row).
					await db.ResolveAndSaveVideoSubjectsAsync(@"C:\Videos\vfs_only.mp4", new[]
					{
						new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 2, CentroidEmbedding = UnitVector(128, 0) }
					}, linkAcrossVideos: false);
					Assert.True(await db.DeleteFileAsync(@"C:\Videos\vfs_only.mp4"));
					Assert.False(await db.DeleteFileAsync(@"C:\Videos\nonexistent.mp4"));
					Assert.False(await db.DeleteFileAsync("   "));
				}

				// 3. v3 -> v5 migration re-encrypts legacy plaintext embeddings in both FaceSubjects & VideoFaceSubjects, sets secure_delete=ON, and VACUUMs.
				var migDbPath = Path.Combine(dir, "legacy_v3.db");
				var rawEmb = new byte[128 * sizeof(float)];
				var tagBytes = Encoding.ASCII.GetBytes("RAW_PLAINTEXT_EMB_SENTINEL_77");
				Array.Copy(tagBytes, 0, rawEmb, 8, tagBytes.Length);
				// Also seed large extra rows then delete before opening so VACUUM clears non-zero freelist pages during migration.
				using (var seed = new SqliteConnection($"Data Source={migDbPath};Pooling=False"))
				{
					seed.Open();
					using var cmd = seed.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, InPlaylist INTEGER NOT NULL DEFAULT 1);
						CREATE TABLE FaceSubjects (SubjectKey TEXT PRIMARY KEY, DisplayName TEXT NOT NULL DEFAULT '', MergedIntoKey TEXT, EmbeddingBlob BLOB, EmbeddingDim INTEGER NOT NULL DEFAULT 0, SampleCount INTEGER NOT NULL DEFAULT 0, IsUserEdited INTEGER NOT NULL DEFAULT 0, CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
						CREATE TABLE VideoFaceSubjects (FilePath TEXT NOT NULL, LocalSubjectId INTEGER NOT NULL, SubjectKey TEXT NOT NULL, DisplayName TEXT NOT NULL DEFAULT '', EmbeddingBlob BLOB, AppearanceCount INTEGER NOT NULL DEFAULT 0, ScreenTimeMs INTEGER NOT NULL DEFAULT 0, FirstSeenMs INTEGER NOT NULL DEFAULT 0, LastSeenMs INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (FilePath, LocalSubjectId));
						CREATE TABLE Pad (X TEXT);
						PRAGMA user_version = 3;";
					cmd.ExecuteNonQuery();

					using var insPad = new SqliteCommand("INSERT INTO Pad VALUES ($x);", seed);
					insPad.Parameters.AddWithValue("$x", new string('P', 50_000));
					for (int i = 0; i < 4; i++) insPad.ExecuteNonQuery();
					using var dropPad = new SqliteCommand("DELETE FROM Pad;", seed);
					dropPad.ExecuteNonQuery();

					using var insFs = new SqliteCommand("INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, CreatedUtc, UpdatedUtc) VALUES ('k1', 'Legacy', $b, 128, 3, 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');", seed);
					insFs.Parameters.AddWithValue("$b", rawEmb);
					insFs.ExecuteNonQuery();

					using var insVfs = new SqliteCommand("INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey, DisplayName, EmbeddingBlob, AppearanceCount, ScreenTimeMs, FirstSeenMs, LastSeenMs) VALUES ('C:\\v.mp4', 1, 'k1', 'Legacy', $b, 3, 1000, 0, 1000);", seed);
					insVfs.Parameters.AddWithValue("$b", rawEmb);
					insVfs.ExecuteNonQuery();
				}

				Assert.True(ContainsBytes(File.ReadAllBytes(migDbPath), tagBytes));

				var logPath = Path.Combine(dir, "mig.log");
				Logger.Initialize(logPath);
				try
				{
					using var db = new PlaylistDatabase(migDbPath);
					var conn = GetInternalConnection(db);
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, db.GetSchemaVersion());
					Assert.Equal(1, QueryPragmaInt(conn, "secure_delete"));
					Assert.Equal(0, QueryPragmaInt(conn, "freelist_count"));
					Assert.False(ContainsBytes(ReadBytesShared(migDbPath), tagBytes), "Plaintext embedding sentinel must not survive v4 DPAPI migration.");

					using var chkFs = new SqliteCommand("SELECT EmbeddingBlob FROM FaceSubjects WHERE SubjectKey='k1';", conn);
					var fsBlob = (byte[])chkFs.ExecuteScalar()!;
					Assert.True(FaceSubjectRegistry.IsProtectedEmbeddingBlob(fsBlob));

					using var chkVfs = new SqliteCommand("SELECT EmbeddingBlob FROM VideoFaceSubjects WHERE SubjectKey='k1';", conn);
					var vfsBlob = (byte[])chkVfs.ExecuteScalar()!;
					Assert.True(FaceSubjectRegistry.IsProtectedEmbeddingBlob(vfsBlob));
				}
				finally
				{
					Logger.Shutdown();
				}
				var logText = File.ReadAllText(logPath);
				Assert.Contains("Migrated 1 FaceSubjects and 1 VideoFaceSubjects", logText, StringComparison.Ordinal);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task SchemaMigration_AddsExactColumnTypesAndDefaults_AndPreservesInPlaylistOnV3()
		{
			var dir = CreateTempDir("schema");
			try
			{
				// 1. Minimal v1 schema missing migrated columns across all three tables.
				var v1Path = Path.Combine(dir, "v1.db");
				using (var seed = new SqliteConnection($"Data Source={v1Path};Pooling=False"))
				{
					seed.Open();
					using var cmd = seed.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER);
						CREATE TABLE FaceSubjects (SubjectKey TEXT PRIMARY KEY, DisplayName TEXT NOT NULL DEFAULT '', MergedIntoKey TEXT, EmbeddingBlob BLOB, EmbeddingDim INTEGER NOT NULL DEFAULT 0, SampleCount INTEGER NOT NULL DEFAULT 0, IsUserEdited INTEGER NOT NULL DEFAULT 0, CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
						CREATE TABLE VideoFaceSubjects (FilePath TEXT NOT NULL, LocalSubjectId INTEGER NOT NULL, SubjectKey TEXT NOT NULL, DisplayName TEXT NOT NULL DEFAULT '', EmbeddingBlob BLOB, AppearanceCount INTEGER NOT NULL DEFAULT 0, ScreenTimeMs INTEGER NOT NULL DEFAULT 0, FirstSeenMs INTEGER NOT NULL DEFAULT 0, LastSeenMs INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (FilePath, LocalSubjectId));
						INSERT INTO MediaFiles VALUES ('C:\old.mp4', 'old.mp4', 'C:\', 1000);
						PRAGMA user_version = 1;";
					cmd.ExecuteNonQuery();
				}

				using (var db = new PlaylistDatabase(v1Path))
				{
					var conn = GetInternalConnection(db);
					static Dictionary<string, (string Type, int NotNull, string? Dflt)> ReadCols(SqliteConnection c, string table)
					{
						var map = new Dictionary<string, (string, int, string?)>(StringComparer.OrdinalIgnoreCase);
						using var cmd = new SqliteCommand($"PRAGMA table_info({table});", c);
						using var r = cmd.ExecuteReader();
						while (r.Read())
						{
							map[r.GetString(1)] = (r.GetString(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4));
						}
						return map;
					}

					var mf = ReadCols(conn, "MediaFiles");
					Assert.Equal("TEXT", mf["LastPlayed"].Type);
					Assert.Equal("TEXT", mf["FaceScanHash"].Type);
					Assert.Equal("TEXT", mf["FaceSubjectsSummary"].Type);
					Assert.Equal("TEXT", mf["Metadata"].Type);
					Assert.Equal(("INTEGER", 1, "1"), mf["InPlaylist"]);

					// Legacy v1 row must be marked InPlaylist = 0 (D-4).
					Assert.Empty(await db.GetAllFilesAsync());

					var fs = ReadCols(conn, "FaceSubjects");
					Assert.Equal(("TEXT", 1, "''"), fs["AttributesSummary"]);

					var vfs = ReadCols(conn, "VideoFaceSubjects");
					Assert.Equal("INTEGER", vfs["EstimatedAge"].Type);
					Assert.Equal("INTEGER", vfs["AgeMin"].Type);
					Assert.Equal("INTEGER", vfs["AgeMax"].Type);
					Assert.Equal(("TEXT", 1, "''"), vfs["AgeBucket"]);
					Assert.Equal(("REAL", 1, "0"), vfs["AgeConfidence"]);
					Assert.Equal(("INTEGER", 1, "0"), vfs["AgeUncertain"]);
					Assert.Equal(("TEXT", 1, "''"), vfs["Gender"]);
					Assert.Equal(("REAL", 1, "0"), vfs["GenderConfidence"]);
					Assert.Equal(("INTEGER", 1, "0"), vfs["GenderUncertain"]);
					Assert.Equal(("TEXT", 1, "''"), vfs["Race"]);
					Assert.Equal(("REAL", 1, "0"), vfs["RaceConfidence"]);
					Assert.Equal(("INTEGER", 1, "0"), vfs["RaceUncertain"]);
				}

				// 2. Database with priorSchemaVersion == 3 missing InPlaylist must NOT mark rows inactive (only priorSchemaVersion < 3 does).
				var v3Path = Path.Combine(dir, "v3_no_inpl.db");
				using (var seed = new SqliteConnection($"Data Source={v3Path};Pooling=False"))
				{
					seed.Open();
					using var cmd = seed.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER);
						INSERT INTO MediaFiles VALUES ('C:\v3.mp4', 'v3.mp4', 'C:\', 1000);
						PRAGMA user_version = 3;";
					cmd.ExecuteNonQuery();
				}
				using (var db = new PlaylistDatabase(v3Path))
				{
					var files = await db.GetAllFilesAsync();
					Assert.Single(files);
					Assert.Equal(@"C:\v3.mp4", files[0].FilePath);
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void DeleteCorruptDatabaseCopies_AndQuarantineSidecars_HandleMissingAndLockedFiles()
		{
			var dir = CreateTempDir("corrupt");
			try
			{
				// Missing directory / empty filename should be a clean no-op.
				PlaylistDatabase.DeleteCorruptDatabaseCopies(Path.Combine(dir, "does_not_exist", "playlist.db"));
				PlaylistDatabase.DeleteCorruptDatabaseCopies("playlist_only.db");

				// Locked .corrupt. file must cause DeleteCorruptDatabaseCopies to throw IOException.
				var dbPath = Path.Combine(dir, "playlist.db");
				var corruptCopy = dbPath + ".corrupt.20260101000000";
				File.WriteAllText(corruptCopy, "locked");
				using (var lockStream = new FileStream(corruptCopy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
				{
					var ex = Assert.Throws<IOException>(() => PlaylistDatabase.DeleteCorruptDatabaseCopies(dbPath));
					Assert.Contains("Failed to delete 1 quarantined", ex.Message, StringComparison.Ordinal);
				}
				PlaylistDatabase.DeleteCorruptDatabaseCopies(dbPath);
				Assert.False(File.Exists(corruptCopy));

				// Corrupt DB quarantine on open (and QuarantineCorruptDatabaseFiles directly across all 3 sidecars).
				var badPath = Path.Combine(dir, "bad.db");
				File.WriteAllText(badPath, "not a sqlite database");
				var logPath = Path.Combine(dir, "corrupt.log");
				Logger.Initialize(logPath);
				try
				{
					using var db = new PlaylistDatabase(badPath);
					Assert.NotNull(db.StartupQuarantineNotice);
					Assert.NotEmpty(Directory.GetFiles(dir, "bad.db.corrupt.*"));

					var sideBase = Path.Combine(dir, "side.db");
					File.WriteAllText(sideBase, "db");
					File.WriteAllText(sideBase + "-wal", "wal");
					File.WriteAllText(sideBase + "-shm", "shm");
					File.WriteAllText(sideBase + "-journal", "journal");
					var qMethod = typeof(PlaylistDatabase).GetMethod("QuarantineCorruptDatabaseFiles", BindingFlags.Static | BindingFlags.NonPublic);
					Assert.NotNull(qMethod);
					qMethod!.Invoke(null, new object[] { sideBase });
					Assert.NotEmpty(Directory.GetFiles(dir, "side.db.corrupt.*"));
					Assert.NotEmpty(Directory.GetFiles(dir, "side.db-wal.corrupt.*"));
					Assert.NotEmpty(Directory.GetFiles(dir, "side.db-shm.corrupt.*"));
					Assert.NotEmpty(Directory.GetFiles(dir, "side.db-journal.corrupt.*"));

					// Locked sidecar triggers debug cleanup warning without throwing.
					var lockedBase = Path.Combine(dir, "locked.db");
					File.WriteAllText(lockedBase + "-wal", "wal");
					using (var walLock = new FileStream(lockedBase + "-wal", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
					{
						qMethod.Invoke(null, new object[] { lockedBase });
					}
				}
				finally
				{
					Logger.Shutdown();
				}
				var corruptLog = File.ReadAllText(logPath);
				Assert.Contains("Playlist database is corrupt", corruptLog, StringComparison.Ordinal);
				Assert.Contains("Corrupt database cleanup for locked.db-wal", corruptLog, StringComparison.Ordinal);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PlaybackPositions_EdgeCases_Sync_Disposed_AndCorruptionRecovery()
		{
			var dir = CreateTempDir("pos");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using (var db = new PlaylistDatabase(dbPath))
				{
					// Whitespace guards.
					Assert.Equal(0, await db.GetPlaybackPositionAsync("   "));
					await db.SavePlaybackPositionAsync("  ", 10_000, 100_000);
					db.SavePlaybackPositionSync("  ", 10_000, 100_000);

					// Normal save stores exact DurationMs and ISO-8601 UpdatedUtc.
					await db.SavePlaybackPositionAsync(@"C:\a.mp4", 12_000, 100_000);
					var conn = GetInternalConnection(db);
					using (var q = new SqliteCommand("SELECT DurationMs, UpdatedUtc FROM PlaybackPositions WHERE FilePath='C:\\a.mp4';", conn))
					using (var r = q.ExecuteReader())
					{
						Assert.True(r.Read());
						Assert.Equal(100_000L, r.GetInt64(0));
						Assert.True(DateTime.TryParseExact(r.GetString(1), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
					}

					// DurationMs == 0 stored directly: boundary at MinResumeMs (5000).
					using (var ins = new SqliteCommand(@"
						INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc) VALUES
						('C:\below.mp4', 4999, 0, '2026-01-01T00:00:00Z'),
						('C:\exact.mp4', 5000, 0, '2026-01-01T00:00:00Z'),
						('C:\above.mp4', 10000, 0, '2026-01-01T00:00:00Z');", conn))
					{
						ins.ExecuteNonQuery();
					}
					Assert.Equal(0L, await db.GetPlaybackPositionAsync(@"C:\below.mp4"));
					Assert.Equal(5000L, await db.GetPlaybackPositionAsync(@"C:\exact.mp4"));
					Assert.Equal(10000L, await db.GetPlaybackPositionAsync(@"C:\above.mp4"));

					// Sync save & clear.
					db.SavePlaybackPositionSync(@"C:\sync.mp4", 15_000, 60_000);
					Assert.Equal(15_000L, await db.GetPlaybackPositionAsync(@"C:\sync.mp4"));
					Assert.True(await db.ClearAllPlaybackPositionsAsync() >= 5);
					Assert.Equal(0L, await db.GetPlaybackPositionAsync(@"C:\sync.mp4"));

					// Post-open corruption recovery on GetPlaybackPositionAsync / GetFileAsync.
					for (int i = 0; i < 60; i++)
					{
						await db.SavePlaybackPositionAsync($@"C:\p_{i:D3}.mp4", 20_000, 120_000);
					}
				}

				CorruptPagesAfterHeader(dbPath);
				using (var db = new PlaylistDatabase(dbPath))
				{
					Assert.Equal(0L, await db.GetPlaybackPositionAsync(@"C:\p_030.mp4"));
					Assert.Null(await db.GetFileAsync(@"C:\missing.mp4"));
				}

				// Post-dispose safety across all public methods.
				var disposed = new PlaylistDatabase(Path.Combine(dir, "disp.db"));
				disposed.Dispose();
				disposed.Dispose(); // idempotent
				Assert.Equal(0, disposed.GetSchemaVersion());
				Assert.Equal(0L, await disposed.GetPlaybackPositionAsync(@"C:\a.mp4"));
				await disposed.SavePlaybackPositionAsync(@"C:\a.mp4", 10_000, 60_000);
				disposed.SavePlaybackPositionSync(@"C:\a.mp4", 10_000, 60_000);
				Assert.Equal(0, await disposed.ClearAllPlaybackPositionsAsync());
				Assert.Equal((0, 0), await disposed.UpsertFilesAsync(Array.Empty<VideoFileInfo>()));
				Assert.Empty(await disposed.GetAllFilesAsync());
				Assert.Null(await disposed.GetFileAsync(@"C:\a.mp4"));
				Assert.Empty(await disposed.SearchFilesAsync("a"));
				Assert.Empty(await disposed.GetAllFaceSubjectsAsync());
				Assert.Empty(await disposed.GetVideoFaceSubjectsAsync(@"C:\a.mp4"));
				Assert.Empty(await disposed.GetVideoFaceSubjectsAsync("  "));
				Assert.Empty(await disposed.RenameFaceSubjectAsync("k", "Name"));
				Assert.Empty(await disposed.RenameFaceSubjectAsync(" ", "Name"));
				Assert.Empty(await disposed.MergeFaceSubjectsAsync("k", new[] { "s" }));
				Assert.Empty(await disposed.MergeFaceSubjectsAsync(" ", new[] { "s" }));
				Assert.Empty(await disposed.MergeFaceSubjectsAsync("k", Array.Empty<string>()));
				await Assert.ThrowsAsync<ObjectDisposedException>(() => disposed.ClearAllFaceDataAsync());
				Assert.Empty(await disposed.ResolveAndSaveVideoSubjectsAsync("  ", Array.Empty<ClassifiedFaceSubject>(), false));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task Upsert_StructuredAttributes_NullColumns_InvalidJson_AndClearFaceData()
		{
			var dir = CreateTempDir("attrs");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				var conn = GetInternalConnection(db);

				// Upsert empty list, ISO-8601 LastPlayed, per-item failure (null Metadata throws) + all-fail rollback.
				Assert.Equal((0, 0), await db.UpsertFilesAsync(Array.Empty<VideoFileInfo>()));
				var good = new VideoFileInfo
				{
					FilePath = @"C:\v\good.mp4",
					Filename = "good.mp4",
					Directory = @"C:\v",
					DurationMs = 5000,
					Metadata = new Dictionary<string, string> { ["title"] = "Keep", ["face_count"] = "1" }
				};
				var bad = new VideoFileInfo
				{
					FilePath = @"C:\v\bad.mp4",
					Filename = "bad.mp4",
					Directory = @"C:\v",
					Metadata = null!
				};
				var logPath = Path.Combine(dir, "upsert.log");
				Logger.Initialize(logPath);
				try
				{
					var (ok, fail) = await db.UpsertFilesAsync(new[] { good, bad });
					Assert.Equal(1, ok);
					Assert.Equal(1, fail);
					Assert.False(await db.UpsertFileAsync(bad));
				}
				finally
				{
					Logger.Shutdown();
				}
				Assert.Contains("UpsertFile failed", File.ReadAllText(logPath), StringComparison.Ordinal);

				using (var q = new SqliteCommand("SELECT LastPlayed FROM MediaFiles WHERE FilePath='C:\\v\\good.mp4';", conn))
				{
					var lp = (string)q.ExecuteScalar()!;
					Assert.True(DateTime.TryParseExact(lp, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
				}

				// Full structured attribute round-trip (age/gender/race + uncertain flags + empty strings -> null).
				var resolved = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\good.mp4", new[]
				{
					new ClassifiedFaceSubject
					{
						SubjectId = 1,
						DisplayName = "Jordan",
						AppearanceCount = 4,
						ScreenTimeMs = 4000,
						FirstSeenMs = 100,
						LastSeenMs = 4100,
						CentroidEmbedding = UnitVector(128, 3),
						EstimatedAge = 32,
						AgeMin = 28,
						AgeMax = 36,
						AgeBucket = "30-39",
						AgeConfidence = 0.85f,
						AgeUncertain = true,
						Gender = "Female",
						GenderConfidence = 0.94f,
						GenderUncertain = true,
						Race = "East Asian",
						RaceConfidence = 0.78f,
						RaceUncertain = true
					},
					new ClassifiedFaceSubject
					{
						SubjectId = 2,
						AppearanceCount = 1,
						CentroidEmbedding = UnitVector(128, 4),
						AgeBucket = "",
						Gender = "",
						Race = ""
					}
				}, linkAcrossVideos: false);

				var vfsRows = await db.GetVideoFaceSubjectsAsync(@"C:\v\good.mp4");
				Assert.Equal(2, vfsRows.Count);
				var s1 = Assert.Single(vfsRows, r => r.LocalSubjectId == 1);
				Assert.Equal(32, s1.EstimatedAge);
				Assert.Equal(28, s1.AgeMin);
				Assert.Equal(36, s1.AgeMax);
				Assert.Equal("30-39", s1.AgeBucket);
				Assert.Equal(0.85f, s1.AgeConfidence, 3);
				Assert.True(s1.AgeUncertain);
				Assert.Equal("Female", s1.Gender);
				Assert.Equal(0.94f, s1.GenderConfidence, 3);
				Assert.True(s1.GenderUncertain);
				Assert.Equal("East Asian", s1.Race);
				Assert.Equal(0.78f, s1.RaceConfidence, 3);
				Assert.True(s1.RaceUncertain);

				var s2 = Assert.Single(vfsRows, r => r.LocalSubjectId == 2);
				Assert.Null(s2.AgeBucket);
				Assert.Null(s2.Gender);
				Assert.Null(s2.Race);
				Assert.False(s2.AgeUncertain);
				Assert.False(s2.GenderUncertain);
				Assert.False(s2.RaceUncertain);

				var allSubj = await db.GetAllFaceSubjectsAsync();
				var storedS1 = Assert.Single(allSubj, s => s.SubjectKey == resolved[0].SubjectKey);
				Assert.Equal("Age 32, Female, East Asian", storedS1.AttributesSummary);
				Assert.Equal("good.mp4", storedS1.SampleVideoName);

				// FaceSubjects row with NULL embedding/MergedIntoKey and MediaFiles with invalid JSON & face-only metadata.
				using (var ins = new SqliteCommand(@"
					INSERT INTO FaceSubjects (SubjectKey, DisplayName, MergedIntoKey, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc)
					VALUES ('null_emb', '', NULL, NULL, 0, 1, 0, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
					INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, Metadata, FaceScanHash, InPlaylist)
					VALUES ('C:\v\badjson.mp4', 'badjson.mp4', 'C:\v', 100, '{invalid', 'h1', 1),
					       ('C:\v\faceonly.mp4', 'faceonly.mp4', 'C:\v', 200, '{""face_count"":""2""}', 'h2', 1);", conn))
				{
					ins.ExecuteNonQuery();
				}

				var allWithNull = await db.GetAllFaceSubjectsAsync();
				var nullEmb = Assert.Single(allWithNull, s => s.SubjectKey == "null_emb");
				Assert.Empty(nullEmb.Embedding);
				Assert.Null(nullEmb.MergedIntoKey);
				Assert.Equal(string.Empty, nullEmb.SampleVideoName);

				var badJsonFile = await db.GetFileAsync(@"C:\v\badjson.mp4");
				Assert.NotNull(badJsonFile);
				Assert.Empty(badJsonFile!.Metadata);

				int cleaned = await db.ClearAllFaceDataAsync();
				Assert.Equal(3, cleaned);
				var afterGood = await db.GetFileAsync(@"C:\v\good.mp4");
				Assert.NotNull(afterGood);
				Assert.Equal("Keep", afterGood!.Metadata["title"]);
				Assert.False(afterGood.Metadata.ContainsKey("face_count"));

				using (var qFaceOnly = new SqliteCommand("SELECT Metadata FROM MediaFiles WHERE FilePath='C:\\v\\faceonly.mp4';", conn))
				{
					Assert.Equal(string.Empty, (string)qFaceOnly.ExecuteScalar()!);
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task ResolveAndMergeSubjects_CrossVideoLinking_Blending_Pruning_AndD10RankOrdering()
		{
			var dir = CreateTempDir("subj");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);

				// Seed video 1 with two distinct subjects + rename one.
				var v1 = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\1.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 4, CentroidEmbedding = UnitVector(128, 0) },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 2, CentroidEmbedding = UnitVector(128, 1) }
				}, linkAcrossVideos: false);
				await db.RenameFaceSubjectAsync(v1[0].SubjectKey!, "Alice");

				// Seed a merged subject pointing to Alice so cross-video linking skips MergedIntoKey rows.
				var vTmp = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\tmp.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 0, DisplayName = "AliasName", CentroidEmbedding = UnitVector(128, 0) }
				}, linkAcrossVideos: false);
				var mergedPaths = await db.MergeFaceSubjectsAsync(v1[0].SubjectKey!, new[] { " ", v1[0].SubjectKey!, "unknown_src", vTmp[0].SubjectKey! });
				Assert.Contains(@"C:\v\1.mp4", mergedPaths);
				Assert.Contains(@"C:\v\tmp.mp4", mergedPaths);

				// Unknown target merge returns empty.
				Assert.Empty(await db.MergeFaceSubjectsAsync("no_such_target", new[] { v1[1].SubjectKey! }));

				// Merge named source into unnamed target inherits source DisplayName.
				var vUnnamed = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\u.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 1, CentroidEmbedding = UnitVector(128, 5) },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 2, CentroidEmbedding = UnitVector(128, 6) }
				}, linkAcrossVideos: false);
				await db.RenameFaceSubjectAsync(vUnnamed[1].SubjectKey!, "InheritedBob");
				await db.MergeFaceSubjectsAsync(vUnnamed[0].SubjectKey!, new[] { vUnnamed[1].SubjectKey! });
				var allAfterInherit = await db.GetAllFaceSubjectsAsync();
				Assert.Equal("InheritedBob", Assert.Single(allAfterInherit, s => s.SubjectKey == vUnnamed[0].SubjectKey).DisplayName);

				// Cross-video link: video 2 has two subjects similar to Alice; only one can claim Alice (usedCanonicalKeys),
				// and SampleCount must blend otherVideoSamples + newSamples (not subtract or drop).
				var v2 = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\2.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 3, CentroidEmbedding = UnitVector(128, 0, 0.99f, 2, 0.1f) },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 2, CentroidEmbedding = UnitVector(128, 0, 0.98f, 3, 0.1f) },
					new ClassifiedFaceSubject { SubjectId = 3, AppearanceCount = 1, CentroidEmbedding = Array.Empty<float>() }
				}, linkAcrossVideos: true);
				Assert.Equal(v1[0].SubjectKey, v2[0].SubjectKey);
				Assert.NotEqual(v1[0].SubjectKey, v2[1].SubjectKey);

				var aliceStored = Assert.Single(await db.GetAllFaceSubjectsAsync(), s => s.SubjectKey == v1[0].SubjectKey);
				Assert.Equal(8, aliceStored.SampleCount); // 4 (v1) + 1 (max(1,0) from vTmp merge) + 3 (v2)
				Assert.True(aliceStored.IsUserEdited);

				// Rescan video 3 with an unnamed prior subject replaced by a totally different person -> unnamed prior pruned.
				var v3 = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\3.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 2, CentroidEmbedding = UnitVector(128, 20) }
				}, linkAcrossVideos: false);
				string oldUnnamedKey = v3[0].SubjectKey!;
				await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\3.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 2, CentroidEmbedding = UnitVector(128, 21) }
				}, linkAcrossVideos: false);
				Assert.DoesNotContain(await db.GetAllFaceSubjectsAsync(), s => s.SubjectKey == oldUnnamedKey);

				// D-10 cross-dimension rank match with 2 user-edited subjects given in descending SubjectId order.
				var v4 = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\4.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 1, CentroidEmbedding = UnitVector(64, 0) },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 1, CentroidEmbedding = UnitVector(64, 1) }
				}, linkAcrossVideos: false);
				await db.RenameFaceSubjectAsync(v4[0].SubjectKey!, "FirstRank");
				await db.RenameFaceSubjectAsync(v4[1].SubjectKey!, "SecondRank");

				var v4New = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\4.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 1, CentroidEmbedding = UnitVector(128, 30) },
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 1, CentroidEmbedding = UnitVector(128, 31) }
				}, linkAcrossVideos: false);
				Assert.Equal("SecondRank", Assert.Single(v4New, s => s.SubjectId == 2).DisplayName);
				Assert.Equal("FirstRank", Assert.Single(v4New, s => s.SubjectId == 1).DisplayName);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task ConfigureAwaitFalse_DoesNotPostBackToCallerSynchronizationContext()
		{
			var dir = CreateTempDir("syncctx");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				var sem = GetInternalSemaphore(db);

				// Exercise PlaylistDatabase async calls while the semaphore is briefly held so WaitAsync completes asynchronously.
				async Task<int> RunUnderTrackingContext(Func<Task> action, SemaphoreSlim gate)
				{
					var ctx = new TrackingSynchronizationContext();
					var prev = SynchronizationContext.Current;
					Task pending;
					SynchronizationContext.SetSynchronizationContext(ctx);
					try
					{
						gate.Wait();
						_ = Task.Run(async () =>
						{
							await Task.Delay(25);
							gate.Release();
						});
						// Start the operation while ctx is current so its first await captures ctx if
						// mutated to ConfigureAwait(true), then restore prev before awaiting completion.
						pending = action();
					}
					finally
					{
						SynchronizationContext.SetSynchronizationContext(prev);
					}
					await pending;
					return ctx.PostCount;
				}

				Assert.Equal(0, await RunUnderTrackingContext(() => db.UpsertFilesAsync(new[]
				{
					new VideoFileInfo { FilePath = @"C:\v\s.mp4", Filename = "s.mp4", Directory = @"C:\v" }
				}), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.GetAllFilesAsync(), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.GetFileAsync(@"C:\v\s.mp4"), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.SearchFilesAsync("s"), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.GetPlaybackPositionAsync(@"C:\v\s.mp4"), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.SavePlaybackPositionAsync(@"C:\v\s.mp4", 10_000, 60_000), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.ClearAllPlaybackPositionsAsync(), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.GetAllFaceSubjectsAsync(), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.GetVideoFaceSubjectsAsync(@"C:\v\s.mp4"), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\s.mp4", Array.Empty<ClassifiedFaceSubject>(), false), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.RenameFaceSubjectAsync("missing", "x"), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.MergeFaceSubjectsAsync("missing", new[] { "x" }), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.ClearAllFaceDataAsync(), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.DeleteFileAsync(@"C:\v\s.mp4"), sem));
				Assert.Equal(0, await RunUnderTrackingContext(() => db.ClearAllMediaFilesAsync(), sem));

				// UserSettings.SaveToPathAsync also uses ConfigureAwait(false) on both SaveGate and Task.Run.
				var saveGateField = typeof(UserSettings).GetField("SaveGate", BindingFlags.Static | BindingFlags.NonPublic);
				Assert.NotNull(saveGateField);
				var saveGate = (SemaphoreSlim)saveGateField!.GetValue(null)!;
				var settingsPath = Path.Combine(dir, "settings.json");
				var settings = new UserSettings();
				Assert.Equal(0, await RunUnderTrackingContext(() => settings.SaveToPathAsync(settingsPath), saveGate));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PlaylistFiles_PathValidator_ColumnLayout_Filter_AndUserSettings_NonEquivalentBehaviors()
		{
			var dir = CreateTempDir("nonequiv");
			try
			{
				// 1. file:/// local URIs vs remote host URIs (PlaylistFiles.cs:371 & PathValidator.cs:98).
				Assert.True(PlaylistFiles.TryResolveLocation("file:///C:/Videos/clip.mp4", dir, out var resolved));
				Assert.Equal(@"C:\Videos\clip.mp4", resolved);
				Assert.True(PathValidator.TryGetLocalFilePath("file:///C:/Videos/clip.mp4", out var pvResolved));
				Assert.Equal(@"C:\Videos\clip.mp4", pvResolved);
				Assert.False(PlaylistFiles.TryResolveLocation("file://server/share/clip.mp4", dir, out _));
				Assert.False(PlaylistFiles.TryResolveLocation("file://localhost/C:/Videos/clip.mp4", dir, out _));
				Assert.False(PlaylistFiles.TryResolveLocation("https://example.com/clip.mp4", dir, out _));

				// 2. Drive-relative path "C:clip.mp4" (PathValidator.cs:96 & PlaylistFiles.cs:369: Scheme.Length > 1).
				Assert.True(PlaylistFiles.TryResolveLocation("C:clip.mp4", @"C:\Playlists", out var relResolved));
				Assert.EndsWith("clip.mp4", relResolved, StringComparison.OrdinalIgnoreCase);
				Assert.True(Path.IsPathFullyQualified(relResolved));
				Assert.True(PathValidator.TryGetLocalFilePath(@"C:\Videos\clip.mp4", out _));
				Assert.True(PlaylistFiles.TryResolveLocation("sub.mp4", @"C:\Playlists", out var rel2));
				Assert.Equal(@"C:\Playlists\sub.mp4", rel2);
				Assert.False(PlaylistFiles.TryResolveLocation("sub.mp4", @"\\server\share", out _));

				// 3. PlaylistFiles.DecodeText BOM boundaries (UTF-16 LE/BE, UTF-8 BOM, invalid UTF-8 -> Latin-1).
				Assert.Equal("A", PlaylistFiles.DecodeText(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("A")).ToArray()));
				Assert.Equal("A", PlaylistFiles.DecodeText(Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("A")).ToArray()));
				Assert.Equal("", PlaylistFiles.DecodeText(new byte[] { 0xFF, 0xFE }));
				Assert.Equal("", PlaylistFiles.DecodeText(new byte[] { 0xFE, 0xFF }));
				Assert.Equal("", PlaylistFiles.DecodeText(new byte[] { 0xEF, 0xBB, 0xBF }));
				Assert.Equal("é", PlaylistFiles.DecodeText(new byte[] { 0xE9 }));
				Assert.Equal("café", PlaylistFiles.DecodeText(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("café")).ToArray()));

				// 4. PlaylistFiles size-limit error messages include exact MB values (PlaylistFiles.cs:55 & 115).
				var hugePath = Path.Combine(dir, "huge.m3u");
				using (var fs = new FileStream(hugePath, FileMode.Create, FileAccess.Write))
				{
					fs.SetLength(17L * 1024 * 1024);
				}
				var loadEx = Assert.Throws<InvalidDataException>(() => PlaylistFiles.LoadWithReport(hugePath));
				Assert.Contains("17 MB", loadEx.Message, StringComparison.Ordinal);
				Assert.Contains("16 MB", loadEx.Message, StringComparison.Ordinal);

				var bigExportPath = Path.Combine(dir, "big.json");
				var bigList = new List<VideoFileInfo>();
				var bigPad = new string('M', 500_000);
				for (int i = 0; i < 40; i++)
				{
					bigList.Add(new VideoFileInfo
					{
						FilePath = $@"C:\v\b_{i}.mp4",
						Filename = $"b_{i}.mp4",
						Directory = @"C:\v",
						Metadata = new Dictionary<string, string> { ["pad"] = bigPad }
					});
				}
				var saveEx = Assert.Throws<InvalidDataException>(() => PlaylistFiles.Save(bigExportPath, bigList));
				Assert.Matches(@"19\.\d MB, exceeding the 16 MB limit\.", saveEx.Message);

				// 5. PlaylistColumnLayout loaded in extended mode then queried with extended=false (lines 100, 109, 176).
				var layout = new PlaylistColumnLayout();
				layout.Load(extended: true, orderKeys: null, hiddenKeys: null);
				int defaultCount = PlaylistColumns.GetSpecs(extended: false).Count;
				Assert.Equal(defaultCount, layout.GetOrderedVisibleKeys(extended: false).Count);
				Assert.Equal(defaultCount, layout.GetColumnOrderKeysForSave(extended: false).Count);
				Assert.Equal(defaultCount, layout.GetVisibleSpecs(extended: false).Count);

				// 6. Undefined PlaylistFilterField enum value does not match arbitrary text (PlaylistFilterParser.cs:261).
				var sampleFile = new VideoFileInfo { FilePath = @"C:\v\alpha.mp4", Filename = "alpha.mp4" };
				Assert.False(PlaylistFilterParser.MatchesFilter(sampleFile, "a", (PlaylistFilterField)999));

				// 7. UserSettings logs warnings on corrupt JSON and newer SettingsVersion, and when saving to a directory path fails.
				var logPath = Path.Combine(dir, "settings.log");
				Logger.Initialize(logPath);
				try
				{
					var badSettings = Path.Combine(dir, "bad_settings.json");
					File.WriteAllText(badSettings, "{not json");
					_ = UserSettings.LoadFromPath(badSettings);

					var newerSettings = Path.Combine(dir, "newer_settings.json");
					File.WriteAllText(newerSettings, "{\"SettingsVersion\":\"99\"}");
					var loadedNewer = UserSettings.LoadFromPath(newerSettings);
					Assert.Equal("99", loadedNewer.SettingsVersion);

					var blockedDir = Path.Combine(dir, "as_dir");
					Directory.CreateDirectory(blockedDir);
					await new UserSettings().SaveToPathAsync(blockedDir);
				}
				finally
				{
					Logger.Shutdown();
				}
				var settingsLog = File.ReadAllText(logPath);
				Assert.Contains("Failed to load settings:", settingsLog, StringComparison.Ordinal);
				Assert.Contains("newer than supported version", settingsLog, StringComparison.Ordinal);
				Assert.Contains("Failed to save settings:", settingsLog, StringComparison.Ordinal);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PlaylistDatabase_ErrorLogging_CorruptionEvent_NullColumns_AndSubjectEdgeCases()
		{
			var dir = CreateTempDir("dbmut");
			try
			{
				// 1. Post-open corruption via GetAllFilesAsync (RecoverAndRetry): fires DatabaseQuarantined with filename,
				// logs warning, recreates usable DB, and returns empty.
				var corruptPath = Path.Combine(dir, "post_corrupt.db");
				var logPath = Path.Combine(dir, "dbmut.log");
				using (var seed = new PlaylistDatabase(corruptPath))
				{
					var batch = Enumerable.Range(0, 60)
						.Select(i => new VideoFileInfo { FilePath = $@"C:\v\f_{i:D3}.mp4", Filename = $"f_{i:D3}.mp4", Directory = @"C:\v", DurationMs = 1000 })
						.ToList();
					Assert.Equal((60, 0), await seed.UpsertFilesAsync(batch));
				}
				CorruptPagesAfterHeader(corruptPath);

				var events = new List<string>();
				Logger.Initialize(logPath);
				try
				{
					using (var db = new PlaylistDatabase(corruptPath))
					{
						db.DatabaseQuarantined += msg => events.Add(msg);
						var all = await db.GetAllFilesAsync();
						Assert.Empty(all);
						Assert.True(await db.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\v\after.mp4", Filename = "after.mp4", Directory = @"C:\v" }));
						Assert.Single(await db.GetAllFilesAsync());
					}

					// 2. Non-corruption error logs warning and returns fallback; ClearAllFaceData logs error and rethrows;
					// disposed ClearAllFaceData throws ObjectDisposedException.
					var errPath = Path.Combine(dir, "err.db");
					var errDb = new PlaylistDatabase(errPath);
					using (var dropPos = new SqliteCommand("DROP TABLE PlaybackPositions;", GetInternalConnection(errDb)))
					{
						dropPos.ExecuteNonQuery();
					}
					Assert.Equal(0L, await errDb.GetPlaybackPositionAsync(@"C:\v\x.mp4"));

					// Drop remaining tables to verify every RunLockedAsync operation logs its non-empty name & level.
					using (var dropCmd = new SqliteCommand(@"
						DROP TABLE MediaFiles;
						DROP TABLE Bookmarks;
						DROP TABLE VideoFaceSubjects;
						DROP TABLE FaceSubjects;", GetInternalConnection(errDb)))
					{
						dropCmd.ExecuteNonQuery();
					}
					Assert.False(await errDb.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\v\z.mp4", Filename = "z.mp4" }));
					Assert.Empty(await errDb.GetAllFilesAsync());
					Assert.Null(await errDb.GetFileAsync(@"C:\v\z.mp4"));
					Assert.Empty(await errDb.SearchFilesAsync("z"));
					Assert.False(await errDb.DeleteFileAsync(@"C:\v\z.mp4"));
					Assert.Equal(0, await errDb.ClearAllMediaFilesAsync());
					await errDb.SavePlaybackPositionAsync(@"C:\v\z.mp4", 10_000, 60_000);
					Assert.Equal(0, await errDb.ClearAllPlaybackPositionsAsync());
					Assert.Empty(await errDb.GetBookmarksAsync(@"C:\v\z.mp4"));
					Assert.Null(await errDb.AddBookmarkAsync(@"C:\v\z.mp4", "B", 1_000));
					Assert.False(await errDb.RenameBookmarkAsync(1, "B2"));
					Assert.False(await errDb.DeleteBookmarkAsync(1));
					Assert.Equal(0, await errDb.ClearAllBookmarksAsync());
					Assert.False(await errDb.ReattachByFingerprintAsync(@"C:\v\err.mkv", "v1:1:aa"));
					Assert.Single(await errDb.ResolveAndSaveVideoSubjectsAsync(@"C:\v\z.mp4", new[] { new ClassifiedFaceSubject { SubjectId = 1 } }, false));
					Assert.Empty(await errDb.GetVideoFaceSubjectsAsync(@"C:\v\z.mp4"));
					Assert.Empty(await errDb.GetAllFaceSubjectsAsync());
					Assert.Empty(await errDb.RenameFaceSubjectAsync("k", "n"));
					Assert.Empty(await errDb.MergeFaceSubjectsAsync("k", new[] { "k2" }));
					errDb.SavePlaybackPositionSync(@"C:\v\z.mp4", 10_000, 60_000);
					await Assert.ThrowsAsync<SqliteException>(() => errDb.ClearAllFaceDataAsync());
					// Close the underlying connection without disposing PlaylistDatabase so BeginTransaction fails.
					GetInternalConnection(errDb).Close();
					Assert.Equal((0, 1), await errDb.UpsertFilesAsync(new[] { new VideoFileInfo { FilePath = @"C:\v\closed.mp4", Filename = "closed.mp4" } }));
					errDb.Dispose();
					await Assert.ThrowsAsync<ObjectDisposedException>(() => errDb.ClearAllFaceDataAsync());
					// Verify bookmark Id == 0 guard even when a row with Id = 0 is inserted directly.
					var bm0Path = Path.Combine(dir, "bm0.db");
					using (var bm0Db = new PlaylistDatabase(bm0Path))
					{
						using var ins0 = new SqliteCommand("INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc) VALUES (0, 'C:\\v\\0.mp4', 'Zero', 0, '2026-01-01T00:00:00Z');", GetInternalConnection(bm0Db));
						ins0.ExecuteNonQuery();
						Assert.False(await bm0Db.RenameBookmarkAsync(0, "Changed"));
						Assert.False(await bm0Db.DeleteBookmarkAsync(0));
						var bms0 = await bm0Db.GetBookmarksAsync(@"C:\v\0.mp4");
						Assert.Single(bms0);
						Assert.Equal("Zero", bms0[0].Name);
						// Also verify DeleteFileAsync with 0 vfsDeleted leaves orphaned FaceSubjects untouched.
						await bm0Db.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\v\novfs.mp4", Filename = "novfs.mp4" });
						using (var insOrph = new SqliteCommand("INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc) VALUES ('orph_0', 'Orph', NULL, 0, 1, 1, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');", GetInternalConnection(bm0Db)))
						{
							insOrph.ExecuteNonQuery();
						}
						Assert.True(await bm0Db.DeleteFileAsync(@"C:\v\novfs.mp4"));
						Assert.Contains(await bm0Db.GetAllFaceSubjectsAsync(), s => s.SubjectKey == "orph_0");
						// Verify MergeFaceSubjectsAsync guard branches & SampleCount accumulation & SampleVideoName.
						Assert.Empty(await bm0Db.MergeFaceSubjectsAsync("   ", new[] { "orph_0" }));
						Assert.Empty(await bm0Db.MergeFaceSubjectsAsync("orph_0", null!));
						Assert.Empty(await bm0Db.MergeFaceSubjectsAsync("missing_target", new[] { "orph_0" }));
						using (var insM = new SqliteCommand(@"
							INSERT INTO FaceSubjects (SubjectKey, DisplayName, MergedIntoKey, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc)
							VALUES ('m_t', 'KeepName', '', NULL, 0, 2, 1, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
							       ('m_s', 'SrcName', NULL, NULL, 0, 0, 0, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
							INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey, DisplayName, EmbeddingBlob, AppearanceCount, ScreenTimeMs, FirstSeenMs, LastSeenMs, EstimatedAge, AgeMin, AgeMax, AgeBucket, AgeConfidence, AgeUncertain, Gender, GenderConfidence, GenderUncertain, Race, RaceConfidence, RaceUncertain)
							VALUES ('C:\v\folder\clip_sample.mp4', 1, 'm_t', 'KeepName', NULL, 1, 100, 0, 100, NULL, NULL, NULL, '', 0.5, 0, '', 0, 0, '', 0, 0);", GetInternalConnection(bm0Db)))
						{
							insM.ExecuteNonQuery();
						}
						var preMerge = Assert.Single(await bm0Db.GetAllFaceSubjectsAsync(), s => s.SubjectKey == "m_t");
						Assert.Equal(string.Empty, preMerge.MergedIntoKey);
						Assert.Equal("clip_sample.mp4", preMerge.SampleVideoName);
						await bm0Db.MergeFaceSubjectsAsync("m_t", new[] { "   ", "m_t", "m_s" });
						var postMerge = Assert.Single(await bm0Db.GetAllFaceSubjectsAsync(), s => s.SubjectKey == "m_t");
						Assert.Equal(3, postMerge.SampleCount);
						Assert.Equal("KeepName", postMerge.DisplayName);
						// Verify ResolveAndSaveVideoSubjectsAsync handles null optional fields.
						var nullFieldsRes = await bm0Db.ResolveAndSaveVideoSubjectsAsync(@"C:\v\nf.mp4", new[]
						{
							new ClassifiedFaceSubject { SubjectId = 1, DisplayName = null, AgeBucket = null!, Gender = null!, Race = null!, AppearanceCount = 1 }
						}, false);
						Assert.Single(nullFieldsRes);
						using (var qNf = new SqliteCommand("SELECT DisplayName, AgeBucket, Gender, Race FROM VideoFaceSubjects WHERE FilePath = 'C:\\v\\nf.mp4';", GetInternalConnection(bm0Db)))
						using (var rNf = qNf.ExecuteReader())
						{
							Assert.True(rNf.Read());
							Assert.Equal(string.Empty, rNf.GetString(0));
							Assert.Equal(string.Empty, rNf.GetString(1));
							Assert.Equal(string.Empty, rNf.GetString(2));
							Assert.Equal(string.Empty, rNf.GetString(3));
						}
						Assert.Equal(0.5f, (await bm0Db.GetVideoFaceSubjectsAsync(@"C:\v\folder\clip_sample.mp4"))[0].AgeConfidence, 2);
						// Verify ClearAllFaceDataAsync restores PRAGMA busy_timeout to original value.
						await bm0Db.ClearAllFaceDataAsync();
						using var qBusy = new SqliteCommand("PRAGMA busy_timeout;", GetInternalConnection(bm0Db));
						Assert.Equal(Constants.DatabaseCommandTimeoutSeconds * 1000L, Convert.ToInt64(qBusy.ExecuteScalar()));
					}
				}
				finally
				{
					Logger.Shutdown();
				}

				Assert.Single(events);
				Assert.Contains("post_corrupt.db", events[0], StringComparison.Ordinal);
				var logText = File.ReadAllText(logPath);
				Assert.Contains("Playlist database corruption detected after open", logText, StringComparison.Ordinal);
				Assert.Contains("GetPlaybackPosition failed:", logText, StringComparison.Ordinal);
				Assert.Contains("ClearAllFaceData failed:", logText, StringComparison.Ordinal);
				var missingOps = new[]
				{
					"UpsertFile failed for",
					"UpsertFiles batch failed:",
					"GetAllFiles failed:",
					"GetFile failed:",
					"SearchFiles failed:",
					"DeleteFile failed:",
					"ClearAllMediaFiles failed:",
					"SavePlaybackPosition failed:",
					"ClearAllPlaybackPositions failed:",
					"GetBookmarks failed:",
					"AddBookmark failed:",
					"RenameBookmark failed:",
					"DeleteBookmark failed:",
					"ClearAllBookmarks failed:",
					"ReattachByFingerprint failed:",
					"ResolveAndSaveVideoSubjects failed:",
					"GetVideoFaceSubjects failed:",
					"GetAllFaceSubjects failed:",
					"RenameFaceSubject failed:",
					"MergeFaceSubjects failed:",
					"SavePlaybackPositionSync failed"
				}.Where(op => !logText.Contains(op, StringComparison.Ordinal)).ToList();
				Assert.True(missingOps.Count == 0, $"Missing expected log entries: {string.Join(", ", missingOps)}");
				Assert.Contains("[Error]", logText, StringComparison.Ordinal);
				Assert.Contains("[Warning]", logText, StringComparison.Ordinal);

				// 3. PlaybackPositions: whitespace saves insert 0 rows; dur > 0 near end returns 0; SavePlaybackPositionSync skips when lock held.
				var dbPath = Path.Combine(dir, "edge.db");
				using var edge = new PlaylistDatabase(dbPath);
				var conn = GetInternalConnection(edge);
				await edge.SavePlaybackPositionAsync("   ", 20_000, 100_000);
				edge.SavePlaybackPositionSync("  ", 20_000, 100_000);
				using (var cnt = new SqliteCommand("SELECT COUNT(*) FROM PlaybackPositions;", conn))
				{
					Assert.Equal(0L, (long)cnt.ExecuteScalar()!);
				}
				using (var insPos = new SqliteCommand(@"
					INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc)
					VALUES ('C:\v\near_end.mp4', 99000, 100000, '2026-01-01T00:00:00Z');", conn))
				{
					insPos.ExecuteNonQuery();
				}
				Assert.Equal(0L, await edge.GetPlaybackPositionAsync(@"C:\v\near_end.mp4"));

				var sem = GetInternalSemaphore(edge);
				sem.Wait();
				try
				{
					// Should time out waiting on the semaphore and return without modifying the table.
					edge.SavePlaybackPositionSync(@"C:\v\blocked.mp4", 30_000, 100_000);
				}
				finally
				{
					sem.Release();
				}
				Assert.Equal(0L, await edge.GetPlaybackPositionAsync(@"C:\v\blocked.mp4"));

				// 4. NULL columns in MediaFiles read back as empty/0; NULL Metadata with FaceScanHash cleans cleanly.
				using (var insNull = new SqliteCommand(@"
					INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, FaceScanHash, Metadata, InPlaylist)
					VALUES ('C:\v\nulls.mp4', NULL, NULL, NULL, 'hash1', NULL, 1);", conn))
				{
					insNull.ExecuteNonQuery();
				}
				var nullFile = await edge.GetFileAsync(@"C:\v\nulls.mp4");
				Assert.NotNull(nullFile);
				Assert.Equal(string.Empty, nullFile!.Filename);
				Assert.Equal(string.Empty, nullFile.Directory);
				Assert.Equal(0L, nullFile.DurationMs);
				Assert.Empty(nullFile.Metadata);

				// 5. Same-video rescan: empty embedding & mismatched dimension skipped, greedy sorting assigns optimal 1-to-1 pair,
				// user-renamed orphan is preserved on rescan, and UpdatedUtc is strict ISO-8601 "O".
				var p1 = UnitVector(128, 0);
				var p2 = UnitVector(128, 0, 0.72f, 1, 0.69f); // cosine ~0.72 with p1
				var seedPair = await edge.ResolveAndSaveVideoSubjectsAsync(@"C:\v\pair.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 2, CentroidEmbedding = p1 },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 2, CentroidEmbedding = p2 },
					new ClassifiedFaceSubject { SubjectId = 3, AppearanceCount = 1, CentroidEmbedding = UnitVector(128, 50) }
				}, linkAcrossVideos: false);
				await edge.RenameFaceSubjectAsync(seedPair[0].SubjectKey!, "P1");
				await edge.RenameFaceSubjectAsync(seedPair[1].SubjectKey!, "P2");
				await edge.RenameFaceSubjectAsync(seedPair[2].SubjectKey!, "KeptOrphan");

				using (var qUtc = new SqliteCommand("SELECT UpdatedUtc FROM FaceSubjects WHERE SubjectKey = @k;", conn))
				{
					qUtc.Parameters.AddWithValue("@k", seedPair[0].SubjectKey!);
					var utc = (string)qUtc.ExecuteScalar()!;
					Assert.True(DateTime.TryParseExact(utc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
				}

				// New subject 1 is closest to p2 (0.999) and also >0.50 to p1; subject 2 is closest to p1 (0.999).
				// Subject 3 has empty embedding; subject 4 has 64-d mismatched embedding; KeptOrphan disappears.
				var rescan = await edge.ResolveAndSaveVideoSubjectsAsync(@"C:\v\pair.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 1, CentroidEmbedding = UnitVector(128, 0, 0.70f, 1, 0.71f) },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 1, CentroidEmbedding = UnitVector(128, 0, 0.99f, 2, 0.05f) },
					new ClassifiedFaceSubject { SubjectId = 3, AppearanceCount = 1, CentroidEmbedding = Array.Empty<float>() },
					new ClassifiedFaceSubject { SubjectId = 4, AppearanceCount = 1, CentroidEmbedding = UnitVector(64, 0) }
				}, linkAcrossVideos: false);
				Assert.Equal(seedPair[1].SubjectKey, Assert.Single(rescan, r => r.SubjectId == 1).SubjectKey);
				Assert.Equal(seedPair[0].SubjectKey, Assert.Single(rescan, r => r.SubjectId == 2).SubjectKey);
				Assert.Contains(await edge.GetAllFaceSubjectsAsync(), s => s.SubjectKey == seedPair[2].SubjectKey && s.DisplayName == "KeptOrphan");

				// 6. Cross-video link: below threshold does not link; mismatched dim skipped; editedBonus (+0.03) breaks close tie;
				// ordinalKey collision assigns unique key without overwriting.
				var baseVec = UnitVector(128, 10);
				var closeUnedited = UnitVector(128, 10, 0.90f, 11, MathF.Sqrt(1f - 0.90f * 0.90f)); // sim = 0.90
				var closeEdited = UnitVector(128, 10, 0.89f, 12, MathF.Sqrt(1f - 0.89f * 0.89f));   // sim = 0.89 + 0.03 = 0.92 > 0.90
				var farVec = UnitVector(128, 10, 0.50f, 13, MathF.Sqrt(1f - 0.25f));                // sim = 0.50 < 0.56
				var cvA = await edge.ResolveAndSaveVideoSubjectsAsync(@"C:\v\cva.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 1, CentroidEmbedding = closeUnedited },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 1, CentroidEmbedding = closeEdited },
					new ClassifiedFaceSubject { SubjectId = 3, AppearanceCount = 1, CentroidEmbedding = UnitVector(64, 5) }
				}, linkAcrossVideos: false);
				await edge.RenameFaceSubjectAsync(cvA[1].SubjectKey!, "EditedWinner");

				var cvB = await edge.ResolveAndSaveVideoSubjectsAsync(@"C:\v\cvb.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 1, CentroidEmbedding = baseVec },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 1, CentroidEmbedding = farVec }
				}, linkAcrossVideos: true);
				Assert.Equal(cvA[1].SubjectKey, cvB[0].SubjectKey);
				Assert.NotEqual(cvA[0].SubjectKey, cvB[1].SubjectKey);
				Assert.NotEqual(cvA[1].SubjectKey, cvB[1].SubjectKey);

				// Ordinal key collision: pre-occupy the ordinal key for col.mp4 subject 1.
				var collideKey = FaceSubjectRegistry.CreateVideoScopedKey(@"C:\v\col.mp4", 1);
				using (var insCol = new SqliteCommand(@"
					INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc)
					VALUES (@k, 'Occupied', NULL, 0, 1, 1, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');", conn))
				{
					insCol.Parameters.AddWithValue("@k", collideKey);
					insCol.ExecuteNonQuery();
				}
				var colRes = await edge.ResolveAndSaveVideoSubjectsAsync(@"C:\v\col.mp4", new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 1, CentroidEmbedding = UnitVector(128, 99) }
				}, linkAcrossVideos: false);
				Assert.NotEqual(collideKey, colRes[0].SubjectKey);

				// 7. Merge into whitespace-named target inherits source name and records ISO-8601 UpdatedUtc.
				using (var insWs = new SqliteCommand(@"
					INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc)
					VALUES ('ws_target', '   ', NULL, 0, 1, 0, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
					       ('ws_src', 'FromSrc', NULL, 0, 0, 1, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');", conn))
				{
					insWs.ExecuteNonQuery();
				}
				await edge.MergeFaceSubjectsAsync("ws_target", new[] { "ws_src" });
				var wsTarget = Assert.Single(await edge.GetAllFaceSubjectsAsync(), s => s.SubjectKey == "ws_target");
				Assert.Equal("FromSrc", wsTarget.DisplayName);
				using (var qMergedUtc = new SqliteCommand("SELECT UpdatedUtc FROM FaceSubjects WHERE SubjectKey = 'ws_target';", conn))
				{
					var utc = (string)qMergedUtc.ExecuteScalar()!;
					Assert.True(DateTime.TryParseExact(utc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
				}

				// 8. ClearAllFaceDataAsync cleans the NULL-metadata MediaFiles row cleanly.
				int cleaned = await edge.ClearAllFaceDataAsync();
				Assert.True(cleaned >= 1);
				var afterNull = await edge.GetFileAsync(@"C:\v\nulls.mp4");
				Assert.NotNull(afterNull);
				Assert.Empty(afterNull!.Metadata);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
