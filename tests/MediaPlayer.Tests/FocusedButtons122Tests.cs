using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>The real keyboard on the buttons of the window: a button is pressed with its own keys, and the arrows stay with the video.</summary>
	[Collection("DiskDatabase")]
	[Trait("Category", "Pictures")]
	public sealed class FocusedButtons122Tests : PausedVideoTests
	{
		private const int StartMs = 20_000;

		[Fact]
		public void EachFocusedButton_TakesSpaceAndEnter_AndLeavesTheArrowsToTheVideo()
		{
			var clips = Enumerable.Range(1, 3).Select(number => Path.Combine(_dir, $"Film {number}.mp4")).ToArray();
			Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=60", "-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-pix_fmt", "yuv420p", clips[0]);
			File.Copy(clips[0], clips[1]);
			File.Copy(clips[0], clips[2]);
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					form.SetPlaylistForTests(clips.Select(clip => new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = 60_000, FrameRate = 30 }).ToArray());
					form.ShowFfmpegMissingNotice();
					ScreenInput.BringToFront(form);
					Assert.True(WaitUntil(() => ScreenInput.IsForeground(form), 5_000), "The window did not come to the front.");

					var buttons = All(form).OfType<ButtonBase>().Where(button => button.Visible)
						.Select(button => (Name: button is TransportButton ? button.AccessibleName! : button.Text, Button: button)).ToList();
					Assert.Equal(
						new[] { "Dismiss", "Mute", "Next", "Play", "Previous", "Repeat", "Shuffle", "Stop" },
						buttons.Select(item => item.Name).Order(StringComparer.Ordinal));
					foreach (var (name, button) in buttons) CheckArrows(form, name, button);
					foreach (var (name, button) in buttons)
					{
						CheckPress(form, name, button, Keys.Space);
						// Its first press removed the notice together with its button.
						if (name != "Dismiss") CheckPress(form, name, button, Keys.Enter);
					}
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			}, TimeSpan.FromMinutes(6));
		}

		private static IEnumerable<Control> All(Control parent) => parent.Controls.Cast<Control>().SelectMany(control => All(control).Prepend(control));

		private static void CheckArrows(MainForm form, string name, ButtonBase button)
		{
			PauseSecondFilm(form);
			Focus(form, button);
			int volume = form.VolumeBarForTests.Value;
			PressAndExpect(Keys.Right, () => Shows(form, StartMs + 5_000));
			PressAndExpect(Keys.Left, () => Shows(form, StartMs));
			PressAndExpect(Keys.Down, () => form.VolumeBarForTests.Value == volume - 5);
			PressAndExpect(Keys.Up, () => form.VolumeBarForTests.Value == volume);

			void PressAndExpect(Keys key, Func<bool> happened)
			{
				ScreenInput.Press(key);
				Assert.True(WaitUntil(happened, 10_000), $"{key} on {name}: place {form.ReportedPlaybackTimeMsForTests} ms, volume {form.VolumeBarForTests.Value}.");
				Assert.Same(button, form.FocusedControlForTests);
			}
		}

		private static void CheckPress(MainForm form, string name, ButtonBase button, Keys key)
		{
			PauseSecondFilm(form);
			Focus(form, button);
			bool muted = form.IsMutedForTests;
			int presses = 0;
			EventHandler count = (_, _) => presses++;
			button.Click += count;
			ScreenInput.Press(key);
			bool Plays(int index) => form.CurrentIndexForTests == index && form.PlaybackBackendForTests is { IsPlaying: true };
			Func<bool> happened = name switch
			{
				"Previous" => () => Plays(0),
				"Next" => () => Plays(2),
				"Play" => () => Plays(1),
				"Stop" => () => form.PlaybackBackendForTests is { HasMedia: false },
				"Mute" => () => form.IsMutedForTests != muted,
				"Dismiss" => () => !form.IsFfmpegNoticeVisible,
				_ => () => presses == 1
			};
			Assert.True(WaitUntil(happened, 15_000), $"{key} on {name} did nothing (pressed {presses} times).");
			Pump(300);
			button.Click -= count;
			Assert.Equal((name, 1), (name, presses));
			// The key has no second meaning beside the button's own.
			if (name is not ("Previous" or "Next" or "Play" or "Stop")) Assert.False(form.PlaybackBackendForTests!.IsPlaying, $"{key} on {name} also started the film.");
		}

		private static void PauseSecondFilm(MainForm form)
		{
			if (form.CurrentIndexForTests != 1 || form.PlaybackBackendForTests is not { HasMedia: true })
			{
				StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1, allowResume: false));
				Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 100, Length: > 0 }, 15_000), "The film does not play.");
			}
			if (form.PlaybackBackendForTests!.IsPlaying)
			{
				StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
				Assert.True(WaitUntil(() => !form.PlaybackBackendForTests!.IsPlaying, 5_000));
			}
			StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(StartMs, null, form.ActiveMediaGenerationForTests), TimeSpan.FromSeconds(60));
			Assert.True(WaitUntil(() => Shows(form, StartMs), 10_000), $"The film is at {form.ReportedPlaybackTimeMsForTests} ms.");
		}

		private static void Focus(MainForm form, Control control)
		{
			control.Focus();
			Application.DoEvents();
			Assert.Same(control, form.FocusedControlForTests);
		}

		private static bool Shows(MainForm form, long ms) => Math.Abs(form.ReportedPlaybackTimeMsForTests - ms) <= 300;
	}
}
