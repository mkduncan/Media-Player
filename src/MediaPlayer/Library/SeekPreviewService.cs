using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	internal static class SeekPreviewMath
	{
		internal const long MinKeyboardStepMs = 1_000L;
		internal const long MaxKeyboardStepMs = 60_000L;

		/// <summary>The name of the chapter that <paramref name="timeMs"/> is in, or null.</summary>
		internal static string? FindChapterName(IReadOnlyList<MediaChapterInfo> chapters, long timeMs)
		{
			// Several chapters that all begin at 0: their places are not known.
			if (chapters.Count > 1 && chapters.All(c => c.TimeOffsetMs == 0)) return null;
			return chapters.Where(c => c.TimeOffsetMs <= timeMs).OrderBy(c => c.TimeOffsetMs).LastOrDefault().Name;
		}

		/// <summary>1% of duration, clamped to at least 1 second and at most 60 seconds.</summary>
		internal static long ComputeKeyboardStepMs(long durationMs)
		{
			if (durationMs <= 0) return MinKeyboardStepMs;
			long onePercent = (long)Math.Round(durationMs * 0.01);
			return Math.Clamp(onePercent, MinKeyboardStepMs, MaxKeyboardStepMs);
		}

		internal static long StepMarkerMs(long currentBaseMs, long durationMs, int direction)
		{
			if (durationMs <= 0) return 0L;
			long step = ComputeKeyboardStepMs(durationMs);
			long next = currentBaseMs + (direction < 0 ? -step : step);
			return Math.Clamp(next, 0L, durationMs);
		}

		internal const long HalfSecondMs = 500L;
		internal const long KeyframeToleranceMs = 450L;

		/// <summary>The half second of the seek bar that a place belongs to. Its middle is at this number times <see cref="HalfSecondMs"/>.</summary>
		internal static long GetHalfSecond(long timeMs) => (Math.Max(0L, timeMs) + (HalfSecondMs / 2)) / HalfSecondMs;

		/// <summary>
		/// The time that the picture for a place is made for: the nearest keyframe when it is at most
		/// <see cref="KeyframeToleranceMs"/> away (it needs no decoding of other pictures), otherwise the
		/// middle of the half second.
		/// </summary>
		internal static long ChoosePictureTimeMs(long timeMs, double[]? keyframes, out double? keyframeSeconds)
		{
			long placeMs = Math.Max(0L, timeMs);
			keyframeSeconds = Mp4KeyframeIndex.FindNearestWithin(keyframes, placeMs / 1000.0, KeyframeToleranceMs / 1000.0);
			return keyframeSeconds.HasValue
				? (long)Math.Round(keyframeSeconds.Value * 1000.0)
				: GetHalfSecond(placeMs) * HalfSecondMs;
		}

		/// <summary>Whether the picture that is shown for one place may stay when the pointer moves to another place.</summary>
		internal static bool CanKeepPicture(long shownForMs, long pictureTimeMs, long timeMs) =>
			GetHalfSecond(shownForMs) == GetHalfSecond(timeMs) &&
			Math.Abs(pictureTimeMs - timeMs) <= KeyframeToleranceMs;
	}

	/// <summary>An upright preview picture and the time in the video that it was made for.</summary>
	internal sealed record SeekPreviewPicture(Bitmap Bitmap, long TimeMs) : IDisposable
	{
		public void Dispose() => Bitmap.Dispose();
	}

	/// <summary>
	/// Extracts seek-bar preview pictures on demand (never in advance) using at most one
	/// below-normal-priority FFmpeg process at a time. A newer request immediately cancels and
	/// stops any older process. Pictures are returned immediately for display and persisted to
	/// <c>thumbnails\seek</c> asynchronously afterwards.
	/// </summary>
	internal sealed class SeekPreviewService : IDisposable
	{
		private const long MaxBmpBytes = 8L * 1024 * 1024;
		private const int BmpHeaderBytes = 54;
		private static readonly TimeSpan ExtractTimeout = TimeSpan.FromSeconds(10);

		// Upright, right shape (no padding), fast bilinear downscale. FFmpeg auto-rotates Display Matrix before -vf.
		internal static readonly string PreviewScaleFilter = string.Create(
			CultureInfo.InvariantCulture,
			$"scale=w='max(2,trunc(min({Constants.SeekPreviewMaxWidth},{Constants.SeekPreviewMaxHeight}*dar)/2)*2)':h='max(2,trunc(min({Constants.SeekPreviewMaxHeight},{Constants.SeekPreviewMaxWidth}/dar)/2)*2)':flags=fast_bilinear,setsar=1");

		private readonly ThumbnailCache? _cache;
		private readonly SemaphoreSlim _processGate = new(1, 1);
		private readonly object _cancelLock = new();
		private readonly ConcurrentDictionary<(string Path, long Ticks), double[]?> _keyframeIndexCache = new();
		// Behind the last picture of a file: the time that was asked for, and the earlier one that has a picture.
		private readonly ConcurrentDictionary<(string Path, long Ticks, long AskedMs), long> _earlierPictureTimes = new();
		private readonly CancellationTokenSource _disposeCts = new();
		private CancellationTokenSource? _activeRequestCts;
		private long _latestRequestId;
		private int _activeProcessCount;
		private int _maxConcurrentProcessesForTests;
		private ProcessPriorityClass? _lastProcessPriorityForTests;
		private bool _disposed;

		internal int MaxConcurrentProcessesForTests => Volatile.Read(ref _maxConcurrentProcessesForTests);
		internal ProcessPriorityClass? LastProcessPriorityForTests => _lastProcessPriorityForTests;
		internal int ActiveProcessCountForTests => Volatile.Read(ref _activeProcessCount);
		internal Action? KeyframesReadForTests { get; set; }

		public SeekPreviewService(ThumbnailCache? cache)
		{
			_cache = cache;
		}

		internal void CancelPending()
		{
			Interlocked.Increment(ref _latestRequestId);
			CancelActiveRequestCore();
		}

		private void CancelActiveRequestCore()
		{
			lock (_cancelLock)
			{
				try { _activeRequestCts?.Cancel(); } catch (ObjectDisposedException) { }
			}
		}

		internal static IReadOnlyList<string> BuildFfmpegArguments(
			string normPath,
			double targetSeconds,
			double? snapKeyframeSeconds)
		{
			var args = new List<string>(24)
			{
				"-hide_banner",
				"-loglevel", "error",
				"-nostdin",
				"-threads"
			};

			if (snapKeyframeSeconds.HasValue)
			{
				args.Add("2");
				double seekSec = snapKeyframeSeconds.Value > 0.0005
					? snapKeyframeSeconds.Value + 0.0005
					: 0.0;
				args.Add("-noaccurate_seek");
				args.Add("-ss");
				args.Add(seekSec.ToString("F6", CultureInfo.InvariantCulture));
			}
			else
			{
				// Every picture from the keyframe before the place on has to be decoded, except those that no other
				// one needs. The picture shown is then a frame or two later.
				args.Add(Math.Clamp(Environment.ProcessorCount, 2, 4).ToString(CultureInfo.InvariantCulture));
				args.Add("-skip_frame");
				args.Add("noref");
				args.Add("-flags2");
				args.Add("fast");
				args.Add("-ss");
				args.Add(Math.Max(0.0, targetSeconds).ToString("F3", CultureInfo.InvariantCulture));
			}

			args.Add("-i");
			args.Add(normPath);
			args.Add("-map");
			args.Add("0:V:0");
			args.Add("-an");
			args.Add("-sn");
			args.Add("-dn");
			args.Add("-frames:v");
			args.Add("1");
			args.Add("-vf");
			args.Add(PreviewScaleFilter);
			args.Add("-f");
			args.Add("image2pipe");
			args.Add("-vcodec");
			args.Add("bmp");
			args.Add("pipe:1");
			return args;
		}

		/// <summary>
		/// Returns an upright preview picture for <paramref name="timeMs"/> (caller owns and must dispose it),
		/// or <see langword="null"/> if superseded, canceled, or FFmpeg is unavailable.
		/// </summary>
		internal async Task<SeekPreviewPicture?> RequestPreviewAsync(
			string filePath,
			long timeMs,
			CancellationToken cancellationToken = default)
		{
			if (_disposed || string.IsNullOrWhiteSpace(filePath)) return null;
			if (!PathValidator.TryGetLocalFilePath(filePath, out var normPath) || !File.Exists(normPath)) return null;

			long clampedTimeMs = Math.Max(0L, timeMs);
			DateTime lastWriteUtc;
			try
			{
				lastWriteUtc = File.GetLastWriteTimeUtc(normPath);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				return null;
			}

			long requestId = Interlocked.Increment(ref _latestRequestId);
			CancelActiveRequestCore();

			using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
			lock (_cancelLock)
			{
				if (_disposed) return null;
				_activeRequestCts = requestCts;
			}

			SeekPreviewPicture? UnlessSuperseded(SeekPreviewPicture picture)
			{
				if (!_disposed && requestId == Volatile.Read(ref _latestRequestId) && !requestCts.IsCancellationRequested) return picture;
				picture.Dispose();
				return null;
			}

			bool gateAcquired = false;
			try
			{
				double[]? keyframes = await Task.Run(() => GetOrReadKeyframes(normPath, lastWriteUtc.Ticks), requestCts.Token).ConfigureAwait(false);
				KeyframesReadForTests?.Invoke();
				long askedMs = SeekPreviewMath.ChoosePictureTimeMs(clampedTimeMs, keyframes, out double? snapKeyframe);
				long pictureTimeMs = askedMs;
				if (_earlierPictureTimes.TryGetValue((normPath, lastWriteUtc.Ticks, askedMs), out long earlierMs))
				{
					pictureTimeMs = earlierMs;
					snapKeyframe = null;
				}
				var cached = TryLoadStoredPicture(normPath, lastWriteUtc, pictureTimeMs);
				if (cached != null) return UnlessSuperseded(cached);

				var ffmpegPath = FfmpegBinaryResolver.GetFfmpegPath();
				if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
				{
					return null;
				}

				await _processGate.WaitAsync(requestCts.Token).ConfigureAwait(false);
				gateAcquired = true;

				if (_disposed || requestId != Volatile.Read(ref _latestRequestId) || requestCts.IsCancellationRequested)
				{
					return null;
				}

				var pictureBytes = await ExtractPictureAsync(
					ffmpegPath,
					BuildFfmpegArguments(normPath, pictureTimeMs / 1000.0, snapKeyframe),
					requestCts.Token).ConfigureAwait(false);
				// Behind the last picture of the file there is nothing to decode. A quarter of a second earlier is
				// still at most half a second from every place that the picture is for.
				for (int step = 1; step <= 2 && pictureBytes == null && pictureTimeMs > 0; step++)
				{
					pictureTimeMs = Math.Max(0L, askedMs - (step * SeekPreviewMath.HalfSecondMs / 2));
					cached = TryLoadStoredPicture(normPath, lastWriteUtc, pictureTimeMs);
					if (cached != null)
					{
						_earlierPictureTimes[(normPath, lastWriteUtc.Ticks, askedMs)] = pictureTimeMs;
						return UnlessSuperseded(cached);
					}
					pictureBytes = await ExtractPictureAsync(
						ffmpegPath,
						BuildFfmpegArguments(normPath, pictureTimeMs / 1000.0, snapKeyframeSeconds: null),
						requestCts.Token).ConfigureAwait(false);
				}

				if (_disposed || requestId != Volatile.Read(ref _latestRequestId) || pictureBytes == null)
				{
					return null;
				}
				if (pictureTimeMs != askedMs)
				{
					_earlierPictureTimes[(normPath, lastWriteUtc.Ticks, askedMs)] = pictureTimeMs;
				}
				string? cachePath = _cache?.ComputeSeekPreviewCachePath(normPath, lastWriteUtc, pictureTimeMs);

				Bitmap displayBitmap;
				Bitmap? bitmapForCache = null;
				try
				{
					using var ms = new MemoryStream(pictureBytes, writable: false);
					using var decoded = new Bitmap(ms);
					displayBitmap = new Bitmap(decoded);
					if (_cache != null && !string.IsNullOrEmpty(cachePath))
					{
						bitmapForCache = new Bitmap(decoded);
					}
				}
				catch (ArgumentException)
				{
					return null;
				}

				// Show first, store afterwards on a background thread.
				if (bitmapForCache != null && _cache != null && !string.IsNullOrEmpty(cachePath))
				{
					var cache = _cache;
					var targetCachePath = cachePath;
					var ct = _disposeCts.Token;
					_ = Task.Run(async () =>
					{
						try
						{
							byte[] pngBytes;
							using (bitmapForCache)
							using (var pngStream = new MemoryStream())
							{
								bitmapForCache.Save(pngStream, ImageFormat.Png);
								pngBytes = pngStream.ToArray();
							}
							await cache.StoreSeekPreviewPngAsync(targetCachePath, pngBytes, ct).ConfigureAwait(false);
						}
						catch (Exception ex)
						{
							Logger.Log(Logger.Level.Debug, $"Background seek preview save failed: {ex.Message}");
						}
					}, CancellationToken.None);
				}

				return new SeekPreviewPicture(displayBitmap, pictureTimeMs);
			}
			catch (OperationCanceledException)
			{
				return null;
			}
			catch (Exception ex) when (ex is TimeoutException or InvalidDataException or InvalidOperationException or IOException)
			{
				Logger.Log(Logger.Level.Debug, $"Seek preview extraction failed for {normPath} at {clampedTimeMs} ms: {ex.Message}");
				return null;
			}
			finally
			{
				if (gateAcquired) _processGate.Release();
				lock (_cancelLock)
				{
					if (ReferenceEquals(_activeRequestCts, requestCts))
					{
						_activeRequestCts = null;
					}
				}
			}
		}

		private SeekPreviewPicture? TryLoadStoredPicture(string normPath, DateTime lastWriteUtc, long pictureTimeMs)
		{
			var bitmap = _cache?.TryLoadSeekPreviewBitmap(_cache.ComputeSeekPreviewCachePath(normPath, lastWriteUtc, pictureTimeMs));
			return bitmap == null ? null : new SeekPreviewPicture(bitmap, pictureTimeMs);
		}

		private async Task<byte[]?> ExtractPictureAsync(string ffmpegPath, IReadOnlyList<string> args, CancellationToken cancellationToken)
		{
			UpdateMaxConcurrency(Interlocked.Increment(ref _activeProcessCount));
			try
			{
				var res = await FfmpegProcessRunner.RunForBytesAsync(
					ffmpegPath,
					args,
					MaxBmpBytes,
					ExtractTimeout,
					cancellationToken,
					priorityClass: ProcessPriorityClass.BelowNormal,
					onProcessStarted: pid =>
					{
						try
						{
							using var proc = Process.GetProcessById(pid);
							_lastProcessPriorityForTests = proc.PriorityClass;
						}
						catch
						{
							_lastProcessPriorityForTests = ProcessPriorityClass.BelowNormal;
						}
					}).ConfigureAwait(false);
				return res.ExitCode == 0 && res.StandardOutput.Length >= BmpHeaderBytes ? res.StandardOutput : null;
			}
			finally
			{
				Interlocked.Decrement(ref _activeProcessCount);
			}
		}

		private double[]? GetOrReadKeyframes(string normPath, long lastWriteTicks)
		{
			var key = (normPath, lastWriteTicks);
			if (_keyframeIndexCache.TryGetValue(key, out var cached))
			{
				return cached;
			}
			if (_keyframeIndexCache.Count >= 32)
			{
				_keyframeIndexCache.Clear();
			}
			var parsed = Mp4KeyframeIndex.TryReadKeyframeSeconds(normPath);
			_keyframeIndexCache[key] = parsed;
			return parsed;
		}

		private void UpdateMaxConcurrency(int current)
		{
			int observed;
			while (current > (observed = Volatile.Read(ref _maxConcurrentProcessesForTests)))
			{
				if (Interlocked.CompareExchange(ref _maxConcurrentProcessesForTests, current, observed) == observed)
				{
					break;
				}
			}
		}

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			CancelPending();
			try { _disposeCts.Cancel(); } catch { }
			_disposeCts.Dispose();
			// The gate stays: a request that ends just now still gives it back, and it holds nothing that has to be freed.
		}
	}
}
