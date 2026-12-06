using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.FaceAnalysis;

namespace MediaPlayer
{
	public sealed class PlaylistDatabase : IDisposable
	{
		private readonly string _dbPath;
		private SqliteConnection? _connection;
		private readonly SemaphoreSlim _semaphore = new(1, 1);
		private readonly CancellationTokenSource _disposeCts = new();
		private bool _disposed;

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
						Metadata TEXT
					);";
				using var cmd = new SqliteCommand(createTable, _connection, txn);
				cmd.ExecuteNonQuery();
				EnsureColumnExists("MediaFiles", "FaceScanHash", "TEXT", txn);
				EnsureColumnExists("MediaFiles", "FaceSubjectsSummary", "TEXT", txn);
				EnsureColumnExists("MediaFiles", "Metadata", "TEXT", txn);
				using (var idx = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_media_filename ON MediaFiles(Filename)", _connection, txn)) idx.ExecuteNonQuery();
				using (var idxHash = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_media_facescanhash ON MediaFiles(FaceScanHash)", _connection, txn)) idxHash.ExecuteNonQuery();
				using (var idxSubj = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_media_facesubjects ON MediaFiles(FaceSubjectsSummary)", _connection, txn)) idxSubj.ExecuteNonQuery();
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
		}

		private void EnsureColumnExists(string tableName, string columnName, string columnType, SqliteTransaction txn)
		{
			using var cmd = new SqliteCommand($"PRAGMA table_info({tableName});", _connection, txn);
			using var reader = cmd.ExecuteReader();
			var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			while (reader.Read())
			{
				var name = reader["name"]?.ToString();
				if (!string.IsNullOrWhiteSpace(name)) columns.Add(name);
			}
			if (columns.Contains(columnName)) return;
			using var alter = new SqliteCommand($"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnType};", _connection, txn);
			alter.ExecuteNonQuery();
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
			int succeeded = 0;
			int failed = 0;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				using var txn = _connection!.BeginTransaction();
				const string sql = @"
					INSERT OR REPLACE INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata)
					VALUES (@FilePath, @Filename, @Directory, @DurationMs, @LastPlayed, @FaceScanHash, @FaceSubjectsSummary, @Metadata);";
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
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"UpsertFiles batch failed: {ex.Message}");
				return (succeeded, files.Count - succeeded);
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		public async Task<VideoFileInfo?> GetFileAsync(string filePath)
		{
			if (_disposed) return null;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				const string sql = "SELECT FilePath, Filename, Directory, DurationMs, Metadata FROM MediaFiles WHERE FilePath = @FilePath";
				using var cmd = new SqliteCommand(sql, _connection);

				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
				if (await reader.ReadAsync().ConfigureAwait(false))
				{
					return ReadVideoFileInfo(reader);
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
		/// Deletes a file from the playlist database by its file path.
		/// </summary>
		/// <param name="filePath">Path to the file to delete</param>
		/// <returns>True if a record was deleted, false if the file was not found or an error occurred.</returns>
		public async Task<bool> DeleteFileAsync(string filePath)
		{
			if (_disposed) return false;
			if (string.IsNullOrWhiteSpace(filePath)) return false;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				const string sql = "DELETE FROM MediaFiles WHERE FilePath = @FilePath";
				using var cmd = new SqliteCommand(sql, _connection);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				var rowsAffected = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
				return rowsAffected > 0;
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
