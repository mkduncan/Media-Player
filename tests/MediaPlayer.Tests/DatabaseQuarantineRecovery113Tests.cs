using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MediaPlayer;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class DatabaseQuarantineRecovery113Tests
	{
		private static readonly byte[] SqliteMagicBytes = Encoding.ASCII.GetBytes("SQLite format 3\0");

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_{prefix}_{Guid.NewGuid():N}");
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
				// Best-effort cleanup for Windows handle latency.
			}
		}

		private static void CheckpointAndClose(string dbPath)
		{
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using var cmd = new SqliteCommand("PRAGMA wal_checkpoint(TRUNCATE);", conn);
			cmd.ExecuteNonQuery();
		}

		private static (int PageSize, Dictionary<string, int> RootPages, HashSet<int> AllRootPages) InspectSchemaPages(string dbPath)
		{
			CheckpointAndClose(dbPath);
			int pageSize;
			var rootPages = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var allRoots = new HashSet<int>();
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using (var psCmd = new SqliteCommand("PRAGMA page_size;", conn))
			{
				pageSize = Convert.ToInt32(psCmd.ExecuteScalar());
			}
			using (var smCmd = new SqliteCommand("SELECT name, rootpage FROM sqlite_master WHERE rootpage IS NOT NULL;", conn))
			using (var reader = smCmd.ExecuteReader())
			{
				while (reader.Read())
				{
					var name = reader.GetString(0);
					int rp = reader.GetInt32(1);
					rootPages[name] = rp;
					allRoots.Add(rp);
				}
			}
			return (pageSize, rootPages, allRoots);
		}

		private static int CorruptTableRootPage(string dbPath, string tableName)
		{
			var (pageSize, rootPages, allRoots) = InspectSchemaPages(dbPath);
			Assert.True(rootPages.TryGetValue(tableName, out int targetPage), $"Table '{tableName}' not found in sqlite_master.");
			Assert.True(targetPage > 1, $"Expected {tableName} rootpage > 1, got {targetPage}.");
			int collisions = allRoots.Count == rootPages.Count ? 0 : rootPages.Values.Count(rp => rp == targetPage) - 1;
			Assert.Equal(0, collisions);

			OverwritePageWithFF(dbPath, targetPage, pageSize);
			return targetPage;
		}

		private static int CorruptTableRootPages(string dbPath, params string[] tableNames)
		{
			var (pageSize, rootPages, _) = InspectSchemaPages(dbPath);
			foreach (var tableName in tableNames)
			{
				Assert.True(rootPages.TryGetValue(tableName, out int targetPage), $"Table '{tableName}' not found in sqlite_master.");
				Assert.True(targetPage > 1, $"Expected {tableName} rootpage > 1, got {targetPage}.");
				OverwritePageWithFF(dbPath, targetPage, pageSize);
			}
			return tableNames.Length;
		}

		private static int CorruptSingleLeafPageContainingMarker(string dbPath, string markerAscii)
		{
			var (pageSize, _, allRoots) = InspectSchemaPages(dbPath);
			var bytes = File.ReadAllBytes(dbPath);
			var markerBytes = Encoding.ASCII.GetBytes(markerAscii);
			int pageCount = bytes.Length / pageSize;
			int matchedPage = -1;

			for (int p = 2; p <= pageCount; p++)
			{
				if (allRoots.Contains(p)) continue;
				int start = (p - 1) * pageSize;
				// 0x0D = SQLite table B-tree leaf page (skip 0x0A index leaf pages so the table scan itself hits corruption).
				if (bytes[start] != 0x0D) continue;
				var span = bytes.AsSpan(start, pageSize);
				if (span.IndexOf(markerBytes) >= 0)
				{
					matchedPage = p;
					break;
				}
			}

			Assert.True(matchedPage > 1, $"Could not find non-root table leaf page (0x0D) containing marker '{markerAscii}' across {pageCount} pages.");
			OverwritePageWithFF(dbPath, matchedPage, pageSize);
			return matchedPage;
		}

		private static void OverwritePageWithFF(string dbPath, int oneBasedPage, int pageSize)
		{
			using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			long offset = (long)(oneBasedPage - 1) * pageSize;
			Assert.True(fs.Length >= offset + pageSize, $"DB length {fs.Length} too small for page {oneBasedPage} (size {pageSize}).");
			var junk = new byte[pageSize];
			Array.Fill(junk, (byte)0xFF);
			fs.Seek(offset, SeekOrigin.Begin);
			fs.Write(junk, 0, junk.Length);
			fs.Flush();
		}

		private static void CorruptHeaderMagic(string dbPath, byte[] replacement16)
		{
			Assert.Equal(16, replacement16.Length);
			using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			fs.Seek(0, SeekOrigin.Begin);
			fs.Write(replacement16, 0, replacement16.Length);
			fs.Flush();
		}

		[Fact]
		public async Task PostOpenCorruption_InMediaFiles_RecoversBookmarksAndResumePositions_WithExactColumns()
		{
			var dir = CreateTempDir("dbrec_post");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string targetVideo = @"C:\media\sample_video.mp4";
				const string expectedBmFp = "v2:bmfp1234567890";
				const string expectedPosFp = "v2:posfp0987654321";
				long bm1Id;
				long bm2Id;
				string bm1Created;
				string bm2Created;
				string posUpdated;

				using (var seed = new PlaylistDatabase(dbPath))
				{
					var filler = Enumerable.Range(0, 120)
						.Select(i => new VideoFileInfo
						{
							FilePath = $@"C:\media\clip_{i:D4}.mp4",
							Filename = $"clip_{i:D4}.mp4",
							Directory = @"C:\media",
							DurationMs = 60_000 + i
						})
						.ToList();
					Assert.Equal((120, 0), await seed.UpsertFilesAsync(filler));
					var bm1 = await seed.AddBookmarkAsync(targetVideo, "Intro Mark", 2_000, expectedBmFp);
					var bm2 = await seed.AddBookmarkAsync(targetVideo, "Middle Mark", 8_000, expectedBmFp);
					Assert.NotNull(bm1);
					Assert.NotNull(bm2);
					bm1Id = bm1!.Id;
					bm2Id = bm2!.Id;
					bm1Created = bm1.CreatedUtc;
					bm2Created = bm2.CreatedUtc;
					await seed.SavePlaybackPositionAsync(targetVideo, 12_345, 120_000, expectedPosFp);
				}

				using (var ro = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					ro.Open();
					using var cmd = new SqliteCommand("SELECT UpdatedUtc FROM PlaybackPositions WHERE FilePath = @p;", ro);
					cmd.Parameters.AddWithValue("@p", targetVideo);
					posUpdated = Convert.ToString(cmd.ExecuteScalar())!;
					Assert.False(string.IsNullOrWhiteSpace(posUpdated));
				}

				_ = CorruptTableRootPage(dbPath, "MediaFiles");

				var events = new List<string>();
				using var db = new PlaylistDatabase(dbPath);
				db.DatabaseQuarantined += msg => events.Add(msg);

				var files = await db.GetAllFilesAsync();
				Assert.Equal(120, files.Count);
				Assert.Equal(
					Enumerable.Range(0, 120).Select(i => $@"C:\media\clip_{i:D4}.mp4").ToList(),
					files.Select(f => f.FilePath).ToList());
				Assert.Equal(120, db.LastRecoveredMediaFilesCountForTests);
				Assert.Single(events);
				var notice = events[0];
				Assert.Contains("playlist.db", notice, StringComparison.Ordinal);
				Assert.Contains("120 playlist entries", notice, StringComparison.Ordinal);
				Assert.Contains("2 bookmarks", notice, StringComparison.Ordinal);
				Assert.Contains("1 resume position", notice, StringComparison.Ordinal);
				Assert.Equal((2, 1), db.LastRecoveryCountsForTests);
				Assert.Equal(notice, db.StartupQuarantineNotice);

				using (var verify = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					verify.Open();
					using (var bmCmd = new SqliteCommand("SELECT Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint FROM Bookmarks ORDER BY Id ASC;", verify))
					using (var r = bmCmd.ExecuteReader())
					{
						Assert.True(r.Read());
						Assert.Equal(bm1Id, r.GetInt64(0));
						Assert.Equal(targetVideo, r.GetString(1));
						Assert.Equal("Intro Mark", r.GetString(2));
						Assert.Equal(2_000L, r.GetInt64(3));
						Assert.Equal(bm1Created, r.GetString(4));
						Assert.Equal(expectedBmFp, r.GetString(5));

						Assert.True(r.Read());
						Assert.Equal(bm2Id, r.GetInt64(0));
						Assert.Equal(targetVideo, r.GetString(1));
						Assert.Equal("Middle Mark", r.GetString(2));
						Assert.Equal(8_000L, r.GetInt64(3));
						Assert.Equal(bm2Created, r.GetString(4));
						Assert.Equal(expectedBmFp, r.GetString(5));
						Assert.False(r.Read());
					}

					using (var posCmd = new SqliteCommand("SELECT FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint FROM PlaybackPositions;", verify))
					using (var r = posCmd.ExecuteReader())
					{
						Assert.True(r.Read());
						Assert.Equal(targetVideo, r.GetString(0));
						Assert.Equal(12_345L, r.GetInt64(1));
						Assert.Equal(120_000L, r.GetInt64(2));
						Assert.Equal(posUpdated, r.GetString(3));
						Assert.Equal(expectedPosFp, r.GetString(4));
						Assert.False(r.Read());
					}
				}

				Assert.NotEmpty(Directory.GetFiles(dir, "playlist.db.corrupt.*"));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void BuildQuarantineNotice_FormatsSingularPluralAndPlainMessagesCorrectly()
		{
			Assert.Equal(
				UiStrings.Format("Db_PlaylistQuarantined", "playlist.db"),
				PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 0, 0));

			var oneBmZeroPos = PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 1, 0);
			Assert.Contains("1 bookmark", oneBmZeroPos, StringComparison.Ordinal);
			Assert.DoesNotContain("1 bookmarks", oneBmZeroPos, StringComparison.Ordinal);
			Assert.Contains("0 resume positions", oneBmZeroPos, StringComparison.Ordinal);

			var zeroBmOnePos = PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 0, 1);
			Assert.Contains("0 bookmarks", zeroBmOnePos, StringComparison.Ordinal);
			Assert.Contains("1 resume position", zeroBmOnePos, StringComparison.Ordinal);
			Assert.DoesNotContain("1 resume positions", zeroBmOnePos, StringComparison.Ordinal);

			var twoBmThreePos = PlaylistDatabase.BuildQuarantineNotice(@"C:\x\playlist.db", 2, 3);
			Assert.Contains("2 bookmarks", twoBmThreePos, StringComparison.Ordinal);
			Assert.Contains("3 resume positions", twoBmThreePos, StringComparison.Ordinal);
		}

		[Fact]
		public async Task PostOpenCorruption_InBookmarksMiddleLeafPage_RecoversBothSidesInOrderAndKeepsPositions()
		{
			var dir = CreateTempDir("dbrec_bm_leaf");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string posVideoA = @"C:\media\pos_a.mp4";
				const string posVideoB = @"C:\media\pos_b.mp4";
				string earlyMarker = "BM_MARKER_0000";
				string middleMarker = "BM_MARKER_0030";
				string lateMarker = "BM_MARKER_0059";
				var pathPad = new string('x', 280);
				var namePad = new string('n', 80);

				using (var seed = new PlaylistDatabase(dbPath))
				{
					await seed.SavePlaybackPositionAsync(posVideoA, 15_000, 90_000);
					await seed.SavePlaybackPositionAsync(posVideoB, 25_000, 120_000);
				}
				using (var bulk = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					bulk.Open();
					using var txn = bulk.BeginTransaction();
					using var ins = new SqliteCommand(
						"INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@p, @n, @pos, '2026-01-01T00:00:00Z', '');",
						bulk, txn);
					var pPath = ins.Parameters.Add("@p", SqliteType.Text);
					var pName = ins.Parameters.Add("@n", SqliteType.Text);
					var pPos = ins.Parameters.Add("@pos", SqliteType.Integer);
					for (int i = 0; i < 60; i++)
					{
						var marker = $"BM_MARKER_{i:D4}";
						pPath.Value = $@"C:\media\{marker}_{pathPad}.mp4";
						pName.Value = $"{marker}_{namePad}";
						pPos.Value = (i + 1) * 1_000L;
						ins.ExecuteNonQuery();
					}
					txn.Commit();
				}

				_ = CorruptSingleLeafPageContainingMarker(dbPath, middleMarker);

				using var db = new PlaylistDatabase(dbPath);
				_ = await db.GetBookmarksAsync($@"C:\media\{middleMarker}_{pathPad}.mp4");

				Assert.NotNull(db.StartupQuarantineNotice);
				var (recBm, recPos) = db.LastRecoveryCountsForTests;
				Assert.InRange(recBm, 5, 59);
				Assert.Equal(2, recPos);

				var recoveredIds = new List<long>();
				var recoveredNames = new List<string>();
				using (var verify = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					verify.Open();
					using var cmd = new SqliteCommand("SELECT Id, Name FROM Bookmarks ORDER BY rowid ASC;", verify);
					using var r = cmd.ExecuteReader();
					while (r.Read())
					{
						recoveredIds.Add(r.GetInt64(0));
						recoveredNames.Add(r.GetString(1));
					}
				}

				Assert.Equal(recBm, recoveredIds.Count);
				Assert.Equal(recoveredIds.OrderBy(x => x).ToList(), recoveredIds);
				Assert.Contains(recoveredNames, n => n.StartsWith(earlyMarker, StringComparison.Ordinal));
				Assert.Contains(recoveredNames, n => n.StartsWith(lateMarker, StringComparison.Ordinal));
				Assert.DoesNotContain(recoveredNames, n => n.StartsWith(middleMarker, StringComparison.Ordinal));
				Assert.Equal(15_000L, await db.GetPlaybackPositionAsync(posVideoA));
				Assert.Equal(25_000L, await db.GetPlaybackPositionAsync(posVideoB));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PostOpenCorruption_InBookmarksRootPage_RecoversResumePositionsAndReportsZeroBookmarks()
		{
			var dir = CreateTempDir("dbrec_bm_root");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string videoA = @"C:\media\bm_root_a.mp4";
				const string videoB = @"C:\media\bm_root_b.mp4";
				using (var seed = new PlaylistDatabase(dbPath))
				{
					Assert.NotNull(await seed.AddBookmarkAsync(videoA, "Lost One", 2_000));
					Assert.NotNull(await seed.AddBookmarkAsync(videoB, "Lost Two", 5_000));
					await seed.SavePlaybackPositionAsync(videoA, 14_000, 90_000);
					await seed.SavePlaybackPositionAsync(videoB, 28_000, 120_000);
				}

				_ = CorruptTableRootPage(dbPath, "Bookmarks");

				using var db = new PlaylistDatabase(dbPath);
				var bms = await db.GetBookmarksAsync(videoA);
				Assert.Empty(bms);
				Assert.Equal((0, 2), db.LastRecoveryCountsForTests);
				Assert.NotNull(db.StartupQuarantineNotice);
				Assert.Contains("0 bookmarks", db.StartupQuarantineNotice!, StringComparison.Ordinal);
				Assert.Contains("2 resume positions", db.StartupQuarantineNotice!, StringComparison.Ordinal);
				Assert.Equal(14_000L, await db.GetPlaybackPositionAsync(videoA));
				Assert.Equal(28_000L, await db.GetPlaybackPositionAsync(videoB));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PostOpenCorruption_InPlaybackPositionsMiddleLeafPage_RecoversBothSidesAndKeepsBookmarks()
		{
			var dir = CreateTempDir("dbrec_pos_leaf");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string bmVideo = @"C:\media\keep_bm.mp4";
				string earlyMarker = "POS_MARKER_0000";
				string middleMarker = "POS_MARKER_0030";
				string lateMarker = "POS_MARKER_0059";
				var pad = new string('p', 420);

				using (var seed = new PlaylistDatabase(dbPath))
				{
					Assert.NotNull(await seed.AddBookmarkAsync(bmVideo, "Surviving Bookmark", 9_000L));
				}
				using (var bulk = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					bulk.Open();
					using var txn = bulk.BeginTransaction();
					using var ins = new SqliteCommand(
						"INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (@p, @pos, 600000, '2026-01-01T00:00:00Z', '');",
						bulk, txn);
					var pPath = ins.Parameters.Add("@p", SqliteType.Text);
					var pPos = ins.Parameters.Add("@pos", SqliteType.Integer);
					for (int i = 0; i < 60; i++)
					{
						pPath.Value = $@"C:\media\POS_MARKER_{i:D4}_{pad}.mp4";
						pPos.Value = 5_000L + i * 100L;
						ins.ExecuteNonQuery();
					}
					txn.Commit();
				}

				_ = CorruptSingleLeafPageContainingMarker(dbPath, middleMarker);

				using var db = new PlaylistDatabase(dbPath);
				_ = await db.GetPlaybackPositionAsync($@"C:\media\{middleMarker}_{pad}.mp4");

				Assert.NotNull(db.StartupQuarantineNotice);
				var (recBm, recPos) = db.LastRecoveryCountsForTests;
				Assert.Equal(1, recBm);
				Assert.InRange(recPos, 5, 59);

				var recoveredPaths = new List<string>();
				using (var verify = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					verify.Open();
					using var cmd = new SqliteCommand("SELECT FilePath FROM PlaybackPositions;", verify);
					using var r = cmd.ExecuteReader();
					while (r.Read()) recoveredPaths.Add(r.GetString(0));
				}

				Assert.Equal(recPos, recoveredPaths.Count);
				Assert.Contains(recoveredPaths, p => p.Contains(earlyMarker, StringComparison.Ordinal));
				Assert.Contains(recoveredPaths, p => p.Contains(lateMarker, StringComparison.Ordinal));
				Assert.DoesNotContain(recoveredPaths, p => p.Contains(middleMarker, StringComparison.Ordinal));
				Assert.Single(await db.GetBookmarksAsync(bmVideo));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PostOpenCorruption_InBothMediaFilesAndBookmarks_RecoversPositionsOnly()
		{
			var dir = CreateTempDir("dbrec_both");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string videoA = @"C:\media\both_a.mp4";
				const string videoB = @"C:\media\both_b.mp4";
				using (var seed = new PlaylistDatabase(dbPath))
				{
					Assert.True(await seed.UpsertFileAsync(new VideoFileInfo { FilePath = videoA, Filename = "both_a.mp4", Directory = @"C:\media", DurationMs = 60_000 }));
					Assert.NotNull(await seed.AddBookmarkAsync(videoA, "Mark", 3_000));
					await seed.SavePlaybackPositionAsync(videoA, 10_000, 60_000);
					await seed.SavePlaybackPositionAsync(videoB, 20_000, 90_000);
				}

				_ = CorruptTableRootPages(dbPath, "MediaFiles", "Bookmarks");

				using var db = new PlaylistDatabase(dbPath);
				Assert.Empty(await db.GetAllFilesAsync());
				Assert.Equal((0, 2), db.LastRecoveryCountsForTests);
				Assert.NotNull(db.StartupQuarantineNotice);
				Assert.Contains("0 bookmarks", db.StartupQuarantineNotice!, StringComparison.Ordinal);
				Assert.Contains("2 resume positions", db.StartupQuarantineNotice!, StringComparison.Ordinal);
				Assert.Equal(10_000L, await db.GetPlaybackPositionAsync(videoA));
				Assert.Equal(20_000L, await db.GetPlaybackPositionAsync(videoB));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PostOpenCorruption_AllThreeTablesDamaged_RecreatesEmptyDbWithPlainNotice()
		{
			var dir = CreateTempDir("dbrec_all3");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using (var seed = new PlaylistDatabase(dbPath))
				{
					Assert.True(await seed.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\media\a.mp4", Filename = "a.mp4", Directory = @"C:\media", DurationMs = 60_000 }));
					Assert.NotNull(await seed.AddBookmarkAsync(@"C:\media\a.mp4", "Mark", 3_000));
					await seed.SavePlaybackPositionAsync(@"C:\media\a.mp4", 10_000, 60_000);
				}

				_ = CorruptTableRootPages(dbPath, "MediaFiles", "Bookmarks", "PlaybackPositions");

				using var db = new PlaylistDatabase(dbPath);
				Assert.Empty(await db.GetAllFilesAsync());
				Assert.Equal((0, 0), db.LastRecoveryCountsForTests);
				Assert.Equal(UiStrings.Format("Db_PlaylistQuarantined", "playlist.db"), db.StartupQuarantineNotice);
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\media\new.mp4", Filename = "new.mp4", Directory = @"C:\media", DurationMs = 10_000 }));
				Assert.Single(await db.GetAllFilesAsync());
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Theory]
		[InlineData(100)]
		[InlineData(4095)]
		public async Task StartupCorruption_TruncatedDatabase_RecreatesEmptyDbWithPlainNotice(int truncateBytes)
		{
			var dir = CreateTempDir($"dbrec_trunc_{truncateBytes}");
			try
			{
				var dbPath = Path.Combine(dir, "truncated.db");
				using (var seed = new PlaylistDatabase(dbPath))
				{
					Assert.NotNull(await seed.AddBookmarkAsync(@"C:\media\t.mp4", "Mark", 2_000));
					await seed.SavePlaybackPositionAsync(@"C:\media\t.mp4", 9_000, 60_000);
				}
				CheckpointAndClose(dbPath);

				var raw = File.ReadAllBytes(dbPath);
				Assert.True(raw.Length > truncateBytes);
				File.WriteAllBytes(dbPath, raw.Take(truncateBytes).ToArray());

				using var db = new PlaylistDatabase(dbPath);
				Assert.Equal((0, 0), db.LastRecoveryCountsForTests);
				Assert.Equal(UiStrings.Format("Db_PlaylistQuarantined", "truncated.db"), db.StartupQuarantineNotice);
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\media\after.mp4", Filename = "after.mp4", Directory = @"C:\media", DurationMs = 5_000 }));
				Assert.Single(await db.GetAllFilesAsync());
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task StartupCorruption_MultiPageDatabaseTruncatedMidFile_RecoversOrRecreatesCleanly()
		{
			var dir = CreateTempDir("dbrec_trunc_mid");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using (var seed = new PlaylistDatabase(dbPath))
				{
					var filler = Enumerable.Range(0, 150)
						.Select(i => new VideoFileInfo
						{
							FilePath = $@"C:\media\mid_{i:D4}_{new string('m', 80)}.mp4",
							Filename = $"mid_{i:D4}.mp4",
							Directory = @"C:\media",
							DurationMs = 60_000
						})
						.ToList();
					Assert.Equal((150, 0), await seed.UpsertFilesAsync(filler));
					Assert.NotNull(await seed.AddBookmarkAsync(@"C:\media\keep.mp4", "Mark", 2_000));
				}

				var (pageSize, _, _) = InspectSchemaPages(dbPath);
				var raw = File.ReadAllBytes(dbPath);
				Assert.True(raw.Length >= pageSize * 4);
				File.WriteAllBytes(dbPath, raw.Take(raw.Length - pageSize * 2).ToArray());

				using var db = new PlaylistDatabase(dbPath);
				_ = await db.GetAllFilesAsync();
				Assert.NotNull(db.StartupQuarantineNotice);
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\media\ok.mp4", Filename = "ok.mp4", Directory = @"C:\media", DurationMs = 10_000 }));
				Assert.Contains(await db.GetAllFilesAsync(), f => f.FilePath == @"C:\media\ok.mp4");
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task StartupCorruption_UnreadableGarbageWithInvalidPageSize_RecreatesEmptyDb()
		{
			var dir = CreateTempDir("dbrec_garbage8k");
			try
			{
				var dbPath = Path.Combine(dir, "garbage8k.db");
				var junk = new byte[8192];
				Array.Fill(junk, (byte)0xAB);
				junk[16] = 0x00;
				junk[17] = 0x00; // invalid page size
				File.WriteAllBytes(dbPath, junk);

				using var db = new PlaylistDatabase(dbPath);
				Assert.Equal((0, 0), db.LastRecoveryCountsForTests);
				Assert.Equal(UiStrings.Format("Db_PlaylistQuarantined", "garbage8k.db"), db.StartupQuarantineNotice);
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo { FilePath = @"C:\media\fresh.mp4", Filename = "fresh.mp4", Directory = @"C:\media", DurationMs = 10_000 }));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task RecoverBookmarksAndPositions_GuardClausesAndTempDirCleanup()
		{
			var dir = CreateTempDir("dbrec_guards");
			var beforeDirs = new HashSet<string>(Directory.GetDirectories(Path.GetTempPath(), "mp-dbrec-*"), StringComparer.OrdinalIgnoreCase);
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				var validSrcDb = Path.Combine(dir, "valid_src.db");
				var missingDb = Path.Combine(dir, "does_not_exist.db");
				using (var src = new PlaylistDatabase(validSrcDb))
				{
					Assert.NotNull(await src.AddBookmarkAsync(@"C:\media\cleanup.mp4", "CleanupMark", 3_000));
				}

				var db = new PlaylistDatabase(dbPath);
				Assert.Equal((0, 0), db.RecoverBookmarksAndPositionsFromQuarantinedCopy(null, null));
				Assert.Equal((0, 0), db.RecoverBookmarksAndPositionsFromQuarantinedCopy("", null));
				Assert.Equal((0, 0), db.RecoverBookmarksAndPositionsFromQuarantinedCopy("   ", null));
				Assert.Equal((0, 0), db.RecoverBookmarksAndPositionsFromQuarantinedCopy(missingDb, null));
				Assert.Equal((1, 0), db.RecoverBookmarksAndPositionsFromQuarantinedCopy(validSrcDb, null));

				db.Dispose();
				Assert.Equal((0, 0), db.RecoverBookmarksAndPositionsFromQuarantinedCopy(dbPath, null));

				var afterDirs = Directory.GetDirectories(Path.GetTempPath(), "mp-dbrec-*");
				Assert.DoesNotContain(afterDirs, d => !beforeDirs.Contains(d));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void QuarantineAndCopyDatabaseToTemp_MovesAllSidecarsAndClearsStaleTempSidecars()
		{
			var dir = CreateTempDir("dbrec_sidecars");
			try
			{
				var dbPath = Path.Combine(dir, "sample.db");
				var walPath = dbPath + "-wal";
				var shmPath = dbPath + "-shm";
				var jnlPath = dbPath + "-journal";
				File.WriteAllText(dbPath, "db");
				File.WriteAllText(walPath, "wal-bytes");
				File.WriteAllText(shmPath, "shm");
				File.WriteAllText(jnlPath, "jnl");

				var (qDb, qWal) = PlaylistDatabase.QuarantineCorruptDatabaseFilesCore(dbPath);
				Assert.NotNull(qDb);
				Assert.NotNull(qWal);
				Assert.Contains(".corrupt.", Path.GetFileName(qDb!), StringComparison.Ordinal);
				Assert.Contains("-wal.corrupt.", Path.GetFileName(qWal!), StringComparison.Ordinal);
				Assert.True(File.Exists(qDb));
				Assert.True(File.Exists(qWal));
				Assert.False(File.Exists(dbPath));
				Assert.False(File.Exists(walPath));
				Assert.False(File.Exists(shmPath));
				Assert.False(File.Exists(jnlPath));

				var tempDb = Path.Combine(dir, "temp.db");
				File.WriteAllText(tempDb, "stale-db");
				foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
				{
					File.WriteAllText(tempDb + suffix, "stale");
				}
				PlaylistDatabase.CopyDatabaseToTemp(qDb!, qWal, tempDb, includeWal: false);
				Assert.Equal("db", File.ReadAllText(tempDb));
				Assert.False(File.Exists(tempDb + "-wal"));
				Assert.False(File.Exists(tempDb + "-shm"));
				Assert.False(File.Exists(tempDb + "-journal"));

				PlaylistDatabase.CopyDatabaseToTemp(qDb!, qWal, tempDb, includeWal: true);
				Assert.True(File.Exists(tempDb + "-wal"));
				Assert.Equal("wal-bytes", File.ReadAllText(tempDb + "-wal"));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task RecoverFromQuarantinedCopy_ExercisesWalAttempt1AndHeaderRepairWithWal()
		{
			var dir = CreateTempDir("dbrec_wal_a1_a3");
			try
			{
				var seedPath = Path.Combine(dir, "seed.db");
				var baseDbCopy = Path.Combine(dir, "base.db");
				var walCopy = Path.Combine(dir, "saved_wal.bin");
				var badHdrCopy = Path.Combine(dir, "badhdr.db");
				const string video = @"C:\media\wal_only.mp4";

				using (var seed = new PlaylistDatabase(seedPath))
				{
					Assert.True(await seed.UpsertFileAsync(new VideoFileInfo { FilePath = video, Filename = "wal_only.mp4", Directory = @"C:\media", DurationMs = 90_000 }));
					CheckpointAndClose(seedPath);

					using var readerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={seedPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
					readerConn.Open();
					using var readerTxn = readerConn.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM Bookmarks;", readerConn, readerTxn)) { _ = c.ExecuteScalar(); }

					Assert.NotNull(await seed.AddBookmarkAsync(video, "WAL Only Bm", 7_500));
					await seed.SavePlaybackPositionAsync(video, 14_200, 90_000);

					Assert.True(File.Exists(seedPath + "-wal"));
					File.Copy(seedPath, baseDbCopy, overwrite: true);
					File.Copy(seedPath + "-wal", walCopy, overwrite: true);
				}

				// Sanity check: base DB alone without -wal has 0 bookmarks/positions.
				using (var checkBase = new SqliteConnection($"Data Source={baseDbCopy};Mode=ReadOnly;Pooling=False"))
				{
					checkBase.Open();
					using var c1 = new SqliteCommand("SELECT COUNT(*) FROM Bookmarks;", checkBase);
					Assert.Equal(0L, Convert.ToInt64(c1.ExecuteScalar()));
				}

				// Attempt 1: valid base DB + uncheckpointed -wal.
				using (var target1 = new PlaylistDatabase(Path.Combine(dir, "target1.db")))
				{
					var (bm, pos) = target1.RecoverBookmarksAndPositionsFromQuarantinedCopy(baseDbCopy, walCopy);
					Assert.Equal((1, 1), (bm, pos));
					var bms = await target1.GetBookmarksAsync(video);
					Assert.Single(bms);
					Assert.Equal("WAL Only Bm", bms[0].Name);
					Assert.Equal(7_500L, bms[0].PositionMs);
					Assert.Equal(14_200L, await target1.GetPlaybackPositionAsync(video));
				}

				// Attempt 3 WITH WAL: corrupt 16-byte header magic on baseDbCopy while keeping -wal.
				File.Copy(baseDbCopy, badHdrCopy, overwrite: true);
				CorruptHeaderMagic(badHdrCopy, new byte[16]);

				using (var target3 = new PlaylistDatabase(Path.Combine(dir, "target3.db")))
				{
					var (bm, pos) = target3.RecoverBookmarksAndPositionsFromQuarantinedCopy(badHdrCopy, walCopy);
					Assert.Equal((1, 1), (bm, pos));
					var bms = await target3.GetBookmarksAsync(video);
					Assert.Single(bms);
					Assert.Equal("WAL Only Bm", bms[0].Name);
					Assert.Equal(14_200L, await target3.GetPlaybackPositionAsync(video));
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task RecoverFromQuarantinedCopy_ExercisesWalDropFallback_ForAttempt2AndAttempt3WithoutWal()
		{
			var dir = CreateTempDir("dbrec_wal_fallback");
			try
			{
				var seedPath = Path.Combine(dir, "seed.db");
				var committedDbCopy = Path.Combine(dir, "committed.db");
				var dropWalCopy = Path.Combine(dir, "saved_drop_wal.bin");
				var badHdrCopy = Path.Combine(dir, "badhdr_committed.db");
				const string video = @"C:\media\committed.mp4";

				using (var seed = new PlaylistDatabase(seedPath))
				{
					Assert.NotNull(await seed.AddBookmarkAsync(video, "Committed Bm", 6_000));
					await seed.SavePlaybackPositionAsync(video, 12_000, 90_000);
					CheckpointAndClose(seedPath);

					// Hold a read transaction so the DROP TABLE statements stay ONLY in the -wal file.
					using var readerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={seedPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
					readerConn.Open();
					using var readerTxn = readerConn.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM Bookmarks;", readerConn, readerTxn)) { _ = c.ExecuteScalar(); }

					using var writerConn = new SqliteConnection($"Data Source={seedPath};Pooling=False");
					writerConn.Open();
					using (var dropCmd = new SqliteCommand("DROP TABLE Bookmarks; DROP TABLE PlaybackPositions;", writerConn))
					{
						dropCmd.ExecuteNonQuery();
					}

					Assert.True(File.Exists(seedPath + "-wal"));
					File.Copy(seedPath, committedDbCopy, overwrite: true);
					File.Copy(seedPath + "-wal", dropWalCopy, overwrite: true);
				}

				// Attempt 2: Attempt 1 sees tables dropped via -wal (0 rows), Attempt 2 drops -wal and recovers committed rows.
				using (var target2 = new PlaylistDatabase(Path.Combine(dir, "target2.db")))
				{
					var (bm, pos) = target2.RecoverBookmarksAndPositionsFromQuarantinedCopy(committedDbCopy, dropWalCopy);
					Assert.Equal((1, 1), (bm, pos));
					var bms = await target2.GetBookmarksAsync(video);
					Assert.Single(bms);
					Assert.Equal("Committed Bm", bms[0].Name);
					Assert.Equal(12_000L, await target2.GetPlaybackPositionAsync(video));
				}

				// Attempt 3 WITHOUT WAL fallback: corrupt header magic on committedDbCopy alongside the DROP-table -wal.
				File.Copy(committedDbCopy, badHdrCopy, overwrite: true);
				CorruptHeaderMagic(badHdrCopy, Encoding.ASCII.GetBytes("BROKEN_MAGIC_HDR"));

				using (var target3 = new PlaylistDatabase(Path.Combine(dir, "target3.db")))
				{
					var (bm, pos) = target3.RecoverBookmarksAndPositionsFromQuarantinedCopy(badHdrCopy, dropWalCopy);
					Assert.Equal((1, 1), (bm, pos));
					var bms = await target3.GetBookmarksAsync(video);
					Assert.Single(bms);
					Assert.Equal("Committed Bm", bms[0].Name);
					Assert.Equal(12_000L, await target3.GetPlaybackPositionAsync(video));
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void TryRepairSqliteHeaderMagic_ValidatesLengthMagicAndPageSizeBoundaries()
		{
			var dir = CreateTempDir("dbrec_magic");
			try
			{
				Assert.False(PlaylistDatabase.TryRepairSqliteHeaderMagic(Path.Combine(dir, "missing.db")));

				var shortPath = Path.Combine(dir, "short.db");
				File.WriteAllBytes(shortPath, new byte[4095]);
				Assert.False(PlaylistDatabase.TryRepairSqliteHeaderMagic(shortPath));

				// Valid magic must not be reported as repaired.
				var validPath = Path.Combine(dir, "valid.db");
				var validBuf = new byte[4096];
				Array.Copy(SqliteMagicBytes, validBuf, 16);
				validBuf[16] = 0x10;
				validBuf[17] = 0x00; // 4096
				File.WriteAllBytes(validPath, validBuf);
				Assert.False(PlaylistDatabase.TryRepairSqliteHeaderMagic(validPath));

				// Valid page sizes: 1, 512, 4096, 32768 (including differing only on byte 15).
				foreach (int pageSize in new[] { 1, 512, 4096, 32768 })
				{
					foreach (int badByteIdx in new[] { 0, 15 })
					{
						var p = Path.Combine(dir, $"ok_{pageSize}_{badByteIdx}.db");
						var buf = new byte[4096];
						Array.Copy(SqliteMagicBytes, buf, 16);
						buf[badByteIdx] ^= 0x55;
						buf[16] = (byte)(pageSize >> 8);
						buf[17] = (byte)(pageSize & 0xFF);
						File.WriteAllBytes(p, buf);

						Assert.True(PlaylistDatabase.TryRepairSqliteHeaderMagic(p), $"Expected repair true for pageSize={pageSize}, badByteIdx={badByteIdx}");
						var after = File.ReadAllBytes(p);
						Assert.Equal(SqliteMagicBytes, after.Take(16).ToArray());
					}
				}

				// Invalid page sizes: 0, 256, 513, 4097, 65535.
				foreach (int badPageSize in new[] { 0, 256, 513, 4097, 65535 })
				{
					var p = Path.Combine(dir, $"bad_{badPageSize}.db");
					var buf = new byte[4096];
					buf[0] = (byte)'X';
					buf[16] = (byte)(badPageSize >> 8);
					buf[17] = (byte)(badPageSize & 0xFF);
					File.WriteAllBytes(p, buf);

					Assert.False(PlaylistDatabase.TryRepairSqliteHeaderMagic(p), $"Expected repair false for pageSize={badPageSize}");
					Assert.Equal((byte)'X', File.ReadAllBytes(p)[0]);
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Theory]
		[InlineData("AudioTrackIndex INTEGER, SubtitleTrackName TEXT", "1, 'French'", null, 1, "French")]
		[InlineData("AudioTrackId INTEGER", "2", 2, null, "")]
		public async Task TrackPreferences_WithoutSomeOfTheirColumns_AreRecovered(string columns, string values, int? audioId, int? audioIndex, string subtitle)
		{
			var dir = CreateTempDir("dbrec_tracks");
			try
			{
				const string video = @"C:\m\ok.mp4";
				var damaged = Path.Combine(dir, "damaged.db");
				using (var conn = new SqliteConnection($"Data Source={damaged};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand($"CREATE TABLE MediaTrackPreferences (FilePath TEXT, {columns}); INSERT INTO MediaTrackPreferences VALUES ('{video}', {values});", conn);
					cmd.ExecuteNonQuery();
				}

				using var target = new PlaylistDatabase(Path.Combine(dir, "recovered.db"));
				Assert.Equal((0, 0, 1, 0), target.RecoverAllFromQuarantinedCopy(damaged, null));
				var found = await target.GetTrackPreferenceAsync(video);
				Assert.Equal(new MediaTrackPreference(video, audioId, audioIndex, string.Empty, null, null, subtitle, string.Empty, 0, 0, found!.UpdatedUtc), found);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task RecoverFromQuarantinedCopy_LegacyMinimalSchemaAndMissingColumnsAndRowEdgeCases()
		{
			var dir = CreateTempDir("dbrec_legacy_rows");
			try
			{
				// 1. Minimal legacy schema (no Id, CreatedUtc, DurationMs, UpdatedUtc, ContentFingerprint).
				var legacyPath = Path.Combine(dir, "legacy.db");
				using (var conn = new SqliteConnection($"Data Source={legacyPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE Bookmarks (FilePath TEXT, Name TEXT, PositionMs INTEGER);
						INSERT INTO Bookmarks VALUES ('C:\m\ok.mp4', 'NegPos', -500);
						INSERT INTO Bookmarks VALUES ('   ', 'BlankPath', 100);
						INSERT INTO Bookmarks VALUES ('C:\m\ok.mp4', '   ', 200);
						CREATE TABLE PlaybackPositions (FilePath TEXT, PositionMs INTEGER);
						INSERT INTO PlaybackPositions VALUES ('C:\m\ok.mp4', -999);
						INSERT INTO PlaybackPositions VALUES ('   ', 5000);", conn);
					cmd.ExecuteNonQuery();
				}

				using (var target = new PlaylistDatabase(Path.Combine(dir, "t_legacy.db")))
				{
					var (bm, pos) = target.RecoverBookmarksAndPositionsFromQuarantinedCopy(legacyPath, null);
					Assert.Equal((1, 1), (bm, pos));
					var bms = await target.GetBookmarksAsync(@"C:\m\ok.mp4");
					Assert.Single(bms);
					Assert.True(bms[0].Id > 0);
					Assert.Equal("NegPos", bms[0].Name);
					Assert.Equal(0L, bms[0].PositionMs);
					using var verify = new SqliteConnection($"Data Source={Path.Combine(dir, "t_legacy.db")};Pooling=False");
					verify.Open();
					using var pCmd = new SqliteCommand("SELECT PositionMs, DurationMs FROM PlaybackPositions WHERE FilePath = 'C:\\m\\ok.mp4';", verify);
					using var r = pCmd.ExecuteReader();
					Assert.True(r.Read());
					Assert.Equal(0L, r.GetInt64(0));
					Assert.Equal(0L, r.GetInt64(1));
				}

				// 2. Missing required columns (Bookmarks missing Name, PlaybackPositions missing PositionMs).
				var missingColsPath = Path.Combine(dir, "missing_cols.db");
				using (var conn = new SqliteConnection($"Data Source={missingColsPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE Bookmarks (FilePath TEXT, PositionMs INTEGER);
						INSERT INTO Bookmarks VALUES ('C:\m\x.mp4', 1000);
						CREATE TABLE PlaybackPositions (FilePath TEXT);
						INSERT INTO PlaybackPositions VALUES ('C:\m\x.mp4');", conn);
					cmd.ExecuteNonQuery();
				}

				using (var target = new PlaylistDatabase(Path.Combine(dir, "t_missing.db")))
				{
					Assert.Equal((0, 0), target.RecoverBookmarksAndPositionsFromQuarantinedCopy(missingColsPath, null));
				}

				// 3. Full schema: Id=0 (insBmAuto), duplicate Id=77 (not counted), new Id=78 (counted), DurationMs=-50 clamped to 0.
				var edgePath = Path.Combine(dir, "edge.db");
				using (var conn = new SqliteConnection($"Data Source={edgePath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE Bookmarks (Id INTEGER, FilePath TEXT, Name TEXT, PositionMs INTEGER, CreatedUtc TEXT, ContentFingerprint TEXT);
						INSERT INTO Bookmarks VALUES (0, 'C:\m\e.mp4', 'AutoId', 1000, '2026-01-01T00:00:00Z', 'v2:a');
						INSERT INTO Bookmarks VALUES (77, 'C:\m\e.mp4', 'DupId', 2000, '2026-01-01T00:00:00Z', 'v2:b');
						INSERT INTO Bookmarks VALUES (100, 'C:\m\e.mp4', 'NewId', 3000, '2026-01-01T00:00:00Z', 'v2:c');
						CREATE TABLE PlaybackPositions (FilePath TEXT PRIMARY KEY, PositionMs INTEGER, DurationMs INTEGER, UpdatedUtc TEXT, ContentFingerprint TEXT);
						INSERT INTO PlaybackPositions VALUES ('C:\m\e.mp4', 5000, -50, '2026-01-01T00:00:00Z', 'v2:p');", conn);
					cmd.ExecuteNonQuery();
				}

				var tEdgePath = Path.Combine(dir, "t_edge.db");
				using (var target = new PlaylistDatabase(tEdgePath))
				{
					// Pre-seed bookmark Id=77 so INSERT OR IGNORE skips it.
					using (var seed77 = new SqliteConnection($"Data Source={tEdgePath};Pooling=False"))
					{
						seed77.Open();
						using var cmd77 = new SqliteCommand("INSERT INTO Bookmarks (Id, FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (77, 'C:\\m\\existing.mp4', 'Existing', 500, '2026-01-01T00:00:00Z', '');", seed77);
						cmd77.ExecuteNonQuery();
					}

					var (bm, pos) = target.RecoverBookmarksAndPositionsFromQuarantinedCopy(edgePath, null);
					Assert.Equal((2, 1), (bm, pos));

					using var verify = new SqliteConnection($"Data Source={tEdgePath};Pooling=False");
					verify.Open();
					using (var c = new SqliteCommand("SELECT Id, Name FROM Bookmarks WHERE FilePath = 'C:\\m\\e.mp4' ORDER BY Id ASC;", verify))
					using (var r = c.ExecuteReader())
					{
						Assert.True(r.Read());
						Assert.True(r.GetInt64(0) > 0);
						Assert.Equal("AutoId", r.GetString(1));
						Assert.True(r.Read());
						Assert.Equal(100L, r.GetInt64(0));
						Assert.Equal("NewId", r.GetString(1));
						Assert.False(r.Read());
					}
					using (var p = new SqliteCommand("SELECT PositionMs, DurationMs FROM PlaybackPositions WHERE FilePath = 'C:\\m\\e.mp4';", verify))
					using (var r = p.ExecuteReader())
					{
						Assert.True(r.Read());
						Assert.Equal(5_000L, r.GetInt64(0));
						Assert.Equal(0L, r.GetInt64(1));
					}
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task StartupCorruption_HeaderMagicDamaged_RecoversBookmarksAndResumePositions_WithoutModifyingQuarantinedCopy()
		{
			var dir = CreateTempDir("dbrec_hdr");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string videoA = @"C:\media\alpha.mp4";
				const string videoB = @"C:\media\beta.mp4";
				using (var seed = new PlaylistDatabase(dbPath))
				{
					Assert.NotNull(await seed.AddBookmarkAsync(videoA, "Only Mark", 5_500));
					await seed.SavePlaybackPositionAsync(videoA, 11_000, 90_000);
					await seed.SavePlaybackPositionAsync(videoB, 22_000, 120_000);
				}

				CheckpointAndClose(dbPath);
				CorruptHeaderMagic(dbPath, Encoding.ASCII.GetBytes("CORRUPTED_HEADER"));
				var originalCorruptBytes = File.ReadAllBytes(dbPath);

				using var db = new PlaylistDatabase(dbPath);
				Assert.Equal((1, 2), db.LastRecoveryCountsForTests);
				Assert.NotNull(db.StartupQuarantineNotice);
				Assert.Contains("playlist.db", db.StartupQuarantineNotice!, StringComparison.Ordinal);
				Assert.Contains("1 bookmark", db.StartupQuarantineNotice!, StringComparison.Ordinal);
				Assert.Contains("2 resume positions", db.StartupQuarantineNotice!, StringComparison.Ordinal);

				var bookmarks = await db.GetBookmarksAsync(videoA);
				Assert.Single(bookmarks);
				Assert.Equal("Only Mark", bookmarks[0].Name);
				Assert.Equal(5_500L, bookmarks[0].PositionMs);
				Assert.Equal(11_000L, await db.GetPlaybackPositionAsync(videoA));
				Assert.Equal(22_000L, await db.GetPlaybackPositionAsync(videoB));

				var quarantinedFiles = Directory.GetFiles(dir, "playlist.db.corrupt.*");
				Assert.Single(quarantinedFiles);
				Assert.Equal(originalCorruptBytes, File.ReadAllBytes(quarantinedFiles[0]));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task StartupCorruption_UnrecoverableGarbage_RecreatesEmptyDb_WithPlainNotice()
		{
			var dir = CreateTempDir("dbrec_garbage");
			try
			{
				var dbPath = Path.Combine(dir, "garbage.db");
				File.WriteAllText(dbPath, "not a sqlite database");

				using var db = new PlaylistDatabase(dbPath);
				Assert.Equal((0, 0), db.LastRecoveryCountsForTests);
				Assert.Equal(UiStrings.Format("Db_PlaylistQuarantined", "garbage.db"), db.StartupQuarantineNotice);
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = @"C:\media\fresh.mp4",
					Filename = "fresh.mp4",
					Directory = @"C:\media",
					DurationMs = 10_000
				}));
				Assert.Single(await db.GetAllFilesAsync());
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PlaylistDatabase_MalformedMetadata_Rollback_DisposeIdempotency_AndCheckpointAttempts()
		{
			var dir = CreateTempDir("dbrec_misc");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				var db = new PlaylistDatabase(dbPath);

				// Malformed JSON metadata in MediaFiles returns empty dictionary without throwing.
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(
						"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, Metadata, InPlaylist) VALUES ('C:\\m\\badjson.mp4', 'badjson.mp4', 'C:\\m', 1000, '{not-json', 1);",
						conn);
					cmd.ExecuteNonQuery();
				}
				var loaded = await db.GetFileAsync(@"C:\m\badjson.mp4");
				Assert.NotNull(loaded);
				Assert.Empty(loaded!.Metadata);

				// UpsertFileAsync returns false when FilePath is null (throws inside loop, rolls back).
				var nullInfo = new VideoFileInfo { FilePath = null!, Filename = "bad.mp4", Directory = @"C:\m", DurationMs = 100 };
				Assert.False(await db.UpsertFileAsync(nullInfo));

				// CheckpointWalTruncateOrThrow with maxAttempts=1 throws when a reader holds a WAL transaction.
				CheckpointAndClose(dbPath);
				using (var reader = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
				{
					reader.Open();
					using var txn = reader.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM MediaFiles;", reader, txn)) { _ = c.ExecuteScalar(); }

					using (var writer = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
					{
						writer.Open();
						using var ins = new SqliteCommand("INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES ('C:\\m\\busy.mp4', 'busy.mp4', 'C:\\m', 1000, 1);", writer);
						ins.ExecuteNonQuery();
						Assert.Throws<IOException>(() => PlaylistDatabase.CheckpointWalTruncateOrThrow(writer, maxAttempts: 1));
					}
				}

				// Dispose twice is idempotent and GetSchemaVersion returns 0 after dispose.
				db.Dispose();
				Assert.Equal(0, db.GetSchemaVersion());
				db.Dispose();
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task Quarantine_RecoveryRetainsOriginalBookmarkIds()
		{
			var dir = CreateTempDir("dbrec_ids");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string targetVideo = @"C:\media\id_clip.mp4";
				long id2;
				long id3;
				using (var seed = new PlaylistDatabase(dbPath))
				{
					var b1 = await seed.AddBookmarkAsync(targetVideo, "First", 1_000);
					var b2 = await seed.AddBookmarkAsync(targetVideo, "Second", 2_000);
					var b3 = await seed.AddBookmarkAsync(targetVideo, "Third", 3_000);
					Assert.NotNull(b1);
					Assert.NotNull(b2);
					Assert.NotNull(b3);
					id2 = b2!.Id;
					id3 = b3!.Id;
					Assert.True(await seed.DeleteBookmarkAsync(b1!.Id));
				}

				CheckpointAndClose(dbPath);
				CorruptHeaderMagic(dbPath, Encoding.ASCII.GetBytes("CORRUPTED_HEADER"));

				using var recoveredDb = new PlaylistDatabase(dbPath);
				Assert.Equal((2, 0), recoveredDb.LastRecoveryCountsForTests);
				var recovered = await recoveredDb.GetBookmarksAsync(targetVideo);
				Assert.Equal(new[] { id2, id3 }, recovered.Select(b => b.Id).OrderBy(x => x).ToArray());
				Assert.Equal(new[] { "Second", "Third" }, recovered.OrderBy(b => b.Id).Select(b => b.Name).ToArray());
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task RecoverBookmarksAndPositions_PartialTableHitInWal_DoesNotRunFallbackWithoutWal()
		{
			var dir = CreateTempDir("dbrec_wal_partial");
			try
			{
				// Case A: base has position only; WAL deletes position and adds bookmark -> expect (1, 0) for both Attempt 1 and Attempt 3-with-WAL.
				var seedBmPath = Path.Combine(dir, "seed_bm.db");
				var baseBmCopy = Path.Combine(dir, "base_bm_only.db");
				var walBmCopy = Path.Combine(dir, "wal_bm_only.bin");
				var badHdrBmCopy = Path.Combine(dir, "badhdr_bm_only.db");
				const string baseDeletedVid = @"C:\media\base_deleted.mkv";
				const string walBmVid = @"C:\media\wal_only_bm.mkv";

				using (var seed = new PlaylistDatabase(seedBmPath))
				{
					await seed.SavePlaybackPositionAsync(baseDeletedVid, 50_000, 120_000);
					CheckpointAndClose(seedBmPath);

					using var readerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={seedBmPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
					readerConn.Open();
					using var readerTxn = readerConn.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM PlaybackPositions;", readerConn, readerTxn)) { _ = c.ExecuteScalar(); }

					using (var writerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={seedBmPath}") { Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ConnectionString))
					{
						writerConn.Open();
						using var delCmd = new SqliteCommand("DELETE FROM PlaybackPositions;", writerConn);
						delCmd.ExecuteNonQuery();
						using var insCmd = new SqliteCommand("INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc, ContentFingerprint) VALUES (@p, 'wal_only_bm', 12000, '', '');", writerConn);
						insCmd.Parameters.AddWithValue("@p", walBmVid);
						insCmd.ExecuteNonQuery();
					}

					Assert.True(File.Exists(seedBmPath + "-wal"));
					File.Copy(seedBmPath, baseBmCopy, overwrite: true);
					File.Copy(seedBmPath + "-wal", walBmCopy, overwrite: true);
				}

				using (var targetA1 = new PlaylistDatabase(Path.Combine(dir, "target_a1.db")))
				{
					var (bm, pos) = targetA1.RecoverBookmarksAndPositionsFromQuarantinedCopy(baseBmCopy, walBmCopy);
					Assert.Equal((1, 0), (bm, pos));
					Assert.Equal(0L, await targetA1.GetPlaybackPositionAsync(baseDeletedVid));
				}

				File.Copy(baseBmCopy, badHdrBmCopy, overwrite: true);
				CorruptHeaderMagic(badHdrBmCopy, new byte[16]);
				using (var targetA3 = new PlaylistDatabase(Path.Combine(dir, "target_a3.db")))
				{
					var (bm, pos) = targetA3.RecoverBookmarksAndPositionsFromQuarantinedCopy(badHdrBmCopy, walBmCopy);
					Assert.Equal((1, 0), (bm, pos));
					Assert.Equal(0L, await targetA3.GetPlaybackPositionAsync(baseDeletedVid));
				}

				// Case B: base has bookmark only; WAL deletes bookmark and adds position -> expect (0, 1) for both Attempt 1 and Attempt 3-with-WAL.
				var seedPosPath = Path.Combine(dir, "seed_pos.db");
				var basePosCopy = Path.Combine(dir, "base_pos_only.db");
				var walPosCopy = Path.Combine(dir, "wal_pos_only.bin");
				var badHdrPosCopy = Path.Combine(dir, "badhdr_pos_only.db");
				const string baseDeletedBmVid = @"C:\media\base_deleted_bm.mkv";
				const string walPosVid = @"C:\media\wal_only_pos.mkv";

				using (var seed = new PlaylistDatabase(seedPosPath))
				{
					Assert.NotNull(await seed.AddBookmarkAsync(baseDeletedBmVid, "base_deleted_bm", 10_000));
					CheckpointAndClose(seedPosPath);

					using var readerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={seedPosPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
					readerConn.Open();
					using var readerTxn = readerConn.BeginTransaction();
					using (var c = new SqliteCommand("SELECT COUNT(*) FROM Bookmarks;", readerConn, readerTxn)) { _ = c.ExecuteScalar(); }

					using (var writerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={seedPosPath}") { Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ConnectionString))
					{
						writerConn.Open();
						using var delCmd = new SqliteCommand("DELETE FROM Bookmarks;", writerConn);
						delCmd.ExecuteNonQuery();
						using var insCmd = new SqliteCommand("INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES (@p, 30000, 90000, '', '');", writerConn);
						insCmd.Parameters.AddWithValue("@p", walPosVid);
						insCmd.ExecuteNonQuery();
					}

					Assert.True(File.Exists(seedPosPath + "-wal"));
					File.Copy(seedPosPath, basePosCopy, overwrite: true);
					File.Copy(seedPosPath + "-wal", walPosCopy, overwrite: true);
				}

				using (var targetB1 = new PlaylistDatabase(Path.Combine(dir, "target_b1.db")))
				{
					var (bm, pos) = targetB1.RecoverBookmarksAndPositionsFromQuarantinedCopy(basePosCopy, walPosCopy);
					Assert.Equal((0, 1), (bm, pos));
					Assert.Empty(await targetB1.GetBookmarksAsync(baseDeletedBmVid));
					Assert.Equal(30_000L, await targetB1.GetPlaybackPositionAsync(walPosVid));
				}

				File.Copy(basePosCopy, badHdrPosCopy, overwrite: true);
				CorruptHeaderMagic(badHdrPosCopy, new byte[16]);
				using (var targetB3 = new PlaylistDatabase(Path.Combine(dir, "target_b3.db")))
				{
					var (bm, pos) = targetB3.RecoverBookmarksAndPositionsFromQuarantinedCopy(badHdrPosCopy, walPosCopy);
					Assert.Equal((0, 1), (bm, pos));
					Assert.Empty(await targetB3.GetBookmarksAsync(baseDeletedBmVid));
					Assert.Equal(30_000L, await targetB3.GetPlaybackPositionAsync(walPosVid));
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void RecoverBookmarksAndPositions_LockedSourceFile_CatchesIoExceptionAndReturnsZero()
		{
			var dir = CreateTempDir("dbrec_locked");
			try
			{
				var srcDb = Path.Combine(dir, "locked.db");
				using (var seed = new PlaylistDatabase(srcDb))
				{
					seed.Dispose();
				}

				using var target = new PlaylistDatabase(Path.Combine(dir, "target.db"));
				using var exclusiveLock = new FileStream(srcDb, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
				Assert.Equal((0, 0), target.RecoverBookmarksAndPositionsFromQuarantinedCopy(srcDb, null));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void RecoverBookmarksAndPositions_ReadOnlySourceFile_CatchesSqliteExceptionAndReturnsZero()
		{
			var dir = CreateTempDir("dbrec_readonly");
			var roDb = Path.Combine(dir, "readonly.db");
			var beforeDirs = Directory.GetDirectories(Path.GetTempPath(), "mp-dbrec-*")
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
			try
			{
				using (var seed = new PlaylistDatabase(roDb))
				{
					seed.Dispose();
				}
				CheckpointAndClose(roDb);
				File.SetAttributes(roDb, FileAttributes.ReadOnly);

				using var target = new PlaylistDatabase(Path.Combine(dir, "target.db"));
				Assert.Equal((0, 0), target.RecoverBookmarksAndPositionsFromQuarantinedCopy(roDb, null));
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				if (File.Exists(roDb))
				{
					try { File.SetAttributes(roDb, FileAttributes.Normal); } catch { }
				}
				foreach (var d in Directory.GetDirectories(Path.GetTempPath(), "mp-dbrec-*"))
				{
					if (beforeDirs.Contains(d)) continue;
					try
					{
						foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
						{
							try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
						}
						Directory.Delete(d, recursive: true);
					}
					catch { }
				}
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task CheckpointWalTruncateOrThrow_UncheckpointedWal_BusyRetry_AndTimeoutRestore()
		{
			var dir = CreateTempDir("dbrec_ckpt");
			try
			{
				var dbPath = Path.Combine(dir, "wal_ckpt.db");
				var csb = new SqliteConnectionStringBuilder($"Data Source={dbPath}") { Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ConnectionString;
				using var conn = new SqliteConnection(csb);
				conn.Open();
				using (var jm = new SqliteCommand("PRAGMA journal_mode = WAL;", conn)) { jm.ExecuteNonQuery(); }
				using (var bt = new SqliteCommand("PRAGMA busy_timeout = 1500;", conn)) { bt.ExecuteNonQuery(); }
				using (var ct = new SqliteCommand("CREATE TABLE T (x INT);", conn)) { ct.ExecuteNonQuery(); }

				// Restores custom busy_timeout.
				PlaylistDatabase.CheckpointWalTruncateOrThrow(conn, maxAttempts: 2);
				using (var readBt = new SqliteCommand("PRAGMA busy_timeout;", conn))
				{
					Assert.Equal(1500L, Convert.ToInt64(readBt.ExecuteScalar()));
				}

				// Uncheckpointed WAL frames (busy=0, log>0, checkpointed==log) succeed and truncate WAL to 0 bytes.
				using (var readerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={dbPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString))
				{
					readerConn.Open();
					using var rTxn = readerConn.BeginTransaction();
					using (var sel = new SqliteCommand("SELECT COUNT(*) FROM T;", readerConn, rTxn)) { _ = sel.ExecuteScalar(); }
					using (var ins = new SqliteCommand("INSERT INTO T VALUES (1);", conn)) { ins.ExecuteNonQuery(); }
				}
				Assert.True(new FileInfo(dbPath + "-wal").Length > 0);
				PlaylistDatabase.CheckpointWalTruncateOrThrow(conn, maxAttempts: 2);
				Assert.True(!File.Exists(dbPath + "-wal") || new FileInfo(dbPath + "-wal").Length == 0);

				// Brief reader lock forces busy retry + Thread.Sleep(40) then succeeds.
				using (var rReady = new ManualResetEventSlim(false))
				{
					var releaseTask = Task.Run(async () =>
					{
						using var readerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={dbPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
						readerConn.Open();
						using var rTxn = readerConn.BeginTransaction();
						using (var sel = new SqliteCommand("SELECT COUNT(*) FROM T;", readerConn, rTxn)) { _ = sel.ExecuteScalar(); }
						rReady.Set();
						await Task.Delay(180).ConfigureAwait(false);
					});
					rReady.Wait();
					using (var ins = new SqliteCommand("INSERT INTO T VALUES (2);", conn)) { ins.ExecuteNonQuery(); }
					PlaylistDatabase.CheckpointWalTruncateOrThrow(conn, maxAttempts: 6);
					await releaseTask;
				}

				// Continuous reader lock exhausts retries and throws IOException.
				using (var readerConn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={dbPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString))
				{
					readerConn.Open();
					using var rTxn = readerConn.BeginTransaction();
					using (var sel = new SqliteCommand("SELECT COUNT(*) FROM T;", readerConn, rTxn)) { _ = sel.ExecuteScalar(); }
					using (var ins = new SqliteCommand("INSERT INTO T VALUES (3);", conn)) { ins.ExecuteNonQuery(); }

					var sw = System.Diagnostics.Stopwatch.StartNew();
					Assert.Throws<IOException>(() => PlaylistDatabase.CheckpointWalTruncateOrThrow(conn, maxAttempts: 2));
					sw.Stop();
					// With the short 150ms internal busy_timeout, 2 attempts complete in ~340ms (vs ~3040ms if left at 1500ms).
					Assert.True(sw.ElapsedMilliseconds < 1200, $"Expected fast busy_timeout retry exhaustion (< 1200ms), got {sw.ElapsedMilliseconds}ms.");
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void PlaylistDatabase_ReaderAndDisposeHelpers_HandleNullOutOfRangeAndExceptions()
		{
			using var conn = new SqliteConnection("Data Source=:memory:");
			conn.Open();
			using var cmd = new SqliteCommand("SELECT NULL, 42, 3.5;", conn);
			using var reader = cmd.ExecuteReader();
			Assert.True(reader.Read());
			Assert.Equal(0, PlaylistDatabase.ReadInt32OrZero(reader, 0));
			Assert.Equal(42, PlaylistDatabase.ReadInt32OrZero(reader, 1));
			Assert.Equal(0, PlaylistDatabase.ReadInt32OrZero(reader, 3));
			Assert.Equal(0f, PlaylistDatabase.ReadFloatOrZero(reader, 0));
			Assert.Equal(3.5f, PlaylistDatabase.ReadFloatOrZero(reader, 2));

			var ex = Record.Exception(() => PlaylistDatabase.SafeDisposeStep(() => throw new InvalidOperationException("expected")));
			Assert.Null(ex);
		}

		[Fact]
		public async Task ImportBookmarks_ExistingV2Fingerprint_IsNotOverwrittenByDuplicateImport()
		{
			var dir = CreateTempDir("dbrec_imp_v2");
			try
			{
				var clipPath = Path.Combine(dir, "clip.mkv");
				var bytes = new byte[4096];
				for (int i = 0; i < bytes.Length; i++) bytes[i] = unchecked((byte)((i * 37) + 1));
				File.WriteAllBytes(clipPath, bytes);
				var (localCurrent, _) = ContentFingerprintHelper.ComputeFingerprintsForFile(clipPath);
				Assert.NotNull(localCurrent);
				Assert.StartsWith("v2:", localCurrent, StringComparison.Ordinal);

				var dbPath = Path.Combine(dir, "playlist.db");
				using var db = new PlaylistDatabase(dbPath);
				var added = await db.AddBookmarkAsync(clipPath, "Scene A", 12_000, localCurrent);
				Assert.NotNull(added);

				// Set a distinct v2 fingerprint directly so any unintended backfill overwrite is detectable.
				const string existingFp = "v2:custom-existing";
				using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={dbPath}") { Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ConnectionString))
				{
					conn.Open();
					using var upd = new SqliteCommand("UPDATE Bookmarks SET ContentFingerprint = @Fp WHERE Id = @Id;", conn);
					upd.Parameters.AddWithValue("@Fp", existingFp);
					upd.Parameters.AddWithValue("@Id", added!.Id);
					Assert.Equal(1, upd.ExecuteNonQuery());
				}

				var imported = await db.ImportBookmarksAsync(new[]
				{
					new PlaylistDatabase.BookmarkImportItem(
						clipPath,
						localCurrent,
						new[] { new PlaylistBookmarkEntry { Name = "Scene A", PositionMs = 12_000, CreatedUtc = DateTime.UtcNow.ToString("O") } })
				});
				Assert.Equal(0, imported);

				using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={dbPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString))
				{
					conn.Open();
					using var cmd = new SqliteCommand("SELECT ContentFingerprint FROM Bookmarks WHERE Id = @Id;", conn);
					cmd.Parameters.AddWithValue("@Id", added!.Id);
					Assert.Equal(existingFp, Convert.ToString(cmd.ExecuteScalar()));
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void QuarantineCorruptDatabaseFilesCore_OverwritesExistingCorruptDestination()
		{
			var dir = CreateTempDir("dbrec_overwrite");
			try
			{
				var dbPath = Path.Combine(dir, "overwrite.db");
				File.WriteAllText(dbPath, "NEW");
				var now = DateTime.UtcNow;
				for (int offset = -1; offset <= 3; offset++)
				{
					File.WriteAllText($"{dbPath}.corrupt.{now.AddSeconds(offset):yyyyMMddHHmmss}", "OLD");
				}

				var (qDb, _) = PlaylistDatabase.QuarantineCorruptDatabaseFilesCore(dbPath);
				Assert.NotNull(qDb);
				Assert.Equal("NEW", File.ReadAllText(qDb!));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void QuarantineCorruptDatabaseFilesCore_DeletesCandidateWhenMoveFails()
		{
			var dir = CreateTempDir("dbrec_movefail");
			try
			{
				var dbPath = Path.Combine(dir, "movefail.db");
				File.WriteAllText(dbPath, "CORRUPT");
				var now = DateTime.UtcNow;
				for (int offset = -1; offset <= 3; offset++)
				{
					Directory.CreateDirectory($"{dbPath}.corrupt.{now.AddSeconds(offset):yyyyMMddHHmmss}");
				}

				var (qDb, _) = PlaylistDatabase.QuarantineCorruptDatabaseFilesCore(dbPath);
				Assert.Null(qDb);
				Assert.False(File.Exists(dbPath));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		private static string ReadLogShared(string logPath)
		{
			using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var reader = new StreamReader(fs, Encoding.UTF8);
			return reader.ReadToEnd();
		}

		[Fact]
		public async Task RecoverBookmarksAndPositions_LogsSuccessAndSkipMessages()
		{
			var dir = CreateTempDir("dbrec_logs");
			var logPath = Path.Combine(dir, "recovery.log");
			try
			{
				var srcDb = Path.Combine(dir, "src.db");
				var lockedDb = Path.Combine(dir, "locked.db");
				const string video = @"C:\media\logged_clip.mp4";
				using (var seed = new PlaylistDatabase(srcDb))
				{
					Assert.NotNull(await seed.AddBookmarkAsync(video, "LogMark", 4_000));
					await seed.SavePlaybackPositionAsync(video, 9_500, 60_000);
				}
				File.Copy(srcDb, lockedDb, overwrite: true);

				Logger.Initialize(logPath);
				try
				{
					using var target = new PlaylistDatabase(Path.Combine(dir, "target.db"));
					Assert.Equal((1, 1), target.RecoverBookmarksAndPositionsFromQuarantinedCopy(srcDb, null));

					using (var lockStream = new FileStream(lockedDb, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
					{
						Assert.Equal((0, 0), target.RecoverBookmarksAndPositionsFromQuarantinedCopy(lockedDb, null));
					}

					var logText = ReadLogShared(logPath);
					Assert.Contains("Recovered 1 bookmark(s) and 1 resume position(s) from quarantined database copy", logText, StringComparison.Ordinal);
					Assert.Contains("Bookmark and resume position recovery skipped:", logText, StringComparison.Ordinal);
				}
				finally
				{
					Logger.Shutdown();
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PostOpenCorruption_InMediaFiles_DuringUpsertFilesAsync_QuarantinesRebuildsAndRetriesInsert()
		{
			var dir = CreateTempDir("dbrec_upsert_retry");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using (var seed = new PlaylistDatabase(dbPath))
				{
					var filler = Enumerable.Range(0, 120)
						.Select(i => new VideoFileInfo
						{
							FilePath = $@"C:\media\seed_{i:D4}.mp4",
							Filename = $"seed_{i:D4}.mp4",
							Directory = @"C:\media",
							DurationMs = 60_000 + i
						})
						.ToList();
					Assert.Equal((120, 0), await seed.UpsertFilesAsync(filler));
				}

				_ = CorruptTableRootPages(dbPath, "MediaFiles");

				var events = new List<string>();
				using var db = new PlaylistDatabase(dbPath);
				db.DatabaseQuarantined += msg => events.Add(msg);

				var newEntry = new VideoFileInfo
				{
					FilePath = @"C:\media\retried.mp4",
					Filename = "retried.mp4",
					Directory = @"C:\media",
					DurationMs = 30_000
				};
				var result = await db.UpsertFilesAsync(new[] { newEntry });
				Assert.Equal((1, 0), result);
				Assert.Single(events);

				var all = await db.GetAllFilesAsync();
				Assert.Equal(121, all.Count);
				Assert.Equal(
					Enumerable.Range(0, 120).Select(i => $@"C:\media\seed_{i:D4}.mp4").ToList(),
					all.Take(120).Select(f => f.FilePath).ToList());
				Assert.Equal(@"C:\media\retried.mp4", all[120].FilePath);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void Dispose_IsIdempotentWithoutLoggingErrors_AndSafeDisposeStepLogsException()
		{
			var dir = CreateTempDir("dbrec_dispose_log");
			var logPath1 = Path.Combine(dir, "step.log");
			var logPath2 = Path.Combine(dir, "dispose2.log");
			try
			{
				Logger.Initialize(logPath1);
				try
				{
					var ex = Record.Exception(() => PlaylistDatabase.SafeDisposeStep(() => throw new InvalidOperationException("dispose_step_probe_913")));
					Assert.Null(ex);
					var logText1 = ReadLogShared(logPath1);
					Assert.Contains("Database dispose step failed:", logText1, StringComparison.Ordinal);
					Assert.Contains("dispose_step_probe_913", logText1, StringComparison.Ordinal);
				}
				finally
				{
					Logger.Shutdown();
				}

				var db = new PlaylistDatabase(Path.Combine(dir, "db.db"));
				db.Dispose();

				Logger.Initialize(logPath2);
				try
				{
					db.Dispose();
					var logText2 = File.Exists(logPath2) ? ReadLogShared(logPath2) : string.Empty;
					Assert.DoesNotContain("Database dispose step failed:", logText2, StringComparison.Ordinal);
				}
				finally
				{
					Logger.Shutdown();
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task ImportBookmarks_MissingFileWithEmptyExportedFp_StoresEmptyFingerprint()
		{
			var dir = CreateTempDir("dbrec_imp_emptyfp");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string missingPath = @"C:\nonexistent_dir_113\missing_fp_test.mp4";
				using var db = new PlaylistDatabase(dbPath);
				var imported = await db.ImportBookmarksAsync(new[]
				{
					new PlaylistDatabase.BookmarkImportItem(
						missingPath,
						string.Empty,
						new[] { new PlaylistBookmarkEntry { Name = "NoFpMark", PositionMs = 5_000, CreatedUtc = DateTime.UtcNow.ToString("O") } })
				});
				Assert.Equal(1, imported);

				using var conn = new SqliteConnection(new SqliteConnectionStringBuilder($"Data Source={dbPath}") { Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
				conn.Open();
				using var cmd = new SqliteCommand("SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @p;", conn);
				cmd.Parameters.AddWithValue("@p", missingPath);
				Assert.Equal(string.Empty, Convert.ToString(cmd.ExecuteScalar()));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
