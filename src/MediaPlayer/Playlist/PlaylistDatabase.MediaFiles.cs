using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	/// <summary>The entries of the playlist.</summary>
	public sealed partial class PlaylistDatabase
	{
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
	}
}
