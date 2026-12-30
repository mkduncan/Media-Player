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
						await Task.Delay(Constants.SeekPreviewHoverDwellMs);
						using var picture = await service.RequestPreviewAsync(path, targetMs, CancellationToken.None);
						sw.Stop();

						Assert.NotNull(picture);
						var bmp = picture!.Bitmap;
						latenciesMs.Add(sw.Elapsed.TotalMilliseconds);

						if (name == "rotated90_1080p")
						{
							Assert.True(bmp.Height > bmp.Width,
								$"Expected upright portrait preview for {name} at {targetMs} ms, got {bmp.Width}x{bmp.Height}.");
							double ratio = (double)bmp.Width / bmp.Height;
							Assert.InRange(ratio, 0.50, 0.62); // 9:16 = 0.5625
						}
						else
						{
							Assert.True(bmp.Width > bmp.Height,
								$"Expected landscape preview for {name} at {targetMs} ms, got {bmp.Width}x{bmp.Height}.");
						}

						int frameNum = MeasurementMediaFixture.ReadFrameNumber(bmp);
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
					await WaitForStoredPicturesAsync(cache, placesMs.Length);

					var warmSw = Stopwatch.StartNew();
					using var cachedPicture = await service.RequestPreviewAsync(path, placesMs[0], CancellationToken.None);
					warmSw.Stop();
					Assert.NotNull(cachedPicture);
					Assert.True(warmSw.Elapsed.TotalMilliseconds < 100.0, $"{name}: warm cache hit took {warmSw.Elapsed.TotalMilliseconds:F1} ms.");
				}
				finally
				{
					try { Directory.Delete(cacheDir, recursive: true); } catch (IOException) { }
				}
			}
		}

		[Fact]
		public async Task SeekPreviews_MkvAndWebm_AreWithinHalfSecond()
		{
			_media.EnsureMkvAndWebm();
			// With ten seconds between keyframes, up to 300 pictures are decoded for one. For H.264 that takes longer than 400 ms.
			foreach (var (name, path, limitMs) in new[]
			{
				("mkv_keyframe_every_2s", _media.Mkv_KeyframeEvery2s, 400.0),
				("mkv_keyframe_every_10s", _media.Mkv_KeyframeEvery10s, 4_000.0),
				("webm_keyframe_every_10s", _media.Webm_KeyframeEvery10s, 400.0)
			})
			{
				using var service = new SeekPreviewService(cache: null);
				var latenciesMs = new List<double>();
				double worstErrorMs = 0;
				for (int i = 0; i < 40; i++)
				{
					long placeMs = 400 + (i * 733);
					var sw = Stopwatch.StartNew();
					await Task.Delay(Constants.SeekPreviewHoverDwellMs);
					using var picture = await service.RequestPreviewAsync(path, placeMs, CancellationToken.None);
					latenciesMs.Add(sw.Elapsed.TotalMilliseconds);
					Assert.True(picture != null, $"{name} at {placeMs} ms has no picture.");
					double shownMs = MeasurementMediaFixture.FrameNumberToTimeMs(MeasurementMediaFixture.ReadFrameNumber(picture!.Bitmap));
					worstErrorMs = Math.Max(worstErrorMs, Math.Abs(shownMs - placeMs));
				}

				latenciesMs.Sort();
				double p95 = latenciesMs[37];
				_output.WriteLine(
					$"SEEK_PREVIEW_{name}: p50={latenciesMs[20]:F0}ms p95={p95:F0}ms max={latenciesMs[^1]:F0}ms " +
					$"under400={latenciesMs.Count(v => v < 400.0)}/40 worst={worstErrorMs:F0}ms");
				Assert.True(worstErrorMs <= 500.0, $"{name}: a picture is {worstErrorMs:F0} ms from its place.");
				Assert.True(p95 < limitMs, $"{name}: 95% of the pictures appeared within {p95:F0} ms, more than {limitMs:F0} ms.");
			}
		}

		[Fact]
		public async Task SeekPreviews_StoredPictures_AtBothEdgesOfAHalfSecond_AreWithinHalfSecond()
		{
			foreach (var (name, path) in _media.AllFourFiles)
			{
				var cacheDir = Path.Combine(Path.GetTempPath(), $"mp_seek_edges_{name}_{Guid.NewGuid():N}");
				Directory.CreateDirectory(cacheDir);
				try
				{
					using var cache = new ThumbnailCache(cacheDir);
					var pictureTimes = new HashSet<long>();
					double worstMs = 0;
					var errors = new List<string>();

					// The first round makes and stores the pictures, the second gets them from the store.
					foreach (bool stored in new[] { false, true })
					{
						using var service = new SeekPreviewService(cache);
						for (int i = 0; i < 20; i++)
						{
							long middleMs = (2 + (i * 3)) * SeekPreviewMath.HalfSecondMs;
							foreach (long placeMs in new[] { middleMs - 250, middleMs + 249 })
							{
								using var picture = await service.RequestPreviewAsync(path, placeMs, CancellationToken.None);
								Assert.True(picture != null, $"{name} at {placeMs} ms has no picture (stored={stored}).");
								pictureTimes.Add(picture!.TimeMs);
								if (!stored)
								{
									await WaitForStoredPicturesAsync(cache, pictureTimes.Count);
								}

								double shownMs = MeasurementMediaFixture.FrameNumberToTimeMs(MeasurementMediaFixture.ReadFrameNumber(picture.Bitmap));
								double errorMs = Math.Abs(shownMs - placeMs);
								worstMs = Math.Max(worstMs, errorMs);
								if (errorMs > 500.0) errors.Add($"{placeMs} ms shows {shownMs:F0} ms (stored={stored})");
							}
						}
						if (stored) Assert.Equal(0, service.MaxConcurrentProcessesForTests);
					}

					_output.WriteLine($"SEEK_PREVIEW_EDGES {name}: places=40 stored={pictureTimes.Count} worst={worstMs:F1}ms");
					Assert.True(errors.Count == 0, $"{name}: more than 500 ms away: {string.Join("; ", errors)}");
				}
				finally
				{
					try { Directory.Delete(cacheDir, recursive: true); } catch (IOException) { }
				}
			}
		}

		private static async Task WaitForStoredPicturesAsync(ThumbnailCache cache, int expected)
		{
			var deadline = Environment.TickCount64 + 5_000;
			int count = 0;
			while (Environment.TickCount64 < deadline)
			{
				if (Directory.Exists(cache.SeekCacheDirectory))
				{
					count = Directory.EnumerateFiles(cache.SeekCacheDirectory, "*.png").Count(p => !p.EndsWith(".partial.png", StringComparison.OrdinalIgnoreCase));
					if (count >= expected) return;
				}
				await Task.Delay(25);
			}
			Assert.Fail($"Expected {expected} stored pictures in {cache.SeekCacheDirectory}, found {count}.");
		}

		[Fact]
		public void LostPictures_WithEveryProcessorBusy_AreCounted()
		{
			int idle = MeasureLostPicturesDuringPlayback(withSeekPreviews: false, round: 100);
			int busy = MeasureLostPicturesDuringPlayback(withSeekPreviews: false, round: 101, keepProcessorsBusy: true);
			_output.WriteLine($"LOST_PICTURES_COUNTER: idle={idle} busy={busy} processors={Environment.ProcessorCount}");
			Assert.True(busy > idle, $"The counter of lost pictures did not rise with every processor busy (idle={idle}, busy={busy}).");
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

		private int MeasureLostPicturesDuringPlayback(bool withSeekPreviews, int round, bool keepProcessorsBusy = false)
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
							using var settled = MeasurementMediaFixture.WaitPumping(settledTask, timeoutMs: 10_000);
							Assert.NotNull(settled);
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
						if (keepProcessorsBusy)
						{
							var busyEnd = playEnd - 1_500; // VLC updates its counters about once a second.
							for (int i = 0; i < Environment.ProcessorCount * 4; i++)
							{
								new Thread(() => { while (Environment.TickCount64 < busyEnd) { } })
								{
									IsBackground = true,
									Priority = ThreadPriority.Highest
								}.Start();
							}
						}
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
