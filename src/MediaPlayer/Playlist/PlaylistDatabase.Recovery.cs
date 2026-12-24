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
			All = MediaFiles | Bookmarks | Positions | TrackPreferences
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

				bool AnyRecovered() => bookmarks.Count > 0 || positions.Count > 0 || trackPreferences.Count > 0 || mediaFiles.Count > 0;

				bool anySchemaReadable = false;
				// Every table that any SQL attempt could not read to the end. Rows may survive on pages that neither the
				// ascending nor the descending scan reached, whatever a later attempt on an older snapshot returned.
				var failedTables = RecoveryTables.None;

				// Attempt 1: temp copy including companion -wal (if present).
				CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: hasWal);
				anySchemaReadable |= TryReadRecoverableRows(tempDbPath, bookmarks, positions, trackPreferences, mediaFiles, RecoveryTables.All, out var failed1);
				failedTables |= failed1;

				// Attempt 2: retry without -wal if nothing was recovered or any table failed while -wal was attached.
				if (hasWal && (!AnyRecovered() || failed1 != RecoveryTables.None))
				{
					var retryTables = !AnyRecovered() ? RecoveryTables.All : failed1;
					CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: false);
					anySchemaReadable |= TryReadRecoverableRows(tempDbPath, bookmarks, positions, trackPreferences, mediaFiles, retryTables, out var failed2);
					failedTables |= failed2;
				}

				// Attempt 3: if only the 16-byte SQLite magic header on the temp copy is damaged, repair it and retry
				// (with companion -wal first so uncheckpointed rows survive, then without -wal as fallback).
				if (!AnyRecovered())
				{
					var failed3w = RecoveryTables.None;
					if (hasWal)
					{
						CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: true);
						if (TryRepairSqliteHeaderMagic(tempDbPath))
						{
							anySchemaReadable |= TryReadRecoverableRows(tempDbPath, bookmarks, positions, trackPreferences, mediaFiles, RecoveryTables.All, out failed3w);
							failedTables = failed3w;
						}
					}

					if (!AnyRecovered() || (hasWal && failed3w != RecoveryTables.None))
					{
						var retryTables = !AnyRecovered() ? RecoveryTables.All : failed3w;
						CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: false);
						if (TryRepairSqliteHeaderMagic(tempDbPath))
						{
							anySchemaReadable |= TryReadRecoverableRows(tempDbPath, bookmarks, positions, trackPreferences, mediaFiles, retryTables, out var failed3);
							failedTables = failed3w | failed3;
						}
					}
				}

				// Attempt 4: when sqlite_master itself is unreadable (e.g. a 2-page sqlite_master leaf page
				// on an upgraded DB was truncated or damaged), read every table from its B-tree leaf pages.
				// Otherwise add to the SQL result what the leaf pages still hold of each table that failed,
				// among them pages stranded between two damaged ones. The -wal image comes first, because it is
				// the newer one; the main file alone is scanned only for tables that are still empty.
				if (!anySchemaReadable && !AnyRecovered())
				{
					CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: hasWal);
					SqliteBtreeFallbackReader.TryScanRecoverableRows(tempDbPath, bookmarks, positions, trackPreferences, mediaFiles);
					if (hasWal && !AnyRecovered())
					{
						CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal: false);
						SqliteBtreeFallbackReader.TryScanRecoverableRows(tempDbPath, bookmarks, positions, trackPreferences, mediaFiles);
					}
				}
				else if (failedTables != RecoveryTables.None)
				{
					void AddRowsFromLeafPages(RecoveryTables tables, bool includeWal)
					{
						CopyDatabaseToTemp(quarantinedDbPath, quarantinedWalPath, tempDbPath, includeWal);
						SqliteBtreeFallbackReader.AddMissingRows(
							tempDbPath,
							tables.HasFlag(RecoveryTables.Bookmarks) ? bookmarks : null,
							tables.HasFlag(RecoveryTables.Positions) ? positions : null,
							tables.HasFlag(RecoveryTables.TrackPreferences) ? trackPreferences : null,
							tables.HasFlag(RecoveryTables.MediaFiles) ? mediaFiles : null);
					}

					AddRowsFromLeafPages(failedTables, includeWal: hasWal);
					if (hasWal)
					{
						var stillEmpty = RecoveryTables.None;
						if (bookmarks.Count == 0) stillEmpty |= RecoveryTables.Bookmarks;
						if (positions.Count == 0) stillEmpty |= RecoveryTables.Positions;
						if (trackPreferences.Count == 0) stillEmpty |= RecoveryTables.TrackPreferences;
						if (mediaFiles.Count == 0) stillEmpty |= RecoveryTables.MediaFiles;
						stillEmpty &= failedTables;
						if (stillEmpty != RecoveryTables.None)
						{
							AddRowsFromLeafPages(stillEmpty, includeWal: false);
						}
					}
				}

				if (!AnyRecovered())
				{
					return (0, 0, 0, 0);
				}

				int insertedBookmarks = 0;
				int insertedPositions = 0;
				int insertedTrackPreferences = 0;
				int insertedMediaFiles = 0;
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

					if (positions.Count > 0)
					{
						using var insPos = new SqliteCommand(@"
							INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint)
							VALUES (@FilePath, @PositionMs, @DurationMs, @UpdatedUtc, @Fp)
							ON CONFLICT(FilePath) DO UPDATE SET
								PositionMs = excluded.PositionMs,
								DurationMs = excluded.DurationMs,
								UpdatedUtc = excluded.UpdatedUtc,
								ContentFingerprint = excluded.ContentFingerprint;",
							_connection, txn);
						var pPath = insPos.Parameters.Add("@FilePath", SqliteType.Text);
						var pPos = insPos.Parameters.Add("@PositionMs", SqliteType.Integer);
						var pDur = insPos.Parameters.Add("@DurationMs", SqliteType.Integer);
						var pUpdated = insPos.Parameters.Add("@UpdatedUtc", SqliteType.Text);
						var pFp = insPos.Parameters.Add("@Fp", SqliteType.Text);
						foreach (var pos in positions)
						{
							pPath.Value = pos.FilePath;
							pPos.Value = pos.PositionMs;
							pDur.Value = pos.DurationMs;
							pUpdated.Value = pos.UpdatedUtc;
							pFp.Value = pos.ContentFingerprint;
							insPos.ExecuteNonQuery();
							insertedPositions++;
						}
					}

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

					txn.Commit();
				}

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

		private static bool TryReadRecoverableRows(
			string tempDbPath,
			List<RecoveredBookmarkRow> bookmarks,
			List<RecoveredPositionRow> positions,
			List<RecoveredTrackPreferenceRow> trackPreferences,
			List<RecoveredMediaFileRow> mediaFiles,
			RecoveryTables tablesToRead,
			out RecoveryTables failedTables)
		{
			var csb = new SqliteConnectionStringBuilder($"Data Source={tempDbPath}")
			{
				Mode = SqliteOpenMode.ReadWrite,
				Pooling = false
			};

			bool anySchemaReadable = false;
			failedTables = tablesToRead;
			var remainingTables = tablesToRead;
			try
			{
				using var conn = new SqliteConnection(csb.ConnectionString);
				conn.Open();
				using (var busyCmd = new SqliteCommand("PRAGMA busy_timeout = 1000;", conn))
				{
					busyCmd.ExecuteNonQuery();
				}

				failedTables = RecoveryTables.None;

				if (tablesToRead.HasFlag(RecoveryTables.MediaFiles))
				{
					remainingTables &= ~RecoveryTables.MediaFiles;
					var mfCols = GetExistingColumns(conn, "MediaFiles", out bool mfMetaFailed);
					if (mfMetaFailed)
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
						foreach (var existing in mediaFiles)
						{
							mfMap[existing.FilePath] = existing;
						}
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

				if (tablesToRead.HasFlag(RecoveryTables.Bookmarks))
				{
					remainingTables &= ~RecoveryTables.Bookmarks;
					var bmCols = GetExistingColumns(conn, "Bookmarks", out bool bmMetaFailed);
					if (bmMetaFailed)
					{
						failedTables |= RecoveryTables.Bookmarks;
					}
					anySchemaReadable |= bmCols.Count > 0;
					if (bmCols.Contains("FilePath") && bmCols.Contains("Name") && bmCols.Contains("PositionMs"))
					{
						var bmMap = new Dictionary<long, RecoveredBookmarkRow>();
						foreach (var existing in bookmarks)
						{
							bmMap[existing.Id] = existing;
						}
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

				if (tablesToRead.HasFlag(RecoveryTables.Positions))
				{
					remainingTables &= ~RecoveryTables.Positions;
					var posCols = GetExistingColumns(conn, "PlaybackPositions", out bool posMetaFailed);
					if (posMetaFailed)
					{
						failedTables |= RecoveryTables.Positions;
					}
					anySchemaReadable |= posCols.Count > 0;
					if (posCols.Contains("FilePath") && posCols.Contains("PositionMs"))
					{
						var posMap = new Dictionary<string, RecoveredPositionRow>(StringComparer.OrdinalIgnoreCase);
						foreach (var existing in positions)
						{
							posMap[existing.FilePath] = existing;
						}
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

				if (tablesToRead.HasFlag(RecoveryTables.TrackPreferences))
				{
					remainingTables &= ~RecoveryTables.TrackPreferences;
					var tpCols = GetExistingColumns(conn, "MediaTrackPreferences", out bool tpMetaFailed);
					if (tpMetaFailed)
					{
						failedTables |= RecoveryTables.TrackPreferences;
					}
					anySchemaReadable |= tpCols.Count > 0;
					if (tpCols.Contains("FilePath"))
					{
						var tpMap = new Dictionary<string, RecoveredTrackPreferenceRow>(StringComparer.OrdinalIgnoreCase);
						foreach (var existing in trackPreferences)
						{
							tpMap[existing.FilePath] = existing;
						}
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
