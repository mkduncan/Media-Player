using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	public sealed class ThumbnailCache : IDisposable
	{
		private readonly string _cacheDirectory;
		private readonly string _seekCacheDirectory;
		private readonly SemaphoreSlim _semaphore;
		private readonly ConcurrentDictionary<string, SemaphoreSlim> _pathLocks = new(StringComparer.OrdinalIgnoreCase);
		private readonly Func<IEnumerable<string>, CancellationToken, Task> _runFfmpegAsync;
		private readonly long _maxDiskBytes;
		private readonly long _maxSeekDiskBytes;
		private long _lastSeekPruneTick;
		private bool _disposed;
		private int _ffmpegMissingNotified;

		// The whole picture in its own shape, large enough to be shown turned as well. The key names this, so that a
		// thumbnail that an older version stretched or stored with bars is made again.
		private const string KeyPrefix = "whole";
		private const string SeekKeyPrefix = "seek2";
		private static readonly string ThumbnailFilter = string.Create(System.Globalization.CultureInfo.InvariantCulture,
			$"scale=w='max(2,min({Constants.ThumbnailWidth},{Constants.ThumbnailWidth}*dar))':h='max(2,min({Constants.ThumbnailWidth},{Constants.ThumbnailWidth}/dar))',setsar=1");

		/// <summary>Raised at most once per cache instance when <c>ffmpeg</c> cannot be started.</summary>
		public event Action? FfmpegMissing;

		public ThumbnailCache(string cacheDirectory)
			: this(
				cacheDirectory,
				FfmpegProcessRunner.RunFfmpegAsync,
				(long)Constants.MaxThumbnailDiskCacheMegabytes * 1024L * 1024L,
				(long)Constants.MaxSeekThumbnailDiskCacheMegabytes * 1024L * 1024L)
		{
		}

		internal ThumbnailCache(
			string cacheDirectory,
			Func<IEnumerable<string>, CancellationToken, Task> runFfmpegAsync,
			long? maxDiskBytes = null,
			long? maxSeekDiskBytes = null)
		{
			_cacheDirectory = cacheDirectory;
			_seekCacheDirectory = Path.Combine(_cacheDirectory, "seek");
			Directory.CreateDirectory(_cacheDirectory);
			_semaphore = new SemaphoreSlim(Math.Max(1, Constants.MaxConcurrentScans));
			_runFfmpegAsync = runFfmpegAsync ?? FfmpegProcessRunner.RunFfmpegAsync;
			_maxDiskBytes = maxDiskBytes ?? (long)Constants.MaxThumbnailDiskCacheMegabytes * 1024L * 1024L;
			_maxSeekDiskBytes = maxSeekDiskBytes ?? (long)Constants.MaxSeekThumbnailDiskCacheMegabytes * 1024L * 1024L;
		}

		public string CacheDirectory => _cacheDirectory;
		public string SeekCacheDirectory => _seekCacheDirectory;

		/// <summary>
		/// Gets the path to a cached thumbnail for the given video file.
		/// </summary>
		public async Task<string?> GetThumbnailPathAsync(VideoFileInfo info, CancellationToken cancellationToken)
		{
			if (_disposed) return null;
			try
			{
				var thumbName = ComputeFileHash(info.FilePath, info.LastModified) + ".png";
				var thumbPath = Path.Combine(_cacheDirectory, thumbName);
				if (File.Exists(thumbPath))
				{
					TouchThumbnailFile(thumbPath);
					return thumbPath;
				}
				await GenerateAndCacheThumbnailAsync(info.FilePath, info.DurationMs, thumbPath, cancellationToken).ConfigureAwait(false);
				if (File.Exists(thumbPath))
				{
					await EnforceDiskCapAsync(cancellationToken).ConfigureAwait(false);
					return thumbPath;
				}
				return null;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Thumbnail retrieval failed: {ex.Message}");
				return null;
			}
		}

		public async Task<(int Count, long Bytes)> GetDiskUsageAsync(CancellationToken cancellationToken = default)
		{
			if (_disposed || !Directory.Exists(_cacheDirectory)) return (0, 0);
			return await Task.Run(() =>
			{
				var count = 0;
				long total = 0;
				foreach (var dir in EnumerateCacheFolders())
				{
					foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*.png"))
					{
						cancellationToken.ThrowIfCancellationRequested();
						count++;
						total += file.Length;
					}
				}
				return (count, total);
			}, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>Deletes every cached thumbnail (including seek-bar preview pictures in <c>thumbnails\seek</c>).
		/// Returns how many files could not be deleted (for example, one that is being written).</summary>
		public async Task<int> DeleteAllAsync(CancellationToken cancellationToken = default)
		{
			if (_disposed || !Directory.Exists(_cacheDirectory)) return 0;
			return await Task.Run(() =>
			{
				var failed = 0;
				foreach (var dir in EnumerateCacheFolders())
				{
					foreach (var file in Directory.GetFiles(dir))
					{
						cancellationToken.ThrowIfCancellationRequested();
						try
						{
							File.Delete(file);
						}
						catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
						{
							failed++;
							Logger.Log(Logger.Level.Debug, $"Couldn't delete thumbnail {Path.GetFileName(file)}: {ex.Message}");
						}
					}
				}
				return failed;
			}, cancellationToken).ConfigureAwait(false);
		}

		public async Task<int> PruneDiskCacheAsync(CancellationToken cancellationToken = default)
		{
			if (_disposed || !Directory.Exists(_cacheDirectory)) return 0;
			return await Task.Run(() =>
			{
				int removed = EnforceDiskCapForDirectory(_cacheDirectory, _maxDiskBytes);
				removed += EnforceDiskCapForDirectory(_seekCacheDirectory, _maxSeekDiskBytes);
				return removed;
			}, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>The path of the stored picture that was made for <paramref name="pictureTimeMs"/> (see <see cref="SeekPreviewMath.ChoosePictureTimeMs"/>).</summary>
		internal string ComputeSeekPreviewCachePath(string filePath, DateTime lastWriteUtc, long pictureTimeMs)
		{
			var name = ComputeSeekPreviewHash(filePath, lastWriteUtc, pictureTimeMs) + ".png";
			return Path.Combine(_seekCacheDirectory, name);
		}

		internal static string ComputeSeekPreviewHash(string filePath, DateTime lastWriteUtc, long pictureTimeMs)
		{
			using var sha = SHA256.Create();
			var data = Encoding.UTF8.GetBytes($"{SeekKeyPrefix}|{filePath}|{lastWriteUtc.Ticks}|{pictureTimeMs}");
			return Convert.ToHexString(sha.ComputeHash(data));
		}

		internal Bitmap? TryLoadSeekPreviewBitmap(string cachePath)
		{
			if (_disposed || string.IsNullOrWhiteSpace(cachePath) || !File.Exists(cachePath)) return null;
			try
			{
				var bytes = File.ReadAllBytes(cachePath);
				if (bytes.Length == 0) return null;
				TouchThumbnailFile(cachePath);
				using var ms = new MemoryStream(bytes, writable: false);
				using var img = new Bitmap(ms);
				return new Bitmap(img);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
			{
				return null;
			}
		}

		internal async Task StoreSeekPreviewPngAsync(string cachePath, byte[] pngBytes, CancellationToken cancellationToken = default)
		{
			if (_disposed || pngBytes == null || pngBytes.Length == 0) return;
			try
			{
				Directory.CreateDirectory(_seekCacheDirectory);
				var tempPath = $"{cachePath}.{Guid.NewGuid():N}.partial.png";
				try
				{
					await File.WriteAllBytesAsync(tempPath, pngBytes, cancellationToken).ConfigureAwait(false);
					if (!_disposed && File.Exists(tempPath))
					{
						File.Move(tempPath, cachePath, overwrite: true);
					}
				}
				finally
				{
					try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { }
				}

				long now = Environment.TickCount64;
				long prev = Interlocked.Read(ref _lastSeekPruneTick);
				if (now - prev >= 10_000 || _maxSeekDiskBytes < 10L * 1024 * 1024)
				{
					if (Interlocked.CompareExchange(ref _lastSeekPruneTick, now, prev) == prev)
					{
						EnforceDiskCapForDirectory(_seekCacheDirectory, _maxSeekDiskBytes);
					}
				}
			}
			catch (OperationCanceledException)
			{
				// Shutting down or canceled.
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Debug, $"Seek preview cache write failed: {ex.Message}");
			}
		}

		private IEnumerable<string> EnumerateCacheFolders()
		{
			if (Directory.Exists(_cacheDirectory)) yield return _cacheDirectory;
			if (Directory.Exists(_seekCacheDirectory)) yield return _seekCacheDirectory;
		}

		private async Task GenerateAndCacheThumbnailAsync(string filePath, long durationMs, string outputPath, CancellationToken cancellationToken)
		{
			// D-6b: Deduplicate concurrent scroll-time + background coordinator requests for the same
			// thumbnail path and use a unique per-attempt temp filename so concurrent callers never collide.
			var pathLock = _pathLocks.GetOrAdd(outputPath, _ => new SemaphoreSlim(1, 1));
			bool pathAcquired = false;
			bool acquired = false;
			try
			{
				if (!File.Exists(filePath)) return;
				await pathLock.WaitAsync(cancellationToken).ConfigureAwait(false);
				pathAcquired = true;
				if (File.Exists(outputPath)) return;

				await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
				acquired = true;
				if (File.Exists(outputPath)) return;

				// Write to a unique temporary file so a killed ffmpeg or concurrent caller never leaves a truncated PNG or races on rename.
				var tempPath = $"{outputPath}.{Guid.NewGuid():N}.partial.png";
				var seekSeconds = durationMs is > 0 and < 1500 ? "0" : "1";
				var args = new[]
				{
					"-loglevel", "error",
					"-y",
					"-ss", seekSeconds,
					"-i", filePath,
					"-frames:v", "1",
					"-vf", ThumbnailFilter,
					"-f", "image2",
					tempPath
				};
				try
				{
					await _runFfmpegAsync(args, cancellationToken).ConfigureAwait(false);
					if (File.Exists(tempPath) && new FileInfo(tempPath).Length > 0)
					{
						File.Move(tempPath, outputPath, overwrite: true);
					}
				}
				finally
				{
					try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { }
				}
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
			{
				Logger.Log(Logger.Level.Debug, $"ffmpeg unavailable for thumbnail generation: {ex.Message}");
				if (Interlocked.Exchange(ref _ffmpegMissingNotified, 1) == 0)
				{
					FfmpegMissing?.Invoke();
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Thumbnail generation failed: {ex.Message}");
			}
			finally
			{
				if (acquired) _semaphore.Release();
				if (pathAcquired) pathLock.Release();
			}
		}

		private async Task EnforceDiskCapAsync(CancellationToken cancellationToken)
		{
			await Task.Run(EnforceDiskCapCore, cancellationToken).ConfigureAwait(false);
		}

		private void EnforceDiskCapCore() => EnforceDiskCapForDirectory(_cacheDirectory, _maxDiskBytes);

		private static int EnforceDiskCapForDirectory(string directory, long maxBytes)
		{
			if (!Directory.Exists(directory)) return 0;
			var files = Directory.EnumerateFiles(directory, "*.png")
				.Where(p => !p.EndsWith(".partial.png", StringComparison.OrdinalIgnoreCase))
				.Select(path =>
				{
					try
					{
						var info = new FileInfo(path);
						return (path, info.Length, info.LastAccessTimeUtc);
					}
					catch
					{
						return (path, 0L, DateTime.MaxValue);
					}
				})
				.OrderBy(f => f.Item3)
				.ToList();

			long total = files.Sum(f => f.Item2);
			if (total <= maxBytes) return 0;

			int removed = 0;
			foreach (var file in files)
			{
				if (total <= maxBytes) break;
				try
				{
					File.Delete(file.path);
					total -= file.Item2;
					removed++;
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Thumbnail eviction failed: {ex.Message}");
				}
			}
			return removed;
		}

		/// <summary>Turns <paramref name="stored"/> as the user has chosen and puts black beside or above it.</summary>
		internal static Bitmap CreateShownThumbnail(Image stored, VideoRotation rotation)
		{
			stored.RotateFlip(VideoOrientationTransform.ToRotateFlipType(VideoOrientationTransform.FromUserRotation(rotation)));
			double scale = Math.Min((double)Constants.ThumbnailWidth / stored.Width, (double)Constants.ThumbnailHeight / stored.Height);
			int width = Math.Max(1, (int)Math.Round(stored.Width * scale));
			int height = Math.Max(1, (int)Math.Round(stored.Height * scale));
			var shown = new Bitmap(Constants.ThumbnailWidth, Constants.ThumbnailHeight);
			using var graphics = Graphics.FromImage(shown);
			graphics.Clear(Color.Black);
			graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
			graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
			graphics.DrawImage(stored, (shown.Width - width) / 2, (shown.Height - height) / 2, width, height);
			return shown;
		}

		private static void TouchThumbnailFile(string path)
		{
			try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { }
		}

		private static string ComputeFileHash(string filePath, DateTime lastWrite)
		{
			using var sha = SHA256.Create();
			var data = Encoding.UTF8.GetBytes($"{KeyPrefix}|{filePath}|{lastWrite.Ticks}");
			return Convert.ToHexString(sha.ComputeHash(data));
		}

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			try { _semaphore.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose semaphore: {ex.Message}"); }
		}
	}
}
