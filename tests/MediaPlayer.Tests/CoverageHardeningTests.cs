using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class CoverageHardeningTests
	{
		private sealed class StubHttpMessageHandler : HttpMessageHandler
		{
			private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

			public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
			{
				_responder = responder;
			}

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				cancellationToken.ThrowIfCancellationRequested();
				return Task.FromResult(_responder(request));
			}
		}

		private sealed class StubFaceDetector : IFaceDetector
		{
			private readonly IReadOnlyList<FaceBox> _boxes;

			public StubFaceDetector(IReadOnlyList<FaceBox>? boxes = null)
			{
				_boxes = boxes ?? new[] { new FaceBox(10, 10, 40, 40, 0.95f) };
			}

			public string ModelName => "stub-detector";
			public int InputSize => 640;

			public IReadOnlyList<FaceBox> Detect(Bitmap bitmap) => _boxes;

			public IReadOnlyList<FaceBox> Detect(Bitmap frame, bool enableSmallFaceTiling = true, float? scoreThresholdOverride = null) =>
				_boxes;

			public void Dispose()
			{
			}
		}

		private sealed class StubFrameFaceAnalyzer : IVideoFrameFaceAnalyzer
		{
			public bool HasWorkingDetector { get; set; } = true;
			public bool HasRecognitionModel { get; set; } = true;
			public bool HasGenderAgeModel { get; set; }
			public bool HasEthnicityModel { get; set; }

			public Func<Bitmap, int, long, IReadOnlyList<FaceObservation>>? AnalyzeHandler { get; set; }

			public IReadOnlyList<FaceObservation> AnalyzeFrameForScan(
				Bitmap frame,
				int frameIndex,
				long timestampMs,
				bool extractEmbedding,
				bool estimateAgeGender,
				bool estimateRace)
			{
				if (AnalyzeHandler != null)
				{
					return AnalyzeHandler(frame, frameIndex, timestampMs);
				}

				var emb = new float[128];
				emb[0] = 1.0f;
				return new[]
				{
					new FaceObservation
					{
						FrameIndex = frameIndex,
						TimestampMs = timestampMs,
						Confidence = 0.96f,
						Box = new FaceBox(12, 12, 64, 64, 0.96f),
						Embedding = emb,
						QualityScore = 0.95f,
						IsGoodForAttributes = true
					}
				};
			}
		}

		private sealed class StubFrameExtractor : IVideoFrameExtractor
		{
			private readonly int _frameCount;
			private readonly Exception? _exception;

			public StubFrameExtractor(int frameCount = 2, Exception? exception = null)
			{
				_frameCount = frameCount;
				_exception = exception;
			}

			public Task<IReadOnlyList<SampledVideoFrame>> ExtractFramesAsync(
				string videoPath,
				long durationMs,
				int maxFrames,
				CancellationToken cancellationToken)
			{
				if (_exception != null) throw _exception;
				var list = new List<SampledVideoFrame>(_frameCount);
				for (int i = 0; i < _frameCount; i++)
				{
					list.Add(new SampledVideoFrame(i, (i + 1) * 500L, CreateTestBitmap(80, 80, Color.BurlyWood)));
				}
				return Task.FromResult<IReadOnlyList<SampledVideoFrame>>(list);
			}
		}

		private sealed class InMemoryFaceMetadataStore : IFaceMetadataStore
		{
			public Dictionary<string, VideoFileInfo> ByPath { get; } = new(StringComparer.OrdinalIgnoreCase);

			public Task<VideoFileInfo?> GetCachedFileAsync(string filePath) =>
				Task.FromResult(ByPath.TryGetValue(filePath, out var v) ? v : null);

			public Task SaveFileAsync(VideoFileInfo file)
			{
				ByPath[file.FilePath] = file;
				return Task.CompletedTask;
			}
		}

		// ----------------------------------------------------------------
		// FfmpegVideoFrameExtractor + PlaylistFaceScanner + PersistentFaceMetadataStore
		// ----------------------------------------------------------------

		[Fact]
		public async Task FfmpegVideoFrameExtractor_AdaptiveThinnedAndUniformFallbackPaths_StreamFramesAndCleanup()
		{
			var tempDir = CreateTempDir("mp_extractor_short");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);

				// 1. Short video (< 30s) with adaptive extraction producing more candidates than maxFrames -> adaptive thinning runs.
				var extractor = new FfmpegVideoFrameExtractor(
					(args, _, workDir, _) =>
					{
						Assert.NotNull(workDir);
						var ptsLines = new List<string>();
						for (int i = 1; i <= 6; i++)
						{
							var framePath = Path.Combine(workDir!, $"frame_{i:D4}.bmp");
							using var bmp = CreateTestBitmap(24, 24, Color.FromArgb(i * 35, 100, 180));
							bmp.Save(framePath, ImageFormat.Bmp);
							ptsLines.Add($"frame:{i} pts:{i * 1000} pts_time:{(i * 1.5).ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}");
						}
						File.WriteAllLines(Path.Combine(workDir!, "pts.txt"), ptsLines);
						return Task.CompletedTask;
					},
					(_, _) => Task.FromException<MediaProbeResult>(new InvalidOperationException("ffprobe unavailable")));

				var streamedTimestamps = new List<long>();
				await extractor.ExtractFramesStreamingAsync(
					Path.Combine(tempDir, "short.mp4"),
					durationMs: 0, // triggers ffprobe catch + < 30s adaptive branch; min budget floor = 4
					maxFrames: 4,
					(frame, _) =>
					{
						Assert.Equal(24, frame.Bitmap.Width);
						streamedTimestamps.Add(frame.TimestampMs);
						return Task.CompletedTask;
					},
					CancellationToken.None);

				Assert.Equal(4, streamedTimestamps.Count);
				Assert.Empty(Directory.EnumerateDirectories(AppPaths.FaceSnapshotsDirectory));

				// 2. Adaptive command fails with InvalidOperationException -> uniform SDR fallback runs and still extracts frames.
				int callCount = 0;
				var fallbackExtractor = new FfmpegVideoFrameExtractor(
					(args, _, workDir, _) =>
					{
						callCount++;
						if (callCount == 1)
						{
							throw new InvalidOperationException("adaptive select filter failed");
						}
						var outPattern = args[^1];
						for (int i = 1; i <= 2; i++)
						{
							var target = outPattern.Replace("%04d", i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
							using var bmp = CreateTestBitmap(16, 16, Color.CadetBlue);
							bmp.Save(target, ImageFormat.Bmp);
						}
						return Task.CompletedTask;
					},
					(_, _) => Task.FromResult(new MediaProbeResult { DurationMs = 12_000, Width = 320, Height = 240, FrameRate = 24 }));

				var uniformFrames = await fallbackExtractor.ExtractFramesAsync(
					Path.Combine(tempDir, "short_fallback.mp4"),
					durationMs: 12_000,
					maxFrames: 4,
					CancellationToken.None);
				try
				{
					Assert.Equal(2, callCount);
					Assert.Equal(2, uniformFrames.Count);
				}
				finally
				{
					foreach (var f in uniformFrames) f.Dispose();
				}
			}
			finally
			{
				TryDeleteDir(tempDir);
			}
		}

		[Fact]
		public async Task FfmpegVideoFrameExtractor_SeekBurstsAndMissingFfmpeg_HandlePartialFailuresSdrAndZeroBurstFallback()
		{
			var tempDir = CreateTempDir("mp_extractor_burst");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);

				// 1. Long video (>= 30s): burst 0 fails -> SDR fallback succeeds; burst 1 both fail -> skipped; remaining succeed.
				int burstAttempts = 0;
				var longExtractor = new FfmpegVideoFrameExtractor(
					(args, _, workDir, _) =>
					{
						burstAttempts++;
						var outArg = args[^1];
						var m = Regex.Match(outArg, @"burst_(\d{4})_");
						if (!m.Success) return Task.CompletedTask;
						var burstTag = m.Groups[1].Value;
						bool isSdrRetry = args.All(a => !a.Contains("zscale", StringComparison.OrdinalIgnoreCase)) &&
							burstAttempts > 1;
						if (burstTag == "0000" && burstAttempts == 1)
						{
							throw new TimeoutException("hdr burst timed out");
						}
						if (burstTag == "0001")
						{
							throw new InvalidOperationException("corrupt gop");
						}

						var bmpPath = outArg.Replace("%02d", "01", StringComparison.Ordinal);
						using var bmp = CreateTestBitmap(20, 20, Color.Gold);
						bmp.Save(bmpPath, ImageFormat.Bmp);
						// Also place a corrupt unreadable file in burst 0 to cover LoadBitmapIntoMemory error tolerance.
						if (burstTag == "0000")
						{
							File.WriteAllBytes(outArg.Replace("%02d", "02", StringComparison.Ordinal), new byte[] { 1, 2, 3 });
						}
						var ptsPath = Path.Combine(workDir!, $"burst_{burstTag}_pts.txt");
						File.WriteAllText(ptsPath, "frame:0 pts:5000 pts_time:5.0");
						_ = isSdrRetry;
						return Task.CompletedTask;
					},
					(_, _) => Task.FromResult(new MediaProbeResult { DurationMs = 60_000, Width = 640, Height = 360, FrameRate = 30, ColorTransfer = "smpte2084" }));

				int streamedCount = 0;
				await longExtractor.ExtractFramesStreamingAsync(
					Path.Combine(tempDir, "long_hdr.mp4"),
					durationMs: 60_000,
					maxFrames: 6,
					(_, _) =>
					{
						streamedCount++;
						return Task.CompletedTask;
					},
					CancellationToken.None);
				Assert.True(streamedCount >= 1);

				// Also exercise non-streaming ExtractFramesAsync on >= 30s where seek bursts return 0 frames -> falls back to adaptive!
				bool adaptiveCalled = false;
				var fallbackToAdaptive = new FfmpegVideoFrameExtractor(
					(args, _, workDir, _) =>
					{
						var outArg = args[^1];
						if (!outArg.Contains("burst_", StringComparison.Ordinal))
						{
							adaptiveCalled = true;
							using var bmp = CreateTestBitmap(16, 16, Color.Teal);
							bmp.Save(Path.Combine(workDir!, "frame_0001.bmp"), ImageFormat.Bmp);
						}
						return Task.CompletedTask;
					},
					(_, _) => Task.FromResult(new MediaProbeResult { DurationMs = 45_000, Width = 640, Height = 360, FrameRate = 24 }));

				var frames = await fallbackToAdaptive.ExtractFramesAsync(
					Path.Combine(tempDir, "empty_bursts.mp4"),
					durationMs: 45_000,
					maxFrames: 4,
					CancellationToken.None);
				try
				{
					Assert.True(adaptiveCalled);
					Assert.Single(frames);
				}
				finally
				{
					foreach (var f in frames) f.Dispose();
				}

				// 2. FfmpegMissing fires at most once across repeated Win32Exception/FileNotFoundException failures.
				int missingCount = 0;
				var missingExtractor = new FfmpegVideoFrameExtractor(
					(_, _, _, _) => throw new Win32Exception("ffmpeg missing"),
					(_, _) => Task.FromResult(new MediaProbeResult { DurationMs = 5_000 }));
				missingExtractor.FfmpegMissing += () => missingCount++;

				await Assert.ThrowsAsync<Win32Exception>(() =>
					missingExtractor.ExtractFramesAsync(Path.Combine(tempDir, "a.mp4"), 5_000, 4, CancellationToken.None));
				await Assert.ThrowsAsync<Win32Exception>(() =>
					missingExtractor.ExtractFramesAsync(Path.Combine(tempDir, "b.mp4"), 40_000, 4, CancellationToken.None));
				Assert.Equal(1, missingCount);
			}
			finally
			{
				TryDeleteDir(tempDir);
			}
		}

		[Fact]
		public async Task PlaylistFaceScanner_CoversMissingCachedHydratedErrorsAndPersistentStore()
		{
			var tempDir = CreateTempDir("mp_scanner_paths");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);

				var missingPath = Path.Combine(tempDir, "missing.mp4");
				var inMemCachedPath = Path.Combine(tempDir, "in_mem.mp4");
				var diskCachedPath = Path.Combine(tempDir, "disk_cached.mp4");
				var brokenVideoPath = Path.Combine(tempDir, "broken.mp4");
				var scanVideoPath = Path.Combine(tempDir, "scan_ok.mp4");
				var distinctPaths = new[] { inMemCachedPath, diskCachedPath, brokenVideoPath, scanVideoPath };
				for (int idx = 0; idx < distinctPaths.Length; idx++)
				{
					var bytes = new byte[256];
					Array.Fill(bytes, (byte)(idx + 1));
					File.WriteAllBytes(distinctPaths[idx], bytes);
				}

				var options = new FaceScanOptions(
					EstimateAgeGender: false,
					EstimateRace: false,
					MaxFramesPerVideo: 4,
					ForceRescan: false,
					LinkAcrossVideos: false,
					DetectorModelName: "stub-detector",
					RecognitionModelName: "stub-rec");

				var inMemHash = PlaylistFaceScanner.ResolveFileIdentityHash(PlaylistFaceScanner.GetDiskFileIdentity(inMemCachedPath));
				var inMemMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				FaceScanMetadata.ApplyScanResult(inMemMeta, inMemHash, options, new VideoFaceScanResult
				{
					SampledFrameCount = 2,
					TotalDetections = 2,
					Subjects = new[] { new ClassifiedFaceSubject { SubjectId = 1, DisplayName = "Person 1", AppearanceCount = 2 } }
				});

				var diskHash = PlaylistFaceScanner.ResolveFileIdentityHash(PlaylistFaceScanner.GetDiskFileIdentity(diskCachedPath));
				var diskMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				FaceScanMetadata.ApplyScanResult(diskMeta, diskHash, options, new VideoFaceScanResult
				{
					SampledFrameCount = 3,
					TotalDetections = 3,
					Subjects = new[] { new ClassifiedFaceSubject { SubjectId = 1, DisplayName = "Person 1", AppearanceCount = 3 } }
				});

				var dbPath = Path.Combine(tempDir, "playlist.db");
				using var playlistDb = new PlaylistDatabase(dbPath);
				var store = new PersistentFaceMetadataStore(playlistDb);
				await store.SaveFileAsync(new VideoFileInfo
				{
					FilePath = diskCachedPath,
					Filename = Path.GetFileName(diskCachedPath),
					FileSize = new FileInfo(diskCachedPath).Length,
					LastModified = File.GetLastWriteTimeUtc(diskCachedPath),
					Metadata = diskMeta,
					FileHash = diskHash,
					DurationMs = 4_000
				});

				var hydratedRead = await store.GetCachedFileAsync(diskCachedPath, diskHash);
				Assert.NotNull(hydratedRead);
				var plainRead = await store.GetCachedFileAsync(diskCachedPath);
				Assert.NotNull(plainRead);

				var analyzer = new StubFrameFaceAnalyzer();
				var extractor = new FfmpegVideoFrameExtractor(
					(args, _, workDir, _) =>
					{
						var inputVideo = args.FirstOrDefault(a => a.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
						if (inputVideo.EndsWith("broken.mp4", StringComparison.OrdinalIgnoreCase))
						{
							throw new InvalidOperationException("decode boom");
						}
						for (int i = 1; i <= 2; i++)
						{
							using var bmp = CreateTestBitmap(64, 64, Color.CornflowerBlue);
							var target = args[^1].Contains("frame_%04d.bmp", StringComparison.Ordinal)
								? Path.Combine(workDir!, $"frame_{i:D4}.bmp")
								: Path.Combine(workDir!, $"frame_{i:D4}.bmp");
							bmp.Save(target, ImageFormat.Bmp);
						}
						return Task.CompletedTask;
					},
					(_, _) => Task.FromResult(new MediaProbeResult { DurationMs = 2_000 }));

				var scanner = new PlaylistFaceScanner(extractor, analyzer, store, subjectRegistryDb: playlistDb);
				var updatedFiles = new List<VideoFileInfo>();
				var playlist = new[]
				{
					new VideoFileInfo { FilePath = missingPath, Filename = "missing.mp4" },
					new VideoFileInfo { FilePath = inMemCachedPath, Filename = "in_mem.mp4", Metadata = inMemMeta },
					new VideoFileInfo { FilePath = diskCachedPath, Filename = "disk_cached.mp4" },
					new VideoFileInfo { FilePath = brokenVideoPath, Filename = "broken.mp4", DurationMs = 2_000 },
					new VideoFileInfo { FilePath = scanVideoPath, Filename = "scan_ok.mp4", DurationMs = 2_000 }
				};

				var summary = await scanner.ScanPlaylistAsync(
					playlist,
					options,
					onFileUpdated: f => updatedFiles.Add(f));

				Assert.Equal(5, summary.TotalVideos);
				Assert.Equal(1, summary.MissingCount);
				Assert.Equal(2, summary.SkippedCount); // fast path 1 + fast path 2
				Assert.Equal(1, summary.FailedCount);
				Assert.Equal(1, summary.ScannedCount);
				Assert.Equal(2, updatedFiles.Count); // disk_cached hydrated + scan_ok scanned

				// No-detector guard throws InvalidOperationException.
				analyzer.HasWorkingDetector = false;
				await Assert.ThrowsAsync<InvalidOperationException>(() =>
					scanner.ScanSingleVideoCoreAsync(scanVideoPath, 2_000, options));

				// Win32Exception aborts ScanPlaylistAsync immediately; OperationCanceledException propagates.
				analyzer.HasWorkingDetector = true;
				var abortScanner = new PlaylistFaceScanner(
					new StubFrameExtractor(exception: new Win32Exception("ffmpeg not found")),
					analyzer,
					new InMemoryFaceMetadataStore());
				await Assert.ThrowsAsync<Win32Exception>(() =>
					abortScanner.ScanPlaylistAsync(new[] { new VideoFileInfo { FilePath = scanVideoPath, Filename = "scan_ok.mp4" } }, options));

				using var cancelCts = new CancellationTokenSource();
				cancelCts.Cancel();
				var cancelScanner = new PlaylistFaceScanner(new StubFrameExtractor(), analyzer, new InMemoryFaceMetadataStore());
				await Assert.ThrowsAsync<OperationCanceledException>(() =>
					cancelScanner.ScanPlaylistAsync(new[] { new VideoFileInfo { FilePath = scanVideoPath, Filename = "scan_ok.mp4" } }, options, cancellationToken: cancelCts.Token));

				// FormatCoverageSummary edge cases.
				Assert.Null(PlaylistFaceScanner.FormatCoverageSummary(Array.Empty<SampledVideoFrame>(), 10_000));
				Assert.Null(PlaylistFaceScanner.FormatCoverageSummary(Array.Empty<long>(), 10_000));
				Assert.Equal("00:01-00:05", PlaylistFaceScanner.FormatCoverageSummary(new[] { 1_000L, 5_000L }, durationMs: 0));
				Assert.Equal("00:00-00:08 (80%)", PlaylistFaceScanner.FormatCoverageSummary(new[] { 0L, 8_000L }, durationMs: 10_000));
			}
			finally
			{
				TryDeleteDir(tempDir);
			}
		}

		// ----------------------------------------------------------------
		// FaceOnnxModelManager
		// ----------------------------------------------------------------

		[Fact]
		public async Task FaceOnnxModelManager_ValidationDownloadsFailureCleanupAndStrictCheck_BehaveFailClosed()
		{
			var tempDir = CreateTempDir("mp_model_mgr");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);

				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(null));
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(Path.Combine(tempDir, "absent.onnx")));
				Assert.False(FaceOnnxModelManager.VerifyModelFileStrict(null));
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(null));

				var smallPath = Path.Combine(tempDir, "small.onnx");
				File.WriteAllBytes(smallPath, new byte[100]);
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(smallPath));

				var lfsPath = Path.Combine(tempDir, "lfs.onnx");
				var lfsBytes = new byte[5000];
				Encoding.ASCII.GetBytes("version https://git-lfs.github.com/spec/v1").CopyTo(lfsBytes, 0);
				File.WriteAllBytes(lfsPath, lfsBytes);
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(lfsPath));

				var validUnknown = Path.Combine(tempDir, "unknown.onnx");
				File.WriteAllBytes(validUnknown, new byte[5000]);
				Assert.True(FaceOnnxModelManager.IsValidOnnxFile(validUnknown));
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(validUnknown, "unknown.onnx")); // no pinned hash -> fail closed
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(validUnknown, FaceOnnxModelManager.YuNetFileName)); // wrong hash

				Assert.Equal(FaceOnnxModelManager.YuNetFileName, FaceOnnxModelManager.GetPreferredCachedDetectorFileName());
				Assert.Equal(FaceOnnxModelManager.SFaceRecognitionFileName, FaceOnnxModelManager.GetPreferredCachedRecognitionFileName());

				// HTTP 200 with bad SHA-256 -> reports progress %, throws InvalidDataException, and deletes .download temp file.
				var progressMessages = new List<string>();
				var badHandler = new StubHttpMessageHandler(_ =>
				{
					var content = new ByteArrayContent(new byte[5000]);
					content.Headers.ContentLength = 5000;
					return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
				});
				using (var httpClient = new HttpClient(badHandler))
				using (var mgr = new FaceOnnxModelManager(httpClient))
				{
					await Assert.ThrowsAsync<InvalidDataException>(() =>
						mgr.EnsureModelPresentAsync(
							FaceOnnxModelManager.FairFaceEthnicityFileName,
							"https://example.invalid/fairface.onnx",
							CancellationToken.None,
							msg => progressMessages.Add(msg)));
					Assert.NotEmpty(progressMessages);
					Assert.Empty(Directory.EnumerateFiles(AppPaths.ModelsDirectory, "*.download"));
				}

				// HTTP 500 -> EnsureDetectorModelPresentAsync / EnsureRecognitionModelPresentAsync throw HttpRequestException.
				var errorHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
				using (var errClient = new HttpClient(errorHandler))
				using (var errMgr = new FaceOnnxModelManager(errClient))
				{
					await Assert.ThrowsAsync<HttpRequestException>(() =>
						errMgr.EnsureDetectorModelPresentAsync(null, CancellationToken.None));
					await Assert.ThrowsAsync<HttpRequestException>(() =>
						errMgr.EnsureRecognitionModelPresentAsync(null, CancellationToken.None));
				}

				// Buffalo ZIP missing required entry -> throws InvalidOperationException and removes .zip.tmp.
				var emptyZipBytes = CreateZipBytes(new Dictionary<string, byte[]> { ["unrelated.txt"] = new byte[128] });
				var emptyZipHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new ByteArrayContent(emptyZipBytes)
				});
				using (var zipClient = new HttpClient(emptyZipHandler))
				using (var zipMgr = new FaceOnnxModelManager(zipClient))
				{
					await Assert.ThrowsAsync<InvalidOperationException>(() =>
						zipMgr.EnsureBuffaloModelsPresentAsync(requireGenderAge: false, null, CancellationToken.None));
					Assert.Empty(Directory.EnumerateFiles(AppPaths.ModelsDirectory, "*.zip.tmp"));
				}

				// Buffalo ZIP with tampered det_10g.onnx -> throws InvalidDataException and cleans temp files.
				var badDetZipBytes = CreateZipBytes(new Dictionary<string, byte[]> { [FaceOnnxModelManager.BuffaloDetFileName] = new byte[5000] });
				var badDetHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new ByteArrayContent(badDetZipBytes)
				});
				using (var zipClient2 = new HttpClient(badDetHandler))
				using (var zipMgr2 = new FaceOnnxModelManager(zipClient2))
				{
					await Assert.ThrowsAsync<InvalidDataException>(() =>
						zipMgr2.EnsureBuffaloModelsPresentAsync(requireGenderAge: false, null, CancellationToken.None));
					Assert.Empty(Directory.EnumerateFiles(AppPaths.ModelsDirectory, "*.tmp"));
				}

				// Cancelled token propagates OperationCanceledException cleanly.
				using var cts = new CancellationTokenSource();
				cts.Cancel();
				using (var mgrCancel = new FaceOnnxModelManager(new HttpClient(badHandler)))
				{
					await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
						mgrCancel.EnsureDetectorModelPresentAsync(null, cts.Token));
					await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
						mgrCancel.EnsureRecognitionModelPresentAsync(null, cts.Token));
				}
			}
			finally
			{
				TryDeleteDir(tempDir);
			}
		}

		// ----------------------------------------------------------------
		// MainForm.Misc, MainForm.Thumbnails & MainForm.FaceAnalysis
		// ----------------------------------------------------------------

		[Fact]
		public void MainForm_FindVlcPathNormalizeMiscActionsAndFaceStatus_WorkAsExpected()
		{
			var tempDir = CreateTempDir("mp_misc_vlc");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);

				var vlcDir = Path.Combine(tempDir, "vlc_dir");
				Directory.CreateDirectory(vlcDir);
				var libVlcDll = Path.Combine(vlcDir, "libvlc.dll");
				File.WriteAllBytes(libVlcDll, new byte[] { 1, 2, 3 });

				Assert.Equal(vlcDir, MainForm.FindVlcPathForTests(vlcDir, tempDir));
				Assert.Equal(vlcDir, MainForm.FindVlcPathForTests($"\"{libVlcDll}\";{vlcDir}", tempDir));
				Assert.Null(MainForm.FindVlcPathForTests($"  ; {Path.Combine(tempDir, "missing")} ", tempDir));
				Assert.Null(MainForm.NormalizeCandidatePathForTests("   "));
				Assert.True(MainForm.ContainsLibVlcBinaryForTests(vlcDir));
				Assert.False(MainForm.ContainsLibVlcBinaryForTests(tempDir));

				// BuildFaceScanCompletionMessage combinations
				var msgSingle = MainForm.BuildFaceScanCompletionMessage(
					new PlaylistFaceScanSummary(TotalVideos: 1, ScannedCount: 1, SkippedCount: 0, FailedCount: 0, MissingCount: 0, TotalUniqueSubjects: 1),
					new FaceScanOptions(false, false));
				Assert.Contains("1 scanned", msgSingle, StringComparison.Ordinal);
				Assert.Contains("1 unique subject", msgSingle, StringComparison.Ordinal);

				var msgMulti = MainForm.BuildFaceScanCompletionMessage(
					new PlaylistFaceScanSummary(TotalVideos: 4, ScannedCount: 0, SkippedCount: 1, FailedCount: 2, MissingCount: 1, TotalUniqueSubjects: 3),
					new FaceScanOptions(true, true));
				Assert.Contains("1 cached", msgMulti, StringComparison.Ordinal);
				Assert.Contains("2 failed", msgMulti, StringComparison.Ordinal);
				Assert.Contains("1 missing", msgMulti, StringComparison.Ordinal);
				Assert.Contains("3 unique subjects", msgMulti, StringComparison.Ordinal);

				var msgEmpty = MainForm.BuildFaceScanCompletionMessage(
					new PlaylistFaceScanSummary(0, 0, 0, 0, 0, 0),
					new FaceScanOptions(false, false));
				Assert.Contains("0 videos", msgEmpty, StringComparison.Ordinal);

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					StaTestHelper.WaitPumping(form.AddPathsAsync(new[] { Path.Combine(tempDir, "does_not_exist.mp4") }));
					Assert.Equal("Folder or file not found", form.StatusLabelForTests.Text);

					form.SetLastScannedDirectoryForTests(null);
					StaTestHelper.WaitPumping(form.RescanLastDirectoryForTestsAsync());
					Assert.Equal("No previous directory to rescan", form.StatusLabelForTests.Text);

					form.OpenFromAnotherInstance(new[] { Path.Combine(tempDir, "queued.mp4") });
					form.SetScanningEnabledForTests(false);
					form.SetScanningEnabledForTests(true);

					var usageTask = form.GetCacheUsageForTestsAsync();
					StaTestHelper.WaitPumping(usageTask);
					var usage = usageTask.GetAwaiter().GetResult();
					Assert.True(usage.TotalBytes >= 0);

					// Face analysis empty playlist + consent decline + snapshot cleanup
					form.FaceConsentPromptOverride = _ => true;
					form.StartPlaylistFaceScanForTests();
					Assert.Contains("empty", form.StatusLabelForTests.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase);

					Directory.CreateDirectory(AppPaths.FaceSnapshotsDirectory);
					var staleSnap = Path.Combine(AppPaths.FaceSnapshotsDirectory, "stale.bmp");
					File.WriteAllBytes(staleSnap, new byte[16]);
					var staleDir = Path.Combine(AppPaths.FaceSnapshotsDirectory, "scan_stale");
					Directory.CreateDirectory(staleDir);
					var clearTask = form.ClearAllFaceDataCoreAsync();
					StaTestHelper.WaitPumping(clearTask);
					var (_, clearErrors) = clearTask.GetAwaiter().GetResult();
					Assert.Empty(clearErrors);
					Assert.False(File.Exists(staleSnap));
					Assert.False(Directory.Exists(staleDir));

					using var dummyDet = new FacialAnalyzer(new StubFaceDetector());
					form.AttachLiveFaceAnalyzerForTests(dummyDet, enableFaceAnalysis: false);
					Assert.False(form.FaceAnalysisEnabledForTests);
				});
			}
			finally
			{
				TryDeleteDir(tempDir);
			}
		}

		[Fact]
		public void MainForm_ThumbnailsPipeline_HandlesCorruptDeletionLruEvictionAndGeneration()
		{
			var tempDir = CreateTempDir("mp_thumbs_pipe");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);

				// 1. LoadThumbnailBitmapForTests: valid image succeeds; unreadable file returns null and deletes it.
				var validBmpPath = Path.Combine(tempDir, "valid.bmp");
				using (var bmp = CreateTestBitmap(32, 24, Color.Coral))
				{
					bmp.Save(validBmpPath, ImageFormat.Bmp);
				}
				using (var loaded = MainForm.LoadThumbnailBitmapForTests(validBmpPath))
				{
					Assert.NotNull(loaded);
					Assert.Equal(32, loaded!.Width);
				}

				var corruptPath = Path.Combine(tempDir, "corrupt.png");
				File.WriteAllBytes(corruptPath, new byte[] { 0x00, 0x01, 0x02, 0x03 });
				Assert.Null(MainForm.LoadThumbnailBitmapForTests(corruptPath));
				Assert.False(File.Exists(corruptPath));

				// 2. MainForm thumbnail generation + visible reload + LRU eviction + Clear/Refresh.
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					_ = form.Handle;

					var thumbDir = Path.Combine(tempDir, "ThumbCache");
					var videoPath1 = Path.Combine(tempDir, "v1.mp4");
					var videoPath2 = Path.Combine(tempDir, "v2.mp4");
					File.WriteAllBytes(videoPath1, new byte[] { 1, 2, 3, 4 });
					File.WriteAllBytes(videoPath2, new byte[] { 5, 6, 7, 8 });

					using var thumbCache = new ThumbnailCache(thumbDir, (args, _) =>
					{
						var partialTarget = args.Last();
						using var bmp = CreateTestBitmap(160, 90, Color.MediumSeaGreen);
						bmp.Save(partialTarget, ImageFormat.Png);
						return Task.CompletedTask;
					});
					form.SetThumbnailCacheForTests(thumbCache);

					var items = new[]
					{
						new VideoFileInfo { FilePath = videoPath1, Filename = "v1.mp4", DurationMs = 3_000 },
						new VideoFileInfo { FilePath = videoPath2, Filename = "v2.mp4", DurationMs = 5_000 }
					};
					form.SetPlaylistViewItemsForThumbnailTests(items);
					form.VisibleThumbnailPathsOverrideForTests = () => new[] { videoPath1 };

					var reported = new List<BackgroundWorkProgress>();
					var progress = new SyncProgress<BackgroundWorkProgress>(p => reported.Add(p));
					StaTestHelper.WaitPumping(form.RunThumbnailGenerationForTestsAsync(progress, CancellationToken.None));
					var deadline = Environment.TickCount64 + 3000;
					while ((form.LoadedThumbnailCountForTests < 2 || form.StatusLabelForTests.Text != "Thumbnails ready")
						&& Environment.TickCount64 < deadline)
					{
						Application.DoEvents();
						Thread.Sleep(10);
					}

					Assert.Equal(2, form.LoadedThumbnailCountForTests);
					Assert.Equal(videoPath1, form.GetThumbnailImageKeyForTests(videoPath1));
					Assert.Equal("Thumbnails ready", form.StatusLabelForTests.Text);

					// Re-replacing existing LRU entry keeps count stable; exceeding MaxThumbnailCacheEntries evicts unprotected keys first.
					form.AddThumbnailToLruCacheForTests(videoPath1, CreateTestBitmap(32, 32, Color.Blue), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { videoPath1 });
					Assert.Equal(2, form.LoadedThumbnailCountForTests);

					// Visible reload bumps LRU cleanly when already present, and fetches missing items when evicted.
					StaTestHelper.WaitPumping(form.ReloadVisibleThumbnailsForTestsAsync());
					form.ClearThumbnailCacheForTests();
					Assert.Equal(0, form.LoadedThumbnailCountForTests);
					StaTestHelper.WaitPumping(form.ReloadVisibleThumbnailsForTestsAsync());
					Assert.Equal(1, form.LoadedThumbnailCountForTests);

					// Real GetVisibleThumbnailPaths fallback (when override is unset).
					form.VisibleThumbnailPathsOverrideForTests = null;
					var unoverriddenVisible = form.GetVisibleThumbnailPathsForTests();
					Assert.Equal(2, unoverriddenVisible.Count);

					// Exercise LRU eviction above MaxThumbnailCacheEntries protecting visible paths.
					var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { videoPath1 };
					for (int k = 0; k < Constants.MaxThumbnailCacheEntries + 3; k++)
					{
						form.AddThumbnailToLruCacheForTests(
							Path.Combine(tempDir, $"extra_{k}.mp4"),
							CreateTestBitmap(16, 16, Color.Teal),
							protectedSet);
					}
					Assert.Equal(Constants.MaxThumbnailCacheEntries, form.LoadedThumbnailCountForTests);

					form.RefreshDefaultThumbnailForTests();
					form.ApplyPlaceholderToAllThumbnailItemsForTests();
					form.ScheduleThumbnailUpdateForTests();
					form.ClearThumbnailCacheForTests();
					Assert.Equal(0, form.LoadedThumbnailCountForTests);
				});
			}
			finally
			{
				TryDeleteDir(tempDir);
			}
		}

		private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
		{
			public void Report(T value) => handler(value);
		}

		private static Bitmap CreateTestBitmap(int width, int height, Color color)
		{
			var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
			using var g = Graphics.FromImage(bmp);
			g.Clear(color);
			return bmp;
		}

		private static byte[] CreateZipBytes(IReadOnlyDictionary<string, byte[]> entries)
		{
			using var ms = new MemoryStream();
			using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
			{
				foreach (var (name, data) in entries)
				{
					var entry = archive.CreateEntry(name);
					using var s = entry.Open();
					s.Write(data, 0, data.Length);
				}
			}
			return ms.ToArray();
		}

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void TryDeleteDir(string path)
		{
			try
			{
				if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
			}
			catch
			{
			}
		}
	}
}
