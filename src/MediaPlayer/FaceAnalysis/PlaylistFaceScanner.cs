using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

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
	/// Extracts evenly spaced frames via <c>ffmpeg</c> using <see cref="FfmpegProcessRunner"/> and
	/// <c>ArgumentList</c>, loading decoded bitmaps into memory and removing temporary files immediately.
	/// </summary>
	internal sealed class FfmpegVideoFrameExtractor : IVideoFrameExtractor
	{
		private int _ffmpegMissingNotified;

		/// <summary>Raised at most once per extractor instance when <c>ffmpeg</c> cannot be started.</summary>
		public event Action? FfmpegMissing;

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
			const string outputPatternRelative = "frame_%04d.bmp";
			const string metadataFileName = "pts.txt";

			try
			{
				MediaProbeResult? probe = null;
				try
				{
					probe = await FfmpegProcessRunner.AnalyseMediaAsync(fullVideoPath, cancellationToken).ConfigureAwait(false);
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
				int candidateBudget = Math.Clamp(maxFrames * 2, maxFrames, 96);

				// Pass 1: adaptive scene-change + sparse static sampling (falls back to uniform fps if empty/unsupported).
				await ExtractWithFallbackAsync(
					fullVideoPath,
					effectiveDurationMs,
					candidateBudget,
					maxFrames,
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
								? (long)Math.Round(i * (effectiveDurationMs / (double)files.Count))
								: 0);
						loadedBitmaps.Add((bmp, tsMs));
					}

					// Pass 2: adaptive motion/scene-change thinning when candidate frames exceed maxFrames.
					IReadOnlyList<int> keepIndices;
					if (loadedBitmaps.Count > maxFrames)
					{
						var sigs = new List<FrameVisualSignature>(loadedBitmaps.Count);
						var timestamps = new List<long>(loadedBitmaps.Count);
						foreach (var item in loadedBitmaps)
						{
							sigs.Add(FrameVisualSignature.Compute(item.Bitmap));
							timestamps.Add(item.TimestampMs);
						}
						keepIndices = AdaptiveFrameSelector.SelectIndices(sigs, timestamps, maxFrames);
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
			finally
			{
				TryDeleteDirectory(workDir);
			}
		}

		private async Task ExtractWithFallbackAsync(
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
				await FfmpegProcessRunner.RunFfmpegAsync(
					adaptiveArgs,
					TimeSpan.FromSeconds(Constants.FaceScanFfmpegTimeoutSeconds),
					cancellationToken,
					workingDirectory: workDir).ConfigureAwait(false);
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
			catch (InvalidOperationException ex)
			{
				Logger.Log(Logger.Level.Debug, $"Adaptive frame extraction failed ({ex.Message}); falling back to uniform SDR decode.");
			}

			if (extracted) return;

			// Fallback: uniform SDR frame sampling (also handles malformed HDR tags or single-frame clips).
			var uniformArgs = FfmpegProcessRunner.BuildSampleFramesArguments(
				videoPath,
				effectiveDurationMs,
				maxFrames,
				Constants.FaceAnalysisMaxDetectWidth,
				Path.Combine(workDir, outputPatternRelative),
				probe,
				disableHdrToneMap: true);
			await FfmpegProcessRunner.RunFfmpegAsync(
				uniformArgs,
				TimeSpan.FromSeconds(Constants.FaceScanFfmpegTimeoutSeconds),
				cancellationToken,
				workingDirectory: workDir).ConfigureAwait(false);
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
						$"Face scan ({i + 1}/{total}): missing {filename}"));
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
						$"Face scan ({i + 1}/{total}, {skipped} cached): up-to-date {filename}"));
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
						$"Face scan ({i + 1}/{total}, {skipped} cached): restored {filename}"));
					continue;
				}

				if (!_analyzer.HasWorkingDetector)
				{
					throw new InvalidOperationException("Face detector model is not loaded. Enable face detection or verify cached ONNX models before scanning.");
				}

				progress?.Report(new PlaylistFaceScanProgress(
					i, total, scanned, skipped, failed, filename,
					$"Scanning faces ({i + 1}/{total}): extracting frames from {filename}"));

				try
				{
					var frames = await _frameExtractor.ExtractFramesAsync(
						file.FilePath,
						file.DurationMs > 0 ? file.DurationMs : (cached?.DurationMs ?? 0),
						options.MaxFramesPerVideo,
						cancellationToken).ConfigureAwait(false);

					VideoFaceScanResult scanResult;
					try
					{
						var signatures = new List<FrameVisualSignature>(frames.Count);
						var timestamps = new List<long>(frames.Count);
						foreach (var frame in frames)
						{
							signatures.Add(FrameVisualSignature.Compute(frame.Bitmap));
							timestamps.Add(frame.TimestampMs);
						}
						var shotIds = ShotBoundaryDetector.DetectShots(signatures, timestamps);

						var observations = new List<FaceObservation>();
						for (int fi = 0; fi < frames.Count; fi++)
						{
							var frame = frames[fi];
							cancellationToken.ThrowIfCancellationRequested();
							progress?.Report(new PlaylistFaceScanProgress(
								i,
								total,
								scanned,
								skipped,
								failed,
								filename,
								$"Scanning faces ({i + 1}/{total}, frame {fi + 1}/{frames.Count}): {filename}",
								CurrentVideoFrame: fi + 1,
								CurrentVideoTotalFrames: frames.Count));
							var detected = _analyzer.AnalyzeFrameForScan(
								frame.Bitmap,
								frame.FrameIndex,
								frame.TimestampMs,
								extractEmbedding: true,
								estimateAgeGender: options.EstimateAgeGender,
								estimateRace: options.EstimateRace);
							int shotId = fi < shotIds.Length ? shotIds[fi] : 0;
							foreach (var obs in detected)
							{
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
						}

						var subjects = FaceSubjectClusterer.Cluster(observations);
						if (_subjectRegistryDb != null)
						{
							subjects = await _subjectRegistryDb.ResolveAndSaveVideoSubjectsAsync(
								file.FilePath,
								subjects,
								options.LinkAcrossVideos).ConfigureAwait(false);
						}

						scanResult = new VideoFaceScanResult
						{
							SampledFrameCount = frames.Count,
							TotalDetections = observations.Count,
							Subjects = subjects
						};
					}
					finally
					{
						foreach (var frame in frames)
						{
							frame.Dispose();
						}
					}

					var baseMetadata = FaceScanMetadata.MergeMetadataPreservingFaceTags(cached?.Metadata, file.Metadata);
					FaceScanMetadata.ApplyScanResult(baseMetadata, fileIdentityHash, options, scanResult);

					var updated = CloneWithUpdatedMetadata(file, cached, baseMetadata, fileIdentityHash, stat);
					await _store.SaveFileAsync(updated).ConfigureAwait(false);
					onFileUpdated?.Invoke(updated);

					scanned++;
					totalSubjects += scanResult.Subjects.Count;
					progress?.Report(new PlaylistFaceScanProgress(
						i + 1, total, scanned, skipped, failed, filename,
						$"Scanned faces ({i + 1}/{total}): {filename} ({scanResult.Subjects.Count} {(scanResult.Subjects.Count == 1 ? "subject" : "subjects")})"));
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
						$"Face scan skipped error ({i + 1}/{total}): {filename}"));
				}
			}

			return new PlaylistFaceScanSummary(total, scanned, skipped, failed, missing, totalSubjects);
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
