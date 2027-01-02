using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>The mouse on the video and the full screen, with the real LibVLC, the real pointer and the pixels of the screen.</summary>
	[Collection("DiskDatabase")]
	[Trait("Category", "Pictures")]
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

		/// <summary>The film, or the black beside it on a wide screen.</summary>
		private static bool IsPicture(Color c) => IsFilm(c) || c.R + c.G + c.B < 30;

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
						Assert.True(form.IsFullscreenForTests != before,
							$"restarted={restarted} click={i} changed={changed} wasFullscreen={before} front={ScreenInput.IsForeground(form)} under the pointer: {ScreenInput.DescribeWindowAt(OnVideo(form))}");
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
					var onSeekBar = seekBar.PointToScreen(new Point(seekBar.Width / 4, seekBar.Height / 2));
					Assert.True(ScreenInput.IsOver(form, onSeekBar), $"Over the seek bar at {onSeekBar} of {form.Bounds}: {ScreenInput.DescribeWindowAt(onSeekBar)}");
					ScreenInput.MoveTo(onSeekBar);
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
				Assert.Equal(new[] { "Pause", "Previous", "Next", "Stop After", "", "Audio Track", "Sound Device", "Subtitles", "Aspect Ratio", "", "Full screen" }, menu.Items.Cast<ToolStripItem>().Select(item => item.Text ?? ""));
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
				for (int i = 0; i < 7; i++) ScreenInput.Press(Keys.Down);
				ScreenInput.Press(Keys.Right);
				var ratio = (ToolStripMenuItem)menu.Items[8];
				Assert.True(WaitUntil(() => ratio.DropDown.Visible, 3_000), $"Selected: {menu.Items.Cast<ToolStripItem>().FirstOrDefault(item => item.Selected)?.Text}");
				Assert.Contains("Crop: 16:9", ratio.DropDownItems.Cast<ToolStripItem>().Select(item => item.Text));
				ScreenInput.Press(Keys.Down);
				ScreenInput.Press(Keys.Enter);
				Assert.True(WaitUntil(() => backend.AspectRatio is { Length: > 0 }, 3_000), "Stretch to fill was not chosen.");

				// Mute has a menu of its own, and only that one opens: its second item is "Muted".
				form.ControlBarForTests.Controls[0].Controls.Cast<Control>().Single(control => control.AccessibleName == "Mute").Focus();
				ScreenInput.Press(Keys.ShiftKey, Keys.F10);
				Pump(700);
				Assert.False(menu.Visible);
				ScreenInput.Press(Keys.Down);
				ScreenInput.Press(Keys.Down);
				ScreenInput.Press(Keys.Enter);
				Assert.True(WaitUntil(() => form.IsMutedForTests, 3_000), "The menu of Mute did not open.");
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

				// It stays while the film is paused, and goes away again when it plays.
				ScreenInput.Press(Keys.Space);
				Assert.True(WaitUntil(() => !form.PlaybackBackendForTests!.IsPlaying, 5_000));
				Pump(MainForm.PointerRestMs + 1_000);
				Assert.Equal(arrow, ScreenInput.ShownCursor());
				ScreenInput.Press(Keys.Space);
				Assert.True(WaitUntil(() => ScreenInput.ShownCursor() != arrow, 6_000), "The pointer stays after the pause.");
				ScreenInput.Press(Keys.Space);
				Assert.True(WaitUntil(() => ScreenInput.ShownCursor() == arrow, 5_000), "The pointer did not come back with the pause.");
			});
		}

		/// <summary>
		/// The first screen is the one of the computer. The wide one is a part of it with the shape 21:9, to which Windows
		/// is told to maximize the window, because no computer of the CI has such a screen.
		/// </summary>
		[Theory]
		[InlineData(false, 100)]
		[InlineData(false, 150)]
		[InlineData(true, 100)]
		[InlineData(true, 150)]
		public void FullScreen_IsFull_AndTheControlsLieOnThePicture(bool isWide, int textSize)
		{
			var screen = Screen.PrimaryScreen!.Bounds;
			if (isWide) screen = new Rectangle(screen.Left, screen.Top, screen.Width, screen.Width * 9 / 21);
			WithFilm(MakeFilm(isWide ? "640x360" : $"{screen.Width / 4 * 2}x{screen.Height / 4 * 2}"), (form, backend) =>
			{
				if (isWide)
				{
					// On a small screen this part of it is lower than the window may be.
					form.MinimumSize = Size.Empty;
					typeof(Form).GetProperty("MaximizedBounds", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, screen);
				}
				form.SetTextSizePercentForTests(textSize);
				var middle = new Point(screen.Left + screen.Width / 2, screen.Top + screen.Height / 2);
				ScreenInput.Press(Keys.F11);
				Assert.True(WaitUntil(() => form.IsFullscreenForTests, 3_000));
				var video = form.VideoViewForTests;
				Assert.Equal(screen, video.RectangleToScreen(video.ClientRectangle));
				var bar = form.ControlBarForTests;
				Assert.Equal(screen.Bottom, bar.RectangleToScreen(bar.ClientRectangle).Bottom);
				Assert.Equal(screen.Width, bar.Width);

				ScreenInput.MoveTo(new Point(middle.X + 50, middle.Y));
				Pump(150);
				ScreenInput.MoveTo(middle);
				var clock = Stopwatch.StartNew();
				Pump(400);
				Assert.True(form.IsControlBarVisibleForTests);
				Assert.Equal(screen, video.RectangleToScreen(video.ClientRectangle));
				var onBar = ScreenInput.PixelAt(middle.X, screen.Bottom - 3);
				Assert.False(IsFilm(onBar), $"The bar is not on the picture: {onBar}.");
				Assert.True(IsFilm(ScreenInput.PixelAt(middle.X, screen.Top + 3)));

				Assert.True(WaitUntil(() => IsFilm(ScreenInput.PixelAt(middle.X, screen.Bottom - 3)), 6_000), "The bar did not go away.");
				long goneAfter = clock.ElapsedMilliseconds;
				Assert.False(form.IsControlBarVisibleForTests);
				int filmRows = ScreenInput.Column(middle.X, screen.Top, screen.Height).Count(IsFilm);
				output.WriteLine($"SOFA_FULL_SCREEN screen={screen.Width}x{screen.Height} wide={isWide} text={textSize}% bar_gone_after_ms={goneAfter} film_height={filmRows}");
				Assert.InRange(goneAfter, 2_500, 3_500);
				Assert.Equal(screen.Height, filmRows);

				// A message appears for two seconds.
				ScreenInput.Press(Keys.Down);
				Assert.True(WaitUntil(() => form.PictureMessageForTests != null, 2_000), "The arrow key gave no message.");
				Pump(150);
				Assert.Equal($"Volume {form.VolumeForTests}%", form.PictureMessageForTests);
				Assert.Equal(screen, video.RectangleToScreen(video.ClientRectangle));
				var message = form.PictureMessageBoundsForTests;
				Assert.True(screen.Contains(message));
				Assert.False(IsPicture(ScreenInput.PixelAt(message.Left + 4, message.Top + 4)), "The message is not on the screen.");
				clock.Restart();
				Assert.True(WaitUntil(() => IsPicture(ScreenInput.PixelAt(message.Left + 4, message.Top + 4)), 4_000), "The message did not go away.");
				Assert.InRange(clock.ElapsedMilliseconds, 1_400, 2_400);

				ScreenInput.Press(Keys.Escape);
				Assert.True(WaitUntil(() => !form.IsFullscreenForTests, 3_000));
				Assert.True(form.IsControlBarVisibleForTests);
				Assert.True(video.Parent!.RectangleToScreen(video.Parent.ClientRectangle).Bottom <= bar.RectangleToScreen(bar.ClientRectangle).Top, "The bar lies on the picture in the window.");
			});
		}

		[Fact]
		public void Keyboard_ShowsTheControlsAndKeepsThem_TheMouseDoesNot()
		{
			WithFilm(MakeFilm(), (form, backend) =>
			{
				ScreenInput.Press(Keys.F11);
				Assert.True(WaitUntil(() => form.IsFullscreenForTests, 3_000));
				Assert.Same(form.VideoViewForTests, form.FocusedControlForTests);
				Assert.True(WaitUntil(() => !form.IsControlBarVisibleForTests, 6_000), "The bar did not go away.");

				ScreenInput.Press(Keys.Tab);
				Assert.True(WaitUntil(() => form.IsControlBarVisibleForTests && form.ControlBarForTests.Contains(form.FocusedControlForTests), 2_000), "Tab did not come to the controls.");
				Pump(MainForm.PointerRestMs + 1_500);
				Assert.True(form.IsControlBarVisibleForTests, "The bar went away under the focus.");

				var visited = new List<Control?> { form.FocusedControlForTests };
				while (visited.Count < 20 && !ReferenceEquals(visited[^1], form.VideoViewForTests))
				{
					ScreenInput.Press(Keys.Tab);
					Pump(60);
					Assert.True(form.IsControlBarVisibleForTests);
					Assert.True(form.ContainsFocus);
					visited.Add(form.FocusedControlForTests);
				}
				Assert.Same(form.VideoViewForTests, visited[^1]);
				Assert.Contains(form.PlayPauseButtonForTests, visited);
				Assert.Contains(form.SeekBarForTests, visited);
				Assert.Contains(form.VolumeBarForTests, visited);
				Assert.Equal(visited.Count, visited.Distinct().Count());
				Assert.True(WaitUntil(() => !form.IsControlBarVisibleForTests, 6_000), "The bar stayed without the focus.");
				ScreenInput.Press(Keys.ShiftKey, Keys.Tab);
				Assert.True(WaitUntil(() => form.IsControlBarVisibleForTests && ReferenceEquals(form.FocusedControlForTests, visited[^2]), 2_000), "Shift+Tab did not come to the last control.");
				for (int i = visited.Count - 2; i >= 0; i--)
				{
					Assert.Same(visited[i], form.FocusedControlForTests);
					ScreenInput.Press(Keys.ShiftKey, Keys.Tab);
					Pump(60);
				}
				Assert.Same(form.VideoViewForTests, form.FocusedControlForTests);

				// A click on a button of the bar leaves no focus that would keep it.
				var place = OnVideo(form);
				ScreenInput.MoveTo(place);
				Pump(100);
				ScreenInput.MoveTo(new Point(place.X + 5, place.Y));
				Assert.True(WaitUntil(() => form.IsControlBarVisibleForTests, 2_000));
				var button = form.PlayPauseButtonForTests;
				ScreenInput.MoveTo(button.PointToScreen(new Point(button.Width / 2, button.Height / 2)));
				Pump(100);
				ScreenInput.Click();
				Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000), "The click on the button did not pause.");
				Assert.True(WaitUntil(() => !form.IsControlBarVisibleForTests, 6_000), "The click keeps the bar.");
				Assert.Same(form.VideoViewForTests, form.FocusedControlForTests);
			});
		}

		[Theory]
		[InlineData(true, 5)]
		[InlineData(false, 15)]
		public void TheControls_StayForAScreenReader_AndWhereMessagesStayLonger(bool screenReader, int messageSeconds)
		{
			using var assistance = AssistiveTechnology.OverrideForTests(screenReader, messageSeconds);
			WithFilm(MakeFilm(), (form, _) =>
			{
				ScreenInput.Press(Keys.F11);
				Assert.True(WaitUntil(() => form.IsFullscreenForTests, 3_000));
				ScreenInput.Press(Keys.Up);
				Assert.True(WaitUntil(() => form.PictureMessageForTests != null, 2_000));
				Pump(MainForm.PointerRestMs * 2);
				Assert.True(form.IsControlBarVisibleForTests);
				Assert.Equal(messageSeconds > 5, form.PictureMessageForTests != null);
			});
		}

		[Fact]
		public void AnOpenMenu_KeepsTheControls()
		{
			WithFilm(MakeFilm(), (form, _) =>
			{
				ScreenInput.Press(Keys.F11);
				Assert.True(WaitUntil(() => form.IsFullscreenForTests, 3_000));
				ScreenInput.Press(Keys.ShiftKey, Keys.F10);
				Assert.True(WaitUntil(() => form.VideoMenuForTests.Visible, 3_000));
				Pump(MainForm.PointerRestMs + 1_500);
				Assert.True(form.VideoMenuForTests.Visible);
				Assert.True(form.IsControlBarVisibleForTests);
				ScreenInput.Press(Keys.Escape);
				Assert.True(WaitUntil(() => !form.VideoMenuForTests.Visible, 3_000));
				Assert.True(form.IsFullscreenForTests);
				Assert.True(WaitUntil(() => !form.IsControlBarVisibleForTests, 6_000));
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
