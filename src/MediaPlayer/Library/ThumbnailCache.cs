using System;
using System.Collections.Generic;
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
		private readonly SemaphoreSlim _semaphore;
		private readonly CancellationTokenSource _disposeCts = new();
		private bool _disposed;
		private int _ffmpegMissingNotified;

		/// <summary>Raised at most once per cache instance when <c>ffmpeg</c> cannot be started.</summary>
		public event Action? FfmpegMissing;

		public ThumbnailCache(string cacheDirectory)
		{
			_cacheDirectory = cacheDirectory;
			Directory.CreateDirectory(_cacheDirectory);
			_semaphore = new SemaphoreSlim(Math.Max(1, Constants.MaxConcurrentScans));
		}

		public string CacheDirectory => _cacheDirectory;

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
				await GenerateAndCacheThumbnailAsync(info.FilePath, thumbPath, cancellationToken).ConfigureAwait(false);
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
				foreach (var file in new DirectoryInfo(_cacheDirectory).EnumerateFiles("*.png"))
				{
					cancellationToken.ThrowIfCancellationRequested();
					count++;
					total += file.Length;
				}
				return (count, total);
			}, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>Deletes every cached thumbnail. Returns how many files could not be deleted (for example,
		/// one that is being written).</summary>
		public async Task<int> DeleteAllAsync(CancellationToken cancellationToken = default)
		{
			if (_disposed || !Directory.Exists(_cacheDirectory)) return 0;
			return await Task.Run(() =>
			{
				var failed = 0;
				foreach (var file in Directory.GetFiles(_cacheDirectory))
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
				return failed;
			}, cancellationToken).ConfigureAwait(false);
		}

		public async Task<int> PruneDiskCacheAsync(CancellationToken cancellationToken = default)
		{
			if (_disposed || !Directory.Exists(_cacheDirectory)) return 0;
			return await Task.Run(() =>
			{
				var before = Directory.EnumerateFiles(_cacheDirectory, "*.png").Count();
				EnforceDiskCapCore();
				var after = Directory.EnumerateFiles(_cacheDirectory, "*.png").Count();
				return Math.Max(0, before - after);
			}, cancellationToken).ConfigureAwait(false);
		}

		private async Task GenerateAndCacheThumbnailAsync(string filePath, string outputPath, CancellationToken cancellationToken)
		{
			bool acquired = false;
			try
			{
				if (!File.Exists(filePath)) return;
				await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
				acquired = true;
				if (File.Exists(outputPath)) return;

				// Write to a temporary file so a killed ffmpeg never leaves a truncated PNG that looks cached.
				var tempPath = outputPath + ".partial.png";
				var args = new[]
				{
					"-loglevel", "error",
					"-y",
					"-ss", "1",
					"-i", filePath,
					"-frames:v", "1",
					"-vf", $"scale={Constants.ThumbnailWidth}:{Constants.ThumbnailHeight}",
					"-f", "image2",
					tempPath
				};
				try
				{
					await FfmpegProcessRunner.RunFfmpegAsync(args, cancellationToken).ConfigureAwait(false);
					if (File.Exists(tempPath) && new FileInfo(tempPath).Length > 0)
					{
						File.Move(tempPath, outputPath, overwrite: true);
					}
				}
				finally
				{
					if (File.Exists(tempPath)) File.Delete(tempPath);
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
			}
		}

		private async Task EnforceDiskCapAsync(CancellationToken cancellationToken)
		{
			await Task.Run(EnforceDiskCapCore, cancellationToken).ConfigureAwait(false);
		}

		private void EnforceDiskCapCore()
		{
			if (!Directory.Exists(_cacheDirectory)) return;
			long maxBytes = (long)Constants.MaxThumbnailDiskCacheMegabytes * 1024L * 1024L;
			var files = Directory.EnumerateFiles(_cacheDirectory, "*.png")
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
			if (total <= maxBytes) return;

			foreach (var file in files)
			{
				if (total <= maxBytes) break;
				try
				{
					File.Delete(file.path);
					total -= file.Item2;
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Thumbnail eviction failed: {ex.Message}");
				}
			}
		}

		private static void TouchThumbnailFile(string path)
		{
			try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { }
		}

		private static string ComputeFileHash(string filePath, DateTime lastWrite)
		{
			using var sha = SHA256.Create();
			var data = Encoding.UTF8.GetBytes($"{filePath}|{lastWrite.Ticks}");
			return Convert.ToHexString(sha.ComputeHash(data));
		}

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			try { _disposeCts.Cancel(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to cancel dispose token: {ex.Message}"); }
			try { _disposeCts.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose token source: {ex.Message}"); }
			try { _semaphore.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose semaphore: {ex.Message}"); }
		}
	}
}
