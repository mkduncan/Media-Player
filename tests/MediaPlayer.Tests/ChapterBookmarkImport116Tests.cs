using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class ChapterBookmarkImport116Tests
	{
		private sealed record ProbedChapter(double StartMs, string Title);

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_chapimp_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
		}

		private static void RunProcess(string exe, params string[] args)
		{
			var psi = new ProcessStartInfo(exe)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var proc = Process.Start(psi);
			Assert.NotNull(proc);
			string stderr = proc!.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), $"{Path.GetFileName(exe)} timed out: {stderr}");
			Assert.True(proc.ExitCode == 0, $"{Path.GetFileName(exe)} exited {proc.ExitCode}: {stderr}");
		}

		private static List<ProbedChapter> ProbeChapters(string ffprobeExe, string mediaPath)
		{
			var psi = new ProcessStartInfo(ffprobeExe)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				StandardOutputEncoding = Encoding.UTF8
			};
			foreach (var a in new[] { "-v", "error", "-show_chapters", "-of", "json", mediaPath })
			{
				psi.ArgumentList.Add(a);
			}
			using var proc = Process.Start(psi);
			Assert.NotNull(proc);
			string stdout = proc!.StandardOutput.ReadToEnd();
			string stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), $"ffprobe timed out: {stderr}");
			Assert.True(proc.ExitCode == 0, $"ffprobe exited {proc.ExitCode}: {stderr}");

			using var doc = JsonDocument.Parse(stdout);
			var list = new List<ProbedChapter>();
			foreach (var ch in doc.RootElement.GetProperty("chapters").EnumerateArray())
			{
				double startSec = double.Parse(ch.GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture);
				string title = ch.GetProperty("tags").GetProperty("title").GetString()!;
				list.Add(new ProbedChapter(startSec * 1000.0, title));
			}
			return list.OrderBy(c => c.StartMs).ToList();
		}

		private static string CreateTenChapterMkv(string ffmpegExe, string dir, out (long StartMs, string Title)[] spec)
		{
			spec = new (long, string)[]
			{
				(0L, "Overture"),
				(1_250L, "Scene 1: Arrival"),
				(3_417L, "Café Dialogue — Morning"),
				(5_803L, "A=B;C#D\\E"),
				(7_125L, "Chase Sequence"),
				(9_640L, "Quiet Interlude"),
				(11_008L, "Turning Point"),
				(13_555L, "Epilogue Preview"),
				(16_290L, "Credits Roll"),
				(18_742L, "Post-Credits Tag")
			};

			var sb = new StringBuilder();
			sb.Append(";FFMETADATA1\n");
			for (int i = 0; i < spec.Length; i++)
			{
				long start = spec[i].StartMs;
				long end = i < spec.Length - 1 ? spec[i + 1].StartMs : 20_000L;
				sb.Append("[CHAPTER]\n");
				sb.Append("TIMEBASE=1/1000\n");
				sb.Append("START=").Append(start.ToString(CultureInfo.InvariantCulture)).Append('\n');
				sb.Append("END=").Append(end.ToString(CultureInfo.InvariantCulture)).Append('\n');
				sb.Append("title=").Append(BookmarkChapterExporter.EscapeFfmetadataValue(spec[i].Title)).Append('\n');
			}

			var metaPath = Path.Combine(dir, "ten_chapters.ffmeta");
			var mkvPath = Path.Combine(dir, "ten_chapters.mkv");
			File.WriteAllText(metaPath, sb.ToString(), new UTF8Encoding(false));
			RunProcess(
				ffmpegExe,
				"-y", "-hide_banner", "-loglevel", "error",
				"-f", "lavfi", "-i", "color=c=black:s=160x120:r=5:d=20",
				"-f", "ffmetadata", "-i", metaPath,
				"-map", "0:v", "-map_metadata", "1",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
				mkvPath);
			return mkvPath;
		}

		[Fact]
		public void ParseFfprobeChaptersJson_HandlesFractionalMs_RationalFallback_Untitled_AndMalformed()
		{
			Assert.Empty(ChapterBookmarkImporter.ParseFfprobeChaptersJson(string.Empty));
			Assert.Empty(ChapterBookmarkImporter.ParseFfprobeChaptersJson("{not json"));
			Assert.Empty(ChapterBookmarkImporter.ParseFfprobeChaptersJson("{}"));

			const string json = """
			{
			  "chapters": [
			    { "id": 1, "start_time": "5.803400", "end_time": "7.125000", "tags": { "TITLE": "  Café  " } },
			    { "id": 0, "time_base": "1/1000", "start": 1250, "end": 3417, "tags": { "title": "Second?" } },
			    { "id": 2, "start_time": 0.0, "end_time": 1.250 }
			  ]
			}
			""";
			var parsed = ChapterBookmarkImporter.ParseFfprobeChaptersJson(json);
			Assert.Equal(3, parsed.Count);
			Assert.Equal(0L, parsed[0].TimeOffsetMs);
			Assert.Equal(UiStrings.Format("Chapter_DefaultName", 3), parsed[0].Name);
			Assert.Equal(1_250L, parsed[1].TimeOffsetMs);
			Assert.Equal("Second?", parsed[1].Name);
			Assert.Equal(2_167L, parsed[1].DurationMs);
			Assert.Equal(5_803L, parsed[2].TimeOffsetMs);
			Assert.Equal("Café", parsed[2].Name);
		}

		[Fact]
		public async Task ImportAsync_DeduplicatesWithinTolerance_HandlesPartial_MissingPath_AndFallback()
		{
			var dir = CreateTempDir("unit");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				var dummyVideo = Path.Combine(dir, "dummy.mp4");
				File.WriteAllBytes(dummyVideo, new byte[] { 1, 2, 3 });

				using var db = new PlaylistDatabase(dbPath);
				var missingRes = await ChapterBookmarkImporter.ImportAsync(
					db, Path.Combine(dir, "nope.mp4"), null, null, default);
				Assert.False(missingRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_ImportChaptersSourceMissing"), missingRes.Message);

				var uncRes = await ChapterBookmarkImporter.ImportAsync(
					db, @"\\server\share\nope.mp4", null, null, default);
				Assert.False(uncRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_ImportChaptersSourceMissing"), uncRes.Message);

				var existing = new List<VideoBookmark>
				{
					new(1, dummyVideo, "Intro", 1_000L, "")
				};
				Assert.True(ChapterBookmarkImporter.IsDuplicateBookmark(existing, "intro", 1_001L));
				Assert.False(ChapterBookmarkImporter.IsDuplicateBookmark(existing, "intro", 1_002L));
				Assert.False(ChapterBookmarkImporter.IsDuplicateBookmark(existing, "Outro", 1_000L));

				// When ffprobe cannot read chapters (invalid media bytes), fallback chapters are used.
				var fallback = new[]
				{
					new MediaChapterInfo(0, "Intro", 1_000L, 2_000L),
					new MediaChapterInfo(1, "Part Two", 3_000L, 2_000L),
					new MediaChapterInfo(2, "Part Two", 9_000L, 2_000L) // Same name, different timestamp -> kept
				};
				await db.AddBookmarkAsync(dummyVideo, "intro", 1_001L);

				var partial = await ChapterBookmarkImporter.ImportAsync(db, dummyVideo, fallback, null, default);
				Assert.True(partial.Succeeded);
				Assert.Equal(2, partial.ImportedCount);
				Assert.Equal(1, partial.SkippedDuplicateCount);
				Assert.Equal(UiStrings.Format("Status_ImportedChaptersWithSkipped", 2, 1), partial.Message);

				var second = await ChapterBookmarkImporter.ImportAsync(db, dummyVideo, fallback, null, default);
				Assert.True(second.Succeeded);
				Assert.Equal(0, second.ImportedCount);
				Assert.Equal(3, second.SkippedDuplicateCount);
				Assert.Equal(UiStrings.Format("Status_ImportChaptersAllDuplicates", 3), second.Message);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task ImportAsync_StartedSeveralTimesAtOnce_AddsEachChapterOnce()
		{
			var dir = CreateTempDir("overlap");
			try
			{
				var dummyVideo = Path.Combine(dir, "dummy.mp4");
				File.WriteAllBytes(dummyVideo, new byte[] { 1, 2, 3 });
				var fallback = Enumerable.Range(0, 50)
					.Select(i => new MediaChapterInfo(i, $"Part {i + 1}", i * 10_000L, 10_000L))
					.ToArray();

				using var db = new PlaylistDatabase(Path.Combine(dir, "playlist.db"));
				var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
					ChapterBookmarkImporter.ImportAsync(db, dummyVideo, fallback, null, default))));

				Assert.All(results, r => Assert.True(r.Succeeded));
				Assert.Equal(50, results.Sum(r => r.ImportedCount));
				Assert.Equal(50, (await db.GetBookmarksAsync(dummyVideo)).Count);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void MainForm_AndManageBookmarks_ImportTenFfprobeChaptersWithinOneMs_AndSecondImportAddsNone()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			var ffprobeExe = FfmpegBinaryResolver.GetFfprobePath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");
			Assert.False(string.IsNullOrWhiteSpace(ffprobeExe), "ffprobe.exe must be available on PATH.");

			var dir = CreateTempDir("e2e");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			try
			{
				var mkvPath = CreateTenChapterMkv(ffmpegExe!, dir, out _);
				var probed = ProbeChapters(ffprobeExe!, mkvPath);
				Assert.Equal(10, probed.Count);

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db"));
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo
						{
							FilePath = mkvPath,
							Filename = Path.GetFileName(mkvPath),
							Directory = dir,
							DurationMs = 20_000
						}
					});
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));

					var first = StaTestHelper.WaitPumping(form.ImportChaptersAsBookmarksForTestsAsync());
					Assert.True(first.Succeeded, first.Message);
					Assert.Equal(10, first.ImportedCount);
					Assert.Equal(0, first.SkippedDuplicateCount);
					Assert.Equal(10, first.TotalChapterCount);

					var saved = StaTestHelper.WaitPumping(form.PlaylistDatabaseForTests!.GetBookmarksAsync(mkvPath))
						.OrderBy(b => b.PositionMs)
						.ThenBy(b => b.Id)
						.ToList();
					Assert.Equal(10, saved.Count);
					for (int i = 0; i < 10; i++)
					{
						Assert.Equal(probed[i].Title, saved[i].Name);
						Assert.True(
							Math.Abs(saved[i].PositionMs - probed[i].StartMs) <= 1.0,
							$"Chapter {i} '{probed[i].Title}': imported {saved[i].PositionMs}ms vs ffprobe {probed[i].StartMs:F3}ms");
					}

					// Second import must add zero duplicates.
					var second = StaTestHelper.WaitPumping(form.ImportChaptersAsBookmarksForTestsAsync());
					Assert.True(second.Succeeded, second.Message);
					Assert.Equal(0, second.ImportedCount);
					Assert.Equal(10, second.SkippedDuplicateCount);
					Assert.Equal(UiStrings.Format("Status_ImportChaptersAllDuplicates", 10), second.Message);
					var afterSecond = StaTestHelper.WaitPumping(form.PlaylistDatabaseForTests!.GetBookmarksAsync(mkvPath));
					Assert.Equal(10, afterSecond.Count);

					// Exercise ManageBookmarksForm button flow too.
					var theme = ThemeManager.GetThemeColors(UITheme.ModernDark);
					using var dlg = new ManageBookmarksForm(
						form.PlaylistDatabaseForTests!,
						mkvPath,
						theme,
						_ => Task.CompletedTask,
						onImportChapters: () => form.ImportChaptersAsBookmarksForTestsAsync(mkvPath));
					dlg.Show();
					Application.DoEvents();
					Assert.True(dlg.ImportChaptersButtonForTests.Enabled);
					StaTestHelper.WaitPumping(dlg.ImportChaptersAsync());
					Assert.Equal(10, dlg.BookmarksListBoxForTests.Items.Count);
					dlg.Close();

					// Bookmarks of a file that is not playing carry that file's fingerprint, not the playing one's.
					var otherPath = Path.Combine(dir, "other.mkv");
					File.Copy(mkvPath, otherPath);
					File.AppendAllText(otherPath, "different content");
					var other = StaTestHelper.WaitPumping(form.ImportChaptersAsBookmarksForTestsAsync(otherPath));
					Assert.Equal(10, other.ImportedCount);
					var fingerprint = StaTestHelper.WaitPumping(ContentFingerprintHelper.ComputeFingerprintsForFileAsync(otherPath)).Current;
					Assert.False(string.IsNullOrEmpty(fingerprint));
					Assert.Equal(new[] { fingerprint }, ReadBookmarkFingerprints(Path.Combine(dataDir, "playlist.db"), otherPath));
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		private static string[] ReadBookmarkFingerprints(string databasePath, string filePath)
		{
			using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath};Pooling=False");
			connection.Open();
			using var command = connection.CreateCommand();
			command.CommandText = "SELECT DISTINCT ContentFingerprint FROM Bookmarks WHERE FilePath = $path";
			command.Parameters.AddWithValue("$path", filePath);
			using var reader = command.ExecuteReader();
			var values = new System.Collections.Generic.List<string>();
			while (reader.Read()) values.Add(reader.GetString(0));
			return values.ToArray();
		}
	}
}
