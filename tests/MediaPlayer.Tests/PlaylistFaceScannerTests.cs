using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PlaylistFaceScannerTests
	{
		// ----------------------------------------------------------------
		// FaceAligner tests
		// ----------------------------------------------------------------

		[Fact]
		public void FaceAligner_TryEstimateSimilarityTransform_RecoversScaleRotationAndTranslation()
		{
			// Construct landmarks by applying a known inverse transform to the canonical 112x112 reference points.
			float angleRad = 18f * MathF.PI / 180f;
			float scale = 2.5f;
			float cos = MathF.Cos(angleRad) * scale;
			float sin = MathF.Sin(angleRad) * scale;
			float offsetX = 140f;
			float offsetY = 95f;

			var src = new PointF[FaceAligner.ArcFaceReference112.Length];
			for (int i = 0; i < src.Length; i++)
			{
				var p = FaceAligner.ArcFaceReference112[i];
				src[i] = new PointF(cos * p.X - sin * p.Y + offsetX, sin * p.X + cos * p.Y + offsetY);
			}

			Assert.True(FaceAligner.TryEstimateSimilarityTransform(src, FaceAligner.ArcFaceReference112, out var transform));

			for (int i = 0; i < src.Length; i++)
			{
				var mapped = transform.Apply(src[i]);
				Assert.InRange(MathF.Abs(mapped.X - FaceAligner.ArcFaceReference112[i].X), 0f, 0.02f);
				Assert.InRange(MathF.Abs(mapped.Y - FaceAligner.ArcFaceReference112[i].Y), 0f, 0.02f);
			}
		}

		[Fact]
		public void FaceAligner_TryEstimateSimilarityTransform_RejectsDegeneratePoints()
		{
			var collapsed = Enumerable.Repeat(new PointF(50, 50), 5).ToArray();
			Assert.False(FaceAligner.TryEstimateSimilarityTransform(collapsed, FaceAligner.ArcFaceReference112, out _));
			Assert.False(FaceAligner.TryEstimateSimilarityTransform(collapsed.AsSpan(0, 3), FaceAligner.ArcFaceReference112, out _));
		}

		[Fact]
		public void FaceAligner_AlignFace112AndDescriptor_WorkWithAndWithoutKeypoints()
		{
			using var src = new Bitmap(240, 240, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(src))
			{
				g.Clear(Color.FromArgb(40, 80, 120));
				g.FillEllipse(Brushes.PeachPuff, 60, 50, 110, 130);
			}

			var withKps = new FaceBox(60, 50, 110, 130, 0.95f, new[]
			{
				new PointF(95, 95), new PointF(135, 95), new PointF(115, 118), new PointF(98, 145), new PointF(132, 145)
			});
			var withoutKps = new FaceBox(60, 50, 110, 130, 0.95f);

			using var alignedA = FaceAligner.AlignFace112(src, withKps);
			using var alignedB = FaceAligner.AlignFace112(src, withoutKps);

			Assert.Equal(FaceAligner.AlignedSize, alignedA.Width);
			Assert.Equal(FaceAligner.AlignedSize, alignedA.Height);
			Assert.Equal(FaceAligner.AlignedSize, alignedB.Width);
			Assert.Equal(FaceAligner.AlignedSize, alignedB.Height);

			var desc = FaceAligner.ComputeAppearanceDescriptor(alignedA);
			Assert.Equal(192, desc.Length);
			var norm = MathF.Sqrt(desc.Sum(v => v * v));
			Assert.InRange(norm, 0.99f, 1.01f);
		}

		// ----------------------------------------------------------------
		// FaceSubjectClusterer tests
		// ----------------------------------------------------------------

		[Fact]
		public void Cluster_GroupsReappearingUniqueSubjectsAndAggregatesAttributes()
		{
			var embAlice = MakeBasisEmbedding(0);
			var embBob = MakeBasisEmbedding(1);

			var observations = new List<FaceObservation>
			{
				// Frame 0: Alice & Bob together
				MakeObservation(frame: 0, tsMs: 1000, confidence: 0.92f, Perturb(embAlice, 0.03f, 2), age: 30, gender: "Female", race: "East Asian"),
				MakeObservation(frame: 0, tsMs: 1000, confidence: 0.88f, Perturb(embBob, 0.02f, 3), age: 44, gender: "Male", race: "White"),
				// Frame 1: Alice alone
				MakeObservation(frame: 1, tsMs: 5000, confidence: 0.95f, Perturb(embAlice, 0.04f, 4), age: 32, gender: "Female", race: "East Asian"),
				// Frame 2: Alice alone (noisy race outlier on 1 frame should lose majority vote)
				MakeObservation(frame: 2, tsMs: 10000, confidence: 0.70f, Perturb(embAlice, 0.05f, 5), age: 31, gender: "Female", race: "SE Asian"),
				// Frame 3: Bob alone
				MakeObservation(frame: 3, tsMs: 15000, confidence: 0.91f, Perturb(embBob, 0.03f, 6), age: 46, gender: "Male", race: "White"),
				// Frame 4: Alice again
				MakeObservation(frame: 4, tsMs: 20000, confidence: 0.96f, Perturb(embAlice, 0.02f, 7), age: 31, gender: "Female", race: "East Asian")
			};

			var subjects = FaceSubjectClusterer.Cluster(observations);

			Assert.Equal(2, subjects.Count);

			// Subject 1 = Alice (4 appearances, median age 31, Female, East Asian)
			var s1 = subjects[0];
			Assert.Equal(1, s1.SubjectId);
			Assert.Equal(4, s1.AppearanceCount);
			Assert.Equal(1000, s1.FirstSeenMs);
			Assert.Equal(20000, s1.LastSeenMs);
			Assert.Equal(31, s1.EstimatedAge);
			Assert.Equal(30, s1.AgeMin);
			Assert.Equal(32, s1.AgeMax);
			Assert.Equal("Female", s1.Gender);
			Assert.Equal("East Asian", s1.Race);

			// Subject 2 = Bob (2 appearances, median age 45, Male, White)
			var s2 = subjects[1];
			Assert.Equal(2, s2.SubjectId);
			Assert.Equal(2, s2.AppearanceCount);
			Assert.Equal(1000, s2.FirstSeenMs);
			Assert.Equal(15000, s2.LastSeenMs);
			Assert.Equal(45, s2.EstimatedAge);
			Assert.Equal(44, s2.AgeMin);
			Assert.Equal(46, s2.AgeMax);
			Assert.Equal("Male", s2.Gender);
			Assert.Equal("White", s2.Race);
		}

		[Fact]
		public void Cluster_NeverMergesTwoFacesVisibleInSameFrame()
		{
			// Even identical embeddings appearing simultaneously in the same frame represent two physical people.
			var sameVec = MakeBasisEmbedding(0);
			var observations = new List<FaceObservation>
			{
				MakeObservation(frame: 0, tsMs: 1000, confidence: 0.9f, sameVec, age: 25, gender: "Female", race: "White"),
				MakeObservation(frame: 0, tsMs: 1000, confidence: 0.85f, sameVec, age: 25, gender: "Female", race: "White")
			};

			var subjects = FaceSubjectClusterer.Cluster(observations);

			Assert.Equal(2, subjects.Count);
			Assert.All(subjects, s => Assert.Equal(1, s.AppearanceCount));
		}

		[Fact]
		public void Cluster_RespectsDisabledClassificationModules()
		{
			var emb = MakeBasisEmbedding(0);
			var observations = new List<FaceObservation>
			{
				MakeObservation(frame: 0, tsMs: 1000, confidence: 0.9f, emb, age: null, gender: null, race: null),
				MakeObservation(frame: 1, tsMs: 4000, confidence: 0.9f, emb, age: null, gender: null, race: null)
			};

			var subjects = FaceSubjectClusterer.Cluster(observations);
			var subject = Assert.Single(subjects);
			Assert.Equal(2, subject.AppearanceCount);
			Assert.Null(subject.EstimatedAge);
			Assert.Null(subject.Gender);
			Assert.Null(subject.Race);
		}

		[Fact]
		public void Cluster_ConsolidatesSplitSubjectAcrossDisjointFrames()
		{
			// Frame 0 (0 deg) and Frame 1 (50 deg) start below matchThreshold (0.75) so they seed two clusters.
			// Frame 2 (20 deg) is closer to Cluster 1 (cos 20° = 0.94) than Cluster 2 (cos 30° = 0.87),
			// pulling Cluster 1's centroid to ~15.5 deg so cos(centroid, Cluster 2) ≈ 0.82 >= mergeThreshold (0.80).
			var vA = FaceAligner.NormalizeL2(new[] { 1f, 0f, 0f, 0f });
			var vB = FaceAligner.NormalizeL2(new[] { MathF.Cos(50f * MathF.PI / 180f), MathF.Sin(50f * MathF.PI / 180f), 0f, 0f });
			var vMid = FaceAligner.NormalizeL2(new[] { MathF.Cos(20f * MathF.PI / 180f), MathF.Sin(20f * MathF.PI / 180f), 0f, 0f });

			var observations = new List<FaceObservation>
			{
				MakeObservation(frame: 0, tsMs: 1000, confidence: 0.3f, vA, age: 30, gender: "Female", race: "White"),
				MakeObservation(frame: 1, tsMs: 2000, confidence: 0.9f, vB, age: 32, gender: "Female", race: "White"),
				MakeObservation(frame: 2, tsMs: 3000, confidence: 1.0f, vMid, age: 31, gender: "Female", race: "White")
			};

			var subjects = FaceSubjectClusterer.Cluster(observations, matchThreshold: 0.75f, mergeThreshold: 0.80f);
			var merged = Assert.Single(subjects);
			Assert.Equal(3, merged.AppearanceCount);
			Assert.Equal(31, merged.EstimatedAge);
		}

		[Fact]
		public void BuildFaceScanCompletionMessage_FormatsCountsAndModules()
		{
			var summary = new PlaylistFaceScanSummary(TotalVideos: 5, ScannedCount: 2, SkippedCount: 3, FailedCount: 0, MissingCount: 0, TotalUniqueSubjects: 4);
			var opts = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true);

			var msg = MainForm.BuildFaceScanCompletionMessage(summary, opts);

			Assert.Contains("2 scanned", msg);
			Assert.Contains("3 cached", msg);
			Assert.Contains("4 unique subjects", msg);
			Assert.Contains("age/gender", msg);
			Assert.Contains("race/ethnicity", msg);
		}

		// ----------------------------------------------------------------
		// FaceScanMetadata & hash invalidation tests
		// ----------------------------------------------------------------

		[Fact]
		public void FaceScanMetadata_HashIsDeterministicAndInvalidatesOnFileOrModuleChange()
		{
			var t1 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
			var t2 = t1.AddSeconds(10);
			var hashA = FaceScanMetadata.ComputeFileIdentityHash(@"C:\Videos\clip.mp4", 1024, t1);
			var hashAModifiedSize = FaceScanMetadata.ComputeFileIdentityHash(@"C:\Videos\clip.mp4", 2048, t1);
			var hashAModifiedTime = FaceScanMetadata.ComputeFileIdentityHash(@"C:\Videos\clip.mp4", 1024, t2);

			var detOnly = new FaceScanOptions(EstimateAgeGender: false, EstimateRace: false);
			var withAgeGender = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: false);
			var withAll = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true);

			var scanHash = FaceScanMetadata.ComputeScanHash(hashA, withAgeGender);
			Assert.Matches("^[0-9a-f]{64}$", scanHash);
			Assert.Equal(scanHash, FaceScanMetadata.ComputeScanHash(hashA, withAgeGender));
			Assert.NotEqual(scanHash, FaceScanMetadata.ComputeScanHash(hashA, detOnly));
			Assert.NotEqual(scanHash, FaceScanMetadata.ComputeScanHash(hashA, withAll));
			Assert.NotEqual(scanHash, FaceScanMetadata.ComputeScanHash(hashAModifiedSize, withAgeGender));
			Assert.NotEqual(scanHash, FaceScanMetadata.ComputeScanHash(hashAModifiedTime, withAgeGender));

			var metadata = new Dictionary<string, string> { ["encoder"] = "Lavf60" };
			FaceScanMetadata.ApplyScanResult(metadata, hashA, withAgeGender, new VideoFaceScanResult
			{
				SampledFrameCount = 8,
				TotalDetections = 0,
				Subjects = Array.Empty<ClassifiedFaceSubject>()
			});

			// Even 0-subject videos record face_scan_hash so automated scans do not re-scan them needlessly.
			Assert.False(FaceScanMetadata.NeedsScan(metadata, hashA, withAgeGender));
			Assert.True(FaceScanMetadata.NeedsScan(metadata, hashA, withAll));
			Assert.True(FaceScanMetadata.NeedsScan(metadata, hashAModifiedSize, withAgeGender));
			Assert.True(FaceScanMetadata.NeedsScan(metadata, hashA, withAgeGender with { ForceRescan = true }));
			Assert.Equal("Lavf60", metadata["encoder"]);
			Assert.Equal("0", metadata[FaceScanMetadata.SubjectsCountKey]);
		}

		[Fact]
		public void FaceScanMetadata_ReplacesStaleSubjectTagsAndSurvivesNormalMediaMerge()
		{
			var metadata = new Dictionary<string, string> { ["encoder"] = "Lavf60" };
			var opts = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true);

			FaceScanMetadata.ApplyScanResult(metadata, "hash1", opts, new VideoFaceScanResult
			{
				SampledFrameCount = 10,
				Subjects = new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 4, EstimatedAge = 29, Gender = "Female", Race = "White" },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 2, EstimatedAge = 50, Gender = "Male", Race = "Black" }
				}
			});
			Assert.True(metadata.ContainsKey("face_subject_2"));

			// Re-scanning with fewer subjects clears stale face_subject_2 while keeping container tags.
			FaceScanMetadata.ApplyScanResult(metadata, "hash2", opts, new VideoFaceScanResult
			{
				SampledFrameCount = 10,
				Subjects = new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 6, EstimatedAge = 33, Gender = "Male", Race = "Indian" }
				}
			});
			Assert.False(metadata.ContainsKey("face_subject_2"));
			Assert.Equal("Lavf60", metadata["encoder"]);
			Assert.Equal("Indian", metadata[FaceScanMetadata.RacesKey]);

			// Normal ffprobe metadata merge (no face_scan_hash in incoming) preserves existing face_* tags.
			var ffprobeTags = new Dictionary<string, string> { ["encoder"] = "Lavf61", ["language"] = "eng" };
			var merged = FaceScanMetadata.MergeMetadataPreservingFaceTags(metadata, ffprobeTags);
			Assert.Equal("Lavf61", merged["encoder"]);
			Assert.Equal("eng", merged["language"]);
			Assert.Equal("Indian", merged[FaceScanMetadata.RacesKey]);
			Assert.Equal(metadata[FaceScanMetadata.ScanHashKey], merged[FaceScanMetadata.ScanHashKey]);
		}

		// ----------------------------------------------------------------
		// FfmpegProcessRunner frame sampling arguments tests
		// ----------------------------------------------------------------

		[Fact]
		public void BuildSampleFramesArguments_ProducesSafeArgumentListForShortLongAndUnknownDurations()
		{
			var videoPath = @"C:\My Videos\sample ""clip"" (2026).mp4";
			var pattern = @"C:\Temp\scan_123\frame_%04d.jpg";

			var longArgs = FfmpegProcessRunner.BuildSampleFramesArguments(videoPath, durationMs: 120_000, maxFrames: 24, maxWidth: 640, pattern);
			Assert.Contains(videoPath, longArgs);
			Assert.Contains(pattern, longArgs);
			Assert.Equal("24", longArgs[longArgs.ToList().IndexOf("-frames:v") + 1]);
			Assert.Contains("scale='min(640,iw)':-2", longArgs[longArgs.ToList().IndexOf("-vf") + 1]);

			var shortArgs = FfmpegProcessRunner.BuildSampleFramesArguments(videoPath, durationMs: 1_500, maxFrames: 24, maxWidth: 640, pattern);
			Assert.Equal("4", shortArgs[shortArgs.ToList().IndexOf("-frames:v") + 1]);

			var unknownArgs = FfmpegProcessRunner.BuildSampleFramesArguments(videoPath, durationMs: 0, maxFrames: 16, maxWidth: 640, pattern);
			Assert.Equal("16", unknownArgs[unknownArgs.ToList().IndexOf("-frames:v") + 1]);
			Assert.StartsWith("fps=0.5,", unknownArgs[unknownArgs.ToList().IndexOf("-vf") + 1]);
		}

		// ----------------------------------------------------------------
		// End-to-end PlaylistFaceScanner + SQLite cache + PlaylistDatabase tests
		// ----------------------------------------------------------------

		[Fact]
		public async Task ScanPlaylistAsync_ScansOncePersistsTagsAndSkipsUnchangedVideosOnRepeat()
		{
			var tempDir = CreateTempDir();
			try
			{
				var videoA = CreateDummyVideoFile(tempDir, "interview.mp4", "video-a-bytes");
				var videoB = CreateDummyVideoFile(tempDir, "monologue.mp4", "video-b-bytes");
				var videoC = CreateDummyVideoFile(tempDir, "landscape.mp4", "video-c-bytes");

				var diskDbPath = Path.Combine(tempDir, "disk_cache.db");
				var playlistDbPath = Path.Combine(tempDir, "playlist.db");

				using var diskDb = PersistentDiskDatabase.CreateIsolatedForTests(diskDbPath, tempDir);
				using var playlistDb = new PlaylistDatabase(playlistDbPath);
				var store = new IsolatedSqliteFaceStore(diskDb, playlistDb);

				var extractor = new FakeVideoFrameExtractor(framesPerVideo: 4);
				var analyzer = new FakeVideoFrameFaceAnalyzer(new Dictionary<string, Func<int, long, IReadOnlyList<FaceObservation>>>(StringComparer.OrdinalIgnoreCase)
				{
					[videoA] = (idx, ts) => idx switch
					{
						0 => new[]
						{
							MakeObservation(idx, ts, 0.94f, MakeBasisEmbedding(0), 31, "Female", "East Asian"),
							MakeObservation(idx, ts, 0.91f, MakeBasisEmbedding(1), 45, "Male", "White")
						},
						2 => new[]
						{
							MakeObservation(idx, ts, 0.93f, Perturb(MakeBasisEmbedding(0), 0.02f, 2), 33, "Female", "East Asian")
						},
						_ => Array.Empty<FaceObservation>()
					},
					[videoB] = (idx, ts) => new[]
					{
						MakeObservation(idx, ts, 0.90f, MakeBasisEmbedding(2), 26, "Male", "Black")
					},
					[videoC] = (_, _) => Array.Empty<FaceObservation>()
				});

				var scanner = new PlaylistFaceScanner(extractor, analyzer, store);
				var options = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true);

				var playlist = new List<VideoFileInfo>
				{
					MakeVideoInfo(videoA, 20_000),
					MakeVideoInfo(videoB, 15_000),
					MakeVideoInfo(videoC, 10_000)
				};

				var updatedFirstPass = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
				var firstSummary = await scanner.ScanPlaylistAsync(
					playlist,
					options,
					onFileUpdated: updated => updatedFirstPass[updated.FilePath] = updated);

				Assert.Equal(3, firstSummary.TotalVideos);
				Assert.Equal(3, firstSummary.ScannedCount);
				Assert.Equal(0, firstSummary.SkippedCount);
				Assert.Equal(0, firstSummary.FailedCount);
				Assert.Equal(3, firstSummary.TotalUniqueSubjects); // 2 in A + 1 in B + 0 in C
				Assert.Equal(3, extractor.CallCount);

				// Verify metadata tags on Video A
				var aTagged = updatedFirstPass[videoA];
				Assert.Equal("2", aTagged.Metadata[FaceScanMetadata.SubjectsCountKey]);
				Assert.Equal("det+rec+age_gender+race", aTagged.Metadata[FaceScanMetadata.ScanModulesKey]);
				Assert.Matches("^[0-9a-f]{64}$", aTagged.Metadata[FaceScanMetadata.ScanHashKey]);
				Assert.Contains("Subject 1 (Age 31-33, Female, East Asian)", aTagged.Metadata[FaceScanMetadata.SubjectsSummaryKey]);
				Assert.Contains("Subject 2 (Age 45, Male, White)", aTagged.Metadata[FaceScanMetadata.SubjectsSummaryKey]);
				Assert.True(aTagged.Metadata.ContainsKey("face_subject_1"));
				Assert.True(aTagged.Metadata.ContainsKey("face_subject_2"));

				// Verify searchable in BOTH PersistentDiskDatabase (Database Viewer) AND PlaylistDatabase
				var diskQuery = await diskDb.QueryTableAsync("MediaCache", "East Asian");
				Assert.Equal(1, diskQuery.Rows.Count);
				var playlistSearch = await playlistDb.SearchFilesAsync("East Asian");
				Assert.Single(playlistSearch);
				Assert.Equal(aTagged.Metadata[FaceScanMetadata.ScanHashKey], playlistSearch[0].Metadata[FaceScanMetadata.ScanHashKey]);

				// Second automated scan with fresh un-tagged playlist items (simulating app restart / reload):
				// saved face_scan_hash in disk cache prevents ANY re-scanning!
				extractor.ResetCounts();
				analyzer.ResetCounts();
				var reloadedPlaylist = new List<VideoFileInfo>
				{
					MakeVideoInfo(videoA, 20_000),
					MakeVideoInfo(videoB, 15_000),
					MakeVideoInfo(videoC, 10_000)
				};

				var hydratedSecondPass = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
				var secondSummary = await scanner.ScanPlaylistAsync(
					reloadedPlaylist,
					options,
					onFileUpdated: updated => hydratedSecondPass[updated.FilePath] = updated);

				Assert.Equal(0, secondSummary.ScannedCount);
				Assert.Equal(3, secondSummary.SkippedCount);
				Assert.Equal(3, secondSummary.TotalUniqueSubjects);
				Assert.Equal(0, extractor.CallCount);
				Assert.Equal(0, analyzer.CallCount);
				Assert.Equal(3, hydratedSecondPass.Count);
				Assert.Equal("East Asian, White", hydratedSecondPass[videoA].Metadata[FaceScanMetadata.RacesKey]);
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public async Task ScanPlaylistAsync_RescansOnlyModifiedFilesOrWhenAdditionalModuleIsEnabled()
		{
			var tempDir = CreateTempDir();
			try
			{
				var videoA = CreateDummyVideoFile(tempDir, "clipA.mp4", "aaa");
				var videoB = CreateDummyVideoFile(tempDir, "clipB.mp4", "bbb");

				using var diskDb = PersistentDiskDatabase.CreateIsolatedForTests(Path.Combine(tempDir, "disk.db"), tempDir);
				var store = new IsolatedSqliteFaceStore(diskDb, null);
				var extractor = new FakeVideoFrameExtractor(framesPerVideo: 2);
				var analyzer = new FakeVideoFrameFaceAnalyzer(new Dictionary<string, Func<int, long, IReadOnlyList<FaceObservation>>>(StringComparer.OrdinalIgnoreCase)
				{
					[videoA] = (idx, ts) => new[] { MakeObservation(idx, ts, 0.9f, MakeBasisEmbedding(0), 28, "Female", "Latino/Hispanic") },
					[videoB] = (idx, ts) => new[] { MakeObservation(idx, ts, 0.9f, MakeBasisEmbedding(1), 40, "Male", "Indian") }
				});
				var scanner = new PlaylistFaceScanner(extractor, analyzer, store);

				// Initial scan: Age & Gender only (Race disabled)
				var ageGenderOnly = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: false);
				var playlist = new List<VideoFileInfo> { MakeVideoInfo(videoA, 10_000), MakeVideoInfo(videoB, 10_000) };
				var updated = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
				await scanner.ScanPlaylistAsync(playlist, ageGenderOnly, onFileUpdated: u => updated[u.FilePath] = u);
				Assert.False(updated[videoA].Metadata.ContainsKey(FaceScanMetadata.RacesKey));

				// Modify ONLY videoA on disk (size + timestamp change)
				File.WriteAllText(videoA, "aaa-modified-content-longer");
				File.SetLastWriteTimeUtc(videoA, DateTime.UtcNow.AddSeconds(5));

				extractor.ResetCounts();
				var afterEdit = await scanner.ScanPlaylistAsync(
					new[] { updated[videoA], updated[videoB] },
					ageGenderOnly,
					onFileUpdated: u => updated[u.FilePath] = u);

				Assert.Equal(1, afterEdit.ScannedCount);
				Assert.Equal(1, afterEdit.SkippedCount);
				Assert.Equal(1, extractor.CallCount);

				// Now enable Race / Ethnicity -> hash changes for both videos so both upgrade with race tags
				extractor.ResetCounts();
				var withRace = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true);
				var afterModuleUpgrade = await scanner.ScanPlaylistAsync(
					new[] { updated[videoA], updated[videoB] },
					withRace,
					onFileUpdated: u => updated[u.FilePath] = u);

				Assert.Equal(2, afterModuleUpgrade.ScannedCount);
				Assert.Equal(0, afterModuleUpgrade.SkippedCount);
				Assert.Equal("Latino/Hispanic", updated[videoA].Metadata[FaceScanMetadata.RacesKey]);
				Assert.Equal("Indian", updated[videoB].Metadata[FaceScanMetadata.RacesKey]);
				Assert.Equal("det+rec+age_gender+race", updated[videoA].Metadata[FaceScanMetadata.ScanModulesKey]);
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public async Task ScanPlaylistAsync_CancellationPreservesCompletedVideosForResume()
		{
			var tempDir = CreateTempDir();
			try
			{
				var videoA = CreateDummyVideoFile(tempDir, "first.mp4", "first");
				var videoB = CreateDummyVideoFile(tempDir, "second.mp4", "second");

				using var diskDb = PersistentDiskDatabase.CreateIsolatedForTests(Path.Combine(tempDir, "disk.db"), tempDir);
				var store = new IsolatedSqliteFaceStore(diskDb, null);
				using var cts = new CancellationTokenSource();

				var extractor = new FakeVideoFrameExtractor(framesPerVideo: 2, onExtract: path =>
				{
					if (string.Equals(path, videoB, StringComparison.OrdinalIgnoreCase))
					{
						cts.Cancel();
					}
				});
				var analyzer = new FakeVideoFrameFaceAnalyzer(new Dictionary<string, Func<int, long, IReadOnlyList<FaceObservation>>>(StringComparer.OrdinalIgnoreCase)
				{
					[videoA] = (idx, ts) => new[] { MakeObservation(idx, ts, 0.9f, MakeBasisEmbedding(0), 22, "Female", "White") },
					[videoB] = (idx, ts) => new[] { MakeObservation(idx, ts, 0.9f, MakeBasisEmbedding(1), 52, "Male", "Middle Eastern") }
				});
				var scanner = new PlaylistFaceScanner(extractor, analyzer, store);
				var options = new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true);
				var playlist = new[] { MakeVideoInfo(videoA, 10_000), MakeVideoInfo(videoB, 10_000) };

				await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
					scanner.ScanPlaylistAsync(playlist, options, cancellationToken: cts.Token));

				// Resume without cancellation: first.mp4 is skipped via saved hash, only second.mp4 is scanned.
				var resumeExtractor = new FakeVideoFrameExtractor(framesPerVideo: 2);
				var resumeScanner = new PlaylistFaceScanner(resumeExtractor, analyzer, store);
				var resumeSummary = await resumeScanner.ScanPlaylistAsync(playlist, options);

				Assert.Equal(1, resumeSummary.SkippedCount);
				Assert.Equal(1, resumeSummary.ScannedCount);
				Assert.Equal(1, resumeExtractor.CallCount);
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public async Task PlaylistDatabase_UpgradesLegacySchemaAndPreservesFaceMetadata()
		{
			var tempDir = CreateTempDir();
			try
			{
				var dbPath = Path.Combine(tempDir, "legacy_playlist.db");
				// Create a legacy v1.1 MediaFiles table without the new FaceScanHash/FaceSubjectsSummary/Metadata columns.
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE MediaFiles (
							FilePath TEXT PRIMARY KEY,
							Filename TEXT,
							Directory TEXT,
							DurationMs INTEGER,
							LastPlayed TEXT
						);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed)
						VALUES ('C:\old.mp4', 'old.mp4', 'C:\', 5000, '2026-01-01T00:00:00Z');", conn);
					cmd.ExecuteNonQuery();
				}

				using var db = new PlaylistDatabase(dbPath);
				var legacy = await db.GetFileAsync(@"C:\old.mp4");
				Assert.NotNull(legacy);
				Assert.Equal("old.mp4", legacy.Filename);

				var metadata = new Dictionary<string, string>();
				FaceScanMetadata.ApplyScanResult(
					metadata,
					"legacy-file-hash",
					new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true),
					new VideoFaceScanResult
					{
						SampledFrameCount = 6,
						Subjects = new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 3, EstimatedAge = 37, Gender = "Female", Race = "SE Asian" } }
					});
				var upgraded = new VideoFileInfo
				{
					FilePath = @"C:\new.mp4",
					Filename = "new.mp4",
					Directory = @"C:\",
					DurationMs = 9000,
					Metadata = metadata
				};

				Assert.True(await db.UpsertFileAsync(upgraded));
				var restored = await db.GetFileAsync(@"C:\new.mp4");
				Assert.NotNull(restored);
				Assert.Equal("SE Asian", restored.Metadata[FaceScanMetadata.RacesKey]);
				Assert.Single(await db.SearchFilesAsync("SE Asian"));
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		[Fact]
		public void JsonPlaylistRoundTrip_PreservesFaceScanMetadataAndHash()
		{
			var tempDir = CreateTempDir();
			try
			{
				var videoPath = CreateDummyVideoFile(tempDir, "tagged.mp4", "content");
				var metadata = new Dictionary<string, string>();
				FaceScanMetadata.ApplyScanResult(
					metadata,
					"abc123",
					new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true),
					new VideoFaceScanResult
					{
						SampledFrameCount = 5,
						Subjects = new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 4, EstimatedAge = 29, Gender = "Male", Race = "White" } }
					});

				var file = new VideoFileInfo
				{
					FilePath = videoPath,
					Filename = "tagged.mp4",
					DurationMs = 12_000,
					Metadata = metadata
				};

				var jsonPath = Path.Combine(tempDir, "faces.json");
				// Default JSON export omits face_* tags for privacy; opt-in includeFaceMetadata preserves them.
				PlaylistFiles.Save(jsonPath, new[] { file });
				var defaultLoaded = Assert.Single(PlaylistFiles.Load(jsonPath));
				Assert.True(defaultLoaded.Metadata == null || !defaultLoaded.Metadata.ContainsKey(FaceScanMetadata.ScanHashKey));

				PlaylistFiles.Save(jsonPath, new[] { file }, includeFaceMetadata: true);
				var loaded = PlaylistFiles.Load(jsonPath);

				var entry = Assert.Single(loaded);
				Assert.NotNull(entry.Metadata);
				Assert.Equal(metadata[FaceScanMetadata.ScanHashKey], entry.Metadata![FaceScanMetadata.ScanHashKey]);
				Assert.Equal("White", entry.Metadata[FaceScanMetadata.RacesKey]);
			}
			finally
			{
				CleanupTempDir(tempDir);
			}
		}

		// ----------------------------------------------------------------
		// Test helpers & fakes
		// ----------------------------------------------------------------

		private static float[] MakeBasisEmbedding(int axis, int dims = 16)
		{
			var v = new float[dims];
			v[axis % dims] = 1f;
			return v;
		}

		private static float[] Perturb(float[] basis, float delta, int otherAxis)
		{
			var copy = (float[])basis.Clone();
			copy[otherAxis % copy.Length] += delta;
			return FaceAligner.NormalizeL2(copy);
		}

		private static FaceObservation MakeObservation(
			int frame,
			long tsMs,
			float confidence,
			float[] embedding,
			int? age,
			string? gender,
			string? race) => new()
		{
			FrameIndex = frame,
			TimestampMs = tsMs,
			Confidence = confidence,
			Box = new FaceBox(10, 10, 80, 80, confidence),
			Embedding = embedding,
			EstimatedAge = age,
			Gender = gender,
			Race = race
		};

		private static VideoFileInfo MakeVideoInfo(string path, long durationMs)
		{
			var fi = new FileInfo(path);
			return new VideoFileInfo
			{
				FilePath = fi.FullName,
				Filename = fi.Name,
				Extension = fi.Extension,
				Directory = fi.DirectoryName ?? string.Empty,
				FileSize = fi.Length,
				LastModified = fi.LastWriteTimeUtc,
				DurationMs = durationMs
			};
		}

		private static string CreateDummyVideoFile(string dir, string name, string content)
		{
			var path = Path.Combine(dir, name);
			File.WriteAllText(path, content);
			return path;
		}

		private static string CreateTempDir()
		{
			var path = Path.Combine(Path.GetTempPath(), $"MediaPlayerFaceScanTests_{Guid.NewGuid():N}");
			Directory.CreateDirectory(path);
			return path;
		}

		private static void CleanupTempDir(string path)
		{
			SqliteConnection.ClearAllPools();
			try { Directory.Delete(path, recursive: true); } catch { }
		}

		private sealed class IsolatedSqliteFaceStore(PersistentDiskDatabase diskDb, PlaylistDatabase? playlistDb) : IFaceMetadataStore
		{
			public Task<VideoFileInfo?> GetCachedFileAsync(string filePath) => diskDb.GetCachedFileAsync(filePath);

			public async Task SaveFileAsync(VideoFileInfo file)
			{
				await diskDb.UpsertFileAsync(file).ConfigureAwait(false);
				if (playlistDb != null)
				{
					await playlistDb.UpsertFileAsync(file).ConfigureAwait(false);
				}
			}
		}

		private sealed class FakeVideoFrameExtractor(int framesPerVideo, Action<string>? onExtract = null) : IVideoFrameExtractor
		{
			public int CallCount { get; private set; }
			public string LastVideoPath { get; private set; } = string.Empty;

			public void ResetCounts() => CallCount = 0;

			public Task<IReadOnlyList<SampledVideoFrame>> ExtractFramesAsync(
				string videoPath,
				long durationMs,
				int maxFrames,
				CancellationToken cancellationToken)
			{
				onExtract?.Invoke(videoPath);
				cancellationToken.ThrowIfCancellationRequested();
				CallCount++;
				LastVideoPath = videoPath;

				var frames = new List<SampledVideoFrame>(framesPerVideo);
				for (int i = 0; i < framesPerVideo; i++)
				{
					var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
					bmp.Tag = videoPath;
					long ts = durationMs > 0 ? i * (durationMs / Math.Max(1, framesPerVideo)) : i * 1000L;
					frames.Add(new SampledVideoFrame(i, ts, bmp));
				}

				return Task.FromResult<IReadOnlyList<SampledVideoFrame>>(frames);
			}
		}

		private sealed class FakeVideoFrameFaceAnalyzer(
			Dictionary<string, Func<int, long, IReadOnlyList<FaceObservation>>> perVideo) : IVideoFrameFaceAnalyzer
		{
			public int CallCount { get; private set; }
			public bool HasWorkingDetector => true;
			public bool HasRecognitionModel => true;
			public bool HasGenderAgeModel => true;
			public bool HasEthnicityModel => true;

			public void ResetCounts() => CallCount = 0;

			public IReadOnlyList<FaceObservation> AnalyzeFrameForScan(
				Bitmap frame,
				int frameIndex,
				long timestampMs,
				bool extractEmbedding,
				bool estimateAgeGender,
				bool estimateRace)
			{
				CallCount++;
				var videoPath = frame.Tag as string ?? string.Empty;
				if (!perVideo.TryGetValue(videoPath, out var generator))
				{
					return Array.Empty<FaceObservation>();
				}

				var raw = generator(frameIndex, timestampMs);
				return raw.Select(obs => new FaceObservation
				{
					FrameIndex = obs.FrameIndex,
					TimestampMs = obs.TimestampMs,
					Confidence = obs.Confidence,
					Box = obs.Box,
					Embedding = extractEmbedding ? obs.Embedding : Array.Empty<float>(),
					EstimatedAge = estimateAgeGender ? obs.EstimatedAge : null,
					Gender = estimateAgeGender ? obs.Gender : null,
					Race = estimateRace ? obs.Race : null
				}).ToList();
			}
		}
	}
}
