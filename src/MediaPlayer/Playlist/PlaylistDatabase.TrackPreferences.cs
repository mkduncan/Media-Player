using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	/// <summary>The sound track, the subtitles, and the delays that were chosen for a file (schema v9+).</summary>
	public sealed partial class PlaylistDatabase
	{
		private static int? ReadNullableInt32(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

		public Task<MediaTrackPreference?> GetTrackPreferenceAsync(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult<MediaTrackPreference?>(null);
			return RunLockedAsync<MediaTrackPreference?>("GetTrackPreference", null, conn =>
			{
				using var cmd = new SqliteCommand(@"
					SELECT FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName,
						   SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName,
						   ExternalSubtitlePath, AudioDelayMs, SubtitleDelayMs,
						   UpdatedUtc, ContentFingerprint
					FROM MediaTrackPreferences
					WHERE FilePath = @FilePath;", conn);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = cmd.ExecuteReader();
				if (!reader.Read()) return null;
				return new MediaTrackPreference(
					reader.GetString(0),
					ReadNullableInt32(reader, 1),
					ReadNullableInt32(reader, 2),
					ReadStringOrEmpty(reader, 3),
					ReadNullableInt32(reader, 4),
					ReadNullableInt32(reader, 5),
					ReadStringOrEmpty(reader, 6),
					ReadStringOrEmpty(reader, 7),
					PlaybackDelayPolicy.Clamp((int)ReadInt64OrZero(reader, 8)),
					PlaybackDelayPolicy.Clamp((int)ReadInt64OrZero(reader, 9)),
					ReadStringOrEmpty(reader, 10),
					NormalizeFingerprint(ReadStringOrEmpty(reader, 11)));
			}, CorruptionHandling.Recover);
		}

		public Task SaveTrackPreferenceAsync(MediaTrackPreference? preference)
		{
			if (preference == null || string.IsNullOrWhiteSpace(preference.FilePath)) return Task.CompletedTask;
			return RunLockedAsync("SaveTrackPreference", false, conn =>
			{
				SaveTrackPreferenceCore(conn, preference);
				return true;
			}, CorruptionHandling.Recover);
		}

		public void SaveTrackPreferenceSync(MediaTrackPreference? preference)
		{
			if (_disposed || preference == null || string.IsNullOrWhiteSpace(preference.FilePath) || _connection == null) return;
			bool acquired = false;
			try
			{
				acquired = _semaphore.Wait(TimeSpan.FromSeconds(2));
				if (!acquired) return;
				SaveTrackPreferenceCore(_connection, preference);
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				RecoverFromPostOpenCorruption(ex);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"SaveTrackPreferenceSync failed for {preference.FilePath}: {ex.Message}");
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		private static void SaveTrackPreferenceCore(SqliteConnection conn, MediaTrackPreference preference)
		{
			int audioDelay = PlaybackDelayPolicy.Clamp(preference.AudioDelayMs);
			int subtitleDelay = PlaybackDelayPolicy.Clamp(preference.SubtitleDelayMs);
			string audioName = (preference.AudioTrackName ?? string.Empty).Trim();
			string subtitleName = (preference.SubtitleTrackName ?? string.Empty).Trim();
			string extSubPath = (preference.ExternalSubtitlePath ?? string.Empty).Trim();
			string fp = NormalizeFingerprint(preference.ContentFingerprint);

			var normalized = preference with
			{
				AudioTrackName = audioName,
				SubtitleTrackName = subtitleName,
				ExternalSubtitlePath = extSubPath,
				AudioDelayMs = audioDelay,
				SubtitleDelayMs = subtitleDelay,
				ContentFingerprint = fp
			};

			if (normalized.IsDefault)
			{
				using var del = new SqliteCommand("DELETE FROM MediaTrackPreferences WHERE FilePath = @FilePath;", conn);
				del.Parameters.AddWithValue("@FilePath", normalized.FilePath);
				del.ExecuteNonQuery();
				return;
			}

			using var cmd = new SqliteCommand(@"
				INSERT INTO MediaTrackPreferences (
					FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName,
					SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName,
					ExternalSubtitlePath, AudioDelayMs, SubtitleDelayMs,
					UpdatedUtc, ContentFingerprint)
				VALUES (
					@FilePath, @AudioTrackId, @AudioTrackIndex, @AudioTrackName,
					@SubtitleTrackId, @SubtitleTrackIndex, @SubtitleTrackName,
					@ExternalSubtitlePath, @AudioDelayMs, @SubtitleDelayMs,
					@UpdatedUtc, @Fp)
				ON CONFLICT(FilePath) DO UPDATE SET
					AudioTrackId = excluded.AudioTrackId,
					AudioTrackIndex = excluded.AudioTrackIndex,
					AudioTrackName = excluded.AudioTrackName,
					SubtitleTrackId = excluded.SubtitleTrackId,
					SubtitleTrackIndex = excluded.SubtitleTrackIndex,
					SubtitleTrackName = excluded.SubtitleTrackName,
					ExternalSubtitlePath = excluded.ExternalSubtitlePath,
					AudioDelayMs = excluded.AudioDelayMs,
					SubtitleDelayMs = excluded.SubtitleDelayMs,
					UpdatedUtc = excluded.UpdatedUtc,
					ContentFingerprint = CASE
						WHEN excluded.ContentFingerprint != '' THEN excluded.ContentFingerprint
						ELSE MediaTrackPreferences.ContentFingerprint
					END;", conn);
			cmd.Parameters.AddWithValue("@FilePath", normalized.FilePath);
			cmd.Parameters.AddWithValue("@AudioTrackId", (object?)normalized.AudioTrackId ?? DBNull.Value);
			cmd.Parameters.AddWithValue("@AudioTrackIndex", (object?)normalized.AudioTrackIndex ?? DBNull.Value);
			cmd.Parameters.AddWithValue("@AudioTrackName", normalized.AudioTrackName);
			cmd.Parameters.AddWithValue("@SubtitleTrackId", (object?)normalized.SubtitleTrackId ?? DBNull.Value);
			cmd.Parameters.AddWithValue("@SubtitleTrackIndex", (object?)normalized.SubtitleTrackIndex ?? DBNull.Value);
			cmd.Parameters.AddWithValue("@SubtitleTrackName", normalized.SubtitleTrackName);
			cmd.Parameters.AddWithValue("@ExternalSubtitlePath", normalized.ExternalSubtitlePath);
			cmd.Parameters.AddWithValue("@AudioDelayMs", normalized.AudioDelayMs);
			cmd.Parameters.AddWithValue("@SubtitleDelayMs", normalized.SubtitleDelayMs);
			cmd.Parameters.AddWithValue("@UpdatedUtc", DateTime.UtcNow.ToString("O"));
			cmd.Parameters.AddWithValue("@Fp", normalized.ContentFingerprint);
			cmd.ExecuteNonQuery();
		}

		public Task<int> ClearAllTrackPreferencesAsync() =>
			RunLockedAsync("ClearAllTrackPreferences", 0, conn =>
			{
				using var cmd = new SqliteCommand("DELETE FROM MediaTrackPreferences;", conn);
				return cmd.ExecuteNonQuery();
			}, CorruptionHandling.Recover);
	}
}
