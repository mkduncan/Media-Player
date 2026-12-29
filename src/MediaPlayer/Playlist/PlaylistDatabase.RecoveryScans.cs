using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	public sealed partial class PlaylistDatabase
	{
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

		private static bool TryReadSafeString(SqliteDataReader reader, int ordinal, out string value)
		{
			if (reader.IsDBNull(ordinal))
			{
				value = string.Empty;
				return true;
			}

			if (reader.GetValue(ordinal) is string s)
			{
				value = s;
				return true;
			}

			value = string.Empty;
			return false;
		}

		private static bool TryReadSafeNullableInt32(SqliteDataReader reader, int ordinal, out int? value)
		{
			if (reader.IsDBNull(ordinal))
			{
				value = null;
				return true;
			}

			if (reader.GetValue(ordinal) is long l && l >= int.MinValue && l <= int.MaxValue)
			{
				value = (int)l;
				return true;
			}

			value = null;
			return false;
		}

		private static bool TryReadSafeInt32(SqliteDataReader reader, int ordinal, out int value)
		{
			if (reader.IsDBNull(ordinal))
			{
				value = 0;
				return true;
			}

			if (reader.GetValue(ordinal) is long l && l >= int.MinValue && l <= int.MaxValue)
			{
				value = (int)l;
				return true;
			}

			value = 0;
			return false;
		}

		private static bool TryReadSafeInt64(SqliteDataReader reader, int ordinal, out long value)
		{
			if (reader.IsDBNull(ordinal))
			{
				value = 0L;
				return true;
			}

			if (reader.GetValue(ordinal) is long l)
			{
				value = l;
				return true;
			}

			value = 0L;
			return false;
		}

		private static bool ReadMediaFilesScan(SqliteConnection conn, string sql, Dictionary<string, RecoveredMediaFileRow> target)
		{
			try
			{
				using var cmd = new SqliteCommand(sql, conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					if (!TryReadSafeInt64(reader, 0, out long rowId) ||
						!TryReadSafeString(reader, 1, out var filePath) ||
						string.IsNullOrWhiteSpace(filePath) ||
						target.ContainsKey(filePath))
					{
						continue;
					}

					if (!TryReadSafeString(reader, 2, out var filename) ||
						!TryReadSafeString(reader, 3, out var directory) ||
						!TryReadSafeInt64(reader, 4, out long durationMs) ||
						!TryReadSafeString(reader, 5, out var lastPlayed) ||
						!TryReadSafeString(reader, 6, out var faceScanHash) ||
						!TryReadSafeString(reader, 7, out var faceSubjectsSummary) ||
						!TryReadSafeString(reader, 8, out var metadata) ||
						!TryReadSafeInt32(reader, 9, out int inPlaylist))
					{
						continue;
					}

					if (inPlaylist == 0)
					{
						continue;
					}

					if (string.IsNullOrWhiteSpace(filename))
					{
						filename = Path.GetFileName(filePath);
					}
					if (string.IsNullOrWhiteSpace(directory))
					{
						directory = Path.GetDirectoryName(filePath) ?? string.Empty;
					}

					target[filePath] = new RecoveredMediaFileRow(
						rowId,
						filePath,
						filename,
						directory,
						Math.Max(0L, durationMs),
						lastPlayed,
						faceScanHash,
						faceSubjectsSummary,
						metadata);
				}

				return true;
			}
			catch (SqliteException)
			{
				return false;
			}
		}

		private static bool ReadTrackPreferenceScan(SqliteConnection conn, string sql, Dictionary<string, RecoveredTrackPreferenceRow> target)
		{
			try
			{
				using var cmd = new SqliteCommand(sql, conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					if (!TryReadSafeString(reader, 0, out var filePath) ||
						string.IsNullOrWhiteSpace(filePath) ||
						target.ContainsKey(filePath))
					{
						continue;
					}

					if (!TryReadSafeNullableInt32(reader, 1, out int? audioTrackId) ||
						!TryReadSafeNullableInt32(reader, 2, out int? audioTrackIndex) ||
						!TryReadSafeString(reader, 3, out var audioTrackName) ||
						!TryReadSafeNullableInt32(reader, 4, out int? subtitleTrackId) ||
						!TryReadSafeNullableInt32(reader, 5, out int? subtitleTrackIndex) ||
						!TryReadSafeString(reader, 6, out var subtitleTrackName) ||
						!TryReadSafeString(reader, 7, out var externalSubtitlePath) ||
						!TryReadSafeInt32(reader, 8, out int audioDelayMs) ||
						!TryReadSafeInt32(reader, 9, out int subtitleDelayMs) ||
						!TryReadSafeString(reader, 10, out var updatedUtc) ||
						!TryReadSafeString(reader, 11, out var fp))
					{
						continue;
					}

					target[filePath] = new RecoveredTrackPreferenceRow(
						filePath,
						audioTrackId,
						audioTrackIndex,
						audioTrackName,
						subtitleTrackId,
						subtitleTrackIndex,
						subtitleTrackName,
						externalSubtitlePath,
						audioDelayMs,
						subtitleDelayMs,
						updatedUtc,
						fp);
				}

				return true;
			}
			catch (SqliteException)
			{
				return false;
			}
		}
	}
}
