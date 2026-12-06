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
						PRIMARY KEY (FilePath, LocalSubjectId)
					);
					CREATE INDEX IF NOT EXISTS idx_vfs_subjectkey ON VideoFaceSubjects(SubjectKey);";
				using (var faceCmd = new SqliteCommand(createFaceTables, _connection, txn)) faceCmd.ExecuteNonQuery();
				EnsureColumnExists("FaceSubjects", "AttributesSummary", "TEXT NOT NULL DEFAULT ''", txn);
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

				var resolved = new List<ClassifiedFaceSubject>(subjects.Count);
				var usedCanonicalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

				for (int i = 0; i < subjects.Count; i++)
				{
					var subj = subjects[i];
					string? matchedKey = null;

					// 1. Try to re-match prior subjects from this same video (preserves user names & merges on re-scan).
					if (subj.CentroidEmbedding.Length > 0 && priorVideoRows.Count > 0)
					{
						float bestSim = FaceSubjectRegistry.SameVideoRelinkCosineThreshold;
						foreach (var prior in priorVideoRows)
						{
							if (prior.Embedding.Length != subj.CentroidEmbedding.Length) continue;
							float sim = FaceSubjectClusterer.CosineSimilarity(subj.CentroidEmbedding, prior.Embedding);
							if (sim >= bestSim)
							{
								bestSim = sim;
								matchedKey = FaceSubjectRegistry.ResolveCanonicalKey(prior.SubjectKey, allSubjects);
							}
						}
					}

					// 2. If opted in to cross-video linking, try matching against all active subjects in the registry,
					// preferring user-named / user-edited canonical subjects when embeddings match closely.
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
					}

					// 3. Fallback: deterministic video-scoped key.
					if (string.IsNullOrWhiteSpace(matchedKey))
					{
						matchedKey = FaceSubjectRegistry.CreateVideoScopedKey(filePath, subj.SubjectId);
						if (allSubjects.ContainsKey(matchedKey))
						{
							matchedKey = FaceSubjectRegistry.ResolveCanonicalKey(matchedKey, allSubjects);
						}
					}

					usedCanonicalKeys.Add(matchedKey);
					allSubjects.TryGetValue(matchedKey, out var existing);

					string displayName = existing != null && !string.IsNullOrWhiteSpace(existing.DisplayName)
						? existing.DisplayName
						: (subj.DisplayName ?? string.Empty);

					float[] updatedEmbedding = existing != null && existing.Embedding.Length == subj.CentroidEmbedding.Length
						? FaceSubjectRegistry.BlendEmbeddings(existing.Embedding, existing.SampleCount, subj.CentroidEmbedding, subj.AppearanceCount)
						: subj.CentroidEmbedding;
					int updatedSamples = (existing?.SampleCount ?? 0) + Math.Max(1, subj.AppearanceCount);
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

				// Replace this video's VideoFaceSubjects links cleanly.
				using (var del = new SqliteCommand("DELETE FROM VideoFaceSubjects WHERE FilePath = @FilePath;", _connection, txn))
				{
					del.Parameters.AddWithValue("@FilePath", filePath);
					del.ExecuteNonQuery();
				}

				const string insertVfs = @"
					INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey, DisplayName, EmbeddingBlob, AppearanceCount, ScreenTimeMs, FirstSeenMs, LastSeenMs)
					VALUES (@FilePath, @LocalSubjectId, @SubjectKey, @DisplayName, @EmbeddingBlob, @AppearanceCount, @ScreenTimeMs, @FirstSeenMs, @LastSeenMs);";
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
						ins.ExecuteNonQuery();
					}
				}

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
				var trimmed = (newDisplayName ?? string.Empty).Trim();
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
		/// Deletes all stored face subjects, embeddings, video-subject links, and <c>face_*</c> metadata tags
		/// from <see cref="PlaylistDatabase"/> in a single transaction.
		/// </summary>
		public async Task<int> ClearAllFaceDataAsync()
		{
			if (_disposed) return 0;
			bool acquired = false;
			try
			{
				await _semaphore.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				acquired = true;
				using var txn = _connection!.BeginTransaction();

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

				txn.Commit();
				return toClean.Count;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"ClearAllFaceData failed: {ex.Message}");
				return 0;
			}
			finally
			{
				if (acquired) _semaphore.Release();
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
				"SELECT FilePath, LocalSubjectId, SubjectKey, DisplayName, EmbeddingBlob, AppearanceCount, ScreenTimeMs, FirstSeenMs, LastSeenMs FROM VideoFaceSubjects WHERE FilePath = @FilePath;",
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
					LastSeenMs = reader.GetInt64(8)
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
