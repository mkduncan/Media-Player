using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	public sealed partial class PlaylistDatabase : IDisposable
	{
		private static readonly byte[] SqliteHeaderMagic = Encoding.ASCII.GetBytes("SQLite format 3\0");

		[Flags]
		private enum RecoveryTables
		{
			None = 0,
			MediaFiles = 1,
			Bookmarks = 2,
			Positions = 4,
			TrackPreferences = 8,
			WatchHistory = 16,
			OwnOrder = 32,
			All = MediaFiles | Bookmarks | Positions | TrackPreferences | WatchHistory | OwnOrder
		}

		internal sealed record RecoveredBookmarkRow(long Id, string FilePath, string Name, long PositionMs, string CreatedUtc, string ContentFingerprint);
		internal sealed record RecoveredPositionRow(string FilePath, long PositionMs, long DurationMs, string UpdatedUtc, string ContentFingerprint);
		internal sealed record RecoveredTrackPreferenceRow(
			string FilePath,
			int? AudioTrackId,
			int? AudioTrackIndex,
			string AudioTrackName,
			int? SubtitleTrackId,
			int? SubtitleTrackIndex,
			string SubtitleTrackName,
			string ExternalSubtitlePath,
			int AudioDelayMs,
			int SubtitleDelayMs,
			string UpdatedUtc,
			string ContentFingerprint);
		internal sealed record RecoveredMediaFileRow(
			long RowId,
			string FilePath,
			string Filename,
			string Directory,
			long DurationMs,
			string LastPlayed,
			string FaceScanHash,
			string FaceSubjectsSummary,
			string Metadata);

		private void RecoverFromPostOpenCorruption(SqliteException ex)
		{
			Logger.Log(Logger.Level.Warning, $"Playlist database corruption detected after open ({ex.Message}); quarantining and recreating {_dbPath}");
			CloseConnection();
			var (quarantinedDb, quarantinedWal) = QuarantineCorruptDatabaseFilesCore(_dbPath);
			OpenAndInitializeSchema();
			var (recoveredBookmarks, recoveredPositions, recoveredTrackPrefs, recoveredMediaFiles) = RecoverAllFromQuarantinedCopy(quarantinedDb, quarantinedWal);
			LastRecoveryCountsForTests = (recoveredBookmarks, recoveredPositions);
			LastRecoveredTrackPreferencesCountForTests = recoveredTrackPrefs;
			LastRecoveredMediaFilesCountForTests = recoveredMediaFiles;
			var notice = BuildQuarantineNotice(_dbPath, recoveredBookmarks, recoveredPositions, recoveredTrackPrefs, recoveredMediaFiles);
			StartupQuarantineNotice = notice;
			DatabaseQuarantined?.Invoke(notice);
		}

		private static bool IsCorruptionError(SqliteException ex) =>
			ex.SqliteErrorCode is 11 or 26;

		private void CloseConnection()
		{
			try { _connection?.Close(); } catch { }
			try { _connection?.Dispose(); } catch { }
			_connection = null;
		}

		private static void QuarantineCorruptDatabaseFiles(string dbPath) =>
			_ = QuarantineCorruptDatabaseFilesCore(dbPath);

		internal static (string? QuarantinedDbPath, string? QuarantinedWalPath) QuarantineCorruptDatabaseFilesCore(string dbPath)
		{
			var suffix = $".corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
			string? quarantinedDbPath = null;
			string? quarantinedWalPath = null;
			foreach (var candidate in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
			{
				if (!File.Exists(candidate)) continue;
				try
				{
					var dest = candidate + suffix;
					File.Move(candidate, dest, overwrite: true);
					if (string.Equals(candidate, dbPath, StringComparison.OrdinalIgnoreCase))
					{
						quarantinedDbPath = dest;
					}
					else if (string.Equals(candidate, dbPath + "-wal", StringComparison.OrdinalIgnoreCase))
					{
						quarantinedWalPath = dest;
					}
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					try { File.Delete(candidate); } catch { }
					Logger.Log(Logger.Level.Debug, $"Corrupt database cleanup for {Path.GetFileName(candidate)}: {ex.Message}");
				}
			}

			return (quarantinedDbPath, quarantinedWalPath);
		}

		internal static string BuildQuarantineNotice(string dbPath, int recoveredBookmarks, int recoveredPositions) =>
			BuildQuarantineNotice(dbPath, recoveredBookmarks, recoveredPositions, 0, 0);

		internal static string BuildQuarantineNotice(string dbPath, int recoveredBookmarks, int recoveredPositions, int recoveredTrackPreferences) =>
			BuildQuarantineNotice(dbPath, recoveredBookmarks, recoveredPositions, recoveredTrackPreferences, 0);

		internal static string BuildQuarantineNotice(string dbPath, int recoveredBookmarks, int recoveredPositions, int recoveredTrackPreferences, int recoveredMediaFiles)
		{
			var fileName = Path.GetFileName(dbPath);
			if (recoveredBookmarks <= 0 && recoveredPositions <= 0 && recoveredTrackPreferences <= 0 && recoveredMediaFiles <= 0)
			{
				return UiStrings.Format("Db_PlaylistQuarantined", fileName);
			}

			var bmText = UiStrings.Format(recoveredBookmarks == 1 ? "Db_BookmarkSingular" : "Db_BookmarkPlural", recoveredBookmarks);
			var posText = UiStrings.Format(recoveredPositions == 1 ? "Db_ResumePositionSingular" : "Db_ResumePositionPlural", recoveredPositions);
			if (recoveredMediaFiles <= 0)
			{
				if (recoveredTrackPreferences <= 0)
				{
					return UiStrings.Format("Db_PlaylistQuarantinedRecovered", fileName, bmText, posText);
				}

				var tpOnlyText = UiStrings.Format(recoveredTrackPreferences == 1 ? "Db_TrackPreferenceSingular" : "Db_TrackPreferencePlural", recoveredTrackPreferences);
				return UiStrings.Format("Db_PlaylistQuarantinedRecoveredWithTracks", fileName, bmText, posText, tpOnlyText);
			}

			var plText = UiStrings.Format(recoveredMediaFiles == 1 ? "Db_PlaylistEntrySingular" : "Db_PlaylistEntryPlural", recoveredMediaFiles);
			if (recoveredTrackPreferences <= 0)
			{
				return UiStrings.Format("Db_PlaylistQuarantinedRecoveredWithPlaylist", fileName, plText, bmText, posText);
			}

			var tpText = UiStrings.Format(recoveredTrackPreferences == 1 ? "Db_TrackPreferenceSingular" : "Db_TrackPreferencePlural", recoveredTrackPreferences);
			return UiStrings.Format("Db_PlaylistQuarantinedRecoveredAll", fileName, plText, bmText, posText, tpText);
		}

		internal (int Bookmarks, int ResumePositions) RecoverBookmarksAndPositionsFromQuarantinedCopy(string? quarantinedDbPath, string? quarantinedWalPath)
		{
			var (bm, pos, _, _) = RecoverAllFromQuarantinedCopy(quarantinedDbPath, quarantinedWalPath);
			return (bm, pos);
		}

		internal (int Bookmarks, int ResumePositions, int TrackPreferences, int MediaFiles) RecoverAllFromQuarantinedCopy(string? quarantinedDbPath, string? quarantinedWalPath)
		{
			if (_connection == null || string.IsNullOrWhiteSpace(quarantinedDbPath) || !File.Exists(quarantinedDbPath))
			{
				return (0, 0, 0, 0);
			}

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp-dbrec-{Guid.NewGuid():N}");
			try
			{
				Directory.CreateDirectory(tempDir);
				var tempDbPath = Path.Combine(tempDir, "recover.db");
				bool hasWal = !string.IsNullOrWhiteSpace(quarantinedWalPath) && File.Exists(quarantinedWalPath);

				var bookmarks = new List<RecoveredBookmarkRow>();
				var positions = new List<RecoveredPositionRow>();
				var trackPreferences = new List<RecoveredTrackPreferenceRow>();
				var mediaFiles = new List<RecoveredMediaFileRow>();
				var watchHistory = new List<WatchHistoryRow>();
				var ownOrder = new List<OwnOrderRow>();

				bool AnyRecovered() => bookmarks.Count > 0 || positions.Count > 0 || trackPreferences.Count > 0 || mediaFiles.Count > 0 || watchHistory.Count > 0 || ownOrder.Count > 0;

				void CopyToTemp(bool includeWal)
				{
					CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal);
					TryRepairSqliteHeaderMagic(tempDbPath);
				}

				// SQL reads what it can, and the undamaged pages add the rest of every table that SQL could not read to the
				// end: rows between two damaged pages, or all rows when sqlite_master is unreadable.
				RecoveryTables ReadState(
					bool includeWal,
					List<RecoveredBookmarkRow> bm,
					List<RecoveredPositionRow> pos,
					List<RecoveredTrackPreferenceRow> tp,
					List<RecoveredMediaFileRow> mf,
					List<WatchHistoryRow> wh,
					List<OwnOrderRow> own)
				{
					CopyToTemp(includeWal);
					if (!TryReadRecoverableRows(tempDbPath, bm, pos, tp, mf, wh, own, out var failedTables))
					{
						failedTables = RecoveryTables.All;
					}
					if (failedTables != RecoveryTables.None)
					{
						CopyToTemp(includeWal);
						SqliteBtreeFallbackReader.AddMissingRows(
							tempDbPath,
							failedTables.HasFlag(RecoveryTables.Bookmarks) ? bm : null,
							failedTables.HasFlag(RecoveryTables.Positions) ? pos : null,
							failedTables.HasFlag(RecoveryTables.TrackPreferences) ? tp : null,
							failedTables.HasFlag(RecoveryTables.MediaFiles) ? mf : null,
							failedTables.HasFlag(RecoveryTables.WatchHistory) ? wh : null,
							failedTables.HasFlag(RecoveryTables.OwnOrder) ? own : null);
					}
					return failedTables;
				}

				// The newest state is the database with its -wal. The main file alone is older, and only fills the gaps that
				// damage leaves in the newest state.
				var failed = ReadState(hasWal, bookmarks, positions, trackPreferences, mediaFiles, watchHistory, ownOrder);
				if (hasWal && failed != RecoveryTables.None)
				{
					var olderBookmarks = new List<RecoveredBookmarkRow>();
					var olderPositions = new List<RecoveredPositionRow>();
					var olderTrackPreferences = new List<RecoveredTrackPreferenceRow>();
					var olderMediaFiles = new List<RecoveredMediaFileRow>();
					var olderWatchHistory = new List<WatchHistoryRow>();
					var olderOwnOrder = new List<OwnOrderRow>();
					ReadState(false, olderBookmarks, olderPositions, olderTrackPreferences, olderMediaFiles, olderWatchHistory, olderOwnOrder);

					CopyToTemp(includeWal: true);
					using var newest = new SqliteConnection($"Data Source={tempDbPath};Pooling=False");
					newest.Open();
					using (var checkCells = new SqliteCommand(CellSizeCheckSql, newest))
					{
						checkCells.ExecuteNonQuery();
					}
					if (failed.HasFlag(RecoveryTables.Bookmarks))
					{
						AddOlderRows(newest, "SELECT 1 FROM Bookmarks WHERE rowid = @key;", bookmarks, olderBookmarks, b => b.Id, null);
						bookmarks.Sort((a, b) => a.Id.CompareTo(b.Id));
					}
					if (failed.HasFlag(RecoveryTables.Positions))
					{
						AddOlderRows(newest, "SELECT 1 FROM PlaybackPositions WHERE FilePath = @key;", positions, olderPositions, p => p.FilePath, StringComparer.OrdinalIgnoreCase);
					}
					if (failed.HasFlag(RecoveryTables.TrackPreferences))
					{
						AddOlderRows(newest, "SELECT 1 FROM MediaTrackPreferences WHERE FilePath = @key;", trackPreferences, olderTrackPreferences, t => t.FilePath, StringComparer.OrdinalIgnoreCase);
					}
					if (failed.HasFlag(RecoveryTables.MediaFiles))
					{
						AddOlderRows(newest, "SELECT 1 FROM MediaFiles WHERE FilePath = @key AND InPlaylist <> 0;", mediaFiles, olderMediaFiles, m => m.FilePath, StringComparer.OrdinalIgnoreCase);
						mediaFiles.Sort((a, b) => a.RowId.CompareTo(b.RowId));
					}
					if (failed.HasFlag(RecoveryTables.WatchHistory))
					{
						AddOlderRows(newest, "SELECT 1 FROM WatchHistory WHERE FilePath = @key;", watchHistory, olderWatchHistory, w => w.FilePath, StringComparer.OrdinalIgnoreCase);
					}
					if (failed.HasFlag(RecoveryTables.OwnOrder))
					{
						AddOlderRows(newest, "SELECT 1 FROM OwnOrder WHERE FilePath = @key;", ownOrder, olderOwnOrder, o => o.FilePath, StringComparer.OrdinalIgnoreCase);
					}
				}

				if (!AnyRecovered())
				{
					return (0, 0, 0, 0);
				}

				int insertedBookmarks = 0;
				int insertedPositions;
				int insertedTrackPreferences = 0;
				int insertedMediaFiles = 0;
				int insertedWatchHistory;
				using (var txn = _connection.BeginTransaction())
				{
					if (mediaFiles.Count > 0)
					{
						using var insMf = new SqliteCommand(@"
							INSERT OR IGNORE INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist)
							VALUES (@FilePath, @Filename, @Directory, @DurationMs, @LastPlayed, @FaceScanHash, @FaceSubjectsSummary, @Metadata, 1);",
							_connection, txn);
						var pPath = insMf.Parameters.Add("@FilePath", SqliteType.Text);
						var pFilename = insMf.Parameters.Add("@Filename", SqliteType.Text);
						var pDir = insMf.Parameters.Add("@Directory", SqliteType.Text);
						var pDur = insMf.Parameters.Add("@DurationMs", SqliteType.Integer);
						var pLastPlayed = insMf.Parameters.Add("@LastPlayed", SqliteType.Text);
						var pHash = insMf.Parameters.Add("@FaceScanHash", SqliteType.Text);
						var pSubj = insMf.Parameters.Add("@FaceSubjectsSummary", SqliteType.Text);
						var pMeta = insMf.Parameters.Add("@Metadata", SqliteType.Text);
						foreach (var mf in mediaFiles)
						{
							pPath.Value = mf.FilePath;
							pFilename.Value = mf.Filename;
							pDir.Value = mf.Directory;
							pDur.Value = mf.DurationMs;
							pLastPlayed.Value = mf.LastPlayed;
							pHash.Value = mf.FaceScanHash;
							pSubj.Value = mf.FaceSubjectsSummary;
							pMeta.Value = mf.Metadata;
							if (insMf.ExecuteNonQuery() > 0)
							{
								insertedMediaFiles++;
							}
						}
					}

					if (bookmarks.Count > 0)
					{
						using var insBmWithId = new SqliteCommand(
							"INSERT OR IGNORE INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@Id, @FilePath, @Name, @PositionMs, @CreatedUtc, @Fp);",
							_connection, txn);
						var pIdW = insBmWithId.Parameters.Add("@Id", SqliteType.Integer);
						var pPathW = insBmWithId.Parameters.Add("@FilePath", SqliteType.Text);
						var pNameW = insBmWithId.Parameters.Add("@Name", SqliteType.Text);
						var pPosW = insBmWithId.Parameters.Add("@PositionMs", SqliteType.Integer);
						var pCreatedW = insBmWithId.Parameters.Add("@CreatedUtc", SqliteType.Text);
						var pFpW = insBmWithId.Parameters.Add("@Fp", SqliteType.Text);

						using var insBmAuto = new SqliteCommand(
							"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@FilePath, @Name, @PositionMs, @CreatedUtc, @Fp);",
							_connection, txn);
						var pPathA = insBmAuto.Parameters.Add("@FilePath", SqliteType.Text);
						var pNameA = insBmAuto.Parameters.Add("@Name", SqliteType.Text);
						var pPosA = insBmAuto.Parameters.Add("@PositionMs", SqliteType.Integer);
						var pCreatedA = insBmAuto.Parameters.Add("@CreatedUtc", SqliteType.Text);
						var pFpA = insBmAuto.Parameters.Add("@Fp", SqliteType.Text);

						foreach (var bm in bookmarks)
						{
							if (bm.Id > 0)
							{
								pIdW.Value = bm.Id;
								pPathW.Value = bm.FilePath;
								pNameW.Value = bm.Name;
								pPosW.Value = bm.PositionMs;
								pCreatedW.Value = bm.CreatedUtc;
								pFpW.Value = bm.ContentFingerprint;
								if (insBmWithId.ExecuteNonQuery() > 0)
								{
									insertedBookmarks++;
								}
							}
							else
							{
								pPathA.Value = bm.FilePath;
								pNameA.Value = bm.Name;
								pPosA.Value = bm.PositionMs;
								pCreatedA.Value = bm.CreatedUtc;
								pFpA.Value = bm.ContentFingerprint;
								insBmAuto.ExecuteNonQuery();
								insertedBookmarks++;
							}
						}
					}

					insertedPositions = InsertPositions(_connection, txn, positions);

					if (trackPreferences.Count > 0)
					{
						using var insTp = new SqliteCommand(@"
							INSERT INTO MediaTrackPreferences (
								FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName,
								SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath,
								AudioDelayMs, SubtitleDelayMs, UpdatedUtc, ContentFingerprint)
							VALUES (
								@FilePath, @AudioTrackId, @AudioTrackIndex, @AudioTrackName,
								@SubtitleTrackId, @SubtitleTrackIndex, @SubtitleTrackName, @ExternalSubtitlePath,
								@AudioDelayMs, @SubtitleDelayMs, @UpdatedUtc, @Fp)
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
								ContentFingerprint = excluded.ContentFingerprint;",
							_connection, txn);
						var pPath = insTp.Parameters.Add("@FilePath", SqliteType.Text);
						var pAudioId = insTp.Parameters.Add("@AudioTrackId", SqliteType.Integer);
						var pAudioIdx = insTp.Parameters.Add("@AudioTrackIndex", SqliteType.Integer);
						var pAudioName = insTp.Parameters.Add("@AudioTrackName", SqliteType.Text);
						var pSubId = insTp.Parameters.Add("@SubtitleTrackId", SqliteType.Integer);
						var pSubIdx = insTp.Parameters.Add("@SubtitleTrackIndex", SqliteType.Integer);
						var pSubName = insTp.Parameters.Add("@SubtitleTrackName", SqliteType.Text);
						var pExtSub = insTp.Parameters.Add("@ExternalSubtitlePath", SqliteType.Text);
						var pAudioDelay = insTp.Parameters.Add("@AudioDelayMs", SqliteType.Integer);
						var pSubDelay = insTp.Parameters.Add("@SubtitleDelayMs", SqliteType.Integer);
						var pUpdated = insTp.Parameters.Add("@UpdatedUtc", SqliteType.Text);
						var pFp = insTp.Parameters.Add("@Fp", SqliteType.Text);
						foreach (var tp in trackPreferences)
						{
							pPath.Value = tp.FilePath;
							pAudioId.Value = (object?)tp.AudioTrackId ?? DBNull.Value;
							pAudioIdx.Value = (object?)tp.AudioTrackIndex ?? DBNull.Value;
							pAudioName.Value = tp.AudioTrackName;
							pSubId.Value = (object?)tp.SubtitleTrackId ?? DBNull.Value;
							pSubIdx.Value = (object?)tp.SubtitleTrackIndex ?? DBNull.Value;
							pSubName.Value = tp.SubtitleTrackName;
							pExtSub.Value = tp.ExternalSubtitlePath;
							pAudioDelay.Value = tp.AudioDelayMs;
							pSubDelay.Value = tp.SubtitleDelayMs;
							pUpdated.Value = tp.UpdatedUtc;
							pFp.Value = tp.ContentFingerprint;
							insTp.ExecuteNonQuery();
							insertedTrackPreferences++;
						}
					}

					insertedWatchHistory = InsertWatchHistory(_connection, txn, watchHistory);
					LastRecoveredOwnOrderCountForTests = InsertOwnOrder(_connection, txn, ownOrder);
					txn.Commit();
				}

				LastRecoveredWatchHistoryCountForTests = insertedWatchHistory;
				Logger.Log(Logger.Level.Info, $"Recovered what was seen of {insertedWatchHistory} video(s) from quarantined database copy.");
				if (insertedMediaFiles > 0)
				{
					if (insertedTrackPreferences > 0)
					{
						Logger.Log(Logger.Level.Info, $"Recovered {insertedMediaFiles} playlist entry(ies), {insertedBookmarks} bookmark(s), {insertedPositions} resume position(s), and {insertedTrackPreferences} track preference(s) from quarantined database copy.");
					}
					else
					{
						Logger.Log(Logger.Level.Info, $"Recovered {insertedMediaFiles} playlist entry(ies), {insertedBookmarks} bookmark(s), and {insertedPositions} resume position(s) from quarantined database copy.");
					}
				}
				else if (insertedTrackPreferences > 0)
				{
					Logger.Log(Logger.Level.Info, $"Recovered {insertedBookmarks} bookmark(s), {insertedPositions} resume position(s), and {insertedTrackPreferences} track preference(s) from quarantined database copy.");
				}
				else
				{
					Logger.Log(Logger.Level.Info, $"Recovered {insertedBookmarks} bookmark(s) and {insertedPositions} resume position(s) from quarantined database copy.");
				}
				return (insertedBookmarks, insertedPositions, insertedTrackPreferences, insertedMediaFiles);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Bookmark and resume position recovery skipped: {ex.Message}");
				return (0, 0, 0, 0);
			}
			finally
			{
				try
				{
					if (Directory.Exists(tempDir))
					{
						Directory.Delete(tempDir, recursive: true);
					}
				}
				catch
				{
					// Best-effort temp cleanup.
				}
			}
		}

		// Without this check, SQLite can read past a damaged cell without an error, and the row would seem to be missing.
		private const string CellSizeCheckSql = "PRAGMA cell_size_check = ON;";

		/// <summary>
		/// Adds the older rows that the newest state lacks because of damage. When it can look a row up and does not have it,
		/// the row was removed and is not added; when the lookup meets damage, the row is added.
		/// </summary>
		private static void AddOlderRows<TRow, TKey>(
			SqliteConnection newest,
			string lookupSql,
			List<TRow> rows,
			List<TRow> olderRows,
			Func<TRow, TKey> keyOf,
			IEqualityComparer<TKey>? comparer)
		{
			var known = rows.Select(keyOf).ToHashSet(comparer);
			foreach (var row in olderRows)
			{
				if (!known.Add(keyOf(row)))
				{
					continue;
				}

				bool removed = false;
				try
				{
					using var lookup = new SqliteCommand(lookupSql, newest);
					lookup.Parameters.AddWithValue("@key", keyOf(row));
					removed = lookup.ExecuteScalar() == null;
				}
				catch (SqliteException)
				{
				}
				if (!removed)
				{
					rows.Add(row);
				}
			}
		}

		internal static void CopyDatabaseToTemp(string srcDbPath, string? srcWalPath, string tempDbPath, bool includeWal)
		{
			foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
			{
				var stale = tempDbPath + suffix;
				if (File.Exists(stale))
				{
					try { File.Delete(stale); } catch { }
				}
			}

			File.Copy(srcDbPath, tempDbPath, overwrite: true);
			if (includeWal && !string.IsNullOrWhiteSpace(srcWalPath) && File.Exists(srcWalPath))
			{
				File.Copy(srcWalPath, tempDbPath + "-wal", overwrite: true);
			}
		}

		internal static bool TryRepairSqliteHeaderMagic(string tempDbPath)
		{
			var info = new FileInfo(tempDbPath);
			if (!info.Exists || info.Length < 4096)
			{
				return false;
			}

			using var fs = new FileStream(tempDbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			var header = new byte[20];
			if (fs.Read(header, 0, header.Length) < header.Length)
			{
				return false;
			}

			bool magicMatches = true;
			for (int i = 0; i < SqliteHeaderMagic.Length; i++)
			{
				if (header[i] != SqliteHeaderMagic[i])
				{
					magicMatches = false;
					break;
				}
			}

			if (magicMatches)
			{
				return false;
			}

			int rawPageSize = (header[16] << 8) | header[17];
			bool validPageSize = rawPageSize == 1 || (rawPageSize >= 512 && rawPageSize <= 32768 && (rawPageSize & (rawPageSize - 1)) == 0);
			if (!validPageSize)
			{
				return false;
			}

			fs.Seek(0, SeekOrigin.Begin);
			fs.Write(SqliteHeaderMagic, 0, SqliteHeaderMagic.Length);
			fs.Flush();
			return true;
		}

		internal static void DeleteCorruptDatabaseCopies(string dbPath)
		{
			var dir = Path.GetDirectoryName(dbPath);
			var baseName = Path.GetFileName(dbPath);
			if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || string.IsNullOrWhiteSpace(baseName))
			{
				return;
			}

			var errors = new List<Exception>();
			foreach (var file in Directory.EnumerateFiles(dir, baseName + "*.corrupt.*"))
			{
				try
				{
					File.Delete(file);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					errors.Add(ex);
				}
			}

			if (errors.Count > 0)
			{
				throw new IOException($"Failed to delete {errors.Count} quarantined database copy file(s).", errors[0]);
			}
		}
	}
}
