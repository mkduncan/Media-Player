using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed class MediaScanner : IDisposable
	{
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
			FfmpegBinaryResolver.Initialize(_ffmpegPath);
		}

		internal readonly record struct FastFileStat(
			string FullPath,
			string Name,
			string Extension,
			string Directory,
			long Length,
			DateTime LastWriteTimeUtc,
			DateTime LastAccessTimeUtc,
			DateTime CreationTimeUtc);

		/// <summary>The files directly in the directory. Throws when it cannot be read.</summary>
		internal static IEnumerable<FastFileStat> EnumerateFileStats(string directory) =>
			new FileSystemEnumerable<FastFileStat>(
				directory,
				(ref FileSystemEntry e) =>
				{
					var name = e.FileName.ToString();
					return new FastFileStat(
						Path.Combine(directory, name),
						name,
						Path.GetExtension(name),
						directory,
						e.Length,
						e.LastWriteTimeUtc.UtcDateTime,
						e.LastAccessTimeUtc.UtcDateTime,
						e.CreationTimeUtc.UtcDateTime);
				},
				new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false })
			{
				ShouldIncludePredicate = static (ref FileSystemEntry e) => !e.IsDirectory
			};

		internal static Dictionary<string, FastFileStat> EnumerateDirectoryFileStats(IEnumerable<string> directories)
		{
			var stats = new Dictionary<string, FastFileStat>(StringComparer.OrdinalIgnoreCase);
			var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var rawDir in directories)
			{
				if (string.IsNullOrWhiteSpace(rawDir) || !seenDirs.Add(rawDir)) continue;
				try
				{
					if (!Directory.Exists(rawDir)) continue;
					foreach (var entry in EnumerateFileStats(rawDir))
					{
						stats[entry.FullPath] = entry;
					}
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Debug, $"Directory stat enumeration failed for {rawDir}: {ex.Message}");
				}
			}

			return stats;
		}

		public Task<List<VideoFileInfo>> ScanFilesAsync(
			IEnumerable<string> files,
			IProgress<ScanProgress>? progress,
			CancellationToken cancellationToken,
			Action<VideoFileInfo>? onFileScanned = null) =>
			ScanFilesAsync(files, progress, cancellationToken, onFileScanned, precomputedStats: null, onBatchScanned: null);

		internal async Task<List<VideoFileInfo>> ScanFilesAsync(
			IEnumerable<string> files,
			IProgress<ScanProgress>? progress,
			CancellationToken cancellationToken,
			Action<VideoFileInfo>? onFileScanned,
			IReadOnlyDictionary<string, FastFileStat>? precomputedStats,
			Action<IReadOnlyList<VideoFileInfo>>? onBatchScanned = null)
		{
			var fileList = files.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase)
				.Where(f => PathValidator.IsVideoFile(Path.GetExtension(f))).ToList();
			var total = fileList.Count;
			if (total == 0)
			{
				progress?.Report(new ScanProgress(ScanStatus.Completed, 0, 0, 0, UiStrings.Get("Scan_Completed")));
				return new List<VideoFileInfo>();
			}

			// Batch-stat any directory with >= 4 unstated entries so cache checks skip per-file FileInfo syscalls.
			var missingPerDir = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var fp in fileList)
			{
				if (precomputedStats != null && precomputedStats.ContainsKey(fp)) continue;
				var dir = Path.GetDirectoryName(fp);
				if (string.IsNullOrEmpty(dir)) continue;
				missingPerDir.TryGetValue(dir, out int n);
				missingPerDir[dir] = n + 1;
			}

			Dictionary<string, FastFileStat>? statsMap = null;
			var dirsToEnum = missingPerDir.Where(kv => kv.Value >= 4).Select(kv => kv.Key).ToList();
			if (dirsToEnum.Count > 0)
			{
				var enumerated = EnumerateDirectoryFileStats(dirsToEnum);
				if (precomputedStats != null && precomputedStats.Count > 0)
				{
					foreach (var kv in precomputedStats)
					{
						enumerated[kv.Key] = kv.Value;
					}
				}
				statsMap = enumerated;
			}

			IReadOnlyDictionary<string, FastFileStat>? effectiveStats = statsMap ?? precomputedStats;
			Dictionary<string, DateTime>? lastWriteMap = null;
			if (effectiveStats != null && effectiveStats.Count > 0)
			{
				lastWriteMap = new Dictionary<string, DateTime>(effectiveStats.Count, StringComparer.OrdinalIgnoreCase);
				foreach (var kv in effectiveStats)
				{
					lastWriteMap[kv.Key] = kv.Value.LastWriteTimeUtc;
				}
			}

			var byVolume = new Dictionary<PersistentDiskDatabase, List<string>>();
			foreach (var fp in fileList)
			{
				var diskDb = PersistentDiskDatabase.GetForDisk(fp);
				if (!byVolume.TryGetValue(diskDb, out var list))
				{
					list = new List<string>();
					byVolume[diskDb] = list;
				}
				list.Add(fp);
			}

			var allHits = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
			foreach (var kv in byVolume)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var volHits = await kv.Key.GetCachedFilesBatchAsync(kv.Value, lastWriteMap).ConfigureAwait(false);
				foreach (var hit in volHits)
				{
					allHits[hit.Key] = hit.Value;
				}
			}

			var results = new ConcurrentBag<VideoFileInfo>();
			var cacheHits = new List<VideoFileInfo>(allHits.Count);
			var misses = new List<string>(Math.Max(0, total - allHits.Count));
			foreach (var fp in fileList)
			{
				if (allHits.TryGetValue(fp, out var cached))
				{
					cacheHits.Add(cached);
				}
				else
				{
					misses.Add(fp);
				}
			}

			int current = 0;
			int discovered = 0;
			if (cacheHits.Count > 0)
			{
				for (int i = 0; i < cacheHits.Count; i++)
				{
					var cached = cacheHits[i];
					results.Add(cached);
					discovered++;
					current++;
					if (onBatchScanned == null)
					{
						onFileScanned?.Invoke(cached);
					}
					if ((i & 63) == 0 || i == cacheHits.Count - 1)
					{
						progress?.Report(new ScanProgress(ScanStatus.LoadingFromDiskCache, current, total, discovered, UiStrings.Get("Scan_LoadingFromDiskCache"), cached.FilePath));
					}
				}
				onBatchScanned?.Invoke(cacheHits);
			}

			if (misses.Count > 0)
			{
				await Parallel.ForEachAsync(misses, new ParallelOptions
				{
					CancellationToken = cancellationToken,
					MaxDegreeOfParallelism = Constants.MaxConcurrentScans
				}, async (filePath, ct) =>
				{
					try
					{
						var info = effectiveStats != null && effectiveStats.TryGetValue(filePath, out var stat)
							? CreateQuickFileInfoFromStat(stat)
							: GetQuickFileInfo(filePath);
						if (info == null) return;
						var diskDb = PersistentDiskDatabase.GetForDisk(filePath);

						progress?.Report(new ScanProgress(ScanStatus.Probing, Interlocked.Increment(ref current), total, discovered, UiStrings.Get("Scan_ProbingMedia"), filePath));
						await ProbeMediaDetailsAsync(info, ct).ConfigureAwait(false);
						Interlocked.Increment(ref discovered);
						results.Add(info);
						// Probe failures are not cached, so they are retried once ffmpeg is available or the file is fixed.
						if (!info.ProbingError && !await diskDb.UpsertFileAsync(info).ConfigureAwait(false))
						{
							Logger.Log(Logger.Level.Warning, $"Disk cache write failed for {filePath}");
						}
						onFileScanned?.Invoke(info);
						progress?.Report(new ScanProgress(ScanStatus.Discovered, current, total, discovered, UiStrings.Get("Scan_Discovered"), filePath));
					}
					catch (OperationCanceledException)
					{
						progress?.Report(new ScanProgress(ScanStatus.Error, current, total, discovered, UiStrings.Get("Scan_Canceled"), filePath));
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Warning, $"Scan failed for {filePath}: {ex.Message}");
						progress?.Report(new ScanProgress(ScanStatus.Error, current, total, discovered, UiStrings.Get("Scan_ErrorFailed"), filePath));
					}
				}).ConfigureAwait(false);
			}

			progress?.Report(new ScanProgress(ScanStatus.Completed, total, total, discovered, UiStrings.Get("Scan_Completed")));
			return results.OrderBy(r => r.Directory).ThenBy(r => r.Filename).ToList();
		}

		private static VideoFileInfo CreateQuickFileInfoFromStat(FastFileStat stat) => new()
		{
			FilePath = stat.FullPath,
			Filename = stat.Name,
			Extension = stat.Extension,
			Directory = stat.Directory,
			FileSize = stat.Length,
			LastModified = stat.LastWriteTimeUtc,
			LastAccessed = stat.LastAccessTimeUtc,
			CreationDate = stat.CreationTimeUtc,
			FileHash = ComputeQuickHash(stat.FullPath, stat.Length, stat.LastWriteTimeUtc)
		};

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

		internal const string ProbeErrorCodeFailed = "probe_failed";
		internal const string ProbeErrorCodeFfmpegMissing = "ffprobe_missing";
		internal const string ProbeErrorCodeTimeout = "probe_timeout";
		internal const string ProbeErrorCodeAccessDenied = "access_denied";

		internal static string GetProbeErrorCode(Exception? ex) => ex switch
		{
			FileNotFoundException or System.ComponentModel.Win32Exception => ProbeErrorCodeFfmpegMissing,
			TimeoutException => ProbeErrorCodeTimeout,
			UnauthorizedAccessException => ProbeErrorCodeAccessDenied,
			_ => ProbeErrorCodeFailed
		};

		internal static string FormatProbeErrorForDisplay(string? storedError)
		{
			if (string.IsNullOrWhiteSpace(storedError))
			{
				return string.Empty;
			}

			return storedError switch
			{
				ProbeErrorCodeFfmpegMissing => UiStrings.Get("Scan_ProbeFfmpegMissing"),
				ProbeErrorCodeTimeout => UiStrings.Get("Scan_ProbeTimeout"),
				ProbeErrorCodeAccessDenied => UiStrings.Get("Scan_ProbeAccessDenied"),
				_ => UiStrings.Get("Scan_ProbeFailed")
			};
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
				info.ProbeErrorMessage = GetProbeErrorCode(lastEx);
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

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
		}
	}
}
