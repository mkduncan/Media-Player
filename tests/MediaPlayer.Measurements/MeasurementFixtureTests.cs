using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MediaPlayer.Measurements
{
	[Collection("MeasurementMedia")]
	public sealed class MeasurementFixtureTests
	{
		private readonly MeasurementMediaFixture _media;

		public MeasurementFixtureTests(MeasurementMediaFixture media)
		{
			_media = media;
		}

		[Fact]
		public void FfmpegResolver_InMeasurementJob_UsesRealBinaryNotChocolateyShim()
		{
			FfmpegBinaryResolver.ResetForTests();
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			var ffprobe = FfmpegBinaryResolver.GetFfprobePath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpeg), "ffmpeg.exe must be on PATH.");
			Assert.False(string.IsNullOrWhiteSpace(ffprobe), "ffprobe.exe must be on PATH.");
			Assert.True(File.Exists(ffmpeg), $"Resolved ffmpeg missing: {ffmpeg}");
			Assert.True(File.Exists(ffprobe), $"Resolved ffprobe missing: {ffprobe}");

			var dir = Path.GetDirectoryName(ffmpeg);
			Assert.False(
				string.Equals(dir, @"C:\ProgramData\chocolatey\bin", StringComparison.OrdinalIgnoreCase),
				$"Measurement job must place the real FFmpeg folder before Chocolatey's shim directory (got {ffmpeg}).");
		}

		[Fact]
		public async Task FourMeasurementFiles_MatchRequiredSpecsAndReadableFrameNumbers()
		{
			var h264 = await FfmpegProcessRunner.AnalyseMediaAsync(_media.H264_1080p, CancellationToken.None);
			Assert.Equal("h264", h264.VideoCodec);
			Assert.Equal(1920, h264.Width);
			Assert.Equal(1080, h264.Height);
			Assert.InRange(h264.DurationMs, 29_500, 30_500);

			var vfr = await FfmpegProcessRunner.AnalyseMediaAsync(_media.Vfr_1080p, CancellationToken.None);
			Assert.Equal("h264", vfr.VideoCodec);
			Assert.Equal(1920, vfr.Width);
			Assert.Equal(1080, vfr.Height);
			Assert.InRange(vfr.DurationMs, 29_000, 30_500);

			var rot = await FfmpegProcessRunner.AnalyseMediaAsync(_media.Rotated90_1080p, CancellationToken.None);
			Assert.Equal("h264", rot.VideoCodec);
			Assert.Equal(1920, rot.Width);
			Assert.Equal(1080, rot.Height);
			Assert.Equal(90, Math.Abs(rot.RotationDegrees));

			var hevc = await FfmpegProcessRunner.AnalyseMediaAsync(_media.Hevc_4k, CancellationToken.None);
			Assert.Equal("hevc", hevc.VideoCodec);
			Assert.Equal(3840, hevc.Width);
			Assert.Equal(2160, hevc.Height);
			Assert.InRange(hevc.DurationMs, 29_500, 30_500);

			// Verify keyframe counts confirm -g 60 (H.264/VFR) and -g 30 (4K HEVC), and VFR actually drops frames.
			int h264Keyframes = CountKeyframes(_media.H264_1080p);
			Assert.InRange(h264Keyframes, 14, 17);
			int hevcKeyframes = CountKeyframes(_media.Hevc_4k);
			Assert.InRange(hevcKeyframes, 29, 32);

			int h264TotalFrames = CountPackets(_media.H264_1080p);
			int vfrTotalFrames = CountPackets(_media.Vfr_1080p);
			Assert.InRange(h264TotalFrames, 895, 905);
			Assert.InRange(vfrTotalFrames, 500, 620);

			// Verify frame numbers are readable and match their timestamp on all 4 files (including portrait rotated90).
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_fixture_check_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				foreach (var (name, path) in _media.AllFourFiles)
				{
					foreach (double sec in new[] { 3.5, 14.2, 25.0 })
					{
						var png = Path.Combine(tempDir, $"{name}_{sec.ToString("F1", CultureInfo.InvariantCulture)}.png");
						MeasurementMediaFixture.RunFfmpeg(
							"-ss", sec.ToString("F3", CultureInfo.InvariantCulture),
							"-i", path,
							"-frames:v", "1",
							png);
						using var bmp = new Bitmap(png);
						if (name == "rotated90_1080p")
						{
							Assert.True(bmp.Width < bmp.Height, $"Expected portrait upright output for {name}, got {bmp.Size}.");
						}
						else
						{
							Assert.True(bmp.Width > bmp.Height, $"Expected landscape upright output for {name}, got {bmp.Size}.");
						}

						int frameNumber = MeasurementMediaFixture.ReadFrameNumber(bmp);
						double frameMs = MeasurementMediaFixture.FrameNumberToTimeMs(frameNumber);
						Assert.InRange(Math.Abs(frameMs - (sec * 1000.0)), 0.0, 250.0);
					}
				}
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
			}
		}

		private static int CountKeyframes(string path)
		{
			var json = MeasurementMediaFixture.RunFfprobe(
				"-v", "error",
				"-select_streams", "v:0",
				"-show_entries", "packet=pts_time,flags",
				"-of", "json",
				path);
			using var doc = JsonDocument.Parse(json);
			return doc.RootElement.GetProperty("packets").EnumerateArray()
				.Count(p => p.TryGetProperty("flags", out var f) && (f.GetString()?.Contains('K', StringComparison.Ordinal) ?? false));
		}

		private static int CountPackets(string path)
		{
			var json = MeasurementMediaFixture.RunFfprobe(
				"-v", "error",
				"-select_streams", "v:0",
				"-show_entries", "packet=pts_time",
				"-of", "json",
				path);
			using var doc = JsonDocument.Parse(json);
			return doc.RootElement.GetProperty("packets").GetArrayLength();
		}
	}
}
