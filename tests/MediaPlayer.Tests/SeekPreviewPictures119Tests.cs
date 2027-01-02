using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class SeekPreviewPictures119Tests
	{
		[Theory]
		[InlineData(-5, 0)]
		[InlineData(0, 0)]
		[InlineData(249, 0)]
		[InlineData(250, 1)]
		[InlineData(749, 1)]
		[InlineData(750, 2)]
		[InlineData(1_249, 2)]
		[InlineData(1_250, 3)]
		public void GetHalfSecond_EveryHalfSecondIsAsLongAsTheOthers(long timeMs, long expected)
		{
			Assert.Equal(expected, SeekPreviewMath.GetHalfSecond(timeMs));
		}

		[Theory]
		[InlineData(2_002, 2_002, true)]
		[InlineData(2_452, 2_002, true)]
		[InlineData(2_453, 2_500, false)]
		[InlineData(3_500, 3_500, false)]
		[InlineData(3_553, 3_500, false)]
		[InlineData(3_554, 4_004, true)]
		[InlineData(-1, 0, true)]
		public void ChoosePictureTime_TakesTheNearestKeyframeOrTheMiddle(long timeMs, long expectedMs, bool fromKeyframe)
		{
			var keyframes = new[] { 0.0, 2.002, 4.004 };
			Assert.Equal(expectedMs, SeekPreviewMath.ChoosePictureTimeMs(timeMs, keyframes, out double? keyframe));
			Assert.Equal(fromKeyframe, keyframe.HasValue);
		}

		[Fact]
		public void ChoosePictureTime_IsNeverMoreThan450MsAway()
		{
			var keyframes = new[] { 0.0, 1.13, 1.9, 4.004, 9.5 };
			for (long timeMs = 0; timeMs < 11_000; timeMs++)
			{
				Assert.InRange(Math.Abs(SeekPreviewMath.ChoosePictureTimeMs(timeMs, keyframes, out _) - timeMs), 0, 450);
				Assert.InRange(Math.Abs(SeekPreviewMath.ChoosePictureTimeMs(timeMs, null, out _) - timeMs), 0, 250);
			}
		}

		[Fact]
		public void CanKeepPicture_OnlyInTheSameHalfSecondAndNearThePicture()
		{
			Assert.True(SeekPreviewMath.CanKeepPicture(shownForMs: 2_400, pictureTimeMs: 2_002, timeMs: 2_250));
			Assert.True(SeekPreviewMath.CanKeepPicture(2_400, 2_002, 2_452));
			Assert.False(SeekPreviewMath.CanKeepPicture(2_400, 2_002, 2_453));
			Assert.False(SeekPreviewMath.CanKeepPicture(2_400, 2_002, 2_249));
		}

		[Fact]
		public void StoredPicturesOf118_AreNotUsedAgain()
		{
			var lastWrite = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
			const string path = @"C:\v\clip.mp4";
			var old = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"seek|{path}|{lastWrite.Ticks}|5")));
			Assert.NotEqual(old, ThumbnailCache.ComputeSeekPreviewHash(path, lastWrite, 5));
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task RequestPreview_ServesBothEdgesOfAHalfSecondFromTheStore_WithoutFfmpeg()
		{
			await WithNumberedVideoAsync(async (path, cache) =>
			{
				var placesMs = Enumerable.Range(1, 9).SelectMany(second => new long[] { (second * 1_000) - 250, (second * 1_000) + 249 }).ToArray();
				using (var service = new SeekPreviewService(cache))
				{
					var pictureTimes = new System.Collections.Generic.HashSet<long>();
					foreach (long placeMs in placesMs)
					{
						using var picture = await service.RequestPreviewAsync(path, placeMs);
						Assert.NotNull(picture);
						pictureTimes.Add(picture!.TimeMs);
						AssertShows(picture.Bitmap, placeMs, toleranceMs: 500);
					}
					Assert.Equal(1, service.MaxConcurrentProcessesForTests);
					await WaitUntilAsync(() => CountStored(cache) == pictureTimes.Count);
				}

				await WithoutFfmpegAsync(async () =>
				{
					using var service = new SeekPreviewService(cache);
					foreach (long placeMs in placesMs)
					{
						using var picture = await service.RequestPreviewAsync(path, placeMs);
						Assert.NotNull(picture);
						AssertShows(picture!.Bitmap, placeMs, toleranceMs: 500);
					}
					Assert.Null(await service.RequestPreviewAsync(path, 5_500));
				});
			});
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task RequestPreview_BehindTheLastPicture_ShowsAnEarlierOneUnderItsOwnTime()
		{
			await WithNumberedVideoAsync(async (path, cache) =>
			{
				using var service = new SeekPreviewService(cache);
				foreach (long placeMs in new long[] { 9_970, 10_249 })
				{
					using var picture = await service.RequestPreviewAsync(path, placeMs);
					Assert.NotNull(picture);
					Assert.Equal(9_750, picture!.TimeMs);
					AssertShows(picture.Bitmap, 9_750, toleranceMs: 40);
					await WaitUntilAsync(() => CountStored(cache) == 1);
				}
				Assert.NotNull(cache.TryLoadSeekPreviewBitmap(cache.ComputeSeekPreviewCachePath(path, File.GetLastWriteTimeUtc(path), 9_750)));

				// The service knows now where the pictures end, so it needs no more FFmpeg for this place.
				await WithoutFfmpegAsync(async () =>
				{
					using var again = await service.RequestPreviewAsync(path, 10_000);
					Assert.Equal(9_750, again!.TimeMs);
				});

				Assert.Null(await service.RequestPreviewAsync(path, 20_000));
			});
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task RequestPreview_CanceledWhileReadingKeyframes_ReturnsNoStoredPicture()
		{
			await WithNumberedVideoAsync(async (path, cache) =>
			{
				using var service = new SeekPreviewService(cache);
				(await service.RequestPreviewAsync(path, 3_500))?.Dispose();
				await WaitUntilAsync(() => CountStored(cache) == 1);
				using (var stored = await service.RequestPreviewAsync(path, 3_500))
				{
					Assert.NotNull(stored);
				}

				service.KeyframesReadForTests = service.CancelPending;
				Assert.Null(await service.RequestPreviewAsync(path, 3_500));
			});
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task RequestPreview_ANewerRequestReplacesTheOlder()
		{
			await WithNumberedVideoAsync(async (path, cache) =>
			{
				using var service = new SeekPreviewService(cache);
				for (int round = 0; round < 10; round++)
				{
					var older = service.RequestPreviewAsync(path, 1_000 + (round * 500));
					var newer = service.RequestPreviewAsync(path, 7_000);
					Assert.Null(await older);
					using var picture = await newer;
					Assert.NotNull(picture);
					AssertShows(picture!.Bitmap, 7_000, toleranceMs: 40);
				}
				Assert.Equal(1, service.MaxConcurrentProcessesForTests);
			});
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task RequestPreview_EndsQuietly_WhenThePlayerClosesMeanwhile()
		{
			await WithNumberedVideoAsync(async (path, cache) =>
			{
				for (int round = 0; round < 5; round++)
				{
					var service = new SeekPreviewService(cache);
					var request = service.RequestPreviewAsync(path, 1_000 + (round * 500));
					while (service.ActiveProcessCountForTests == 0 && !request.IsCompleted) await Task.Yield();
					service.Dispose();
					(await request)?.Dispose();
				}
			});
		}

		[Fact]
		public async Task RequestPreview_WithoutAFileOrAfterDispose_ReturnsNothing()
		{
			var service = new SeekPreviewService(cache: null);
			Assert.Null(await service.RequestPreviewAsync(string.Empty, 1_000));
			Assert.Null(await service.RequestPreviewAsync(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp4"), 1_000));
			service.Dispose();
			Assert.Null(await service.RequestPreviewAsync(typeof(SeekPreviewPictures119Tests).Assembly.Location, 1_000));
		}

		private static async Task WithNumberedVideoAsync(Func<string, ThumbnailCache, Task> test)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_seek119_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			try
			{
				// 300 pictures, a keyframe about every two seconds, the picture's number in ten vertical bars.
				var path = Path.Combine(dir, "numbered.mp4");
				await FfmpegProcessRunner.RunFfmpegAsync(
					new[]
					{
						"-y", "-hide_banner", "-loglevel", "error", "-nostdin",
						"-f", "lavfi", "-i", "color=c=black:s=160x90:r=30000/1001:d=10",
						"-vf", "geq=lum='if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16)':cb=128:cr=128,scale=320:180:flags=neighbor",
						"-c:v", "libx264", "-preset", "veryfast", "-g", "60", "-bf", "3", "-sc_threshold", "0", "-pix_fmt", "yuv420p",
						path
					},
					TimeSpan.FromMinutes(2),
					CancellationToken.None);
				using var cache = new ThumbnailCache(Path.Combine(dir, "thumbnails"));
				await test(path, cache);
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
			}
		}

		private static async Task WithoutFfmpegAsync(Func<Task> test)
		{
			var path = Environment.GetEnvironmentVariable("PATH");
			try
			{
				Environment.SetEnvironmentVariable("PATH", string.Empty);
				FfmpegBinaryResolver.ResetForTests();
				await test();
			}
			finally
			{
				Environment.SetEnvironmentVariable("PATH", path);
				FfmpegBinaryResolver.ResetForTests();
			}
		}

		private static void AssertShows(Bitmap picture, long placeMs, double toleranceMs)
		{
			int number = 0;
			for (int bit = 0; bit < 10; bit++)
			{
				if (picture.GetPixel((int)(picture.Width * ((bit + 0.5) / 10.0)), picture.Height / 2).G > 125) number |= 1 << bit;
			}
			double shownMs = number * 1001.0 / 30.0;
			Assert.True(Math.Abs(shownMs - placeMs) <= toleranceMs, $"{placeMs} ms shows picture {number} at {shownMs:F0} ms.");
		}

		private static int CountStored(ThumbnailCache cache) =>
			Directory.Exists(cache.SeekCacheDirectory)
				? Directory.EnumerateFiles(cache.SeekCacheDirectory, "*.png").Count(p => !p.EndsWith(".partial.png", StringComparison.OrdinalIgnoreCase))
				: 0;

		private static async Task WaitUntilAsync(Func<bool> condition)
		{
			var deadline = Environment.TickCount64 + 10_000;
			while (!condition())
			{
				Assert.True(Environment.TickCount64 < deadline, "The pictures were not stored within ten seconds.");
				await Task.Delay(25);
			}
		}
	}
}
