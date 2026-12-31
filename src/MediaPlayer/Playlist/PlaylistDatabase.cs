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
	public sealed partial class PlaylistDatabase : IDisposable
	{
		public const int CurrentSchemaVersion = 10;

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

		/// <summary>Track preference rows recovered during the most recent quarantine rebuild (for tests).</summary>
		internal int LastRecoveredTrackPreferencesCountForTests { get; private set; }

		/// <summary>Playlist entry rows recovered during the most recent quarantine rebuild (for tests).</summary>
		internal int LastRecoveredMediaFilesCountForTests { get; private set; }
		internal int LastRecoveredWatchHistoryCountForTests { get; private set; }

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
				var (recoveredBookmarks, recoveredPositions, recoveredTrackPrefs, recoveredMediaFiles) = RecoverAllFromQuarantinedCopy(quarantinedDb, quarantinedWal);
				LastRecoveryCountsForTests = (recoveredBookmarks, recoveredPositions);
				LastRecoveredTrackPreferencesCountForTests = recoveredTrackPrefs;
				LastRecoveredMediaFilesCountForTests = recoveredMediaFiles;
				StartupQuarantineNotice = BuildQuarantineNotice(_dbPath, recoveredBookmarks, recoveredPositions, recoveredTrackPrefs, recoveredMediaFiles);
			}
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

				const string createTrackPreferences = @"
					CREATE TABLE IF NOT EXISTS MediaTrackPreferences (
						FilePath TEXT PRIMARY KEY,
						AudioTrackId INTEGER,
						AudioTrackIndex INTEGER,
						AudioTrackName TEXT NOT NULL DEFAULT '',
						SubtitleTrackId INTEGER,
						SubtitleTrackIndex INTEGER,
						SubtitleTrackName TEXT NOT NULL DEFAULT '',
						ExternalSubtitlePath TEXT NOT NULL DEFAULT '',
						AudioDelayMs INTEGER NOT NULL DEFAULT 0,
						SubtitleDelayMs INTEGER NOT NULL DEFAULT 0,
						UpdatedUtc TEXT NOT NULL,
						ContentFingerprint TEXT NOT NULL DEFAULT ''
					);
					CREATE INDEX IF NOT EXISTS idx_trackprefs_fp ON MediaTrackPreferences(ContentFingerprint);";
				using (var tpCmd = new SqliteCommand(createTrackPreferences, _connection, txn)) tpCmd.ExecuteNonQuery();
				using (var whCmd = new SqliteCommand(CreateWatchHistorySql, _connection, txn)) whCmd.ExecuteNonQuery();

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

		// The first five are those that ReadVideoFileInfo expects.
		private const string AllMediaFileColumns =
			"FilePath, Filename, Directory, DurationMs, Metadata, LastPlayed, FaceScanHash, FaceSubjectsSummary, InPlaylist";

		/// <summary>
		/// The saved rows that the list does not show, such as those of files on an unplugged drive, each with the shown
		/// file that it follows.
		/// </summary>
		internal Task<List<HiddenPlaylistRow>> GetHiddenRowsAsync(IEnumerable<string> shownPaths) =>
			RunLockedAsync("GetHiddenRows", new List<HiddenPlaylistRow>(), conn =>
			{
				var shown = new HashSet<string>(shownPaths, StringComparer.OrdinalIgnoreCase);
				var hidden = new List<HiddenPlaylistRow>();
				string after = string.Empty;
				using var cmd = new SqliteCommand($"SELECT {AllMediaFileColumns} FROM MediaFiles ORDER BY rowid;", conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					var path = reader.GetString(0);
					if (shown.Contains(path))
					{
						after = path;
						continue;
					}
					var values = new object[reader.FieldCount];
					reader.GetValues(values);
					hidden.Add(new HiddenPlaylistRow(after, ReadVideoFileInfo(reader), values));
				}
				return hidden;
			}, CorruptionHandling.RecoverAndRetry);

		/// <summary>
		/// Deletes multiple entries from <c>MediaFiles</c> in one transaction without touching
		/// bookmarks, playback positions, or face subject records.
		/// </summary>
		public Task<int> DeleteMediaFilesAsync(IReadOnlyList<string> filePaths)
		{
			if (filePaths == null || filePaths.Count == 0) return Task.FromResult(0);
			return RunLockedAsync("DeleteMediaFiles", 0, conn =>
			{
				int deleted = 0;
				using var txn = conn.BeginTransaction();
				using var cmd = new SqliteCommand("DELETE FROM MediaFiles WHERE FilePath = @FilePath;", conn, txn);
				var pathParam = cmd.Parameters.Add("@FilePath", SqliteType.Text);
				for (int i = 0; i < filePaths.Count; i++)
				{
					var path = filePaths[i];
					if (string.IsNullOrWhiteSpace(path)) continue;
					pathParam.Value = path;
					deleted += cmd.ExecuteNonQuery();
				}
				txn.Commit();
				return deleted;
			}, CorruptionHandling.Recover);
		}

		/// <summary>
		/// Replaces <c>MediaFiles</c> with <paramref name="orderedFiles"/> in exact sequence inside one
		/// transaction (preserving <c>rowid</c> order across restarts) without touching bookmarks,
		/// playback positions, or face subject records.
		/// With <paramref name="loadedPaths"/>, only rows of these files and of <paramref name="orderedFiles"/>
		/// are replaced. Other rows, such as those of files on an unplugged drive, stay behind the entry that
		/// they followed. <paramref name="hiddenRows"/> are put back behind the file that they followed.
		/// </summary>
		public Task<int> ReplaceAllMediaFilesAsync(
			IReadOnlyList<VideoFileInfo> orderedFiles, IEnumerable<string>? loadedPaths = null, IReadOnlyList<HiddenPlaylistRow>? hiddenRows = null) =>
			RunLockedAsync("ReplaceAllMediaFiles", 0, conn =>
			{
				int inserted = 0;
				using var txn = conn.BeginTransaction();
				var keptAfter = loadedPaths == null
					? new Dictionary<string, List<string>>()
					: FindRowsToKeep(conn, txn, orderedFiles, loadedPaths);
				var kept = new HashSet<string>(keptAfter.Values.SelectMany(paths => paths), StringComparer.Ordinal);
				DeleteRowsExcept(conn, txn, kept);
				// Rows are read back in rowid order, and an inserted row gets the highest rowid.
				MoveRowsToEnd(conn, txn, keptAfter, string.Empty);
				var hiddenAfter = GroupHiddenRows(orderedFiles, hiddenRows);
				InsertHiddenRows(conn, txn, hiddenAfter, string.Empty);
				if (orderedFiles != null && orderedFiles.Count > 0)
				{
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
					for (int i = 0; i < orderedFiles.Count; i++)
					{
						var info = orderedFiles[i];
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
						inserted++;
						MoveRowsToEnd(conn, txn, keptAfter, info.FilePath);
						InsertHiddenRows(conn, txn, hiddenAfter, info.FilePath);
					}
				}
				txn.Commit();
				return inserted;
			}, CorruptionHandling.RecoverAndRetry);

		/// <summary>
		/// Finds the rows that belong neither to <paramref name="orderedFiles"/> nor to <paramref name="loadedPaths"/>,
		/// in their order, under the file of <paramref name="orderedFiles"/> that they follow, or under an empty name.
		/// </summary>
		private static Dictionary<string, List<string>> FindRowsToKeep(
			SqliteConnection conn, SqliteTransaction txn, IReadOnlyList<VideoFileInfo>? orderedFiles, IEnumerable<string> loadedPaths)
		{
			var ordered = new HashSet<string>(orderedFiles?.Select(f => f.FilePath) ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
			var loaded = new HashSet<string>(loadedPaths, StringComparer.OrdinalIgnoreCase);
			var keptAfter = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
			string anchor = string.Empty;
			using var cmd = new SqliteCommand("SELECT FilePath FROM MediaFiles ORDER BY rowid;", conn, txn);
			using var reader = cmd.ExecuteReader();
			while (reader.Read())
			{
				var path = reader.GetString(0);
				if (ordered.Contains(path))
				{
					anchor = path;
				}
				else if (!loaded.Contains(path))
				{
					if (!keptAfter.TryGetValue(anchor, out var paths)) keptAfter[anchor] = paths = new List<string>();
					paths.Add(path);
				}
			}
			return keptAfter;
		}

		/// <summary>
		/// Groups the rows that <paramref name="orderedFiles"/> does not have by the file that they follow. That is the row
		/// before them when it is there again, or else the file that was shown before them. Without either they go first.
		/// </summary>
		private static Dictionary<string, List<HiddenPlaylistRow>> GroupHiddenRows(
			IReadOnlyList<VideoFileInfo>? orderedFiles, IReadOnlyList<HiddenPlaylistRow>? hiddenRows)
		{
			var ordered = new HashSet<string>(orderedFiles?.Select(f => f.FilePath) ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
			var groups = new Dictionary<string, List<HiddenPlaylistRow>>(StringComparer.OrdinalIgnoreCase);
			string shownBefore = string.Empty;
			string? backAgain = null;
			foreach (var row in hiddenRows ?? Array.Empty<HiddenPlaylistRow>())
			{
				if (!string.Equals(row.After, shownBefore, StringComparison.OrdinalIgnoreCase))
				{
					shownBefore = row.After;
					backAgain = null;
				}
				if (ordered.Contains(row.File.FilePath))
				{
					backAgain = row.File.FilePath;
					continue;
				}
				var after = backAgain ?? (ordered.Contains(row.After) ? row.After : string.Empty);
				if (!groups.TryGetValue(after, out var rows)) groups[after] = rows = new List<HiddenPlaylistRow>();
				rows.Add(row);
			}
			return groups;
		}

		private static void InsertHiddenRows(SqliteConnection conn, SqliteTransaction txn, Dictionary<string, List<HiddenPlaylistRow>> hiddenAfter, string anchor)
		{
			if (!hiddenAfter.TryGetValue(anchor, out var rows)) return;
			using var cmd = new SqliteCommand(
				$"INSERT OR IGNORE INTO MediaFiles ({AllMediaFileColumns}) VALUES (@0, @1, @2, @3, @4, @5, @6, @7, @8);", conn, txn);
			foreach (var row in rows)
			{
				cmd.Parameters.Clear();
				for (int i = 0; i < row.Values.Length; i++) cmd.Parameters.AddWithValue("@" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Values[i]);
				cmd.ExecuteNonQuery();
			}
		}

		private static void DeleteRowsExcept(SqliteConnection conn, SqliteTransaction txn, HashSet<string> kept)
		{
			if (kept.Count == 0)
			{
				using var clearCmd = new SqliteCommand("DELETE FROM MediaFiles;", conn, txn);
				clearCmd.ExecuteNonQuery();
				return;
			}
			using var cmd = new SqliteCommand("DELETE FROM MediaFiles WHERE FilePath NOT IN (SELECT value FROM json_each(@Kept));", conn, txn);
			cmd.Parameters.AddWithValue("@Kept", JsonSerializer.Serialize(kept));
			cmd.ExecuteNonQuery();
		}

		private static void MoveRowsToEnd(SqliteConnection conn, SqliteTransaction txn, Dictionary<string, List<string>> keptAfter, string anchor)
		{
			if (!keptAfter.TryGetValue(anchor, out var paths)) return;
			using var cmd = new SqliteCommand(
				"UPDATE MediaFiles SET rowid = (SELECT MAX(rowid) FROM MediaFiles) + 1 WHERE FilePath = @FilePath;", conn, txn);
			var filePathParam = cmd.Parameters.Add("@FilePath", SqliteType.Text);
			foreach (var path in paths)
			{
				filePathParam.Value = path;
				cmd.ExecuteNonQuery();
			}
		}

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

		private static string ReadStringOrEmpty(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);

		private static string? ReadNonEmptyStringOrNull(SqliteDataReader reader, int ordinal)
		{
			if (reader.IsDBNull(ordinal)) return null;
			var value = reader.GetString(ordinal);
			return string.IsNullOrEmpty(value) ? null : value;
		}

		internal static int ReadInt32OrZero(SqliteDataReader reader, int ordinal) =>
			ordinal < reader.FieldCount && !reader.IsDBNull(ordinal) ? reader.GetInt32(ordinal) : 0;

		private static long ReadInt64OrZero(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? 0L : reader.GetInt64(ordinal);

		internal static float ReadFloatOrZero(SqliteDataReader reader, int ordinal) =>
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

		internal static void SafeDisposeStep(Action action)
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
