using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	/// <summary>What the user made themselves, read from a damaged file: bookmarks, places and track choices.</summary>
	public sealed partial class PlaylistDatabase
	{
		private static void ReadRecoverableBookmarks(SqliteConnection conn, List<RecoveredBookmarkRow> bookmarks, ref bool anySchemaReadable, ref RecoveryTables failedTables)
		{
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
		}

		private static void ReadRecoverablePositions(SqliteConnection conn, List<RecoveredPositionRow> positions, ref bool anySchemaReadable, ref RecoveryTables failedTables)
		{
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
		}

		private static void ReadRecoverableTrackPreferences(SqliteConnection conn, List<RecoveredTrackPreferenceRow> trackPreferences, ref bool anySchemaReadable, ref RecoveryTables failedTables)
		{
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
	}
}
