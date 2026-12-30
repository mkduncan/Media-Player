using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Measurements
{
	[CollectionDefinition("MeasurementMedia", DisableParallelization = true)]
	public sealed class MeasurementMediaCollection : ICollectionFixture<MeasurementMediaFixture>
	{
	}

	/// <summary>
	/// Supplies the four 30-second numbered-frame measurement videos created by FFmpeg
	/// (1080p H.264, 1080p VFR H.264, 1080p rotated 90 degrees, and 4K HEVC).
	/// Reads <c>MEDIAPLAYER_MEASUREMENT_MEDIA_DIR</c> when prepared by CI, or generates them on demand.
	/// The MKV and WebM videos for the previews above the seek bar are always generated on demand.
	/// </summary>
	public sealed class MeasurementMediaFixture : IDisposable
	{
		private const int DurationSeconds = 30;
		private const string NumberBars = "geq=lum='if(gt(Y,H*0.7),70,if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16))':cb=128:cr=128";
		private const string VfrSelect = "select='if(lt(mod(t,4),2),1,not(mod(n,5)))'";

		private readonly bool _ownsDirectory;

		public string MediaDirectory { get; }
		public string H264_1080p { get; }
		public string Vfr_1080p { get; }
		public string Rotated90_1080p { get; }
		public string Hevc_4k { get; }
		public string Mkv_KeyframeEvery2s { get; }
		public string Mkv_KeyframeEvery10s { get; }
		public string Webm_KeyframeEvery10s { get; }

		public IReadOnlyList<(string Name, string Path)> AllFourFiles =>
		[
			("h264_1080p", H264_1080p),
			("vfr_1080p", Vfr_1080p),
			("rotated90_1080p", Rotated90_1080p),
			("hevc_4k", Hevc_4k)
		];

		public MeasurementMediaFixture()
		{
			var envDir = Environment.GetEnvironmentVariable("MEDIAPLAYER_MEASUREMENT_MEDIA_DIR");
			if (!string.IsNullOrWhiteSpace(envDir) && Directory.Exists(envDir))
			{
				MediaDirectory = Path.GetFullPath(envDir);
				_ownsDirectory = false;
			}
			else
			{
				MediaDirectory = Path.Combine(Path.GetTempPath(), $"mp_measure_media_{Guid.NewGuid():N}");
				Directory.CreateDirectory(MediaDirectory);
				_ownsDirectory = true;
			}

			H264_1080p = Path.Combine(MediaDirectory, "h264_1080p.mp4");
			Vfr_1080p = Path.Combine(MediaDirectory, "vfr_1080p.mp4");
			Rotated90_1080p = Path.Combine(MediaDirectory, "rotated90_1080p.mp4");
			Hevc_4k = Path.Combine(MediaDirectory, "hevc_4k.mp4");
			Mkv_KeyframeEvery2s = Path.Combine(MediaDirectory, "h264_2s.mkv");
			Mkv_KeyframeEvery10s = Path.Combine(MediaDirectory, "h264_10s.mkv");
			Webm_KeyframeEvery10s = Path.Combine(MediaDirectory, "vp9_10s.webm");

			EnsureGenerated();
		}

		private void EnsureGenerated()
		{
			if (!File.Exists(H264_1080p))
			{
				RunFfmpeg(
					"-f", "lavfi", "-i", $"color=c=black:s=160x90:r=30000/1001:d={DurationSeconds}",
					"-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={DurationSeconds}",
					"-vf", $"{NumberBars},scale=1920:1080:flags=neighbor",
					"-c:v", "libx264", "-preset", "veryfast", "-g", "60", "-bf", "3", "-sc_threshold", "0",
					"-pix_fmt", "yuv420p",
					"-c:a", "aac", "-b:a", "64k",
					"-shortest",
					H264_1080p);
			}

			if (!File.Exists(Vfr_1080p))
			{
				RunFfmpeg(
					"-f", "lavfi", "-i", $"color=c=black:s=160x90:r=30000/1001:d={DurationSeconds}",
					"-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={DurationSeconds}",
					"-vf", $"{NumberBars},{VfrSelect},scale=1920:1080:flags=neighbor",
					"-fps_mode", "vfr",
					"-c:v", "libx264", "-preset", "veryfast", "-g", "60", "-bf", "2", "-sc_threshold", "0",
					"-pix_fmt", "yuv420p",
					"-c:a", "aac", "-b:a", "64k",
					"-shortest",
					Vfr_1080p);
			}

			if (!File.Exists(Rotated90_1080p))
			{
				RunFfmpeg(
					"-display_rotation", "90",
					"-i", H264_1080p,
					"-c", "copy",
					Rotated90_1080p);
			}

			if (!File.Exists(Hevc_4k))
			{
				RunFfmpeg(
					"-f", "lavfi", "-i", $"color=c=black:s=160x90:r=30000/1001:d={DurationSeconds}",
					"-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={DurationSeconds}",
					"-vf", $"{NumberBars},scale=3840:2160:flags=neighbor",
					"-c:v", "libx265", "-preset", "ultrafast", "-g", "30",
					"-x265-params", "log-level=error:keyint=30:min-keyint=30:scenecut=0:no-open-gop=1",
					"-tag:v", "hvc1",
					"-pix_fmt", "yuv420p",
					"-c:a", "aac", "-b:a", "64k",
					"-shortest",
					Hevc_4k);
			}
		}

		/// <summary>1080p with noise, so that a picture is as much work as one of a film: H.264 at 8 Mbit/s, VP9 at 4 Mbit/s.</summary>
		internal void EnsureMkvAndWebm()
		{
			if (!File.Exists(Mkv_KeyframeEvery2s)) RunFfmpeg("-i", H264_1080p, "-c", "copy", Mkv_KeyframeEvery2s);
			string noisy = $"{NumberBars},scale=1920:1080:flags=neighbor,noise=alls=12:allf=t";
			if (!File.Exists(Mkv_KeyframeEvery10s))
			{
				RunFfmpeg(
					"-f", "lavfi", "-i", $"color=c=black:s=160x90:r=30000/1001:d={DurationSeconds}",
					"-vf", noisy,
					"-c:v", "libx264", "-preset", "veryfast", "-g", "300", "-keyint_min", "300", "-bf", "3", "-sc_threshold", "0",
					"-b:v", "8M", "-maxrate", "8M", "-bufsize", "16M",
					"-pix_fmt", "yuv420p",
					Mkv_KeyframeEvery10s);
			}

			if (!File.Exists(Webm_KeyframeEvery10s))
			{
				RunFfmpeg(
					"-f", "lavfi", "-i", $"color=c=black:s=160x90:r=30000/1001:d={DurationSeconds}",
					"-vf", noisy,
					"-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "7", "-row-mt", "1", "-g", "300", "-keyint_min", "300",
					"-b:v", "4M",
					"-pix_fmt", "yuv420p",
					Webm_KeyframeEvery10s);
			}
		}

		public static void RunFfmpeg(params string[] arguments)
		{
			var args = new List<string>(arguments.Length + 4) { "-y", "-hide_banner", "-loglevel", "error" };
			args.AddRange(arguments);
			FfmpegProcessRunner.RunFfmpegAsync(args, TimeSpan.FromMinutes(5), CancellationToken.None).GetAwaiter().GetResult();
		}

		public static string RunFfprobe(params string[] arguments)
		{
			var ffprobe = FfmpegBinaryResolver.GetFfprobePath();
			Assert.False(string.IsNullOrWhiteSpace(ffprobe), "ffprobe.exe was not found on PATH.");
			var res = FfmpegProcessRunner.RunAsync(ffprobe!, arguments, TimeSpan.FromSeconds(60), CancellationToken.None).GetAwaiter().GetResult();
			Assert.True(res.ExitCode == 0, $"ffprobe failed ({res.ExitCode}): {res.StandardError}");
			return res.StandardOutput;
		}

		/// <summary>Converts an encoded 30000/1001 fps frame index N into its timestamp in milliseconds.</summary>
		public static double FrameNumberToTimeMs(int frameNumber) => frameNumber * 1001.0 / 30.0;

		/// <summary>
		/// Reads the 10-bit frame number from an upright bitmap of one of the measurement videos.
		/// Supports landscape frames (bottom grey strip, horizontal bars) and portrait 90-degree rotated frames
		/// (grey strip on the right or left, vertical bars).
		/// </summary>
		public static int ReadFrameNumber(Bitmap picture)
		{
			ArgumentNullException.ThrowIfNull(picture);
			var levels = new float[10];
			if (picture.Width >= picture.Height)
			{
				// Landscape upright: bottom 30% is uniform grey (~70), top 70% has 10 vertical bars left-to-right.
				int greyY = (int)(picture.Height * 0.85);
				int barY = (int)(picture.Height * 0.35);
				AssertGreyStrip(picture, horizontal: true, fixedCoord: greyY);
				for (int bit = 0; bit < 10; bit++)
				{
					int x = (int)(picture.Width * ((bit + 0.5) / 10.0));
					levels[bit] = picture.GetPixel(x, barY).G;
				}
			}
			else
			{
				// Portrait (display_rotation 90): detect whether the grey strip landed on the right or left.
				int leftX = (int)(picture.Width * 0.15);
				int rightX = (int)(picture.Width * 0.85);
				bool greyOnRight = IsUniformGrey(picture, horizontal: false, fixedCoord: rightX);
				bool greyOnLeft = IsUniformGrey(picture, horizontal: false, fixedCoord: leftX);
				Assert.True(greyOnRight ^ greyOnLeft, $"Expected portrait grey orientation strip on left or right (left={greyOnLeft}, right={greyOnRight}).");
				int barX = greyOnRight ? (int)(picture.Width * 0.35) : (int)(picture.Width * 0.65);
				for (int bit = 0; bit < 10; bit++)
				{
					// 90 CCW puts bottom strip on right and X=0 at bottom; 90 CW puts bottom strip on left and X=0 at top.
					double along = greyOnRight ? 1.0 - ((bit + 0.5) / 10.0) : (bit + 0.5) / 10.0;
					int y = (int)(picture.Height * along);
					levels[bit] = picture.GetPixel(barX, y).G;
				}
			}

			float low = 255f;
			float high = 0f;
			for (int i = 0; i < 10; i++)
			{
				if (levels[i] < low) low = levels[i];
				if (levels[i] > high) high = levels[i];
			}

			if (high < 60f) return 0;
			Assert.True(high - low > 100f, $"Expected clear dark/light bars; levels={string.Join(' ', levels)}");
			float threshold = (low + high) * 0.5f;
			int number = 0;
			for (int bit = 0; bit < 10; bit++)
			{
				if (levels[bit] > threshold)
				{
					number |= 1 << bit;
				}
			}
			return number;
		}

		private static void AssertGreyStrip(Bitmap picture, bool horizontal, int fixedCoord)
		{
			Assert.True(IsUniformGrey(picture, horizontal, fixedCoord), "Expected uniform grey orientation strip on upright frame.");
		}

		private static bool IsUniformGrey(Bitmap picture, bool horizontal, int fixedCoord)
		{
			int min = 255;
			int max = 0;
			for (int i = 0; i < 10; i++)
			{
				double frac = (i + 0.5) / 10.0;
				var pixel = horizontal
					? picture.GetPixel((int)(picture.Width * frac), fixedCoord)
					: picture.GetPixel(fixedCoord, (int)(picture.Height * frac));
				if (pixel.G < min) min = pixel.G;
				if (pixel.G > max) max = pixel.G;
			}
			return min >= 40 && max <= 115 && (max - min) <= 25;
		}

		public static void RunOnSta(Action action)
		{
			ArgumentNullException.ThrowIfNull(action);
			ExceptionDispatchInfo? failure = null;
			var thread = new Thread(() =>
			{
				try
				{
					Application.SetHighDpiMode(HighDpiMode.SystemAware);
					action();
				}
				catch (Exception ex)
				{
					failure = ExceptionDispatchInfo.Capture(ex);
				}
			});
			thread.SetApartmentState(ApartmentState.STA);
			thread.IsBackground = true;
			thread.Start();
			thread.Join();
			failure?.Throw();
		}

		public static T WaitPumping<T>(Task<T> task, int timeoutMs = 60_000)
		{
			ArgumentNullException.ThrowIfNull(task);
			var deadline = Environment.TickCount64 + timeoutMs;
			while (!task.IsCompleted && Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				Thread.Sleep(10);
			}
			Assert.True(task.IsCompleted, $"Async task did not finish within {timeoutMs} ms.");
			return task.GetAwaiter().GetResult();
		}

		public static void WaitPumping(Task task, int timeoutMs = 60_000)
		{
			ArgumentNullException.ThrowIfNull(task);
			var deadline = Environment.TickCount64 + timeoutMs;
			while (!task.IsCompleted && Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				Thread.Sleep(10);
			}
			Assert.True(task.IsCompleted, $"Async task did not finish within {timeoutMs} ms.");
			task.GetAwaiter().GetResult();
		}

		public void Dispose()
		{
			if (_ownsDirectory)
			{
				try { Directory.Delete(MediaDirectory, recursive: true); } catch (IOException) { }
			}
		}
	}
}
