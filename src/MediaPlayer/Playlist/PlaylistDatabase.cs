using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	public sealed class PlaylistDatabase : IDisposable
	{
		public const int CurrentSchemaVersion = 5;

		private readonly string _dbPath;
		private SqliteConnection? _connection;
		private readonly SemaphoreSlim _semaphore = new(1, 1);
		private readonly CancellationTokenSource _disposeCts = new();
		private bool _disposed;

		/// <summary>Raised whenever a corrupt playlist database is quarantined and recreated.</summary>
		public event Action<string>? DatabaseQuarantined;

		/// <summary>Non-null if this database was corrupt on startup and had to be quarantined before callers could subscribe (D-17).</summary>
		public string? StartupQuarantineNotice { get; private set; }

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
				QuarantineCorruptDatabaseFiles(_dbPath);
				OpenAndInitializeSchema();
				var notice = $"Playlist database was corrupted and recreated ({Path.GetFileName(_dbPath)})";
				StartupQuarantineNotice = notice;
				DatabaseQuarantined?.Invoke(notice);
			}
		}

		private void RecoverFromPostOpenCorruption(SqliteException ex)
		{
			Logger.Log(Logger.Level.Warning, $"Playlist database corruption detected after open ({ex.Message}); quarantining and recreating {_dbPath}");
			CloseConnection();
			QuarantineCorruptDatabaseFiles(_dbPath);
			OpenAndInitializeSchema();
			DatabaseQuarantined?.Invoke($"Playlist database was corrupted and recreated ({Path.GetFileName(_dbPath)})");
		}

		public int GetSchemaVersion()
		{
			if (_disposed || _connection == null) return 0;
			_semaphore.Wait(_disposeCts.Token);
			try
			{
				using var cmd = new SqliteCommand("PRAGMA user_version;", _connection);
				var val = cmd.ExecuteScalar();
				return val != null && val != DBNull.Value ? Convert.ToInt32(val) : 0;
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

			int priorSchemaVersion = 0;
			using (var verQuery = new SqliteCommand("PRAGMA user_version;", _connection))
			{
				var rawVer = verQuery.ExecuteScalar();
				if (rawVer != null && rawVer != DBNull.Value)
				{
					priorSchemaVersion = Convert.ToInt32(rawVer);
				}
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
					);";
				using (var posCmd = new SqliteCommand(createPlaybackPositions, _connection, txn)) posCmd.ExecuteNonQuery();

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
				ReencryptLegacyPlaintextEmbeddingsCore();
				using var verCmd = new SqliteCommand($"PRAGMA user_version = {CurrentSchemaVersion};", _connection);
				verCmd.ExecuteNonQuery();
			}
		}

		private void ReencryptLegacyPlaintextEmbeddingsCore()
		{
			if (!OperatingSystem.IsWindows() || _connection == null) return;

			var legacySubjects = new List<(string Key, byte[] ProtectedBlob)>();
			using (var selFs = new SqliteCommand("SELECT SubjectKey, EmbeddingBlob FROM FaceSubjects WHERE EmbeddingBlob IS NOT NULL AND length(EmbeddingBlob) > 0;", _connection))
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
			using (var selVfs = new SqliteCommand("SELECT FilePath, LocalSubjectId, EmbeddingBlob FROM VideoFaceSubjects WHERE EmbeddingBlob IS NOT NULL AND length(EmbeddingBlob) > 0;", _connection))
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

			using (var secCmd = new SqliteCommand("PRAGMA secure_delete = ON;", _connection))
			{
				secCmd.ExecuteNonQuery();
			}

			using (var migTxn = _connection.BeginTransaction())
			{
				if (legacySubjects.Count > 0)
				{
					using var updFs = new SqliteCommand("UPDATE FaceSubjects SET EmbeddingBlob = @Blob WHERE SubjectKey = @Key;", _connection, migTxn);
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
					using var updVfs = new SqliteCommand("UPDATE VideoFaceSubjects SET EmbeddingBlob = @Blob WHERE FilePath = @FilePath AND LocalSubjectId = @LocalId;", _connection, migTxn);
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

			using (var vac = new SqliteCommand("VACUUM;", _connection))
			{
				vac.ExecuteNonQuery();
			}
			CheckpointWalTruncateOrThrow(_connection);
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

		private static void QuarantineCorruptDatabaseFiles(string dbPath)
		{
			var suffix = $".corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
			foreach (var candidate in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
			{
				if (!File.Exists(candidate)) continue;
				try
				{
					File.Move(candidate, candidate + suffix, overwrite: true);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					try { File.Delete(candidate); } catch { }
					Logger.Log(Logger.Level.Debug, $"Corrupt database cleanup for {Path.GetFileName(candidate)}: {ex.Message}");
				}
			}
		}

		public async Task<bool> UpsertFileAsync(VideoFileInfo info)
		{
			var (succeeded, failed) = await UpsertFilesAsync(new[] { info }).ConfigureAwait(false);
			return succeeded == 1 && failed == 0;
		}

		public async Task<(int succeeded, int failed)> UpsertFilesAsync(IReadOnlyList<VideoFileInfo> files)
		{
			if (_disposed) return (0, files.Count);
			if (files.Count == 0) return (0, 0);
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				for (int attempt = 0; attempt < 2; attempt++)
				{
					int succeeded = 0;
					int failed = 0;
					try
					{
						using var txn = _connection!.BeginTransaction();
						const string sql = @"
							INSERT OR REPLACE INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist)
							VALUES (@FilePath, @Filename, @Directory, @DurationMs, @LastPlayed, @FaceScanHash, @FaceSubjectsSummary, @Metadata, 1);";
						using var cmd = new SqliteCommand(sql, _connection, txn);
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
					}
					catch (SqliteException ex) when (attempt == 0 && IsCorruptionError(ex))
					{
						RecoverFromPostOpenCorruption(ex);
					}
				}
				return (0, files.Count);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"UpsertFiles batch failed: {ex.Message}");
				return (0, files.Count);
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		public async Task<List<VideoFileInfo>> GetAllFilesAsync()
		{
			var results = new List<VideoFileInfo>();
			if (_disposed) return results;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				for (int attempt = 0; attempt < 2; attempt++)
				{
					results.Clear();
					try
					{
						const string sql = "SELECT FilePath, Filename, Directory, DurationMs, Metadata FROM MediaFiles WHERE InPlaylist = 1 ORDER BY rowid ASC;";
						using var cmd = new SqliteCommand(sql, _connection);
						using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
						while (await reader.ReadAsync().ConfigureAwait(false))
						{
							results.Add(ReadVideoFileInfo(reader));
						}
						return results;
					}
					catch (SqliteException ex) when (attempt == 0 && IsCorruptionError(ex))
					{
						RecoverFromPostOpenCorruption(ex);
					}
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"GetAllFiles failed: {ex.Message}");
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
			return results;
		}

		public async Task<VideoFileInfo?> GetFileAsync(string filePath)
		{
			if (_disposed) return null;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				for (int attempt = 0; attempt < 2; attempt++)
				{
					try
					{
						const string sql = "SELECT FilePath, Filename, Directory, DurationMs, Metadata FROM MediaFiles WHERE FilePath = @FilePath";
						using var cmd = new SqliteCommand(sql, _connection);
						cmd.Parameters.AddWithValue("@FilePath", filePath);
						using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
						if (await reader.ReadAsync().ConfigureAwait(false))
						{
							return ReadVideoFileInfo(reader);
						}
						return null;
					}
					catch (SqliteException ex) when (attempt == 0 && IsCorruptionError(ex))
					{
						RecoverFromPostOpenCorruption(ex);
					}
				}
			}
			catch
			{
				return null;
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
			return null;
		}

		public async Task<List<VideoFileInfo>> SearchFilesAsync(string searchTerm, int maxResults = 1000)
		{
			var results = new List<VideoFileInfo>();
			if (_disposed) return results;
			if (string.IsNullOrWhiteSpace(searchTerm)) return results;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				const string sql = "SELECT FilePath, Filename, Directory, DurationMs, Metadata FROM MediaFiles WHERE Filename LIKE @search OR FaceSubjectsSummary LIKE @search OR Metadata LIKE @search LIMIT @limit";
				using var cmd = new SqliteCommand(sql, _connection);

				cmd.Parameters.AddWithValue("@search", "%" + searchTerm + "%");
				cmd.Parameters.AddWithValue("@limit", maxResults);
				using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
				while (await reader.ReadAsync().ConfigureAwait(false))
				{
					results.Add(ReadVideoFileInfo(reader));
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"SearchFiles failed: {ex.Message}");
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
			return results;
		}

		/// <summary>
		/// Deletes a file from the playlist database along with its per-video face subject links
		/// and any orphaned face subject records no longer linked to any video.
		/// </summary>
		/// <param name="filePath">Path to the file to delete</param>
		/// <returns>True if any playlist or face-link record was deleted.</returns>
		public async Task<bool> DeleteFileAsync(string filePath)
		{
			if (_disposed) return false;
			if (string.IsNullOrWhiteSpace(filePath)) return false;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				using (var sec = new SqliteCommand("PRAGMA secure_delete = ON;", _connection))
				{
					sec.ExecuteNonQuery();
				}
				using var txn = _connection!.BeginTransaction();
				int mediaDeleted;
				using (var cmd = new SqliteCommand("DELETE FROM MediaFiles WHERE FilePath = @FilePath;", _connection, txn))
				{
					cmd.Parameters.AddWithValue("@FilePath", filePath);
					mediaDeleted = cmd.ExecuteNonQuery();
				}
				int vfsDeleted;
				using (var cmdVfs = new SqliteCommand("DELETE FROM VideoFaceSubjects WHERE FilePath = @FilePath;", _connection, txn))
				{
					cmdVfs.Parameters.AddWithValue("@FilePath", filePath);
					vfsDeleted = cmdVfs.ExecuteNonQuery();
				}
				if (vfsDeleted > 0)
				{
					PruneOrphanedFaceSubjectsCore(txn, includeUserEdited: true);
				}
				txn.Commit();
				return mediaDeleted > 0 || vfsDeleted > 0;
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				RecoverFromPostOpenCorruption(ex);
				return false;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"DeleteFile failed: {ex.Message}");
				return false;
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		/// <summary>
		/// Removes all active playlist entries from <c>MediaFiles</c> without deleting stored face subjects
		/// or user-renamed subject records (face data erasure is handled exclusively by <see cref="ClearAllFaceDataAsync"/>).
		/// </summary>
		public async Task<int> ClearAllMediaFilesAsync()
		{
			if (_disposed) return 0;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				using var txn = _connection!.BeginTransaction();
				int deleted;
				using (var delMedia = new SqliteCommand("DELETE FROM MediaFiles;", _connection, txn))
				{
					deleted = delMedia.ExecuteNonQuery();
				}
				txn.Commit();
				return deleted;
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				RecoverFromPostOpenCorruption(ex);
				return 0;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"ClearAllMediaFiles failed: {ex.Message}");
				return 0;
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		private void PruneOrphanedFaceSubjectsCore(SqliteTransaction txn, bool includeUserEdited, HashSet<string>? candidateKeys = null)
		{
			var sql = includeUserEdited
				? @"DELETE FROM FaceSubjects
					WHERE SubjectKey NOT IN (SELECT DISTINCT SubjectKey FROM VideoFaceSubjects)
					  AND SubjectKey NOT IN (SELECT DISTINCT MergedIntoKey FROM FaceSubjects WHERE MergedIntoKey IS NOT NULL AND MergedIntoKey != '');"
				: @"DELETE FROM FaceSubjects
					WHERE IsUserEdited = 0 AND (DisplayName IS NULL OR DisplayName = '')
					  AND SubjectKey NOT IN (SELECT DISTINCT SubjectKey FROM VideoFaceSubjects)
					  AND SubjectKey NOT IN (SELECT DISTINCT MergedIntoKey FROM FaceSubjects WHERE MergedIntoKey IS NOT NULL AND MergedIntoKey != '');";

			if (candidateKeys == null)
			{
				using var cmd = new SqliteCommand(sql, _connection, txn);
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

		public async Task<long> GetPlaybackPositionAsync(string filePath)
		{
			if (_disposed || string.IsNullOrWhiteSpace(filePath)) return 0;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				using var cmd = new SqliteCommand(
					"SELECT PositionMs, DurationMs FROM PlaybackPositions WHERE FilePath = @FilePath;",
					_connection);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
				if (!await reader.ReadAsync().ConfigureAwait(false)) return 0;
				long pos = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
				long dur = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
				if (dur > 0) return PlaybackResumePolicy.GetEffectiveResumePositionMs(pos, dur);
				return pos >= PlaybackResumePolicy.MinResumeMs ? pos : 0;
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				RecoverFromPostOpenCorruption(ex);
				return 0;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"GetPlaybackPosition failed for {filePath}: {ex.Message}");
				return 0;
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		public async Task SavePlaybackPositionAsync(string filePath, long positionMs, long durationMs)
		{
			if (_disposed || string.IsNullOrWhiteSpace(filePath)) return;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				SavePlaybackPositionCore(filePath, positionMs, durationMs);
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				RecoverFromPostOpenCorruption(ex);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"SavePlaybackPosition failed for {filePath}: {ex.Message}");
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		public void SavePlaybackPositionSync(string filePath, long positionMs, long durationMs)
		{
			if (_disposed || string.IsNullOrWhiteSpace(filePath)) return;
			bool acquired = false;
			try
			{
				acquired = _semaphore.Wait(TimeSpan.FromSeconds(2));
				if (!acquired) return;
				SavePlaybackPositionCore(filePath, positionMs, durationMs);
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

		private void SavePlaybackPositionCore(string filePath, long positionMs, long durationMs)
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
				INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc)
				VALUES (@FilePath, @PositionMs, @DurationMs, @UpdatedUtc)
				ON CONFLICT(FilePath) DO UPDATE SET
					PositionMs = excluded.PositionMs,
					DurationMs = excluded.DurationMs,
					UpdatedUtc = excluded.UpdatedUtc;", _connection);
			cmd.Parameters.AddWithValue("@FilePath", filePath);
			cmd.Parameters.AddWithValue("@PositionMs", effectivePos);
			cmd.Parameters.AddWithValue("@DurationMs", Math.Max(0L, durationMs));
			cmd.Parameters.AddWithValue("@UpdatedUtc", DateTime.UtcNow.ToString("O"));
			cmd.ExecuteNonQuery();
		}

		public async Task<int> ClearAllPlaybackPositionsAsync()
		{
			if (_disposed) return 0;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				using var cmd = new SqliteCommand("DELETE FROM PlaybackPositions;", _connection);
				return cmd.ExecuteNonQuery();
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				RecoverFromPostOpenCorruption(ex);
				return 0;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"ClearAllPlaybackPositions failed: {ex.Message}");
				return 0;
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		// ----------------------------------------------------------------
		// Persistent Face Subjects (per-video scoped by default; opt-in cross-video linking)
		// ----------------------------------------------------------------

		/// <summary>
		/// Persists clustered subjects for <paramref name="filePath"/>, re-matching embeddings against prior
		/// user-named or merged subjects (and, when <paramref name="linkAcrossVideos"/> is true, against
		/// subjects from other scanned videos) so user corrections survive re-scans.
		/// </summary>
		public async Task<IReadOnlyList<ClassifiedFaceSubject>> ResolveAndSaveVideoSubjectsAsync(
			string filePath,
			IReadOnlyList<ClassifiedFaceSubject> subjects,
			bool linkAcrossVideos)
		{
			if (_disposed || string.IsNullOrWhiteSpace(filePath))
			{
				return subjects;
			}

			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				var now = DateTime.UtcNow.ToString("O");

				using var txn = _connection!.BeginTransaction();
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
						mergedIntoKey: null,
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
						pKey.Value = r.SubjectKey ?? string.Empty;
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
				PruneOrphanedFaceSubjectsCore(txn, includeUserEdited: false, candidateKeys: priorVideoKeys);

				txn.Commit();
				return resolved;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"ResolveAndSaveVideoSubjects failed for {filePath}: {ex.Message}");
				return subjects;
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		/// <summary>Returns the current linked face subjects for one video file.</summary>
		public async Task<List<VideoFaceSubjectRecord>> GetVideoFaceSubjectsAsync(string filePath)
		{
			if (_disposed || string.IsNullOrWhiteSpace(filePath)) return new List<VideoFaceSubjectRecord>();
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				using var txn = _connection!.BeginTransaction();
				var rows = LoadVideoFaceSubjectsCore(filePath, txn);
				txn.Commit();
				return rows;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"GetVideoFaceSubjects failed for {filePath}: {ex.Message}");
				return new List<VideoFaceSubjectRecord>();
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		/// <summary>Returns all active (non-merged) face subjects aggregated with video counts and screen time.</summary>
		public async Task<List<StoredFaceSubject>> GetAllFaceSubjectsAsync()
		{
			var list = new List<StoredFaceSubject>();
			if (_disposed) return list;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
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
				using var cmd = new SqliteCommand(sql, _connection);
				using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
				while (await reader.ReadAsync().ConfigureAwait(false))
				{
					var samplePath = reader.IsDBNull(10) ? string.Empty : reader.GetString(10);
					list.Add(new StoredFaceSubject
					{
						SubjectKey = reader.GetString(0),
						DisplayName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
						MergedIntoKey = reader.IsDBNull(2) ? null : reader.GetString(2),
						Embedding = reader.IsDBNull(3) ? Array.Empty<float>() : FaceSubjectRegistry.DeserializeEmbedding((byte[])reader[3]),
						SampleCount = reader.GetInt32(4),
						IsUserEdited = reader.GetInt32(5) != 0,
						AttributesSummary = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
						VideoCount = reader.GetInt32(7),
						TotalAppearances = reader.GetInt32(8),
						TotalScreenTimeMs = reader.GetInt64(9),
						SampleVideoName = string.IsNullOrWhiteSpace(samplePath) ? string.Empty : Path.GetFileName(samplePath)
					});
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"GetAllFaceSubjects failed: {ex.Message}");
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}

			return list;
		}

		/// <summary>Renames a subject and returns all affected video file paths so their cached tags can be updated.</summary>
		public async Task<IReadOnlyList<string>> RenameFaceSubjectAsync(string subjectKey, string newDisplayName)
		{
			if (_disposed || string.IsNullOrWhiteSpace(subjectKey)) return Array.Empty<string>();
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				var trimmed = FaceScanMetadata.SanitizeDisplayName(newDisplayName);
				var now = DateTime.UtcNow.ToString("O");
				using var txn = _connection!.BeginTransaction();

				using (var cmd = new SqliteCommand(
					"UPDATE FaceSubjects SET DisplayName = @Name, IsUserEdited = 1, UpdatedUtc = @Now WHERE SubjectKey = @Key;",
					_connection, txn))
				{
					cmd.Parameters.AddWithValue("@Name", trimmed);
					cmd.Parameters.AddWithValue("@Now", now);
					cmd.Parameters.AddWithValue("@Key", subjectKey);
					cmd.ExecuteNonQuery();
				}

				using (var cmd = new SqliteCommand(
					"UPDATE VideoFaceSubjects SET DisplayName = @Name WHERE SubjectKey = @Key;",
					_connection, txn))
				{
					cmd.Parameters.AddWithValue("@Name", trimmed);
					cmd.Parameters.AddWithValue("@Key", subjectKey);
					cmd.ExecuteNonQuery();
				}

				var affected = GetVideoPathsForSubjectKeyCore(subjectKey, txn);
				txn.Commit();
				return affected;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"RenameFaceSubject failed for {subjectKey}: {ex.Message}");
				return Array.Empty<string>();
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		/// <summary>
		/// Merges one or more <paramref name="sourceSubjectKeys"/> into <paramref name="targetSubjectKey"/>,
		/// blending embeddings, redirecting merge pointers, updating video links, and returning affected video paths.
		/// </summary>
		public async Task<IReadOnlyList<string>> MergeFaceSubjectsAsync(
			string targetSubjectKey,
			IReadOnlyList<string> sourceSubjectKeys)
		{
			if (_disposed || string.IsNullOrWhiteSpace(targetSubjectKey) || sourceSubjectKeys == null || sourceSubjectKeys.Count == 0)
			{
				return Array.Empty<string>();
			}

			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				var now = DateTime.UtcNow.ToString("O");
				using var txn = _connection!.BeginTransaction();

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
					mergedIntoKey: null,
					blendedEmb,
					totalSamples,
					isUserEdited: true,
					target.AttributesSummary,
					now);

				txn.Commit();
				return affectedPaths.ToList();
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"MergeFaceSubjects failed: {ex.Message}");
				return Array.Empty<string>();
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		/// <summary>
		/// Permanently erases all stored face subjects, embeddings, video-subject links, <c>face_*</c> metadata tags,
		/// and quarantined <c>*.corrupt.*</c> copies of the playlist database. Overwrites freed pages via
		/// <c>PRAGMA secure_delete = ON</c>, compacts via <c>VACUUM</c>, and truncates the WAL file.
		/// Throws on database or quarantine-deletion failure so callers never report false success.
		/// </summary>
		public async Task<int> ClearAllFaceDataAsync()
		{
			if (_disposed || _connection == null)
			{
				throw new ObjectDisposedException(nameof(PlaylistDatabase));
			}

			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;

				using (var secCmd = new SqliteCommand("PRAGMA secure_delete = ON;", _connection))
				{
					secCmd.ExecuteNonQuery();
				}

				int cleanedCount;
				using (var txn = _connection.BeginTransaction())
				{
					using (var delVfs = new SqliteCommand("DELETE FROM VideoFaceSubjects;", _connection, txn))
					{
						delVfs.ExecuteNonQuery();
					}
					using (var delFs = new SqliteCommand("DELETE FROM FaceSubjects;", _connection, txn))
					{
						delFs.ExecuteNonQuery();
					}

					var toClean = new List<(string FilePath, string CleanedMetadata)>();
					using (var sel = new SqliteCommand(
						"SELECT FilePath, Metadata FROM MediaFiles WHERE FaceScanHash != '' OR FaceSubjectsSummary != '' OR Metadata LIKE '%face_%';",
						_connection, txn))
					using (var reader = sel.ExecuteReader())
					{
						while (reader.Read())
						{
							var path = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
							var rawMeta = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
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
						_connection, txn))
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
				using (var vacuum = new SqliteCommand("VACUUM;", _connection))
				{
					vacuum.ExecuteNonQuery();
				}
				CheckpointWalTruncateOrThrow(_connection);

				DeleteCorruptDatabaseCopies(_dbPath);
				return cleanedCount;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"ClearAllFaceData failed: {ex.Message}");
				throw;
			}
			finally
			{
				if (acquired) _semaphore.Release();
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

					lastBusy = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
					lastLog = reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetInt32(1) : 0;
					lastCheckpointed = reader.FieldCount > 2 && !reader.IsDBNull(2) ? reader.GetInt32(2) : 0;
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
					DisplayName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
					MergedIntoKey = reader.IsDBNull(2) ? null : reader.GetString(2),
					Embedding = reader.IsDBNull(3) ? Array.Empty<float>() : FaceSubjectRegistry.DeserializeEmbedding((byte[])reader[3]),
					SampleCount = reader.GetInt32(4),
					IsUserEdited = reader.GetInt32(5) != 0,
					AttributesSummary = reader.IsDBNull(6) ? string.Empty : reader.GetString(6)
				};
			}

			return map;
		}

		private List<VideoFaceSubjectRecord> LoadVideoFaceSubjectsCore(string filePath, SqliteTransaction txn)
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
					DisplayName = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
					Embedding = reader.IsDBNull(4) ? Array.Empty<float>() : FaceSubjectRegistry.DeserializeEmbedding((byte[])reader[4]),
					AppearanceCount = reader.GetInt32(5),
					ScreenTimeMs = reader.GetInt64(6),
					FirstSeenMs = reader.GetInt64(7),
					LastSeenMs = reader.GetInt64(8),
					EstimatedAge = reader.IsDBNull(9) ? null : reader.GetInt32(9),
					AgeMin = reader.IsDBNull(10) ? null : reader.GetInt32(10),
					AgeMax = reader.IsDBNull(11) ? null : reader.GetInt32(11),
					AgeBucket = reader.IsDBNull(12) ? null : (string.IsNullOrEmpty(reader.GetString(12)) ? null : reader.GetString(12)),
					AgeConfidence = reader.IsDBNull(13) ? 0f : Convert.ToSingle(reader.GetDouble(13)),
					AgeUncertain = !reader.IsDBNull(14) && reader.GetInt32(14) != 0,
					Gender = reader.IsDBNull(15) ? null : (string.IsNullOrEmpty(reader.GetString(15)) ? null : reader.GetString(15)),
					GenderConfidence = reader.IsDBNull(16) ? 0f : Convert.ToSingle(reader.GetDouble(16)),
					GenderUncertain = !reader.IsDBNull(17) && reader.GetInt32(17) != 0,
					Race = reader.IsDBNull(18) ? null : (string.IsNullOrEmpty(reader.GetString(18)) ? null : reader.GetString(18)),
					RaceConfidence = reader.IsDBNull(19) ? 0f : Convert.ToSingle(reader.GetDouble(19)),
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
			string? mergedIntoKey,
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
			cmd.Parameters.AddWithValue("@Name", displayName ?? string.Empty);
			cmd.Parameters.AddWithValue("@Merged", (object?)mergedIntoKey ?? DBNull.Value);
			cmd.Parameters.AddWithValue("@Blob", FaceSubjectRegistry.SerializeEmbedding(embedding));
			cmd.Parameters.AddWithValue("@Dim", embedding.Length);
			cmd.Parameters.AddWithValue("@Samples", sampleCount);
			cmd.Parameters.AddWithValue("@Edited", isUserEdited ? 1 : 0);
			cmd.Parameters.AddWithValue("@Attrs", attributesSummary ?? string.Empty);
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

		private static VideoFileInfo ReadVideoFileInfo(SqliteDataReader reader)
		{
			var metadata = new Dictionary<string, string>();
			var metadataJson = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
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
				FilePath = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
				Filename = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
				Directory = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
				DurationMs = reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
				Metadata = metadata
			};
		}

		public void Dispose()
		{
			Dispose(true);
			GC.SuppressFinalize(this);
		}

		private void Dispose(bool disposing)
		{
			if (_disposed) return;
			_disposed = true;
			if (!disposing) return;
			try { _disposeCts.Cancel(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to cancel dispose token: {ex.Message}"); }
			try { _connection?.Close(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to close database connection: {ex.Message}"); }
			try { _connection?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose database connection: {ex.Message}"); }
			_connection = null;
			try { _disposeCts.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose token source: {ex.Message}"); }
			try { _semaphore.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose semaphore: {ex.Message}"); }
		}
	}
}
