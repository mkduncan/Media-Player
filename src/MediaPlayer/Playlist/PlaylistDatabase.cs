using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	public sealed partial class PlaylistDatabase : IDisposable
	{
		public const int CurrentSchemaVersion = 8;

		private readonly string _dbPath;
		private SqliteConnection? _connection;
		private readonly SemaphoreSlim _semaphore = new(1, 1);
		private readonly CancellationTokenSource _disposeCts = new();
		private bool _disposed;

		/// <summary>Raised whenever a corrupt playlist database is quarantined and recreated.</summary>
		public event Action<string>? DatabaseQuarantined;

		/// <summary>Non-null if this database was corrupt on startup and had to be quarantined before callers could subscribe (D-17).</summary>
		public string? StartupQuarantineNotice { get; private set; }

		/// <summary>Counts recovered during the most recent quarantine rebuild (for tests).</summary>
		internal (int Bookmarks, int ResumePositions) LastRecoveryCountsForTests { get; private set; }

		private static readonly byte[] SqliteHeaderMagic = Encoding.ASCII.GetBytes("SQLite format 3\0");

		private sealed record RecoveredBookmarkRow(long Id, string FilePath, string Name, long PositionMs, string CreatedUtc, string ContentFingerprint);
		private sealed record RecoveredPositionRow(string FilePath, long PositionMs, long DurationMs, string UpdatedUtc, string ContentFingerprint);

		public PlaylistDatabase(string dbPath)
		{
			_dbPath = dbPath;
			InitializeDatabase();
		}

		private void InitializeDatabase()
		{
			Directory.CreateDirectory(Path.GetDirectoryName(_dbPath) ?? ".");
			try
			{
				OpenAndInitializeSchema();
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				Logger.Log(Logger.Level.Warning, $"Playlist database is corrupt ({ex.Message}); recreating {_dbPath}");
				CloseConnection();
				var (quarantinedDb, quarantinedWal) = QuarantineCorruptDatabaseFilesCore(_dbPath);
				OpenAndInitializeSchema();
				var (recoveredBookmarks, recoveredPositions) = RecoverBookmarksAndPositionsFromQuarantinedCopy(quarantinedDb, quarantinedWal);
				LastRecoveryCountsForTests = (recoveredBookmarks, recoveredPositions);
				StartupQuarantineNotice = BuildQuarantineNotice(_dbPath, recoveredBookmarks, recoveredPositions);
			}
		}

		private void RecoverFromPostOpenCorruption(SqliteException ex)
		{
			Logger.Log(Logger.Level.Warning, $"Playlist database corruption detected after open ({ex.Message}); quarantining and recreating {_dbPath}");
			CloseConnection();
			var (quarantinedDb, quarantinedWal) = QuarantineCorruptDatabaseFilesCore(_dbPath);
			OpenAndInitializeSchema();
			var (recoveredBookmarks, recoveredPositions) = RecoverBookmarksAndPositionsFromQuarantinedCopy(quarantinedDb, quarantinedWal);
			LastRecoveryCountsForTests = (recoveredBookmarks, recoveredPositions);
			var notice = BuildQuarantineNotice(_dbPath, recoveredBookmarks, recoveredPositions);
			StartupQuarantineNotice = notice;
			DatabaseQuarantined?.Invoke(notice);
		}

		public int GetSchemaVersion()
		{
			if (_disposed || _connection == null) return 0;
			_semaphore.Wait(_disposeCts.Token);
			try
			{
				using var cmd = new SqliteCommand("PRAGMA user_version;", _connection);
				return Convert.ToInt32(cmd.ExecuteScalar());
			}
			finally
			{
				_semaphore.Release();
			}
		}

		private void OpenAndInitializeSchema()
		{
			var csb = new SqliteConnectionStringBuilder($"Data Source={_dbPath}")
			{
				Mode = SqliteOpenMode.ReadWriteCreate,
				Pooling = false
			};
			_connection = new SqliteConnection(csb.ConnectionString);
			_connection.Open();
			using (var initCmd = new SqliteCommand($"PRAGMA journal_mode=WAL; PRAGMA busy_timeout={Constants.DatabaseCommandTimeoutSeconds * 1000};", _connection))
			{
				initCmd.ExecuteNonQuery();
			}

			int priorSchemaVersion;
			using (var verQuery = new SqliteCommand("PRAGMA user_version;", _connection))
			{
				priorSchemaVersion = Convert.ToInt32(verQuery.ExecuteScalar());
			}

			using var txn = _connection.BeginTransaction();
			try
			{
				string createTable = @"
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
					);";
				using var cmd = new SqliteCommand(createTable, _connection, txn);
				cmd.ExecuteNonQuery();
				EnsureColumnExists("MediaFiles", "LastPlayed", "TEXT", txn);
				EnsureColumnExists("MediaFiles", "FaceScanHash", "TEXT", txn);
				EnsureColumnExists("MediaFiles", "FaceSubjectsSummary", "TEXT", txn);
				EnsureColumnExists("MediaFiles", "Metadata", "TEXT", txn);
				bool addedInPlaylist = EnsureColumnExists("MediaFiles", "InPlaylist", "INTEGER NOT NULL DEFAULT 1", txn);
				if (addedInPlaylist && priorSchemaVersion < 3)
				{
					// D-4: Legacy v1.0-v1.2 databases never pruned MediaFiles on Remove/Clear, so mark accumulated
					// pre-v1.3 history rows as inactive (InPlaylist = 0) instead of restoring stale history on upgrade.
					using var markLegacy = new SqliteCommand("UPDATE MediaFiles SET InPlaylist = 0;", _connection, txn);
					markLegacy.ExecuteNonQuery();
				}
				using (var idx = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_media_filename ON MediaFiles(Filename)", _connection, txn)) idx.ExecuteNonQuery();
				using (var idxHash = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_media_facescanhash ON MediaFiles(FaceScanHash)", _connection, txn)) idxHash.ExecuteNonQuery();
				using (var idxSubj = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_media_facesubjects ON MediaFiles(FaceSubjectsSummary)", _connection, txn)) idxSubj.ExecuteNonQuery();

				const string createFaceTables = @"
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
					CREATE INDEX IF NOT EXISTS idx_vfs_subjectkey ON VideoFaceSubjects(SubjectKey);";
				using (var faceCmd = new SqliteCommand(createFaceTables, _connection, txn)) faceCmd.ExecuteNonQuery();
				EnsureColumnExists("FaceSubjects", "AttributesSummary", "TEXT NOT NULL DEFAULT ''", txn);
				EnsureColumnExists("VideoFaceSubjects", "EstimatedAge", "INTEGER", txn);
				EnsureColumnExists("VideoFaceSubjects", "AgeMin", "INTEGER", txn);
				EnsureColumnExists("VideoFaceSubjects", "AgeMax", "INTEGER", txn);
				EnsureColumnExists("VideoFaceSubjects", "AgeBucket", "TEXT NOT NULL DEFAULT ''", txn);
				EnsureColumnExists("VideoFaceSubjects", "AgeConfidence", "REAL NOT NULL DEFAULT 0", txn);
				EnsureColumnExists("VideoFaceSubjects", "AgeUncertain", "INTEGER NOT NULL DEFAULT 0", txn);
				EnsureColumnExists("VideoFaceSubjects", "Gender", "TEXT NOT NULL DEFAULT ''", txn);
				EnsureColumnExists("VideoFaceSubjects", "GenderConfidence", "REAL NOT NULL DEFAULT 0", txn);
				EnsureColumnExists("VideoFaceSubjects", "GenderUncertain", "INTEGER NOT NULL DEFAULT 0", txn);
				EnsureColumnExists("VideoFaceSubjects", "Race", "TEXT NOT NULL DEFAULT ''", txn);
				EnsureColumnExists("VideoFaceSubjects", "RaceConfidence", "REAL NOT NULL DEFAULT 0", txn);
				EnsureColumnExists("VideoFaceSubjects", "RaceUncertain", "INTEGER NOT NULL DEFAULT 0", txn);

				const string createPlaybackPositions = @"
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
				using (var posCmd = new SqliteCommand(createPlaybackPositions, _connection, txn)) posCmd.ExecuteNonQuery();
				EnsureColumnExists("PlaybackPositions", "ContentFingerprint", "TEXT NOT NULL DEFAULT ''", txn);
				EnsureColumnExists("Bookmarks", "ContentFingerprint", "TEXT NOT NULL DEFAULT ''", txn);
				const string createFingerprintIndexes = @"
					CREATE INDEX IF NOT EXISTS idx_playbackpos_fp ON PlaybackPositions(ContentFingerprint);
					CREATE INDEX IF NOT EXISTS idx_bookmarks_fp ON Bookmarks(ContentFingerprint);";
				using (var fpIdxCmd = new SqliteCommand(createFingerprintIndexes, _connection, txn)) fpIdxCmd.ExecuteNonQuery();

				txn.Commit();
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Playlist database schema init failed: {ex.Message}");
				try { txn.Rollback(); }
				catch (Exception rollbackEx)
				{
					Logger.Log(Logger.Level.Warning, $"Failed to rollback transaction: {rollbackEx.Message}");
				}

				throw;
			}

			if (priorSchemaVersion < CurrentSchemaVersion)
			{
				// Re-encrypt any legacy v1.0-v1.3.0 plaintext embeddings at rest with Windows DPAPI and VACUUM once before advancing user_version.
				ReencryptLegacyPlaintextEmbeddingsCore(_connection);
				using var verCmd = new SqliteCommand($"PRAGMA user_version = {CurrentSchemaVersion};", _connection);
				verCmd.ExecuteNonQuery();
			}
		}

		private void ReencryptLegacyPlaintextEmbeddingsCore(SqliteConnection conn)
		{
			var legacySubjects = new List<(string Key, byte[] ProtectedBlob)>();
			using (var selFs = new SqliteCommand("SELECT SubjectKey, EmbeddingBlob FROM FaceSubjects WHERE EmbeddingBlob IS NOT NULL AND length(EmbeddingBlob) > 0;", conn))
			using (var reader = selFs.ExecuteReader())
			{
				while (reader.Read())
				{
					var key = reader.GetString(0);
					var blob = (byte[])reader.GetValue(1);
					if (!FaceSubjectRegistry.IsProtectedEmbeddingBlob(blob))
					{
						var floats = FaceSubjectRegistry.DeserializeEmbedding(blob);
						if (floats.Length > 0)
						{
							legacySubjects.Add((key, FaceSubjectRegistry.SerializeEmbedding(floats)));
						}
					}
				}
			}

			var legacyVideoSubjects = new List<(string FilePath, int LocalId, byte[] ProtectedBlob)>();
			using (var selVfs = new SqliteCommand("SELECT FilePath, LocalSubjectId, EmbeddingBlob FROM VideoFaceSubjects WHERE EmbeddingBlob IS NOT NULL AND length(EmbeddingBlob) > 0;", conn))
			using (var reader = selVfs.ExecuteReader())
			{
				while (reader.Read())
				{
					var path = reader.GetString(0);
					var localId = reader.GetInt32(1);
					var blob = (byte[])reader.GetValue(2);
					if (!FaceSubjectRegistry.IsProtectedEmbeddingBlob(blob))
					{
						var floats = FaceSubjectRegistry.DeserializeEmbedding(blob);
						if (floats.Length > 0)
						{
							legacyVideoSubjects.Add((path, localId, FaceSubjectRegistry.SerializeEmbedding(floats)));
						}
					}
				}
			}

			if (legacySubjects.Count == 0 && legacyVideoSubjects.Count == 0) return;

			using (var secCmd = new SqliteCommand("PRAGMA secure_delete = ON;", conn))
			{
				secCmd.ExecuteNonQuery();
			}

			using (var migTxn = conn.BeginTransaction())
			{
				if (legacySubjects.Count > 0)
				{
					using var updFs = new SqliteCommand("UPDATE FaceSubjects SET EmbeddingBlob = @Blob WHERE SubjectKey = @Key;", conn, migTxn);
					var pBlob = updFs.Parameters.Add("@Blob", SqliteType.Blob);
					var pKey = updFs.Parameters.Add("@Key", SqliteType.Text);
					foreach (var (key, prot) in legacySubjects)
					{
						pBlob.Value = prot;
						pKey.Value = key;
						updFs.ExecuteNonQuery();
					}
				}

				if (legacyVideoSubjects.Count > 0)
				{
					using var updVfs = new SqliteCommand("UPDATE VideoFaceSubjects SET EmbeddingBlob = @Blob WHERE FilePath = @FilePath AND LocalSubjectId = @LocalId;", conn, migTxn);
					var pBlob = updVfs.Parameters.Add("@Blob", SqliteType.Blob);
					var pPath = updVfs.Parameters.Add("@FilePath", SqliteType.Text);
					var pId = updVfs.Parameters.Add("@LocalId", SqliteType.Integer);
					foreach (var (path, localId, prot) in legacyVideoSubjects)
					{
						pBlob.Value = prot;
						pPath.Value = path;
						pId.Value = localId;
						updVfs.ExecuteNonQuery();
					}
				}

				migTxn.Commit();
			}

			using (var vac = new SqliteCommand("VACUUM;", conn))
			{
				vac.ExecuteNonQuery();
			}
			CheckpointWalTruncateOrThrow(conn);
			Logger.Log(Logger.Level.Info,
				$"Migrated {legacySubjects.Count} FaceSubjects and {legacyVideoSubjects.Count} VideoFaceSubjects legacy plaintext embeddings to Windows DPAPI.");
		}

		private bool EnsureColumnExists(string tableName, string columnName, string columnType, SqliteTransaction txn)
		{
			using var cmd = new SqliteCommand($"PRAGMA table_info({tableName});", _connection, txn);
			using var reader = cmd.ExecuteReader();
			var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			while (reader.Read())
			{
				var name = reader["name"]?.ToString();
				if (!string.IsNullOrWhiteSpace(name)) columns.Add(name);
			}
			if (columns.Contains(columnName)) return false;
			using var alter = new SqliteCommand($"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnType};", _connection, txn);
			alter.ExecuteNonQuery();
			return true;
		}

		private static bool IsCorruptionError(SqliteException ex) =>
			ex.SqliteErrorCode is 11 or 26;

		private void CloseConnection()
		{
			try { _connection?.Close(); } catch { }
			try { _connection?.Dispose(); } catch { }
			_connection = null;
		}

		private static void QuarantineCorruptDatabaseFiles(string dbPath) =>
			_ = QuarantineCorruptDatabaseFilesCore(dbPath);

		internal static (string? QuarantinedDbPath, string? QuarantinedWalPath) QuarantineCorruptDatabaseFilesCore(string dbPath)
		{
			var suffix = $".corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
			string? quarantinedDbPath = null;
			string? quarantinedWalPath = null;
			foreach (var candidate in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
			{
				if (!File.Exists(candidate)) continue;
				try
				{
					var dest = candidate + suffix;
					File.Move(candidate, dest, overwrite: true);
					if (string.Equals(candidate, dbPath, StringComparison.OrdinalIgnoreCase))
					{
						quarantinedDbPath = dest;
					}
					else if (string.Equals(candidate, dbPath + "-wal", StringComparison.OrdinalIgnoreCase))
					{
						quarantinedWalPath = dest;
					}
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					try { File.Delete(candidate); } catch { }
					Logger.Log(Logger.Level.Debug, $"Corrupt database cleanup for {Path.GetFileName(candidate)}: {ex.Message}");
				}
			}

			return (quarantinedDbPath, quarantinedWalPath);
		}

		internal static string BuildQuarantineNotice(string dbPath, int recoveredBookmarks, int recoveredPositions)
		{
			var fileName = Path.GetFileName(dbPath);
			if (recoveredBookmarks <= 0 && recoveredPositions <= 0)
			{
				return UiStrings.Format("Db_PlaylistQuarantined", fileName);
			}

			var bmText = UiStrings.Format(recoveredBookmarks == 1 ? "Db_BookmarkSingular" : "Db_BookmarkPlural", recoveredBookmarks);
			var posText = UiStrings.Format(recoveredPositions == 1 ? "Db_ResumePositionSingular" : "Db_ResumePositionPlural", recoveredPositions);
			return UiStrings.Format("Db_PlaylistQuarantinedRecovered", fileName, bmText, posText);
		}

		internal (int Bookmarks, int ResumePositions) RecoverBookmarksAndPositionsFromQuarantinedCopy(string? quarantinedDbPath, string? quarantinedWalPath)
		{
			if (_connection == null || string.IsNullOrWhiteSpace(quarantinedDbPath) || !File.Exists(quarantinedDbPath))
			{
				return (0, 0);
			}

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp-dbrec-{Guid.NewGuid():N}");
			try
			{
				Directory.CreateDirectory(tempDir);
				var tempDbPath = Path.Combine(tempDir, "recover.db");
				bool hasWal = !string.IsNullOrWhiteSpace(quarantinedWalPath) && File.Exists(quarantinedWalPath);

				var bookmarks = new List<RecoveredBookmarkRow>();
				var positions = new List<RecoveredPositionRow>();

				// Attempt 1: temp copy including companion -wal (if present).
				CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: hasWal);
				TryReadRecoverableRows(tempDbPath, bookmarks, positions);

				// Attempt 2: retry without -wal in case the companion WAL itself was corrupt.
				if (hasWal && bookmarks.Count == 0 && positions.Count == 0)
				{
					CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: false);
					TryReadRecoverableRows(tempDbPath, bookmarks, positions);
				}

				// Attempt 3: if only the 16-byte SQLite magic header on the temp copy is damaged, repair it and retry
				// (with companion -wal first so uncheckpointed rows survive, then without -wal as fallback).
				if (bookmarks.Count == 0 && positions.Count == 0)
				{
					if (hasWal)
					{
						CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: true);
						if (TryRepairSqliteHeaderMagic(tempDbPath))
						{
							TryReadRecoverableRows(tempDbPath, bookmarks, positions);
						}
					}

					if (bookmarks.Count == 0 && positions.Count == 0)
					{
						CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: false);
						if (TryRepairSqliteHeaderMagic(tempDbPath))
						{
							TryReadRecoverableRows(tempDbPath, bookmarks, positions);
						}
					}
				}

				if (bookmarks.Count == 0 && positions.Count == 0)
				{
					return (0, 0);
				}

				int insertedBookmarks = 0;
				int insertedPositions = 0;
				using (var txn = _connection.BeginTransaction())
				{
					if (bookmarks.Count > 0)
					{
						using var insBmWithId = new SqliteCommand(
							"INSERT OR IGNORE INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@Id, @FilePath, @Name, @PositionMs, @CreatedUtc, @Fp);",
							_connection, txn);
						var pIdW = insBmWithId.Parameters.Add("@Id", SqliteType.Integer);
						var pPathW = insBmWithId.Parameters.Add("@FilePath", SqliteType.Text);
						var pNameW = insBmWithId.Parameters.Add("@Name", SqliteType.Text);
						var pPosW = insBmWithId.Parameters.Add("@PositionMs", SqliteType.Integer);
						var pCreatedW = insBmWithId.Parameters.Add("@CreatedUtc", SqliteType.Text);
						var pFpW = insBmWithId.Parameters.Add("@Fp", SqliteType.Text);

						using var insBmAuto = new SqliteCommand(
							"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@FilePath, @Name, @PositionMs, @CreatedUtc, @Fp);",
							_connection, txn);
						var pPathA = insBmAuto.Parameters.Add("@FilePath", SqliteType.Text);
						var pNameA = insBmAuto.Parameters.Add("@Name", SqliteType.Text);
						var pPosA = insBmAuto.Parameters.Add("@PositionMs", SqliteType.Integer);
						var pCreatedA = insBmAuto.Parameters.Add("@CreatedUtc", SqliteType.Text);
						var pFpA = insBmAuto.Parameters.Add("@Fp", SqliteType.Text);

						foreach (var bm in bookmarks)
						{
							if (bm.Id > 0)
							{
								pIdW.Value = bm.Id;
								pPathW.Value = bm.FilePath;
								pNameW.Value = bm.Name;
								pPosW.Value = bm.PositionMs;
								pCreatedW.Value = bm.CreatedUtc;
								pFpW.Value = bm.ContentFingerprint;
								if (insBmWithId.ExecuteNonQuery() > 0)
								{
									insertedBookmarks++;
								}
							}
							else
							{
								pPathA.Value = bm.FilePath;
								pNameA.Value = bm.Name;
								pPosA.Value = bm.PositionMs;
								pCreatedA.Value = bm.CreatedUtc;
								pFpA.Value = bm.ContentFingerprint;
								insBmAuto.ExecuteNonQuery();
								insertedBookmarks++;
							}
						}
					}

					if (positions.Count > 0)
					{
						using var insPos = new SqliteCommand(@"
							INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint)
							VALUES (@FilePath, @PositionMs, @DurationMs, @UpdatedUtc, @Fp)
							ON CONFLICT(FilePath) DO UPDATE SET
								PositionMs = excluded.PositionMs,
								DurationMs = excluded.DurationMs,
								UpdatedUtc = excluded.UpdatedUtc,
								ContentFingerprint = excluded.ContentFingerprint;",
							_connection, txn);
						var pPath = insPos.Parameters.Add("@FilePath", SqliteType.Text);
						var pPos = insPos.Parameters.Add("@PositionMs", SqliteType.Integer);
						var pDur = insPos.Parameters.Add("@DurationMs", SqliteType.Integer);
						var pUpdated = insPos.Parameters.Add("@UpdatedUtc", SqliteType.Text);
						var pFp = insPos.Parameters.Add("@Fp", SqliteType.Text);
						foreach (var pos in positions)
						{
							pPath.Value = pos.FilePath;
							pPos.Value = pos.PositionMs;
							pDur.Value = pos.DurationMs;
							pUpdated.Value = pos.UpdatedUtc;
							pFp.Value = pos.ContentFingerprint;
							insPos.ExecuteNonQuery();
							insertedPositions++;
						}
					}

					txn.Commit();
				}

				Logger.Log(Logger.Level.Info, $"Recovered {insertedBookmarks} bookmark(s) and {insertedPositions} resume position(s) from quarantined database copy.");
				return (insertedBookmarks, insertedPositions);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Bookmark and resume position recovery skipped: {ex.Message}");
				return (0, 0);
			}
			finally
			{
				try
				{
					if (Directory.Exists(tempDir))
					{
						Directory.Delete(tempDir, recursive: true);
					}
				}
				catch
				{
					// Best-effort temp cleanup.
				}
			}
		}

		internal static void CopyDatabaseToTemp(string srcDbPath, string? srcWalPath, string tempDbPath, bool includeWal)
		{
			foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
			{
				var stale = tempDbPath + suffix;
				if (File.Exists(stale))
				{
					try { File.Delete(stale); } catch { }
				}
			}

			File.Copy(srcDbPath, tempDbPath, overwrite: true);
			if (includeWal && !string.IsNullOrWhiteSpace(srcWalPath) && File.Exists(srcWalPath))
			{
				File.Copy(srcWalPath, tempDbPath + "-wal", overwrite: true);
			}
		}

		internal static bool TryRepairSqliteHeaderMagic(string tempDbPath)
		{
			var info = new FileInfo(tempDbPath);
			if (!info.Exists || info.Length < 4096)
			{
				return false;
			}

			using var fs = new FileStream(tempDbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			var header = new byte[20];
			if (fs.Read(header, 0, header.Length) < header.Length)
			{
				return false;
			}

			bool magicMatches = true;
			for (int i = 0; i < SqliteHeaderMagic.Length; i++)
			{
				if (header[i] != SqliteHeaderMagic[i])
				{
					magicMatches = false;
					break;
				}
			}

			if (magicMatches)
			{
				return false;
			}

			int rawPageSize = (header[16] << 8) | header[17];
			bool validPageSize = rawPageSize == 1 || (rawPageSize >= 512 && rawPageSize <= 32768 && (rawPageSize & (rawPageSize - 1)) == 0);
			if (!validPageSize)
			{
				return false;
			}

			fs.Seek(0, SeekOrigin.Begin);
			fs.Write(SqliteHeaderMagic, 0, SqliteHeaderMagic.Length);
			fs.Flush();
			return true;
		}

		private static void TryReadRecoverableRows(string tempDbPath, List<RecoveredBookmarkRow> bookmarks, List<RecoveredPositionRow> positions)
		{
			var csb = new SqliteConnectionStringBuilder($"Data Source={tempDbPath}")
			{
				Mode = SqliteOpenMode.ReadWrite,
				Pooling = false
			};

			try
			{
				using var conn = new SqliteConnection(csb.ConnectionString);
				conn.Open();
				using (var busyCmd = new SqliteCommand("PRAGMA busy_timeout = 1000;", conn))
				{
					busyCmd.ExecuteNonQuery();
				}

				if (bookmarks.Count == 0)
				{
					var bmCols = GetExistingColumns(conn, "Bookmarks");
					if (bmCols.Contains("FilePath") && bmCols.Contains("Name") && bmCols.Contains("PositionMs"))
					{
						var bmMap = new Dictionary<long, RecoveredBookmarkRow>();
						string fpExpr = bmCols.Contains("ContentFingerprint") ? "ContentFingerprint" : "''";
						string createdExpr = bmCols.Contains("CreatedUtc") ? "CreatedUtc" : "''";
						string idExpr = bmCols.Contains("Id") ? "Id" : "rowid";

						bool forwardFailed = !ReadBookmarkScan(conn, $"SELECT {idExpr}, FilePath, Name, PositionMs, {createdExpr}, {fpExpr} FROM Bookmarks ORDER BY {idExpr} ASC;", bmMap);
						if (forwardFailed)
						{
							_ = ReadBookmarkScan(conn, $"SELECT {idExpr}, FilePath, Name, PositionMs, {createdExpr}, {fpExpr} FROM Bookmarks ORDER BY {idExpr} DESC;", bmMap);
						}

						bookmarks.AddRange(bmMap.Values.OrderBy(b => b.Id));
					}
				}

				if (positions.Count == 0)
				{
					var posCols = GetExistingColumns(conn, "PlaybackPositions");
					if (posCols.Contains("FilePath") && posCols.Contains("PositionMs"))
					{
						var posMap = new Dictionary<string, RecoveredPositionRow>(StringComparer.OrdinalIgnoreCase);
						string durExpr = posCols.Contains("DurationMs") ? "DurationMs" : "0";
						string updatedExpr = posCols.Contains("UpdatedUtc") ? "UpdatedUtc" : "''";
						string fpExpr = posCols.Contains("ContentFingerprint") ? "ContentFingerprint" : "''";

						bool forwardFailed = !ReadPositionScan(conn, $"SELECT FilePath, PositionMs, {durExpr}, {updatedExpr}, {fpExpr} FROM PlaybackPositions ORDER BY rowid ASC;", posMap);
						if (forwardFailed)
						{
							_ = ReadPositionScan(conn, $"SELECT FilePath, PositionMs, {durExpr}, {updatedExpr}, {fpExpr} FROM PlaybackPositions ORDER BY rowid DESC;", posMap);
						}

						positions.AddRange(posMap.Values);
					}
				}
			}
			catch (SqliteException ex)
			{
				Logger.Log(Logger.Level.Debug, $"Recoverable read from quarantined copy failed: {ex.Message}");
			}
		}

		private static HashSet<string> GetExistingColumns(SqliteConnection conn, string tableName)
		{
			var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				using var cmd = new SqliteCommand($"PRAGMA table_info({tableName});", conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					var name = ReadStringOrEmpty(reader, 1);
					if (!string.IsNullOrWhiteSpace(name))
					{
						columns.Add(name);
					}
				}
			}
			catch (SqliteException)
			{
				// Table metadata unavailable on damaged page.
			}

			return columns;
		}

		private static bool ReadBookmarkScan(SqliteConnection conn, string sql, Dictionary<long, RecoveredBookmarkRow> target)
		{
			try
			{
				using var cmd = new SqliteCommand(sql, conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					long id = ReadInt64OrZero(reader, 0);
					var filePath = ReadStringOrEmpty(reader, 1);
					var name = ReadStringOrEmpty(reader, 2);
					long posMs = Math.Max(0L, ReadInt64OrZero(reader, 3));
					var createdUtc = ReadStringOrEmpty(reader, 4);
					var fp = ReadStringOrEmpty(reader, 5);
					if (!string.IsNullOrWhiteSpace(filePath) && !string.IsNullOrWhiteSpace(name) && !target.ContainsKey(id))
					{
						target[id] = new RecoveredBookmarkRow(id, filePath, name, posMs, createdUtc, fp);
					}
				}

				return true;
			}
			catch (SqliteException)
			{
				return false;
			}
		}

		private static bool ReadPositionScan(SqliteConnection conn, string sql, Dictionary<string, RecoveredPositionRow> target)
		{
			try
			{
				using var cmd = new SqliteCommand(sql, conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					var filePath = ReadStringOrEmpty(reader, 0);
					long posMs = Math.Max(0L, ReadInt64OrZero(reader, 1));
					long durMs = Math.Max(0L, ReadInt64OrZero(reader, 2));
					var updatedUtc = ReadStringOrEmpty(reader, 3);
					var fp = ReadStringOrEmpty(reader, 4);
					if (!string.IsNullOrWhiteSpace(filePath) && !target.ContainsKey(filePath))
					{
						target[filePath] = new RecoveredPositionRow(filePath, posMs, durMs, updatedUtc, fp);
					}
				}

				return true;
			}
			catch (SqliteException)
			{
				return false;
			}
		}

		private enum CorruptionHandling
		{
			None,
			Recover,
			RecoverAndRetry
		}

		private async Task<T> RunLockedAsync<T>(
			string operationName,
			T fallback,
			Func<SqliteConnection, T> action,
			CorruptionHandling corruption = CorruptionHandling.None,
			bool rethrow = false)
		{
			if (_disposed || _connection == null)
			{
				if (rethrow) throw new ObjectDisposedException(nameof(PlaylistDatabase));
				return fallback;
			}

			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				int maxAttempts = corruption == CorruptionHandling.RecoverAndRetry ? 2 : 1;
				for (int attempt = 0; attempt < maxAttempts; attempt++)
				{
					try
					{
						return action(_connection!);
					}
					catch (SqliteException ex) when (corruption != CorruptionHandling.None && IsCorruptionError(ex) && attempt == 0)
					{
						RecoverFromPostOpenCorruption(ex);
						if (corruption == CorruptionHandling.Recover)
						{
							return fallback;
						}
					}
				}
				return fallback;
			}
			catch (Exception ex)
			{
				Logger.Log(rethrow ? Logger.Level.Error : Logger.Level.Warning, $"{operationName} failed: {ex.Message}");
				if (rethrow) throw;
				return fallback;
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		public async Task<bool> UpsertFileAsync(VideoFileInfo info)
		{
			var (succeeded, failed) = await UpsertFilesAsync(new[] { info }).ConfigureAwait(false);
			return succeeded == 1 && failed == 0;
		}

		public Task<(int succeeded, int failed)> UpsertFilesAsync(IReadOnlyList<VideoFileInfo> files)
		{
			if (files.Count == 0) return Task.FromResult((0, 0));
			return RunLockedAsync("UpsertFiles batch", (0, files.Count), conn =>
			{
				int succeeded = 0;
				int failed = 0;
				using var txn = conn.BeginTransaction();
				const string sql = @"
					INSERT OR REPLACE INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist)
					VALUES (@FilePath, @Filename, @Directory, @DurationMs, @LastPlayed, @FaceScanHash, @FaceSubjectsSummary, @Metadata, 1);";
				using var cmd = new SqliteCommand(sql, conn, txn);
				var filePathParam = cmd.Parameters.Add("@FilePath", SqliteType.Text);
				var filenameParam = cmd.Parameters.Add("@Filename", SqliteType.Text);
				var directoryParam = cmd.Parameters.Add("@Directory", SqliteType.Text);
				var durationParam = cmd.Parameters.Add("@DurationMs", SqliteType.Integer);
				var lastPlayedParam = cmd.Parameters.Add("@LastPlayed", SqliteType.Text);
				var faceScanHashParam = cmd.Parameters.Add("@FaceScanHash", SqliteType.Text);
				var faceSubjectsSummaryParam = cmd.Parameters.Add("@FaceSubjectsSummary", SqliteType.Text);
				var metadataParam = cmd.Parameters.Add("@Metadata", SqliteType.Text);
				var lastPlayed = DateTime.UtcNow.ToString("O");
				foreach (var info in files)
				{
					try
					{
						filePathParam.Value = info.FilePath;
						filenameParam.Value = info.Filename;
						directoryParam.Value = info.Directory;
						durationParam.Value = info.DurationMs;
						lastPlayedParam.Value = lastPlayed;
						faceScanHashParam.Value = FaceScanMetadata.GetScanHash(info);
						faceSubjectsSummaryParam.Value = FaceScanMetadata.GetCanonicalSubjectsDisplay(info);
						metadataParam.Value = info.Metadata.Count > 0
							? JsonSerializer.Serialize(info.Metadata)
							: string.Empty;
						cmd.ExecuteNonQuery();
						succeeded++;
					}
					catch (SqliteException ex) when (IsCorruptionError(ex))
					{
						throw;
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Warning, $"UpsertFile failed for {info.FilePath}: {ex.Message}");
						failed++;
					}
				}
				if (failed == files.Count)
				{
					txn.Rollback();
				}
				else
				{
					txn.Commit();
				}
				return (succeeded, failed);
			}, CorruptionHandling.RecoverAndRetry);
		}

		public Task<List<VideoFileInfo>> GetAllFilesAsync() =>
			RunLockedAsync("GetAllFiles", new List<VideoFileInfo>(), conn =>
			{
				var results = new List<VideoFileInfo>();
				const string sql = "SELECT FilePath, Filename, Directory, DurationMs, Metadata FROM MediaFiles WHERE InPlaylist = 1 ORDER BY rowid ASC;";
				using var cmd = new SqliteCommand(sql, conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					results.Add(ReadVideoFileInfo(reader));
				}
				return results;
			}, CorruptionHandling.RecoverAndRetry);

		public Task<VideoFileInfo?> GetFileAsync(string filePath) =>
			RunLockedAsync<VideoFileInfo?>("GetFile", null, conn =>
			{
				const string sql = "SELECT FilePath, Filename, Directory, DurationMs, Metadata FROM MediaFiles WHERE FilePath = @FilePath";
				using var cmd = new SqliteCommand(sql, conn);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = cmd.ExecuteReader();
				return reader.Read() ? ReadVideoFileInfo(reader) : null;
			}, CorruptionHandling.RecoverAndRetry);

		public Task<List<VideoFileInfo>> SearchFilesAsync(string searchTerm, int maxResults = 1000)
		{
			if (string.IsNullOrWhiteSpace(searchTerm)) return Task.FromResult(new List<VideoFileInfo>());
			return RunLockedAsync("SearchFiles", new List<VideoFileInfo>(), conn =>
			{
				var results = new List<VideoFileInfo>();
				const string sql = "SELECT FilePath, Filename, Directory, DurationMs, Metadata FROM MediaFiles WHERE Filename LIKE @search OR FaceSubjectsSummary LIKE @search OR Metadata LIKE @search LIMIT @limit";
				using var cmd = new SqliteCommand(sql, conn);
				cmd.Parameters.AddWithValue("@search", "%" + searchTerm + "%");
				cmd.Parameters.AddWithValue("@limit", maxResults);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					results.Add(ReadVideoFileInfo(reader));
				}
				return results;
			});
		}

		/// <summary>
		/// Deletes a file from the playlist database along with its per-video face subject links
		/// and any orphaned face subject records no longer linked to any video.
		/// </summary>
		/// <param name="filePath">Path to the file to delete</param>
		/// <returns>True if any playlist or face-link record was deleted.</returns>
		public Task<bool> DeleteFileAsync(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult(false);
			return RunLockedAsync("DeleteFile", false, conn =>
			{
				using (var sec = new SqliteCommand("PRAGMA secure_delete = ON;", conn))
				{
					sec.ExecuteNonQuery();
				}
				using var txn = conn.BeginTransaction();
				int mediaDeleted;
				using (var cmd = new SqliteCommand("DELETE FROM MediaFiles WHERE FilePath = @FilePath;", conn, txn))
				{
					cmd.Parameters.AddWithValue("@FilePath", filePath);
					mediaDeleted = cmd.ExecuteNonQuery();
				}
				int vfsDeleted;
				using (var cmdVfs = new SqliteCommand("DELETE FROM VideoFaceSubjects WHERE FilePath = @FilePath;", conn, txn))
				{
					cmdVfs.Parameters.AddWithValue("@FilePath", filePath);
					vfsDeleted = cmdVfs.ExecuteNonQuery();
				}
				if (vfsDeleted > 0)
				{
					PruneOrphanedFaceSubjectsCore(txn);
				}
				txn.Commit();
				return mediaDeleted > 0 || vfsDeleted > 0;
			}, CorruptionHandling.Recover);
		}

		/// <summary>
		/// Removes all active playlist entries from <c>MediaFiles</c> without deleting stored face subjects
		/// or user-renamed subject records (face data erasure is handled exclusively by <see cref="ClearAllFaceDataAsync"/>).
		/// </summary>
		public Task<int> ClearAllMediaFilesAsync() =>
			RunLockedAsync("ClearAllMediaFiles", 0, conn =>
			{
				using var txn = conn.BeginTransaction();
				int deleted;
				using (var delMedia = new SqliteCommand("DELETE FROM MediaFiles;", conn, txn))
				{
					deleted = delMedia.ExecuteNonQuery();
				}
				txn.Commit();
				return deleted;
			}, CorruptionHandling.Recover);

		private void PruneOrphanedFaceSubjectsCore(SqliteTransaction txn, HashSet<string>? candidateKeys = null)
		{
			if (candidateKeys == null)
			{
				using var cmd = new SqliteCommand(
					@"DELETE FROM FaceSubjects
						WHERE SubjectKey NOT IN (SELECT DISTINCT SubjectKey FROM VideoFaceSubjects)
						  AND SubjectKey NOT IN (SELECT DISTINCT MergedIntoKey FROM FaceSubjects WHERE MergedIntoKey IS NOT NULL AND MergedIntoKey != '');",
					_connection, txn);
				cmd.ExecuteNonQuery();
				return;
			}

			if (candidateKeys.Count == 0) return;
			using var perKey = new SqliteCommand(
				@"DELETE FROM FaceSubjects
				  WHERE SubjectKey = @Key
				    AND IsUserEdited = 0 AND (DisplayName IS NULL OR DisplayName = '')
				    AND SubjectKey NOT IN (SELECT DISTINCT SubjectKey FROM VideoFaceSubjects)
				    AND SubjectKey NOT IN (SELECT DISTINCT MergedIntoKey FROM FaceSubjects WHERE MergedIntoKey IS NOT NULL AND MergedIntoKey != '');",
				_connection, txn);
			var pKey = perKey.Parameters.Add("@Key", SqliteType.Text);
			foreach (var key in candidateKeys)
			{
				pKey.Value = key;
				perKey.ExecuteNonQuery();
			}
		}


		/// <summary>
		/// Executes <c>PRAGMA wal_checkpoint(TRUNCATE)</c>, inspects the returned <c>(busy, log, checkpointed)</c>
		/// row, retries briefly if busy, and throws <see cref="IOException"/> if the WAL could not be truncated (D-9).
		/// </summary>
		internal static void CheckpointWalTruncateOrThrow(SqliteConnection connection, int maxAttempts = 4)
		{
			int originalBusyTimeoutMs = Constants.DatabaseCommandTimeoutSeconds * 1000;
			try
			{
				using var readBusy = new SqliteCommand("PRAGMA busy_timeout;", connection);
				var raw = readBusy.ExecuteScalar();
				if (raw != null && raw != DBNull.Value)
				{
					originalBusyTimeoutMs = Convert.ToInt32(raw);
				}
			}
			catch
			{
				// Fall back to default timeout on restore.
			}

			try
			{
				using (var setShort = new SqliteCommand("PRAGMA busy_timeout = 150;", connection))
				{
					setShort.ExecuteNonQuery();
				}

				int lastBusy = 0;
				int lastLog = 0;
				int lastCheckpointed = 0;
				for (int attempt = 0; attempt < Math.Max(1, maxAttempts); attempt++)
				{
					using var cmd = new SqliteCommand("PRAGMA wal_checkpoint(TRUNCATE);", connection)
					{
						CommandTimeout = 2
					};
					using var reader = cmd.ExecuteReader();
					if (!reader.Read())
					{
						return;
					}

					lastBusy = ReadInt32OrZero(reader, 0);
					lastLog = ReadInt32OrZero(reader, 1);
					lastCheckpointed = ReadInt32OrZero(reader, 2);
					if (lastBusy == 0 && (lastLog <= 0 || lastCheckpointed >= lastLog))
					{
						return;
					}

					if (attempt + 1 < maxAttempts)
					{
						Thread.Sleep(40);
					}
				}

				throw new IOException(
					$"WAL checkpoint could not truncate the write-ahead log (busy={lastBusy}, log={lastLog}, checkpointed={lastCheckpointed}).");
			}
			finally
			{
				try
				{
					using var restoreBusy = new SqliteCommand($"PRAGMA busy_timeout = {originalBusyTimeoutMs};", connection);
					restoreBusy.ExecuteNonQuery();
				}
				catch
				{
					// Best-effort restore.
				}
			}
		}

		internal static void DeleteCorruptDatabaseCopies(string dbPath)
		{
			var dir = Path.GetDirectoryName(dbPath);
			var baseName = Path.GetFileName(dbPath);
			if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || string.IsNullOrWhiteSpace(baseName))
			{
				return;
			}

			var errors = new List<Exception>();
			foreach (var file in Directory.EnumerateFiles(dir, baseName + "*.corrupt.*"))
			{
				try
				{
					File.Delete(file);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					errors.Add(ex);
				}
			}

			if (errors.Count > 0)
			{
				throw new IOException($"Failed to delete {errors.Count} quarantined database copy file(s).", errors[0]);
			}
		}

		private static string ReadStringOrEmpty(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);

		private static string? ReadNonEmptyStringOrNull(SqliteDataReader reader, int ordinal)
		{
			if (reader.IsDBNull(ordinal)) return null;
			var value = reader.GetString(ordinal);
			return string.IsNullOrEmpty(value) ? null : value;
		}

		private static int ReadInt32OrZero(SqliteDataReader reader, int ordinal) =>
			ordinal < reader.FieldCount && !reader.IsDBNull(ordinal) ? reader.GetInt32(ordinal) : 0;

		private static long ReadInt64OrZero(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? 0L : reader.GetInt64(ordinal);

		private static float ReadFloatOrZero(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? 0f : Convert.ToSingle(reader.GetDouble(ordinal));

		private static float[] ReadEmbeddingOrEmpty(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? Array.Empty<float>() : FaceSubjectRegistry.DeserializeEmbedding((byte[])reader[ordinal]);

		private static VideoFileInfo ReadVideoFileInfo(SqliteDataReader reader)
		{
			var metadata = new Dictionary<string, string>();
			var metadataJson = ReadStringOrEmpty(reader, 4);
			if (!string.IsNullOrWhiteSpace(metadataJson))
			{
				try
				{
					metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson) ?? new Dictionary<string, string>();
				}
				catch (JsonException)
				{
					metadata = new Dictionary<string, string>();
				}
			}

			return new VideoFileInfo
			{
				FilePath = ReadStringOrEmpty(reader, 0),
				Filename = ReadStringOrEmpty(reader, 1),
				Directory = ReadStringOrEmpty(reader, 2),
				DurationMs = ReadInt64OrZero(reader, 3),
				Metadata = metadata
			};
		}

		private static void SafeDisposeStep(Action action)
		{
			try { action(); }
			catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Database dispose step failed: {ex.Message}"); }
		}

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			SafeDisposeStep(() => _disposeCts.Cancel());
			SafeDisposeStep(() => _connection?.Dispose());
			_connection = null;
			SafeDisposeStep(() => _disposeCts.Dispose());
			SafeDisposeStep(() => _semaphore.Dispose());
			GC.SuppressFinalize(this);
		}
	}
}
