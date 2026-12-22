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

		private static int CorruptMediaFilesRootPage(string dbPath)
		{
			CheckpointAndClose(dbPath);
			int pageSize;
			int mediaPage;
			var otherPages = new HashSet<int>();
			using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
			{
				conn.Open();
				using (var psCmd = new SqliteCommand("PRAGMA page_size;", conn))
				{
					pageSize = Convert.ToInt32(psCmd.ExecuteScalar());
				}

				using (var smCmd = new SqliteCommand("SELECT name, rootpage FROM sqlite_master WHERE rootpage IS NOT NULL;", conn))
				using (var reader = smCmd.ExecuteReader())
				{
					mediaPage = -1;
					while (reader.Read())
					{
						var name = reader.GetString(0);
						int rp = reader.GetInt32(1);
						if (string.Equals(name, "MediaFiles", StringComparison.OrdinalIgnoreCase))
						{
							mediaPage = rp;
						}
						else
						{
							otherPages.Add(rp);
						}
					}
				}
			}

			Assert.True(mediaPage > 1, $"Expected MediaFiles rootpage > 1, got {mediaPage}.");
			Assert.DoesNotContain(mediaPage, otherPages);

			using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
			{
				long offset = (long)(mediaPage - 1) * pageSize;
				Assert.True(fs.Length >= offset + pageSize, $"DB length {fs.Length} too small for page {mediaPage} (size {pageSize}).");
				var junk = new byte[pageSize];
				Array.Fill(junk, (byte)0xFF);
				fs.Seek(offset, SeekOrigin.Begin);
				fs.Write(junk, 0, junk.Length);
				fs.Flush();
			}

			return mediaPage;
		}

		[Fact]
		public async Task PostOpenCorruption_InMediaFiles_RecoversBookmarksAndResumePositions_AndReportsCounts()
		{
			var dir = CreateTempDir("dbrec_post");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				const string targetVideo = @"C:\media\sample_video.mp4";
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
					Assert.NotNull(await seed.AddBookmarkAsync(targetVideo, "Intro Mark", 2_000));
					Assert.NotNull(await seed.AddBookmarkAsync(targetVideo, "Middle Mark", 8_000));
					await seed.SavePlaybackPositionAsync(targetVideo, 12_345, 120_000);
				}

				_ = CorruptMediaFilesRootPage(dbPath);

				var events = new List<string>();
				using var db = new PlaylistDatabase(dbPath);
				db.DatabaseQuarantined += msg => events.Add(msg);

				var files = await db.GetAllFilesAsync();
				Assert.Empty(files);
				Assert.Single(events);
				var notice = events[0];
				Assert.Contains("playlist.db", notice, StringComparison.Ordinal);
				Assert.Contains("2 bookmarks", notice, StringComparison.Ordinal);
				Assert.Contains("1 resume position", notice, StringComparison.Ordinal);
				Assert.Equal((2, 1), db.LastRecoveryCountsForTests);
				Assert.Equal(notice, db.StartupQuarantineNotice);

				var bookmarks = await db.GetBookmarksAsync(targetVideo);
				Assert.Equal(2, bookmarks.Count);
				Assert.Equal("Intro Mark", bookmarks[0].Name);
				Assert.Equal(2_000L, bookmarks[0].PositionMs);
				Assert.Equal("Middle Mark", bookmarks[1].Name);
				Assert.Equal(8_000L, bookmarks[1].PositionMs);
				Assert.Equal(12_345L, await db.GetPlaybackPositionAsync(targetVideo));
				Assert.NotEmpty(Directory.GetFiles(dir, "playlist.db.corrupt.*"));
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
				using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
				{
					var badMagic = Encoding.ASCII.GetBytes("CORRUPTED_HEADER");
					Assert.Equal(16, badMagic.Length);
					fs.Seek(0, SeekOrigin.Begin);
					fs.Write(badMagic, 0, badMagic.Length);
					fs.Flush();
				}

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
		public async Task Quarantine_DamagedHeaderWithUncheckpointedWal_RecoversWalBookmarkAndPosition()
		{
			var dir = CreateTempDir("dbrec_wal_hdr");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				var db2Path = Path.Combine(dir, "corrupt_wal.db");
				const string targetVideo = @"C:\media\wal_clip.mp4";

				using (var seed = new PlaylistDatabase(dbPath))
				{
					Assert.True(await seed.UpsertFileAsync(new VideoFileInfo
					{
						FilePath = targetVideo,
						Filename = "wal_clip.mp4",
						Directory = @"C:\media",
						DurationMs = 90_000
					}));
					CheckpointAndClose(dbPath);

					// Hold a read transaction open so subsequent writes stay in the WAL file.
					var roCsb = new SqliteConnectionStringBuilder($"Data Source={dbPath}")
					{
						Mode = SqliteOpenMode.ReadOnly,
						Pooling = false
					};
					using var readerConn = new SqliteConnection(roCsb.ConnectionString);
					readerConn.Open();
					using var readerTxn = readerConn.BeginTransaction();
					using (var countCmd = new SqliteCommand("SELECT COUNT(*) FROM Bookmarks;", readerConn, readerTxn))
					{
						_ = countCmd.ExecuteScalar();
					}

					Assert.NotNull(await seed.AddBookmarkAsync(targetVideo, "WAL Mark", 7_500));
					await seed.SavePlaybackPositionAsync(targetVideo, 14_200, 90_000);

					var walPath = dbPath + "-wal";
					Assert.True(File.Exists(walPath));
					Assert.True(new FileInfo(walPath).Length > 0);

					// Copy both DB and companion WAL to a separate path while the WAL still holds the rows.
					File.Copy(dbPath, db2Path, overwrite: true);
					File.Copy(walPath, db2Path + "-wal", overwrite: true);
				}

				// Corrupt only the 16-byte SQLite magic header on db2Path, leaving page size and -wal intact.
				using (var fs = new FileStream(db2Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
				{
					var zeros = new byte[16];
					fs.Seek(0, SeekOrigin.Begin);
					fs.Write(zeros, 0, zeros.Length);
					fs.Flush();
				}

				using var recoveredDb = new PlaylistDatabase(db2Path);
				Assert.Equal((1, 1), recoveredDb.LastRecoveryCountsForTests);
				var bookmarks = await recoveredDb.GetBookmarksAsync(targetVideo);
				Assert.Single(bookmarks);
				Assert.Equal("WAL Mark", bookmarks[0].Name);
				Assert.Equal(7_500L, bookmarks[0].PositionMs);
				Assert.Equal(14_200L, await recoveredDb.GetPlaybackPositionAsync(targetVideo));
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
				using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
				{
					var badMagic = Encoding.ASCII.GetBytes("CORRUPTED_HEADER");
					fs.Seek(0, SeekOrigin.Begin);
					fs.Write(badMagic, 0, badMagic.Length);
					fs.Flush();
				}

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
	}
}
