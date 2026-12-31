using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	public sealed partial class PlaylistDatabase : IDisposable
	{
		// ----------------------------------------------------------------
		// Persistent Playback Positions (schema v5+)
		// ----------------------------------------------------------------

		public Task<long> GetPlaybackPositionAsync(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult(0L);
			return RunLockedAsync("GetPlaybackPosition", 0L, conn =>
			{
				using var cmd = new SqliteCommand(
					"SELECT PositionMs, DurationMs FROM PlaybackPositions WHERE FilePath = @FilePath;",
					conn);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = cmd.ExecuteReader();
				if (!reader.Read()) return 0L;
				long pos = ReadInt64OrZero(reader, 0);
				long dur = ReadInt64OrZero(reader, 1);
				if (dur > 0) return PlaybackResumePolicy.GetEffectiveResumePositionMs(pos, dur);
				return pos >= PlaybackResumePolicy.MinResumeMs ? pos : 0L;
			}, CorruptionHandling.Recover);
		}

		/// <summary>
		/// Keeps the place to go on from and what was seen, and gives what is known about the video now, or null when it
		/// could not be saved. <paramref name="reachedEnd"/> says that the video ended, whatever the place is. Otherwise a
		/// video that was marked as seen after <paramref name="openedUtc"/> stays seen.
		/// </summary>
		public Task<WatchEntry?> SavePlaybackPositionAsync(string filePath, long positionMs, long durationMs, string? contentFingerprint = null, bool reachedEnd = false, DateTime? openedUtc = null)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult<WatchEntry?>(null);
			return RunLockedAsync<WatchEntry?>("SavePlaybackPosition", null, conn =>
			{
				SavePlaybackPositionCore(conn, filePath, positionMs, durationMs, contentFingerprint, reachedEnd, openedUtc);
				return ReadWatchEntry(conn, filePath);
			}, CorruptionHandling.Recover);
		}

		public void SavePlaybackPositionSync(string filePath, long positionMs, long durationMs, string? contentFingerprint = null, DateTime? openedUtc = null)
		{
			if (_disposed || string.IsNullOrWhiteSpace(filePath)) return;
			bool acquired = false;
			try
			{
				acquired = _semaphore.Wait(TimeSpan.FromSeconds(2));
				if (!acquired) return;
				if (_connection != null) SavePlaybackPositionCore(_connection, filePath, positionMs, durationMs, contentFingerprint, reachedEnd: false, openedUtc);
			}
			catch (SqliteException ex) when (IsCorruptionError(ex))
			{
				RecoverFromPostOpenCorruption(ex);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"SavePlaybackPositionSync failed for {filePath}: {ex.Message}");
			}
			finally
			{
				if (acquired) _semaphore.Release();
			}
		}

		private static void SavePlaybackPositionCore(SqliteConnection conn, string filePath, long positionMs, long durationMs, string? contentFingerprint, bool reachedEnd, DateTime? openedUtc)
		{
			using var txn = conn.BeginTransaction();
			if (!reachedEnd && openedUtc is { } opened && WasMarkedSeenSince(conn, txn, filePath, opened)) return;
			SaveWatched(conn, txn, filePath, positionMs, durationMs, NormalizeFingerprint(contentFingerprint), reachedEnd);
			long effectivePos = reachedEnd ? 0 : PlaybackResumePolicy.GetPositionToPersistMs(positionMs, durationMs);
			if (effectivePos <= 0)
			{
				using var del = new SqliteCommand("DELETE FROM PlaybackPositions WHERE FilePath = @FilePath;", conn, txn);
				del.Parameters.AddWithValue("@FilePath", filePath);
				del.ExecuteNonQuery();
				txn.Commit();
				return;
			}

			using var cmd = new SqliteCommand(@"
				INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint)
				VALUES (@FilePath, @PositionMs, @DurationMs, @UpdatedUtc, @Fp)
				ON CONFLICT(FilePath) DO UPDATE SET
					PositionMs = excluded.PositionMs,
					DurationMs = excluded.DurationMs,
					UpdatedUtc = excluded.UpdatedUtc,
					ContentFingerprint = CASE
						WHEN excluded.ContentFingerprint != '' THEN excluded.ContentFingerprint
						ELSE PlaybackPositions.ContentFingerprint
					END;", conn, txn);
			cmd.Parameters.AddWithValue("@FilePath", filePath);
			cmd.Parameters.AddWithValue("@PositionMs", effectivePos);
			cmd.Parameters.AddWithValue("@DurationMs", Math.Max(0L, durationMs));
			cmd.Parameters.AddWithValue("@UpdatedUtc", DateTime.UtcNow.ToString("O"));
			cmd.Parameters.AddWithValue("@Fp", NormalizeFingerprint(contentFingerprint));
			cmd.ExecuteNonQuery();
			txn.Commit();
		}

		/// <summary>Forgets where videos were left, which ones were seen, and when. Gives the number of places.</summary>
		public Task<int> ClearAllPlaybackPositionsAsync() =>
			RunLockedAsync("ClearAllPlaybackPositions", 0, conn =>
			{
				using (var history = new SqliteCommand("DELETE FROM WatchHistory;", conn)) history.ExecuteNonQuery();
				using var cmd = new SqliteCommand("DELETE FROM PlaybackPositions;", conn);
				return cmd.ExecuteNonQuery();
			}, CorruptionHandling.Recover);

		// ----------------------------------------------------------------
		// Persistent Per-File Bookmarks (schema v6+)
		// ----------------------------------------------------------------

		public Task<List<VideoBookmark>> GetBookmarksAsync(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult(new List<VideoBookmark>());
			return RunLockedAsync("GetBookmarks", new List<VideoBookmark>(), conn =>
			{
				var list = new List<VideoBookmark>();
				using var cmd = new SqliteCommand(
					"SELECT Id, FilePath, Name, PositionMs, CreatedUtc FROM Bookmarks WHERE FilePath = @FilePath ORDER BY PositionMs ASC, Id ASC;",
					conn);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					list.Add(new VideoBookmark(
						reader.GetInt64(0),
						reader.GetString(1),
						reader.GetString(2),
						reader.GetInt64(3),
						reader.GetString(4)));
				}
				return list;
			}, CorruptionHandling.Recover);
		}

		public Task<List<VideoBookmark>> GetAllBookmarksAsync() =>
			RunLockedAsync("GetAllBookmarks", new List<VideoBookmark>(), conn =>
			{
				var list = new List<VideoBookmark>();
				using var cmd = new SqliteCommand(
					"SELECT Id, FilePath, Name, PositionMs, CreatedUtc FROM Bookmarks WHERE FilePath <> '' AND FilePath NOT LIKE 'fingerprint:%' ORDER BY FilePath COLLATE NOCASE ASC, PositionMs ASC, Id ASC;",
					conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					list.Add(new VideoBookmark(
						reader.GetInt64(0),
						reader.GetString(1),
						reader.GetString(2),
						reader.GetInt64(3),
						reader.GetString(4)));
				}
				return list;
			}, CorruptionHandling.Recover);

		public Task<VideoBookmark?> AddBookmarkAsync(string filePath, string? name, long positionMs, string? contentFingerprint = null)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return Task.FromResult<VideoBookmark?>(null);
			long clampedPos = Math.Max(0L, positionMs);
			string cleanName = BookmarkHelper.SanitizeName(name, clampedPos);
			string now = DateTime.UtcNow.ToString("O");
			string fp = NormalizeFingerprint(contentFingerprint);
			return RunLockedAsync<VideoBookmark?>("AddBookmark", null, conn =>
			{
				using var cmd = new SqliteCommand(
					"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@FilePath, @Name, @PositionMs, @CreatedUtc, @Fp); SELECT last_insert_rowid();",
					conn);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				cmd.Parameters.AddWithValue("@Name", cleanName);
				cmd.Parameters.AddWithValue("@PositionMs", clampedPos);
				cmd.Parameters.AddWithValue("@CreatedUtc", now);
				cmd.Parameters.AddWithValue("@Fp", fp);
				long id = Convert.ToInt64(cmd.ExecuteScalar());
				return new VideoBookmark(id, filePath, cleanName, clampedPos, now);
			}, CorruptionHandling.Recover);
		}

		/// <summary>
		/// Adds the entries that <paramref name="isDuplicate"/> does not find among the file's bookmarks, including those
		/// added by this call. Checks and inserts under one lock, so that overlapping calls add nothing twice.
		/// Returns the added bookmarks, or <see langword="null"/> when the database could not be written.
		/// </summary>
		public Task<List<VideoBookmark>?> AddNewBookmarksAsync(
			string filePath,
			IReadOnlyList<(string Name, long PositionMs)> entries,
			Func<IReadOnlyList<VideoBookmark>, string, long, bool> isDuplicate,
			string? contentFingerprint = null)
		{
			if (string.IsNullOrWhiteSpace(filePath) || entries.Count == 0)
			{
				return Task.FromResult<List<VideoBookmark>?>(new List<VideoBookmark>());
			}
			string now = DateTime.UtcNow.ToString("O");
			string fp = NormalizeFingerprint(contentFingerprint);
			return RunLockedAsync<List<VideoBookmark>?>("AddNewBookmarks", null, conn =>
			{
				var inserted = new List<VideoBookmark>(entries.Count);
				using var tx = conn.BeginTransaction();
				var known = new List<VideoBookmark>();
				using (var read = new SqliteCommand("SELECT Id, Name, PositionMs, CreatedUtc FROM Bookmarks WHERE FilePath = @FilePath;", conn, tx))
				{
					read.Parameters.AddWithValue("@FilePath", filePath);
					using var reader = read.ExecuteReader();
					while (reader.Read())
					{
						known.Add(new VideoBookmark(reader.GetInt64(0), filePath, reader.GetString(1), reader.GetInt64(2), reader.GetString(3)));
					}
				}
				using var cmd = new SqliteCommand(
					"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@FilePath, @Name, @PositionMs, @CreatedUtc, @Fp); SELECT last_insert_rowid();",
					conn,
					tx);
				var pFilePath = cmd.Parameters.Add("@FilePath", SqliteType.Text);
				var pName = cmd.Parameters.Add("@Name", SqliteType.Text);
				var pPos = cmd.Parameters.Add("@PositionMs", SqliteType.Integer);
				var pCreated = cmd.Parameters.Add("@CreatedUtc", SqliteType.Text);
				var pFp = cmd.Parameters.Add("@Fp", SqliteType.Text);
				pFilePath.Value = filePath;
				pCreated.Value = now;
				pFp.Value = fp;

				for (int i = 0; i < entries.Count; i++)
				{
					long clampedPos = Math.Max(0L, entries[i].PositionMs);
					string cleanName = BookmarkHelper.SanitizeName(entries[i].Name, clampedPos);
					if (isDuplicate(known, cleanName, clampedPos)) continue;
					pName.Value = cleanName;
					pPos.Value = clampedPos;
					long id = Convert.ToInt64(cmd.ExecuteScalar());
					var added = new VideoBookmark(id, filePath, cleanName, clampedPos, now);
					inserted.Add(added);
					known.Add(added);
				}

				tx.Commit();
				return inserted;
			}, CorruptionHandling.Recover);
		}

		internal readonly record struct BookmarkImportItem(
			string FilePath,
			string? ContentFingerprint,
			IReadOnlyList<PlaylistBookmarkEntry> Bookmarks);

		internal Task<Dictionary<string, PlaylistFileBookmarks>> GetBookmarksForFilesAsync(IEnumerable<string> filePaths)
		{
			var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var p in filePaths)
			{
				if (!string.IsNullOrWhiteSpace(p)) uniquePaths.Add(p);
			}
			if (uniquePaths.Count == 0)
			{
				return Task.FromResult(new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase));
			}

			return RunLockedAsync("GetBookmarksForFiles", new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase), conn =>
			{
				var result = new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase);
				using var cmd = new SqliteCommand(
					"SELECT Name, PositionMs, CreatedUtc, ContentFingerprint FROM Bookmarks WHERE FilePath = @FilePath ORDER BY PositionMs ASC, Id ASC;",
					conn);
				var pathParam = cmd.Parameters.Add("@FilePath", SqliteType.Text);
				foreach (var path in uniquePaths)
				{
					pathParam.Value = path;
					using var reader = cmd.ExecuteReader();
					PlaylistFileBookmarks? group = null;
					while (reader.Read())
					{
						group ??= new PlaylistFileBookmarks();
						var fp = NormalizeFingerprint(ReadStringOrEmpty(reader, 3));
						if (group.ContentFingerprint.Length == 0 && fp.Length > 0)
						{
							group.ContentFingerprint = fp;
						}
						group.Bookmarks.Add(new PlaylistBookmarkEntry
						{
							Name = reader.GetString(0),
							PositionMs = reader.GetInt64(1),
							CreatedUtc = ReadNonEmptyStringOrNull(reader, 2)
						});
					}
					if (group != null)
					{
						result[path] = group;
					}
				}
				return result;
			}, CorruptionHandling.Recover);
		}

		internal async Task<int> ImportBookmarksAsync(IEnumerable<BookmarkImportItem> items)
		{
			var prepared = new List<(string FilePath, string ExportedFp, string LocalFp, string LocalV1Fp, IReadOnlyList<PlaylistBookmarkEntry> Bookmarks)>();
			foreach (var item in items)
			{
				if (string.IsNullOrWhiteSpace(item.FilePath) || item.Bookmarks == null || item.Bookmarks.Count == 0)
				{
					continue;
				}
				prepared.Add((item.FilePath, NormalizeFingerprint(item.ContentFingerprint), string.Empty, string.Empty, item.Bookmarks));
			}
			if (prepared.Count == 0) return 0;

			// Compute local file fingerprints off the database lock.
			await Task.Run(() =>
			{
				for (int i = 0; i < prepared.Count; i++)
				{
					var entry = prepared[i];
					if (PathValidator.TryGetLocalFilePath(entry.FilePath, out var localPath) && File.Exists(localPath))
					{
						var (localCurrent, localLegacy) = ContentFingerprintHelper.ComputeFingerprintsForFile(localPath);
						prepared[i] = (entry.FilePath, entry.ExportedFp, NormalizeFingerprint(localCurrent), NormalizeFingerprint(localLegacy), entry.Bookmarks);
					}
				}
			}).ConfigureAwait(false);

			return await RunLockedAsync("ImportBookmarks", 0, conn =>
			{
				int inserted = 0;
				using var txn = conn.BeginTransaction();
				using var findExistingPathCmd = new SqliteCommand(
					"SELECT FilePath FROM Bookmarks WHERE ContentFingerprint = @Fp AND FilePath <> '' AND FilePath NOT LIKE 'fingerprint:%' GROUP BY FilePath ORDER BY MAX(Id) DESC;",
					conn,
					txn);
				var findFpParam = findExistingPathCmd.Parameters.Add("@Fp", SqliteType.Text);

				using var dupCmd = new SqliteCommand(
					"SELECT Id, ContentFingerprint FROM Bookmarks WHERE FilePath = @FilePath AND PositionMs = @PositionMs AND Name = @Name LIMIT 1;",
					conn,
					txn);
				var dupPathParam = dupCmd.Parameters.Add("@FilePath", SqliteType.Text);
				var dupPosParam = dupCmd.Parameters.Add("@PositionMs", SqliteType.Integer);
				var dupNameParam = dupCmd.Parameters.Add("@Name", SqliteType.Text);

				using var backfillCmd = new SqliteCommand(
					"UPDATE Bookmarks SET ContentFingerprint = @Fp WHERE Id = @Id;",
					conn,
					txn);
				var bfFpParam = backfillCmd.Parameters.Add("@Fp", SqliteType.Text);
				var bfIdParam = backfillCmd.Parameters.Add("@Id", SqliteType.Integer);

				using var insertCmd = new SqliteCommand(
					"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@FilePath, @Name, @PositionMs, @CreatedUtc, @Fp);",
					conn,
					txn);
				var insPathParam = insertCmd.Parameters.Add("@FilePath", SqliteType.Text);
				var insNameParam = insertCmd.Parameters.Add("@Name", SqliteType.Text);
				var insPosParam = insertCmd.Parameters.Add("@PositionMs", SqliteType.Integer);
				var insCreatedParam = insertCmd.Parameters.Add("@CreatedUtc", SqliteType.Text);
				var insFpParam = insertCmd.Parameters.Add("@Fp", SqliteType.Text);

				foreach (var entry in prepared)
				{
					string targetPath;
					string effectiveFp;
					bool fpMatches = entry.ExportedFp.Length == 0 || entry.LocalFp.Length == 0 ||
						string.Equals(entry.ExportedFp, entry.LocalFp, StringComparison.Ordinal) ||
						(entry.LocalV1Fp.Length > 0 &&
						 string.Equals(entry.ExportedFp, entry.LocalV1Fp, StringComparison.Ordinal));
					if (!fpMatches)
					{
						// Content at FilePath no longer matches exported fingerprint; park under fingerprint key
						// so the actual file claims these bookmarks via ReattachByFingerprintAsync when opened.
						effectiveFp = entry.ExportedFp;
						targetPath = $"fingerprint:{effectiveFp}";
					}
					else
					{
						effectiveFp = entry.LocalFp.Length > 0 ? entry.LocalFp : entry.ExportedFp;
						targetPath = entry.FilePath;
						if (entry.LocalFp.Length == 0 && effectiveFp.Length > 0)
						{
							findFpParam.Value = effectiveFp;
							using var fpReader = findExistingPathCmd.ExecuteReader();
							while (fpReader.Read())
							{
								var candidate = fpReader.GetString(0);
								if (PathValidator.TryGetLocalFilePath(candidate, out var localCandidate) && File.Exists(localCandidate))
								{
									targetPath = candidate;
									break;
								}
							}
						}
					}

					foreach (var bm in entry.Bookmarks)
					{
						if (bm == null) continue;
						long clampedPos = Math.Clamp(bm.PositionMs, 0L, VideoFileInfo.MaxSafeDurationMs);
						string cleanName = BookmarkHelper.SanitizeName(bm.Name, clampedPos);
						string created = string.IsNullOrWhiteSpace(bm.CreatedUtc)
							? DateTime.UtcNow.ToString("O")
							: bm.CreatedUtc.Trim();

						dupPathParam.Value = targetPath;
						dupPosParam.Value = clampedPos;
						dupNameParam.Value = cleanName;
						long? existingId = null;
						string existingFp = string.Empty;
						using (var dupReader = dupCmd.ExecuteReader())
						{
							if (dupReader.Read())
							{
								existingId = dupReader.GetInt64(0);
								existingFp = NormalizeFingerprint(ReadStringOrEmpty(dupReader, 1));
							}
						}

						if (existingId.HasValue)
						{
							bool canBackfillOrUpgrade = effectiveFp.Length > 0 &&
								(existingFp.Length == 0 ||
								 (entry.LocalFp.Length > 0 &&
								  existingFp.StartsWith("v1:", StringComparison.Ordinal) &&
								  effectiveFp.StartsWith("v2:", StringComparison.Ordinal)));
							if (canBackfillOrUpgrade)
							{
								bfFpParam.Value = effectiveFp;
								bfIdParam.Value = existingId.Value;
								backfillCmd.ExecuteNonQuery();
							}
							continue;
						}

						insPathParam.Value = targetPath;
						insNameParam.Value = cleanName;
						insPosParam.Value = clampedPos;
						insCreatedParam.Value = created;
						insFpParam.Value = effectiveFp;
						insertCmd.ExecuteNonQuery();
						inserted++;
					}
				}
				txn.Commit();
				return inserted;
			}, CorruptionHandling.Recover).ConfigureAwait(false);
		}

		public Task<bool> RenameBookmarkAsync(long bookmarkId, string? newName)
		{
			var cleanName = BookmarkHelper.SanitizeOptionalName(newName);
			if (bookmarkId <= 0 || string.IsNullOrEmpty(cleanName)) return Task.FromResult(false);
			return RunLockedAsync("RenameBookmark", false, conn =>
			{
				using var cmd = new SqliteCommand("UPDATE Bookmarks SET Name = @Name WHERE Id = @Id;", conn);
				cmd.Parameters.AddWithValue("@Name", cleanName);
				cmd.Parameters.AddWithValue("@Id", bookmarkId);
				return cmd.ExecuteNonQuery() > 0;
			}, CorruptionHandling.Recover);
		}

		public Task<bool> DeleteBookmarkAsync(long bookmarkId)
		{
			if (bookmarkId <= 0) return Task.FromResult(false);
			return RunLockedAsync("DeleteBookmark", false, conn =>
			{
				using var cmd = new SqliteCommand("DELETE FROM Bookmarks WHERE Id = @Id;", conn);
				cmd.Parameters.AddWithValue("@Id", bookmarkId);
				return cmd.ExecuteNonQuery() > 0;
			}, CorruptionHandling.Recover);
		}

		public Task<int> ClearAllBookmarksAsync() =>
			RunLockedAsync("ClearAllBookmarks", 0, conn =>
			{
				using var cmd = new SqliteCommand("DELETE FROM Bookmarks;", conn);
				return cmd.ExecuteNonQuery();
			}, CorruptionHandling.Recover);
	}
}
