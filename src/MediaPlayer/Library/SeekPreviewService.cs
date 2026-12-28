using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	internal static class SeekPreviewMath
	{
		internal const long MinKeyboardStepMs = 1_000L;
		internal const long MaxKeyboardStepMs = 60_000L;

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
	}

	/// <summary>
	/// Extracts seek-bar preview pictures on demand (never in advance) using at most one
	/// below-normal-priority FFmpeg process at a time. A newer request immediately cancels and
	/// stops any older process. Pictures are returned immediately for display and persisted to
	/// <c>thumbnails\seek</c> asynchronously afterwards.
	/// </summary>
	internal sealed class SeekPreviewService : IDisposable
	{
		private const double KeyframeSnapToleranceSeconds = 0.485;
		private const long MaxBmpBytes = 8L * 1024 * 1024;
		private static readonly TimeSpan ExtractTimeout = TimeSpan.FromSeconds(5);

		// Upright, right shape (no padding), fast bilinear downscale. FFmpeg auto-rotates Display Matrix before -vf.
		internal static readonly string PreviewScaleFilter = string.Create(
			CultureInfo.InvariantCulture,
			$"scale=w='max(2,trunc(min({Constants.SeekPreviewMaxWidth},{Constants.SeekPreviewMaxHeight}*dar)/2)*2)':h='max(2,trunc(min({Constants.SeekPreviewMaxHeight},{Constants.SeekPreviewMaxWidth}/dar)/2)*2)':flags=fast_bilinear,setsar=1");

		private readonly ThumbnailCache? _cache;
		private readonly SemaphoreSlim _processGate = new(1, 1);
		private readonly object _cancelLock = new();
		private readonly ConcurrentDictionary<(string Path, long Ticks), double[]?> _keyframeIndexCache = new();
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
				"-threads", "2"
			};

			if (snapKeyframeSeconds.HasValue)
			{
				double seekSec = snapKeyframeSeconds.Value > 0.0005
					? snapKeyframeSeconds.Value + 0.0005
					: 0.0;
				args.Add("-noaccurate_seek");
				args.Add("-ss");
				args.Add(seekSec.ToString("F6", CultureInfo.InvariantCulture));
			}
			else
			{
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
		/// Returns an upright preview bitmap for <paramref name="timeMs"/> (caller owns and must dispose it),
		/// or <see langword="null"/> if superseded, canceled, or FFmpeg is unavailable.
		/// </summary>
		internal async Task<Bitmap?> RequestPreviewAsync(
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

			string? cachePath = _cache?.ComputeSeekPreviewCachePath(normPath, lastWriteUtc, clampedTimeMs);
			if (!string.IsNullOrEmpty(cachePath))
			{
				var cachedBitmap = _cache!.TryLoadSeekPreviewBitmap(cachePath);
				if (cachedBitmap != null)
				{
					return cachedBitmap;
				}
			}

			var ffmpegPath = FfmpegBinaryResolver.GetFfmpegPath();
			if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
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

			bool gateAcquired = false;
			try
			{
				await _processGate.WaitAsync(requestCts.Token).ConfigureAwait(false);
				gateAcquired = true;

				if (_disposed || requestId != Volatile.Read(ref _latestRequestId) || requestCts.IsCancellationRequested)
				{
					return null;
				}

				double targetSeconds = clampedTimeMs / 1000.0;
				double[]? keyframes = await Task.Run(() => GetOrReadKeyframes(normPath, lastWriteUtc.Ticks), requestCts.Token).ConfigureAwait(false);
				double? snapKeyframe = Mp4KeyframeIndex.FindNearestWithin(keyframes, targetSeconds, KeyframeSnapToleranceSeconds);
				var args = BuildFfmpegArguments(normPath, targetSeconds, snapKeyframe);

				int current = Interlocked.Increment(ref _activeProcessCount);
				UpdateMaxConcurrency(current);
				FfmpegProcessRunner.ProcessBytesResult res;
				try
				{
					res = await FfmpegProcessRunner.RunForBytesAsync(
						ffmpegPath,
						args,
						MaxBmpBytes,
						ExtractTimeout,
						requestCts.Token,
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
				}
				finally
				{
					Interlocked.Decrement(ref _activeProcessCount);
				}

				if (_disposed || requestId != Volatile.Read(ref _latestRequestId) || res.ExitCode != 0 || res.StandardOutput.Length < 54)
				{
					return null;
				}

				Bitmap displayBitmap;
				Bitmap? bitmapForCache = null;
				try
				{
					using var ms = new MemoryStream(res.StandardOutput, writable: false);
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

				return displayBitmap;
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
			_processGate.Dispose();
		}
	}
}
