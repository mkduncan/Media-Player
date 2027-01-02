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
			List<WatchHistoryRow> watchHistory,
			List<OwnOrderRow> ownOrder,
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
				ReadRecoverableMediaFiles(conn, mediaFiles, ref anySchemaReadable, ref failedTables);

				remainingTables &= ~RecoveryTables.Bookmarks;
				ReadRecoverableBookmarks(conn, bookmarks, ref anySchemaReadable, ref failedTables);

				remainingTables &= ~RecoveryTables.Positions;
				ReadRecoverablePositions(conn, positions, ref anySchemaReadable, ref failedTables);

				remainingTables &= ~RecoveryTables.TrackPreferences;
				ReadRecoverableTrackPreferences(conn, trackPreferences, ref anySchemaReadable, ref failedTables);

				remainingTables &= ~RecoveryTables.WatchHistory;
				ReadRecoverableWatchHistory(conn, watchHistory, ref anySchemaReadable, ref failedTables);

				remainingTables &= ~RecoveryTables.OwnOrder;
				ReadRecoverableOwnOrder(conn, ownOrder, ref anySchemaReadable, ref failedTables);
			}
			catch (SqliteException ex)
			{
				failedTables |= remainingTables;
				Logger.Log(Logger.Level.Debug, $"Recoverable read from quarantined copy failed: {ex.Message}");
			}

			return anySchemaReadable;
		}

		private static void ReadRecoverableMediaFiles(SqliteConnection conn, List<RecoveredMediaFileRow> mediaFiles, ref bool anySchemaReadable, ref RecoveryTables failedTables)
		{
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
	}
}
