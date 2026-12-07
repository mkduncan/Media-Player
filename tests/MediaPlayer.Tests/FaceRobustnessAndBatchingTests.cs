using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class FaceRobustnessAndBatchingTests
	{
		// ----------------------------------------------------------------
		// Fail-closed SHA-256 verification
		// ----------------------------------------------------------------

		[Fact]
		public void IsVerifiedModel_FailsClosedForUnknownModelNamesAndTamperedFiles()
		{
			var tempDir = CreateTempDir();
			try
			{
				var fakeOnnx = Path.Combine(tempDir, "custom_unpinned.onnx");
				var bytes = new byte[8192];
				bytes[0] = 0x08;
				bytes[1] = 0x07;
				File.WriteAllBytes(fakeOnnx, bytes);

				Assert.True(FaceOnnxModelManager.IsValidOnnxFile(fakeOnnx));

				// Unknown / unpinned model name MUST be rejected (fail closed).
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(fakeOnnx, "custom_unpinned.onnx"));
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(fakeOnnx, string.Empty));
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(fakeOnnx, "   "));

				// Known model name with wrong bytes MUST also be rejected.
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(fakeOnnx, FaceOnnxModelManager.YuNetFileName));
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		// ----------------------------------------------------------------
		// Partial content hashing (head + middle + tail 64 KB + length)
		// ----------------------------------------------------------------

		[Fact]
		public void ComputePartialContentHash_DetectsHeadMiddleTailAndSizeChanges_IgnoresRenameAndMtime()
		{
			var tempDir = CreateTempDir();
			try
			{
				// 320 KB file (> 3 * 64 KB) exercises all three 64 KB sample windows.
				const int fileLen = 320 * 1024;
				var data = new byte[fileLen];
				for (int i = 0; i < data.Length; i++)
				{
					data[i] = (byte)((i * 31 + 17) & 0xFF);
				}

				var pathA = Path.Combine(tempDir, "clip_original.mp4");
				File.WriteAllBytes(pathA, data);
				var hashOriginal = FaceScanMetadata.ComputePartialContentHash(pathA);
				Assert.Matches("^[0-9a-f]{64}$", hashOriginal);

				// Touching mtime leaves partial content hash identical.
				File.SetLastWriteTimeUtc(pathA, DateTime.UtcNow.AddDays(-10));
				Assert.Equal(hashOriginal, FaceScanMetadata.ComputePartialContentHash(pathA));

				// Moving/renaming leaves partial content hash identical.
				var pathMoved = Path.Combine(tempDir, "subfolder", "clip_renamed.mp4");
				Directory.CreateDirectory(Path.GetDirectoryName(pathMoved)!);
				File.Move(pathA, pathMoved);
				Assert.Equal(hashOriginal, FaceScanMetadata.ComputePartialContentHash(pathMoved));

				// 1-byte edit in first 64 KB invalidates immediately.
				var headEdited = (byte[])data.Clone();
				headEdited[1234] ^= 0xFF;
				var pathHead = Path.Combine(tempDir, "head.mp4");
				File.WriteAllBytes(pathHead, headEdited);
				Assert.NotEqual(hashOriginal, FaceScanMetadata.ComputePartialContentHash(pathHead));

				// 1-byte edit in middle 64 KB invalidates immediately.
				var midEdited = (byte[])data.Clone();
				midEdited[fileLen / 2] ^= 0xFF;
				var pathMid = Path.Combine(tempDir, "mid.mp4");
				File.WriteAllBytes(pathMid, midEdited);
				Assert.NotEqual(hashOriginal, FaceScanMetadata.ComputePartialContentHash(pathMid));

				// 1-byte edit in last 64 KB invalidates immediately.
				var tailEdited = (byte[])data.Clone();
				tailEdited[fileLen - 100] ^= 0xFF;
				var pathTail = Path.Combine(tempDir, "tail.mp4");
				File.WriteAllBytes(pathTail, tailEdited);
				Assert.NotEqual(hashOriginal, FaceScanMetadata.ComputePartialContentHash(pathTail));

				// Truncating/appending invalidates immediately.
				var pathLonger = Path.Combine(tempDir, "longer.mp4");
				File.WriteAllBytes(pathLonger, data.Concat(new byte[] { 0x00 }).ToArray());
				Assert.NotEqual(hashOriginal, FaceScanMetadata.ComputePartialContentHash(pathLonger));
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public async Task ScanPlaylistAsync_TouchingMtimeOrRenamingWithMetadataDoesNotRescan()
		{
			var tempDir = CreateTempDir();
			try
			{
				var videoPath = Path.Combine(tempDir, "talk.mp4");
				File.WriteAllBytes(videoPath, Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray());

				using var diskDb = PersistentDiskDatabase.CreateIsolatedForTests(Path.Combine(tempDir, "disk.db"), tempDir);
				var store = new InMemoryFaceStore(diskDb);
				var extractor = new StubFrameExtractor(framesPerVideo: 3);
				var analyzer = new StubAnalyzer();
				var scanner = new PlaylistFaceScanner(extractor, analyzer, store);
				var options = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: false);

				VideoFileInfo? scannedEntry = null;
				var first = await scanner.ScanPlaylistAsync(
					new[] { MakeVideo(videoPath) },
					options,
					onFileUpdated: u => scannedEntry = u);

				Assert.Equal(1, first.ScannedCount);
				Assert.NotNull(scannedEntry);

				// Touch file mtime without changing bytes -> skipped without re-scan!
				File.SetLastWriteTimeUtc(videoPath, DateTime.UtcNow.AddHours(3));
				extractor.CallCount = 0;
				var afterTouch = await scanner.ScanPlaylistAsync(new[] { MakeVideo(videoPath) }, options);
				Assert.Equal(0, afterTouch.ScannedCount);
				Assert.Equal(1, afterTouch.SkippedCount);
				Assert.Equal(0, extractor.CallCount);

				// Move/rename file on disk (even with fresh empty playlist metadata!) -> still skipped via partial content hash!
				var movedPath = Path.Combine(tempDir, "renamed_talk.mp4");
				File.Move(videoPath, movedPath);
				var movedEntry = MakeVideo(movedPath);

				extractor.CallCount = 0;
				VideoFileInfo? hydratedMoved = null;
				var afterMove = await scanner.ScanPlaylistAsync(
					new[] { movedEntry },
					options,
					onFileUpdated: u => hydratedMoved = u);
				Assert.Equal(0, afterMove.ScannedCount);
				Assert.Equal(1, afterMove.SkippedCount);
				Assert.Equal(0, extractor.CallCount);
				Assert.NotNull(hydratedMoved);
				Assert.Equal("1", hydratedMoved!.Metadata[FaceScanMetadata.SubjectsCountKey]);
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		// ----------------------------------------------------------------
		// Batched FairFace decoding & batch embedding equivalence
		// ----------------------------------------------------------------

		[Fact]
		public void DecodeFairFaceBatchOutputs_MatchesSingleFaceDecodingAndCanonicalGenderOrder()
		{
			// 3 faces: race [3, 7], gender [3, 2] (raw [Male, Female]), age [3, 9]
			var raceBatch = new float[21];
			var genderBatch = new float[6];
			var ageBatch = new float[27];

			for (int n = 0; n < 3; n++)
			{
				for (int c = 0; c < 7; c++) raceBatch[n * 7 + c] = (n + 1) * 0.5f + c * 0.1f;
				genderBatch[n * 2 + 0] = n == 1 ? 2.5f : -1.2f; // raw Male logit
				genderBatch[n * 2 + 1] = n == 1 ? -2.0f : 1.8f; // raw Female logit
				for (int c = 0; c < 9; c++) ageBatch[n * 9 + c] = (n - 1) * 0.3f + c * 0.2f;
			}

			var batchDecoded = FacialAnalyzer.DecodeFairFaceBatchOutputs(
				new (string, float[])[]
				{
					("race_output", raceBatch),
					("gender_output", genderBatch),
					("age_output", ageBatch)
				},
				batchSize: 3);

			Assert.Equal(3, batchDecoded.Length);
			for (int n = 0; n < 3; n++)
			{
				var single = FacialAnalyzer.DecodeFairFaceOutputs(new (string, float[])[]
				{
					("race_output", raceBatch.Skip(n * 7).Take(7).ToArray()),
					("gender_output", genderBatch.Skip(n * 2).Take(2).ToArray()),
					("age_output", ageBatch.Skip(n * 9).Take(9).ToArray())
				});

				Assert.Equal(single.RaceLogits, batchDecoded[n].RaceLogits);
				Assert.Equal(single.GenderLogits, batchDecoded[n].GenderLogits);
				Assert.Equal(single.AgeLogits, batchDecoded[n].AgeLogits);
			}

			// Verify canonical [Female, Male] swap: face 0 is Female-dominant (index 0 > index 1), face 1 is Male-dominant (index 1 > index 0).
			Assert.True(batchDecoded[0].GenderLogits[0] > batchDecoded[0].GenderLogits[1]);
			Assert.True(batchDecoded[1].GenderLogits[1] > batchDecoded[1].GenderLogits[0]);
		}

		[Fact]
		public void ExtractFaceEmbeddingsBatch_ReturnsEmptyEmbeddingsWhenNoRecognitionModelLoaded()
		{
			using var analyzer = new FacialAnalyzer();
			using var frame = new Bitmap(320, 240, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(frame))
			{
				g.Clear(Color.FromArgb(25, 35, 50));
				g.FillEllipse(Brushes.PeachPuff, 20, 40, 70, 90);
				g.FillEllipse(Brushes.Tan, 120, 50, 75, 95);
				g.FillEllipse(Brushes.Sienna, 225, 45, 70, 90);
			}

			var boxes = new[]
			{
				new FaceBox(20, 40, 70, 90, 0.95f),
				new FaceBox(120, 50, 75, 95, 0.92f),
				new FaceBox(225, 45, 70, 90, 0.90f)
			};

			// Must NOT silently fall back to a 192-d color histogram when no verified recognition model is loaded.
			var batched = analyzer.ExtractFaceEmbeddingsBatch(frame, boxes);
			Assert.Equal(3, batched.Count);

			for (int i = 0; i < boxes.Length; i++)
			{
				var single = analyzer.ExtractFaceEmbedding(frame, boxes[i]);
				Assert.Empty(batched[i]);
				Assert.Empty(single);
			}
		}

		// ----------------------------------------------------------------
		// Robustness: progress reporting, missing detector, missing FFmpeg, corrupt video
		// ----------------------------------------------------------------

		[Fact]
		public async Task ScanPlaylistAsync_ReportsPerVideoFrameProgressAndPlaylistProgress()
		{
			var tempDir = CreateTempDir();
			try
			{
				var videoA = Path.Combine(tempDir, "a.mp4");
				var videoB = Path.Combine(tempDir, "b.mp4");
				File.WriteAllText(videoA, "clip-a");
				File.WriteAllText(videoB, "clip-b");

				using var diskDb = PersistentDiskDatabase.CreateIsolatedForTests(Path.Combine(tempDir, "disk.db"), tempDir);
				var store = new InMemoryFaceStore(diskDb);
				var scanner = new PlaylistFaceScanner(new StubFrameExtractor(framesPerVideo: 4), new StubAnalyzer(), store);

				var reports = new List<PlaylistFaceScanProgress>();
				var progress = new SyncProgress<PlaylistFaceScanProgress>(reports.Add);

				var summary = await scanner.ScanPlaylistAsync(
					new[] { MakeVideo(videoA), MakeVideo(videoB) },
					new FaceScanOptions(),
					progress: progress);

				Assert.Equal(2, summary.ScannedCount);
				var frameReports = reports.Where(r => r.CurrentVideoTotalFrames == 4).ToList();
				Assert.Equal(8, frameReports.Count); // 4 frames * 2 videos
				Assert.Contains(frameReports, r => r.CurrentFilename == "a.mp4" && r.CurrentVideoFrame == 1 && r.Message.Contains("frame 1/4", StringComparison.Ordinal));
				Assert.Contains(frameReports, r => r.CurrentFilename == "b.mp4" && r.CurrentVideoFrame == 4 && r.Message.Contains("frame 4/4", StringComparison.Ordinal));
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public async Task ScanPlaylistAsync_ThrowsClearErrorWhenDetectorMissingOrFfmpegMissing_SkipsCorruptVideo()
		{
			var tempDir = CreateTempDir();
			try
			{
				var corruptPath = Path.Combine(tempDir, "corrupt.mp4");
				var healthyPath = Path.Combine(tempDir, "healthy.mp4");
				File.WriteAllText(corruptPath, "not-a-valid-mp4");
				File.WriteAllText(healthyPath, "valid-video-bytes");

				using var diskDb = PersistentDiskDatabase.CreateIsolatedForTests(Path.Combine(tempDir, "disk.db"), tempDir);
				var store = new InMemoryFaceStore(diskDb);

				// 1. Missing detector throws InvalidOperationException with clear message.
				var noDetectorScanner = new PlaylistFaceScanner(
					new StubFrameExtractor(2),
					new StubAnalyzer { HasWorkingDetector = false },
					store);
				var detEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
					noDetectorScanner.ScanPlaylistAsync(new[] { MakeVideo(healthyPath) }, new FaceScanOptions()));
				Assert.Contains("detector", detEx.Message, StringComparison.OrdinalIgnoreCase);

				// 2. Missing FFmpeg (Win32Exception) aborts immediately without retrying remaining videos.
				var missingFfmpegExtractor = new StubFrameExtractor(2, throwOnPath: _ => new Win32Exception("ffmpeg not found"));
				var noFfmpegScanner = new PlaylistFaceScanner(missingFfmpegExtractor, new StubAnalyzer(), store);
				await Assert.ThrowsAsync<Win32Exception>(() =>
					noFfmpegScanner.ScanPlaylistAsync(new[] { MakeVideo(corruptPath), MakeVideo(healthyPath) }, new FaceScanOptions()));
				Assert.Equal(1, missingFfmpegExtractor.CallCount);

				// 3. Corrupt video (InvalidOperationException from ffmpeg) increments FailedCount and continues scanning healthy video.
				var partialErrorExtractor = new StubFrameExtractor(2, throwOnPath: p =>
					string.Equals(p, corruptPath, StringComparison.OrdinalIgnoreCase)
						? new InvalidOperationException("moov atom not found")
						: null);
				var resilientScanner = new PlaylistFaceScanner(partialErrorExtractor, new StubAnalyzer(), store);
				var summary = await resilientScanner.ScanPlaylistAsync(
					new[] { MakeVideo(corruptPath), MakeVideo(healthyPath) },
					new FaceScanOptions());

				Assert.Equal(2, summary.TotalVideos);
				Assert.Equal(1, summary.FailedCount);
				Assert.Equal(1, summary.ScannedCount);
				Assert.Equal(1, summary.TotalUniqueSubjects);
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		// ----------------------------------------------------------------
		// Test doubles & helpers
		// ----------------------------------------------------------------

		private sealed class SyncProgress<T> : IProgress<T>
		{
			private readonly Action<T> _callback;
			public SyncProgress(Action<T> callback) => _callback = callback;
			public void Report(T value) => _callback(value);
		}

		private sealed class InMemoryFaceStore : IFaceMetadataStore
		{
			private readonly PersistentDiskDatabase _db;
			public InMemoryFaceStore(PersistentDiskDatabase db) => _db = db;
			public Task<VideoFileInfo?> GetCachedFileAsync(string filePath) => _db.GetCachedFileAsync(filePath);
			public Task<VideoFileInfo?> GetCachedFileAsync(string filePath, string? fileHash) => _db.GetCachedFileForFaceScanAsync(filePath, fileHash);
			public Task SaveFileAsync(VideoFileInfo file) => _db.UpsertFileAsync(file);
		}

		private sealed class StubFrameExtractor : IVideoFrameExtractor
		{
			private readonly int _framesPerVideo;
			private readonly Func<string, Exception?>? _throwOnPath;
			public int CallCount { get; set; }

			public StubFrameExtractor(int framesPerVideo, Func<string, Exception?>? throwOnPath = null)
			{
				_framesPerVideo = framesPerVideo;
				_throwOnPath = throwOnPath;
			}

			public Task<IReadOnlyList<SampledVideoFrame>> ExtractFramesAsync(
				string videoPath,
				long durationMs,
				int maxFrames,
				CancellationToken cancellationToken)
			{
				CallCount++;
				cancellationToken.ThrowIfCancellationRequested();
				var err = _throwOnPath?.Invoke(videoPath);
				if (err != null) throw err;

				var list = new List<SampledVideoFrame>(_framesPerVideo);
				for (int i = 0; i < _framesPerVideo; i++)
				{
					list.Add(new SampledVideoFrame(i, i * 1000L, new Bitmap(32, 32, PixelFormat.Format32bppArgb)));
				}
				return Task.FromResult<IReadOnlyList<SampledVideoFrame>>(list);
			}
		}

		private sealed class StubAnalyzer : IVideoFrameFaceAnalyzer
		{
			public bool HasWorkingDetector { get; set; } = true;
			public bool HasRecognitionModel => true;
			public bool HasGenderAgeModel => true;
			public bool HasEthnicityModel => true;

			public IReadOnlyList<FaceObservation> AnalyzeFrameForScan(
				Bitmap frame,
				int frameIndex,
				long timestampMs,
				bool extractEmbedding,
				bool estimateAgeGender,
				bool estimateRace)
			{
				var emb = new float[16];
				emb[0] = 1f;
				return new[]
				{
					new FaceObservation
					{
						FrameIndex = frameIndex,
						TimestampMs = timestampMs,
						Confidence = 0.95f,
						QualityScore = 0.85f,
						IsGoodForAttributes = true,
						Box = new FaceBox(4, 4, 20, 20, 0.95f),
						Embedding = emb,
						EstimatedAge = estimateAgeGender ? 30 : null,
						Gender = estimateAgeGender ? "Female" : null,
						Race = estimateRace ? "White" : null
					}
				};
			}
		}

		private static VideoFileInfo MakeVideo(string path) => new()
		{
			FilePath = path,
			Filename = Path.GetFileName(path),
			Extension = Path.GetExtension(path),
			Directory = Path.GetDirectoryName(path) ?? string.Empty,
			DurationMs = 10_000
		};

		private static string CreateTempDir()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"MediaPlayerFaceRobust_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void CleanupTempDir(string dir)
		{
			try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
		}
	}
}
