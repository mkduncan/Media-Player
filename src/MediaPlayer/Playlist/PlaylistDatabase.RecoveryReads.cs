using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	public sealed partial class PlaylistDatabase
	{
		private static bool TryReadRecoverableRows(
			string tempDbPath,
			List<RecoveredBookmarkRow> bookmarks,
			List<RecoveredPositionRow> positions,
			List<RecoveredTrackPreferenceRow> trackPreferences,
			List<RecoveredMediaFileRow> mediaFiles,
			out RecoveryTables failedTables)
		{
			var csb = new SqliteConnectionStringBuilder($"Data Source={tempDbPath}")
			{
				Mode = SqliteOpenMode.ReadWrite,
				Pooling = false
			};

			bool anySchemaReadable = false;
			failedTables = RecoveryTables.All;
			var remainingTables = RecoveryTables.All;
			try
			{
				using var conn = new SqliteConnection(csb.ConnectionString);
				conn.Open();
				using (var busyCmd = new SqliteCommand("PRAGMA busy_timeout = 1000; " + CellSizeCheckSql, conn))
				{
					busyCmd.ExecuteNonQuery();
				}

				failedTables = RecoveryTables.None;

				remainingTables &= ~RecoveryTables.MediaFiles;
				var mfCols = GetExistingColumns(conn, "MediaFiles", out bool mfMetaFailed);
				if (mfMetaFailed || mfCols.Count == 0)
				{
					failedTables |= RecoveryTables.MediaFiles;
				}
				anySchemaReadable |= mfCols.Count > 0;
				bool hasInPlaylist = mfCols.Contains("InPlaylist");
				// Match OpenAndInitializeSchema (D-4): pre-v3 databases lacked InPlaylist and never pruned
				// MediaFiles on Remove/Clear, so missing membership on user_version < 3 must stay inactive.
				if (mfCols.Contains("FilePath") && (hasInPlaylist || GetSchemaVersion(conn) >= 3))
				{
					var mfMap = new Dictionary<string, RecoveredMediaFileRow>(StringComparer.OrdinalIgnoreCase);
					string fnExpr = mfCols.Contains("Filename") ? "Filename" : "''";
					string dirExpr = mfCols.Contains("Directory") ? "Directory" : "''";
					string durExpr = mfCols.Contains("DurationMs") ? "DurationMs" : "0";
					string lpExpr = mfCols.Contains("LastPlayed") ? "LastPlayed" : "''";
					string hashExpr = mfCols.Contains("FaceScanHash") ? "FaceScanHash" : "''";
					string subjExpr = mfCols.Contains("FaceSubjectsSummary") ? "FaceSubjectsSummary" : "''";
					string metaExpr = mfCols.Contains("Metadata") ? "Metadata" : "''";
					string inPlExpr = hasInPlaylist ? "InPlaylist" : "1";
					string selectSql =
						$"SELECT rowid, FilePath, {fnExpr}, {dirExpr}, {durExpr}, {lpExpr}, {hashExpr}, {subjExpr}, {metaExpr}, {inPlExpr} FROM MediaFiles";

					bool forwardFailed = !ReadMediaFilesScan(conn, $"{selectSql} ORDER BY rowid ASC;", mfMap);
					if (forwardFailed)
					{
						failedTables |= RecoveryTables.MediaFiles;
						_ = ReadMediaFilesScan(conn, $"{selectSql} ORDER BY rowid DESC;", mfMap);
					}

					mediaFiles.Clear();
					mediaFiles.AddRange(mfMap.Values.OrderBy(m => m.RowId));
				}

				remainingTables &= ~RecoveryTables.Bookmarks;
				var bmCols = GetExistingColumns(conn, "Bookmarks", out bool bmMetaFailed);
				if (bmMetaFailed || bmCols.Count == 0)
				{
					failedTables |= RecoveryTables.Bookmarks;
				}
				anySchemaReadable |= bmCols.Count > 0;
				if (bmCols.Contains("FilePath") && bmCols.Contains("Name") && bmCols.Contains("PositionMs"))
				{
					var bmMap = new Dictionary<long, RecoveredBookmarkRow>();
					string fpExpr = bmCols.Contains("ContentFingerprint") ? "ContentFingerprint" : "''";
					string createdExpr = bmCols.Contains("CreatedUtc") ? "CreatedUtc" : "''";
					string idExpr = bmCols.Contains("Id") ? "Id" : "rowid";

					bool forwardFailed = !ReadBookmarkScan(conn, $"SELECT {idExpr}, FilePath, Name, PositionMs, {createdExpr}, {fpExpr} FROM Bookmarks ORDER BY {idExpr} ASC;", bmMap);
					if (forwardFailed)
					{
						failedTables |= RecoveryTables.Bookmarks;
						_ = ReadBookmarkScan(conn, $"SELECT {idExpr}, FilePath, Name, PositionMs, {createdExpr}, {fpExpr} FROM Bookmarks ORDER BY {idExpr} DESC;", bmMap);
					}

					bookmarks.Clear();
					bookmarks.AddRange(bmMap.Values.OrderBy(b => b.Id));
				}

				remainingTables &= ~RecoveryTables.Positions;
				var posCols = GetExistingColumns(conn, "PlaybackPositions", out bool posMetaFailed);
				if (posMetaFailed || posCols.Count == 0)
				{
					failedTables |= RecoveryTables.Positions;
				}
				anySchemaReadable |= posCols.Count > 0;
				if (posCols.Contains("FilePath") && posCols.Contains("PositionMs"))
				{
					var posMap = new Dictionary<string, RecoveredPositionRow>(StringComparer.OrdinalIgnoreCase);
					string durExpr = posCols.Contains("DurationMs") ? "DurationMs" : "0";
					string updatedExpr = posCols.Contains("UpdatedUtc") ? "UpdatedUtc" : "''";
					string fpExpr = posCols.Contains("ContentFingerprint") ? "ContentFingerprint" : "''";

					bool forwardFailed = !ReadPositionScan(conn, $"SELECT FilePath, PositionMs, {durExpr}, {updatedExpr}, {fpExpr} FROM PlaybackPositions ORDER BY rowid ASC;", posMap);
					if (forwardFailed)
					{
						failedTables |= RecoveryTables.Positions;
						_ = ReadPositionScan(conn, $"SELECT FilePath, PositionMs, {durExpr}, {updatedExpr}, {fpExpr} FROM PlaybackPositions ORDER BY rowid DESC;", posMap);
					}

					positions.Clear();
					positions.AddRange(posMap.Values);
				}

				remainingTables &= ~RecoveryTables.TrackPreferences;
				var tpCols = GetExistingColumns(conn, "MediaTrackPreferences", out bool tpMetaFailed);
				if (tpMetaFailed || tpCols.Count == 0)
				{
					failedTables |= RecoveryTables.TrackPreferences;
				}
				anySchemaReadable |= tpCols.Count > 0;
				if (tpCols.Contains("FilePath"))
				{
					var tpMap = new Dictionary<string, RecoveredTrackPreferenceRow>(StringComparer.OrdinalIgnoreCase);
					string audioIdExpr = tpCols.Contains("AudioTrackId") ? "AudioTrackId" : "NULL";
					string audioIdxExpr = tpCols.Contains("AudioTrackIndex") ? "AudioTrackIndex" : "NULL";
					string audioNameExpr = tpCols.Contains("AudioTrackName") ? "AudioTrackName" : "''";
					string subIdExpr = tpCols.Contains("SubtitleTrackId") ? "SubtitleTrackId" : "NULL";
					string subIdxExpr = tpCols.Contains("SubtitleTrackIndex") ? "SubtitleTrackIndex" : "NULL";
					string subNameExpr = tpCols.Contains("SubtitleTrackName") ? "SubtitleTrackName" : "''";
					string extSubExpr = tpCols.Contains("ExternalSubtitlePath") ? "ExternalSubtitlePath" : "''";
					string audioDelayExpr = tpCols.Contains("AudioDelayMs") ? "AudioDelayMs" : "0";
					string subDelayExpr = tpCols.Contains("SubtitleDelayMs") ? "SubtitleDelayMs" : "0";
					string updatedExpr = tpCols.Contains("UpdatedUtc") ? "UpdatedUtc" : "''";
					string fpExpr = tpCols.Contains("ContentFingerprint") ? "ContentFingerprint" : "''";
					string selectSql =
						$"SELECT FilePath, {audioIdExpr}, {audioIdxExpr}, {audioNameExpr}, {subIdExpr}, {subIdxExpr}, {subNameExpr}, {extSubExpr}, {audioDelayExpr}, {subDelayExpr}, {updatedExpr}, {fpExpr} FROM MediaTrackPreferences";

					bool forwardFailed = !ReadTrackPreferenceScan(conn, $"{selectSql} ORDER BY rowid ASC;", tpMap);
					if (forwardFailed)
					{
						failedTables |= RecoveryTables.TrackPreferences;
						_ = ReadTrackPreferenceScan(conn, $"{selectSql} ORDER BY rowid DESC;", tpMap);
					}

					trackPreferences.Clear();
					trackPreferences.AddRange(tpMap.Values);
				}
			}
			catch (SqliteException ex)
			{
				failedTables |= remainingTables;
				Logger.Log(Logger.Level.Debug, $"Recoverable read from quarantined copy failed: {ex.Message}");
			}

			return anySchemaReadable;
		}

		private static HashSet<string> GetExistingColumns(SqliteConnection conn, string tableName, out bool failed)
		{
			failed = false;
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
				failed = true;
				// Table metadata unavailable on damaged page.
			}

			return columns;
		}

		private static int GetSchemaVersion(SqliteConnection conn)
		{
			using var cmd = new SqliteCommand("PRAGMA user_version;", conn);
			return Convert.ToInt32(cmd.ExecuteScalar());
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
