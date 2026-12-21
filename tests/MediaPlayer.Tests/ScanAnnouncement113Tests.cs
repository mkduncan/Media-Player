using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class ScanAnnouncement113Tests
	{
		private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				if (predicate()) return true;
				Thread.Sleep(20);
			}
			Application.DoEvents();
			return predicate();
		}

		[Fact]
		public void ScanDirectory_AnnouncesExactAddedFileCount_PluralAndSingular()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_scan_ann_{Guid.NewGuid():N}");
			var dataDir = Path.Combine(tempDir, "data");
			var threeDir = Path.Combine(tempDir, "three");
			var oneDir = Path.Combine(tempDir, "one");
			var emptyDir = Path.Combine(tempDir, "empty");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(threeDir);
			Directory.CreateDirectory(oneDir);
			Directory.CreateDirectory(emptyDir);
			for (int i = 1; i <= 3; i++)
			{
				File.WriteAllBytes(Path.Combine(threeDir, $"clip_{i}.mp4"), new byte[] { 0, 1, 2, 3 });
			}
			File.WriteAllBytes(Path.Combine(oneDir, "single.mp4"), new byte[] { 0, 1, 2, 3 });

			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
				using var scanner = new MediaScanner(
					ffmpegPath: null,
					probeFunc: static (_, _) => Task.FromResult(new MediaProbeResult
					{
						DurationMs = 10_000,
						FormatName = "mp4",
						Width = 640,
						Height = 360,
						VideoCodec = "h264"
					}));

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm
					{
						StartPosition = FormStartPosition.Manual,
						Location = new Point(-2000, -2000)
					};
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetScannerForTests(scanner);
					form.Show();
					try
					{
						StaTestHelper.WaitPumping(form.ScanDirectoryForTestsAsync(threeDir));
						Assert.True(WaitUntil(() => form.ScanAnnouncementCountForTests == 1, 15_000),
							$"Expected first scan announcement; got count={form.ScanAnnouncementCountForTests}, last='{form.LastScanAnnouncementForTests}'.");
						Assert.Equal("3 files added", form.LastScanAnnouncementForTests);

						StaTestHelper.WaitPumping(form.ScanDirectoryForTestsAsync(oneDir));
						Assert.True(WaitUntil(() => form.ScanAnnouncementCountForTests == 2, 15_000),
							$"Expected second scan announcement; got count={form.ScanAnnouncementCountForTests}, last='{form.LastScanAnnouncementForTests}'.");
						Assert.Equal("1 file added", form.LastScanAnnouncementForTests);

						StaTestHelper.WaitPumping(form.ScanDirectoryForTestsAsync(emptyDir));
						Assert.True(WaitUntil(() => form.ScanAnnouncementCountForTests == 3, 15_000),
							$"Expected empty-folder scan announcement; got count={form.ScanAnnouncementCountForTests}, last='{form.LastScanAnnouncementForTests}'.");
						Assert.Equal(UiStrings.Get("Status_NoSupportedMedia"), form.LastScanAnnouncementForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
					}
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
