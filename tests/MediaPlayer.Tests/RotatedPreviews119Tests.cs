using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class RotatedPreviews119Tests : IDisposable
	{
		private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mp_previews119_{Guid.NewGuid():N}");

		public RotatedPreviews119Tests() => Directory.CreateDirectory(_dir);

		public void Dispose()
		{
			try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
		}

		[Fact]
		public void ChapterName_IsTheOneOfThePlace_AndNoneWhereThePlacesAreNotKnown()
		{
			var chapters = new[] { new MediaChapterInfo(1, "Second", 8_008, 0), new MediaChapterInfo(0, "First", 1_000, 7_008), new MediaChapterInfo(2, "Third", 16_016, 0) };
			Assert.Null(SeekPreviewMath.FindChapterName(chapters, 999));
			Assert.Equal("First", SeekPreviewMath.FindChapterName(chapters, 1_000));
			Assert.Equal("First", SeekPreviewMath.FindChapterName(chapters, 8_007));
			Assert.Equal("Second", SeekPreviewMath.FindChapterName(chapters, 8_008));
			Assert.Equal("Third", SeekPreviewMath.FindChapterName(chapters, long.MaxValue));
			Assert.Null(SeekPreviewMath.FindChapterName(Array.Empty<MediaChapterInfo>(), 5_000));
			Assert.Equal("Only", SeekPreviewMath.FindChapterName(new[] { new MediaChapterInfo(0, "Only", 0, 0) }, 5_000));
			Assert.Null(SeekPreviewMath.FindChapterName(new[] { new MediaChapterInfo(0, "Chapter 1", 0, 0), new MediaChapterInfo(1, "Chapter 2", 0, 0) }, 5_000));
		}

		/// <summary>
		/// Three chapters that begin at the pictures 0, 240 and 480 of a video with 29.97 pictures a second. The window above the
		/// seek bar names the chapter of the place, behind the name of a bookmark, and its picture follows Playback &gt; Rotation.
		/// </summary>
		[Theory]
		[InlineData(".mkv")]
		[InlineData(".mp4")]
		[Trait("Category", "Ffmpeg")]
		public void Preview_NamesTheChapter_AndIsTurnedWithTheVideo(string extension)
		{
			var clip = Path.Combine(_dir, "chapters" + extension);
			var metadata = Path.Combine(_dir, "chapters.txt");
			File.WriteAllText(metadata,
				";FFMETADATA1\n" +
				"[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=8008\ntitle=Intro\n" +
				"[CHAPTER]\nTIMEBASE=1/1000\nSTART=8008\nEND=16016\ntitle=Middle\n" +
				"[CHAPTER]\nTIMEBASE=1/1000\nSTART=16016\nEND=24024\ntitle=Finale\n");
			MirroredOrientation118Tests.RunFfmpeg(FfmpegBinaryResolver.GetFfmpegPath()!,
				"-f", "lavfi", "-i", "testsrc=size=160x120:rate=30000/1001", "-f", "ffmetadata", "-i", metadata,
				"-map", "0:v", "-map_metadata", "1", "-map_chapters", "1", "-frames:v", "720",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-g", "30", clip);

			using var scope = AppPaths.OverrideDataDirectoryForTests(_dir);
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000), "MainForm did not become ready.");
					form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = 24_024 } });
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					form.PlaybackBackendForTests!.Volume = 0;
					Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: true, ChapterCount: 3, Length: > 0, Time: > 0 }, 15_000), "The video does not play with three chapters.");
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(WaitUntil(() => !form.PlaybackBackendForTests!.IsPlaying, 5_000), "The video did not pause.");

					string? NameAtFrame(int frame) => form.FindSeekPreviewChapterNameForTests((long)(frame * 1001 / 30.0));
					Assert.Equal(new[] { "Intro", "Intro", "Middle", "Middle", "Finale", "Finale" }, new[] { 0, 239, 240, 479, 480, 719 }.Select(NameAtFrame));

					var seekBar = form.SeekBarForTests;
					void Hover(int timeMs) => StaTestHelper.WaitPumping(form.TriggerSeekHoverAndWaitPictureForTestsAsync(seekBar.TimeMsToClientX(timeMs, 24_024)));
					Hover(12_000);
					var preview = form.SeekPreviewFormForTests!;
					Assert.Equal("Middle", preview.CurrentNameForTests);
					Assert.True(preview.CurrentPictureSizeForTests.Width > preview.CurrentPictureSizeForTests.Height);
					Hover(20_000);
					Assert.Equal("Finale", preview.CurrentNameForTests);

					seekBar.SetBookmarkMarkers(new[] { new VideoBookmark(1, clip, "Mine", 20_000, "") }, 24_024);
					Hover(20_000);
					Assert.Equal("Mine", preview.CurrentNameForTests);

					StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(VideoRotation.Rotate90));
					Assert.False(form.IsSeekPreviewVisible);
					Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { HasMedia: true, IsPlaying: false, Length: > 0 }, 10_000), "The video did not come back after the rotation.");
					Hover(4_000);
					Assert.Equal("Intro", preview.CurrentNameForTests);
					Assert.True(preview.CurrentPictureSizeForTests.Width < preview.CurrentPictureSizeForTests.Height, $"{preview.CurrentPictureSizeForTests}");

					form.HideSeekPreview();
					seekBar.Focus();
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemPeriod));
					Assert.EndsWith(" of 00:24, Intro", seekBar.LastAccessibilityAnnouncementForTests);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		[Fact]
		public void Chapters_AreReadOnceForAFile()
		{
			StaTestHelper.Run(() =>
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(_dir);
				using var backend = new FakePlaybackBackend { Length = 100_000, HasMedia = true, IsSeekable = true };
				backend.Chapters.Add(new MediaChapterInfo(0, "Intro", 0, 0));
				using var form = new MainForm { SkipFileExistenceCheckForTests = true, ResolveFfmpegPathForTests = () => null };
				form.InitializeForTestsWithBackend(backend);
				form.Show();
				for (int x = 20; x < 120; x++) form.TriggerSeekHoverMoveForTests(x);
				Assert.Equal("Intro", form.SeekPreviewFormForTests!.CurrentNameForTests);
				Assert.Equal(1, backend.GetChaptersCalls);
			});
		}

		private static bool WaitUntil(Func<bool> condition, int timeoutMs)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (!condition())
			{
				if (Environment.TickCount64 >= deadline) return false;
				Application.DoEvents();
				System.Threading.Thread.Sleep(20);
			}
			return true;
		}
	}
}
