using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	/// <summary>
	/// The order that the user gave the list. It has a table of its own, because version 1.21 writes rows of MediaFiles
	/// anew and would leave a column there empty.
	/// </summary>
	public sealed partial class PlaylistDatabase
	{
		internal readonly record struct OwnOrderRow(string FilePath, double Place);

		internal int LastRecoveredOwnOrderCountForTests { get; private set; }

		// With the trigger, a place also goes with its video when version 1.21 relinks a moved folder.
		private const string CreateOwnOrderSql = @"
			CREATE TABLE IF NOT EXISTS OwnOrder (
				FilePath TEXT PRIMARY KEY COLLATE NOCASE,
				Place REAL NOT NULL
			);
			CREATE TRIGGER IF NOT EXISTS OwnOrderFollowsPath AFTER UPDATE OF FilePath ON MediaFiles
			BEGIN
				UPDATE OR REPLACE OwnOrder SET FilePath = new.FilePath WHERE FilePath = old.FilePath;
			END;";

		internal Task<Dictionary<string, double>> GetOwnOrderAsync() =>
			RunLockedAsync("GetOwnOrder", new Dictionary<string, double>(), conn =>
			{
				var places = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
				ReadOwnOrderRows(conn, "ASC", places);
				return places;
			}, CorruptionHandling.RecoverAndRetry);

		internal Task<bool> SaveOwnOrderAsync(IReadOnlyList<OwnOrderRow> changed, IReadOnlyList<string> removed) =>
			RunLockedAsync("SaveOwnOrder", false, conn =>
			{
				using var txn = conn.BeginTransaction();
				InsertOwnOrder(conn, txn, changed);
				using var delete = new SqliteCommand("DELETE FROM OwnOrder WHERE FilePath = @Path;", conn, txn);
				var path = delete.Parameters.Add("@Path", SqliteType.Text);
				foreach (var filePath in removed)
				{
					path.Value = filePath;
					delete.ExecuteNonQuery();
				}
				txn.Commit();
				return true;
			}, CorruptionHandling.RecoverAndRetry);

		private static int InsertOwnOrder(SqliteConnection conn, SqliteTransaction txn, IReadOnlyList<OwnOrderRow> rows)
		{
			using var insert = new SqliteCommand("INSERT OR REPLACE INTO OwnOrder (FilePath, Place) VALUES (@Path, @Place);", conn, txn);
			var path = insert.Parameters.Add("@Path", SqliteType.Text);
			var place = insert.Parameters.Add("@Place", SqliteType.Real);
			foreach (var row in rows)
			{
				path.Value = row.FilePath;
				place.Value = row.Place;
				insert.ExecuteNonQuery();
			}
			return rows.Count;
		}

		private static void ReadOwnOrderRows(SqliteConnection conn, string direction, Dictionary<string, double> places)
		{
			using var cmd = new SqliteCommand($"SELECT FilePath, Place FROM OwnOrder ORDER BY rowid {direction};", conn);
			using var reader = cmd.ExecuteReader();
			while (reader.Read()) places.TryAdd(reader.GetString(0), reader.GetDouble(1));
		}

		private static void ReadRecoverableOwnOrder(SqliteConnection conn, List<OwnOrderRow> rows, ref bool anySchemaReadable, ref RecoveryTables failedTables)
		{
			var columns = GetExistingColumns(conn, "OwnOrder", out bool metaFailed);
			// Files of older versions do not have the table.
			if (metaFailed || columns.Count == 0) failedTables |= RecoveryTables.OwnOrder;
			if (columns.Count == 0) return;
			anySchemaReadable = true;
			var places = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
			// Behind a damaged page, the rows can still be read from the other end.
			foreach (var direction in new[] { "ASC", "DESC" })
			{
				try
				{
					ReadOwnOrderRows(conn, direction, places);
					break;
				}
				catch (SqliteException)
				{
					failedTables |= RecoveryTables.OwnOrder;
				}
			}
			rows.AddRange(places.Select(pair => new OwnOrderRow(pair.Key, pair.Value)));
		}
	}
}
