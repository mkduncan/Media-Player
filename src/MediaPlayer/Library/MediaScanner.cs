using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FFMpegCore;
using FFMpegCore.Enums;

namespace MediaPlayer
{
	public sealed class MediaScanner : IDisposable
	{
		private static readonly object FfmpegLock = new();
		private bool _ffmpegConfigured;
		private readonly CancellationTokenSource _disposeCts = new();
		private bool _disposed;
		private readonly string? _ffmpegPath;
		private readonly Func<string, CancellationToken, Task<MediaProbeResult>> _probeFunc;
		private int _ffmpegMissingNotified;

		/// <summary>Raised at most once per scanner instance when <c>ffprobe</c> cannot be started.</summary>
		public event Action? FfmpegMissing;

		public MediaScanner(string? ffmpegPath = null)
			: this(ffmpegPath, FfmpegProcessRunner.AnalyseMediaAsync)
		{
		}

		internal MediaScanner(string? ffmpegPath, Func<string, CancellationToken, Task<MediaProbeResult>> probeFunc)
		{
			_ffmpegPath = ffmpegPath;
			_probeFunc = probeFunc ?? FfmpegProcessRunner.AnalyseMediaAsync;
			ConfigureFFmpegOnce(_ffmpegPath);
		}

		public async Task<List<VideoFileInfo>> ScanFilesAsync(
			IEnumerable<string> files,
			IProgress<ScanProgress>? progress,
			CancellationToken cancellationToken,
			Action<VideoFileInfo>? onFileScanned = null)
		{
			var fileList = files.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase)
				.Where(f => PathValidator.IsVideoFile(Path.GetExtension(f))).ToList();
			var total = fileList.Count;
			var results = new ConcurrentBag<VideoFileInfo>();
			int current = 0;
			int discovered = 0;

			await Parallel.ForEachAsync(fileList, new ParallelOptions
			{
				CancellationToken = cancellationToken,
				MaxDegreeOfParallelism = Constants.MaxConcurrentScans
			}, async (filePath, ct) =>
			{
				try
				{
					var info = GetQuickFileInfo(filePath);
					if (info == null) return;
					var diskDb = PersistentDiskDatabase.GetForDisk(filePath);
					var cached = await diskDb.GetCachedFileAsync(filePath).ConfigureAwait(false);
					if (cached != null)
					{
						Interlocked.Increment(ref discovered);
						results.Add(cached);
						onFileScanned?.Invoke(cached);
						progress?.Report(new ScanProgress(ScanStatus.LoadingFromDiskCache, Interlocked.Increment(ref current), total, discovered, "Loading from disk cache", filePath));
						return;
					}

					progress?.Report(new ScanProgress(ScanStatus.Probing, Interlocked.Increment(ref current), total, discovered, "Probing media", filePath));
					await ProbeMediaDetailsAsync(info, ct).ConfigureAwait(false);
					Interlocked.Increment(ref discovered);
					results.Add(info);
					// Probe failures are not cached, so they are retried once ffmpeg is available or the file is fixed.
					if (!info.ProbingError && !await diskDb.UpsertFileAsync(info).ConfigureAwait(false))
					{
						Logger.Log(Logger.Level.Warning, $"Disk cache write failed for {filePath}");
					}
					onFileScanned?.Invoke(info);
					progress?.Report(new ScanProgress(ScanStatus.Discovered, current, total, discovered, "Discovered", filePath));
				}
				catch (OperationCanceledException)
				{
					progress?.Report(new ScanProgress(ScanStatus.Error, current, total, discovered, "Canceled", filePath));
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Warning, $"Scan failed for {filePath}: {ex.Message}");
					progress?.Report(new ScanProgress(ScanStatus.Error, current, total, discovered, ex.Message, filePath));
				}
			}).ConfigureAwait(false);

			progress?.Report(new ScanProgress(ScanStatus.Completed, total, total, discovered, "Completed"));
			return results.OrderBy(r => r.Directory).ThenBy(r => r.Filename).ToList();
		}

		private static VideoFileInfo? GetQuickFileInfo(string filePath)
		{
			try
			{
				var info = new FileInfo(filePath);
				if (!info.Exists) return null;
				return new VideoFileInfo
				{
					FilePath = info.FullName,
					Filename = info.Name,
					Extension = info.Extension,
					Directory = info.DirectoryName ?? string.Empty,
					FileSize = info.Length,
					LastModified = info.LastWriteTimeUtc,
					LastAccessed = info.LastAccessTimeUtc,
					CreationDate = info.CreationTimeUtc,
					FileHash = ComputeQuickHash(info.FullName, info.Length, info.LastWriteTimeUtc)
				};
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Quick file info failed: {ex.Message}");
				return null;
			}
		}

		internal static string ComputeQuickHash(string path, long size, DateTime lastWrite)
		{
			using var sha = SHA256.Create();
			var data = Encoding.UTF8.GetBytes($"{path}|{size}|{lastWrite.Ticks}");
			var hash = sha.ComputeHash(data);
			return Convert.ToHexString(hash);
		}

		private async Task ProbeMediaDetailsAsync(VideoFileInfo info, CancellationToken cancellationToken)
		{
			MediaProbeResult? result = null;
			Exception? lastEx = null;
			for (int attempt = 0; attempt < Constants.FFmpegRetryAttempts; attempt++)
			{
				try
				{
					result = await _probeFunc(info.FilePath, cancellationToken).ConfigureAwait(false);
					break;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
				{
					// ffprobe executable is missing or cannot be started; retrying the same file will not help.
					lastEx = ex;
					if (Interlocked.Exchange(ref _ffmpegMissingNotified, 1) == 0)
					{
						FfmpegMissing?.Invoke();
					}
					break;
				}
				catch (Exception ex)
				{
					lastEx = ex;
				}
			}
			if (result == null)
			{
				info.ProbingError = true;
				info.ProbeErrorMessage = lastEx?.Message ?? "FFProbe failed";
				Logger.Log(Logger.Level.Debug, $"FFProbe failed for {info.FilePath}: {lastEx?.Message}");
				return;
			}

			info.DurationMs = result.DurationMs;
			info.FormatName = result.FormatName;
			info.Width = result.Width;
			info.Height = result.Height;
			info.FrameRate = result.FrameRate;
			info.VideoCodec = result.VideoCodec;
			info.VideoBitrate = result.VideoBitrate;
			info.PixelFormat = result.PixelFormat;
			info.AspectRatio = result.AspectRatio;
			if (result.HasAudio)
			{
				info.HasAudio = true;
				info.AudioChannels = result.AudioChannels;
				info.AudioSampleRate = result.AudioSampleRate;
				info.AudioBitrate = result.AudioBitrate;
				info.AudioCodec = result.AudioCodec;
			}
			if (!string.IsNullOrWhiteSpace(result.Title)) info.Title = result.Title;
			if (!string.IsNullOrWhiteSpace(result.Artist)) info.Artist = result.Artist;
			if (!string.IsNullOrWhiteSpace(result.Album)) info.Album = result.Album;
			if (!string.IsNullOrWhiteSpace(result.Genre)) info.Genre = result.Genre;
			if (!string.IsNullOrWhiteSpace(result.Comment)) info.Comment = result.Comment;
			foreach (var tag in result.Tags)
			{
				info.Metadata[tag.Key] = tag.Value;
			}
			info.LastScanned = DateTime.UtcNow;
		}

		private void ConfigureFFmpegOnce(string? ffmpegPath)
		{
			if (_ffmpegConfigured) return;
			lock (FfmpegLock)
			{
				if (_ffmpegConfigured) return;
				try
				{
					if (!string.IsNullOrWhiteSpace(ffmpegPath) && Directory.Exists(ffmpegPath))
					{
						GlobalFFOptions.Configure(new FFOptions { BinaryFolder = ffmpegPath });
					}
					_ffmpegConfigured = true;
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Warning, $"FFmpeg configuration failed: {ex.Message}");
					_ffmpegConfigured = true;
				}
			}
		}

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			try { _disposeCts.Cancel(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to cancel dispose token: {ex.Message}"); }
			try { _disposeCts.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose token source: {ex.Message}"); }
		}
	}
}
