using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PlaylistDatabaseMutationCoverageTests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void CleanupTempDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try
			{
				if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
			}
			catch
			{
				// Best-effort cleanup.
			}
		}

		private static SqliteConnection OpenRaw(string dbPath)
		{
			var csb = new SqliteConnectionStringBuilder($"Data Source={dbPath}")
			{
				Mode = SqliteOpenMode.ReadWrite,
				Pooling = false
			};
			var conn = new SqliteConnection(csb.ConnectionString);
			conn.Open();
			return conn;
		}

		private static int CorruptPageContainingMarker(string dbPath, string markerPrefix, out string? foundMarker)
		{
			const int pageSize = 4096;
			var bytes = File.ReadAllBytes(dbPath);
			var prefixBytes = Encoding.ASCII.GetBytes(markerPrefix);
			foundMarker = null;

			for (int offset = pageSize; offset + pageSize <= bytes.Length; offset += pageSize)
			{
				var span = bytes.AsSpan(offset, pageSize);
				int idx = span.IndexOf(prefixBytes);
				if (idx < 0) continue;

				// Extract ASCII marker token starting at markerPrefix (e.g., TP_CORRUPT_MARKER_0042).
				int end = idx + prefixBytes.Length;
				while (end < pageSize && span[end] >= (byte)'0' && span[end] <= (byte)'9') end++;
				foundMarker = Encoding.ASCII.GetString(span.Slice(idx, end - idx));

				for (int i = offset; i < offset + pageSize; i++)
				{
					bytes[i] = 0xFF;
				}
				File.WriteAllBytes(dbPath, bytes);
				return offset / pageSize;
			}

			throw new InvalidOperationException($"Could not locate any 4096-byte page after page 0 containing '{markerPrefix}'.");
		}

		[Fact]
		public async Task SaveTrackPreferenceSync_SavesTrimsClampsDeletesNullDefaultHandlesDisposedAndLogsError()
		{
			var dir = CreateTempDir("mut_tp_sync");
			var dbPath = Path.Combine(dir, "playlist.db");
			var logPath = Path.Combine(dir, "tp_sync.log");
			try
			{
				Logger.Initialize(logPath);
				using var db = new PlaylistDatabase(dbPath);

				// Null and whitespace FilePath must be ignored.
				db.SaveTrackPreferenceSync(null);
				db.SaveTrackPreferenceSync(new MediaTrackPreference("   ", 1, 0, "En", null, null, "", "", 0, 0, ""));
				using (var conn = OpenRaw(dbPath))
				using (var countCmd = new SqliteCommand("SELECT COUNT(*) FROM MediaTrackPreferences;", conn))
				{
					Assert.Equal(0L, Convert.ToInt64(countCmd.ExecuteScalar()));
				}

				const string path = @"C:\media\track_pref_sync.mkv";
				var nonDefault = new MediaTrackPreference(
					FilePath: path,
					AudioTrackId: 2,
					AudioTrackIndex: 1,
					AudioTrackName: "  French  ",
					SubtitleTrackId: 5,
					SubtitleTrackIndex: 2,
					SubtitleTrackName: "  Spanish  ",
					ExternalSubtitlePath: @"  C:\subs\a.srt  ",
					AudioDelayMs: 999_999,
					SubtitleDelayMs: -999_999,
					UpdatedUtc: "",
					ContentFingerprint: "v2:abc");

				db.SaveTrackPreferenceSync(nonDefault);
				var loaded = await db.GetTrackPreferenceAsync(path);
				Assert.NotNull(loaded);
				Assert.Equal("French", loaded!.AudioTrackName);
				Assert.Equal("Spanish", loaded.SubtitleTrackName);
				Assert.Equal(@"C:\subs\a.srt", loaded.ExternalSubtitlePath);
				Assert.Equal(PlaybackDelayPolicy.MaxDelayMs, loaded.AudioDelayMs);
				Assert.Equal(PlaybackDelayPolicy.MinDelayMs, loaded.SubtitleDelayMs);
				Assert.Equal("v2:abc", loaded.ContentFingerprint);

				// Default preference with null string fields must trim safely to empty strings and delete the row.
				db.SaveTrackPreferenceSync(new MediaTrackPreference(
					FilePath: path,
					AudioTrackId: null,
					AudioTrackIndex: null,
					AudioTrackName: null!,
					SubtitleTrackId: null,
					SubtitleTrackIndex: null,
					SubtitleTrackName: null!,
					ExternalSubtitlePath: null!,
					AudioDelayMs: 0,
					SubtitleDelayMs: 0,
					UpdatedUtc: ""));
				Assert.Null(await db.GetTrackPreferenceAsync(path));

				// Force SQL errors by dropping MediaTrackPreferences and verify exact warning log strings.
				using (var conn = OpenRaw(dbPath))
				using (var dropCmd = new SqliteCommand("DROP TABLE MediaTrackPreferences;", conn))
				{
					dropCmd.ExecuteNonQuery();
				}

				db.SaveTrackPreferenceSync(nonDefault);
				Assert.Null(await db.GetTrackPreferenceAsync(path));
				Assert.Equal(0, await db.ClearAllTrackPreferencesAsync());

				Logger.Shutdown();
				var logText = File.ReadAllText(logPath);
				Assert.Contains("SaveTrackPreferenceSync failed for", logText, StringComparison.Ordinal);
				Assert.Contains("GetTrackPreference failed:", logText, StringComparison.Ordinal);
				Assert.Contains("ClearAllTrackPreferences failed:", logText, StringComparison.Ordinal);

				db.Dispose();
				db.SaveTrackPreferenceSync(nonDefault);
			}
			finally
			{
				Logger.Shutdown();
				CleanupTempDir(dir);
			}
		}

		[Fact]
		public void SaveTrackPreferenceSync_PostOpenCorruption_RecoversAndRaisesDatabaseQuarantined()
		{
			var dir = CreateTempDir("mut_tp_corrupt");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				var seededPaths = new List<string>();
				using (var db1 = new PlaylistDatabase(dbPath))
				{
					var pad = new string('p', 400);
					for (int i = 0; i < 150; i++)
					{
						var fp = $@"C:\media\tp_{i:D4}.mkv";
						seededPaths.Add(fp);
						db1.SaveTrackPreferenceSync(new MediaTrackPreference(
							FilePath: fp,
							AudioTrackId: 1,
							AudioTrackIndex: 0,
							AudioTrackName: $"TP_CORRUPT_MARKER_{i:D4}_{pad}",
							SubtitleTrackId: null,
							SubtitleTrackIndex: null,
							SubtitleTrackName: "",
							ExternalSubtitlePath: "",
							AudioDelayMs: 50,
							SubtitleDelayMs: 0,
							UpdatedUtc: "2026-01-01T00:00:00Z",
							ContentFingerprint: $"v2:{i:D4}"));
					}
				}
				SqliteConnection.ClearAllPools();
				using (var cpConn = OpenRaw(dbPath))
				{
					PlaylistDatabase.CheckpointWalTruncateOrThrow(cpConn, maxAttempts: 4);
				}
				SqliteConnection.ClearAllPools();

				int corruptedPage = CorruptPageContainingMarker(dbPath, "TP_CORRUPT_MARKER_", out var marker);
				Assert.True(corruptedPage >= 1);
				Assert.NotNull(marker);
				int markerIndex = int.Parse(marker!.Substring("TP_CORRUPT_MARKER_".Length), CultureInfo.InvariantCulture);

				using var db2 = new PlaylistDatabase(dbPath);
				Assert.Null(db2.StartupQuarantineNotice);
				string? notice = null;
				db2.DatabaseQuarantined += n => notice = n;

				// Try the exact row from the corrupted leaf page first, then scan neighboring rows if SQLite checks sibling pages.
				db2.SaveTrackPreferenceSync(new MediaTrackPreference(
					seededPaths[markerIndex], 2, 1, "Updated", null, null, "", "", 100, 0, ""));
				for (int i = 0; i < seededPaths.Count && notice == null; i++)
				{
					db2.SaveTrackPreferenceSync(new MediaTrackPreference(
						seededPaths[i], 2, 1, "Updated", null, null, "", "", 100, 0, ""));
				}

				Assert.NotNull(notice);
				Assert.NotNull(db2.StartupQuarantineNotice);
			}
			finally
			{
				CleanupTempDir(dir);
			}
		}

		[Fact]
		public async Task UpsertFilesAsync_PostOpenCorruption_RecoversRetriesAndSavesFile()
		{
			var dir = CreateTempDir("mut_mf_corrupt");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				var seeded = new List<VideoFileInfo>();
				using (var db1 = new PlaylistDatabase(dbPath))
				{
					var pad = new string('x', 400);
					for (int i = 0; i < 150; i++)
					{
						var info = new VideoFileInfo
						{
							FilePath = $@"C:\media\mf_{i:D4}.mp4",
							Filename = $"mf_{i:D4}.mp4",
							Directory = @"C:\media",
							DurationMs = 1000 + i,
							Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
							{
								["pad"] = $"MF_CORRUPT_MARKER_{i:D4}_{pad}"
							}
						};
						seeded.Add(info);
					}
					var (s, f) = await db1.UpsertFilesAsync(seeded);
					Assert.Equal(150, s);
					Assert.Equal(0, f);
				}
				SqliteConnection.ClearAllPools();
				using (var cpConn = OpenRaw(dbPath))
				{
					PlaylistDatabase.CheckpointWalTruncateOrThrow(cpConn, maxAttempts: 4);
				}
				SqliteConnection.ClearAllPools();

				int corruptedPage = CorruptPageContainingMarker(dbPath, "MF_CORRUPT_MARKER_", out var marker);
				Assert.True(corruptedPage >= 1);
				Assert.NotNull(marker);
				int markerIndex = int.Parse(marker!.Substring("MF_CORRUPT_MARKER_".Length), CultureInfo.InvariantCulture);
				var targetFile = new VideoFileInfo
				{
					FilePath = seeded[markerIndex].FilePath,
					Filename = seeded[markerIndex].Filename,
					Directory = seeded[markerIndex].Directory,
					DurationMs = 9999
				};

				using var db2 = new PlaylistDatabase(dbPath);
				Assert.Null(db2.StartupQuarantineNotice);
				string? notice = null;
				db2.DatabaseQuarantined += n => notice = n;

				var (succeeded, failed) = await db2.UpsertFilesAsync(new[] { targetFile });
				Assert.Equal(1, succeeded);
				Assert.Equal(0, failed);
				Assert.NotNull(notice);
				var saved = await db2.GetFileAsync(targetFile.FilePath);
				Assert.NotNull(saved);
				Assert.Equal(9999, saved!.DurationMs);
			}
			finally
			{
				CleanupTempDir(dir);
			}
		}

		[Fact]
		public async Task ReplaceAllAndDeleteMediaFiles_EdgeCasesRawColumnsAndFailureLogNames()
		{
			var dir = CreateTempDir("mut_mf_edges");
			var dbPath = Path.Combine(dir, "playlist.db");
			var logPath = Path.Combine(dir, "mf_edges.log");
			try
			{
				Logger.Initialize(logPath);
				using var db = new PlaylistDatabase(dbPath);

				var aPath = @"C:\media\a.mp4";
				var bPath = @"C:\media\b.mp4";
				var emptyMetaFile = new VideoFileInfo
				{
					FilePath = aPath,
					Filename = "a.mp4",
					Directory = @"C:\media",
					DurationMs = 1000
				};
				var richMetaFile = new VideoFileInfo
				{
					FilePath = bPath,
					Filename = "b.mp4",
					Directory = @"C:\media",
					DurationMs = 2000,
					Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
					{
						["title"] = "Sample"
					}
				};

				Assert.Equal((2, 0), await db.UpsertFilesAsync(new[] { emptyMetaFile, richMetaFile }));

				// Insert a whitespace FilePath row directly so DeleteMediaFilesAsync's IsNullOrWhiteSpace guard is observable.
				using (var conn = OpenRaw(dbPath))
				using (var insCmd = new SqliteCommand(
					"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist) VALUES ('   ', 'blank', '', 0, '', '', '', '', 1);",
					conn))
				{
					insCmd.ExecuteNonQuery();
				}

				Assert.Equal(0, await db.DeleteMediaFilesAsync(null!));
				Assert.Equal(0, await db.DeleteMediaFilesAsync(Array.Empty<string>()));
				Assert.Equal(1, await db.DeleteMediaFilesAsync(new[] { "   ", aPath }));

				// ReplaceAllMediaFilesAsync(null) clears MediaFiles and returns 0.
				Assert.Equal(0, await db.ReplaceAllMediaFilesAsync(null!));
				Assert.Empty(await db.GetAllFilesAsync());

				// ReplaceAllMediaFilesAsync persists ISO-8601 round-trip LastPlayed and empty string (not "{}") for empty metadata.
				Assert.Equal(2, await db.ReplaceAllMediaFilesAsync(new[] { emptyMetaFile, richMetaFile }));
				using (var conn = OpenRaw(dbPath))
				{
					using (var q1 = new SqliteCommand("SELECT LastPlayed, Metadata FROM MediaFiles WHERE FilePath = @p;", conn))
					{
						q1.Parameters.AddWithValue("@p", aPath);
						using var r1 = q1.ExecuteReader();
						Assert.True(r1.Read());
						var lastPlayed = r1.GetString(0);
						var rawMeta = r1.GetString(1);
						Assert.True(DateTime.TryParseExact(lastPlayed, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
							$"Expected ISO-8601 'O' LastPlayed, got '{lastPlayed}'.");
						Assert.Equal(string.Empty, rawMeta);
					}
					using (var q2 = new SqliteCommand("SELECT Metadata FROM MediaFiles WHERE FilePath = @p;", conn))
					{
						q2.Parameters.AddWithValue("@p", bPath);
						var richMeta = Convert.ToString(q2.ExecuteScalar()) ?? string.Empty;
						Assert.Contains("Sample", richMeta, StringComparison.Ordinal);
					}
					using (var dropCmd = new SqliteCommand("DROP TABLE MediaFiles;", conn))
					{
						dropCmd.ExecuteNonQuery();
					}
				}

				Assert.Equal(0, await db.DeleteMediaFilesAsync(new[] { aPath }));
				Assert.Equal(0, await db.ReplaceAllMediaFilesAsync(new[] { emptyMetaFile }));

				Logger.Shutdown();
				var logText = File.ReadAllText(logPath);
				Assert.Contains("DeleteMediaFiles failed:", logText, StringComparison.Ordinal);
				Assert.Contains("ReplaceAllMediaFiles failed:", logText, StringComparison.Ordinal);
			}
			finally
			{
				Logger.Shutdown();
				CleanupTempDir(dir);
			}
		}

		[Fact]
		public void CheckpointWalTruncateOrThrow_RestoresBusyTimeoutAndThrowsWhenReaderBlocks()
		{
			var dir = CreateTempDir("mut_wal_cp");
			var dbPath = Path.Combine(dir, "wal.db");
			try
			{
				using var db = new PlaylistDatabase(dbPath);
				db.Dispose();
				SqliteConnection.ClearAllPools();

				using var conn1 = OpenRaw(dbPath);
				using (var setup = new SqliteCommand("PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 3456; CREATE TABLE IF NOT EXISTS T (Id INTEGER PRIMARY KEY, Val TEXT); INSERT INTO T (Val) VALUES ('one');", conn1))
				{
					setup.ExecuteNonQuery();
				}

				PlaylistDatabase.CheckpointWalTruncateOrThrow(conn1, maxAttempts: 2);
				using (var checkTimeout = new SqliteCommand("PRAGMA busy_timeout;", conn1))
				{
					Assert.Equal(3456L, Convert.ToInt64(checkTimeout.ExecuteScalar()));
				}

				using (var conn2 = OpenRaw(dbPath))
				{
					using (var beginRead = new SqliteCommand("BEGIN; SELECT COUNT(*) FROM T;", conn2))
					{
						Assert.True(Convert.ToInt64(beginRead.ExecuteScalar()) >= 1);
					}
					using (var writeCmd = new SqliteCommand("INSERT INTO T (Val) VALUES ('two');", conn1))
					{
						writeCmd.ExecuteNonQuery();
					}

					var ioEx = Assert.Throws<IOException>(() => PlaylistDatabase.CheckpointWalTruncateOrThrow(conn1, maxAttempts: 2));
					Assert.Contains("busy=1", ioEx.Message, StringComparison.Ordinal);

					using (var endRead = new SqliteCommand("COMMIT;", conn2))
					{
						endRead.ExecuteNonQuery();
					}
				}

				PlaylistDatabase.CheckpointWalTruncateOrThrow(conn1, maxAttempts: 2);
			}
			finally
			{
				CleanupTempDir(dir);
			}
		}

		[Fact]
		public async Task RecoverAllFromQuarantinedCopy_SingleCategoryTablesAndInvalidPaths()
		{
			var dir = CreateTempDir("mut_rec_single");
			var logPath = Path.Combine(dir, "rec_single.log");
			try
			{
				Logger.Initialize(logPath);

				var bmDbPath = Path.Combine(dir, "bm_only.db");
				using (var bmDb = new PlaylistDatabase(bmDbPath))
				{
					Assert.NotNull(await bmDb.AddBookmarkAsync(@"C:\v\bm.mp4", "Intro", 1234));
				}

				var posDbPath = Path.Combine(dir, "pos_only.db");
				using (var posDb = new PlaylistDatabase(posDbPath))
				{
					await posDb.SavePlaybackPositionAsync(@"C:\v\pos.mp4", 5678, 9000);
				}

				var tpDbPath = Path.Combine(dir, "tp_only.db");
				using (var tpDb = new PlaylistDatabase(tpDbPath))
				{
					await tpDb.SaveTrackPreferenceAsync(new MediaTrackPreference(
						@"C:\v\tp.mp4", 2, 1, "French", null, null, "", "", 50, 0, ""));
				}
				SqliteConnection.ClearAllPools();

				foreach (var p in new[] { bmDbPath, posDbPath, tpDbPath })
				{
					using var c = OpenRaw(p);
					PlaylistDatabase.CheckpointWalTruncateOrThrow(c, maxAttempts: 4);
				}
				SqliteConnection.ClearAllPools();

				using (var target = new PlaylistDatabase(Path.Combine(dir, "target_invalid.db")))
				{
					Assert.Equal((0, 0, 0, 0), target.RecoverAllFromQuarantinedCopy(null, null));
					Assert.Equal((0, 0, 0, 0), target.RecoverAllFromQuarantinedCopy(Path.Combine(dir, "missing.db"), null));
				}

				using (var targetBm = new PlaylistDatabase(Path.Combine(dir, "target_bm.db")))
				{
					Assert.Equal((1, 0, 0, 0), targetBm.RecoverAllFromQuarantinedCopy(bmDbPath, null));
				}
				using (var targetPos = new PlaylistDatabase(Path.Combine(dir, "target_pos.db")))
				{
					Assert.Equal((0, 1, 0, 0), targetPos.RecoverAllFromQuarantinedCopy(posDbPath, null));
				}
				using (var targetTp = new PlaylistDatabase(Path.Combine(dir, "target_tp.db")))
				{
					Assert.Equal((0, 0, 1, 0), targetTp.RecoverAllFromQuarantinedCopy(tpDbPath, null));
				}

				var disposedTarget = new PlaylistDatabase(Path.Combine(dir, "target_disposed.db"));
				disposedTarget.Dispose();
				Assert.Equal((0, 0, 0, 0), disposedTarget.RecoverAllFromQuarantinedCopy(bmDbPath, null));

				Logger.Shutdown();
				var logText = File.ReadAllText(logPath);
				Assert.DoesNotContain("recovery skipped", logText, StringComparison.OrdinalIgnoreCase);
			}
			finally
			{
				Logger.Shutdown();
				CleanupTempDir(dir);
			}
		}

		[Fact]
		public async Task FaceSubjects_RescanSingleVideoDoesNotBlend_WhitespaceSampleName_AndMergeGuards()
		{
			var dir = CreateTempDir("mut_faces");
			var dbPath = Path.Combine(dir, "playlist.db");
			var logPath = Path.Combine(dir, "faces.log");
			try
			{
				Logger.Initialize(logPath);
				using var db = new PlaylistDatabase(dbPath);

				var emb1 = new[] { 1f, 0f, 0f, 0f };
				var emb2 = new[] { 0.95f, 0.3122499f, 0f, 0f }; // unit length, cosine sim = 0.95 >= SameVideoRelinkCosineThreshold

				var first = await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\media\faceA.mp4",
					new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 5, ScreenTimeMs = 5000, CentroidEmbedding = emb1 } },
					linkAcrossVideos: false);
				var targetKey = first[0].SubjectKey!;

				// Rescan same single video: must replace embedding cleanly (otherVideoSamples == 0), NOT blend with prior embedding.
				await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\media\faceA.mp4",
					new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 2, ScreenTimeMs = 2000, CentroidEmbedding = emb2 } },
					linkAcrossVideos: false);

				var afterRescan = await db.GetAllFaceSubjectsAsync();
				var rescannedTarget = Assert.Single(afterRescan, s => s.SubjectKey == targetKey);
				Assert.InRange(rescannedTarget.Embedding[1], emb2[1] - 1e-4f, emb2[1] + 1e-4f);
				Assert.Equal(2, rescannedTarget.SampleCount);

				// Second distinct subject on videoB.
				var second = await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\media\faceB.mp4",
					new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 3, ScreenTimeMs = 3000, CentroidEmbedding = new[] { 0f, 0f, 1f, 0f } } },
					linkAcrossVideos: false);
				var subjBKey = second[0].SubjectKey!;

				// Insert a subject with a whitespace FilePath link to assert SampleVideoName is empty string.
				using (var conn = OpenRaw(dbPath))
				using (var cmd = new SqliteCommand(@"
					INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc)
					VALUES ('subj_ws', '', 0, 1, 0, '', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
					INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey, DisplayName, AppearanceCount, ScreenTimeMs, FirstSeenMs, LastSeenMs)
					VALUES ('   ', 1, 'subj_ws', '', 1, 1000, 0, 1000);", conn))
				{
					cmd.ExecuteNonQuery();
				}

				var allWithWs = await db.GetAllFaceSubjectsAsync();
				var wsSubject = Assert.Single(allWithWs, s => s.SubjectKey == "subj_ws");
				Assert.Equal(string.Empty, wsSubject.SampleVideoName);

				// Missing target key returns empty without logging an exception.
				var missingResult = await db.MergeFaceSubjectsAsync("does-not-exist", new[] { targetKey });
				Assert.Empty(missingResult);

				// Null/whitespace source keys are skipped without aborting the merge.
				var merged = await db.MergeFaceSubjectsAsync(targetKey, new string[] { null!, "   ", subjBKey });
				Assert.NotEmpty(merged);
				var afterMerge = await db.GetAllFaceSubjectsAsync();
				Assert.DoesNotContain(afterMerge, s => s.SubjectKey == subjBKey);
				using (var conn = OpenRaw(dbPath))
				using (var cmd = new SqliteCommand("SELECT MergedIntoKey FROM FaceSubjects WHERE SubjectKey = @Key;", conn))
				{
					cmd.Parameters.AddWithValue("@Key", subjBKey);
					Assert.Equal(targetKey, Convert.ToString(cmd.ExecuteScalar()));
				}

				Logger.Shutdown();
				var logText = File.ReadAllText(logPath);
				Assert.DoesNotContain("MergeFaceSubjects failed:", logText, StringComparison.Ordinal);
			}
			finally
			{
				Logger.Shutdown();
				CleanupTempDir(dir);
			}
		}
	}
}
