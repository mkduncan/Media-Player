using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	/// <summary>
	/// Which videos were seen, and when they were last played (schema v10+). It is a table of its own, because older
	/// versions delete the row in PlaybackPositions at the end of a video and write whole rows into MediaFiles. They leave
	/// a table that they do not know alone.
	/// </summary>
	public sealed partial class PlaylistDatabase : IDisposable
	{
		private const string CreateWatchHistorySql = @"
			CREATE TABLE IF NOT EXISTS WatchHistory (
				FilePath TEXT PRIMARY KEY,
				Seen INTEGER NOT NULL DEFAULT 0,
				LastPlayedUtc TEXT NOT NULL DEFAULT '',
				UpdatedUtc TEXT NOT NULL,
				ContentFingerprint TEXT NOT NULL DEFAULT ''
			);
			CREATE INDEX IF NOT EXISTS idx_watchhistory_fp ON WatchHistory(ContentFingerprint);";

		internal sealed record WatchHistoryRow(string FilePath, bool Seen, string LastPlayedUtc, string UpdatedUtc, string ContentFingerprint);

		/// <summary>The rows of one video before it was marked. Null where it had none.</summary>
		internal sealed record WatchRowsBeforeMark(string FilePath, WatchHistoryRow? History, RecoveredPositionRow? Position);

		/// <summary>Every video about which something is known. The others are new.</summary>
		public Task<Dictionary<string, WatchEntry>> GetWatchEntriesAsync() =>
			RunLockedAsync("GetWatchEntries", new Dictionary<string, WatchEntry>(StringComparer.OrdinalIgnoreCase), conn =>
			{
				var entries = new Dictionary<string, WatchEntry>(StringComparer.OrdinalIgnoreCase);
				using (var cmd = new SqliteCommand("SELECT FilePath, Seen, LastPlayedUtc FROM WatchHistory;", conn))
				using (var reader = cmd.ExecuteReader())
				{
					while (reader.Read())
					{
						entries[reader.GetString(0)] = new WatchEntry(0, 0, ReadInt64OrZero(reader, 1) != 0, ParseUtc(ReadStringOrEmpty(reader, 2)));
					}
				}
				using (var cmd = new SqliteCommand("SELECT FilePath, PositionMs, DurationMs, UpdatedUtc FROM PlaybackPositions;", conn))
				using (var reader = cmd.ExecuteReader())
				{
					while (reader.Read())
					{
						var path = reader.GetString(0);
						entries.TryGetValue(path, out var entry);
						entries[path] = WithPosition(entry, ReadInt64OrZero(reader, 1), ReadInt64OrZero(reader, 2), ParseUtc(ReadStringOrEmpty(reader, 3)));
					}
				}
				return entries;
			}, CorruptionHandling.RecoverAndRetry);

		// An older version writes only the place, so its time counts too.
		private static WatchEntry WithPosition(WatchEntry entry, long positionMs, long durationMs, DateTime? savedUtc) => entry with
		{
			PositionMs = PlaybackResumePolicy.GetPositionToPersistMs(positionMs, durationMs),
			DurationMs = Math.Max(0L, durationMs),
			LastPlayedUtc = Nullable.Compare(savedUtc, entry.LastPlayedUtc) > 0 ? savedUtc : entry.LastPlayedUtc
		};

		private static DateTime? ParseUtc(string text) =>
			DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time : null;

		private static WatchEntry ReadWatchEntry(SqliteConnection conn, string filePath)
		{
			var rows = ReadWatchRows(conn, null, filePath);
			var entry = new WatchEntry(0, 0, rows.History?.Seen == true, ParseUtc(rows.History?.LastPlayedUtc ?? string.Empty));
			return rows.Position is { } position ? WithPosition(entry, position.PositionMs, position.DurationMs, ParseUtc(position.UpdatedUtc)) : entry;
		}

		private static WatchRowsBeforeMark ReadWatchRows(SqliteConnection conn, SqliteTransaction? txn, string filePath)
		{
			WatchHistoryRow? history = null;
			RecoveredPositionRow? position = null;
			using (var cmd = new SqliteCommand("SELECT Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint FROM WatchHistory WHERE FilePath = @Path;", conn, txn))
			{
				cmd.Parameters.AddWithValue("@Path", filePath);
				using var reader = cmd.ExecuteReader();
				if (reader.Read()) history = new WatchHistoryRow(filePath, ReadInt64OrZero(reader, 0) != 0, ReadStringOrEmpty(reader, 1), ReadStringOrEmpty(reader, 2), ReadStringOrEmpty(reader, 3));
			}
			using (var cmd = new SqliteCommand("SELECT PositionMs, DurationMs, UpdatedUtc, ContentFingerprint FROM PlaybackPositions WHERE FilePath = @Path;", conn, txn))
			{
				cmd.Parameters.AddWithValue("@Path", filePath);
				using var reader = cmd.ExecuteReader();
				if (reader.Read()) position = new RecoveredPositionRow(filePath, ReadInt64OrZero(reader, 0), ReadInt64OrZero(reader, 1), ReadStringOrEmpty(reader, 2), ReadStringOrEmpty(reader, 3));
			}
			return new WatchRowsBeforeMark(filePath, history, position);
		}

		/// <summary>The row is a mark, and not from playing, which sets both times.</summary>
		private static bool WasMarkedSeenSince(SqliteConnection conn, SqliteTransaction txn, string filePath, DateTime sinceUtc)
		{
			using var cmd = new SqliteCommand("SELECT 1 FROM WatchHistory WHERE FilePath = @Path AND Seen <> 0 AND UpdatedUtc > @Since AND UpdatedUtc <> LastPlayedUtc;", conn, txn);
			cmd.Parameters.AddWithValue("@Path", filePath);
			cmd.Parameters.AddWithValue("@Since", sinceUtc.ToString("O"));
			return cmd.ExecuteScalar() != null;
		}

		/// <summary>A video that ran for less than the shortest place to go on from was only looked at, and nothing changes.</summary>
		private static void SaveWatched(SqliteConnection conn, SqliteTransaction txn, string filePath, long positionMs, long durationMs, string fingerprint, bool reachedEnd)
		{
			bool isSeen = reachedEnd || PlaybackResumePolicy.IsAtEnd(positionMs, durationMs);
			if (!isSeen && positionMs < PlaybackResumePolicy.MinResumeMs) return;
			string now = DateTime.UtcNow.ToString("O");
			using var cmd = new SqliteCommand(@"
				INSERT INTO WatchHistory (FilePath, Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint)
				VALUES (@Path, @Seen, @Now, @Now, @Fp)
				ON CONFLICT(FilePath) DO UPDATE SET
					Seen = MAX(WatchHistory.Seen, excluded.Seen),
					LastPlayedUtc = excluded.LastPlayedUtc,
					UpdatedUtc = excluded.UpdatedUtc,
					ContentFingerprint = CASE
						WHEN excluded.ContentFingerprint != '' THEN excluded.ContentFingerprint
						ELSE WatchHistory.ContentFingerprint
					END;", conn, txn);
			cmd.Parameters.AddWithValue("@Path", filePath);
			cmd.Parameters.AddWithValue("@Seen", isSeen ? 1 : 0);
			cmd.Parameters.AddWithValue("@Now", now);
			cmd.Parameters.AddWithValue("@Fp", fingerprint);
			cmd.ExecuteNonQuery();
		}

		/// <summary>
		/// Marks videos as seen or as new, which takes the place to go on from away. The day of the last playing stays.
		/// Gives the time of the mark and what the rows were before, for <see cref="TakeBackWatchMarkAsync"/>.
		/// </summary>
		internal Task<(string MarkedUtc, List<WatchRowsBeforeMark> Before)> MarkWatchedAsync(IReadOnlyList<string> filePaths, bool isSeen) =>
			RunLockedAsync("MarkWatched", (string.Empty, new List<WatchRowsBeforeMark>()), conn =>
			{
				var before = new List<WatchRowsBeforeMark>(filePaths.Count);
				string now = DateTime.UtcNow.ToString("O");
				using var txn = conn.BeginTransaction();
				using var mark = new SqliteCommand(@"
					DELETE FROM PlaybackPositions WHERE FilePath = @Path;
					INSERT INTO WatchHistory (FilePath, Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint)
					VALUES (@Path, @Seen, @LastPlayed, @Now, @Fp)
					ON CONFLICT(FilePath) DO UPDATE SET Seen = excluded.Seen, LastPlayedUtc = excluded.LastPlayedUtc, UpdatedUtc = excluded.UpdatedUtc;", conn, txn);
				var path = mark.Parameters.Add("@Path", SqliteType.Text);
				var lastPlayed = mark.Parameters.Add("@LastPlayed", SqliteType.Text);
				var fingerprint = mark.Parameters.Add("@Fp", SqliteType.Text);
				mark.Parameters.AddWithValue("@Seen", isSeen ? 1 : 0);
				mark.Parameters.AddWithValue("@Now", now);
				foreach (var filePath in filePaths)
				{
					var rows = ReadWatchRows(conn, txn, filePath);
					before.Add(rows);
					path.Value = filePath;
					// The place of an older version is the only sign of when it played the video.
					string historyDay = rows.History?.LastPlayedUtc ?? string.Empty;
					string positionDay = rows.Position?.UpdatedUtc ?? string.Empty;
					lastPlayed.Value = string.CompareOrdinal(historyDay, positionDay) >= 0 ? historyDay : positionDay;
					fingerprint.Value = rows.Position?.ContentFingerprint ?? string.Empty;
					mark.ExecuteNonQuery();
				}
				txn.Commit();
				return (now, before);
			}, CorruptionHandling.RecoverAndRetry);

		/// <summary>Puts the rows back as they were before the mark, except for videos that were played since.</summary>
		internal Task<int> TakeBackWatchMarkAsync(string markedUtc, IReadOnlyList<WatchRowsBeforeMark> before) =>
			RunLockedAsync("TakeBackWatchMark", 0, conn =>
			{
				int changed = 0;
				using var txn = conn.BeginTransaction();
				using var remove = new SqliteCommand("DELETE FROM WatchHistory WHERE FilePath = @Path AND UpdatedUtc = @MarkedUtc;", conn, txn);
				var path = remove.Parameters.Add("@Path", SqliteType.Text);
				remove.Parameters.AddWithValue("@MarkedUtc", markedUtc);
				foreach (var rows in before)
				{
					path.Value = rows.FilePath;
					if (remove.ExecuteNonQuery() == 0) continue;
					changed++;
					if (rows.History is { } history) InsertWatchHistory(conn, txn, new[] { history });
					if (rows.Position is { } position) InsertPositions(conn, txn, new[] { position });
				}
				txn.Commit();
				return changed;
			}, CorruptionHandling.RecoverAndRetry);

		private static int InsertWatchHistory(SqliteConnection conn, SqliteTransaction txn, IReadOnlyCollection<WatchHistoryRow> rows)
		{
			using var insert = new SqliteCommand(@"
				INSERT OR REPLACE INTO WatchHistory (FilePath, Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint)
				VALUES (@Path, @Seen, @LastPlayed, @Updated, @Fp);", conn, txn);
			var path = insert.Parameters.Add("@Path", SqliteType.Text);
			var seen = insert.Parameters.Add("@Seen", SqliteType.Integer);
			var lastPlayed = insert.Parameters.Add("@LastPlayed", SqliteType.Text);
			var updated = insert.Parameters.Add("@Updated", SqliteType.Text);
			var fingerprint = insert.Parameters.Add("@Fp", SqliteType.Text);
			foreach (var row in rows)
			{
				path.Value = row.FilePath;
				seen.Value = row.Seen ? 1 : 0;
				lastPlayed.Value = row.LastPlayedUtc;
				updated.Value = row.UpdatedUtc;
				fingerprint.Value = row.ContentFingerprint;
				insert.ExecuteNonQuery();
			}
			return rows.Count;
		}

		private static int InsertPositions(SqliteConnection conn, SqliteTransaction txn, IReadOnlyCollection<RecoveredPositionRow> rows)
		{
			using var insert = new SqliteCommand(@"
				INSERT OR REPLACE INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint)
				VALUES (@Path, @Position, @Duration, @Updated, @Fp);", conn, txn);
			var path = insert.Parameters.Add("@Path", SqliteType.Text);
			var position = insert.Parameters.Add("@Position", SqliteType.Integer);
			var duration = insert.Parameters.Add("@Duration", SqliteType.Integer);
			var updated = insert.Parameters.Add("@Updated", SqliteType.Text);
			var fingerprint = insert.Parameters.Add("@Fp", SqliteType.Text);
			foreach (var row in rows)
			{
				path.Value = row.FilePath;
				position.Value = row.PositionMs;
				duration.Value = row.DurationMs;
				updated.Value = row.UpdatedUtc;
				fingerprint.Value = row.ContentFingerprint;
				insert.ExecuteNonQuery();
			}
			return rows.Count;
		}

		/// <summary>Moves the row of a video to its new path. Of two rows, the one that was changed last stays.</summary>
		private static SqliteCommand CreateRelinkWatchHistory(SqliteConnection conn, SqliteTransaction txn)
		{
			var relink = new SqliteCommand(@"
				DELETE FROM WatchHistory WHERE FilePath = @NewPath
					AND UpdatedUtc < (SELECT o.UpdatedUtc FROM WatchHistory o WHERE o.FilePath = @OldPath);
				DELETE FROM WatchHistory WHERE FilePath = @OldPath
					AND EXISTS (SELECT 1 FROM WatchHistory n WHERE n.FilePath = @NewPath);
				UPDATE WatchHistory SET FilePath = @NewPath WHERE FilePath = @OldPath;
				SELECT changes();", conn, txn);
			relink.Parameters.Add("@OldPath", SqliteType.Text);
			relink.Parameters.Add("@NewPath", SqliteType.Text);
			return relink;
		}

		private static int RelinkWatchHistory(SqliteCommand relink, string oldPath, string newPath)
		{
			relink.Parameters["@OldPath"].Value = oldPath;
			relink.Parameters["@NewPath"].Value = newPath;
			return Convert.ToInt32(relink.ExecuteScalar());
		}

		private static void ReadRecoverableWatchHistory(SqliteConnection conn, List<WatchHistoryRow> rows, ref bool anySchemaReadable, ref RecoveryTables failedTables)
		{
			var columns = GetExistingColumns(conn, "WatchHistory", out bool metaFailed);
			// Files of older versions do not have the table.
			if (metaFailed || columns.Count == 0) failedTables |= RecoveryTables.WatchHistory;
			if (columns.Count == 0) return;
			anySchemaReadable = true;

			const string select = "SELECT FilePath, Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint FROM WatchHistory ORDER BY rowid";
			var found = new Dictionary<string, WatchHistoryRow>(StringComparer.OrdinalIgnoreCase);
			if (!ReadWatchHistoryScan(conn, $"{select} ASC;", found))
			{
				failedTables |= RecoveryTables.WatchHistory;
				_ = ReadWatchHistoryScan(conn, $"{select} DESC;", found);
			}
			rows.AddRange(found.Values);
		}

		private static bool ReadWatchHistoryScan(SqliteConnection conn, string sql, Dictionary<string, WatchHistoryRow> found)
		{
			try
			{
				using var cmd = new SqliteCommand(sql, conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					var path = ReadStringOrEmpty(reader, 0);
					if (string.IsNullOrWhiteSpace(path)) continue;
					found.TryAdd(path, new WatchHistoryRow(path, ReadInt64OrZero(reader, 1) != 0, ReadStringOrEmpty(reader, 2), ReadStringOrEmpty(reader, 3), ReadStringOrEmpty(reader, 4)));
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
