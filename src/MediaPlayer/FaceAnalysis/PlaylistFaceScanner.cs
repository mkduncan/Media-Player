using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>One decoded video frame sampled for offline face analysis.</summary>
	public sealed class SampledVideoFrame : IDisposable
	{
		public SampledVideoFrame(int frameIndex, long timestampMs, Bitmap bitmap)
		{
			FrameIndex = frameIndex;
			TimestampMs = timestampMs;
			Bitmap = bitmap;
		}

		public int FrameIndex { get; }
		public long TimestampMs { get; }
		public Bitmap Bitmap { get; }

		public void Dispose() => Bitmap.Dispose();
	}

	/// <summary>Extracts representative still frames across a video file for batch face scanning.</summary>
	public interface IVideoFrameExtractor
	{
		Task<IReadOnlyList<SampledVideoFrame>> ExtractFramesAsync(
			string videoPath,
			long durationMs,
			int maxFrames,
			CancellationToken cancellationToken);

		/// <summary>
		/// Streams decoded frames one at a time to <paramref name="onFrameAsync"/> and disposes each frame
		/// immediately after the callback completes so long-video scans stay within bounded bitmap memory (D-11).
		/// </summary>
		async Task ExtractFramesStreamingAsync(
			string videoPath,
			long durationMs,
			int maxFrames,
			Func<SampledVideoFrame, int, Task> onFrameAsync,
			CancellationToken cancellationToken)
		{
			var frames = await ExtractFramesAsync(videoPath, durationMs, maxFrames, cancellationToken).ConfigureAwait(false);
			try
			{
				for (int i = 0; i < frames.Count; i++)
				{
					cancellationToken.ThrowIfCancellationRequested();
					await onFrameAsync(frames[i], frames.Count).ConfigureAwait(false);
				}
			}
			finally
			{
				foreach (var frame in frames)
				{
					frame.Dispose();
				}
			}
		}
	}

	/// <summary>Reads and persists cached <see cref="VideoFileInfo"/> records carrying face-scan metadata.</summary>
	public interface IFaceMetadataStore
	{
		Task<VideoFileInfo?> GetCachedFileAsync(string filePath);
		Task<VideoFileInfo?> GetCachedFileAsync(string filePath, string? fileHash) => GetCachedFileAsync(filePath);
		Task SaveFileAsync(VideoFileInfo file);
	}

	public sealed record PlaylistFaceScanProgress(
		int Completed,
		int Total,
		int Scanned,
		int Skipped,
		int Failed,
		string CurrentFilename,
		string Message,
		int CurrentVideoFrame = 0,
		int CurrentVideoTotalFrames = 0);

	public sealed record PlaylistFaceScanSummary(
		int TotalVideos,
		int ScannedCount,
		int SkippedCount,
		int FailedCount,
		int MissingCount,
		int TotalUniqueSubjects);

	/// <summary>
	/// Full per-video scan result returned by <see cref="PlaylistFaceScanner.ScanSingleVideoCoreAsync"/>,
	/// exposing both the production <see cref="VideoFaceScanResult"/> and per-observation cluster assignments
	/// so <c>FaceEval</c> evaluates the exact production scanner path (App2-E1, App2-E5).
	/// </summary>
	public sealed record SingleVideoFaceScanDiagnostics(
		VideoFaceScanResult ScanResult,
		IReadOnlyList<FaceObservation> Observations,
		int[] ObservationSubjectIds,
		IReadOnlyList<long> SampledTimestampsMs);

	/// <summary>
	/// Extracts evenly spaced frames via <c>ffmpeg</c> using <see cref="FfmpegProcessRunner"/> and
	/// <c>ArgumentList</c>, loading decoded bitmaps into memory and removing temporary files immediately.
	/// </summary>
	internal sealed class FfmpegVideoFrameExtractor : IVideoFrameExtractor
	{
		private const long SeekBurstDurationThresholdMs = 30_000;
		private const int DefaultBurstLength = 3;
		private const long DefaultBurstStepMs = 350;

		private int _ffmpegMissingNotified;
		private readonly Func<IReadOnlyList<string>, TimeSpan, string?, CancellationToken, Task> _runFfmpeg;
		private readonly Func<string, CancellationToken, Task<MediaProbeResult>> _analyseMedia;

		public FfmpegVideoFrameExtractor()
			: this(
				(args, timeout, workDir, ct) => FfmpegProcessRunner.RunFfmpegAsync(args, timeout, ct, workDir),
				FfmpegProcessRunner.AnalyseMediaAsync)
		{
		}

		internal FfmpegVideoFrameExtractor(
			Func<IReadOnlyList<string>, TimeSpan, string?, CancellationToken, Task> runFfmpeg,
			Func<string, CancellationToken, Task<MediaProbeResult>>? analyseMedia = null)
		{
			_runFfmpeg = runFfmpeg ?? throw new ArgumentNullException(nameof(runFfmpeg));
			_analyseMedia = analyseMedia ?? FfmpegProcessRunner.AnalyseMediaAsync;
		}

		/// <summary>Raised at most once per extractor instance when <c>ffmpeg</c> cannot be started.</summary>
		public event Action? FfmpegMissing;

		public async Task ExtractFramesStreamingAsync(
			string videoPath,
			long durationMs,
			int maxFrames,
			Func<SampledVideoFrame, int, Task> onFrameAsync,
			CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(onFrameAsync);
			var fullVideoPath = Path.GetFullPath(videoPath);
			var rootDir = AppPaths.FaceSnapshotsDirectory;
			Directory.CreateDirectory(rootDir);
			var workDir = Path.Combine(rootDir, $"scan_{Guid.NewGuid():N}");
			Directory.CreateDirectory(workDir);

			try
			{
				MediaProbeResult? probe = null;
				try
				{
					probe = await _analyseMedia(fullVideoPath, cancellationToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Face scan ffprobe metadata lookup skipped for {Path.GetFileName(fullVideoPath)}: {ex.Message}");
				}

				long effectiveDurationMs = durationMs > 0 ? durationMs : (probe?.DurationMs ?? 0);
				int effectiveMaxFrames = FfmpegProcessRunner.ComputeTargetFrameBudget(effectiveDurationMs, maxFrames);

				// D-11: Stream seek bursts one burst at a time (<= 3 temp BMPs on disk, <= 1 decoded Bitmap in RAM)
				// so 30 min / 3 h (300-frame) scans never materialize hundreds of 1280px bitmaps simultaneously.
				if (effectiveDurationMs >= SeekBurstDurationThresholdMs)
				{
					int streamed = await TryStreamSeekBurstsAsync(
						fullVideoPath,
						effectiveDurationMs,
						effectiveMaxFrames,
						workDir,
						probe,
						onFrameAsync,
						cancellationToken).ConfigureAwait(false);
					if (streamed > 0)
					{
						return;
					}
				}

				// Short clips (< 30s) or unknown duration fall back to adaptive scene-change extraction.
				var fallbackFrames = await ExtractAdaptiveFallbackAsync(
					fullVideoPath,
					effectiveDurationMs,
					effectiveMaxFrames,
					workDir,
					probe,
					cancellationToken).ConfigureAwait(false);
				try
				{
					for (int i = 0; i < fallbackFrames.Count; i++)
					{
						cancellationToken.ThrowIfCancellationRequested();
						await onFrameAsync(fallbackFrames[i], fallbackFrames.Count).ConfigureAwait(false);
					}
				}
				finally
				{
					foreach (var frame in fallbackFrames) frame.Dispose();
				}
			}
			finally
			{
				TryDeleteDirectory(workDir);
			}
		}

		public async Task<IReadOnlyList<SampledVideoFrame>> ExtractFramesAsync(
			string videoPath,
			long durationMs,
			int maxFrames,
			CancellationToken cancellationToken)
		{
			var fullVideoPath = Path.GetFullPath(videoPath);
			var rootDir = AppPaths.FaceSnapshotsDirectory;
			Directory.CreateDirectory(rootDir);
			var workDir = Path.Combine(rootDir, $"scan_{Guid.NewGuid():N}");
			Directory.CreateDirectory(workDir);

			try
			{
				MediaProbeResult? probe = null;
				try
				{
					probe = await _analyseMedia(fullVideoPath, cancellationToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Face scan ffprobe metadata lookup skipped for {Path.GetFileName(fullVideoPath)}: {ex.Message}");
				}

				long effectiveDurationMs = durationMs > 0 ? durationMs : (probe?.DurationMs ?? 0);
				int effectiveMaxFrames = FfmpegProcessRunner.ComputeTargetFrameBudget(effectiveDurationMs, maxFrames);

				// For videos >= 30s with known duration, extract short consecutive bursts across the full duration
				// via fast keyframe seeking so 30 min / 3 h clips get >=95% coverage and real within-shot tracklets.
				if (effectiveDurationMs >= SeekBurstDurationThresholdMs)
				{
					var seekFrames = await TryExtractSeekBurstsAsync(
						fullVideoPath,
						effectiveDurationMs,
						effectiveMaxFrames,
						workDir,
						probe,
						cancellationToken).ConfigureAwait(false);
					if (seekFrames.Count > 0)
					{
						return seekFrames;
					}
				}

				return await ExtractAdaptiveFallbackAsync(
					fullVideoPath,
					effectiveDurationMs,
					effectiveMaxFrames,
					workDir,
					probe,
					cancellationToken).ConfigureAwait(false);
			}
			finally
			{
				TryDeleteDirectory(workDir);
			}
		}

		private async Task<IReadOnlyList<SampledVideoFrame>> ExtractAdaptiveFallbackAsync(
			string fullVideoPath,
			long effectiveDurationMs,
			int effectiveMaxFrames,
			string workDir,
			MediaProbeResult? probe,
			CancellationToken cancellationToken)
		{
			const string outputPatternRelative = "frame_%04d.bmp";
			const string metadataFileName = "pts.txt";
			int candidateBudget = Math.Clamp(effectiveMaxFrames * 2, effectiveMaxFrames, 360);

			// Pass 1: adaptive scene-change + sparse static sampling (falls back to uniform SDR on error or timeout).
			await ExtractWithFallbackAsync(
				fullVideoPath,
				effectiveDurationMs,
				candidateBudget,
				effectiveMaxFrames,
				workDir,
				outputPatternRelative,
				metadataFileName,
				probe,
				cancellationToken).ConfigureAwait(false);

			var files = Directory.EnumerateFiles(workDir, "frame_*.bmp")
				.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
				.ToList();

			var ptsFile = Path.Combine(workDir, metadataFileName);
			IReadOnlyList<long> parsedPts = File.Exists(ptsFile)
				? FfmpegProcessRunner.ParseMetadataPtsTimesMs(await File.ReadAllTextAsync(ptsFile, cancellationToken).ConfigureAwait(false))
				: Array.Empty<long>();

			var loadedBitmaps = new List<(Bitmap Bitmap, long TimestampMs)>(files.Count);
			try
			{
				for (int i = 0; i < files.Count; i++)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var bmp = LoadBitmapIntoMemory(files[i]);
					if (bmp == null) continue;
					long tsMs = i < parsedPts.Count
						? parsedPts[i]
						: (effectiveDurationMs > 0 && files.Count > 1
							? (long)Math.Round(i * (effectiveDurationMs / (double)(files.Count - 1)))
							: 0);
					loadedBitmaps.Add((bmp, tsMs));
				}

				// Pass 2: adaptive motion/scene-change thinning when candidate frames exceed effectiveMaxFrames.
				IReadOnlyList<int> keepIndices;
				if (loadedBitmaps.Count > effectiveMaxFrames)
				{
					var sigs = new List<FrameVisualSignature>(loadedBitmaps.Count);
					var timestamps = new List<long>(loadedBitmaps.Count);
					foreach (var item in loadedBitmaps)
					{
						sigs.Add(FrameVisualSignature.Compute(item.Bitmap));
						timestamps.Add(item.TimestampMs);
					}
					keepIndices = AdaptiveFrameSelector.SelectIndices(sigs, timestamps, effectiveMaxFrames);
				}
				else
				{
					keepIndices = Enumerable.Range(0, loadedBitmaps.Count).ToArray();
				}

				var keptSet = new HashSet<int>(keepIndices);
				var frames = new List<SampledVideoFrame>(keepIndices.Count);
				int outIdx = 0;
				for (int i = 0; i < loadedBitmaps.Count; i++)
				{
					if (keptSet.Contains(i))
					{
						frames.Add(new SampledVideoFrame(outIdx++, loadedBitmaps[i].TimestampMs, loadedBitmaps[i].Bitmap));
					}
					else
					{
						loadedBitmaps[i].Bitmap.Dispose();
					}
				}

				return frames;
			}
			catch
			{
				foreach (var item in loadedBitmaps) item.Bitmap.Dispose();
				throw;
			}
		}

		private async Task<int> TryStreamSeekBurstsAsync(
			string videoPath,
			long effectiveDurationMs,
			int effectiveMaxFrames,
			string workDir,
			MediaProbeResult? probe,
			Func<SampledVideoFrame, int, Task> onFrameAsync,
			CancellationToken cancellationToken)
		{
			var plan = FfmpegProcessRunner.BuildSeekBurstPlanArguments(
				videoPath,
				effectiveDurationMs,
				effectiveMaxFrames,
				Constants.FaceAnalysisMaxDetectWidth,
				workDir,
				DefaultBurstLength,
				DefaultBurstStepMs,
				probe);

			var perBurstTimeout = TimeSpan.FromSeconds(Math.Clamp(Constants.FaceScanFfmpegTimeoutSeconds / 2, 15, 45));
			int estimatedTotal = Math.Max(1, plan.Count * DefaultBurstLength);
			int outIdx = 0;

			for (int i = 0; i < plan.Count; i++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var (anchorMs, args) = plan[i];
				try
				{
					await _runFfmpeg(args, perBurstTimeout, workDir, cancellationToken).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
				{
					if (Interlocked.Exchange(ref _ffmpegMissingNotified, 1) == 0)
					{
						FfmpegMissing?.Invoke();
					}
					throw;
				}
				catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
				{
					Logger.Log(Logger.Level.Debug, $"Seek-burst extraction at {anchorMs}ms failed ({ex.Message}); trying SDR fallback.");
					var sdrArgs = FfmpegProcessRunner.BuildSeekBurstArguments(
						videoPath,
						anchorMs,
						DefaultBurstLength,
						DefaultBurstStepMs / 1000.0,
						Constants.FaceAnalysisMaxDetectWidth,
						Path.Combine(workDir, $"burst_{i:D4}_%02d.bmp"),
						probe,
						disableHdrToneMap: true,
						metadataFileName: $"burst_{i:D4}_pts.txt");
					try
					{
						await _runFfmpeg(sdrArgs, perBurstTimeout, workDir, cancellationToken).ConfigureAwait(false);
					}
					catch (Exception sdrEx) when (sdrEx is InvalidOperationException or TimeoutException)
					{
						Logger.Log(Logger.Level.Debug, $"Seek-burst SDR fallback at {anchorMs}ms skipped: {sdrEx.Message}");
						continue;
					}
				}

				var burstPtsPath = Path.Combine(workDir, $"burst_{i:D4}_pts.txt");
				IReadOnlyList<long> burstPts = File.Exists(burstPtsPath)
					? FfmpegProcessRunner.ParseMetadataPtsTimesMs(await File.ReadAllTextAsync(burstPtsPath, cancellationToken).ConfigureAwait(false))
					: Array.Empty<long>();
				TryDeleteFile(burstPtsPath);

				var burstFiles = Directory.EnumerateFiles(workDir, $"burst_{i:D4}_*.bmp")
					.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
					.ToList();
				for (int b = 0; b < burstFiles.Count; b++)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var bmp = LoadBitmapIntoMemory(burstFiles[b]);
					TryDeleteFile(burstFiles[b]);
					if (bmp == null) continue;

					long tsMs = b < burstPts.Count
						? Math.Clamp(burstPts[b], 0, effectiveDurationMs)
						: Math.Min(effectiveDurationMs, anchorMs + (b * DefaultBurstStepMs));
					using var frame = new SampledVideoFrame(outIdx++, tsMs, bmp);
					await onFrameAsync(frame, Math.Max(outIdx, estimatedTotal)).ConfigureAwait(false);
				}
			}

			return outIdx;
		}

		private static void TryDeleteFile(string path)
		{
			try { if (File.Exists(path)) File.Delete(path); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
		}

		private async Task<IReadOnlyList<SampledVideoFrame>> TryExtractSeekBurstsAsync(
			string videoPath,
			long effectiveDurationMs,
			int effectiveMaxFrames,
			string workDir,
			MediaProbeResult? probe,
			CancellationToken cancellationToken)
		{
			var plan = FfmpegProcessRunner.BuildSeekBurstPlanArguments(
				videoPath,
				effectiveDurationMs,
				effectiveMaxFrames,
				Constants.FaceAnalysisMaxDetectWidth,
				workDir,
				DefaultBurstLength,
				DefaultBurstStepMs,
				probe);

			var perBurstTimeout = TimeSpan.FromSeconds(Math.Clamp(Constants.FaceScanFfmpegTimeoutSeconds / 2, 15, 45));
			var frames = new List<SampledVideoFrame>(plan.Count * DefaultBurstLength);
			int outIdx = 0;

			try
			{
				for (int i = 0; i < plan.Count; i++)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var (anchorMs, args) = plan[i];
					try
					{
						await _runFfmpeg(args, perBurstTimeout, workDir, cancellationToken).ConfigureAwait(false);
					}
					catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
					{
						if (Interlocked.Exchange(ref _ffmpegMissingNotified, 1) == 0)
						{
							FfmpegMissing?.Invoke();
						}
						throw;
					}
					catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
					{
						Logger.Log(Logger.Level.Debug, $"Seek-burst extraction at {anchorMs}ms failed ({ex.Message}); trying SDR fallback.");
						var sdrArgs = FfmpegProcessRunner.BuildSeekBurstArguments(
							videoPath,
							anchorMs,
							DefaultBurstLength,
							DefaultBurstStepMs / 1000.0,
							Constants.FaceAnalysisMaxDetectWidth,
							Path.Combine(workDir, $"burst_{i:D4}_%02d.bmp"),
							probe,
							disableHdrToneMap: true,
							metadataFileName: $"burst_{i:D4}_pts.txt");
						try
						{
							await _runFfmpeg(sdrArgs, perBurstTimeout, workDir, cancellationToken).ConfigureAwait(false);
						}
						catch (Exception sdrEx) when (sdrEx is InvalidOperationException or TimeoutException)
						{
							Logger.Log(Logger.Level.Debug, $"Seek-burst SDR fallback at {anchorMs}ms skipped: {sdrEx.Message}");
							continue;
						}
					}

					var burstPtsPath = Path.Combine(workDir, $"burst_{i:D4}_pts.txt");
					IReadOnlyList<long> burstPts = File.Exists(burstPtsPath)
						? FfmpegProcessRunner.ParseMetadataPtsTimesMs(await File.ReadAllTextAsync(burstPtsPath, cancellationToken).ConfigureAwait(false))
						: Array.Empty<long>();

					var burstFiles = Directory.EnumerateFiles(workDir, $"burst_{i:D4}_*.bmp")
						.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
						.ToList();
					for (int b = 0; b < burstFiles.Count; b++)
					{
						var bmp = LoadBitmapIntoMemory(burstFiles[b]);
						if (bmp != null)
						{
							long tsMs = b < burstPts.Count
								? Math.Clamp(burstPts[b], 0, effectiveDurationMs)
								: Math.Min(effectiveDurationMs, anchorMs + (b * DefaultBurstStepMs));
							frames.Add(new SampledVideoFrame(outIdx++, tsMs, bmp));
						}
					}
				}

				return frames;
			}
			catch
			{
				foreach (var frame in frames) frame.Dispose();
				throw;
			}
		}

		internal async Task ExtractWithFallbackAsync(
			string videoPath,
			long effectiveDurationMs,
			int candidateBudget,
			int maxFrames,
			string workDir,
			string outputPatternRelative,
			string metadataFileName,
			MediaProbeResult? probe,
			CancellationToken cancellationToken)
		{
			var scaledTimeout = TimeSpan.FromSeconds(
				Math.Clamp(
					Constants.FaceScanFfmpegTimeoutSeconds + (int)(Math.Max(0, effectiveDurationMs) / 60_000L) * 5,
					Constants.FaceScanFfmpegTimeoutSeconds,
					300));

			var adaptiveArgs = FfmpegProcessRunner.BuildAdaptiveSampleFramesArguments(
				videoPath,
				effectiveDurationMs,
				candidateBudget,
				Constants.FaceAnalysisMaxDetectWidth,
				outputPatternRelative,
				metadataFileName,
				probe);

			bool extracted = false;
			try
			{
				await _runFfmpeg(adaptiveArgs, scaledTimeout, workDir, cancellationToken).ConfigureAwait(false);
				extracted = Directory.EnumerateFiles(workDir, "frame_*.bmp").Any();
			}
			catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
			{
				if (Interlocked.Exchange(ref _ffmpegMissingNotified, 1) == 0)
				{
					FfmpegMissing?.Invoke();
				}
				throw;
			}
			catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
			{
				Logger.Log(Logger.Level.Debug, $"Adaptive frame extraction failed ({ex.Message}); falling back to uniform SDR decode.");
			}

			if (extracted) return;

			// Fallback: uniform SDR frame sampling (also handles timeouts, malformed HDR tags, or single-frame clips).
			var uniformArgs = FfmpegProcessRunner.BuildSampleFramesArguments(
				videoPath,
				effectiveDurationMs,
				maxFrames,
				Constants.FaceAnalysisMaxDetectWidth,
				Path.Combine(workDir, outputPatternRelative),
				probe,
				disableHdrToneMap: true);
			await _runFfmpeg(uniformArgs, scaledTimeout, workDir, cancellationToken).ConfigureAwait(false);
		}

		private static Bitmap? LoadBitmapIntoMemory(string path)
		{
			try
			{
				using var stream = new MemoryStream(File.ReadAllBytes(path));
				using var decoded = new Bitmap(stream);
				return new Bitmap(decoded);
			}
			catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Debug, $"Face scan frame load failed ({Path.GetFileName(path)}): {ex.Message}");
				return null;
			}
		}

		private static void TryDeleteDirectory(string path)
		{
			try
			{
				if (Directory.Exists(path))
				{
					Directory.Delete(path, recursive: true);
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Debug, $"Face scan temp directory cleanup: {ex.Message}");
			}
		}
	}

	/// <summary>
	/// Persists face-scan metadata to the per-volume <see cref="PersistentDiskDatabase"/> cache and
	/// optionally mirrors updated entries to <see cref="PlaylistDatabase"/>.
	/// </summary>
	internal sealed class PersistentFaceMetadataStore : IFaceMetadataStore
	{
		private readonly PlaylistDatabase? _playlistDatabase;

		public PersistentFaceMetadataStore(PlaylistDatabase? playlistDatabase = null)
		{
			_playlistDatabase = playlistDatabase;
		}

		public Task<VideoFileInfo?> GetCachedFileAsync(string filePath)
		{
			var diskDb = PersistentDiskDatabase.GetForDisk(filePath);
			return diskDb.GetCachedFileAsync(filePath);
		}

		public Task<VideoFileInfo?> GetCachedFileAsync(string filePath, string? fileHash)
		{
			var diskDb = PersistentDiskDatabase.GetForDisk(filePath);
			return diskDb.GetCachedFileForFaceScanAsync(filePath, fileHash);
		}

		public async Task SaveFileAsync(VideoFileInfo file)
		{
			var diskDb = PersistentDiskDatabase.GetForDisk(file.FilePath);
			await diskDb.UpsertFileAsync(file).ConfigureAwait(false);
			if (_playlistDatabase != null)
			{
				await _playlistDatabase.UpsertFileAsync(file).ConfigureAwait(false);
			}
		}
	}

	/// <summary>
	/// Performs an automated face-subject scan across all videos in a playlist, clustering unique human
	/// subjects per video with enabled age/gender and race/ethnicity classifiers, writing indexable metadata
	/// tags, and skipping videos whose saved <see cref="FaceScanMetadata.ScanHashKey"/> already matches the
	/// current file state and enabled module set.
	/// </summary>
	public sealed class PlaylistFaceScanner
	{
		public readonly record struct FileIdentitySnapshot(
			bool Exists,
			string FullPath,
			long Length,
			DateTime LastWriteUtc,
			string? ContentHash = null);

		private readonly IVideoFrameExtractor _frameExtractor;
		private readonly IVideoFrameFaceAnalyzer _analyzer;
		private readonly IFaceMetadataStore _store;
		private readonly Func<string, FileIdentitySnapshot> _fileStatProvider;
		private readonly PlaylistDatabase? _subjectRegistryDb;

		public PlaylistFaceScanner(
			IVideoFrameExtractor frameExtractor,
			IVideoFrameFaceAnalyzer analyzer,
			IFaceMetadataStore store,
			Func<string, FileIdentitySnapshot>? fileStatProvider = null,
			PlaylistDatabase? subjectRegistryDb = null)
		{
			_frameExtractor = frameExtractor ?? throw new ArgumentNullException(nameof(frameExtractor));
			_analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
			_store = store ?? throw new ArgumentNullException(nameof(store));
			_fileStatProvider = fileStatProvider ?? GetDiskFileIdentity;
			_subjectRegistryDb = subjectRegistryDb;
		}

		public async Task<PlaylistFaceScanSummary> ScanPlaylistAsync(
			IReadOnlyList<VideoFileInfo> playlist,
			FaceScanOptions options,
			IProgress<PlaylistFaceScanProgress>? progress = null,
			Action<VideoFileInfo>? onFileUpdated = null,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(playlist);
			ArgumentNullException.ThrowIfNull(options);

			int total = playlist.Count;
			int scanned = 0;
			int skipped = 0;
			int failed = 0;
			int missing = 0;
			int totalSubjects = 0;

			for (int i = 0; i < total; i++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var file = playlist[i];
				var filename = string.IsNullOrWhiteSpace(file.Filename)
					? Path.GetFileName(file.FilePath)
					: file.Filename;

				var stat = _fileStatProvider(file.FilePath);
				if (!stat.Exists)
				{
					missing++;
					progress?.Report(new PlaylistFaceScanProgress(
						i + 1, total, scanned, skipped, failed, filename,
						UiStrings.Format("Face_ProgressMissing", i + 1, total, filename)));
					continue;
				}

				var fileIdentityHash = ResolveFileIdentityHash(stat);

				// Fast path 1: in-memory playlist entry already carries a matching scan hash.
				if (!FaceScanMetadata.NeedsScan(file.Metadata, fileIdentityHash, options))
				{
					skipped++;
					totalSubjects += Math.Max(0, FaceScanMetadata.GetSubjectCount(file));
					progress?.Report(new PlaylistFaceScanProgress(
						i + 1, total, scanned, skipped, failed, filename,
						UiStrings.Format("Face_ProgressUpToDate", i + 1, total, skipped, filename)));
					continue;
				}

				// Fast path 2: per-volume disk cache carries a matching scan hash (by content hash or path) — hydrate without re-scanning.
				var cached = await _store.GetCachedFileAsync(file.FilePath, fileIdentityHash).ConfigureAwait(false);
				if (cached != null && !FaceScanMetadata.NeedsScan(cached.Metadata, fileIdentityHash, options))
				{
					var hydrated = CloneWithUpdatedMetadata(
						file,
						cached,
						FaceScanMetadata.MergeMetadataPreservingFaceTags(file.Metadata, cached.Metadata),
						fileIdentityHash,
						stat);
					onFileUpdated?.Invoke(hydrated);
					skipped++;
					totalSubjects += Math.Max(0, FaceScanMetadata.GetSubjectCount(hydrated));
					progress?.Report(new PlaylistFaceScanProgress(
						i + 1, total, scanned, skipped, failed, filename,
						UiStrings.Format("Face_ProgressRestored", i + 1, total, skipped, filename)));
					continue;
				}

				if (!_analyzer.HasWorkingDetector)
				{
					throw new InvalidOperationException("Face detector model is not loaded. Enable face detection or verify cached ONNX models before scanning.");
				}

				progress?.Report(new PlaylistFaceScanProgress(
					i, total, scanned, skipped, failed, filename,
					UiStrings.Format("Face_ProgressExtracting", i + 1, total, filename)));

				try
				{
					long effectiveDurationMs = file.DurationMs > 0 ? file.DurationMs : (cached?.DurationMs ?? 0);
					var diagnostics = await ScanSingleVideoCoreAsync(
						file.FilePath,
						effectiveDurationMs,
						options,
						onFrameProgress: (fi, frameCount) => progress?.Report(new PlaylistFaceScanProgress(
							i,
							total,
							scanned,
							skipped,
							failed,
							filename,
							UiStrings.Format("Face_ProgressFrame", i + 1, total, fi, frameCount, filename),
							CurrentVideoFrame: fi,
							CurrentVideoTotalFrames: frameCount)),
						cancellationToken: cancellationToken).ConfigureAwait(false);
					var scanResult = diagnostics.ScanResult;

					var baseMetadata = FaceScanMetadata.MergeMetadataPreservingFaceTags(cached?.Metadata, file.Metadata);
					FaceScanMetadata.ApplyScanResult(baseMetadata, fileIdentityHash, options, scanResult);

					var updated = CloneWithUpdatedMetadata(file, cached, baseMetadata, fileIdentityHash, stat);
					await _store.SaveFileAsync(updated).ConfigureAwait(false);
					onFileUpdated?.Invoke(updated);

					scanned++;
					totalSubjects += scanResult.Subjects.Count;
					progress?.Report(new PlaylistFaceScanProgress(
						i + 1, total, scanned, skipped, failed, filename,
						UiStrings.Format("Face_ProgressScanned", i + 1, total, filename, scanResult.Subjects.Count, UiStrings.Get(scanResult.Subjects.Count == 1 ? "Face_SubjectSingular" : "Face_SubjectPlural"))));
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
				{
					// ffmpeg executable itself is unavailable; no point retrying remaining videos.
					Logger.Log(Logger.Level.Warning, $"Playlist face scan aborted: {ex.Message}");
					throw;
				}
				catch (Exception ex)
				{
					failed++;
					Logger.Log(Logger.Level.Warning, $"Playlist face scan failed for {file.FilePath}: {ex.Message}");
					progress?.Report(new PlaylistFaceScanProgress(
						i + 1, total, scanned, skipped, failed, filename,
						UiStrings.Format("Face_ProgressSkippedError", i + 1, total, filename)));
				}
			}

			return new PlaylistFaceScanSummary(total, scanned, skipped, failed, missing, totalSubjects);
		}

		/// <summary>
		/// Executes the full single-video face scan pipeline (streaming frame extraction with immediate bitmap
		/// disposal for bounded memory, shot-boundary detection over compact visual signatures, per-frame
		/// analysis, clustering with assignments, optional subject registry resolution, and coverage summary).
		/// Used identically by both <see cref="ScanPlaylistAsync"/> and <c>FaceEval</c>.
		/// </summary>
		public async Task<SingleVideoFaceScanDiagnostics> ScanSingleVideoCoreAsync(
			string videoPath,
			long effectiveDurationMs,
			FaceScanOptions options,
			Action<int, int>? onFrameProgress = null,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(options);
			if (!_analyzer.HasWorkingDetector)
			{
				throw new InvalidOperationException("Face detector model is not loaded. Enable face detection or verify cached ONNX models before scanning.");
			}

			var signatures = new List<FrameVisualSignature>();
			var timestamps = new List<long>();
			var rawObservations = new List<(int FrameSeqIndex, FaceObservation Observation)>();
			int processedFrames = 0;

			await _frameExtractor.ExtractFramesStreamingAsync(
				videoPath,
				effectiveDurationMs,
				options.MaxFramesPerVideo,
				(frame, estimatedTotal) =>
				{
					cancellationToken.ThrowIfCancellationRequested();
					int seqIdx = processedFrames++;
					onFrameProgress?.Invoke(processedFrames, Math.Max(processedFrames, estimatedTotal));

					signatures.Add(FrameVisualSignature.Compute(frame.Bitmap));
					timestamps.Add(frame.TimestampMs);

					var detected = _analyzer.AnalyzeFrameForScan(
						frame.Bitmap,
						frame.FrameIndex,
						frame.TimestampMs,
						extractEmbedding: true,
						estimateAgeGender: options.EstimateAgeGender,
						estimateRace: options.EstimateRace);
					foreach (var obs in detected)
					{
						rawObservations.Add((seqIdx, obs));
					}

					return Task.CompletedTask;
				},
				cancellationToken).ConfigureAwait(false);

			var shotIds = ShotBoundaryDetector.DetectShots(signatures, timestamps);
			var observations = new List<FaceObservation>(rawObservations.Count);
			foreach (var (seqIdx, obs) in rawObservations)
			{
				int shotId = seqIdx < shotIds.Length ? shotIds[seqIdx] : 0;
				observations.Add(new FaceObservation
				{
					FrameIndex = obs.FrameIndex,
					ShotId = shotId,
					TimestampMs = obs.TimestampMs,
					Confidence = obs.Confidence,
					Box = obs.Box,
					QualityScore = obs.QualityScore,
					IsGoodForAttributes = obs.IsGoodForAttributes,
					Embedding = obs.Embedding,
					EstimatedAge = obs.EstimatedAge,
					AgeBucket = obs.AgeBucket,
					AgeConfidence = obs.AgeConfidence,
					Gender = obs.Gender,
					GenderConfidence = obs.GenderConfidence,
					Race = obs.Race,
					RaceConfidence = obs.RaceConfidence,
					RaceLogits = obs.RaceLogits,
					GenderAgeGenderLogits = obs.GenderAgeGenderLogits,
					GenderAgePredictedYears = obs.GenderAgePredictedYears,
					FairFaceGenderLogits = obs.FairFaceGenderLogits,
					FairFaceAgeLogits = obs.FairFaceAgeLogits
				});
			}

			var (subjects, subjectIds) = FaceSubjectClusterer.ClusterWithAssignments(
				observations,
				includeAgeGender: options.EstimateAgeGender,
				includeRace: options.EstimateRace);
			if (_subjectRegistryDb != null)
			{
				subjects = await _subjectRegistryDb.ResolveAndSaveVideoSubjectsAsync(
					videoPath,
					subjects,
					options.LinkAcrossVideos).ConfigureAwait(false);
			}

			string? coverageSummary = FormatCoverageSummary(timestamps, effectiveDurationMs);
			var scanResult = new VideoFaceScanResult
			{
				SampledFrameCount = processedFrames,
				TotalDetections = observations.Count,
				CoverageSummary = coverageSummary,
				Subjects = subjects
			};

			return new SingleVideoFaceScanDiagnostics(scanResult, observations, subjectIds, timestamps);
		}

		internal static string? FormatCoverageSummary(IReadOnlyList<SampledVideoFrame> frames, long durationMs) =>
			frames == null || frames.Count == 0
				? null
				: FormatCoverageSummary(frames.Select(f => f.TimestampMs).ToList(), durationMs);

		internal static string? FormatCoverageSummary(IReadOnlyList<long> timestamps, long durationMs)
		{
			if (timestamps == null || timestamps.Count == 0)
			{
				return null;
			}

			long minTs = timestamps.Min();
			long maxTs = timestamps.Max();
			if (durationMs > 0)
			{
				int pct = Math.Clamp((int)Math.Round((Math.Max(0, maxTs) / (double)durationMs) * 100.0), 0, 100);
				return $"{VideoFileInfo.FormatTime(minTs)}-{VideoFileInfo.FormatTime(maxTs)} ({pct}%)";
			}

			return $"{VideoFileInfo.FormatTime(minTs)}-{VideoFileInfo.FormatTime(maxTs)}";
		}

		internal static string ResolveFileIdentityHash(FileIdentitySnapshot stat) =>
			!string.IsNullOrWhiteSpace(stat.ContentHash)
				? stat.ContentHash!
				: FaceScanMetadata.ComputeFileIdentityHash(stat.FullPath, stat.Length, stat.LastWriteUtc);

		internal static FileIdentitySnapshot GetDiskFileIdentity(string filePath)
		{
			try
			{
				var info = new FileInfo(filePath);
				if (!info.Exists)
				{
					return new FileIdentitySnapshot(false, filePath, 0, DateTime.MinValue);
				}

				string? contentHash = null;
				try
				{
					contentHash = FaceScanMetadata.ComputePartialContentHash(info.FullName);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Debug, $"Partial content hash fallback for {filePath}: {ex.Message}");
				}

				return new FileIdentitySnapshot(true, info.FullName, info.Length, info.LastWriteTimeUtc, contentHash);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
			{
				Logger.Log(Logger.Level.Debug, $"File identity lookup failed for {filePath}: {ex.Message}");
				return new FileIdentitySnapshot(false, filePath, 0, DateTime.MinValue);
			}
		}

		private static VideoFileInfo CloneWithUpdatedMetadata(
			VideoFileInfo current,
			VideoFileInfo? cached,
			Dictionary<string, string> metadata,
			string fileIdentityHash,
			FileIdentitySnapshot stat)
		{
			var primary = cached ?? current;
			return new VideoFileInfo
			{
				FilePath = string.IsNullOrWhiteSpace(current.FilePath) ? stat.FullPath : current.FilePath,
				Filename = string.IsNullOrWhiteSpace(current.Filename) ? Path.GetFileName(stat.FullPath) : current.Filename,
				Extension = string.IsNullOrWhiteSpace(current.Extension) ? Path.GetExtension(stat.FullPath) : current.Extension,
				Directory = string.IsNullOrWhiteSpace(current.Directory) ? (Path.GetDirectoryName(stat.FullPath) ?? string.Empty) : current.Directory,
				FileSize = stat.Length > 0 ? stat.Length : (current.FileSize > 0 ? current.FileSize : primary.FileSize),
				LastModified = stat.LastWriteUtc != DateTime.MinValue ? stat.LastWriteUtc : (current.LastModified != DateTime.MinValue ? current.LastModified : primary.LastModified),
				LastAccessed = current.LastAccessed != DateTime.MinValue ? current.LastAccessed : primary.LastAccessed,
				CreationDate = current.CreationDate != DateTime.MinValue ? current.CreationDate : primary.CreationDate,
				DurationMs = current.DurationMs > 0 ? current.DurationMs : primary.DurationMs,
				Width = current.Width > 0 ? current.Width : primary.Width,
				Height = current.Height > 0 ? current.Height : primary.Height,
				FrameRate = current.FrameRate > 0 ? current.FrameRate : primary.FrameRate,
				VideoBitrate = current.VideoBitrate > 0 ? current.VideoBitrate : primary.VideoBitrate,
				VideoCodec = string.IsNullOrWhiteSpace(current.VideoCodec) ? primary.VideoCodec : current.VideoCodec,
				FormatName = string.IsNullOrWhiteSpace(current.FormatName) ? primary.FormatName : current.FormatName,
				PixelFormat = string.IsNullOrWhiteSpace(current.PixelFormat) ? primary.PixelFormat : current.PixelFormat,
				AspectRatio = string.IsNullOrWhiteSpace(current.AspectRatio) ? primary.AspectRatio : current.AspectRatio,
				HasAudio = current.HasAudio || primary.HasAudio,
				AudioChannels = current.AudioChannels > 0 ? current.AudioChannels : primary.AudioChannels,
				AudioSampleRate = current.AudioSampleRate > 0 ? current.AudioSampleRate : primary.AudioSampleRate,
				AudioBitrate = current.AudioBitrate > 0 ? current.AudioBitrate : primary.AudioBitrate,
				AudioCodec = string.IsNullOrWhiteSpace(current.AudioCodec) ? primary.AudioCodec : current.AudioCodec,
				Title = string.IsNullOrWhiteSpace(current.Title) ? primary.Title : current.Title,
				Artist = string.IsNullOrWhiteSpace(current.Artist) ? primary.Artist : current.Artist,
				Album = string.IsNullOrWhiteSpace(current.Album) ? primary.Album : current.Album,
				Genre = string.IsNullOrWhiteSpace(current.Genre) ? primary.Genre : current.Genre,
				Comment = string.IsNullOrWhiteSpace(current.Comment) ? primary.Comment : current.Comment,
				Metadata = metadata,
				ThumbnailPath = string.IsNullOrWhiteSpace(current.ThumbnailPath) ? primary.ThumbnailPath : current.ThumbnailPath,
				ProbingError = current.ProbingError && primary.ProbingError,
				ProbeErrorMessage = current.ProbingError ? current.ProbeErrorMessage : primary.ProbeErrorMessage,
				FileHash = fileIdentityHash,
				LastScanned = DateTime.UtcNow,
				ScanCount = Math.Max(current.ScanCount, primary.ScanCount)
			};
		}
	}
}
