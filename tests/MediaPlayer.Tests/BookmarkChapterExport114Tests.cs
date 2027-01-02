using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
	public class BookmarkChapterExport114Tests
	{
		private sealed record ProbedChapter(double StartMs, double EndMs, string Title);

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_chapexp_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
		}

		private static string ComputeSha256Hex(string filePath)
		{
			using var stream = File.OpenRead(filePath);
			return Convert.ToHexString(SHA256.HashData(stream));
		}

		private static void RunFfmpeg(string ffmpegExe, params string[] args)
		{
			var psi = new ProcessStartInfo(ffmpegExe)
			{
				UseShellExecute = false,
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				CreateNoWindow = true
			};
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
			var stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(60_000), "ffmpeg timed out.");
			Assert.True(proc.ExitCode == 0, $"ffmpeg failed ({proc.ExitCode}): {stderr}");
		}

		private static async Task<List<ProbedChapter>> ProbeChaptersAsync(string ffprobeExe, string mediaPath)
		{
			var run = await FfmpegProcessRunner.RunAsync(
				ffprobeExe,
				new[] { "-v", "error", "-print_format", "json", "-show_chapters", mediaPath },
				TimeSpan.FromSeconds(30),
				CancellationToken.None);
			Assert.True(run.ExitCode == 0, $"ffprobe failed ({run.ExitCode}): {run.StandardError}");

			var chapters = new List<ProbedChapter>();
			using var doc = JsonDocument.Parse(run.StandardOutput);
			if (!doc.RootElement.TryGetProperty("chapters", out var arr))
			{
				return chapters;
			}
			foreach (var el in arr.EnumerateArray())
			{
				double startSec = double.Parse(el.GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture);
				double endSec = double.Parse(el.GetProperty("end_time").GetString()!, CultureInfo.InvariantCulture);
				string title = el.TryGetProperty("tags", out var tags) && tags.TryGetProperty("title", out var t)
					? (t.GetString() ?? string.Empty)
					: string.Empty;
				chapters.Add(new ProbedChapter(startSec * 1000.0, endSec * 1000.0, title));
			}
			return chapters;
		}

		[Fact]
		public void BuildDefaultOutputPath_PreservesChapterContainersAndDefaultsOtherFormatsToMkv()
		{
			Assert.Equal(@"C:\videos\clip_chapters.mkv", BookmarkChapterExporter.BuildDefaultOutputPath(@"C:\videos\clip.mkv"));
			Assert.Equal(@"C:\videos\clip_chapters.mka", BookmarkChapterExporter.BuildDefaultOutputPath(@"C:\videos\clip.mka"));
			Assert.Equal(@"C:\videos\clip_chapters.mp4", BookmarkChapterExporter.BuildDefaultOutputPath(@"C:\videos\clip.mp4"));
			Assert.Equal(@"C:\videos\clip_chapters.m4v", BookmarkChapterExporter.BuildDefaultOutputPath(@"C:\videos\clip.m4v"));
			Assert.Equal(@"C:\videos\clip_chapters.m4a", BookmarkChapterExporter.BuildDefaultOutputPath(@"C:\videos\clip.m4a"));
			Assert.Equal(@"C:\videos\clip_chapters.mov", BookmarkChapterExporter.BuildDefaultOutputPath(@"C:\videos\clip.mov"));
			Assert.Equal(@"C:\videos\clip_chapters.mkv", BookmarkChapterExporter.BuildDefaultOutputPath(@"C:\videos\clip.avi"));
			Assert.Equal(@"C:\videos\clip_chapters.mkv", BookmarkChapterExporter.BuildDefaultOutputPath(@"C:\videos\clip.wmv"));
		}

		[Fact]
		public void EscapeFfmetadataValue_EscapesSpecialCharactersAndNewlines()
		{
			Assert.Equal(string.Empty, BookmarkChapterExporter.EscapeFfmetadataValue(null));
			Assert.Equal(string.Empty, BookmarkChapterExporter.EscapeFfmetadataValue(""));
			Assert.Equal(@"Chapter 1 \= Intro\; \#Start \\ Test", BookmarkChapterExporter.EscapeFfmetadataValue("Chapter 1 = Intro; #Start \\ Test"));
			Assert.Equal(@"Line 1 Line 2", BookmarkChapterExporter.EscapeFfmetadataValue("Line 1\r\nLine 2"));
			Assert.Equal(@"Middle Scene — Café", BookmarkChapterExporter.EscapeFfmetadataValue("Middle Scene — Café"));
		}

		[Fact]
		public void BuildFfmetadataContent_SortsClampsBumpsDuplicatesAndHandlesQuickTimeLeadIn()
		{
			var bookmarks = new List<VideoBookmark>
			{
				new(3, @"C:\a.mkv", "End", 15_432, "u"),
				new(1, @"C:\a.mkv", "First", 1_234, "u"),
				new(2, @"C:\a.mkv", "Dup B", 7_890, "u"),
				new(4, @"C:\a.mkv", "Dup A", 7_890, "u")
			};

			var mkv = BookmarkChapterExporter.BuildFfmetadataContent(bookmarks, 20_000, includeZeroStartLeadIn: false);
			Assert.StartsWith(";FFMETADATA1\n", mkv, StringComparison.Ordinal);
			Assert.DoesNotContain("START=0\n", mkv, StringComparison.Ordinal);
			Assert.Contains("START=1234\nEND=7890\ntitle=First\n", mkv, StringComparison.Ordinal);
			Assert.Contains("START=7890\nEND=7891\ntitle=Dup B\n", mkv, StringComparison.Ordinal);
			Assert.Contains("START=7891\nEND=15432\ntitle=Dup A\n", mkv, StringComparison.Ordinal);
			Assert.Contains("START=15432\nEND=20000\ntitle=End\n", mkv, StringComparison.Ordinal);

			var mp4 = BookmarkChapterExporter.BuildFfmetadataContent(bookmarks, 20_000, includeZeroStartLeadIn: true);
			Assert.Contains("START=0\nEND=1234\ntitle=\n", mp4, StringComparison.Ordinal);

			var startsAtZero = new List<VideoBookmark> { new(1, @"C:\a.mp4", "Intro", 0, "u") };
			var mp4Zero = BookmarkChapterExporter.BuildFfmetadataContent(startsAtZero, 10_000, includeZeroStartLeadIn: true);
			Assert.Equal(1, mp4Zero.Split("[CHAPTER]", StringSplitOptions.None).Length - 1);
		}

		[Fact]
		public async Task ExportAsync_GuardsAgainstOverwriteEmptyBookmarksAndMissingFfmpeg()
		{
			var tempDir = CreateTempDir("guards");
			try
			{
				var src = Path.Combine(tempDir, "source.mkv");
				await File.WriteAllBytesAsync(src, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
				var originalHash = ComputeSha256Hex(src);
				var bookmarks = new List<VideoBookmark> { new(1, src, "Intro", 1_000, "u") };

				var emptyRes = await BookmarkChapterExporter.ExportAsync(src, Path.Combine(tempDir, "out.mkv"), Array.Empty<VideoBookmark>(), 5_000, CancellationToken.None);
				Assert.False(emptyRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_NoBookmarksForVideo"), emptyRes.Message);

				var missingSrcRes = await BookmarkChapterExporter.ExportAsync(Path.Combine(tempDir, "nope.mkv"), Path.Combine(tempDir, "out.mkv"), bookmarks, 5_000, CancellationToken.None);
				Assert.False(missingSrcRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_ExportChaptersSourceMissing"), missingSrcRes.Message);

				var sameFileRes = await BookmarkChapterExporter.ExportAsync(src, src, bookmarks, 5_000, CancellationToken.None);
				Assert.False(sameFileRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_ExportChaptersSameFile"), sameFileRes.Message);

				var badDestRes = await BookmarkChapterExporter.ExportAsync(src, @"\\server\share\out.mkv", bookmarks, 5_000, CancellationToken.None);
				Assert.False(badDestRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_ExportChaptersInvalidPath"), badDestRes.Message);

				var origPath = Environment.GetEnvironmentVariable("PATH");
				try
				{
					Environment.SetEnvironmentVariable("PATH", tempDir);
					FfmpegBinaryResolver.ResetForTests();
					var noFfmpegRes = await BookmarkChapterExporter.ExportAsync(src, Path.Combine(tempDir, "out.mkv"), bookmarks, 5_000, CancellationToken.None);
					Assert.False(noFfmpegRes.Succeeded);
					Assert.Equal(UiStrings.Get("Status_ExportChaptersMissingFfmpeg"), noFfmpegRes.Message);
				}
				finally
				{
					Environment.SetEnvironmentVariable("PATH", origPath);
					FfmpegBinaryResolver.ResetForTests();
				}

				Assert.Equal(originalHash, ComputeSha256Hex(src));
				Assert.Single(Directory.GetFiles(tempDir));
			}
			finally
			{
				SafeDeleteDir(tempDir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportAsync_FfmpegFailure_ReturnsLocalizedResourceErrorAndLogsRawStderr()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpeg), "ffmpeg.exe is required for chapter export failure verification.");

			var tempDir = CreateTempDir("ffmpeg_fail");
			var logPath = Path.Combine(tempDir, "chapter_fail.log");
			try
			{
				var repoRoot = AppContext.BaseDirectory;
				var di = new DirectoryInfo(repoRoot);
				while (di != null && !File.Exists(Path.Combine(di.FullName, "MediaPlayer.sln"))) di = di.Parent;
				Assert.NotNull(di);
				var resxPath = Path.Combine(di!.FullName, "src", "MediaPlayer", "Resources", "Strings.resx");
				var xdoc = System.Xml.Linq.XDocument.Load(resxPath);
				var expectedNeutral = xdoc.Root!.Elements("data")
					.Single(e => (string?)e.Attribute("name") == "Status_ExportChaptersFailed")
					.Element("value")!.Value;
				var expectedPseudo = PseudoLocalizer.Transform(expectedNeutral);

				using var resOverride = UiStrings.OverrideResolverForTests(key =>
					string.Equals(key, "Status_ExportChaptersFailed", StringComparison.Ordinal)
						? expectedPseudo
						: PseudoLocalizer.Transform(key));

				Logger.Initialize(logPath);

				var srcMkv = Path.Combine(tempDir, "source.mkv");
				RunFfmpeg(
					ffmpeg!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "testsrc2=duration=2:size=160x120:rate=10",
					"-c:v", "libx264", "-pix_fmt", "yuv420p",
					srcMkv);
				var destUnsupported = Path.Combine(tempDir, "broken.unsupportedext");
				var bookmarks = new List<VideoBookmark> { new(1, srcMkv, "Intro", 500, "u") };

				var res = await BookmarkChapterExporter.ExportAsync(srcMkv, destUnsupported, bookmarks, 2_000, CancellationToken.None);
				Logger.Shutdown();

				Assert.False(res.Succeeded);
				Assert.Null(res.OutputPath);
				Assert.Equal(0, res.ChapterCount);
				Assert.Equal(expectedPseudo, res.Message);
				Assert.DoesNotContain("ffmpeg", res.Message, StringComparison.OrdinalIgnoreCase);
				Assert.DoesNotContain("Unable to", res.Message, StringComparison.OrdinalIgnoreCase);
				Assert.DoesNotContain("output format", res.Message, StringComparison.OrdinalIgnoreCase);
				Assert.DoesNotContain("broken.unsupportedext", res.Message, StringComparison.OrdinalIgnoreCase);
				Assert.False(File.Exists(destUnsupported));
				Assert.DoesNotContain(Directory.GetFiles(tempDir), f => f.Contains(".tmp.", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".ffmeta", StringComparison.OrdinalIgnoreCase));

				Assert.True(File.Exists(logPath));
				var logText = File.ReadAllText(logPath);
				Assert.Contains("Chapter export failed", logText, StringComparison.Ordinal);
				Assert.Contains("ffmpeg exit", logText, StringComparison.Ordinal);
				Assert.DoesNotContain("(no stderr)", logText, StringComparison.Ordinal);
			}
			finally
			{
				Logger.Shutdown();
				SafeDeleteDir(tempDir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportBookmarksAsChapters_Mkv_FfprobeReadsEveryNameAndTimeWithin1Ms_AndOriginalHashUnchanged()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			var ffprobe = FfmpegBinaryResolver.GetFfprobePath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpeg), "ffmpeg.exe is required for chapter export verification.");
			Assert.False(string.IsNullOrWhiteSpace(ffprobe), "ffprobe.exe is required for chapter export verification.");

			var tempDir = CreateTempDir("mkv");
			try
			{
				var srcMkv = Path.Combine(tempDir, "original.mkv");
				var destMkv = Path.Combine(tempDir, "exported.mkv");
				RunFfmpeg(
					ffmpeg!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "testsrc2=duration=20:size=160x120:rate=25",
					"-f", "lavfi", "-i", "sine=frequency=440:duration=20",
					"-c:v", "libx264", "-pix_fmt", "yuv420p",
					"-c:a", "aac",
					srcMkv);
				var originalHash = ComputeSha256Hex(srcMkv);

				var savedBookmarks = new (string Name, long PositionMs)[]
				{
					("Chapter 1 = Intro; #Start \\ Test", 1_234),
					("Middle Scene — Café", 7_890),
					("Duplicate Timestamp Note", 7_890),
					("Finale", 15_432)
				};

				BookmarkChapterExportResult? exportResult = null;
				StaTestHelper.Run(() =>
				{
					using var dataOverride = AppPaths.OverrideDataDirectoryForTests(Path.Combine(tempDir, "data"));
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					var clip = new VideoFileInfo { FilePath = srcMkv, Filename = "original.mkv", Directory = tempDir, DurationMs = 20_000 };
					form.SetPlaylistForTests(new[] { clip });
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					Assert.True(backend.HasMedia);
					backend.Length = 20_000;

					// Export menu item starts disabled before bookmarks exist
					form.BookmarksMenuForTests.ShowDropDown();
					var exportItem = Assert.Single(
						form.BookmarksMenuForTests.DropDownItems.OfType<ToolStripMenuItem>(),
						i => i.AccessibleName == UiStrings.Get("Menu_Playback_ExportBookmarksAsChapters"));
					Assert.False(exportItem.Enabled);
					form.BookmarksMenuForTests.HideDropDown();

					foreach (var bm in savedBookmarks)
					{
						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync(bm.Name, bm.PositionMs)));
					}

					// Export menu item is now enabled
					form.BookmarksMenuForTests.ShowDropDown();
					exportItem = Assert.Single(
						form.BookmarksMenuForTests.DropDownItems.OfType<ToolStripMenuItem>(),
						i => i.AccessibleName == UiStrings.Get("Menu_Playback_ExportBookmarksAsChapters"));
					Assert.True(exportItem.Enabled);
					form.BookmarksMenuForTests.HideDropDown();

					exportResult = StaTestHelper.WaitPumping(form.ExportBookmarksAsChaptersForTestsAsync(destMkv));
				});

				Assert.NotNull(exportResult);
				Assert.True(exportResult!.Succeeded, exportResult.Message);
				Assert.Equal(4, exportResult.ChapterCount);
				Assert.True(File.Exists(destMkv));
				Assert.Equal(originalHash, ComputeSha256Hex(srcMkv));

				var probed = await ProbeChaptersAsync(ffprobe!, destMkv);
				Assert.Equal(savedBookmarks.Length, probed.Count);
				for (int i = 0; i < savedBookmarks.Length; i++)
				{
					Assert.Equal(savedBookmarks[i].Name, probed[i].Title);
					double diffMs = Math.Abs(probed[i].StartMs - savedBookmarks[i].PositionMs);
					Assert.True(diffMs <= 1.0, $"Chapter {i} ('{savedBookmarks[i].Name}') drift {diffMs:F3} ms > 1.0 ms (expected {savedBookmarks[i].PositionMs}, got {probed[i].StartMs:F3}).");
				}
			}
			finally
			{
				SafeDeleteDir(tempDir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportBookmarksAsChapters_Mp4_FfprobeReadsEveryNameAndTimeWithin1Ms_AndReexportReplacesOldChapters()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			var ffprobe = FfmpegBinaryResolver.GetFfprobePath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpeg), "ffmpeg.exe is required for MP4 chapter export verification.");
			Assert.False(string.IsNullOrWhiteSpace(ffprobe), "ffprobe.exe is required for MP4 chapter export verification.");

			var tempDir = CreateTempDir("mp4");
			try
			{
				var srcMp4 = Path.Combine(tempDir, "original.mp4");
				var firstCopy = Path.Combine(tempDir, "first_chapters.mp4");
				var secondCopy = Path.Combine(tempDir, "second_chapters.mp4");
				RunFfmpeg(
					ffmpeg!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "testsrc2=duration=20:size=160x120:rate=25",
					"-f", "lavfi", "-i", "sine=frequency=440:duration=20",
					"-c:v", "libx264", "-pix_fmt", "yuv420p",
					"-c:a", "aac",
					srcMp4);
				var originalHash = ComputeSha256Hex(srcMp4);

				var firstBookmarks = new List<VideoBookmark>
				{
					new(1, srcMp4, "Act 1 = Opening; #1 \\ Test", 1_234, "u"),
					new(2, srcMp4, "Act 2 — Café", 7_890, "u"),
					new(3, srcMp4, "Act 3", 15_432, "u")
				};
				var firstRes = await BookmarkChapterExporter.ExportAsync(srcMp4, firstCopy, firstBookmarks, 20_000, CancellationToken.None);
				Assert.True(firstRes.Succeeded, firstRes.Message);
				Assert.Equal(originalHash, ComputeSha256Hex(srcMp4));

				var firstProbed = (await ProbeChaptersAsync(ffprobe!, firstCopy))
					.Where(c => !string.IsNullOrEmpty(c.Title))
					.ToList();
				Assert.Equal(firstBookmarks.Count, firstProbed.Count);
				for (int i = 0; i < firstBookmarks.Count; i++)
				{
					Assert.Equal(firstBookmarks[i].Name, firstProbed[i].Title);
					double diffMs = Math.Abs(firstProbed[i].StartMs - firstBookmarks[i].PositionMs);
					Assert.True(diffMs <= 1.0, $"MP4 chapter {i} drift {diffMs:F3} ms > 1.0 ms (expected {firstBookmarks[i].PositionMs}, got {firstProbed[i].StartMs:F3}).");
				}

				var firstCopyHash = ComputeSha256Hex(firstCopy);
				var secondBookmarks = new List<VideoBookmark>
				{
					new(1, firstCopy, "New A", 2_345, "u"),
					new(2, firstCopy, "New B", 9_876, "u")
				};
				var secondRes = await BookmarkChapterExporter.ExportAsync(firstCopy, secondCopy, secondBookmarks, 20_000, CancellationToken.None);
				Assert.True(secondRes.Succeeded, secondRes.Message);
				Assert.Equal(firstCopyHash, ComputeSha256Hex(firstCopy));

				var secondProbed = (await ProbeChaptersAsync(ffprobe!, secondCopy))
					.Where(c => !string.IsNullOrEmpty(c.Title))
					.ToList();
				Assert.Equal(secondBookmarks.Count, secondProbed.Count);
				for (int i = 0; i < secondBookmarks.Count; i++)
				{
					Assert.Equal(secondBookmarks[i].Name, secondProbed[i].Title);
					double diffMs = Math.Abs(secondProbed[i].StartMs - secondBookmarks[i].PositionMs);
					Assert.True(diffMs <= 1.0, $"Re-exported MP4 chapter {i} drift {diffMs:F3} ms > 1.0 ms (expected {secondBookmarks[i].PositionMs}, got {secondProbed[i].StartMs:F3}).");
				}

				// Exporting an MP4 with an existing QuickTime bin_data chapter stream to Matroska must succeed
				// by excluding the obsolete data track while preserving the new chapters verbatim.
				var mkvFromMp4 = Path.Combine(tempDir, "from_mp4.mkv");
				var mkvRes = await BookmarkChapterExporter.ExportAsync(firstCopy, mkvFromMp4, secondBookmarks, 20_000, CancellationToken.None);
				Assert.True(mkvRes.Succeeded, mkvRes.Message);
				Assert.Equal(firstCopyHash, ComputeSha256Hex(firstCopy));
				var mkvProbed = await ProbeChaptersAsync(ffprobe!, mkvFromMp4);
				Assert.Equal(secondBookmarks.Count, mkvProbed.Count);
				for (int i = 0; i < secondBookmarks.Count; i++)
				{
					Assert.Equal(secondBookmarks[i].Name, mkvProbed[i].Title);
					double diffMs = Math.Abs(mkvProbed[i].StartMs - secondBookmarks[i].PositionMs);
					Assert.True(diffMs <= 1.0, $"MP4->MKV chapter {i} drift {diffMs:F3} ms > 1.0 ms (expected {secondBookmarks[i].PositionMs}, got {mkvProbed[i].StartMs:F3}).");
				}
			}
			finally
			{
				SafeDeleteDir(tempDir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportBookmarksAsChapters_WhenActiveMediaChanges_ProbesCapturedSourceDuration()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			var ffprobe = FfmpegBinaryResolver.GetFfprobePath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpeg), "ffmpeg.exe is required for duration probe verification.");
			Assert.False(string.IsNullOrWhiteSpace(ffprobe), "ffprobe.exe is required for duration probe verification.");

			var tempDir = CreateTempDir("active_change");
			try
			{
				var clipA = Path.Combine(tempDir, "clipA.mkv");
				var clipB = Path.Combine(tempDir, "clipB.mkv");
				var destMkv = Path.Combine(tempDir, "clipA_chapters.mkv");
				RunFfmpeg(
					ffmpeg!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "testsrc2=duration=10:size=160x120:rate=25",
					"-f", "lavfi", "-i", "sine=frequency=440:duration=10",
					"-c:v", "libx264", "-pix_fmt", "yuv420p",
					"-c:a", "aac",
					clipA);
				await File.WriteAllBytesAsync(clipB, new byte[] { 1, 2, 3, 4 });

				var capturedBookmarks = new List<VideoBookmark>
				{
					new(1, clipA, "Only Chapter", 2_000, "u")
				};

				BookmarkChapterExportResult? exportResult = null;
				StaTestHelper.Run(() =>
				{
					using var dataOverride = AppPaths.OverrideDataDirectoryForTests(Path.Combine(tempDir, "data"));
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					// Simulate playback having moved to another video with a completely different duration (99s).
					var other = new VideoFileInfo { FilePath = clipB, Filename = "clipB.mkv", Directory = tempDir, DurationMs = 99_000 };
					form.SetPlaylistForTests(new[] { other });
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					backend.Length = 99_000;

					exportResult = StaTestHelper.WaitPumping(
						form.ExportBookmarksAsChaptersForTestsAsync(destMkv, CancellationToken.None, sourcePathOverride: clipA, bookmarksOverride: capturedBookmarks));
				});

				Assert.NotNull(exportResult);
				Assert.True(exportResult!.Succeeded, exportResult.Message);
				var probed = await ProbeChaptersAsync(ffprobe!, destMkv);
				Assert.Single(probed);
				Assert.Equal("Only Chapter", probed[0].Title);
				Assert.True(Math.Abs(probed[0].StartMs - 2_000.0) <= 1.0, $"Expected start ~2000 ms, got {probed[0].StartMs:F3} ms.");
				Assert.InRange(probed[0].EndMs, 9_500.0, 12_000.0);
			}
			finally
			{
				SafeDeleteDir(tempDir);
			}
		}

		[Fact]
		public void ManageBookmarksForm_ExportButton_EnablesWithBookmarksAndInvokesCallback()
		{
			var tempDir = CreateTempDir("dlg");
			try
			{
				StaTestHelper.Run(() =>
				{
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					var mediaPath = Path.Combine(tempDir, "clip.mkv");
					IReadOnlyList<VideoBookmark>? exported = null;
					var theme = ThemeManager.GetThemeColors(UITheme.ModernDark);

					using var dlg = new ManageBookmarksForm(
						db,
						mediaPath,
						theme,
						_ => Task.CompletedTask,
						onBookmarksChanged: null,
						onExportChapters: (bms, _) =>
						{
							exported = bms;
							return Task.FromResult<BookmarkChapterExportResult?>(
								new BookmarkChapterExportResult(true, Path.Combine(tempDir, "out.mkv"), bms.Count, "OK"));
						});
					dlg.Show();
					StaTestHelper.WaitPumping(dlg.ReloadBookmarksAsync());
					Assert.False(dlg.ExportChaptersButtonForTests.Enabled);

					Assert.NotNull(StaTestHelper.WaitPumping(db.AddBookmarkAsync(mediaPath, "Intro", 2_500)));
					StaTestHelper.WaitPumping(dlg.ReloadBookmarksAsync());
					Assert.True(dlg.ExportChaptersButtonForTests.Enabled);

					StaTestHelper.WaitPumping(dlg.ExportChaptersAsync());
					Assert.NotNull(exported);
					Assert.Single(exported!);
					Assert.Equal("Intro", exported![0].Name);
					Assert.True(dlg.ExportChaptersButtonForTests.Enabled);
				});
			}
			finally
			{
				SafeDeleteDir(tempDir);
			}
		}
	}
}
