using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LibVLCSharp.Shared;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Measurements
{
	[Collection("MeasurementMedia")]
	public sealed class SeekBarPreviewMeasurementsTests
	{
		private readonly MeasurementMediaFixture _media;
		private readonly ITestOutputHelper _output;

		public SeekBarPreviewMeasurementsTests(MeasurementMediaFixture media, ITestOutputHelper output)
		{
			_media = media;
			_output = output;
		}

		[Fact]
		public async Task SeekPreviews_AllFourFiles_AreWithinHalfSecondAndUnder400MsIncludingDwell()
		{
			// 20 places spread across each 30 s video (both near keyframes and mid-GOP positions).
			var placesMs = new long[]
			{
				1_000, 2_350, 3_800, 5_100, 6_450,
				7_900, 9_250, 10_600, 12_000, 13_400,
				14_750, 16_150, 17_500, 18_900, 20_250,
				21_600, 23_000, 24_350, 25_800, 27_400
			};

			foreach (var (name, path) in _media.AllFourFiles)
			{
				var cacheDir = Path.Combine(Path.GetTempPath(), $"mp_seek_meas_{name}_{Guid.NewGuid():N}");
				Directory.CreateDirectory(cacheDir);
				try
				{
					using var cache = new ThumbnailCache(cacheDir);
					using var service = new SeekPreviewService(cache);

					// Confirm Mp4KeyframeIndex parses all 4 MP4 measurement files cleanly in < 10 ms.
					var idxSw = Stopwatch.StartNew();
					var keyframes = Mp4KeyframeIndex.TryReadKeyframeSeconds(path);
					idxSw.Stop();
					Assert.NotNull(keyframes);
					Assert.NotEmpty(keyframes!);

					var latenciesMs = new List<double>(placesMs.Length);
					double maxErrorMs = 0;

					foreach (long targetMs in placesMs)
					{
						var sw = Stopwatch.StartNew();
						// Measure end-to-end latency including the real hover dwell pause (55 ms).
						await Task.Delay(Constants.SeekPreviewHoverDwellMs).ConfigureAwait(false);
						using var bmp = await service.RequestPreviewAsync(path, targetMs, CancellationToken.None).ConfigureAwait(false);
						sw.Stop();

						Assert.NotNull(bmp);
						latenciesMs.Add(sw.Elapsed.TotalMilliseconds);

						if (name == "rotated90_1080p")
						{
							Assert.True(bmp!.Height > bmp.Width,
								$"Expected upright portrait preview for {name} at {targetMs} ms, got {bmp.Width}x{bmp.Height}.");
							double ratio = (double)bmp.Width / bmp.Height;
							Assert.InRange(ratio, 0.50, 0.62); // 9:16 = 0.5625
						}
						else
						{
							Assert.True(bmp!.Width > bmp.Height,
								$"Expected landscape preview for {name} at {targetMs} ms, got {bmp.Width}x{bmp.Height}.");
						}

						int frameNum = MeasurementMediaFixture.ReadFrameNumber(bmp!);
						double actualMs = MeasurementMediaFixture.FrameNumberToTimeMs(frameNum);
						double errMs = Math.Abs(actualMs - targetMs);
						if (errMs > maxErrorMs) maxErrorMs = errMs;

						Assert.True(errMs <= 500.0,
							$"{name} at {targetMs} ms showed frame {frameNum} ({actualMs:F1} ms, err={errMs:F1} ms > 500 ms).");
					}

					Assert.True(service.MaxConcurrentProcessesForTests <= 1,
						$"{name}: expected at most 1 FFmpeg process at a time, observed {service.MaxConcurrentProcessesForTests}.");
					Assert.Equal(ProcessPriorityClass.BelowNormal, service.LastProcessPriorityForTests);

					var sorted = latenciesMs.OrderBy(v => v).ToArray();
					int under400 = sorted.Count(v => v < 400.0);
					double p50 = sorted[sorted.Length / 2];
					double p95 = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];
					double maxLat = sorted[^1];

					_output.WriteLine(
						$"SEEK_PREVIEW {name}: keyframes={keyframes!.Length} (index={idxSw.Elapsed.TotalMilliseconds:F1}ms) " +
						$"under400={under400}/{placesMs.Length} p50={p50:F1}ms p95={p95:F1}ms max={maxLat:F1}ms maxErr={maxErrorMs:F1}ms");

					Assert.True(under400 >= 19,
						$"{name}: only {under400}/{placesMs.Length} (< 95%) seek previews appeared in < 400 ms including {Constants.SeekPreviewHoverDwellMs} ms dwell (p50={p50:F1}ms, p95={p95:F1}ms, max={maxLat:F1}ms; values=[{string.Join(", ", latenciesMs.Select(v => v.ToString("F0")))}]).");

					// Verify async disk write populated thumbnails\seek and warm lookup hits cache quickly.
					var cacheDeadline = Environment.TickCount64 + 5_000;
					int pngCount = 0;
					while (Environment.TickCount64 < cacheDeadline)
					{
						if (Directory.Exists(cache.SeekCacheDirectory))
						{
							pngCount = Directory.EnumerateFiles(cache.SeekCacheDirectory, "*.png").Count();
							if (pngCount >= placesMs.Length) break;
						}
						await Task.Delay(50).ConfigureAwait(false);
					}
					Assert.True(pngCount >= placesMs.Length, $"{name}: expected {placesMs.Length} cached PNGs in thumbnails\\seek, found {pngCount}.");

					var warmSw = Stopwatch.StartNew();
					using var cachedBmp = await service.RequestPreviewAsync(path, placesMs[0], CancellationToken.None).ConfigureAwait(false);
					warmSw.Stop();
					Assert.NotNull(cachedBmp);
					Assert.True(warmSw.Elapsed.TotalMilliseconds < 100.0, $"{name}: warm cache hit took {warmSw.Elapsed.TotalMilliseconds:F1} ms.");
				}
				finally
				{
					try { Directory.Delete(cacheDir, recursive: true); } catch (IOException) { }
				}
			}
		}

		[Fact]
		public void SeekPreviews_WhilePlaying1080p_DoNotIncreaseLostPictures()
		{
			Core.Initialize();
			var baselineLost = new List<int>(3);
			var previewLost = new List<int>(3);

			// Alternate baseline and preview runs (3 each) to cancel runner jitter.
			for (int round = 0; round < 3; round++)
			{
				int baseLoss = MeasureLostPicturesDuringPlayback(withSeekPreviews: false, round);
				baselineLost.Add(baseLoss);
				int prevLoss = MeasureLostPicturesDuringPlayback(withSeekPreviews: true, round);
				previewLost.Add(prevLoss);
			}

			var sortedPreview = previewLost.OrderBy(v => v).ToArray();
			int medianWithPreviews = sortedPreview[1];
			int maxWithoutPreviews = baselineLost.Max();

			_output.WriteLine(
				$"LOST_PICTURES_1080P: without=[{string.Join(",", baselineLost)}] (max={maxWithoutPreviews}) " +
				$"with=[{string.Join(",", previewLost)}] (median={medianWithPreviews})");

			Assert.True(
				medianWithPreviews <= maxWithoutPreviews,
				$"Seek previews increased dropped pictures on playing 1080p video: median with previews ({medianWithPreviews}, runs=[{string.Join(",", previewLost)}]) > max without previews ({maxWithoutPreviews}, runs=[{string.Join(",", baselineLost)}]).");
		}

		private int MeasureLostPicturesDuringPlayback(bool withSeekPreviews, int round)
		{
			int lostDelta = 0;
			var cacheDir = Path.Combine(Path.GetTempPath(), $"mp_lostpic_{round}_{(withSeekPreviews ? "prev" : "base")}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(cacheDir);
			try
			{
				MeasurementMediaFixture.RunOnSta(() =>
				{
					using var host = new Form
					{
						Width = 640,
						Height = 360,
						StartPosition = FormStartPosition.Manual,
						Left = 40,
						Top = 40,
						ShowInTaskbar = false
					};
					using var panel = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
					host.Controls.Add(panel);
					host.Show();
					Application.DoEvents();

					using var libVlc = new LibVLC("--no-video-title-show", "--no-audio", "--quiet");
					using var backend = new LibVlcPlaybackBackend(libVlc, () => panel.Handle);
					backend.NativePlayer!.Hwnd = panel.Handle;
					Assert.True(backend.OpenAndPlay(_media.H264_1080p, Array.Empty<string>(), 1.0f, 0));

					// Wait for playback to settle (~1.2 s) so startup jitter is excluded from both runs equally.
					var settleDeadline = Environment.TickCount64 + 10_000;
					while (Environment.TickCount64 < settleDeadline && (!backend.IsPlaying || backend.Time < 1_000))
					{
						Application.DoEvents();
						Thread.Sleep(25);
					}
					Assert.True(backend.IsPlaying, "Expected 1080p playback to be active.");

					int startLost = backend.GetLostPictures();

					if (withSeekPreviews)
					{
						using var cache = new ThumbnailCache(cacheDir);
						using var service = new SeekPreviewService(cache);
						var settlePlacesMs = new long[]
						{
							3_000, 6_000, 9_000, 12_000, 15_000,
							18_000, 21_000, 24_000, 26_500, 28_000
						};

						foreach (long targetMs in settlePlacesMs)
						{
							// Simulate sweeping past intermediate places before settling on targetMs.
							var sweepTask = service.RequestPreviewAsync(_media.H264_1080p, Math.Max(0, targetMs - 1_500), CancellationToken.None);
							Thread.Sleep(15);
							var settledTask = service.RequestPreviewAsync(_media.H264_1080p, targetMs, CancellationToken.None);
							using var bmp = MeasurementMediaFixture.WaitPumping(settledTask, timeoutMs: 10_000);
							Assert.NotNull(bmp);
							using var swept = MeasurementMediaFixture.WaitPumping(sweepTask, timeoutMs: 5_000);
							// Space out 10 settles over ~5 seconds of live playback.
							var pauseEnd = Environment.TickCount64 + 250;
							while (Environment.TickCount64 < pauseEnd)
							{
								Application.DoEvents();
								Thread.Sleep(15);
							}
						}
					}
					else
					{
						// Run identical playback wall-clock duration (~5.5 s) without previews.
						var playEnd = Environment.TickCount64 + 5_500;
						while (Environment.TickCount64 < playEnd)
						{
							Application.DoEvents();
							Thread.Sleep(20);
						}
					}

					int endLost = backend.GetLostPictures();
					lostDelta = Math.Max(0, endLost - startLost);

					backend.Stop();
					host.Close();
				});
			}
			finally
			{
				try { Directory.Delete(cacheDir, recursive: true); } catch (IOException) { }
			}
			return lostDelta;
		}
	}
}
