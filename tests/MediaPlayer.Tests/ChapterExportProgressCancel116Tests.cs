using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
	public sealed class ChapterExportProgressCancel116Tests
	{
		private sealed class SynchronousProgress(Action<int> onReport) : IProgress<int>
		{
			public void Report(int value) => onReport(value);
		}

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_chap116_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
		}

		/// <summary>Creates a file of uncompressed sound, which is large enough for a copy to take several reports.</summary>
		private static string CreateLargeMedia(string dir, int megabytes)
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpeg), "ffmpeg.exe is required for the chapter export tests.");
			var path = Path.Combine(dir, "source.mkv");
			int seconds = megabytes * 1_000_000 / (96_000 * 2 * 4);
			var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true };
			foreach (var arg in new[]
			{
				"-y", "-hide_banner", "-loglevel", "error", "-nostdin",
				"-f", "lavfi", "-i", $"anullsrc=r=96000:cl=stereo:d={seconds}",
				"-c:a", "pcm_s32le", path
			})
			{
				psi.ArgumentList.Add(arg);
			}
			using var process = Process.Start(psi)!;
			Assert.True(process.WaitForExit(120_000), "ffmpeg timed out.");
			Assert.Equal(0, process.ExitCode);
			return path;
		}

		private static List<VideoBookmark> TwoBookmarks(string path) => new()
		{
			new(1, path, "Opening", 1_000, "u"),
			new(2, path, "Later", 30_000, "u")
		};

		[Fact]
		public void ProgressReader_ReportsWholePercentOnce_AndTellsProgressFromStandstill()
		{
			var reported = new List<int>();
			var reader = new FfmpegProgressReader(durationMs: 600_000, new SynchronousProgress(reported.Add));

			Assert.True(reader.ReadLine("out_time_us=0"));
			Assert.True(reader.ReadLine("out_time_us=150000000"));
			Assert.False(reader.ReadLine("out_time_us=150000000"));
			Assert.True(reader.ReadLine("out_time_us=150000001"));
			Assert.False(reader.ReadLine("out_time_us=140000000"));
			Assert.True(reader.ReadLine("out_time_us=999000000"));
			Assert.Equal(new[] { 0, 25, 100 }, reported);

			Assert.True(reader.ReadLine("total_size=100"));
			Assert.False(reader.ReadLine("total_size=100"));
			Assert.True(reader.ReadLine("total_size=101"));

			foreach (var line in new[] { "", "out_time_us=N/A", "out_time_us=-5", "total_size=N/A", "bitrate=100", "progress=continue", "progress=end" })
			{
				Assert.False(reader.ReadLine(line), line);
			}
		}

		[Fact]
		public void ProgressReader_UnknownDuration_ShowsProgressWithoutAPercentage()
		{
			var reported = new List<int>();
			var reader = new FfmpegProgressReader(durationMs: 0, new SynchronousProgress(reported.Add));
			Assert.True(reader.ReadLine("out_time_us=5000000"));
			Assert.Empty(reported);
		}

		[Fact]
		public async Task RunWithProgress_StopsAProcessThatStandsStill_ButNotASlowOne()
		{
			var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
			int lines = 0;
			// Five lines, one second apart: longer than the limit as a whole, but never without progress for that long.
			var slow = await FfmpegProcessRunner.RunWithProgressAsync(
				cmd,
				new[] { "/d", "/c", "for /l %i in (1,1,5) do @(echo step & ping -n 2 127.0.0.1 >nul)" },
				TimeSpan.FromSeconds(3.5),
				_ => { Interlocked.Increment(ref lines); return true; },
				CancellationToken.None);
			Assert.Equal(0, slow.ExitCode);
			Assert.Equal(5, lines);

			var stopwatch = Stopwatch.StartNew();
			await Assert.ThrowsAsync<TimeoutException>(() => FfmpegProcessRunner.RunWithProgressAsync(
				cmd,
				new[] { "/d", "/c", "for /l %i in (1,1,30) do @(echo step & ping -n 2 127.0.0.1 >nul)" },
				TimeSpan.FromSeconds(2),
				_ => false,
				CancellationToken.None));
			Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), $"Stopped only after {stopwatch.Elapsed.TotalSeconds:F1} s.");
		}

		[Fact]
		public async Task Export_ReportsProgressUpToTheEnd()
		{
			var dir = CreateTempDir("progress");
			try
			{
				var source = CreateLargeMedia(dir, megabytes: 60);
				var destination = Path.Combine(dir, "out.mkv");
				var reported = new ConcurrentQueue<int>();
				var result = await BookmarkChapterExporter.ExportAsync(
					source, destination, TwoBookmarks(source), knownDurationMs: 0, CancellationToken.None, new SynchronousProgress(reported.Enqueue));

				Assert.True(result.Succeeded, result.Message);
				Assert.NotEmpty(reported);
				Assert.Equal(reported.Order(), reported);
				Assert.InRange(reported.Last(), 99, 100);
				Assert.Equal(new[] { destination, source }, Directory.GetFiles(dir).Order());
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task Export_CanceledWhileTheFileIsBeingWritten_DeletesThePartialFileAndKeepsTheOldOne()
		{
			var dir = CreateTempDir("cancel");
			try
			{
				var source = CreateLargeMedia(dir, megabytes: 900);
				var destination = Path.Combine(dir, "out.mkv");
				File.WriteAllText(destination, "an earlier export");

				using var cts = new CancellationTokenSource();
				long partialSize = 0;
				var export = BookmarkChapterExporter.ExportAsync(source, destination, TwoBookmarks(source), 0, cts.Token);
				var deadline = Stopwatch.StartNew();
				while (partialSize == 0 && !export.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(30))
				{
					partialSize = new DirectoryInfo(dir).GetFiles("out.tmp.*").Select(f =>
					{
						using var stream = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
						return stream.Length;
					}).FirstOrDefault();
					await Task.Delay(5);
				}
				cts.Cancel();
				var result = await export;

				Assert.True(partialSize > 0, "The export was canceled before it had written anything.");
				Assert.False(result.Succeeded);
				Assert.Equal(UiStrings.Get("Status_ExportChaptersCanceled"), result.Message);
				Assert.Equal("an earlier export", File.ReadAllText(destination));
				Assert.Equal(new[] { destination, source }, Directory.GetFiles(dir).Order());
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainWindow_RefusesASecondExport_CancelsFromTheMenu_AndLeavesNoPartialFileWhenClosed()
		{
			var dir = CreateTempDir("window");
			try
			{
				var source = CreateLargeMedia(dir, megabytes: 900);
				var destination = Path.Combine(dir, "out.mkv");
				StaTestHelper.Run(() =>
				{
					using var dataOverride = AppPaths.OverrideDataDirectoryForTests(Path.Combine(dir, "data"));
					using var db = new PlaylistDatabase(Path.Combine(dir, "playlist.db"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					Task<BookmarkChapterExportResult> StartExport() => form.ExportBookmarksAsChaptersForTestsAsync(
						destination, sourcePathOverride: source, bookmarksOverride: TwoBookmarks(source));
					ToolStripMenuItem? MenuItem(string key)
					{
						form.PopulateBookmarksMenuForTests();
						return form.BookmarksMenuForTests.DropDownItems.OfType<ToolStripMenuItem>()
							.SingleOrDefault(i => i.AccessibleName == UiStrings.Get(key));
					}

					Assert.Null(MenuItem("Menu_Playback_CancelChapterExport"));
					var export = StartExport();
					Assert.False(export.IsCompleted);
					Assert.Null(MenuItem("Menu_Playback_ExportBookmarksAsChapters"));

					var second = StaTestHelper.WaitPumping(StartExport());
					Assert.False(second.Succeeded);
					Assert.Equal(UiStrings.Get("Status_ExportChaptersAlreadyRunning"), second.Message);
					Assert.False(export.IsCompleted);

					MenuItem("Menu_Playback_CancelChapterExport")!.PerformClick();
					Assert.Equal(UiStrings.Get("Status_ExportChaptersCanceled"), StaTestHelper.WaitPumping(export).Message);
					Assert.Null(MenuItem("Menu_Playback_CancelChapterExport"));

					var unfinished = StartExport();
					var deadline = Stopwatch.StartNew();
					while (Directory.GetFiles(dir, "out.tmp.*").Length == 0 && deadline.Elapsed < TimeSpan.FromSeconds(30))
					{
						Application.DoEvents();
						Thread.Sleep(5);
					}
					Assert.False(unfinished.IsCompleted);
					form.Close();
					Assert.Empty(Directory.GetFiles(dir, "out*"));
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void ManageBookmarks_ShowsProgressAndCancel_AndKeepsTheFocusOnTheButton()
		{
			var dir = CreateTempDir("dialog");
			try
			{
				StaTestHelper.Run(() =>
				{
					using var db = new PlaylistDatabase(Path.Combine(dir, "playlist.db"));
					var mediaPath = Path.Combine(dir, "clip.mkv");
					Assert.NotNull(StaTestHelper.WaitPumping(db.AddBookmarkAsync(mediaPath, "Scene 1", 1_000)));

					var export = new TaskCompletionSource<BookmarkChapterExportResult?>();
					IProgress<int>? progress = null;
					var canceled = new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersCanceled"));
					ManageBookmarksForm CreateDialog() => new(
						db,
						mediaPath,
						ThemeManager.GetThemeColors(UITheme.ModernDark),
						_ => Task.CompletedTask,
						onExportChapters: (_, p) => { progress = p; return export.Task; },
						onCancelExport: () => export.TrySetResult(canceled));

					using (var dlg = CreateDialog())
					{
						dlg.Show();
						StaTestHelper.WaitPumping(dlg.ReloadBookmarksAsync());
						Assert.False(dlg.CancelExportButtonForTests.Visible);
						dlg.ActiveControl = dlg.ExportChaptersButtonForTests;

						var running = dlg.ExportChaptersAsync();
						progress!.Report(42);
						Application.DoEvents();
						Assert.False(dlg.ExportChaptersButtonForTests.Visible);
						Assert.True(dlg.CancelExportButtonForTests.Visible);
						Assert.Same(dlg.CancelExportButtonForTests, dlg.ActiveControl);
						Assert.Equal(UiStrings.Format("Status_ExportChaptersProgress", 42), dlg.StatusTextForTests);

						dlg.CancelExportButtonForTests.PerformClick();
						StaTestHelper.WaitPumping(running);
						progress.Report(43);
						Application.DoEvents();
						Assert.False(dlg.CancelExportButtonForTests.Visible);
						Assert.True(dlg.ExportChaptersButtonForTests.Visible);
						Assert.True(dlg.ExportChaptersButtonForTests.Enabled);
						Assert.Same(dlg.ExportChaptersButtonForTests, dlg.ActiveControl);
						Assert.Equal(canceled.Message, dlg.StatusTextForTests);
					}

					// Closing the window leaves the export running, and its result finds no window to write to.
					export = new TaskCompletionSource<BookmarkChapterExportResult?>();
					var closed = CreateDialog();
					closed.Show();
					StaTestHelper.WaitPumping(closed.ReloadBookmarksAsync());
					var unfinished = closed.ExportChaptersAsync();
					closed.Dispose();
					progress!.Report(50);
					Application.DoEvents();
					Assert.False(export.Task.IsCompleted);
					export.SetResult(canceled);
					StaTestHelper.WaitPumping(unfinished);
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
