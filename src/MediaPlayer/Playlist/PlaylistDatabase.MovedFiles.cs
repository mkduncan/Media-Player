using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	/// <summary>Finds what is known about a file that was moved or copied by its contents.</summary>
	public sealed partial class PlaylistDatabase
	{
		/// <summary>
		/// Re-keys empty or legacy <c>v1:</c> <c>ContentFingerprint</c> values on rows for <paramref name="filePath"/>
		/// to <paramref name="contentFingerprint"/> and, when <paramref name="filePath"/> has no playback position or
		/// bookmarks yet, reattaches (moves) rows when a previous path sharing <paramref name="contentFingerprint"/>
		/// (or <paramref name="legacyFingerprint"/>) no longer exists on disk, or copies rows from the most recent
		/// existing path when all matching paths still exist so a copied file never steals the original's rows.
		/// </summary>
		public Task<bool> ReattachByFingerprintAsync(string filePath, string? contentFingerprint, string? legacyFingerprint = null)
		{
			string fp = NormalizeFingerprint(contentFingerprint);
			string legacyFp = NormalizeFingerprint(legacyFingerprint);
			if (string.IsNullOrWhiteSpace(filePath) || fp.Length == 0) return Task.FromResult(false);
			return RunLockedAsync("ReattachByFingerprint", false, conn =>
			{
				using var txn = conn.BeginTransaction();
				using (var backfill = new SqliteCommand(@"
					UPDATE PlaybackPositions SET ContentFingerprint = @Fp WHERE FilePath = @Path AND ContentFingerprint <> @Fp;
					UPDATE Bookmarks SET ContentFingerprint = @Fp WHERE FilePath = @Path AND ContentFingerprint <> @Fp;
					UPDATE MediaTrackPreferences SET ContentFingerprint = @Fp WHERE FilePath = @Path AND ContentFingerprint <> @Fp;
					UPDATE WatchHistory SET ContentFingerprint = @Fp WHERE FilePath = @Path AND ContentFingerprint <> @Fp;", conn, txn))
				{
					backfill.Parameters.AddWithValue("@Fp", fp);
					backfill.Parameters.AddWithValue("@Path", filePath);
					backfill.ExecuteNonQuery();
				}

				bool reattached = ReattachMissingRows(conn, txn, ReattachTarget.PlaybackPositions, filePath, matchFp: fp, targetFp: fp);
				if (ReattachMissingRows(conn, txn, ReattachTarget.Bookmarks, filePath, matchFp: fp, targetFp: fp))
				{
					reattached = true;
				}
				if (ReattachMissingRows(conn, txn, ReattachTarget.TrackPreferences, filePath, matchFp: fp, targetFp: fp))
				{
					reattached = true;
				}
				if (ReattachMissingRows(conn, txn, ReattachTarget.WatchHistory, filePath, matchFp: fp, targetFp: fp))
				{
					reattached = true;
				}
				if (ClaimParkedFingerprintBookmarks(conn, txn, filePath, matchFp: fp, targetFp: fp))
				{
					reattached = true;
				}

				if (legacyFp.Length > 0 && !string.Equals(legacyFp, fp, StringComparison.Ordinal))
				{
					if (ReattachMissingRows(conn, txn, ReattachTarget.PlaybackPositions, filePath, matchFp: legacyFp, targetFp: fp))
					{
						reattached = true;
					}
					if (ReattachMissingRows(conn, txn, ReattachTarget.Bookmarks, filePath, matchFp: legacyFp, targetFp: fp))
					{
						reattached = true;
					}
					if (ReattachMissingRows(conn, txn, ReattachTarget.TrackPreferences, filePath, matchFp: legacyFp, targetFp: fp))
					{
						reattached = true;
					}
					if (ReattachMissingRows(conn, txn, ReattachTarget.WatchHistory, filePath, matchFp: legacyFp, targetFp: fp))
					{
						reattached = true;
					}
					if (ClaimParkedFingerprintBookmarks(conn, txn, filePath, matchFp: legacyFp, targetFp: fp))
					{
						reattached = true;
					}
				}
				txn.Commit();
				return reattached;
			}, CorruptionHandling.Recover);
		}

		private static bool ClaimParkedFingerprintBookmarks(SqliteConnection conn, SqliteTransaction txn, string newPath, string matchFp, string targetFp)
		{
			string parkedPath = $"fingerprint:{matchFp}";
			int changed;
			using (var insertCmd = new SqliteCommand(@"
				INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint)
				SELECT @NewPath, p.Name, p.PositionMs, p.CreatedUtc, @TargetFp
				FROM Bookmarks p
				WHERE p.FilePath = @ParkedPath AND p.ContentFingerprint = @MatchFp
				  AND NOT EXISTS (
					SELECT 1 FROM Bookmarks e
					WHERE e.FilePath = @NewPath AND e.PositionMs = p.PositionMs AND e.Name = p.Name
				  );", conn, txn))
			{
				insertCmd.Parameters.AddWithValue("@NewPath", newPath);
				insertCmd.Parameters.AddWithValue("@ParkedPath", parkedPath);
				insertCmd.Parameters.AddWithValue("@MatchFp", matchFp);
				insertCmd.Parameters.AddWithValue("@TargetFp", targetFp);
				changed = insertCmd.ExecuteNonQuery();
			}
			using (var deleteCmd = new SqliteCommand(
				"DELETE FROM Bookmarks WHERE FilePath = @ParkedPath AND ContentFingerprint = @MatchFp;", conn, txn))
			{
				deleteCmd.Parameters.AddWithValue("@ParkedPath", parkedPath);
				deleteCmd.Parameters.AddWithValue("@MatchFp", matchFp);
				if (deleteCmd.ExecuteNonQuery() > 0) changed = Math.Max(changed, 1);
			}
			return changed > 0;
		}

		private static string NormalizeFingerprint(string? contentFingerprint) =>
			string.IsNullOrWhiteSpace(contentFingerprint) ? string.Empty : contentFingerprint.Trim();

		private enum ReattachTarget
		{
			PlaybackPositions,
			Bookmarks,
			TrackPreferences,
			WatchHistory
		}

		private static bool ReattachMissingRows(SqliteConnection conn, SqliteTransaction txn, ReattachTarget target, string newPath, string matchFp, string targetFp)
		{
			string existsSql = target switch
			{
				ReattachTarget.Bookmarks => "SELECT 1 FROM Bookmarks WHERE FilePath = @Path LIMIT 1;",
				ReattachTarget.TrackPreferences => "SELECT 1 FROM MediaTrackPreferences WHERE FilePath = @Path LIMIT 1;",
				ReattachTarget.WatchHistory => "SELECT 1 FROM WatchHistory WHERE FilePath = @Path LIMIT 1;",
				_ => "SELECT 1 FROM PlaybackPositions WHERE FilePath = @Path LIMIT 1;"
			};
			using (var existsCmd = new SqliteCommand(existsSql, conn, txn))
			{
				existsCmd.Parameters.AddWithValue("@Path", newPath);
				if (existsCmd.ExecuteScalar() != null) return false;
			}

			string findSql = target switch
			{
				ReattachTarget.Bookmarks => "SELECT FilePath FROM Bookmarks WHERE ContentFingerprint = @MatchFp AND FilePath <> '' AND FilePath NOT LIKE 'fingerprint:%' GROUP BY FilePath ORDER BY MAX(Id) DESC;",
				ReattachTarget.TrackPreferences => "SELECT FilePath FROM MediaTrackPreferences WHERE ContentFingerprint = @MatchFp AND FilePath <> '' ORDER BY UpdatedUtc DESC;",
				ReattachTarget.WatchHistory => "SELECT FilePath FROM WatchHistory WHERE ContentFingerprint = @MatchFp AND FilePath <> '' ORDER BY UpdatedUtc DESC;",
				_ => "SELECT FilePath FROM PlaybackPositions WHERE ContentFingerprint = @MatchFp AND FilePath <> '' ORDER BY UpdatedUtc DESC;"
			};
			string? mostRecentExisting = null;
			string? missingPath = null;
			using (var findCmd = new SqliteCommand(findSql, conn, txn))
			{
				findCmd.Parameters.AddWithValue("@MatchFp", matchFp);
				using var reader = findCmd.ExecuteReader();
				while (reader.Read())
				{
					var candidate = reader.GetString(0);
					if (!PathValidator.TryGetLocalFilePath(candidate, out var localCandidate) || !File.Exists(localCandidate))
					{
						missingPath = candidate;
						break;
					}
					mostRecentExisting ??= candidate;
				}
			}

			string? sourcePath = missingPath ?? mostRecentExisting;
			if (sourcePath == null) return false;

			bool moveRows = missingPath != null;
			string sql = (target, moveRows) switch
			{
				(ReattachTarget.Bookmarks, true) => "UPDATE Bookmarks SET FilePath = @NewPath, ContentFingerprint = @TargetFp WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;",
				(ReattachTarget.TrackPreferences, true) => "UPDATE MediaTrackPreferences SET FilePath = @NewPath, ContentFingerprint = @TargetFp WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;",
				(ReattachTarget.WatchHistory, true) => "UPDATE WatchHistory SET FilePath = @NewPath, ContentFingerprint = @TargetFp WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;",
				(_, true) => "UPDATE PlaybackPositions SET FilePath = @NewPath, ContentFingerprint = @TargetFp WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;",
				(ReattachTarget.Bookmarks, false) => "INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) SELECT @NewPath, Name, PositionMs, CreatedUtc, @TargetFp FROM Bookmarks WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp ORDER BY Id ASC;",
				(ReattachTarget.TrackPreferences, false) => "INSERT INTO MediaTrackPreferences (FilePath, AudioTrackId, AudioTrackIndex, AudioTrackName, SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath, AudioDelayMs, SubtitleDelayMs, UpdatedUtc, ContentFingerprint) SELECT @NewPath, AudioTrackId, AudioTrackIndex, AudioTrackName, SubtitleTrackId, SubtitleTrackIndex, SubtitleTrackName, ExternalSubtitlePath, AudioDelayMs, SubtitleDelayMs, UpdatedUtc, @TargetFp FROM MediaTrackPreferences WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;",
				(ReattachTarget.WatchHistory, false) => "INSERT INTO WatchHistory (FilePath, Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint) SELECT @NewPath, Seen, LastPlayedUtc, UpdatedUtc, @TargetFp FROM WatchHistory WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;",
				(_, false) => "INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) SELECT @NewPath, PositionMs, DurationMs, UpdatedUtc, @TargetFp FROM PlaybackPositions WHERE FilePath = @OldPath AND ContentFingerprint = @MatchFp;"
			};

			using var applyCmd = new SqliteCommand(sql, conn, txn);
			applyCmd.Parameters.AddWithValue("@NewPath", newPath);
			applyCmd.Parameters.AddWithValue("@OldPath", sourcePath);
			applyCmd.Parameters.AddWithValue("@MatchFp", matchFp);
			applyCmd.Parameters.AddWithValue("@TargetFp", targetFp);
			return applyCmd.ExecuteNonQuery() > 0;
		}
	}
}
