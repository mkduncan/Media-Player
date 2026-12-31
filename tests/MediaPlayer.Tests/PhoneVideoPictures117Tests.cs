using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LibVLCSharp.Shared;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>
	/// A phone stores the picture as its sensor sees it, and writes beside it how to turn it. The screen, a saved still
	/// and a thumbnail must all show it turned, as FFmpeg does. The bars carry the number of the frame, and the grey
	/// strip below them tells top from bottom, so that no other turn and no other frame looks the same.
	/// </summary>
	[Collection("DiskDatabase")]
	[Trait("Category", "Pictures")]
	public sealed class PhoneVideoPictures117Tests : PausedVideoTests
	{
		private const string Picture = "geq=lum='if(gt(Y,H*0.7),70,if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16))':cb=128:cr=128";
		private const long JumpMs = 5_210;

		[Theory]
		[InlineData("-display_rotation 90")]
		[InlineData("-display_rotation 180")]
		[InlineData("-display_rotation 270")]
		public void PhoneVideo_IsUprightOnTheScreenAndInTheSavedStill(string turn)
		{
			var phone = MakePhoneVideo(turn);
			WithPausedVideo(phone, (form, backend) =>
			{
				form.SnapshotDirectoryForTests = Path.Combine(_dir, "stills");
				var wrong = new List<string>();
				foreach (var (rotation, filter) in new[]
				{
					(VideoRotation.Rotate0, "null"), (VideoRotation.Rotate90, "transpose=clock"),
					(VideoRotation.Rotate180, "hflip,vflip"), (VideoRotation.Rotate270, "transpose=cclock")
				})
				{
					if (rotation != VideoRotation.Rotate0) StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(rotation));
					Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: false, HasMedia: true }, 8_000));
					Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(JumpMs, null, form.ActiveMediaGenerationForTests)));
					Assert.True(form.IsPausedPictureAlignedForTests, $"{rotation}: no exact frame.");

					using var expected = FfmpegPicture(phone, JumpMs, filter);
					var path = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
					Assert.NotNull(path);
					using (var still = new Bitmap(path))
					{
						if (still.Size != expected.Size) wrong.Add($"{rotation}: the still has {still.Size} instead of {expected.Size}");
						if (Difference(still, new Rectangle(Point.Empty, still.Size), expected) is { } inStill) wrong.Add($"{rotation}: the still {inStill}");
					}
					string? onScreen = null;
					if (!WaitUntil(() =>
					{
						using var window = PrintVideo(form);
						onScreen = Difference(window, Fit(expected.Size, window.Size), expected);
						return onScreen == null;
					}, 2_000))
					{
						wrong.Add($"{rotation}: the screen {onScreen}");
					}
				}
				Assert.True(wrong.Count == 0, string.Join("\n", wrong));
			});
		}

		[Theory]
		[InlineData("-display_rotation 0", "1/1")]
		[InlineData("-display_rotation 90", "1/1")]
		[InlineData("-display_rotation 180", "1/1")]
		[InlineData("-display_rotation 270", "1/1")]
		[InlineData("-display_rotation 0", "2/1")]
		[InlineData("-display_rotation 90", "2/1")]
		public async Task Thumbnail_IsUprightAndKeepsTheShapeOfThePicture(string turn, string pixelShape)
		{
			var phone = MakePhoneVideo(turn, pixelShape);
			using var cache = new ThumbnailCache(Path.Combine(_dir, "thumbnails"));
			var info = new VideoFileInfo { FilePath = phone, Filename = Path.GetFileName(phone), Directory = _dir, DurationMs = DurationMs };
			var path = await cache.GetThumbnailPathAsync(info, CancellationToken.None);
			Assert.NotNull(path);
			int wide = pixelShape == "2/1" ? 2 : 1;
			foreach (var rotation in Enum.GetValues<VideoRotation>())
			{
				using var stored = new Bitmap(path);
				using var thumbnail = ThumbnailCache.CreateShownThumbnail(stored, rotation);
				Assert.Equal(new Size(Constants.ThumbnailWidth, Constants.ThumbnailHeight), thumbnail.Size);
				using var expected = FfmpegPicture(phone, 1_000, VideoOrientationTransform.ToFfmpegFilter(VideoOrientationTransform.FromUserRotation(rotation)) ?? "null");
				bool wideIsUpright = turn.EndsWith(" 90", StringComparison.Ordinal) != (rotation is VideoRotation.Rotate90 or VideoRotation.Rotate270);
				var shape = wideIsUpright ? new Size(expected.Width, expected.Height * wide) : new Size(expected.Width * wide, expected.Height);
				var picture = Fit(shape, thumbnail.Size);
				Assert.Null(Difference(thumbnail, picture, expected));
				for (int x = 0; x < picture.Left - 1; x++)
				{
					Assert.Equal(0, thumbnail.GetPixel(x, thumbnail.Height / 2).ToArgb() & 0xFFFFFF);
					Assert.Equal(0, thumbnail.GetPixel(thumbnail.Width - 1 - x, thumbnail.Height / 2).ToArgb() & 0xFFFFFF);
				}
				for (int y = 0; y < picture.Top - 1; y++)
				{
					Assert.Equal(0, thumbnail.GetPixel(thumbnail.Width / 2, y).ToArgb() & 0xFFFFFF);
					Assert.Equal(0, thumbnail.GetPixel(thumbnail.Width / 2, thumbnail.Height - 1 - y).ToArgb() & 0xFFFFFF);
				}
			}
		}

		/// <summary>The upper left corner is red, the upper right green and the lower left blue. The names say where the first row and column go.</summary>
		[Theory]
		[InlineData(VideoOrientation.TopLeft, "RG/BW")]
		[InlineData(VideoOrientation.TopRight, "GR/WB")]
		[InlineData(VideoOrientation.BottomLeft, "BW/RG")]
		[InlineData(VideoOrientation.BottomRight, "WB/GR")]
		[InlineData(VideoOrientation.LeftTop, "RB/GW")]
		[InlineData(VideoOrientation.RightTop, "BR/WG")]
		[InlineData(VideoOrientation.LeftBottom, "GW/RB")]
		[InlineData(VideoOrientation.RightBottom, "WG/BR")]
		public void Turn_PutsTheFirstRowAndColumnWhereTheNameSays(VideoOrientation orientation, string expected)
		{
			var colors = new Dictionary<int, char> { [Color.Red.ToArgb()] = 'R', [Color.Lime.ToArgb()] = 'G', [Color.Blue.ToArgb()] = 'B', [Color.White.ToArgb()] = 'W' };
			using var picture = new Bitmap(2, 2);
			picture.SetPixel(0, 0, Color.Red);
			picture.SetPixel(1, 0, Color.Lime);
			picture.SetPixel(0, 1, Color.Blue);
			picture.SetPixel(1, 1, Color.White);
			picture.RotateFlip(LibVlcPlaybackBackend.ToTurn(orientation));
			char At(int x, int y) => colors[picture.GetPixel(x, y).ToArgb()];
			Assert.Equal(expected, $"{At(0, 0)}{At(1, 0)}/{At(0, 1)}{At(1, 1)}");
		}

		private string MakePhoneVideo(string turn, string pixelShape = "1/1")
		{
			var plain = Path.Combine(_dir, "sensor.mp4");
			// VLC cuts a turned picture where the decoder's own picture is higher, which has a multiple of 16 or 32 rows.
			Ffmpeg("-f", "lavfi", "-i", $"color=c=black:s=160x128:r=30000/1001:d={DurationMs / 1000}", "-vf", $"{Picture},setsar={pixelShape}",
				"-c:v", "libx264", "-bf", "2", "-g", "120", "-pix_fmt", "yuv420p", plain);
			var phone = Path.Combine(_dir, "phone.mp4");
			Ffmpeg(turn.Split(' ').Concat(new[] { "-i", plain, "-c", "copy", phone }).ToArray());
			return phone;
		}

		/// <summary>FFmpeg turns the picture as the file says, before the filter.</summary>
		private Bitmap FfmpegPicture(string video, long timeMs, string filter)
		{
			var png = Path.Combine(_dir, $"expected_{Guid.NewGuid():N}.png");
			Ffmpeg("-ss", (timeMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture), "-i", video, "-frames:v", "1", "-vf", filter, png);
			using var picture = new Bitmap(png);
			return new Bitmap(picture);
		}

		private static Rectangle Fit(Size picture, Size area)
		{
			double scale = Math.Min((double)area.Width / picture.Width, (double)area.Height / picture.Height);
			int width = (int)Math.Round(picture.Width * scale);
			int height = (int)Math.Round(picture.Height * scale);
			return new Rectangle((area.Width - width) / 2, (area.Height - height) / 2, width, height);
		}

		/// <summary>Compares the middles of ten by ten fields, which lie inside the bars whichever way the picture is turned.</summary>
		private static string? Difference(Bitmap shown, Rectangle picture, Bitmap expected)
		{
			int wrong = 0;
			var rows = new List<string>();
			for (int row = 0; row < 10; row++)
			{
				var line = new char[10];
				for (int column = 0; column < 10; column++)
				{
					double x = (column + 0.5) / 10, y = (row + 0.5) / 10;
					int level = shown.GetPixel(picture.X + (int)(picture.Width * x), picture.Y + (int)(picture.Height * y)).G;
					int wanted = expected.GetPixel((int)(expected.Width * x), (int)(expected.Height * y)).G;
					if (Math.Abs(level - wanted) > 40) wrong++;
					line[column] = level > 160 ? '#' : level > 35 ? '+' : '.';
				}
				rows.Add(new string(line));
			}
			return wrong == 0 ? null : $"differs in {wrong} of 100 fields: {string.Join('/', rows)}";
		}

		/// <summary>What the video area of the window shows, also when other windows cover it.</summary>
		private static Bitmap PrintVideo(MainForm form)
		{
			var video = Descendants(form).Single(c => c.AccessibleName == UiStrings.Get("Control_Video"));
			var picture = new Bitmap(video.ClientSize.Width, video.ClientSize.Height);
			using var graphics = Graphics.FromImage(picture);
			var hdc = graphics.GetHdc();
			try { Assert.True(PrintWindow(video.Handle, hdc, 2)); }
			finally { graphics.ReleaseHdc(hdc); }
			return picture;
		}

		private static IEnumerable<Control> Descendants(Control parent) =>
			parent.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool PrintWindow(IntPtr window, IntPtr hdc, uint flags);
	}
}
