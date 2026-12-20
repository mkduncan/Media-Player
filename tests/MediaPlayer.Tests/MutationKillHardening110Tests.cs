using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class MutationKillHardening110Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_mut110_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try
			{
				if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
			}
			catch
			{
				// Best-effort cleanup.
			}
		}

		private static SqliteConnection GetInternalConnection(PlaylistDatabase db)
		{
			var field = typeof(PlaylistDatabase).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic);
			Assert.NotNull(field);
			return (SqliteConnection)field!.GetValue(db)!;
		}

		private static byte[] MakeBytes(int seed, int length = (ContentFingerprintHelper.ChunkSizeBytes * 2) + 512)
		{
			var buf = new byte[length];
			new Random(seed).NextBytes(buf);
			return buf;
		}

		private static float[] UnitVec(int dim, int i, float w1 = 1f, int j = -1, float w2 = 0f)
		{
			var v = new float[dim];
			v[i] = w1;
			if (j >= 0 && j != i) v[j] = w2;
			float n = MathF.Sqrt(v.Sum(x => x * x));
			if (n > 0f)
			{
				for (int k = 0; k < v.Length; k++) v[k] /= n;
			}
			return v;
		}

		private static ClassifiedFaceSubject MakeSubject(int id, float[] emb, int count = 1, string? name = null, float? ageConf = null, float? genderConf = null, int? age = null, string? gender = null, string? race = null) =>
			new()
			{
				SubjectId = id,
				DisplayName = name,
				AppearanceCount = count,
				ScreenTimeMs = 1_000,
				FirstSeenMs = 0,
				LastSeenMs = 1_000,
				AverageConfidence = 0.9f,
				AverageQuality = 0.9f,
				CentroidEmbedding = emb,
				EstimatedAge = age,
				AgeConfidence = ageConf ?? 0f,
				Gender = gender,
				GenderConfidence = genderConf ?? 0f,
				Race = race
			};

		private static void CorruptPagesAfterHeader(string dbPath)
		{
			using (var chk = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
			{
				chk.Open();
				using var c = new SqliteCommand("PRAGMA wal_checkpoint(TRUNCATE);", chk);
				c.ExecuteNonQuery();
			}
			using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
			Assert.True(fs.Length >= 8192);
			fs.Seek(4096, SeekOrigin.Begin);
			var garbage = new byte[fs.Length - 4096];
			Array.Fill(garbage, (byte)0xFF);
			fs.Write(garbage, 0, garbage.Length);
			fs.Flush();
		}

		private static int QueryUserVersion(string dbPath)
		{
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using var cmd = new SqliteCommand("PRAGMA user_version;", conn);
			return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
		}

		[Fact]
		public async Task PlaylistDatabase_Bookmarks_ReattachClaimGetAndImportEdgeCases()
		{
			var dir = CreateTempDir("bm_edges");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				var existing = Path.Combine(dir, "existing.mkv");
				var missingOlder = Path.Combine(dir, "missing_older.mkv");
				var missingNewer = Path.Combine(dir, "missing_newer.mkv");
				var targetNew = Path.Combine(dir, "target_new.mkv");
				var otherContent = Path.Combine(dir, "other_content.mkv");
				File.WriteAllBytes(existing, MakeBytes(11));
				File.WriteAllBytes(otherContent, MakeBytes(22));
				var fp = ContentFingerprintHelper.ComputeForFile(existing)!;

				using var db = new PlaylistDatabase(dbPath);

				// ClaimParkedFingerprintBookmarks: duplicate already on newPath -> returns true and deletes parked row.
				Assert.NotNull(await db.AddBookmarkAsync(targetNew, "Already", 3_000, fp));
				{
					var conn = GetInternalConnection(db);
					using var cmd = new SqliteCommand(
						"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@P, 'Already', 3000, '2026-12-19T00:00:00Z', @Fp);", conn);
					cmd.Parameters.AddWithValue("@P", $"fingerprint:{fp}");
					cmd.Parameters.AddWithValue("@Fp", fp);
					cmd.ExecuteNonQuery();
				}
				Assert.True(await db.ReattachByFingerprintAsync(targetNew, fp));
				Assert.Empty(await db.GetBookmarksAsync($"fingerprint:{fp}"));
				Assert.Single(await db.GetBookmarksAsync(targetNew));

				// No parked row and no missing row -> returns false.
				Assert.False(await db.ReattachByFingerprintAsync(targetNew, "v1:999:none"));

				// Two missing paths + one existing path sharing fp: moves the most recent missing path (MAX(Id) DESC + break).
				var bmDb2Path = Path.Combine(dir, "playlist2.db");
				using var db2 = new PlaylistDatabase(bmDb2Path);
				Assert.NotNull(await db2.AddBookmarkAsync(missingOlder, "OlderMark", 1_000, fp));
				Assert.NotNull(await db2.AddBookmarkAsync(missingNewer, "NewerMark", 2_000, fp));
				Assert.NotNull(await db2.AddBookmarkAsync(existing, "ExistingMark", 3_000, fp));
				var movedDest = Path.Combine(dir, "moved_dest.mkv");
				Assert.True(await db2.ReattachByFingerprintAsync(movedDest, fp));
				Assert.Equal(new[] { "NewerMark" }, (await db2.GetBookmarksAsync(movedDest)).Select(b => b.Name).ToArray());
				Assert.Equal(new[] { "OlderMark" }, (await db2.GetBookmarksAsync(missingOlder)).Select(b => b.Name).ToArray());
				Assert.Equal(new[] { "ExistingMark" }, (await db2.GetBookmarksAsync(existing)).Select(b => b.Name).ToArray());

				// ReattachMissingRows: Bookmarks present while PlaybackPositions missing -> reattaches position.
				var bmOnlyDest = Path.Combine(dir, "bm_only_dest.mkv");
				await db2.SavePlaybackPositionAsync(missingOlder, 15_000, 60_000, fp);
				Assert.NotNull(await db2.AddBookmarkAsync(bmOnlyDest, "OwnBm", 5_000, fp));
				Assert.True(await db2.ReattachByFingerprintAsync(bmOnlyDest, fp));
				Assert.Equal(15_000L, await db2.GetPlaybackPositionAsync(bmOnlyDest));
				Assert.Equal(new[] { "OwnBm" }, (await db2.GetBookmarksAsync(bmOnlyDest)).Select(b => b.Name).ToArray());

				// ReattachMissingRows: PlaybackPositions present while Bookmarks missing -> reattaches bookmarks from most recent missing path (bmOnlyDest).
				var posOnlyDest = Path.Combine(dir, "pos_only_dest.mkv");
				await db2.SavePlaybackPositionAsync(posOnlyDest, 20_000, 60_000, fp);
				Assert.True(await db2.ReattachByFingerprintAsync(posOnlyDest, fp));
				Assert.Equal(20_000L, await db2.GetPlaybackPositionAsync(posOnlyDest));
				Assert.Equal(new[] { "OwnBm" }, (await db2.GetBookmarksAsync(posOnlyDest)).Select(b => b.Name).ToArray());

				// GetBookmarksForFilesAsync: first non-empty fingerprint wins across multiple rows.
				var fpOrderFile = Path.Combine(dir, "fp_order.mkv");
				Assert.NotNull(await db2.AddBookmarkAsync(fpOrderFile, "A", 1_000, ""));
				Assert.NotNull(await db2.AddBookmarkAsync(fpOrderFile, "B", 2_000, "v1:1:first"));
				Assert.NotNull(await db2.AddBookmarkAsync(fpOrderFile, "C", 3_000, "v1:1:second"));
				var grouped = await db2.GetBookmarksForFilesAsync(new[] { fpOrderFile });
				Assert.Equal("v1:1:first", grouped[fpOrderFile].ContentFingerprint);
				Assert.Equal(3, grouped[fpOrderFile].Bookmarks.Count);
				Assert.All(grouped[fpOrderFile].Bookmarks, b => Assert.False(string.IsNullOrEmpty(b.CreatedUtc)));

				// ImportBookmarksAsync edge cases: blank path, null/empty list, localFp computed when exportedFp null,
				// missing path attaches to existing local candidate matching fp (skipping missing candidates),
				// empty fp does not match, null bookmark entry skipped, CreatedUtc null/whitespace/trimmed,
				// duplicate backfill & preserve existing fp.
				var missingRef = Path.Combine(dir, "does_not_exist_ref.mkv");
				var uncPath = @"\\server\share\x.mkv";
				var noFpMissing = Path.Combine(dir, "no_fp_missing.mkv");
				var dupExistingWithFp = Path.Combine(dir, "dup_with_fp.mkv");
				var dupExistingNoFp = Path.Combine(dir, "dup_no_fp.mkv");
				var dupMissingNoFp = Path.Combine(dir, "dup_missing_no_fp.mkv");
				var copyExisting = Path.Combine(dir, "copy_existing.mkv");
				File.WriteAllBytes(copyExisting, MakeBytes(11)); // same fp as existing
				File.WriteAllBytes(dupExistingNoFp, MakeBytes(44));
				var dupNoFpLocalFp = ContentFingerprintHelper.ComputeForFile(dupExistingNoFp)!;
				Assert.NotNull(await db2.AddBookmarkAsync(dupExistingWithFp, "KeepFp", 1_000, "v1:orig"));
				Assert.NotNull(await db2.AddBookmarkAsync(dupExistingNoFp, "FillFp", 2_000, ""));
				Assert.NotNull(await db2.AddBookmarkAsync(dupMissingNoFp, "StayEmpty", 3_000, ""));

				var missingWithFpRow = Path.Combine(dir, "gone_earlier.mkv");
				Assert.NotNull(await db2.AddBookmarkAsync(missingWithFpRow, "GoneEarlier", 999, "v1:77:match"));
				var matchLocalOlder = Path.Combine(dir, "match_local_older.mkv");
				var matchLocal = Path.Combine(dir, "match_local.mkv");
				File.WriteAllBytes(matchLocalOlder, MakeBytes(33));
				File.WriteAllBytes(matchLocal, MakeBytes(33));
				var matchLocalFp = ContentFingerprintHelper.ComputeForFile(matchLocal)!;
				// Seed matchLocalOlder before matchLocal, and gone_newer after matchLocal, so import skips gone_newer, picks matchLocal, and breaks before matchLocalOlder.
				Assert.NotNull(await db2.AddBookmarkAsync(matchLocalOlder, "OlderLocalExisting", 500, matchLocalFp));
				Assert.NotNull(await db2.AddBookmarkAsync(matchLocal, "LocalExisting", 1_000, matchLocalFp));
				var goneNewer = Path.Combine(dir, "gone_newer.mkv");
				Assert.NotNull(await db2.AddBookmarkAsync(goneNewer, "GoneNewer", 2_000, matchLocalFp));

				var items = new[]
				{
					new PlaylistDatabase.BookmarkImportItem("  ", fp, new List<PlaylistBookmarkEntry> { new() { Name = "Skip", PositionMs = 1_000 } }),
					new PlaylistDatabase.BookmarkImportItem(missingRef, fp, null!),
					new PlaylistDatabase.BookmarkImportItem(missingRef, fp, new List<PlaylistBookmarkEntry>()),
					// Existing local file with null exported fingerprint -> computes localFp and attaches.
					new PlaylistDatabase.BookmarkImportItem(otherContent, null, new List<PlaylistBookmarkEntry>
					{
						null!,
						new() { Name = "TrimmedTime", PositionMs = 4_000, CreatedUtc = "  2026-12-19T05:00:00Z  " },
						new() { Name = "NullTime", PositionMs = 5_000, CreatedUtc = null },
						new() { Name = "BlankTime", PositionMs = 6_000, CreatedUtc = "   " }
					}),
					// Missing local file with fp matching matchLocal (even though goneNewer has higher Id) -> attaches to matchLocal.
					new PlaylistDatabase.BookmarkImportItem(missingRef, matchLocalFp, new List<PlaylistBookmarkEntry>
					{
						new() { Name = "AttachedToMatch", PositionMs = 7_000, CreatedUtc = "2026-12-19T06:00:00Z" }
					}),
					// Missing local file with empty fp & UNC path -> stored under own path without cross-attaching.
					new PlaylistDatabase.BookmarkImportItem(noFpMissing, "", new List<PlaylistBookmarkEntry>
					{
						new() { Name = "NoFpMark", PositionMs = 8_000 }
					}),
					new PlaylistDatabase.BookmarkImportItem(uncPath, "", new List<PlaylistBookmarkEntry>
					{
						new() { Name = "UncMark", PositionMs = 9_000 }
					}),
					// Duplicate preserves existing fp and backfills empty fp only when effectiveFp is non-empty.
					new PlaylistDatabase.BookmarkImportItem(dupExistingWithFp, "v1:different", new List<PlaylistBookmarkEntry>
					{
						new() { Name = "KeepFp", PositionMs = 1_000 }
					}),
					new PlaylistDatabase.BookmarkImportItem(dupExistingNoFp, dupNoFpLocalFp, new List<PlaylistBookmarkEntry>
					{
						new() { Name = "FillFp", PositionMs = 2_000 }
					}),
					new PlaylistDatabase.BookmarkImportItem(dupMissingNoFp, "", new List<PlaylistBookmarkEntry>
					{
						new() { Name = "StayEmpty", PositionMs = 3_000 }
					}),
					// Existing local copy with identical fp to existing -> attaches to copyExisting, NOT existing.
					new PlaylistDatabase.BookmarkImportItem(copyExisting, fp, new List<PlaylistBookmarkEntry>
					{
						new() { Name = "CopyOwn", PositionMs = 4_500 }
					})
				};
				int inserted = await db2.ImportBookmarksAsync(items);
				Assert.Equal(7, inserted);

				Assert.Contains(await db2.GetBookmarksAsync(copyExisting), b => b.Name == "CopyOwn");
				Assert.DoesNotContain(await db2.GetBookmarksAsync(existing), b => b.Name == "CopyOwn");

				var otherMarks = await db2.GetBookmarksAsync(otherContent);
				Assert.Equal(3, otherMarks.Count);
				Assert.Equal("2026-12-19T05:00:00Z", otherMarks[0].CreatedUtc);
				Assert.True(DateTime.TryParseExact(otherMarks[1].CreatedUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
				Assert.True(DateTime.TryParseExact(otherMarks[2].CreatedUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
				Assert.Equal(ContentFingerprintHelper.ComputeForFile(otherContent), (await db2.GetBookmarksForFilesAsync(new[] { otherContent }))[otherContent].ContentFingerprint);

				Assert.Contains((await db2.GetBookmarksAsync(matchLocal)), b => b.Name == "AttachedToMatch");
				Assert.DoesNotContain((await db2.GetBookmarksAsync(matchLocalOlder)), b => b.Name == "AttachedToMatch");
				Assert.Single(await db2.GetBookmarksAsync(noFpMissing));
				Assert.Single(await db2.GetBookmarksAsync(uncPath));

				// Verify KeepFp kept "v1:orig" (didn't get parked or overwritten), FillFp backfilled, StayEmpty stayed empty.
				Assert.Empty(await db2.GetBookmarksAsync("fingerprint:v1:different"));
				{
					var conn2 = GetInternalConnection(db2);
					string ReadFp(string path, string name)
					{
						using var c = new SqliteCommand("SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P AND Name = @N;", conn2);
						c.Parameters.AddWithValue("@P", path);
						c.Parameters.AddWithValue("@N", name);
						return Convert.ToString(c.ExecuteScalar()) ?? string.Empty;
					}
					Assert.Equal("v1:orig", ReadFp(dupExistingWithFp, "KeepFp"));
					Assert.Equal(dupNoFpLocalFp, ReadFp(dupExistingNoFp, "FillFp"));
					Assert.Equal(string.Empty, ReadFp(dupMissingNoFp, "StayEmpty"));
				}

				// Short-circuits & error paths on dropped Bookmarks table (verifying Warning log level and operation names).
				var dropDbPath = Path.Combine(dir, "drop.db");
				var dropLogPath = Path.Combine(dir, "drop.log");
				Logger.Initialize(new LoggerOptions(dropLogPath, Constants.DefaultMaxLogFileSize, 1000));
				try
				{
					using var dropDb = new PlaylistDatabase(dropDbPath);
					using (var c = new SqliteCommand("DROP TABLE Bookmarks;", GetInternalConnection(dropDb)))
					{
						c.ExecuteNonQuery();
					}
					Assert.Empty(await dropDb.GetBookmarksForFilesAsync(new[] { "", "  " }));
					Assert.Empty(await dropDb.GetBookmarksForFilesAsync(new[] { existing }));
					Assert.Equal(0, await dropDb.ImportBookmarksAsync(new[] { new PlaylistDatabase.BookmarkImportItem(" ", fp, new List<PlaylistBookmarkEntry>()) }));
					Assert.Equal(0, await dropDb.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(existing, fp, new List<PlaylistBookmarkEntry> { new() { Name = "Fail", PositionMs = 1_000 } })
					}));
				}
				finally
				{
					Logger.Shutdown();
				}
				var dropLogText = File.ReadAllText(dropLogPath);
				Assert.Contains("[Warning]", dropLogText, StringComparison.Ordinal);
				Assert.Contains("GetBookmarksForFiles failed:", dropLogText, StringComparison.Ordinal);
				Assert.Contains("ImportBookmarks failed:", dropLogText, StringComparison.Ordinal);
				Assert.DoesNotContain("[Error]", dropLogText, StringComparison.Ordinal);
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PlaylistDatabase_FaceSubjects_RelinkD10CrossVideoBlendAndOrphanPruning()
		{
			var dir = CreateTempDir("face_edges");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				using var db = new PlaylistDatabase(dbPath);
				var vidA = Path.Combine(dir, "a.mp4");
				var vidB = Path.Combine(dir, "b.mp4");
				var vidD10 = Path.Combine(dir, "d10.mp4");
				await db.UpsertFileAsync(new VideoFileInfo { FilePath = vidA, Filename = "a.mp4", Directory = dir, DurationMs = 10_000 });
				await db.UpsertFileAsync(new VideoFileInfo { FilePath = vidB, Filename = "b.mp4", Directory = dir, DurationMs = 10_000 });
				await db.UpsertFileAsync(new VideoFileInfo { FilePath = vidD10, Filename = "d10.mp4", Directory = dir, DurationMs = 10_000 });

				// Empty subjects + valid timestamps
				Assert.Empty(await db.ResolveAndSaveVideoSubjectsAsync(vidA, Array.Empty<ClassifiedFaceSubject>(), linkAcrossVideos: false));

				// Same-video exact SameVideoRelinkCosineThreshold + competing matches + empty embedding + duplicate SubjectId
				var baseVec = UnitVec(128, 0);
				float tSame = FaceSubjectRegistry.SameVideoRelinkCosineThreshold;
				var exactSameVec = new float[128];
				exactSameVec[0] = 0.5f;
				exactSameVec[1] = 0.5f;
				exactSameVec[2] = 0.5f;
				exactSameVec[3] = 0.5f;
				Assert.Equal(tSame, FaceSubjectClusterer.CosineSimilarity(baseVec, exactSameVec));
				var initial = await db.ResolveAndSaveVideoSubjectsAsync(vidA, new[]
				{
					MakeSubject(1, baseVec, count: 2, name: "   ", age: 30, ageConf: 0.75f, gender: "Male", genderConf: 0f, race: "White"),
					MakeSubject(2, UnitVec(128, 5), count: 1, name: "NamedBob")
				}, linkAcrossVideos: false);
				Assert.Equal(2, initial.Count);
				Assert.Null(initial[0].DisplayName);
				Assert.Equal("NamedBob", initial[1].DisplayName);
				var key1 = initial[0].SubjectKey!;
				Assert.Equal(FaceSubjectRegistry.CreateVideoScopedKey(vidA, 1), key1);
				{
					var conn = GetInternalConnection(db);
					using var tsCmd = new SqliteCommand("SELECT CreatedUtc, UpdatedUtc FROM FaceSubjects WHERE SubjectKey = @K;", conn);
					tsCmd.Parameters.AddWithValue("@K", key1);
					using var r = tsCmd.ExecuteReader();
					Assert.True(r.Read());
					Assert.True(DateTime.TryParseExact(r.GetString(0), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
					Assert.True(DateTime.TryParseExact(r.GetString(1), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
				}

				// Mark key1 user-edited and verify rescan preserves IsUserEdited & doesn't inflate SampleCount.
				Assert.NotEmpty(await db.RenameFaceSubjectAsync(key1, "Alice"));
				var rescan = await db.ResolveAndSaveVideoSubjectsAsync(vidA, new[]
				{
					MakeSubject(1, exactSameVec, count: 3), // exact threshold -> relinks to key1 (higher sim)
					MakeSubject(2, UnitVec(128, 0, tSame, 2, MathF.Sqrt(1f - (tSame * tSame))), count: 1), // competes for key1 -> fresh unique key! (SubjectId=2 avoids PK collision)
					MakeSubject(3, Array.Empty<float>(), count: 1) // empty embedding skipped in relink & cross-video
				}, linkAcrossVideos: false);
				Assert.Equal(key1, rescan[0].SubjectKey);
				Assert.Equal("Alice", rescan[0].DisplayName);
				Assert.NotEqual(key1, rescan[1].SubjectKey);
				Assert.NotEqual(rescan[0].SubjectKey, rescan[1].SubjectKey);

				var storedAfterRescan = await db.GetAllFaceSubjectsAsync();
				var alice = storedAfterRescan.Single(s => s.SubjectKey == key1);
				Assert.True(alice.IsUserEdited);
				Assert.Equal(3, alice.SampleCount); // replaced, not inflated (2+3)

				// Cross-video linking: editedBonus (+0.03f) breaks closeness against unedited higher-sim subject,
				// plus exact CrossVideoLinkCosineThreshold match on an unedited subject, plus 512-d mismatch skipped.
				float tCross = FaceSubjectRegistry.CrossVideoLinkCosineThreshold;
				var vecCrossExact = new float[128];
				Array.Copy(alice.Embedding, vecCrossExact, 128);
				float ortho = MathF.Sqrt(1f - (tCross * tCross));
				for (int k = 0; k < 128; k++) vecCrossExact[k] *= tCross;
				vecCrossExact[3] = ortho;
				if (FaceSubjectClusterer.CosineSimilarity(alice.Embedding, vecCrossExact) < tCross)
				{
					vecCrossExact = (float[])alice.Embedding.Clone();
					float tc2 = MathF.BitIncrement(tCross);
					for (int k = 0; k < 128; k++) vecCrossExact[k] *= tc2;
					vecCrossExact[3] = MathF.Sqrt(1f - (tc2 * tc2));
				}
				var resCross = await db.ResolveAndSaveVideoSubjectsAsync(vidB, new[]
				{
					MakeSubject(1, vecCrossExact, count: 2)
				}, linkAcrossVideos: true);
				Assert.Equal(key1, resCross[0].SubjectKey);
				var aliceBlended = (await db.GetAllFaceSubjectsAsync()).Single(s => s.SubjectKey == key1);
				Assert.Equal(5, aliceBlended.SampleCount); // 3 (other video) + 2 (vidB)

				// Unedited exact threshold cross-video match + 512-d skip
				var uneditedSeed = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "u1.mp4"), new[]
				{
					MakeSubject(1, UnitVec(128, 20), count: 1),
					MakeSubject(2, UnitVec(512, 0), count: 1)
				}, linkAcrossVideos: false);
				var vecUneditedExact = UnitVec(128, 20, tCross, 21, MathF.Sqrt(1f - (tCross * tCross)));
				if (FaceSubjectClusterer.CosineSimilarity(UnitVec(128, 20), vecUneditedExact) < tCross)
				{
					vecUneditedExact = UnitVec(128, 20, MathF.BitIncrement(tCross), 21, MathF.Sqrt(1f - (tCross * tCross)));
				}
				var resUnedited = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "u2.mp4"), new[]
				{
					MakeSubject(1, vecUneditedExact, count: 1)
				}, linkAcrossVideos: true);
				Assert.Equal(uneditedSeed[0].SubjectKey, resUnedited[0].SubjectKey);

				// D-10 cross-model upgrade: 512-d -> 128-d preserves NamedOnly (not IsUserEdited) and UserEditedBlankName (IsUserEdited, blank name)
				var legacyInit = await db.ResolveAndSaveVideoSubjectsAsync(vidD10, new[]
				{
					MakeSubject(1, UnitVec(512, 10), name: "NamedOnly"),
					MakeSubject(2, UnitVec(512, 11), name: "   "),
					MakeSubject(3, UnitVec(512, 12), name: "")
				}, linkAcrossVideos: false);
				{
					var conn = GetInternalConnection(db);
					using var upd = new SqliteCommand("UPDATE FaceSubjects SET IsUserEdited = 1 WHERE SubjectKey = @K;", conn);
					upd.Parameters.AddWithValue("@K", legacyInit[1].SubjectKey);
					upd.ExecuteNonQuery();
				}
				var upgraded = await db.ResolveAndSaveVideoSubjectsAsync(vidD10, new[]
				{
					MakeSubject(1, Array.Empty<float>()), // skipped in D-10
					MakeSubject(2, UnitVec(128, 30)),
					MakeSubject(3, UnitVec(128, 31)),
					MakeSubject(4, UnitVec(128, 32))
				}, linkAcrossVideos: false);
				Assert.Equal(legacyInit[0].SubjectKey, upgraded[1].SubjectKey);
				Assert.Equal(legacyInit[1].SubjectKey, upgraded[2].SubjectKey);
				Assert.NotEqual(legacyInit[2].SubjectKey, upgraded[3].SubjectKey);

				// Non-null float column reads exact float, zero reads as 0f.
				var floatCheckFile = Path.Combine(dir, "float_check.mp4");
				var vidCRows = await db.ResolveAndSaveVideoSubjectsAsync(floatCheckFile, new[]
				{
					MakeSubject(1, UnitVec(128, 60), age: 25, ageConf: 0.75f, gender: "Female", genderConf: 0f)
				}, linkAcrossVideos: false);
				Assert.Single(vidCRows);
				var floatReadback = await db.GetVideoFaceSubjectsAsync(floatCheckFile);
				Assert.Single(floatReadback);
				Assert.Equal(0f, floatReadback[0].GenderConfidence);
				Assert.True(Math.Abs(floatReadback[0].AgeConfidence - 0.75f) < 1e-4f);

				// Same-video greedy multi-candidate guard: highest similarity prior wins without being overwritten.
				var vidGreedy = Path.Combine(dir, "greedy.mp4");
				var p0 = UnitVec(128, 50);
				var p1 = UnitVec(128, 50, 0.70f, 51, MathF.Sqrt(1f - (0.70f * 0.70f)));
				var greedySeed = await db.ResolveAndSaveVideoSubjectsAsync(vidGreedy, new[]
				{
					MakeSubject(1, p0),
					MakeSubject(2, p1)
				}, linkAcrossVideos: false);
				var qGreedy = UnitVec(128, 50, 0.99f, 52, MathF.Sqrt(1f - (0.99f * 0.99f)));
				var greedyRescan = await db.ResolveAndSaveVideoSubjectsAsync(vidGreedy, new[]
				{
					MakeSubject(1, qGreedy)
				}, linkAcrossVideos: false);
				Assert.Equal(greedySeed[0].SubjectKey, greedyRescan[0].SubjectKey);

				// Cross-video editedBonus (+0.03f) for NamedOnly and IsUserEdited-blank, plus exact tie (>=) selection.
				float sLow = FaceSubjectRegistry.CrossVideoLinkCosineThreshold + 0.05f;
				float sHigh = sLow + 0.015f;
				var qBonusA = UnitVec(128, 70);
				var bonusASeed = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "bonusA.mp4"), new[]
				{
					MakeSubject(1, UnitVec(128, 70, sLow, 71, MathF.Sqrt(1f - (sLow * sLow))), name: "NamedBonus"),
					MakeSubject(2, UnitVec(128, 70, sHigh, 72, MathF.Sqrt(1f - (sHigh * sHigh))))
				}, linkAcrossVideos: false);
				var bonusAMatch = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "bonusA2.mp4"), new[]
				{
					MakeSubject(1, qBonusA)
				}, linkAcrossVideos: true);
				Assert.Equal(bonusASeed[0].SubjectKey, bonusAMatch[0].SubjectKey);

				var qBonusB = UnitVec(128, 75);
				var bonusBSeed = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "bonusB.mp4"), new[]
				{
					MakeSubject(1, UnitVec(128, 75, sLow, 76, MathF.Sqrt(1f - (sLow * sLow)))),
					MakeSubject(2, UnitVec(128, 75, sHigh, 77, MathF.Sqrt(1f - (sHigh * sHigh))))
				}, linkAcrossVideos: false);
				{
					var conn = GetInternalConnection(db);
					using var markEdited = new SqliteCommand("UPDATE FaceSubjects SET IsUserEdited = 1 WHERE SubjectKey = @K;", conn);
					markEdited.Parameters.AddWithValue("@K", bonusBSeed[0].SubjectKey);
					Assert.Equal(1, markEdited.ExecuteNonQuery());
				}
				var bonusBMatch = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "bonusB2.mp4"), new[]
				{
					MakeSubject(1, qBonusB)
				}, linkAcrossVideos: true);
				Assert.Equal(bonusBSeed[0].SubjectKey, bonusBMatch[0].SubjectKey);

				var qTie = UnitVec(128, 80);
				var tieASeed = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "tieA.mp4"), new[]
				{
					MakeSubject(1, UnitVec(128, 80, sLow, 81, MathF.Sqrt(1f - (sLow * sLow))))
				}, linkAcrossVideos: false);
				var tieBSeed = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "tieB.mp4"), new[]
				{
					MakeSubject(1, UnitVec(128, 80, sLow, 82, MathF.Sqrt(1f - (sLow * sLow))))
				}, linkAcrossVideos: false);
				Assert.NotEqual(tieASeed[0].SubjectKey, tieBSeed[0].SubjectKey);
				var tieMatch = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "tieQ.mp4"), new[]
				{
					MakeSubject(1, qTie)
				}, linkAcrossVideos: true);
				Assert.Equal(tieBSeed[0].SubjectKey, tieMatch[0].SubjectKey);

				// Cross-video hard floor: editedBonus (+0.03f) never rescues a candidate below CrossVideoLinkCosineThreshold.
				var namedFloorSeed = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "strict_floor.mp4"), new[]
				{
					MakeSubject(1, UnitVec(128, 105), name: "NamedFloor")
				}, linkAcrossVideos: false);
				float sBelow = FaceSubjectRegistry.CrossVideoLinkCosineThreshold - 0.01f;
				var qBelow = UnitVec(128, 105, sBelow, 106, MathF.Sqrt(1f - (sBelow * sBelow)));
				Assert.True(FaceSubjectClusterer.CosineSimilarity(UnitVec(128, 105), qBelow) < tCross);
				Assert.True(FaceSubjectClusterer.CosineSimilarity(UnitVec(128, 105), qBelow) + 0.03f > tCross);
				var floorCheck = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "strict_floor2.mp4"), new[]
				{
					MakeSubject(1, qBelow)
				}, linkAcrossVideos: true);
				Assert.NotEqual(namedFloorSeed[0].SubjectKey, floorCheck[0].SubjectKey);

				// Same-frame duplicate embeddings with cross-video linking enabled cannot claim the same canonical key.
				var sameFrame = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "vid_same_frame.mp4"), new[]
				{
					MakeSubject(1, UnitVec(128, 100)),
					MakeSubject(2, UnitVec(128, 100))
				}, linkAcrossVideos: true);
				Assert.NotEqual(sameFrame[0].SubjectKey, sameFrame[1].SubjectKey);

				// D-10 skips empty-embedding prior subject.
				var vidD10Zero = Path.Combine(dir, "d10_zero.mp4");
				var zeroSeed = await db.ResolveAndSaveVideoSubjectsAsync(vidD10Zero, new[]
				{
					MakeSubject(1, Array.Empty<float>(), name: "EmptyPrior")
				}, linkAcrossVideos: false);
				var zeroRescan = await db.ResolveAndSaveVideoSubjectsAsync(vidD10Zero, new[]
				{
					MakeSubject(1, UnitVec(128, 35))
				}, linkAcrossVideos: false);
				Assert.NotEqual(zeroSeed[0].SubjectKey, zeroRescan[0].SubjectKey);

				// Cross-model multi-video D-10 replace vs blend (dim mismatch with otherVideoSamples > 0 replaces embedding cleanly).
				var d10MultiA = Path.Combine(dir, "d10_multi_a.mp4");
				var d10MultiB = Path.Combine(dir, "d10_multi_b.mp4");
				var multiSeed = await db.ResolveAndSaveVideoSubjectsAsync(d10MultiA, new[]
				{
					MakeSubject(1, UnitVec(512, 30), name: "MultiDim")
				}, linkAcrossVideos: false);
				var multiLinked = await db.ResolveAndSaveVideoSubjectsAsync(d10MultiB, new[]
				{
					MakeSubject(1, UnitVec(512, 30))
				}, linkAcrossVideos: true);
				Assert.Equal(multiSeed[0].SubjectKey, multiLinked[0].SubjectKey);
				var multiUpgraded = await db.ResolveAndSaveVideoSubjectsAsync(d10MultiB, new[]
				{
					MakeSubject(1, UnitVec(128, 90))
				}, linkAcrossVideos: false);
				Assert.Equal(multiSeed[0].SubjectKey, multiUpgraded[0].SubjectKey);
				var storedMulti = (await db.GetAllFaceSubjectsAsync()).Single(s => s.SubjectKey == multiSeed[0].SubjectKey);
				Assert.Equal("MultiDim", storedMulti.DisplayName);
				Assert.Equal(128, storedMulti.Embedding.Length);

				// MergeFaceSubjectsAsync guards: missing target returns empty; blank source entries are skipped.
				Assert.Empty(await db.MergeFaceSubjectsAsync("missing_target_key", new[] { key1 }));
				var mergeSrc = await db.ResolveAndSaveVideoSubjectsAsync(Path.Combine(dir, "merge_src.mp4"), new[]
				{
					MakeSubject(1, UnitVec(128, 95))
				}, linkAcrossVideos: false);
				var mergeAffected = await db.MergeFaceSubjectsAsync(key1, new[] { "  ", mergeSrc[0].SubjectKey! });
				Assert.NotEmpty(mergeAffected);
				Assert.DoesNotContain(await db.GetAllFaceSubjectsAsync(), s => s.SubjectKey == mergeSrc[0].SubjectKey);

				// Orphan pruning — both paths:
				// 1) ResolveAndSaveVideoSubjectsAsync (candidateKeys path): unedited unnamed orphan pruned, user-edited orphan kept.
				var orphanFile = Path.Combine(dir, "orphan.mp4");
				await db.UpsertFileAsync(new VideoFileInfo { FilePath = orphanFile, Filename = "orphan.mp4", Directory = dir });
				var oRes = await db.ResolveAndSaveVideoSubjectsAsync(orphanFile, new[]
				{
					MakeSubject(1, UnitVec(128, 40)), // unedited unnamed
					MakeSubject(2, UnitVec(128, 41))  // will be renamed (user-edited)
				}, linkAcrossVideos: false);
				Assert.NotEmpty(await db.RenameFaceSubjectAsync(oRes[1].SubjectKey!, "KeepMe"));
				await db.ResolveAndSaveVideoSubjectsAsync(orphanFile, Array.Empty<ClassifiedFaceSubject>(), linkAcrossVideos: false);
				var remaining = (await db.GetAllFaceSubjectsAsync()).Select(s => s.SubjectKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
				Assert.DoesNotContain(oRes[0].SubjectKey!, remaining);
				Assert.Contains(oRes[1].SubjectKey!, remaining);

				// 2) DeleteFileAsync (candidateKeys == null full-prune path): even user-edited orphan is pruned once unlinked.
				var delRes = await db.ResolveAndSaveVideoSubjectsAsync(orphanFile, new[]
				{
					MakeSubject(1, UnitVec(128, 42))
				}, linkAcrossVideos: false);
				Assert.NotEmpty(await db.RenameFaceSubjectAsync(delRes[0].SubjectKey!, "DeleteMe"));
				await db.DeleteFileAsync(orphanFile);
				var remainingAfterDelete = (await db.GetAllFaceSubjectsAsync()).Select(s => s.SubjectKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
				Assert.DoesNotContain(delRes[0].SubjectKey!, remainingAfterDelete);
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PlaylistDatabase_WalCheckpointRetriesUpsertRollbackCorruptionMigrationAndDispose()
		{
			var dir = CreateTempDir("wal_misc");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				using (var db = new PlaylistDatabase(dbPath))
				{
					// Invalid JSON Metadata reads back as empty dictionary.
					{
						var conn = GetInternalConnection(db);
						using var cmd = new SqliteCommand(
							@"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, Metadata, InPlaylist) VALUES ('C:\bad.mp4', 'bad.mp4', 'C:\', 1000, '{not-json', 1);", conn);
						cmd.ExecuteNonQuery();
					}
					var loaded = await db.GetAllFilesAsync();
					var badRow = loaded.Single(f => f.FilePath == @"C:\bad.mp4");
					Assert.Empty(badRow.Metadata);

					// UpsertFilesAsync partial failure commits good row; total failure rolls back and UpsertFileAsync returns false.
					{
						var conn = GetInternalConnection(db);
						using var trig = new SqliteCommand(
							@"CREATE TRIGGER block_bad BEFORE INSERT ON MediaFiles WHEN NEW.FilePath = 'C:\block.mp4' BEGIN SELECT RAISE(ABORT, 'blocked'); END;", conn);
						trig.ExecuteNonQuery();
					}
					var good = new VideoFileInfo { FilePath = @"C:\good.mp4", Filename = "good.mp4", Directory = @"C:\" };
					var blocked = new VideoFileInfo { FilePath = @"C:\block.mp4", Filename = "block.mp4", Directory = @"C:\" };
					var (ok, fail) = await db.UpsertFilesAsync(new[] { good, blocked });
					Assert.Equal(1, ok);
					Assert.Equal(1, fail);
					Assert.Contains(await db.GetAllFilesAsync(), f => f.FilePath == @"C:\good.mp4");
					Assert.False(await db.UpsertFileAsync(blocked));
					var (ok2, fail2) = await db.UpsertFilesAsync(new[] { blocked });
					Assert.Equal(0, ok2);
					Assert.Equal(1, fail2);

					// CheckpointWalTruncateOrThrow: active reader blocks truncation -> retries, throws IOException, restores busy_timeout.
					using (var conn1 = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
					using (var conn2 = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
					{
						conn1.Open();
						conn2.Open();
						using (var setBt = new SqliteCommand("PRAGMA busy_timeout = 3456;", conn1)) setBt.ExecuteNonQuery();
						using (var w = new SqliteCommand("INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES ('C:\\wal1.mp4', 'wal1.mp4', 'C:\\', 1, 1);", conn1)) w.ExecuteNonQuery();

						using (var rTxn = conn2.BeginTransaction())
						using (var rCmd = new SqliteCommand("SELECT COUNT(*) FROM MediaFiles;", conn2, rTxn))
						{
							_ = rCmd.ExecuteScalar();
							var sw = Stopwatch.StartNew();
							var ex = Assert.Throws<IOException>(() => PlaylistDatabase.CheckpointWalTruncateOrThrow(conn1, maxAttempts: 2));
							sw.Stop();
							Assert.Contains("busy=", ex.Message, StringComparison.Ordinal);
							Assert.True(sw.ElapsedMilliseconds >= 25, $"Expected retry sleep before failing, took {sw.ElapsedMilliseconds}ms.");
						}

						using (var readBt = new SqliteCommand("PRAGMA busy_timeout;", conn1))
						{
							Assert.Equal(3456, Convert.ToInt32(readBt.ExecuteScalar(), CultureInfo.InvariantCulture));
						}

						// Release lock asynchronously -> retry succeeds.
						using (var rTxn = conn2.BeginTransaction())
						using (var rCmd = new SqliteCommand("SELECT COUNT(*) FROM MediaFiles;", conn2, rTxn))
						{
							_ = rCmd.ExecuteScalar();
							var releaseTask = Task.Run(async () =>
							{
								await Task.Delay(30).ConfigureAwait(false);
								rTxn.Commit();
							});
							PlaylistDatabase.CheckpointWalTruncateOrThrow(conn1, maxAttempts: 8);
							await releaseTask;
						}
					}

					// Post-open corruption: RecoverAndRetry succeeds on attempt 2; Recover returns fallback.
					await db.AddBookmarkAsync(@"C:\bm_corrupt.mp4", "BeforeCorrupt", 1_000);
					CorruptPagesAfterHeader(dbPath);
					Assert.True(await db.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\after_corrupt.mp4", Filename = "after_corrupt.mp4", Directory = @"C:\" }));
					CorruptPagesAfterHeader(dbPath);
					Assert.Empty(await db.GetBookmarksAsync(@"C:\bm_corrupt.mp4"));
				}

				// Dispose twice is safe and queries after Dispose return fallback without throwing.
				var dispDb = new PlaylistDatabase(Path.Combine(dir, "disp.db"));
				dispDb.Dispose();
				dispDb.Dispose();
				Assert.Empty(await dispDb.GetAllFilesAsync());
				Assert.False(await dispDb.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\x.mp4", Filename = "x.mp4", Directory = @"C:\" }));
				dispDb.SavePlaybackPositionSync(@"C:\x.mp4", 1_000, 10_000);

				// Legacy v3 migrations: FaceSubjects-only + corrupt 1-byte blob; VideoFaceSubjects-only + corrupt 1-byte blob.
				foreach (var subjectsOnly in new[] { true, false })
				{
					var legPath = Path.Combine(dir, subjectsOnly ? "leg_fs.db" : "leg_vfs.db");
					using (var raw = new SqliteConnection($"Data Source={legPath};Pooling=False"))
					{
						raw.Open();
						using var setup = new SqliteCommand(@"
							CREATE TABLE FaceSubjects (SubjectKey TEXT PRIMARY KEY, DisplayName TEXT, MergedIntoKey TEXT, EmbeddingBlob BLOB, EmbeddingDim INTEGER, SampleCount INTEGER, IsUserEdited INTEGER, AttributesSummary TEXT, CreatedUtc TEXT, UpdatedUtc TEXT);
							CREATE TABLE VideoFaceSubjects (FilePath TEXT, LocalSubjectId INTEGER, SubjectKey TEXT, DisplayName TEXT, EmbeddingBlob BLOB, AppearanceCount INTEGER, ScreenTimeMs INTEGER, FirstSeenMs INTEGER, LastSeenMs INTEGER, EstimatedAge INTEGER, AgeMin INTEGER, AgeMax INTEGER, AgeBucket TEXT, AgeConfidence REAL, AgeUncertain INTEGER, Gender TEXT, GenderConfidence REAL, GenderUncertain INTEGER, Race TEXT, RaceConfidence REAL, RaceUncertain INTEGER, PRIMARY KEY (FilePath, LocalSubjectId));
							PRAGMA user_version = 3;", raw);
						setup.ExecuteNonQuery();

						var vec = UnitVec(128, 0);
						var rawBytes = new byte[vec.Length * 4];
						Buffer.BlockCopy(vec, 0, rawBytes, 0, rawBytes.Length);
						if (subjectsOnly)
						{
							using var ins = new SqliteCommand("INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc) VALUES ('k1', 'N1', @B, 128, 1, 0, '', '2026-01-01', '2026-01-01'), ('kbad', 'Bad', X'01', 0, 1, 0, '', '2026-01-01', '2026-01-01');", raw);
							ins.Parameters.AddWithValue("@B", rawBytes);
							ins.ExecuteNonQuery();
						}
						else
						{
							using var ins = new SqliteCommand("INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey, DisplayName, EmbeddingBlob, AppearanceCount, ScreenTimeMs, FirstSeenMs, LastSeenMs) VALUES ('C:\\v.mp4', 1, 'k1', 'N1', @B, 1, 1000, 0, 1000), ('C:\\v.mp4', 2, 'kbad', 'Bad', X'01', 1, 1000, 0, 1000);", raw);
							ins.Parameters.AddWithValue("@B", rawBytes);
							ins.ExecuteNonQuery();
						}
					}

					using (var migrated = new PlaylistDatabase(legPath))
					{
						var conn = GetInternalConnection(migrated);
						string tbl = subjectsOnly ? "FaceSubjects" : "VideoFaceSubjects";
						using var q = new SqliteCommand($"SELECT EmbeddingBlob FROM {tbl} WHERE SubjectKey = 'k1';", conn);
						var blob = (byte[])q.ExecuteScalar()!;
						Assert.True(FaceSubjectRegistry.IsProtectedEmbeddingBlob(blob));
						using var qBad = new SqliteCommand($"SELECT EmbeddingBlob FROM {tbl} WHERE SubjectKey = 'kbad';", conn);
						var badBlob = (byte[])qBad.ExecuteScalar()!;
						Assert.Equal(new byte[] { 0x01 }, badBlob);
					}
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, QueryUserVersion(legPath));
				}

				// OpenAndInitializeSchema error log, transaction rollback, and rethrow on conflicting view.
				var viewDbPath = Path.Combine(dir, "view_conflict.db");
				var viewLogPath = Path.Combine(dir, "view_conflict.log");
				using (var raw = new SqliteConnection($"Data Source={viewDbPath};Pooling=False"))
				{
					raw.Open();
					using var v = new SqliteCommand("CREATE VIEW Bookmarks AS SELECT 1;", raw);
					v.ExecuteNonQuery();
				}
				Logger.Initialize(new LoggerOptions(viewLogPath, Constants.DefaultMaxLogFileSize, 1000));
				try
				{
					Assert.Throws<SqliteException>(() => new PlaylistDatabase(viewDbPath));
				}
				finally
				{
					Logger.Shutdown();
				}
				var viewLogText = File.ReadAllText(viewLogPath);
				Assert.Contains("[Error]", viewLogText, StringComparison.Ordinal);
				Assert.Contains("Playlist database schema init failed:", viewLogText, StringComparison.Ordinal);
				using (var raw = new SqliteConnection($"Data Source={viewDbPath};Pooling=False"))
				{
					raw.Open();
					using var chk = new SqliteCommand("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MediaFiles';", raw);
					Assert.Equal(0L, Convert.ToInt64(chk.ExecuteScalar(), CultureInfo.InvariantCulture));
				}

				// EnsureColumnExists returns false when InPlaylist already exists on v2 database (preserves active rows).
				var v2HasColPath = Path.Combine(dir, "v2_has_col.db");
				using (var raw = new SqliteConnection($"Data Source={v2HasColPath};Pooling=False"))
				{
					raw.Open();
					using var s = new SqliteCommand(@"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, LastPlayed TEXT, FaceScanHash TEXT, FaceSubjectsSummary TEXT, Metadata TEXT, InPlaylist INTEGER NOT NULL DEFAULT 1);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES ('C:\keep_v2.mp4', 'keep_v2.mp4', 'C:\', 1000, 1);
						PRAGMA user_version = 2;", raw);
					s.ExecuteNonQuery();
				}
				using (var v2Db = new PlaylistDatabase(v2HasColPath))
				{
					Assert.Single(await v2Db.GetAllFilesAsync(), f => f.FilePath == @"C:\keep_v2.mp4");
				}

				// SavePlaybackPositionSync post-open corruption triggers quarantine & recovery.
				var syncCorruptPath = Path.Combine(dir, "sync_corrupt.db");
				using (var sdb = new PlaylistDatabase(syncCorruptPath))
				{
					bool quarantined = false;
					sdb.DatabaseQuarantined += _ => quarantined = true;
					Assert.True(await sdb.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\seed_sync.mp4", Filename = "seed_sync.mp4", Directory = @"C:\" }));
					CorruptPagesAfterHeader(syncCorruptPath);
					sdb.SavePlaybackPositionSync(@"C:\sync_corrupt.mp4", 15_000, 60_000);
					Assert.True(quarantined);
					Assert.True(await sdb.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\after_sync.mp4", Filename = "after_sync.mp4", Directory = @"C:\" }));
				}

				// ClearAllFaceDataAsync handles empty Metadata, malformed JSON Metadata, and mixed face_*/non-face tags.
				var clearDbPath = Path.Combine(dir, "clear_meta.db");
				using (var clearDb = new PlaylistDatabase(clearDbPath))
				{
					{
						var conn = GetInternalConnection(clearDb);
						using var ins = new SqliteCommand(@"
							INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, FaceScanHash, Metadata, InPlaylist) VALUES
							('C:\clear_empty.mp4', 'clear_empty.mp4', 'C:\', 1000, 'h1', '', 1),
							('C:\clear_badjson.mp4', 'clear_badjson.mp4', 'C:\', 1000, 'h2', '{not-json', 1),
							('C:\clear_good.mp4', 'clear_good.mp4', 'C:\', 1000, 'h3', '{""face_count"":""1"",""keep"":""yes""}', 1);", conn);
						ins.ExecuteNonQuery();
					}
					Assert.Equal(3, await clearDb.ClearAllFaceDataAsync());
					{
						var conn = GetInternalConnection(clearDb);
						string ReadMeta(string path)
						{
							using var c = new SqliteCommand("SELECT Metadata FROM MediaFiles WHERE FilePath = @P;", conn);
							c.Parameters.AddWithValue("@P", path);
							return Convert.ToString(c.ExecuteScalar()) ?? string.Empty;
						}
						Assert.Equal(string.Empty, ReadMeta(@"C:\clear_empty.mp4"));
						Assert.Equal(string.Empty, ReadMeta(@"C:\clear_badjson.mp4"));
						var goodMeta = ReadMeta(@"C:\clear_good.mp4");
						Assert.Contains("keep", goodMeta, StringComparison.Ordinal);
						Assert.DoesNotContain("face_count", goodMeta, StringComparison.Ordinal);
					}
				}
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task OtherMutatedCoreFiles_KillBoundaryAndEdgeMutants()
		{
			var dir = CreateTempDir("core_other");
			try
			{
				// PlaylistFiles boundaries
				var clip = Path.Combine(dir, "clip.mp4");
				var files = new[] { new VideoFileInfo { FilePath = clip, Filename = "clip.mp4", DurationMs = 10_000 } };
				var emptyBmMap = new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase)
				{
					[clip] = new PlaylistFileBookmarks { ContentFingerprint = "v1:1:abc", Bookmarks = new List<PlaylistBookmarkEntry>() }
				};
				var jsonOut = PlaylistFiles.BuildJson(files, bookmarksByPath: emptyBmMap);
				Assert.DoesNotContain("Bookmarks", jsonOut, StringComparison.Ordinal);
				Assert.DoesNotContain("ContentFingerprint", jsonOut, StringComparison.Ordinal);
				var xspfOut = PlaylistFiles.BuildXspf(files, bookmarksByPath: emptyBmMap).ToString();
				Assert.DoesNotContain("<extension", xspfOut, StringComparison.Ordinal);

				var noFpMap = new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase)
				{
					[clip] = new PlaylistFileBookmarks { ContentFingerprint = "  ", Bookmarks = new List<PlaylistBookmarkEntry> { new() { Name = "M", PositionMs = 1_000 } } }
				};
				Assert.DoesNotContain("ContentFingerprint", PlaylistFiles.BuildJson(files, bookmarksByPath: noFpMap), StringComparison.Ordinal);
				Assert.DoesNotContain("fingerprint=", PlaylistFiles.BuildXspf(files, bookmarksByPath: noFpMap).ToString(), StringComparison.Ordinal);

				var m3uZero = PlaylistFiles.ParseM3u("#EXTM3U\n#EXTINF:0,Zero\n" + clip + "\n", dir);
				Assert.Single(m3uZero);
				Assert.Equal(0L, m3uZero[0].DurationMs);

				Assert.False(PlaylistFiles.TryResolveLocation("http://example.com/a.mp4", dir, out _));
				Assert.False(PlaylistFiles.TryResolveLocation("file://server/share/a.mp4", dir, out _));
				Assert.True(PlaylistFiles.TryResolveLocation("a:rel.mp4", dir, out var relResolved));
				Assert.Contains("rel.mp4", relResolved, StringComparison.OrdinalIgnoreCase);

				// Two <extension> elements with fp1 then fp2 keep fp1; extension with only invalid pos returns null.
				var dualExt = $@"<?xml version=""1.0"" encoding=""utf-8""?><playlist version=""1"" xmlns=""http://xspf.org/ns/0/""><trackList><track><location>{new Uri(clip).AbsoluteUri}</location><extension application=""{PlaylistFiles.MediaPlayerXspfExtensionApp}""><mp:bookmarks xmlns:mp=""{PlaylistFiles.MediaPlayerXspfExtensionApp}"" fingerprint=""fp1""><mp:bookmark positionMs=""1000"">One</mp:bookmark></mp:bookmarks></extension><extension application=""{PlaylistFiles.MediaPlayerXspfExtensionApp}""><mp:bookmarks xmlns:mp=""{PlaylistFiles.MediaPlayerXspfExtensionApp}"" fingerprint=""fp2""><mp:bookmark positionMs=""2000"">Two</mp:bookmark></mp:bookmarks></extension></track></trackList></playlist>";
				var dualParsed = PlaylistFiles.ParseXspf(System.Text.Encoding.UTF8.GetBytes(dualExt), dir);
				Assert.Equal("fp1", dualParsed[0].ContentFingerprint);
				Assert.Equal(2, dualParsed[0].Bookmarks!.Count);

				// PathValidator edge cases
				Assert.False(PathValidator.IsNonLocalOrDevicePrefix("/"));
				Assert.True(PathValidator.IsNonLocalOrDevicePrefix("//"));
				Assert.False(PathValidator.TryGetLocalFilePath("file://host/share/v.mp4", out _));
				Assert.False(PathValidator.TryGetLocalFilePath("http://host/v.mp4", out _));
				Assert.False(PathValidator.TryCreateFileUri(@"\\server\share\v.mp4", out _));

				// UserSettings edge cases
				var sSameVer = new UserSettings { SettingsVersion = UserSettings.CurrentSettingsVersion.ToString(CultureInfo.InvariantCulture), SnapshotDirectory = "   " };
				sSameVer.MigrateLegacySettings();
				Assert.Null(sSameVer.SnapshotDirectory);
				Assert.Equal("10", sSameVer.SettingsVersion);

				var badJsonPath = Path.Combine(dir, "bad_settings.json");
				File.WriteAllText(badJsonPath, "{broken");
				Assert.Equal(100, UserSettings.LoadFromPath(badJsonPath).VolumePercent == Constants.DefaultVolumePercent ? 100 : 0);

				var dirAsFile = Path.Combine(dir, "is_a_dir");
				Directory.CreateDirectory(dirAsFile);
				await sSameVer.SaveToPathAsync(dirAsFile); // logs IOException without throwing

				// PlaylistFilterParser edge cases (include:uncertain trailing/middle + metadata)
				var multiMeta = new VideoFileInfo
				{
					FilePath = clip,
					Filename = "clip.mp4",
					Title = "Hello World",
					Genre = "Drama",
					Metadata = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" }
				};
				Assert.True(PlaylistFilterParser.MatchesFilter(multiMeta, "title:hello include:uncertain", PlaylistFilterField.All));
				Assert.True(PlaylistFilterParser.MatchesFilter(multiMeta, "title:hello include:uncertain genre:drama", PlaylistFilterField.All));
				Assert.True(PlaylistFilterParser.MatchesFilter(multiMeta, "1", PlaylistFilterField.All));

				// PlaylistColumns FaceSubjects equal-count alphabetical tie-break
				var fA = new VideoFileInfo { FilePath = @"C:\1.mp4", Filename = "1.mp4", Metadata = new Dictionary<string, string> { [FaceScanMetadata.SubjectsSummaryKey] = "Zara", [FaceScanMetadata.SubjectsCountKey] = "1" } };
				var fB = new VideoFileInfo { FilePath = @"C:\2.mp4", Filename = "2.mp4", Metadata = new Dictionary<string, string> { [FaceScanMetadata.SubjectsSummaryKey] = "Anna", [FaceScanMetadata.SubjectsCountKey] = "1" } };
				int faceColIdx = PlaylistColumns.IndexOfKey("FaceSubjects", extended: false);
				Assert.True(faceColIdx >= 0);
				Assert.True(PlaylistColumns.Compare(fB, fA, faceColIdx, extended: false, SortOrder.Ascending) < 0);

				// PlaylistColumnLayout move to same index + invalid width fallback
				var layout = new PlaylistColumnLayout();
				int firstSpec = layout.SpecIndexFromDisplay(0, extended: false);
				layout.MoveDisplayIndex(0, 0, extended: false);
				Assert.Equal(firstSpec, layout.SpecIndexFromDisplay(0, extended: false));
				Assert.False(layout.SetColumnWidth("Filename", -10));

				// PlaylistSortStack exact level == Count
				var stack = new PlaylistSortStack();
				stack.SetLevel(1, "Filename", SortOrder.Ascending);
				stack.SetLevel(1, "Duration", SortOrder.Descending);
				Assert.Single(stack.Entries);
				Assert.Equal("Duration", stack.Entries[0].ColumnKey);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
