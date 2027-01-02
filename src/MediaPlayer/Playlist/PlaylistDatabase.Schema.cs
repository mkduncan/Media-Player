using System;
using System.Collections.Generic;
using System.IO;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	/// <summary>Opens the file, creates its tables, and brings files of older versions up to date.</summary>
	public sealed partial class PlaylistDatabase
	{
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
				using (var orderCmd = new SqliteCommand(CreateOwnOrderSql, _connection, txn)) orderCmd.ExecuteNonQuery();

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
	}
}
