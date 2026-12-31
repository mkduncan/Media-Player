using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>
	/// Jumps while paused, in the real LibVLC. Every frame of the clips carries its number as ten black or white bars,
	/// so a picture tells which frame it is.
	/// </summary>
	[Collection("DiskDatabase")]
	[Trait("Category", "Pictures")]
	public sealed class ExactFrame116Tests : PausedVideoTests
	{

		private static readonly long[] Targets = { 12_345, 1_000, 14_017, 3_333, 9_999, 40, 7_500, 6_789, 14_300, 11_111 };

		[Fact]
		public void PausedJump_ConstantFrameRate_ShowsTheFrameThatFfmpegGives() =>
			CheckTenJumps("cfr.mp4", "-c:v", "libx264", "-bf", "0", "-g", "250");

		[Fact]
		public void PausedJump_BFrames_ShowsTheFrameThatFfmpegGives() =>
			CheckTenJumps("bframes.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");

		[Fact]
		public void PausedJump_VariableFrameRate_ShowsTheFrameThatFfmpegGives() =>
			CheckTenJumps("vfr.mp4", "-vf", NumberBars + ",select='if(lt(mod(t,4),2),1,not(mod(n,5)))'", "-fps_mode", "vfr", "-c:v", "libx264", "-bf", "2", "-g", "90");

		private void CheckTenJumps(string name, params string[] encoder)
		{
			var clip = MakeNumberedClip(name, encoder);
			var expected = Targets.Select(t => FfmpegFrame(clip, t)).ToArray();
			var afterwards = Targets.Select((_, i) => FfmpegFrame(clip, FrameTimeMs(clip, expected[i]) + 1)).ToArray();
			WithPausedVideo(clip, (form, backend) =>
			{
				var wrong = new List<string>();
				for (int i = 0; i < Targets.Length; i++)
				{
					long target = Targets[i];
					Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(target, null, form.ActiveMediaGenerationForTests)));
					int shown = ShownFrame(backend);
					if (shown != expected[i]) wrong.Add($"{target} ms: frame {shown} instead of {expected[i]}");
					if (form.ReportedPlaybackTimeMsForTests != target) wrong.Add($"{target} ms: the clock says {form.ReportedPlaybackTimeMsForTests}");

					// The first step after a jump shows the next frame, and the clock stays inside it.
					StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
					int stepped = ShownFrame(backend);
					if (stepped != afterwards[i]) wrong.Add($"{target} ms and a step: frame {stepped} instead of {afterwards[i]}");
					int atClock = FfmpegFrame(clip, form.ReportedPlaybackTimeMsForTests);
					if (atClock != stepped) wrong.Add($"{target} ms and a step: the clock ({form.ReportedPlaybackTimeMsForTests} ms) belongs to frame {atClock}, not {stepped}");
				}
				Assert.True(wrong.Count == 0, string.Join("\n", wrong));
			});
		}

		[Fact]
		public void PausedJump_CroppedRotatedAndRecoloured_ShowsTheFrameThatFfmpegGives()
		{
			var clip = MakeNumberedClip("looks.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");
			int expected = FfmpegFrame(clip, 7_345);
			int other = FfmpegFrame(clip, 3_210);
			WithPausedVideo(clip, (form, backend) =>
			{
				backend.CropGeometry = VideoCropPresets.ToVlcGeometry(VideoCropPreset.Ratio16x9);
				CheckJump(form, backend, 7_345, expected, "cropped");
				backend.CropGeometry = null;
				form.ApplyPictureAdjustmentsForTests(new PictureAdjustments { Brightness = 1.3f, Contrast = 0.7f });
				Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(7_345, null, form.ActiveMediaGenerationForTests)));
				Assert.True(form.IsPausedPictureAlignedForTests);
				Assert.Equal(expected, SavedStillFrame(form, new Size(160, 120)));
				StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
				Assert.Equal(expected + 1, SavedStillFrame(form, new Size(160, 120)));
				form.ApplyPictureAdjustmentsForTests(new PictureAdjustments());
				StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(7_345, null, form.ActiveMediaGenerationForTests));
				foreach (var (rotation, side) in new[] { (VideoRotation.Rotate90, Side.Right), (VideoRotation.Rotate270, Side.Left) })
				{
					// The rotation starts VLC again, which must come back paused, at the same frame and with a picture.
					StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(rotation));
					backend = form.PlaybackBackendForTests!;
					Assert.True(WaitUntil(() => form.IsPausedPictureAlignedForTests, 8_000), $"{rotation}: the exact frame did not come back.");
					Assert.False(backend.IsPlaying);
					Assert.Equal(7_345, form.ReportedPlaybackTimeMsForTests);
					Assert.Equal(expected, SavedStillFrame(form, new Size(120, 160), side));
					CheckJump(form, backend, 3_210, other, rotation.ToString(), side);
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(7_345, null, form.ActiveMediaGenerationForTests));
				}
			});
		}

		[Fact]
		public void PausedJump_WhileAnotherSearchRunsWithColours_ShowsTheFrameThatFfmpegGives()
		{
			var clip = MakeNumberedClip("overlap.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");
			int expected = FfmpegFrame(clip, 7_345);
			WithPausedVideo(clip, (form, backend) =>
			{
				form.ApplyPictureAdjustmentsForTests(new PictureAdjustments { Brightness = 1.3f, Contrast = 0.7f });
				foreach (int pause in new[] { 60, 250, 450 })
				{
					var first = form.GoToTimeMsForTestsAsync(12_345, null, form.ActiveMediaGenerationForTests);
					Pump(pause);
					Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(7_345, null, form.ActiveMediaGenerationForTests)));
					StaTestHelper.WaitPumping(first);
					Assert.True(form.IsPausedPictureAlignedForTests, $"The jump after {pause} ms did not find its frame.");
					Assert.NotEqual(UiStrings.Get("Status_PlaybackError"), form.StatusLabelForTests.Text);
					Assert.Equal(expected, SavedStillFrame(form, new Size(160, 120)));
				}
			});
		}

		[Fact]
		public void EndedSearch_SwitchesTheColoursOnOnlyWhenNothingElseUsesThePlayer()
		{
			var clip = MakeNumberedClip("turns.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");
			WithPausedVideo(clip, (form, backend) =>
			{
				var vlc = Assert.IsType<LibVlcPlaybackBackend>(backend);
				form.ApplyPictureAdjustmentsForTests(new PictureAdjustments { Brightness = 1.3f });
				var jump = form.GoToTimeMsForTestsAsync(12_345, null, form.ActiveMediaGenerationForTests);
				Assert.True(WaitUntil(() => !vlc.IsPictureAdjustEnabledForTests, 3_000));
				Assert.True(WaitUntil(() => form.PlaybackSemaphoreForTests.Wait(0), 3_000));
				try
				{
					form.CancelExactFrameSearchForTests();
					Pump(300);
					Assert.False(vlc.IsPictureAdjustEnabledForTests);
				}
				finally
				{
					form.PlaybackSemaphoreForTests.Release();
				}
				StaTestHelper.WaitPumping(jump);
				Assert.True(vlc.IsPictureAdjustEnabledForTests);
			});
		}

		[Fact]
		public void StillDuringASlowSearch_ShowsTheFrameOfTheJump()
		{
			var clip = MakeNumberedClip("slow.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");
			WithPausedVideo(clip, (form, backend) =>
			{
				var vlc = Assert.IsType<LibVlcPlaybackBackend>(backend);
				form.ApplyPictureAdjustmentsForTests(new PictureAdjustments { Brightness = 1.3f });
				var jump = form.GoToTimeMsForTestsAsync(12_345, null, form.ActiveMediaGenerationForTests);
				Assert.True(WaitUntil(() => !vlc.IsPictureAdjustEnabledForTests, 3_000));
				Assert.True(WaitUntil(() => form.PlaybackSemaphoreForTests.Wait(0), 3_000));
				form.SnapshotDirectoryForTests = Path.Combine(_dir, "stills");
				int saved;
				Task<string?> still;
				try
				{
					// The search needs the player for each step, so it takes longer than the two seconds that a frame step waits.
					still = form.SaveStillFrameForTestsAsync();
					Pump(2_500);
					Assert.False(still.IsCompleted);
				}
				finally
				{
					form.PlaybackSemaphoreForTests.Release();
				}
				var path = StaTestHelper.WaitPumping(still);
				Assert.NotNull(path);
				using (var picture = new Bitmap(path)) saved = ReadBars(picture, Side.Top);
				Assert.True(StaTestHelper.WaitPumping(jump));
				Assert.Equal(FfmpegFrame(clip, 12_345), saved);
			});
		}

		[Theory]
		[InlineData(0.2f, 1f, 1f, 1f, 17, 0)] // -203 + 255 * 235 / 256 = 31, and black is cut off at 0.
		[InlineData(1f, 0.5f, 1f, 1f, 192, 65)] // 65 + 127 * 235 / 256 = 181 and 65 + 127 * 16 / 256 = 72
		[InlineData(1f, 1f, 1f, 2f, 255, 55)] // The square roots of 235 / 255 and 16 / 255 are 244 / 255 (cut off at 235) and 63 / 255.
		public void StillColours_FollowVlcsSoftwareFilter(float brightness, float contrast, float saturation, float gamma, int white, int black)
		{
			var colors = new PictureAdjustments { Brightness = brightness, Contrast = contrast, Saturation = saturation, Gamma = gamma };
			using var picture = new Bitmap(3, 1);
			picture.SetPixel(0, 0, Color.White);
			picture.SetPixel(1, 0, Color.Black);
			picture.SetPixel(2, 0, Color.FromArgb(200, 40, 40));
			StillFrameColors.Apply(picture, colors);
			Assert.InRange(picture.GetPixel(0, 0).R, white - 1, white + 1);
			Assert.InRange(picture.GetPixel(1, 0).G, black - 1, black + 1);
			Assert.True(picture.GetPixel(2, 0).R > picture.GetPixel(2, 0).G);

			colors.Saturation = 0f;
			StillFrameColors.Apply(picture, colors);
			var grey = picture.GetPixel(2, 0);
			Assert.True(grey.R == grey.G && grey.G == grey.B, grey.ToString());
		}

		[Fact]
		public void PausedJump_PhoneVideoWithRotationInItsMetadata_ShowsTheFrameThatFfmpegGives()
		{
			var clip = MakeNumberedClip("landscape.mp4", "-c:v", "libx264", "-bf", "2", "-g", "120");
			var phone = Path.Combine(_dir, "phone.mp4");
			Ffmpeg("-display_rotation", "90", "-i", clip, "-c", "copy", phone);
			int expected = FfmpegFrame(clip, 5_210);
			WithPausedVideo(phone, (form, backend) =>
			{
				Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(5_210, null, form.ActiveMediaGenerationForTests)));
				Assert.True(form.IsPausedPictureAlignedForTests);
				Assert.Equal(expected, ShownFrame(backend));
			});
		}

		[Fact]
		public void PausedJump_IntoTheLastFrames_EndsSoonAndKeepsTheClock()
		{
			var clip = MakeNumberedClip("end.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");
			WithPausedVideo(clip, (form, backend) =>
			{
				MainForm.ShownFrameCapturesForTests = 0;
				Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(15_960, null, form.ActiveMediaGenerationForTests)));
				// Counted, not timed, because a busy computer takes twice as long. It is 25 to 47, and about 190 when the search does not give up.
				Assert.InRange(MainForm.ShownFrameCapturesForTests, 1, 80);
				Assert.Equal(15_960, form.ReportedPlaybackTimeMsForTests);
			});
		}

		/// <summary>The first picture after a seek has a white block that is not in the frame. Without it after the next seek, it was damage.</summary>
		[Theory]
		[InlineData(true)]
		[InlineData(false)]
		public void PausedJump_ToAPictureWithOtherContent_SeeksOnceMore(bool isDamage)
		{
			var clip = MakeNumberedClip("levels.mp4", "-vf", "geq=lum='16+25*mod(floor(N/8),8)':cb=128:cr=128", "-c:v", "libx264");
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var backend = new FakePlaybackBackend();
				int seeksBefore = 0;
				backend.SnapshotOverride = () =>
				{
					var picture = new Bitmap(256, 192);
					using var graphics = Graphics.FromImage(picture);
					graphics.Clear(Color.FromArgb(175, 175, 175)); // The frames from 368 to 375 have a luma of 166.
					if (!isDamage || backend.TimeWrites.Count <= seeksBefore + 2) graphics.FillRectangle(Brushes.White, 0, 0, 64, 64);
					return picture;
				};
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				form.Show();
				try
				{
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = DurationMs, FrameRate = 30 }
					});
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					seeksBefore = backend.TimeWrites.Count;
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(12_412, null, form.ActiveMediaGenerationForTests));
					Assert.True(form.IsPausedPictureAlignedForTests);
					// A step of the player is a write too, and each seek needs one to show its picture.
					Assert.Equal(new long[] { 12_412, 12_445, 12_412, 12_445 }, backend.TimeWrites.Skip(seeksBefore));
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		[Fact]
		public void Jump_BeforeThePauseIsReported_KeepsItsTime()
		{
			StaTestHelper.Run(() =>
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
				using var backend = new FakePlaybackBackend();
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				var clip = Path.Combine(_dir, "none.mp4");
				File.WriteAllBytes(clip, new byte[16]);
				form.SetPlaylistForTests(new[]
				{
					new VideoFileInfo { FilePath = clip, Filename = "none.mp4", Directory = _dir, DurationMs = DurationMs, FrameRate = 30 }
				});
				StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
				backend.IsPlaying = false;
				backend.IsPaused = true;
				StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(12_412, null, form.ActiveMediaGenerationForTests));
				backend.Time = 12_300; // VLC's clock is often a little early.
				Assert.Equal(12_412, form.ReportedPlaybackTimeMsForTests);
			});
		}

		/// <summary>The player changes between two dark pictures for ever and never shows the bright frame.</summary>
		[Fact]
		public void PausedJump_ToAFrameThatThePlayerNeverShows_EndsAfterAFewSteps()
		{
			var clip = MakeNumberedClip("skipped.mp4", "-vf", "geq=lum='if(eq(N,372),235,if(mod(N,2),60,40))':cb=128:cr=128", "-c:v", "libx264");
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var backend = new FakePlaybackBackend();
				backend.SnapshotOverride = () =>
				{
					int grey = backend.NextFrameCalls % 2 == 0 ? 28 : 51; // A luma of 40 and of 60
					var picture = new Bitmap(256, 192);
					using var graphics = Graphics.FromImage(picture);
					graphics.Clear(Color.FromArgb(grey, grey, grey));
					return picture;
				};
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				form.Show();
				try
				{
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = DurationMs, FrameRate = 30 }
					});
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(12_412, null, form.ActiveMediaGenerationForTests));
					Assert.False(form.IsPausedPictureAlignedForTests);
					Assert.Equal(12_412, form.ReportedPlaybackTimeMsForTests);
					Assert.InRange(backend.NextFrameCalls, 10, 100);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		/// <summary>After the first jump the player shows the grey of a decoder that lacks the pictures before.</summary>
		[Fact]
		public void PausedJump_ThatShowsTheDecodersGreyFirst_JumpsAgainAndFindsTheFrame()
		{
			var clip = MakeNumberedClip("grey.mp4", "-c:v", "libx264", "-bf", "0", "-g", "250");
			var png = Path.Combine(_dir, "wanted.png");
			Ffmpeg("-ss", "12.345", "-i", clip, "-frames:v", "1", "-vf", "scale=256:192", png);
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var backend = new FakePlaybackBackend();
				bool jumpedAgain = false;
				backend.SnapshotOverride = () =>
				{
					jumpedAgain |= backend.Time is > 11_000 and < 12_345;
					if (jumpedAgain) return new Bitmap(png);
					var picture = new Bitmap(256, 192);
					using var graphics = Graphics.FromImage(picture);
					graphics.Clear(Color.FromArgb(130, 130, 130));
					return picture;
				};
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				form.Show();
				try
				{
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = DurationMs, FrameRate = 30 }
					});
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(12_345, null, form.ActiveMediaGenerationForTests));
					Assert.True(jumpedAgain, "The grey picture was taken for the frame.");
					Assert.True(form.IsPausedPictureAlignedForTests);
					Assert.Equal(12_345, form.ReportedPlaybackTimeMsForTests);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		[Fact]
		public void SavedStill_WhenVlcDropsARequest_IsAskedForAgain()
		{
			var file = Path.Combine(_dir, "dropped.mp4");
			File.WriteAllBytes(file, new byte[] { 1 });
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var backend = new FakePlaybackBackend();
				int dropped = 2;
				backend.SnapshotOverride = () => dropped-- > 0 ? null : new Bitmap(320, 240);
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				form.Show();
				try
				{
					form.SnapshotDirectoryForTests = Path.Combine(_dir, "stills");
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = file, Filename = Path.GetFileName(file), Directory = _dir, DurationMs = DurationMs }
					});
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					var path = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
					Assert.True(File.Exists(path), "The still was given up after a dropped request.");
					Assert.Equal(3, backend.TakeSnapshotCalls);

					dropped = int.MaxValue;
					Assert.Null(StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync()));
					Assert.Single(Directory.GetFiles(form.SnapshotDirectoryForTests!));
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		[Fact]
		public void PausedSeeks_KeepTheClockWhereTheyWent()
		{
			var clip = MakeNumberedClip("clock.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");
			WithPausedVideo(clip, (form, backend) =>
			{
				StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(12_000, null, form.ActiveMediaGenerationForTests));
				StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(-10));
				Pump(300);
				Assert.Equal(2_000, form.ReportedPlaybackTimeMsForTests);
				for (int i = 1; i <= 4; i++)
				{
					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(2));
					Pump(150);
					Assert.Equal(2_000 + i * 2_000, form.ReportedPlaybackTimeMsForTests);
				}
				StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
				Assert.True(WaitUntil(() => backend.IsPlaying && backend.Time is > 10_100 and < 13_000, 5_000), $"Played on from {backend.Time} ms.");
			});
		}

		[Fact]
		public void PausedChapterJumps_KeepTheClockAndShowTheFirstFrameOfTheChapter()
		{
			var clip = MakeNumberedClip("plain.mkv", "-c:v", "libx264", "-bf", "3", "-g", "120");
			var metadata = Path.Combine(_dir, "chapters.txt");
			File.WriteAllText(metadata, ";FFMETADATA1\n" + string.Concat(new[] { (0, 4_000), (4_000, 9_500), (9_500, 16_000) }
				.Select(c => $"[CHAPTER]\nTIMEBASE=1/1000\nSTART={c.Item1}\nEND={c.Item2}\ntitle=From {c.Item1}\n")));
			var chaptered = Path.Combine(_dir, "chapters.mkv");
			Ffmpeg("-i", clip, "-i", metadata, "-map_metadata", "1", "-c", "copy", chaptered);
			WithPausedVideo(chaptered, (form, backend) =>
			{
				void Check(Task jump, long expectedMs)
				{
					StaTestHelper.WaitPumping(jump);
					Assert.True(WaitUntil(() => form.IsPausedPictureAlignedForTests, 5_000), $"{expectedMs} ms: no exact frame.");
					Assert.Equal(expectedMs, form.ReportedPlaybackTimeMsForTests);
					Assert.Equal(FfmpegFrame(clip, expectedMs), ShownFrame(backend));
				}
				Check(form.NextChapterForTestsAsync(), 4_000);
				Check(form.NextChapterForTestsAsync(), 9_500);
				StaTestHelper.WaitPumping(form.NextChapterForTestsAsync());
				Assert.Equal(9_500, form.ReportedPlaybackTimeMsForTests);
				Check(form.PreviousChapterForTestsAsync(), 4_000);
				Check(form.SelectChapterForTestsAsync(2), 9_500);
				Check(form.GoToTimeMsForTestsAsync(8_000, null, form.ActiveMediaGenerationForTests), 8_000);
				Check(form.PreviousChapterForTestsAsync(), 4_000);
				Check(form.PreviousChapterForTestsAsync(), 0);
			});
		}

		[Fact]
		public void PlayingDuringTheSearch_EndsIt()
		{
			var clip = MakeNumberedClip("busy.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");
			WithPausedVideo(clip, (form, backend) =>
			{
				var jump = form.GoToTimeMsForTestsAsync(6_345, null, form.ActiveMediaGenerationForTests);
				Pump(60);
				Assert.False(jump.IsCompleted);
				StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
				StaTestHelper.WaitPumping(jump);
				Assert.False(form.IsPausedPictureAlignedForTests);
				Assert.True(WaitUntil(() => backend.IsPlaying && backend.Time > 6_600, 5_000), $"playing={backend.IsPlaying} time={backend.Time}");
			});
		}

		[Fact]
		public void References_ChooseTheFirstFrameAtOrAfterTheTime_AndPreferTheWantedOneAmongEqualPictures()
		{
			static byte[] Flat(byte value) => Enumerable.Repeat(value, 2 * 2 * 3).ToArray();
			var references = new ExactFrameReferences(2, 2, new[]
			{
				new ReferenceFrame(1_000.0, Flat(10)),
				new ReferenceFrame(1_033.367, Flat(40)),
				new ReferenceFrame(1_066.733, Flat(40)),
				new ReferenceFrame(1_100.1, Flat(90))
			});
			Assert.Equal(0, references.IndexFor(1_000));
			Assert.Equal(1, references.IndexFor(1_001));
			Assert.Equal(1, references.IndexFor(1_033));
			Assert.Equal(2, references.IndexFor(1_034));
			Assert.Equal(3, references.IndexFor(5_000));
			Assert.Equal(1, references.FindShown(new FramePixels(2, 2, Flat(41)), 0));
			Assert.Equal(2, references.FindShown(new FramePixels(2, 2, Flat(41)), 2));
			Assert.Equal(3, references.FindShown(new FramePixels(2, 2, Flat(85)), 1));
			Assert.Equal(-1, references.FindShown(new FramePixels(2, 1, Flat(41)), 2));
		}

		[Fact]
		public void References_TellWhetherAPictureHasOtherContent()
		{
			static byte[] Pixels(int others, byte other) =>
				Enumerable.Range(0, 200 * 3).Select(i => i / 3 < others ? other : (byte)(i % 3 == 0 ? 60 : 90)).ToArray();
			var references = new ExactFrameReferences(20, 10, new[] { new ReferenceFrame(0, Pixels(0, 0)) });
			Assert.False(references.HasOtherContent(new FramePixels(20, 10, Pixels(10, 255)), 0));
			Assert.True(references.HasOtherContent(new FramePixels(20, 10, Pixels(11, 255)), 0));
			Assert.False(references.HasOtherContent(new FramePixels(20, 10, Pixels(200, 60)), 0));
			Assert.False(references.HasOtherContent(new FramePixels(20, 10, Pixels(200, 255)), -1));
		}

		[Fact]
		public void References_TakeNoFrameForAPictureWithTheDecodersGrey()
		{
			static byte[] Pixels(int grey, byte other) =>
				Enumerable.Range(0, 32 * 3).Select(i => i / 3 < grey ? (byte)130 : other).ToArray();
			var references = new ExactFrameReferences(8, 4, new[] { new ReferenceFrame(0, Pixels(0, 16)), new ReferenceFrame(33, Pixels(0, 235)) });
			Assert.Equal(-1, references.FindShown(new FramePixels(8, 4, Pixels(32, 0)), 1));
			Assert.Equal(-1, references.FindShown(new FramePixels(8, 4, Pixels(5, 235)), 1));
			Assert.Equal(1, references.FindShown(new FramePixels(8, 4, Pixels(4, 235)), 1)); // An eighth can be a caption.
			Assert.Equal(0, references.FindShown(new FramePixels(8, 4, Pixels(0, 16)), 1));

			var greyVideo = new ExactFrameReferences(8, 4, new[] { new ReferenceFrame(0, Pixels(32, 0)) });
			Assert.Equal(0, greyVideo.FindShown(new FramePixels(8, 4, Pixels(32, 0)), 0));
		}

		[Fact]
		public void GoToTime_ShowsAndTakesMilliseconds()
		{
			Assert.Equal("00:12.345", GoToTimeHelper.FormatTime(12_345));
			Assert.Equal("00:12", GoToTimeHelper.FormatTime(12_000));
			Assert.Equal("01:02:03.007", GoToTimeHelper.FormatTime(3_723_007));
			foreach (long ms in new[] { 0L, 7L, 12_345L, 3_723_007L })
			{
				Assert.True(GoToTimeHelper.TryParseTimeMs(GoToTimeHelper.FormatTime(ms), out long parsed));
				Assert.Equal(ms, parsed);
			}
		}

		private static void CheckJump(MainForm form, IPlaybackBackend backend, long target, int expected, string what, Side side = Side.Top)
		{
			Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(target, null, form.ActiveMediaGenerationForTests)));
			using var picture = Snapshot(backend);
			int shown = ReadBars(picture, side);
			Assert.True(shown == expected, $"{what}: frame {shown} instead of {expected}");
		}

		private int FfmpegFrame(string clip, long timeMs)
		{
			var png = Path.Combine(_dir, $"r_{Guid.NewGuid():N}.png");
			Ffmpeg("-ss", (timeMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture), "-i", clip, "-frames:v", "1", png);
			using var picture = new Bitmap(png);
			return ReadBars(picture, Side.Top);
		}

		// The clips have 30000/1001 frames a second, and the number of a frame is its place among them, also when others are left out.
		private static long FrameTimeMs(string clip, int frame) => (long)Math.Floor(frame * 1001.0 / 30.0);

		private int SavedStillFrame(MainForm form, Size size, Side side = Side.Top)
		{
			form.SnapshotDirectoryForTests = Path.Combine(_dir, "stills");
			var path = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
			Assert.NotNull(path);
			using var picture = new Bitmap(path);
			Assert.Equal(size, picture.Size);
			return ReadBars(picture, side);
		}
	}
}
