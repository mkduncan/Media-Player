using System;
using System.Collections.Generic;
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
