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
	public sealed class PlaylistDatabase : IDisposable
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

		private static (string? QuarantinedDbPath, string? QuarantinedWalPath) QuarantineCorruptDatabaseFilesCore(string dbPath)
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

		private static string BuildQuarantineNotice(string dbPath, int recoveredBookmarks, int recoveredPositions)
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

		private (int Bookmarks, int ResumePositions) RecoverBookmarksAndPositionsFromQuarantinedCopy(string? quarantinedDbPath, string? quarantinedWalPath)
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

				// Attempt 3: if only the 16-byte SQLite magic header on the temp copy is damaged, repair it and retry.
				if (bookmarks.Count == 0 && positions.Count == 0)
				{
					CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: false);
					if (TryRepairSqliteHeaderMagic(tempDbPath))
					{
						TryReadRecoverableRows(tempDbPath, bookmarks, positions);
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
						using var insBm = new SqliteCommand(
							"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@FilePath, @Name, @PositionMs, @CreatedUtc, @Fp);",
							_connection, txn);
						var pPath = insBm.Parameters.Add("@FilePath", SqliteType.Text);
						var pName = insBm.Parameters.Add("@Name", SqliteType.Text);
						var pPos = insBm.Parameters.Add("@PositionMs", SqliteType.Integer);
						var pCreated = insBm.Parameters.Add("@CreatedUtc", SqliteType.Text);
						var pFp = insBm.Parameters.Add("@Fp", SqliteType.Text);
						foreach (var bm in bookmarks)
						{
							pPath.Value = bm.FilePath;
							pName.Value = bm.Name;
							pPos.Value = bm.PositionMs;
							pCreated.Value = bm.CreatedUtc;
							pFp.Value = bm.ContentFingerprint;
							insBm.ExecuteNonQuery();
							insertedBookmarks++;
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

		private static void CopyDatabaseToTemp(string srcDbPath, string? srcWalPath, string tempDbPath, bool includeWal)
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

		private static bool TryRepairSqliteHeaderMagic(string tempDbPath)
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
						faceSubjectsSummaryParam.Value = FaceScanMetadata.GetSubjectsDisplay(info);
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

		// ----------------------------------------------------------------
		// Persistent Playback Positions (schema v5+)
		// ----------------------------------------------------------------

		public Task<long> GetPlaybackPositionAsync(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult(0L);
			return RunLockedAsync("GetPlaybackPosition", 0L, conn =>
			{
				using var cmd = new SqliteCommand(
					"SELECT PositionMs, DurationMs FROM PlaybackPositions WHERE FilePath = @FilePath;",
					conn);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = cmd.ExecuteReader();
				if (!reader.Read()) return 0L;
				long pos = ReadInt64OrZero(reader, 0);
				long dur = ReadInt64OrZero(reader, 1);
				if (dur > 0) return PlaybackResumePolicy.GetEffectiveResumePositionMs(pos, dur);
				return pos >= PlaybackResumePolicy.MinResumeMs ? pos : 0L;
			}, CorruptionHandling.Recover);
		}

		public Task SavePlaybackPositionAsync(string filePath, long positionMs, long durationMs, string? contentFingerprint = null)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.CompletedTask;
			return RunLockedAsync("SavePlaybackPosition", false, _ =>
			{
				SavePlaybackPositionCore(filePath, positionMs, durationMs, contentFingerprint);
				return true;
			}, CorruptionHandling.Recover);
		}

		public void SavePlaybackPositionSync(string filePath, long positionMs, long durationMs, string? contentFingerprint = null)
		{
			if (_disposed || string.IsNullOrWhiteSpace(filePath)) return;
			bool acquired = false;
			try
			{
				acquired = _semaphore.Wait(TimeSpan.FromSeconds(2));
				if (!acquired) return;
				SavePlaybackPositionCore(filePath, positionMs, durationMs, contentFingerprint);
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				RecoverFromPostOpenCorruption(ex);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"SavePlaybackPositionSync failed for {filePath}: {ex.Message}");
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		private void SavePlaybackPositionCore(string filePath, long positionMs, long durationMs, string? contentFingerprint)
		{
			long effectivePos = PlaybackResumePolicy.GetPositionToPersistMs(positionMs, durationMs);
			if (effectivePos <= 0)
			{
				using var del = new SqliteCommand("DELETE FROM PlaybackPositions WHERE FilePath = @FilePath;", _connection);
				del.Parameters.AddWithValue("@FilePath", filePath);
				del.ExecuteNonQuery();
				return;
			}

			using var cmd = new SqliteCommand(@"
				INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint)
				VALUES (@FilePath, @PositionMs, @DurationMs, @UpdatedUtc, @Fp)
				ON CONFLICT(FilePath) DO UPDATE SET
					PositionMs = excluded.PositionMs,
					DurationMs = excluded.DurationMs,
					UpdatedUtc = excluded.UpdatedUtc,
					ContentFingerprint = CASE
						WHEN excluded.ContentFingerprint != '' THEN excluded.ContentFingerprint
						ELSE PlaybackPositions.ContentFingerprint
					END;", _connection);
			cmd.Parameters.AddWithValue("@FilePath", filePath);
			cmd.Parameters.AddWithValue("@PositionMs", effectivePos);
			cmd.Parameters.AddWithValue("@DurationMs", Math.Max(0L, durationMs));
			cmd.Parameters.AddWithValue("@UpdatedUtc", DateTime.UtcNow.ToString("O"));
			cmd.Parameters.AddWithValue("@Fp", NormalizeFingerprint(contentFingerprint));
			cmd.ExecuteNonQuery();
		}

		public Task<int> ClearAllPlaybackPositionsAsync() =>
			RunLockedAsync("ClearAllPlaybackPositions", 0, conn =>
			{
				using var cmd = new SqliteCommand("DELETE FROM PlaybackPositions;", conn);
				return cmd.ExecuteNonQuery();
			}, CorruptionHandling.Recover);

		// ----------------------------------------------------------------
		// Persistent Per-File Bookmarks (schema v6+)
		// ----------------------------------------------------------------

		public Task<List<VideoBookmark>> GetBookmarksAsync(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult(new List<VideoBookmark>());
			return RunLockedAsync("GetBookmarks", new List<VideoBookmark>(), conn =>
			{
				var list = new List<VideoBookmark>();
				using var cmd = new SqliteCommand(
					"SELECT Id, FilePath, Name, PositionMs, CreatedUtc FROM Bookmarks WHERE FilePath = @FilePath ORDER BY PositionMs ASC, Id ASC;",
					conn);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					list.Add(new VideoBookmark(
						reader.GetInt64(0),
						reader.GetString(1),
						reader.GetString(2),
						reader.GetInt64(3),
						reader.GetString(4)));
				}
				return list;
			}, CorruptionHandling.Recover);
		}

		public Task<VideoBookmark?> AddBookmarkAsync(string filePath, string? name, long positionMs, string? contentFingerprint = null)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult<VideoBookmark?>(null);
			long clampedPos = Math.Max(0L, positionMs);
			string cleanName = BookmarkHelper.SanitizeName(name, clampedPos);
			string now = DateTime.UtcNow.ToString("O");
			string fp = NormalizeFingerprint(contentFingerprint);
			return RunLockedAsync<VideoBookmark?>("AddBookmark", null, conn =>
			{
				using var cmd = new SqliteCommand(
					"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@FilePath, @Name, @PositionMs, @CreatedUtc, @Fp); SELECT last_insert_rowid();",
					conn);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				cmd.Parameters.AddWithValue("@Name", cleanName);
				cmd.Parameters.AddWithValue("@PositionMs", clampedPos);
				cmd.Parameters.AddWithValue("@CreatedUtc", now);
				cmd.Parameters.AddWithValue("@Fp", fp);
				long id = Convert.ToInt64(cmd.ExecuteScalar());
				return new VideoBookmark(id, filePath, cleanName, clampedPos, now);
			}, CorruptionHandling.Recover);
		}

		/// <summary>
		/// Re-keys empty or legacy <c>v1:</c> <c>ContentFingerprint</c> values on rows for <paramref name="filePath"/>
		/// to <paramref name="contentFingerprint"/> and, when <paramref name="filePath"/> has no playback position or
		/// bookmarks yet, reattaches (moves) rows when a previous path sharing <paramref name="contentFingerprint"/>
		/// (or <paramref name="legacyFingerprint"/>) no longer exists on disk, or copies rows from the most recent
		/// existing path when all matching paths still exist so a copied file never steals the original's rows.
		/// </summary>
		public Task<bool> ReattachByFingerprintAsync(string filePath, string? contentFingerprint, string? legacyFingerprint = null)
		{
			string fp = NormalizeFingerprint(contentFingerprint);
			string legacyFp = NormalizeFingerprint(legacyFingerprint);
			if (string.IsNullOrWhiteSpace(filePath) || fp.Length == 0) return Task.FromResult(false);
			return RunLockedAsync("ReattachByFingerprint", false, conn =>
			{
				using var txn = conn.BeginTransaction();
				using (var backfill = new SqliteCommand(@"
					UPDATE PlaybackPositions SET ContentFingerprint = @Fp WHERE FilePath = @Path AND ContentFingerprint <> @Fp;
					UPDATE Bookmarks SET ContentFingerprint = @Fp WHERE FilePath = @Path AND ContentFingerprint <> @Fp;", conn, txn))
				{
					backfill.Parameters.AddWithValue("@Fp", fp);
					backfill.Parameters.AddWithValue("@Path", filePath);
					backfill.ExecuteNonQuery();
				}

				bool reattached = ReattachMissingRows(conn, txn, isBookmarks: false, filePath, matchFp: fp, targetFp: fp);
				if (ReattachMissingRows(conn, txn, isBookmarks: true, filePath, matchFp: fp, targetFp: fp))
				{
					reattached = true;
				}
				if (ClaimParkedFingerprintBookmarks(conn, txn, filePath, matchFp: fp, targetFp: fp))
				{
					reattached = true;
				}

				if (legacyFp.Length > 0 && !string.Equals(legacyFp, fp, StringComparison.Ordinal))
				{
					if (ReattachMissingRows(conn, txn, isBookmarks: false, filePath, matchFp: legacyFp, targetFp: fp))
					{
						reattached = true;
					}
					if (ReattachMissingRows(conn, txn, isBookmarks: true, filePath, matchFp: legacyFp, targetFp: fp))
					{
						reattached = true;
					}
					if (ClaimParkedFingerprintBookmarks(conn, txn, filePath, matchFp: legacyFp, targetFp: fp))
					{
						reattached = true;
					}
				}
				txn.Commit();
				return reattached;
			}, CorruptionHandling.Recover);
		}

		private static bool ClaimParkedFingerprintBookmarks(SqliteConnection conn, SqliteTransaction txn, string newPath, string matchFp, string targetFp)
		{
			string parkedPath = $"fingerprint:{matchFp}";
			int changed;
			using (var insertCmd = new SqliteCommand(@"
				INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint)
				SELECT @NewPath, p.Name, p.PositionMs, p.CreatedUtc, @TargetFp
				FROM Bookmarks p
				WHERE p.FilePath = @ParkedPath AND p.ContentFingerprint = @MatchFp
				  AND NOT EXISTS (
					SELECT 1 FROM Bookmarks e
					WHERE e.FilePath = @NewPath AND e.PositionMs = p.PositionMs AND e.Name = p.Name
				  );", conn, txn))
			{
				insertCmd.Parameters.AddWithValue("@NewPath", newPath);
				insertCmd.Parameters.AddWithValue("@ParkedPath", parkedPath);
				insertCmd.Parameters.AddWithValue("@MatchFp", matchFp);
				insertCmd.Parameters.AddWithValue("@TargetFp", targetFp);
				changed = insertCmd.ExecuteNonQuery();
			}
			using (var deleteCmd = new SqliteCommand(
				"DELETE FROM Bookmarks WHERE FilePath = @ParkedPath AND ContentFingerprint = @MatchFp;", conn, txn))
			{
				deleteCmd.Parameters.AddWithValue("@ParkedPath", parkedPath);
				deleteCmd.Parameters.AddWithValue("@MatchFp", matchFp);
				if (deleteCmd.ExecuteNonQuery() > 0) changed = Math.Max(changed, 1);
			}
			return changed > 0;
		}

		private static string NormalizeFingerprint(string? contentFingerprint) =>
			string.IsNullOrWhiteSpace(contentFingerprint) ? string.Empty : contentFingerprint.Trim();

		private static bool ReattachMissingRows(SqliteConnection conn, SqliteTransaction txn, bool isBookmarks, string newPath, string matchFp, string targetFp)
		{
			string existsSql = isBookmarks
				? "SELECT 1 FROM Bookmarks WHERE FilePath = @Path LIMIT 1;"
				: "SELECT 1 FROM PlaybackPositions WHERE FilePath = @Path LIMIT 1;";
			using (var existsCmd = new SqliteCommand(existsSql, conn, txn))
			{
				existsCmd.Parameters.AddWithValue("@Path", newPath);
				if (existsCmd.ExecuteScalar() != null) return false;
			}

			string findSql = isBookmarks
				? "SELECT FilePath FROM Bookmarks WHERE ContentFingerprint = @MatchFp AND FilePath <> '' AND FilePath NOT LIKE 'fingerprint:%' GROUP BY FilePath ORDER BY MAX(Id) DESC;"
				: "SELECT FilePath FROM PlaybackPositions WHERE ContentFingerprint = @MatchFp AND FilePath <> '' ORDER BY UpdatedUtc DESC;";
			string? mostRecentExisting = null;
			string? missingPath = null;
			using (var findCmd = new SqliteCommand(findSql, conn, txn))
			{
				findCmd.Parameters.AddWithValue("@MatchFp", matchFp);
				using var reader = findCmd.ExecuteReader();
				while (reader.Read())
				{
					var candidate = reader.GetString(0);
					if (!PathValidator.TryGetLocalFilePath(candidate, out var localCandidate) || !File.Exists(localCandidate))
					{
						missingPath = candidate;
						break;
					}
					mostRecentExisting ??= candidate;
				}
			}

			string? sourcePath = missingPath ?? mostRecentExisting;
			if (sourcePath == null) return false;

			bool moveRows = missingPath != null;
			string sql = (isBookmarks, moveRows) switch
			{
				(true, true) => "UPDATE Bookmarks SET FilePath = @NewPath, ContentFingerprint = @TargetFp WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;",
				(false, true) => "UPDATE PlaybackPositions SET FilePath = @NewPath, ContentFingerprint = @TargetFp WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;",
				(true, false) => "INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) SELECT @NewPath, Name, PositionMs, CreatedUtc, @TargetFp FROM Bookmarks WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp ORDER BY Id ASC;",
				(false, false) => "INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) SELECT @NewPath, PositionMs, DurationMs, UpdatedUtc, @TargetFp FROM PlaybackPositions WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;"
			};

			using var applyCmd = new SqliteCommand(sql, conn, txn);
			applyCmd.Parameters.AddWithValue("@NewPath", newPath);
			applyCmd.Parameters.AddWithValue("@OldPath", sourcePath);
			applyCmd.Parameters.AddWithValue("@MatchFp", matchFp);
			applyCmd.Parameters.AddWithValue("@TargetFp", targetFp);
			return applyCmd.ExecuteNonQuery() > 0;
		}

		internal readonly record struct BookmarkImportItem(
			string FilePath,
			string? ContentFingerprint,
			IReadOnlyList<PlaylistBookmarkEntry> Bookmarks);

		internal Task<Dictionary<string, PlaylistFileBookmarks>> GetBookmarksForFilesAsync(IEnumerable<string> filePaths)
		{
			var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var p in filePaths)
			{
				if (!string.IsNullOrWhiteSpace(p)) uniquePaths.Add(p);
			}
			if (uniquePaths.Count == 0)
			{
				return Task.FromResult(new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase));
			}

			return RunLockedAsync("GetBookmarksForFiles", new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase), conn =>
			{
				var result = new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase);
				using var cmd = new SqliteCommand(
					"SELECT Name, PositionMs, CreatedUtc, ContentFingerprint FROM Bookmarks WHERE FilePath = @FilePath ORDER BY PositionMs ASC, Id ASC;",
					conn);
				var pathParam = cmd.Parameters.Add("@FilePath", SqliteType.Text);
				foreach (var path in uniquePaths)
				{
					pathParam.Value = path;
					using var reader = cmd.ExecuteReader();
					PlaylistFileBookmarks? group = null;
					while (reader.Read())
					{
						group ??= new PlaylistFileBookmarks();
						var fp = NormalizeFingerprint(ReadStringOrEmpty(reader, 3));
						if (group.ContentFingerprint.Length == 0 && fp.Length > 0)
						{
							group.ContentFingerprint = fp;
						}
						group.Bookmarks.Add(new PlaylistBookmarkEntry
						{
							Name = reader.GetString(0),
							PositionMs = reader.GetInt64(1),
							CreatedUtc = ReadNonEmptyStringOrNull(reader, 2)
						});
					}
					if (group != null)
					{
						result[path] = group;
					}
				}
				return result;
			}, CorruptionHandling.Recover);
		}

		internal async Task<int> ImportBookmarksAsync(IEnumerable<BookmarkImportItem> items)
		{
			var prepared = new List<(string FilePath, string ExportedFp, string LocalFp, string LocalV1Fp, IReadOnlyList<PlaylistBookmarkEntry> Bookmarks)>();
			foreach (var item in items)
			{
				if (string.IsNullOrWhiteSpace(item.FilePath) || item.Bookmarks == null || item.Bookmarks.Count == 0)
				{
					continue;
				}
				prepared.Add((item.FilePath, NormalizeFingerprint(item.ContentFingerprint), string.Empty, string.Empty, item.Bookmarks));
			}
			if (prepared.Count == 0) return 0;

			// Compute local file fingerprints off the database lock.
			await Task.Run(() =>
			{
				for (int i = 0; i < prepared.Count; i++)
				{
					var entry = prepared[i];
					if (PathValidator.TryGetLocalFilePath(entry.FilePath, out var localPath) && File.Exists(localPath))
					{
						var (localCurrent, localLegacy) = ContentFingerprintHelper.ComputeFingerprintsForFile(localPath);
						prepared[i] = (entry.FilePath, entry.ExportedFp, NormalizeFingerprint(localCurrent), NormalizeFingerprint(localLegacy), entry.Bookmarks);
					}
				}
			}).ConfigureAwait(false);

			return await RunLockedAsync("ImportBookmarks", 0, conn =>
			{
				int inserted = 0;
				using var txn = conn.BeginTransaction();
				using var findExistingPathCmd = new SqliteCommand(
					"SELECT FilePath FROM Bookmarks WHERE ContentFingerprint = @Fp AND FilePath <> '' AND FilePath NOT LIKE 'fingerprint:%' GROUP BY FilePath ORDER BY MAX(Id) DESC;",
					conn,
					txn);
				var findFpParam = findExistingPathCmd.Parameters.Add("@Fp", SqliteType.Text);

				using var dupCmd = new SqliteCommand(
					"SELECT Id, ContentFingerprint FROM Bookmarks WHERE FilePath = @FilePath AND PositionMs = @PositionMs AND Name = @Name LIMIT 1;",
					conn,
					txn);
				var dupPathParam = dupCmd.Parameters.Add("@FilePath", SqliteType.Text);
				var dupPosParam = dupCmd.Parameters.Add("@PositionMs", SqliteType.Integer);
				var dupNameParam = dupCmd.Parameters.Add("@Name", SqliteType.Text);

				using var backfillCmd = new SqliteCommand(
					"UPDATE Bookmarks SET ContentFingerprint = @Fp WHERE Id = @Id;",
					conn,
					txn);
				var bfFpParam = backfillCmd.Parameters.Add("@Fp", SqliteType.Text);
				var bfIdParam = backfillCmd.Parameters.Add("@Id", SqliteType.Integer);

				using var insertCmd = new SqliteCommand(
					"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@FilePath, @Name, @PositionMs, @CreatedUtc, @Fp);",
					conn,
					txn);
				var insPathParam = insertCmd.Parameters.Add("@FilePath", SqliteType.Text);
				var insNameParam = insertCmd.Parameters.Add("@Name", SqliteType.Text);
				var insPosParam = insertCmd.Parameters.Add("@PositionMs", SqliteType.Integer);
				var insCreatedParam = insertCmd.Parameters.Add("@CreatedUtc", SqliteType.Text);
				var insFpParam = insertCmd.Parameters.Add("@Fp", SqliteType.Text);

				foreach (var entry in prepared)
				{
					string targetPath;
					string effectiveFp;
					bool fpMatches = entry.ExportedFp.Length == 0 || entry.LocalFp.Length == 0 ||
						string.Equals(entry.ExportedFp, entry.LocalFp, StringComparison.Ordinal) ||
						(entry.LocalV1Fp.Length > 0 &&
						 string.Equals(entry.ExportedFp, entry.LocalV1Fp, StringComparison.Ordinal));
					if (!fpMatches)
					{
						// Content at FilePath no longer matches exported fingerprint; park under fingerprint key
						// so the actual file claims these bookmarks via ReattachByFingerprintAsync when opened.
						effectiveFp = entry.ExportedFp;
						targetPath = $"fingerprint:{effectiveFp}";
					}
					else
					{
						effectiveFp = entry.LocalFp.Length > 0 ? entry.LocalFp : entry.ExportedFp;
						targetPath = entry.FilePath;
						if (entry.LocalFp.Length == 0 && effectiveFp.Length > 0)
						{
							findFpParam.Value = effectiveFp;
							using var fpReader = findExistingPathCmd.ExecuteReader();
							while (fpReader.Read())
							{
								var candidate = fpReader.GetString(0);
								if (PathValidator.TryGetLocalFilePath(candidate, out var localCandidate) && File.Exists(localCandidate))
								{
									targetPath = candidate;
									break;
								}
							}
						}
					}

					foreach (var bm in entry.Bookmarks)
					{
						if (bm == null) continue;
						long clampedPos = Math.Clamp(bm.PositionMs, 0L, VideoFileInfo.MaxSafeDurationMs);
						string cleanName = BookmarkHelper.SanitizeName(bm.Name, clampedPos);
						string created = string.IsNullOrWhiteSpace(bm.CreatedUtc)
							? DateTime.UtcNow.ToString("O")
							: bm.CreatedUtc.Trim();

						dupPathParam.Value = targetPath;
						dupPosParam.Value = clampedPos;
						dupNameParam.Value = cleanName;
						long? existingId = null;
						string existingFp = string.Empty;
						using (var dupReader = dupCmd.ExecuteReader())
						{
							if (dupReader.Read())
							{
								existingId = dupReader.GetInt64(0);
								existingFp = NormalizeFingerprint(ReadStringOrEmpty(dupReader, 1));
							}
						}

						if (existingId.HasValue)
						{
							bool canBackfillOrUpgrade = effectiveFp.Length > 0 &&
								(existingFp.Length == 0 ||
								 (entry.LocalFp.Length > 0 &&
								  existingFp.StartsWith("v1:", StringComparison.Ordinal) &&
								  effectiveFp.StartsWith("v2:", StringComparison.Ordinal)));
							if (canBackfillOrUpgrade)
							{
								bfFpParam.Value = effectiveFp;
								bfIdParam.Value = existingId.Value;
								backfillCmd.ExecuteNonQuery();
							}
							continue;
						}

						insPathParam.Value = targetPath;
						insNameParam.Value = cleanName;
						insPosParam.Value = clampedPos;
						insCreatedParam.Value = created;
						insFpParam.Value = effectiveFp;
						insertCmd.ExecuteNonQuery();
						inserted++;
					}
				}
				txn.Commit();
				return inserted;
			}, CorruptionHandling.Recover).ConfigureAwait(false);
		}

		public Task<bool> RenameBookmarkAsync(long bookmarkId, string? newName)
		{
			var cleanName = BookmarkHelper.SanitizeOptionalName(newName);
			if (bookmarkId <= 0 || string.IsNullOrEmpty(cleanName)) return Task.FromResult(false);
			return RunLockedAsync("RenameBookmark", false, conn =>
			{
				using var cmd = new SqliteCommand("UPDATE Bookmarks SET Name = @Name WHERE Id = @Id;", conn);
				cmd.Parameters.AddWithValue("@Name", cleanName);
				cmd.Parameters.AddWithValue("@Id", bookmarkId);
				return cmd.ExecuteNonQuery() > 0;
			}, CorruptionHandling.Recover);
		}

		public Task<bool> DeleteBookmarkAsync(long bookmarkId)
		{
			if (bookmarkId <= 0) return Task.FromResult(false);
			return RunLockedAsync("DeleteBookmark", false, conn =>
			{
				using var cmd = new SqliteCommand("DELETE FROM Bookmarks WHERE Id = @Id;", conn);
				cmd.Parameters.AddWithValue("@Id", bookmarkId);
				return cmd.ExecuteNonQuery() > 0;
			}, CorruptionHandling.Recover);
		}

		public Task<int> ClearAllBookmarksAsync() =>
			RunLockedAsync("ClearAllBookmarks", 0, conn =>
			{
				using var cmd = new SqliteCommand("DELETE FROM Bookmarks;", conn);
				return cmd.ExecuteNonQuery();
			}, CorruptionHandling.Recover);

		// ----------------------------------------------------------------
		// Persistent Face Subjects (per-video scoped by default; opt-in cross-video linking)
		// ----------------------------------------------------------------

		/// <summary>
		/// Persists clustered subjects for <paramref name="filePath"/>, re-matching embeddings against prior
		/// user-named or merged subjects (and, when <paramref name="linkAcrossVideos"/> is true, against
		/// subjects from other scanned videos) so user corrections survive re-scans.
		/// </summary>
		public Task<IReadOnlyList<ClassifiedFaceSubject>> ResolveAndSaveVideoSubjectsAsync(
			string filePath,
			IReadOnlyList<ClassifiedFaceSubject> subjects,
			bool linkAcrossVideos)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult(subjects);
			return RunLockedAsync("ResolveAndSaveVideoSubjects", subjects, conn =>
			{
				var now = DateTime.UtcNow.ToString("O");
				using var txn = conn.BeginTransaction();
				var allSubjects = LoadAllFaceSubjectsCore(txn);
				var priorVideoRows = LoadVideoFaceSubjectsCore(filePath, txn);
				var priorVideoKeys = new HashSet<string>(priorVideoRows.Select(r => r.SubjectKey), StringComparer.OrdinalIgnoreCase);
				var priorVideoSamplesByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				foreach (var prior in priorVideoRows)
				{
					var canonical = FaceSubjectRegistry.ResolveCanonicalKey(prior.SubjectKey, allSubjects);
					priorVideoSamplesByKey.TryGetValue(canonical, out var sum);
					priorVideoSamplesByKey[canonical] = sum + Math.Max(1, prior.AppearanceCount);
				}

				var resolved = new List<ClassifiedFaceSubject>(subjects.Count);
				var usedCanonicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

				// 1. Greedy optimal one-to-one same-video matching by embedding similarity (preserves names & merges without stealing).
				var sameVideoMatches = new Dictionary<int, string>();
				if (priorVideoRows.Count > 0 && subjects.Count > 0)
				{
					var candidates = new List<(int SubjIdx, string CanonicalKey, float Sim)>();
					for (int i = 0; i < subjects.Count; i++)
					{
						var subj = subjects[i];
						if (subj.CentroidEmbedding.Length == 0) continue;
						foreach (var prior in priorVideoRows)
						{
							if (prior.Embedding.Length != subj.CentroidEmbedding.Length) continue;
							float sim = FaceSubjectClusterer.CosineSimilarity(subj.CentroidEmbedding, prior.Embedding);
							if (sim >= FaceSubjectRegistry.SameVideoRelinkCosineThreshold)
							{
								var canonical = FaceSubjectRegistry.ResolveCanonicalKey(prior.SubjectKey, allSubjects);
								candidates.Add((i, canonical, sim));
							}
						}
					}
					candidates.Sort((a, b) => b.Sim.CompareTo(a.Sim));
					foreach (var cand in candidates)
					{
						if (sameVideoMatches.ContainsKey(cand.SubjIdx)) continue;
						if (!usedCanonicalKeys.Add(cand.CanonicalKey)) continue;
						sameVideoMatches[cand.SubjIdx] = cand.CanonicalKey;
					}

					// 1b. D-10 cross-model upgrade migration (e.g. 512-d ArcFace -> 128-d SFace):
					// When a video's prior user-edited subjects have a different embedding dimension than the new
					// recognizer, preserve user-assigned names by deterministic 1-to-1 rank match (LocalSubjectId asc)
					// and migrate their stored embedding to the new model's dimension.
					var unmatchedLegacyUserEdited = priorVideoRows
						.OrderBy(r => r.LocalSubjectId)
						.Select(r => (Prior: r, Canonical: FaceSubjectRegistry.ResolveCanonicalKey(r.SubjectKey, allSubjects)))
						.Where(x =>
							!usedCanonicalKeys.Contains(x.Canonical) &&
							allSubjects.TryGetValue(x.Canonical, out var rec) &&
							(rec.IsUserEdited || !string.IsNullOrWhiteSpace(rec.DisplayName)))
						.ToList();

					if (unmatchedLegacyUserEdited.Count > 0)
					{
						var unmatchedNewIndices = Enumerable.Range(0, subjects.Count)
							.Where(idx => !sameVideoMatches.ContainsKey(idx) && subjects[idx].CentroidEmbedding.Length > 0)
							.OrderBy(idx => subjects[idx].SubjectId)
							.ToList();

						int newCursor = 0;
						foreach (var legacy in unmatchedLegacyUserEdited)
						{
							while (newCursor < unmatchedNewIndices.Count)
							{
								int idx = unmatchedNewIndices[newCursor++];
								if (legacy.Prior.Embedding.Length > 0 &&
									legacy.Prior.Embedding.Length != subjects[idx].CentroidEmbedding.Length &&
									usedCanonicalKeys.Add(legacy.Canonical))
								{
									sameVideoMatches[idx] = legacy.Canonical;
									break;
								}
							}
						}
					}
				}

				for (int i = 0; i < subjects.Count; i++)
				{
					var subj = subjects[i];
					bool matchedSameVideo = sameVideoMatches.TryGetValue(i, out var matchedKey);

					// 2. If opted in to cross-video linking, try matching against active canonical subjects in the registry.
					if (matchedKey == null && linkAcrossVideos && subj.CentroidEmbedding.Length > 0)
					{
						float bestScore = FaceSubjectRegistry.CrossVideoLinkCosineThreshold;
						foreach (var kvp in allSubjects)
						{
							var rec = kvp.Value;
							if (!string.IsNullOrWhiteSpace(rec.MergedIntoKey)) continue;
							if (usedCanonicalKeys.Contains(rec.SubjectKey)) continue;
							if (rec.Embedding.Length != subj.CentroidEmbedding.Length) continue;
							float sim = FaceSubjectClusterer.CosineSimilarity(subj.CentroidEmbedding, rec.Embedding);
							if (sim < FaceSubjectRegistry.CrossVideoLinkCosineThreshold) continue;
							float editedBonus = (rec.IsUserEdited || !string.IsNullOrWhiteSpace(rec.DisplayName)) ? 0.03f : 0f;
							float score = sim + editedBonus;
							if (score >= bestScore)
							{
								bestScore = score;
								matchedKey = rec.SubjectKey;
							}
						}
						if (matchedKey != null)
						{
							usedCanonicalKeys.Add(matchedKey);
						}
					}

					// 3. Unmatched subject: NEVER reuse an existing vid:<hash>:<n> record from another identity.
					if (string.IsNullOrWhiteSpace(matchedKey))
					{
						var ordinalKey = FaceSubjectRegistry.CreateVideoScopedKey(filePath, subj.SubjectId);
						if (!allSubjects.ContainsKey(ordinalKey) && !usedCanonicalKeys.Contains(ordinalKey))
						{
							matchedKey = ordinalKey;
						}
						else
						{
							do
							{
								matchedKey = FaceSubjectRegistry.CreateUniqueVideoScopedKey(filePath);
							}
							while (allSubjects.ContainsKey(matchedKey) || usedCanonicalKeys.Contains(matchedKey));
						}
						usedCanonicalKeys.Add(matchedKey);
					}

					allSubjects.TryGetValue(matchedKey, out var existing);

					string displayName = existing != null && !string.IsNullOrWhiteSpace(existing.DisplayName)
						? existing.DisplayName
						: FaceScanMetadata.SanitizeDisplayName(subj.DisplayName);

					int newSamples = Math.Max(1, subj.AppearanceCount);
					int priorSamplesThisVideo = matchedSameVideo && priorVideoSamplesByKey.TryGetValue(matchedKey, out var pCount)
						? pCount
						: 0;
					int otherVideoSamples = existing != null
						? Math.Max(0, existing.SampleCount - priorSamplesThisVideo)
						: 0;

					float[] updatedEmbedding;
					int updatedSamples;
					if (existing != null && existing.Embedding.Length == subj.CentroidEmbedding.Length && otherVideoSamples > 0)
					{
						updatedEmbedding = FaceSubjectRegistry.BlendEmbeddings(existing.Embedding, otherVideoSamples, subj.CentroidEmbedding, newSamples);
						updatedSamples = otherVideoSamples + newSamples;
					}
					else
					{
						// Single-video subject (new or re-scanned): replace embedding cleanly and never inflate SampleCount.
						updatedEmbedding = subj.CentroidEmbedding;
						updatedSamples = newSamples;
					}
					string attrSummary = BuildAttributesSummary(subj);

					UpsertFaceSubjectCore(
						txn,
						matchedKey,
						displayName,
						updatedEmbedding,
						updatedSamples,
						isUserEdited: existing?.IsUserEdited ?? false,
						attrSummary,
						now);

					allSubjects[matchedKey] = new StoredFaceSubject
					{
						SubjectKey = matchedKey,
						DisplayName = displayName,
						Embedding = updatedEmbedding,
						SampleCount = updatedSamples,
						IsUserEdited = existing?.IsUserEdited ?? false,
						AttributesSummary = attrSummary
					};

					resolved.Add(new ClassifiedFaceSubject
					{
						SubjectId = subj.SubjectId,
						SubjectKey = matchedKey,
						DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName,
						AppearanceCount = subj.AppearanceCount,
						ScreenTimeMs = subj.ScreenTimeMs,
						FirstSeenMs = subj.FirstSeenMs,
						LastSeenMs = subj.LastSeenMs,
						AverageConfidence = subj.AverageConfidence,
						AverageQuality = subj.AverageQuality,
						CentroidEmbedding = subj.CentroidEmbedding,
						EstimatedAge = subj.EstimatedAge,
						AgeMin = subj.AgeMin,
						AgeMax = subj.AgeMax,
						AgeBucket = subj.AgeBucket,
						AgeConfidence = subj.AgeConfidence,
						AgeUncertain = subj.AgeUncertain,
						Gender = subj.Gender,
						GenderConfidence = subj.GenderConfidence,
						GenderUncertain = subj.GenderUncertain,
						Race = subj.Race,
						RaceConfidence = subj.RaceConfidence,
						RaceUncertain = subj.RaceUncertain
					});
				}

				// Replace this video's VideoFaceSubjects links cleanly with structured attribute columns.
				using (var del = new SqliteCommand("DELETE FROM VideoFaceSubjects WHERE FilePath = @FilePath;", _connection, txn))
				{
					del.Parameters.AddWithValue("@FilePath", filePath);
					del.ExecuteNonQuery();
				}

				const string insertVfs = @"
					INSERT INTO VideoFaceSubjects (
						FilePath, LocalSubjectId, SubjectKey, DisplayName, EmbeddingBlob,
						AppearanceCount, ScreenTimeMs, FirstSeenMs, LastSeenMs,
						EstimatedAge, AgeMin, AgeMax, AgeBucket, AgeConfidence, AgeUncertain,
						Gender, GenderConfidence, GenderUncertain,
						Race, RaceConfidence, RaceUncertain)
					VALUES (
						@FilePath, @LocalSubjectId, @SubjectKey, @DisplayName, @EmbeddingBlob,
						@AppearanceCount, @ScreenTimeMs, @FirstSeenMs, @LastSeenMs,
						@EstimatedAge, @AgeMin, @AgeMax, @AgeBucket, @AgeConfidence, @AgeUncertain,
						@Gender, @GenderConfidence, @GenderUncertain,
						@Race, @RaceConfidence, @RaceUncertain);";
				using (var ins = new SqliteCommand(insertVfs, _connection, txn))
				{
					var pPath = ins.Parameters.Add("@FilePath", SqliteType.Text);
					var pLocal = ins.Parameters.Add("@LocalSubjectId", SqliteType.Integer);
					var pKey = ins.Parameters.Add("@SubjectKey", SqliteType.Text);
					var pName = ins.Parameters.Add("@DisplayName", SqliteType.Text);
					var pBlob = ins.Parameters.Add("@EmbeddingBlob", SqliteType.Blob);
					var pCount = ins.Parameters.Add("@AppearanceCount", SqliteType.Integer);
					var pScreen = ins.Parameters.Add("@ScreenTimeMs", SqliteType.Integer);
					var pFirst = ins.Parameters.Add("@FirstSeenMs", SqliteType.Integer);
					var pLast = ins.Parameters.Add("@LastSeenMs", SqliteType.Integer);
					var pEstAge = ins.Parameters.Add("@EstimatedAge", SqliteType.Integer);
					var pAgeMin = ins.Parameters.Add("@AgeMin", SqliteType.Integer);
					var pAgeMax = ins.Parameters.Add("@AgeMax", SqliteType.Integer);
					var pAgeBucket = ins.Parameters.Add("@AgeBucket", SqliteType.Text);
					var pAgeConf = ins.Parameters.Add("@AgeConfidence", SqliteType.Real);
					var pAgeUnc = ins.Parameters.Add("@AgeUncertain", SqliteType.Integer);
					var pGender = ins.Parameters.Add("@Gender", SqliteType.Text);
					var pGenderConf = ins.Parameters.Add("@GenderConfidence", SqliteType.Real);
					var pGenderUnc = ins.Parameters.Add("@GenderUncertain", SqliteType.Integer);
					var pRace = ins.Parameters.Add("@Race", SqliteType.Text);
					var pRaceConf = ins.Parameters.Add("@RaceConfidence", SqliteType.Real);
					var pRaceUnc = ins.Parameters.Add("@RaceUncertain", SqliteType.Integer);

					foreach (var r in resolved)
					{
						pPath.Value = filePath;
						pLocal.Value = r.SubjectId;
						pKey.Value = r.SubjectKey;
						pName.Value = r.DisplayName ?? string.Empty;
						pBlob.Value = FaceSubjectRegistry.SerializeEmbedding(r.CentroidEmbedding);
						pCount.Value = r.AppearanceCount;
						pScreen.Value = r.ScreenTimeMs;
						pFirst.Value = r.FirstSeenMs;
						pLast.Value = r.LastSeenMs;
						pEstAge.Value = r.EstimatedAge.HasValue ? r.EstimatedAge.Value : DBNull.Value;
						pAgeMin.Value = r.AgeMin.HasValue ? r.AgeMin.Value : DBNull.Value;
						pAgeMax.Value = r.AgeMax.HasValue ? r.AgeMax.Value : DBNull.Value;
						pAgeBucket.Value = r.AgeBucket ?? string.Empty;
						pAgeConf.Value = r.AgeConfidence;
						pAgeUnc.Value = r.AgeUncertain ? 1 : 0;
						pGender.Value = r.Gender ?? string.Empty;
						pGenderConf.Value = r.GenderConfidence;
						pGenderUnc.Value = r.GenderUncertain ? 1 : 0;
						pRace.Value = r.Race ?? string.Empty;
						pRaceConf.Value = r.RaceConfidence;
						pRaceUnc.Value = r.RaceUncertain ? 1 : 0;
						ins.ExecuteNonQuery();
					}
				}

				// Prune unlinked, un-named prior records for this video.
				PruneOrphanedFaceSubjectsCore(txn, candidateKeys: priorVideoKeys);

				txn.Commit();
				return (IReadOnlyList<ClassifiedFaceSubject>)resolved;
			});
		}

		/// <summary>Returns the current linked face subjects for one video file.</summary>
		public Task<List<VideoFaceSubjectRecord>> GetVideoFaceSubjectsAsync(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult(new List<VideoFaceSubjectRecord>());
			return RunLockedAsync("GetVideoFaceSubjects", new List<VideoFaceSubjectRecord>(), _ =>
				LoadVideoFaceSubjectsCore(filePath, txn: null));
		}

		/// <summary>Returns all active (non-merged) face subjects aggregated with video counts and screen time.</summary>
		public Task<List<StoredFaceSubject>> GetAllFaceSubjectsAsync() =>
			RunLockedAsync("GetAllFaceSubjects", new List<StoredFaceSubject>(), conn =>
			{
				var list = new List<StoredFaceSubject>();
				const string sql = @"
					SELECT fs.SubjectKey, fs.DisplayName, fs.MergedIntoKey, fs.EmbeddingBlob, fs.SampleCount,
						fs.IsUserEdited, fs.AttributesSummary,
						COUNT(DISTINCT vfs.FilePath) AS VideoCount,
						COALESCE(SUM(vfs.AppearanceCount), 0) AS TotalAppearances,
						COALESCE(SUM(vfs.ScreenTimeMs), 0) AS TotalScreenTimeMs,
						COALESCE(MIN(vfs.FilePath), '') AS SamplePath
					FROM FaceSubjects fs
					LEFT JOIN VideoFaceSubjects vfs ON vfs.SubjectKey = fs.SubjectKey
					WHERE fs.MergedIntoKey IS NULL OR fs.MergedIntoKey = ''
					GROUP BY fs.SubjectKey
					ORDER BY TotalScreenTimeMs DESC, TotalAppearances DESC, fs.SubjectKey ASC;";
				using var cmd = new SqliteCommand(sql, conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					var samplePath = ReadStringOrEmpty(reader, 10);
					list.Add(new StoredFaceSubject
					{
						SubjectKey = reader.GetString(0),
						DisplayName = ReadStringOrEmpty(reader, 1),
						MergedIntoKey = reader.IsDBNull(2) ? null : reader.GetString(2),
						Embedding = ReadEmbeddingOrEmpty(reader, 3),
						SampleCount = reader.GetInt32(4),
						IsUserEdited = reader.GetInt32(5) != 0,
						AttributesSummary = ReadStringOrEmpty(reader, 6),
						VideoCount = reader.GetInt32(7),
						TotalAppearances = reader.GetInt32(8),
						TotalScreenTimeMs = reader.GetInt64(9),
						SampleVideoName = string.IsNullOrWhiteSpace(samplePath) ? string.Empty : Path.GetFileName(samplePath)
					});
				}
				return list;
			});

		/// <summary>Renames a subject and returns all affected video file paths so their cached tags can be updated.</summary>
		public Task<IReadOnlyList<string>> RenameFaceSubjectAsync(string subjectKey, string newDisplayName)
		{
			if (string.IsNullOrWhiteSpace(subjectKey)) return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
			return RunLockedAsync<IReadOnlyList<string>>("RenameFaceSubject", Array.Empty<string>(), conn =>
			{
				var trimmed = FaceScanMetadata.SanitizeDisplayName(newDisplayName);
				var now = DateTime.UtcNow.ToString("O");
				using var txn = conn.BeginTransaction();

				using (var cmd = new SqliteCommand(
					"UPDATE FaceSubjects SET DisplayName = @Name, IsUserEdited = 1, UpdatedUtc = @Now WHERE SubjectKey = @Key;",
					conn, txn))
				{
					cmd.Parameters.AddWithValue("@Name", trimmed);
					cmd.Parameters.AddWithValue("@Now", now);
					cmd.Parameters.AddWithValue("@Key", subjectKey);
					cmd.ExecuteNonQuery();
				}

				using (var cmd = new SqliteCommand(
					"UPDATE VideoFaceSubjects SET DisplayName = @Name WHERE SubjectKey = @Key;",
					conn, txn))
				{
					cmd.Parameters.AddWithValue("@Name", trimmed);
					cmd.Parameters.AddWithValue("@Key", subjectKey);
					cmd.ExecuteNonQuery();
				}

				var affected = GetVideoPathsForSubjectKeyCore(subjectKey, txn);
				txn.Commit();
				return affected;
			});
		}

		/// <summary>
		/// Merges one or more <paramref name="sourceSubjectKeys"/> into <paramref name="targetSubjectKey"/>,
		/// blending embeddings, redirecting merge pointers, updating video links, and returning affected video paths.
		/// </summary>
		public Task<IReadOnlyList<string>> MergeFaceSubjectsAsync(
			string targetSubjectKey,
			IReadOnlyList<string> sourceSubjectKeys)
		{
			if (string.IsNullOrWhiteSpace(targetSubjectKey) || sourceSubjectKeys == null || sourceSubjectKeys.Count == 0)
			{
				return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
			}

			return RunLockedAsync<IReadOnlyList<string>>("MergeFaceSubjects", Array.Empty<string>(), conn =>
			{
				var now = DateTime.UtcNow.ToString("O");
				using var txn = conn.BeginTransaction();

				var all = LoadAllFaceSubjectsCore(txn);
				if (!all.TryGetValue(targetSubjectKey, out var target))
				{
					return Array.Empty<string>();
				}

				var canonicalTarget = FaceSubjectRegistry.ResolveCanonicalKey(targetSubjectKey, all);
				target = all[canonicalTarget];
				var blendedEmb = target.Embedding;
				int totalSamples = target.SampleCount;
				string targetName = target.DisplayName;
				var affectedPaths = new HashSet<string>(GetVideoPathsForSubjectKeyCore(canonicalTarget, txn), StringComparer.OrdinalIgnoreCase);

				foreach (var rawSrc in sourceSubjectKeys)
				{
					if (string.IsNullOrWhiteSpace(rawSrc)) continue;
					var srcKey = FaceSubjectRegistry.ResolveCanonicalKey(rawSrc, all);
					if (string.Equals(srcKey, canonicalTarget, StringComparison.OrdinalIgnoreCase)) continue;
					if (!all.TryGetValue(srcKey, out var src)) continue;

					foreach (var p in GetVideoPathsForSubjectKeyCore(srcKey, txn)) affectedPaths.Add(p);

					blendedEmb = FaceSubjectRegistry.BlendEmbeddings(blendedEmb, totalSamples, src.Embedding, src.SampleCount);
					totalSamples += Math.Max(1, src.SampleCount);
					if (string.IsNullOrWhiteSpace(targetName) && !string.IsNullOrWhiteSpace(src.DisplayName))
					{
						targetName = src.DisplayName;
					}

					using (var markMerged = new SqliteCommand(
						"UPDATE FaceSubjects SET MergedIntoKey = @Target, IsUserEdited = 1, UpdatedUtc = @Now WHERE SubjectKey = @Src OR MergedIntoKey = @Src;",
						_connection, txn))
					{
						markMerged.Parameters.AddWithValue("@Target", canonicalTarget);
						markMerged.Parameters.AddWithValue("@Now", now);
						markMerged.Parameters.AddWithValue("@Src", srcKey);
						markMerged.ExecuteNonQuery();
					}

					using (var moveLinks = new SqliteCommand(
						"UPDATE VideoFaceSubjects SET SubjectKey = @Target, DisplayName = @Name WHERE SubjectKey = @Src;",
						_connection, txn))
					{
						moveLinks.Parameters.AddWithValue("@Target", canonicalTarget);
						moveLinks.Parameters.AddWithValue("@Name", targetName);
						moveLinks.Parameters.AddWithValue("@Src", srcKey);
						moveLinks.ExecuteNonQuery();
					}
				}

				UpsertFaceSubjectCore(
					txn,
					canonicalTarget,
					targetName,
					blendedEmb,
					totalSamples,
					isUserEdited: true,
					target.AttributesSummary,
					now);

				txn.Commit();
				return affectedPaths.ToList();
			});
		}

		/// <summary>
		/// Permanently erases all stored face subjects, embeddings, video-subject links, <c>face_*</c> metadata tags,
		/// and quarantined <c>*.corrupt.*</c> copies of the playlist database. Overwrites freed pages via
		/// <c>PRAGMA secure_delete = ON</c>, compacts via <c>VACUUM</c>, and truncates the WAL file.
		/// Throws on database or quarantine-deletion failure so callers never report false success.
		/// </summary>
		public Task<int> ClearAllFaceDataAsync() =>
			RunLockedAsync("ClearAllFaceData", 0, conn =>
			{
				using (var secCmd = new SqliteCommand("PRAGMA secure_delete = ON;", conn))
				{
					secCmd.ExecuteNonQuery();
				}

				int cleanedCount;
				using (var txn = conn.BeginTransaction())
				{
					using (var delVfs = new SqliteCommand("DELETE FROM VideoFaceSubjects;", conn, txn))
					{
						delVfs.ExecuteNonQuery();
					}
					using (var delFs = new SqliteCommand("DELETE FROM FaceSubjects;", conn, txn))
					{
						delFs.ExecuteNonQuery();
					}

					var toClean = new List<(string FilePath, string CleanedMetadata)>();
					using (var sel = new SqliteCommand(
						"SELECT FilePath, Metadata FROM MediaFiles WHERE FaceScanHash != '' OR FaceSubjectsSummary != '' OR Metadata LIKE '%face_%';",
						conn, txn))
					using (var reader = sel.ExecuteReader())
					{
						while (reader.Read())
						{
							var path = ReadStringOrEmpty(reader, 0);
							var rawMeta = ReadStringOrEmpty(reader, 1);
							var cleaned = string.Empty;
							if (!string.IsNullOrWhiteSpace(rawMeta))
							{
								try
								{
									var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(rawMeta);
									if (dict != null)
									{
										FaceScanMetadata.RemoveFaceTags(dict);
										cleaned = dict.Count > 0 ? JsonSerializer.Serialize(dict) : string.Empty;
									}
								}
								catch (JsonException)
								{
									cleaned = string.Empty;
								}
							}
							toClean.Add((path, cleaned));
						}
					}

					using (var upd = new SqliteCommand(
						"UPDATE MediaFiles SET FaceScanHash = '', FaceSubjectsSummary = '', Metadata = @Metadata WHERE FilePath = @FilePath;",
						conn, txn))
					{
						var pMeta = upd.Parameters.Add("@Metadata", SqliteType.Text);
						var pPath = upd.Parameters.Add("@FilePath", SqliteType.Text);
						foreach (var (path, cleaned) in toClean)
						{
							pMeta.Value = cleaned;
							pPath.Value = path;
							upd.ExecuteNonQuery();
						}
					}

					cleanedCount = toClean.Count;
					txn.Commit();
				}

				// Compact and truncate WAL so deleted embeddings and names do not remain in free pages or -wal files.
				// D-9: Verify the wal_checkpoint(TRUNCATE) result row (busy == 0) instead of ignoring silent busy failures.
				using (var vacuum = new SqliteCommand("VACUUM;", conn))
				{
					vacuum.ExecuteNonQuery();
				}
				CheckpointWalTruncateOrThrow(conn);

				DeleteCorruptDatabaseCopies(_dbPath);
				return cleanedCount;
			}, rethrow: true);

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

		private Dictionary<string, StoredFaceSubject> LoadAllFaceSubjectsCore(SqliteTransaction txn)
		{
			var map = new Dictionary<string, StoredFaceSubject>(StringComparer.OrdinalIgnoreCase);
			using var cmd = new SqliteCommand(
				"SELECT SubjectKey, DisplayName, MergedIntoKey, EmbeddingBlob, SampleCount, IsUserEdited, AttributesSummary FROM FaceSubjects;",
				_connection, txn);
			using var reader = cmd.ExecuteReader();
			while (reader.Read())
			{
				var key = reader.GetString(0);
				map[key] = new StoredFaceSubject
				{
					SubjectKey = key,
					DisplayName = ReadStringOrEmpty(reader, 1),
					MergedIntoKey = reader.IsDBNull(2) ? null : reader.GetString(2),
					Embedding = ReadEmbeddingOrEmpty(reader, 3),
					SampleCount = reader.GetInt32(4),
					IsUserEdited = reader.GetInt32(5) != 0,
					AttributesSummary = ReadStringOrEmpty(reader, 6)
				};
			}

			return map;
		}

		private List<VideoFaceSubjectRecord> LoadVideoFaceSubjectsCore(string filePath, SqliteTransaction? txn)
		{
			var rows = new List<VideoFaceSubjectRecord>();
			using var cmd = new SqliteCommand(
				@"SELECT FilePath, LocalSubjectId, SubjectKey, DisplayName, EmbeddingBlob,
					AppearanceCount, ScreenTimeMs, FirstSeenMs, LastSeenMs,
					EstimatedAge, AgeMin, AgeMax, AgeBucket, AgeConfidence, AgeUncertain,
					Gender, GenderConfidence, GenderUncertain,
					Race, RaceConfidence, RaceUncertain
				  FROM VideoFaceSubjects WHERE FilePath = @FilePath;",
				_connection, txn);
			cmd.Parameters.AddWithValue("@FilePath", filePath);
			using var reader = cmd.ExecuteReader();
			while (reader.Read())
			{
				rows.Add(new VideoFaceSubjectRecord
				{
					FilePath = reader.GetString(0),
					LocalSubjectId = reader.GetInt32(1),
					SubjectKey = reader.GetString(2),
					DisplayName = ReadStringOrEmpty(reader, 3),
					Embedding = ReadEmbeddingOrEmpty(reader, 4),
					AppearanceCount = reader.GetInt32(5),
					ScreenTimeMs = reader.GetInt64(6),
					FirstSeenMs = reader.GetInt64(7),
					LastSeenMs = reader.GetInt64(8),
					EstimatedAge = reader.IsDBNull(9) ? null : reader.GetInt32(9),
					AgeMin = reader.IsDBNull(10) ? null : reader.GetInt32(10),
					AgeMax = reader.IsDBNull(11) ? null : reader.GetInt32(11),
					AgeBucket = ReadNonEmptyStringOrNull(reader, 12),
					AgeConfidence = ReadFloatOrZero(reader, 13),
					AgeUncertain = !reader.IsDBNull(14) && reader.GetInt32(14) != 0,
					Gender = ReadNonEmptyStringOrNull(reader, 15),
					GenderConfidence = ReadFloatOrZero(reader, 16),
					GenderUncertain = !reader.IsDBNull(17) && reader.GetInt32(17) != 0,
					Race = ReadNonEmptyStringOrNull(reader, 18),
					RaceConfidence = ReadFloatOrZero(reader, 19),
					RaceUncertain = !reader.IsDBNull(20) && reader.GetInt32(20) != 0
				});
			}

			return rows;
		}

		private List<string> GetVideoPathsForSubjectKeyCore(string subjectKey, SqliteTransaction txn)
		{
			var paths = new List<string>();
			using var cmd = new SqliteCommand("SELECT DISTINCT FilePath FROM VideoFaceSubjects WHERE SubjectKey = @Key;", _connection, txn);
			cmd.Parameters.AddWithValue("@Key", subjectKey);
			using var reader = cmd.ExecuteReader();
			while (reader.Read())
			{
				if (!reader.IsDBNull(0)) paths.Add(reader.GetString(0));
			}

			return paths;
		}

		private void UpsertFaceSubjectCore(
			SqliteTransaction txn,
			string subjectKey,
			string displayName,
			float[] embedding,
			int sampleCount,
			bool isUserEdited,
			string attributesSummary,
			string nowUtc)
		{
			const string sql = @"
				INSERT INTO FaceSubjects (SubjectKey, DisplayName, MergedIntoKey, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc)
				VALUES (@Key, @Name, @Merged, @Blob, @Dim, @Samples, @Edited, @Attrs, @Now, @Now)
				ON CONFLICT(SubjectKey) DO UPDATE SET
					DisplayName = excluded.DisplayName,
					MergedIntoKey = excluded.MergedIntoKey,
					EmbeddingBlob = excluded.EmbeddingBlob,
					EmbeddingDim = excluded.EmbeddingDim,
					SampleCount = excluded.SampleCount,
					IsUserEdited = excluded.IsUserEdited,
					AttributesSummary = CASE WHEN excluded.AttributesSummary != '' THEN excluded.AttributesSummary ELSE FaceSubjects.AttributesSummary END,
					UpdatedUtc = excluded.UpdatedUtc;";
			using var cmd = new SqliteCommand(sql, _connection, txn);
			cmd.Parameters.AddWithValue("@Key", subjectKey);
			cmd.Parameters.AddWithValue("@Name", displayName);
			cmd.Parameters.AddWithValue("@Merged", DBNull.Value);
			cmd.Parameters.AddWithValue("@Blob", FaceSubjectRegistry.SerializeEmbedding(embedding));
			cmd.Parameters.AddWithValue("@Dim", embedding.Length);
			cmd.Parameters.AddWithValue("@Samples", sampleCount);
			cmd.Parameters.AddWithValue("@Edited", isUserEdited ? 1 : 0);
			cmd.Parameters.AddWithValue("@Attrs", attributesSummary);
			cmd.Parameters.AddWithValue("@Now", nowUtc);
			cmd.ExecuteNonQuery();
		}

		private static string BuildAttributesSummary(ClassifiedFaceSubject subject)
		{
			var parts = new List<string>(3);
			if (subject.EstimatedAge.HasValue) parts.Add($"Age {subject.EstimatedAge.Value}");
			if (!string.IsNullOrWhiteSpace(subject.Gender)) parts.Add(subject.Gender!);
			if (!string.IsNullOrWhiteSpace(subject.Race)) parts.Add(subject.Race!);
			return string.Join(", ", parts);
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
