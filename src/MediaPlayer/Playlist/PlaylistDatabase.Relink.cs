using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace MediaPlayer
{
	public sealed partial class PlaylistDatabase : IDisposable
	{
		/// <summary>Throws when the library cannot be read, so that a failure is not taken for an empty library.</summary>
		public Task<List<string>> GetAllTrackedFilePathsAsync() =>
			RunLockedAsync("GetAllTrackedFilePaths", new List<string>(), conn =>
			{
				var paths = new List<string>();
				// SQLite compares paths exactly, so every spelling of a path is returned (and relinked).
				const string sql = @"
					SELECT FilePath FROM MediaFiles WHERE FilePath <> ''
					UNION
					SELECT FilePath FROM Bookmarks WHERE FilePath <> '' AND FilePath NOT LIKE 'fingerprint:%'
					UNION
					SELECT FilePath FROM PlaybackPositions WHERE FilePath <> ''
					UNION
					SELECT FilePath FROM MediaTrackPreferences WHERE FilePath <> ''
					UNION
					SELECT FilePath FROM WatchHistory WHERE FilePath <> ''
					UNION
					SELECT FilePath FROM VideoFaceSubjects WHERE FilePath <> '';";
				using var cmd = new SqliteCommand(sql, conn);
				using var reader = cmd.ExecuteReader();
				while (reader.Read())
				{
					var p = reader.GetString(0);
					if (!string.IsNullOrWhiteSpace(p))
					{
						paths.Add(p);
					}
				}
				return paths;
			}, CorruptionHandling.RecoverAndRetry, rethrow: true);

		/// <summary>Moves every row in one transaction. Throws when it fails, and then no row was changed.</summary>
		internal Task<FolderRelinkResult> RelinkPathsAsync(
			IReadOnlyList<(string OldPath, string NewPath)>? mappings,
			string? oldFolderRoot = null,
			string? newFolderRoot = null)
		{
			if (mappings == null || mappings.Count == 0)
			{
				return Task.FromResult(default(FolderRelinkResult));
			}

			return RunLockedAsync("RelinkPaths", default(FolderRelinkResult), conn =>
			{
				int relinkedMedia = 0;
				int relinkedBookmarks = 0;
				int relinkedPositions = 0;
				int relinkedTrackPrefs = 0;
				int relinkedFaces = 0;
				int relinkedWatchHistory = 0;

				using var txn = conn.BeginTransaction();

				using var mediaExistsCmd = new SqliteCommand("SELECT 1 FROM MediaFiles WHERE FilePath = @NewPath LIMIT 1;", conn, txn);
				var meNew = mediaExistsCmd.Parameters.Add("@NewPath", SqliteType.Text);

				// The playlist is read in rowid order. When both rows are entries, the first one keeps its place.
				using var oldRowWinsCmd = new SqliteCommand(@"
					SELECT 1 FROM MediaFiles o JOIN MediaFiles n ON n.FilePath = @NewPath
					WHERE o.FilePath = @OldPath AND o.InPlaylist = 1 AND (n.InPlaylist = 0 OR o.rowid < n.rowid);", conn, txn);
				var owNew = oldRowWinsCmd.Parameters.Add("@NewPath", SqliteType.Text);
				var owOld = oldRowWinsCmd.Parameters.Add("@OldPath", SqliteType.Text);

				using var mediaUpdateCmd = new SqliteCommand("UPDATE MediaFiles SET FilePath = @NewPath, Directory = @NewDir WHERE FilePath = @OldPath;", conn, txn);
				var muNew = mediaUpdateCmd.Parameters.Add("@NewPath", SqliteType.Text);
				var muDir = mediaUpdateCmd.Parameters.Add("@NewDir", SqliteType.Text);
				var muOld = mediaUpdateCmd.Parameters.Add("@OldPath", SqliteType.Text);

				using var mediaDelCmd = new SqliteCommand("DELETE FROM MediaFiles WHERE FilePath = @Path;", conn, txn);
				var mdPath = mediaDelCmd.Parameters.Add("@Path", SqliteType.Text);

				using var bmDedupCmd = new SqliteCommand(@"
					DELETE FROM Bookmarks
					WHERE FilePath = @OldPath
					  AND EXISTS (
						SELECT 1 FROM Bookmarks e
						WHERE e.FilePath = @NewPath AND e.PositionMs = Bookmarks.PositionMs AND e.Name = Bookmarks.Name
					  );", conn, txn);
				var bdOld = bmDedupCmd.Parameters.Add("@OldPath", SqliteType.Text);
				var bdNew = bmDedupCmd.Parameters.Add("@NewPath", SqliteType.Text);

				using var bmUpdateCmd = new SqliteCommand("UPDATE Bookmarks SET FilePath = @NewPath WHERE FilePath = @OldPath;", conn, txn);
				var buNew = bmUpdateCmd.Parameters.Add("@NewPath", SqliteType.Text);
				var buOld = bmUpdateCmd.Parameters.Add("@OldPath", SqliteType.Text);

				using var posGetCmd = new SqliteCommand("SELECT UpdatedUtc FROM PlaybackPositions WHERE FilePath = @Path;", conn, txn);
				var pgPath = posGetCmd.Parameters.Add("@Path", SqliteType.Text);

				using var posUpdateCmd = new SqliteCommand("UPDATE PlaybackPositions SET FilePath = @NewPath WHERE FilePath = @OldPath;", conn, txn);
				var puNew = posUpdateCmd.Parameters.Add("@NewPath", SqliteType.Text);
				var puOld = posUpdateCmd.Parameters.Add("@OldPath", SqliteType.Text);

				using var posDelCmd = new SqliteCommand("DELETE FROM PlaybackPositions WHERE FilePath = @Path;", conn, txn);
				var pdPath = posDelCmd.Parameters.Add("@Path", SqliteType.Text);

				using var whRelinkCmd = CreateRelinkWatchHistory(conn, txn);

				using var tpGetCmd = new SqliteCommand("SELECT UpdatedUtc, ExternalSubtitlePath FROM MediaTrackPreferences WHERE FilePath = @Path;", conn, txn);
				var tgPath = tpGetCmd.Parameters.Add("@Path", SqliteType.Text);

				using var tpUpdateCmd = new SqliteCommand("UPDATE MediaTrackPreferences SET FilePath = @NewPath, ExternalSubtitlePath = @ExtSub WHERE FilePath = @OldPath;", conn, txn);
				var tuNew = tpUpdateCmd.Parameters.Add("@NewPath", SqliteType.Text);
				var tuExt = tpUpdateCmd.Parameters.Add("@ExtSub", SqliteType.Text);
				var tuOld = tpUpdateCmd.Parameters.Add("@OldPath", SqliteType.Text);

				using var tpDelCmd = new SqliteCommand("DELETE FROM MediaTrackPreferences WHERE FilePath = @Path;", conn, txn);
				var tdPath = tpDelCmd.Parameters.Add("@Path", SqliteType.Text);

				using var faceExistsCmd = new SqliteCommand("SELECT 1 FROM VideoFaceSubjects WHERE FilePath = @NewPath LIMIT 1;", conn, txn);
				var feNew = faceExistsCmd.Parameters.Add("@NewPath", SqliteType.Text);

				using var faceUpdateCmd = new SqliteCommand("UPDATE VideoFaceSubjects SET FilePath = @NewPath WHERE FilePath = @OldPath;", conn, txn);
				var fuNew = faceUpdateCmd.Parameters.Add("@NewPath", SqliteType.Text);
				var fuOld = faceUpdateCmd.Parameters.Add("@OldPath", SqliteType.Text);

				using var faceDelCmd = new SqliteCommand("DELETE FROM VideoFaceSubjects WHERE FilePath = @OldPath;", conn, txn);
				var fdOld = faceDelCmd.Parameters.Add("@OldPath", SqliteType.Text);

				foreach (var (oldPath, newPath) in mappings)
				{
					if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath) ||
						string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}

					// MediaFiles
					meNew.Value = newPath;
					owNew.Value = newPath;
					owOld.Value = oldPath;
					bool newRowExists = mediaExistsCmd.ExecuteScalar() != null;
					if (newRowExists && oldRowWinsCmd.ExecuteScalar() == null)
					{
						mdPath.Value = oldPath;
						if (mediaDelCmd.ExecuteNonQuery() > 0) relinkedMedia++;
					}
					else
					{
						if (newRowExists)
						{
							mdPath.Value = newPath;
							mediaDelCmd.ExecuteNonQuery();
						}
						muNew.Value = newPath;
						muDir.Value = Path.GetDirectoryName(newPath) ?? string.Empty;
						muOld.Value = oldPath;
						if (mediaUpdateCmd.ExecuteNonQuery() > 0) relinkedMedia++;
					}

					// Bookmarks
					bdOld.Value = oldPath;
					bdNew.Value = newPath;
					bmDedupCmd.ExecuteNonQuery();
					buNew.Value = newPath;
					buOld.Value = oldPath;
					relinkedBookmarks += bmUpdateCmd.ExecuteNonQuery();

					// PlaybackPositions (keep newer UpdatedUtc on collision)
					pgPath.Value = oldPath;
					var oldPosUpdated = pgPath.Value != null ? posGetCmd.ExecuteScalar() as string : null;
					if (oldPosUpdated != null)
					{
						pgPath.Value = newPath;
						var newPosUpdated = posGetCmd.ExecuteScalar() as string;
						if (newPosUpdated == null)
						{
							puNew.Value = newPath;
							puOld.Value = oldPath;
							if (posUpdateCmd.ExecuteNonQuery() > 0) relinkedPositions++;
						}
						else if (string.Compare(oldPosUpdated, newPosUpdated, StringComparison.Ordinal) > 0)
						{
							pdPath.Value = newPath;
							posDelCmd.ExecuteNonQuery();
							puNew.Value = newPath;
							puOld.Value = oldPath;
							if (posUpdateCmd.ExecuteNonQuery() > 0) relinkedPositions++;
						}
						else
						{
							pdPath.Value = oldPath;
							posDelCmd.ExecuteNonQuery();
						}
					}

					relinkedWatchHistory += RelinkWatchHistory(whRelinkCmd, oldPath, newPath);

					// MediaTrackPreferences (keep newer UpdatedUtc on collision; rewrite moved ExternalSubtitlePath)
					tgPath.Value = oldPath;
					string? oldTpUpdated = null;
					string oldExtSub = string.Empty;
					using (var tpReader = tpGetCmd.ExecuteReader())
					{
						if (tpReader.Read())
						{
							oldTpUpdated = ReadStringOrEmpty(tpReader, 0);
							oldExtSub = ReadStringOrEmpty(tpReader, 1);
						}
					}
					if (oldTpUpdated != null)
					{
						string newExtSub = FolderRelinkPlanner.RelinkExternalSubtitle(oldExtSub, oldFolderRoot, newFolderRoot);

						tgPath.Value = newPath;
						string? newTpUpdated = null;
						using (var tpReader = tpGetCmd.ExecuteReader())
						{
							if (tpReader.Read())
							{
								newTpUpdated = ReadStringOrEmpty(tpReader, 0);
							}
						}

						if (newTpUpdated == null)
						{
							tuNew.Value = newPath;
							tuExt.Value = newExtSub;
							tuOld.Value = oldPath;
							if (tpUpdateCmd.ExecuteNonQuery() > 0) relinkedTrackPrefs++;
						}
						else if (string.Compare(oldTpUpdated, newTpUpdated, StringComparison.Ordinal) > 0)
						{
							tdPath.Value = newPath;
							tpDelCmd.ExecuteNonQuery();
							tuNew.Value = newPath;
							tuExt.Value = newExtSub;
							tuOld.Value = oldPath;
							if (tpUpdateCmd.ExecuteNonQuery() > 0) relinkedTrackPrefs++;
						}
						else
						{
							tdPath.Value = oldPath;
							tpDelCmd.ExecuteNonQuery();
						}
					}

					// VideoFaceSubjects
					feNew.Value = newPath;
					if (faceExistsCmd.ExecuteScalar() != null)
					{
						fdOld.Value = oldPath;
						faceDelCmd.ExecuteNonQuery();
					}
					else
					{
						fuNew.Value = newPath;
						fuOld.Value = oldPath;
						relinkedFaces += faceUpdateCmd.ExecuteNonQuery();
					}
				}

				txn.Commit();
				return new FolderRelinkResult(relinkedMedia, relinkedBookmarks, relinkedPositions, relinkedTrackPrefs, relinkedFaces, RelinkedWatchHistory: relinkedWatchHistory);
			}, CorruptionHandling.RecoverAndRetry, rethrow: true);
		}
	}
}
