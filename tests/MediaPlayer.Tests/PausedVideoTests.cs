using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>A clip made by FFmpeg, open in the real program and paused in the real LibVLC.</summary>
	public abstract class PausedVideoTests : IDisposable
	{
		protected const int DurationMs = 16_000;

		private protected const string NumberBars = "geq=lum='if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16)':cb=128:cr=128";

		private protected readonly string _dir = Path.Combine(Path.GetTempPath(), $"mp_exact_{Guid.NewGuid():N}");

		protected PausedVideoTests() => Directory.CreateDirectory(Path.Combine(_dir, "data"));

		public void Dispose()
		{
			try { Directory.Delete(_dir, true); } catch (IOException) { }
			GC.SuppressFinalize(this);
		}

		private protected void WithPausedVideo(string clip, Action<MainForm, IPlaybackBackend> check)
		{
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = DurationMs, FrameRate = 30 }
					});
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					var backend = form.PlaybackBackendForTests!;
					backend.Volume = 0;
					Assert.True(WaitUntil(() => backend.IsPlaying && backend.Length > 0 && backend.Time > 100, 15_000));
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000));
					check(form, backend);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		private protected static Bitmap Snapshot(IPlaybackBackend backend)
		{
			var png = Path.Combine(Path.GetTempPath(), $"mp_exact_{Guid.NewGuid():N}.png");
			try
			{
				Pump(120);
				bool written = false;
				// VLC sometimes drops the request without an error.
				for (int attempt = 0; attempt < 3 && !written; attempt++)
				{
					Assert.True(backend.TakeSnapshot(png, 0, 0));
					written = WaitUntil(() => IsComplete(png), 2_000);
				}
				Assert.True(written, "VLC wrote no picture.");
				using var picture = new Bitmap(png);
				return new Bitmap(picture);
			}
			finally
			{
				File.Delete(png);
			}
		}

		private protected static bool IsComplete(string path)
		{
			try
			{
				using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
				return stream.Length > 0;
			}
			catch (IOException)
			{
				return false;
			}
		}

		private protected static void Ffmpeg(params string[] arguments) =>
			FfmpegProcessRunner.RunFfmpegAsync(new[] { "-y", "-hide_banner", "-loglevel", "error" }.Concat(arguments), TimeSpan.FromSeconds(60), CancellationToken.None).GetAwaiter().GetResult();

		private protected static void Pump(int milliseconds) => WaitUntil(() => false, milliseconds);

		private protected static bool WaitUntil(Func<bool> condition, int timeoutMs)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				if (condition()) return true;
				Thread.Sleep(10);
			}
			return condition();
		}

		private protected string MakeNumberedClip(string name, params string[] encoder)
		{
			var clip = Path.Combine(_dir, name);
			var filter = encoder.Contains("-vf") ? Array.Empty<string>() : new[] { "-vf", NumberBars };
			Ffmpeg(new[] { "-f", "lavfi", "-i", $"color=c=black:s=160x120:r=30000/1001:d={DurationMs / 1000}" }.Concat(filter).Concat(encoder).Append("-pix_fmt").Append("yuv420p").Append(clip).ToArray());
			return clip;
		}

		private protected static int ShownFrame(IPlaybackBackend backend)
		{
			using var picture = Snapshot(backend);
			return ReadBars(picture, Side.Top);
		}

		/// <summary>Reads the number from the bars; <paramref name="start"/> is the side where the top of the picture went.</summary>
		private protected static int ReadBars(Bitmap picture, Side start)
		{
			float low = 255, high = 0;
			var levels = new float[10];
			for (int bit = 0; bit < 10; bit++)
			{
				double along = (bit * 16 + 8) / 160.0;
				var pixel = start switch
				{
					Side.Top => picture.GetPixel((int)(picture.Width * along), picture.Height / 2),
					Side.Right => picture.GetPixel(picture.Width / 2, (int)(picture.Height * along)),
					_ => picture.GetPixel(picture.Width / 2, (int)(picture.Height * (1 - along)))
				};
				levels[bit] = pixel.G;
				low = Math.Min(low, pixel.G);
				high = Math.Max(high, pixel.G);
			}
			if (high < 60) return 0;
			// With changed colours the bars are grey and white, about 127 apart.
			Assert.True(high - low > 100, $"The picture shows no dark and light bars: {string.Join(' ', levels)}.");
			int number = 0;
			for (int bit = 0; bit < 10; bit++)
			{
				if (levels[bit] > (low + high) / 2) number |= 1 << bit;
			}
			return number;
		}

		/// <summary>The numbers of the frames in the file, in their order.</summary>
		private protected int[] FrameNumbers(string clip)
		{
			var folder = Directory.CreateDirectory(Path.Combine(_dir, "frames_" + Path.GetFileNameWithoutExtension(clip))).FullName;
			Ffmpeg("-i", clip, "-fps_mode", "passthrough", Path.Combine(folder, "%05d.png"));
			return Directory.GetFiles(folder).Order(StringComparer.Ordinal).Select(file =>
			{
				using var picture = new Bitmap(file);
				return ReadBars(picture, Side.Top);
			}).ToArray();
		}

		/// <summary>The place of the frame that FFmpeg gives for this time: the first one at or after it. A number is a frame's place at 30000/1001 a second.</summary>
		private protected static int PlaceAt(int[] numbers, long timeMs) => Array.FindIndex(numbers, number => number * 1001.0 / 30.0 >= timeMs - 0.01);

		private protected enum Side { Top, Left, Right }
	}
}
