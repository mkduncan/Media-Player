using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>Size, color and background of text subtitles, in the real LibVLC and on the screen.</summary>
	[Collection("DiskDatabase")]
	public sealed class SubtitleLook121Tests(ITestOutputHelper output) : PausedVideoTests
	{
		/// <summary>The lower half of the picture. A message can be in the upper one.</summary>
		private static Bitmap CaptureVideo(MainForm form)
		{
			var area = form.VideoViewForTests.RectangleToScreen(form.VideoViewForTests.ClientRectangle);
			area = new Rectangle(area.Left, area.Top + area.Height / 2, area.Width, area.Height / 2);
			var picture = new Bitmap(area.Width, area.Height);
			using var g = Graphics.FromImage(picture);
			g.CopyFromScreen(area.Location, Point.Empty, area.Size);
			return picture;
		}

		/// <summary>The rows in which at least three pixels are like that.</summary>
		private static int HeightOf(Bitmap picture, Func<Color, bool> isLike)
		{
			var rows = Enumerable.Range(0, picture.Height).Where(y => Enumerable.Range(0, picture.Width / 2).Count(x => isLike(picture.GetPixel(x * 2, y))) >= 3).ToList();
			return rows.Count == 0 ? 0 : rows[^1] - rows[0] + 1;
		}

		private static bool IsWhite(Color c) => c.R > 200 && c.G > 200 && c.B > 200;
		private static bool IsYellow(Color c) => c.R > 200 && c.G > 200 && c.B < 90;
		private static bool IsBlack(Color c) => c.R < 16 && c.G < 16 && c.B < 16;

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void TheText_IsTwiceAsHighAt200Percent_AndThePlaceIsKept()
		{
			var film = Path.Combine(_dir, "film.mp4");
			// Blue, so that neither the text nor what is behind it is a part of the picture.
			Ffmpeg("-f", "lavfi", "-i", "color=c=0x2040A0:s=1280x720:r=30:d=120", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", film);
			File.WriteAllText(Path.ChangeExtension(film, ".srt"), "1\n00:00:00,000 --> 00:02:00,000\nHHHHHHHH\n");
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = film, Filename = "film.mp4", Directory = _dir, DurationMs = 120_000, FrameRate = 30 } });
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 100 }, 15_000));
					ScreenInput.BringToFront(form);
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.F));
					Assert.True(form.IsFullscreenForTests);
					ScreenInput.MoveTo(new Point(5, 5));
					Assert.True(WaitUntil(() => !form.IsControlBarVisibleForTests, 10_000), "The controls did not go away.");

					int Show(SubtitleLook look, Func<Color, bool> isText)
					{
						int restarts = form.EngineReinitCountForTests;
						long placeMs = form.PlaybackBackendForTests!.Time;
						var since = System.Diagnostics.Stopwatch.StartNew();
						form.SetSubtitleLookForTests(look);
						if (look != form.RunningSubtitleLookForTests)
						{
							Assert.True(WaitUntil(() => form.EngineReinitCountForTests == restarts + 1, 15_000), "The engine did not start again.");
							Assert.Equal(look, form.RunningSubtitleLookForTests);
							Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 0 }, 15_000), "The film does not play on.");
							long moved = form.PlaybackBackendForTests!.Time - placeMs;
							output.WriteLine($"SUBTITLE_PLACE moved_ms={moved} within_ms={since.ElapsedMilliseconds}");
							Assert.InRange(moved, -1_000, since.ElapsedMilliseconds + 1_000);
						}
						int height = 0;
						Assert.True(WaitUntil(() =>
						{
							using var picture = CaptureVideo(form);
							height = HeightOf(picture, isText);
							return height > 0;
						}, 10_000), $"No text like that: {look}");
						Pump(500);
						using (var picture = CaptureVideo(form)) height = HeightOf(picture, isText);
						return height;
					}

					form.PlaybackBackendForTests!.Time = 30_000;
					Pump(500);
					var usual = new SubtitleLook();
					int at100 = Show(usual, IsWhite);
					int at200 = Show(usual with { SizePercent = 200 }, IsWhite);
					int at50 = Show(usual with { SizePercent = 50 }, IsWhite);
					int at300 = Show(usual with { SizePercent = 300 }, IsWhite);
					output.WriteLine($"SUBTITLE_HEIGHT screen={form.VideoViewForTests.Height} at50={at50} at100={at100} at200={at200} at300={at300} ratio200={at200 / (double)at100:0.000}");
					Assert.InRange(at200 / (double)at100, 1.9, 2.1);
					Assert.InRange(at300 / (double)at100, 2.8, 3.2);
					Assert.InRange(at50 / (double)at100, 0.4, 0.6);

					// The letters are yellow, and a black box higher than they are is behind them.
					int yellow = Show(usual with { Color = SubtitleColor.Yellow, Background = SubtitleBackground.Black }, IsYellow);
					Assert.InRange(yellow, at100 - 2, at100 + 2);
					using (var picture = CaptureVideo(form))
					{
						Assert.Equal(0, HeightOf(picture, IsWhite));
						int box = HeightOf(picture, IsBlack);
						Assert.True(box > yellow, $"box {box}, text {yellow}");
					}
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			}, TimeSpan.FromMinutes(4));
		}

		[Fact]
		public void TheSavedLook_IsTheOneThatVlcStartsWith()
		{
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			var look = new SubtitleLook { SizePercent = 200, Color = SubtitleColor.Yellow, Background = SubtitleBackground.Black };
			new UserSettings { Subtitles = look }.Save();
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					Assert.Equal((look, 0), (form.RunningSubtitleLookForTests, form.EngineReinitCountForTests));
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		[Fact]
		public void TheLook_IsSaved_AndWrongValuesArePutRight()
		{
			var look = new SubtitleLook { SizePercent = 180, Color = SubtitleColor.Cyan, Background = SubtitleBackground.HalfTransparent };
			var loaded = JsonSerializer.Deserialize<UserSettings>(JsonSerializer.Serialize(new UserSettings { Subtitles = look }))!;
			Assert.Equal(look, loaded.Subtitles);
			Assert.Equal(new SubtitleLook(), JsonSerializer.Deserialize<UserSettings>("{}")!.Subtitles);
			Assert.Equal(new SubtitleLook { SizePercent = 300 }, new SubtitleLook { SizePercent = 5_000, Color = (SubtitleColor)99, Background = (SubtitleBackground)(-1) }.Sanitized());
			Assert.Equal(50, new SubtitleLook { SizePercent = 0 }.Sanitized().SizePercent);
			Assert.Equal(new[] { "--sub-text-scale=180", "--freetype-color=65535", "--freetype-background-color=0", "--freetype-background-opacity=128" }, look.ToVlcArguments());
		}

		[Fact]
		public void TheDialog_ChangesTheLook_AndSaysWhichSubtitlesDoNotFollow() => StaTestHelper.Run(() =>
		{
			var changes = new List<SubtitleLook>();
			using var dialog = new PictureAndSoundForm(new(), new(), Array.Empty<EqualizerPresetInfo>(), ThemeManager.GetThemeColors(UITheme.ModernDark), _ => { }, _ => { },
				new SubtitleLook { SizePercent = 150, Color = SubtitleColor.Green }, changes.Add);
			dialog.Show();
			Assert.Equal((15, 2, 0), (dialog.SubtitleSizeBarForTests.Value, dialog.SubtitleColorComboForTests.SelectedIndex, dialog.SubtitleBackgroundComboForTests.SelectedIndex));
			dialog.SubtitleSizeBarForTests.Value = 30;
			dialog.SubtitleColorComboForTests.SelectedItem = UiStrings.Get("SubtitleColor_Yellow");
			dialog.SubtitleBackgroundComboForTests.SelectedItem = UiStrings.Get("SubtitleBackground_Black");
			Assert.Equal(new SubtitleLook { SizePercent = 300, Color = SubtitleColor.Yellow, Background = SubtitleBackground.Black }, changes[^1]);
			Assert.Equal(3, changes.Count);
			Assert.All(new Control[] { dialog.SubtitleSizeBarForTests, dialog.SubtitleColorComboForTests, dialog.SubtitleBackgroundComboForTests }, control =>
			{
				Assert.True(control.TabStop);
				Assert.Contains("ASS", control.AccessibleDescription, StringComparison.Ordinal);
				Assert.Contains("DVD", control.AccessibleDescription, StringComparison.Ordinal);
			});
			dialog.ResetAll();
			Assert.Equal(new SubtitleLook(), changes[^1]);
		});
	}
}
