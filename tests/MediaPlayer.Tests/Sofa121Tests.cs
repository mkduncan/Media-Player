using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>The mouse on the video and the full screen, with the real LibVLC, the real pointer and the pixels of the screen.</summary>
	[Collection("DiskDatabase")]
	public sealed class Sofa121Tests(ITestOutputHelper output) : PausedVideoTests
	{
		private const string FilmColor = "0x30B060";

		private string MakeFilm(string size = "640x360", int seconds = 60)
		{
			var clip = Path.Combine(_dir, $"film_{size}.mp4");
			Ffmpeg("-f", "lavfi", "-i", $"color=c={FilmColor}:s={size}:r=30:d={seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", clip);
			return clip;
		}

		private void WithFilm(string clip, Action<MainForm, IPlaybackBackend> check, TimeSpan? timeout = null)
		{
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = 60_000, FrameRate = 30 } });
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 100 }, 15_000), "The film does not play.");
					ScreenInput.BringToFront(form);
					Assert.True(WaitUntil(() => ScreenInput.IsForeground(form), 5_000), "The window did not come to the front.");
					check(form, form.PlaybackBackendForTests!);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			}, timeout ?? TimeSpan.FromMinutes(4));
		}

		private static Point OnVideo(MainForm form)
		{
			var area = Rectangle.Intersect(form.VideoViewForTests.RectangleToScreen(form.VideoViewForTests.ClientRectangle), Screen.PrimaryScreen!.WorkingArea);
			return new Point(area.Left + area.Width / 2, area.Top + area.Height / 2);
		}

		private static bool IsFilm(Color c) => Math.Abs(c.R - 0x30) < 24 && Math.Abs(c.G - 0xB0) < 24 && Math.Abs(c.B - 0x60) < 24;

		private void RestartEngine(MainForm form)
		{
			int before = form.EngineReinitCountForTests;
			StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(VideoRotation.Rotate180), TimeSpan.FromSeconds(30));
			Assert.Equal(before + 1, form.EngineReinitCountForTests);
			Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 0 }, 15_000), "The film does not play after the restart.");
			Pump(500);
		}

		[Fact]
		public void DoubleClickAndWheel_WorkOnTheVideo_AlsoAfterAnEngineRestart()
		{
			WithFilm(MakeFilm(), (form, _) =>
			{
				foreach (bool restarted in new[] { false, true })
				{
					if (restarted) RestartEngine(form);
					int changed = 0;
					for (int i = 0; i < 10; i++)
					{
						bool before = form.IsFullscreenForTests;
						ScreenInput.MoveTo(OnVideo(form));
						Pump(50);
						ScreenInput.DoubleClick();
						if (WaitUntil(() => form.IsFullscreenForTests != before, 3_000)) changed++;
						Pump(ScreenInput.DoubleClickMs + 150);
						Assert.Equal(!before, form.IsFullscreenForTests);
					}
					output.WriteLine($"SOFA_DOUBLE_CLICKS restarted={restarted} changed={changed}/10");
					Assert.Equal(10, changed);
					Assert.False(form.IsFullscreenForTests);

					form.VolumeBarForTests.Value = 50;
					ScreenInput.MoveTo(OnVideo(form));
					Pump(50);
					for (int i = 0; i < 5; i++) ScreenInput.Wheel(120);
					Assert.True(WaitUntil(() => form.VolumeForTests == 75, 3_000), $"The volume is {form.VolumeForTests}.");
					// A touchpad sends parts of a step.
					for (int i = 0; i < 20; i++) ScreenInput.Wheel(-30);
					Assert.True(WaitUntil(() => form.VolumeForTests == 50, 3_000), $"The volume is {form.VolumeForTests}.");
					Pump(100);
					Assert.Equal(50, form.VolumeForTests);
					Assert.Equal(50, ((LibVlcPlaybackBackend)form.PlaybackBackendForTests!).SentVolume);

					// One click does nothing, and neither do two on the seek bar.
					ScreenInput.Click();
					Pump(ScreenInput.DoubleClickMs + 150);
					Assert.False(form.IsFullscreenForTests);
					Assert.True(form.PlaybackBackendForTests!.IsPlaying);
					var seekBar = form.SeekBarForTests;
					ScreenInput.MoveTo(seekBar.PointToScreen(new Point(seekBar.Width / 4, seekBar.Height / 2)));
					Pump(50);
					ScreenInput.DoubleClick();
					Pump(ScreenInput.DoubleClickMs + 150);
					Assert.False(form.IsFullscreenForTests);
				}
			});
		}

		[Fact]
		public void RightClickAndShiftF10_OpenTheVideoMenu()
		{
			WithFilm(MakeFilm(), (form, backend) =>
			{
				var menu = form.VideoMenuForTests;
				ScreenInput.MoveTo(OnVideo(form));
				Pump(50);
				ScreenInput.RightClick();
				Assert.True(WaitUntil(() => menu.Visible, 3_000), "The right click opened no menu.");
				Assert.Equal(new[] { "Pause", "Previous", "Next", "", "Audio Track", "Subtitles", "Aspect Ratio", "", "Full screen" }, menu.Items.Cast<ToolStripItem>().Select(item => item.Text ?? ""));
				ScreenInput.Press(Keys.Escape);
				Assert.True(WaitUntil(() => !menu.Visible, 3_000));

				// The keyboard starts on the first item: Enter pauses.
				ScreenInput.Press(Keys.ShiftKey, Keys.F10);
				Assert.True(WaitUntil(() => menu.Visible, 3_000), "Shift+F10 opened no menu.");
				Assert.True(WaitUntil(() => menu.Items[0].Selected, 2_000));
				ScreenInput.Press(Keys.Enter);
				Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000), "The item did not pause.");
				Assert.False(menu.Visible);

				ScreenInput.Press(Keys.Apps);
				Assert.True(WaitUntil(() => menu.Visible, 3_000), "The menu key opened no menu.");
				Assert.Equal("Play", menu.Items[0].Text);
				for (int i = 0; i < 5; i++) ScreenInput.Press(Keys.Down);
				ScreenInput.Press(Keys.Right);
				var ratio = (ToolStripMenuItem)menu.Items[6];
				Assert.True(WaitUntil(() => ratio.DropDown.Visible, 3_000), $"Selected: {menu.Items.Cast<ToolStripItem>().FirstOrDefault(item => item.Selected)?.Text}");
				Assert.Contains("Crop: 16:9", ratio.DropDownItems.Cast<ToolStripItem>().Select(item => item.Text));
				ScreenInput.Press(Keys.Down);
				ScreenInput.Press(Keys.Enter);
				Assert.True(WaitUntil(() => backend.AspectRatio is { Length: > 0 }, 3_000), "Stretch to fill was not chosen.");
			});
		}

		[Fact]
		public void Pointer_GoesAwayWhileTheFilmPlays_AndComesBackWithTheMouse()
		{
			WithFilm(MakeFilm(), (form, _) =>
			{
				ScreenInput.MoveTo(OnVideo(form));
				Pump(200);
				var arrow = ScreenInput.ShownCursor();
				Assert.Equal(Cursors.Default.Handle, arrow);
				Assert.True(WaitUntil(() => ScreenInput.ShownCursor() != arrow, 6_000), "The pointer is still there.");
				Assert.True(form.IsPointerHiddenForTests);
				var place = OnVideo(form);
				ScreenInput.MoveTo(new Point(place.X + 20, place.Y));
				Assert.True(WaitUntil(() => ScreenInput.ShownCursor() == arrow, 2_000), "The pointer did not come back.");
			});
		}

		[Fact]
		public void FullScreen_IsFull_AndTheControlsLieOnThePicture()
		{
			var screen = Screen.PrimaryScreen!.Bounds;
			WithFilm(MakeFilm($"{screen.Width / 2 / 2 * 2}x{screen.Height / 2 / 2 * 2}"), (form, backend) =>
			{
				ScreenInput.Press(Keys.F11);
				Assert.True(WaitUntil(() => form.IsFullscreenForTests, 3_000));
				var video = form.VideoViewForTests;
				Assert.Equal(screen, video.RectangleToScreen(video.ClientRectangle));

				var clock = Stopwatch.StartNew();
				ScreenInput.MoveTo(new Point(screen.Left + screen.Width / 2, screen.Top + screen.Height / 2));
				Pump(400);
				Assert.True(form.IsControlBarVisibleForTests);
				Assert.Equal(screen, video.RectangleToScreen(video.ClientRectangle));
				// Beside the picture of the time, the bar has its own color.
				var onBar = ScreenInput.PixelAt(screen.Left + 3, screen.Bottom - 3);
				Assert.False(IsFilm(onBar), $"The bar is not on the picture: {onBar}.");
				Assert.True(IsFilm(ScreenInput.PixelAt(screen.Left + 3, screen.Top + 3)));

				Assert.True(WaitUntil(() => IsFilm(ScreenInput.PixelAt(screen.Left + 3, screen.Bottom - 3)), 6_000), "The bar did not go away.");
				output.WriteLine($"SOFA_FULL_SCREEN {screen.Width}x{screen.Height}: the bar was gone after {clock.ElapsedMilliseconds} ms");
				Assert.False(form.IsControlBarVisibleForTests);
				for (int i = 0; i < 20; i++)
				{
					int y = screen.Top + (screen.Height - 1) * i / 19;
					Assert.True(IsFilm(ScreenInput.PixelAt(screen.Left + screen.Width / 2, y)), $"No film at {y}.");
				}

				// A message appears for two seconds.
				ScreenInput.Press(Keys.Down);
				Assert.True(WaitUntil(() => form.PictureMessageForTests != null, 2_000));
				Pump(150);
				Assert.Equal($"Volume {form.VolumeForTests}%", form.PictureMessageForTests);
				var message = form.PictureMessageBoundsForTests;
				Assert.False(IsFilm(ScreenInput.PixelAt(message.Left + 4, message.Top + 4)), "The message is not on the screen.");
				Assert.True(WaitUntil(() => IsFilm(ScreenInput.PixelAt(message.Left + 4, message.Top + 4)), 4_000), "The message did not go away.");
			});
		}

		[Fact]
		public void FiftyChangesOfFullScreen_LeaveThePictureAndTheFocus()
		{
			WithFilm(MakeFilm(seconds: 120), (form, _) =>
			{
				form.PlayPauseButtonForTests.Focus();
				int black = 0, lost = 0;
				var slowest = 0L;
				for (int i = 0; i < 50; i++)
				{
					bool before = form.IsFullscreenForTests;
					ScreenInput.Press(Keys.F11);
					Assert.True(WaitUntil(() => form.IsFullscreenForTests != before, 3_000), $"Change {i + 1} did not happen.");
					var clock = Stopwatch.StartNew();
					var place = OnVideo(form);
					bool shown = WaitUntil(() => IsFilm(ScreenInput.PixelAt(place.X, place.Y)), 3_000);
					slowest = Math.Max(slowest, clock.ElapsedMilliseconds);
					if (!shown) black++;
					var focused = form.FocusedControlForTests;
					if (!form.ContainsFocus || focused is not { Visible: true, Focused: true }) lost++;
					if (!before != ReferenceEquals(focused, form.VideoViewForTests)) lost++;
				}
				output.WriteLine($"SOFA_FIFTY_CHANGES black={black} lost_focus={lost} slowest_picture_ms={slowest}");
				Assert.Equal(0, black);
				Assert.Equal(0, lost);
				Assert.True(form.PlaybackBackendForTests!.IsPlaying);
			});
		}
	}
}
