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
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>
	/// Conformance tests covering Phase 3 deterministic face-pipeline requirements:
	/// whole-video sampling coverage (App2-B1), burst tracklets &amp; adaptive shot gaps (App2-B2),
	/// quality-gated outlier-resistant clustering &amp; ordering (App2-B3, App2-B16), scale-invariant
	/// area-averaged quality scoring &amp; strict low-quality abstention (App2-B8), zero-disk in-memory
	/// live analysis (App2-B9), FFmpeg timeout fallback (App2-B11), and fail-closed model loading (App2-B17).
	/// </summary>
	public sealed class FacePipelineConformanceTests
	{
		// ----------------------------------------------------------------
		// App2-B1: Whole-video sampling coverage (1 min, 30 min, 3 h) + uniform thinning
		// ----------------------------------------------------------------

		[Theory]
		[InlineData(60_000L)]       // 1 min
		[InlineData(1_800_000L)]    // 30 min
		[InlineData(10_800_000L)]   // 3 hours
		public void BuildSeekBurstPlanArguments_CoversAtLeast95PercentOfDuration(long durationMs)
		{
			var plan = FfmpegProcessRunner.BuildSeekBurstPlanArguments(
				@"C:\Videos\long.mp4",
				durationMs,
				Constants.FaceScanDefaultMaxFramesPerVideo,
				Constants.FaceAnalysisMaxDetectWidth,
				@"C:\Temp\scan");

			Assert.True(plan.Count >= 6, $"Expected multi-anchor plan for {durationMs}ms, got {plan.Count}");
			long lastRequestedMs = plan[^1].AnchorTimestampMs;
			double coverage = lastRequestedMs / (double)durationMs;
			Assert.True(coverage >= 0.95, $"Last requested timestamp {lastRequestedMs}ms covered only {coverage:P1} of {durationMs}ms.");

			// Verify -ss argument on the final command matches >=95% of duration and preserves exact PTS.
			var lastArgs = plan[^1].Arguments;
			int ssIdx = lastArgs.ToList().IndexOf("-ss");
			Assert.True(ssIdx >= 0 && ssIdx + 1 < lastArgs.Count);
			double ssSeconds = double.Parse(lastArgs[ssIdx + 1], System.Globalization.CultureInfo.InvariantCulture);
			Assert.True(ssSeconds >= (durationMs / 1000.0) * 0.95);
			Assert.Contains("-copyts", lastArgs);
			Assert.Contains("-fps_mode", lastArgs);
			int vfIdx = lastArgs.ToList().IndexOf("-vf");
			Assert.True(vfIdx >= 0 && vfIdx + 1 < lastArgs.Count);
			Assert.Contains("metadata=mode=print:file=burst_", lastArgs[vfIdx + 1], StringComparison.Ordinal);
		}

		[Fact]
		public void AdaptiveFrameSelector_UniformThinningSpansFirstAndLastTenthOnStaticCandidates()
		{
			using var solid = new Bitmap(64, 36, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(solid)) g.Clear(Color.FromArgb(80, 90, 100));
			var sig = FrameVisualSignature.Compute(solid);

			const int count = 200;
			var sigs = Enumerable.Repeat(sig, count).ToList();
			var timestamps = Enumerable.Range(0, count).Select(i => i * 6000L).ToList();

			var kept = AdaptiveFrameSelector.SelectIndices(sigs, timestamps, maxFrames: 20, staticMinGapMs: 6000);

			Assert.Equal(20, kept.Count);
			Assert.Contains(kept, i => i < count / 10);            // First tenth [0..19]
			Assert.Contains(kept, i => i >= count - (count / 10)); // Last tenth [180..199]
			Assert.Contains(kept, i => i >= 80 && i <= 120);       // Middle coverage
		}

		// ----------------------------------------------------------------
		// App2-B2: Adaptive shot gap (12s identical frames stay in 1 shot) + burst tracklets
		// ----------------------------------------------------------------

		[Fact]
		public void ShotBoundaryDetector_IdenticalFrames12SecondsApart_AreNotSplitWhenSamplingIntervalIs12s()
		{
			using var frame = new Bitmap(64, 36, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(frame)) g.Clear(Color.FromArgb(40, 120, 180));
			var sig = FrameVisualSignature.Compute(frame);

			var shots = ShotBoundaryDetector.DetectShots(
				new[] { sig, sig, sig, sig },
				new long[] { 0, 12_000, 24_000, 36_000 });

			Assert.Equal(new[] { 0, 0, 0, 0 }, shots);
		}

		[Fact]
		public void BurstTracklets_KeepConsecutiveBurstFramesInSameShotAndProduceMultiMemberTracklets()
		{
			using var frame = new Bitmap(64, 36, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(frame)) g.Clear(Color.FromArgb(120, 140, 160));
			var sig = FrameVisualSignature.Compute(frame);

			// 3 burst frames 350ms apart at anchor 0, then 3 burst frames at anchor 30s.
			var timestamps = new long[] { 0, 350, 700, 30_000, 30_350, 30_700 };
			var shots = ShotBoundaryDetector.DetectShots(Enumerable.Repeat(sig, 6).ToList(), timestamps);

			Assert.Equal(shots[0], shots[1]);
			Assert.Equal(shots[1], shots[2]);
			Assert.Equal(shots[3], shots[4]);
			Assert.Equal(shots[4], shots[5]);

			var emb = MakeUnitBasis(0);
			var obs = new List<FaceObservation>();
			for (int i = 0; i < 6; i++)
			{
				obs.Add(new FaceObservation
				{
					FrameIndex = i,
					ShotId = shots[i],
					TimestampMs = timestamps[i],
					Confidence = 0.92f,
					QualityScore = 0.85f,
					Box = new FaceBox(100 + (i % 3) * 2, 100, 80, 90, 0.92f),
					Embedding = emb
				});
			}

			var tracklets = FaceTrackletBuilder.BuildTracklets(obs);
			Assert.True(tracklets.Average(t => t.Members.Count) > 1.5, "Burst sampling must yield multi-member tracklets.");
		}

		// ----------------------------------------------------------------
		// App2-B3 & App2-B16: Outlier-resistant clustering, minimum evidence, and documented sort order
		// ----------------------------------------------------------------

		[Fact]
		public void Cluster_TwoTenMemberClustersWithSingleOutlierPairBelow0165_StillMerge()
		{
			var embMain = MakeUnitBasis(0, dims: 16);
			var embOutlierPos = MakeUnitBasis(1, dims: 16);
			var embOutlierNeg = Negate(embOutlierPos);

			// Build two 10-member groups of the same identity across 20 shots:
			//   - Shots 0..8 and 10..18 are crisp frontal embeddings near embMain.
			//   - Shot 9 leans +embOutlierPos (cos ~0.46 with embMain), while Shot 19 leans -embOutlierPos (cos ~0.46 with embMain).
			// Their cross-pair cosine similarity is 0.46^2 - (1 - 0.46^2) = -0.577 < 0.165.
			// An unweighted all-pairs minimum veto (< 0.165) would block merging; quality-weighted low-percentile linkage merges all 20!
			var observations = new List<FaceObservation>(20);
			int frame = 0;
			for (int s = 0; s < 10; s++)
			{
				var emb = s == 9
					? BlendUnit(embMain, embOutlierPos, 0.46f)
					: PerturbUnit(embMain, 0.04f, s + 2);
				observations.Add(new FaceObservation
				{
					FrameIndex = frame++,
					ShotId = s,
					TimestampMs = s * 2000L,
					Confidence = s == 9 ? 0.72f : 0.95f,
					QualityScore = s == 9 ? 0.35f : 0.90f,
					Box = new FaceBox(100, 100, 80, 90, 0.90f),
					Embedding = emb
				});
			}
			for (int s = 10; s < 20; s++)
			{
				var emb = s == 19
					? BlendUnit(embMain, embOutlierNeg, 0.46f)
					: PerturbUnit(embMain, 0.04f, (s - 10) + 2);
				observations.Add(new FaceObservation
				{
					FrameIndex = frame++,
					ShotId = s,
					TimestampMs = s * 2000L,
					Confidence = s == 19 ? 0.72f : 0.95f,
					QualityScore = s == 19 ? 0.35f : 0.90f,
					Box = new FaceBox(120, 100, 80, 90, 0.90f),
					Embedding = emb
				});
			}

			float outlierCrossSim = FaceSubjectClusterer.CosineSimilarity(observations[9].Embedding, observations[19].Embedding);
			Assert.True(outlierCrossSim < 0.165f, $"Test setup requires cross-pair sim < 0.165, got {outlierCrossSim:F3}");

			var subjects = FaceSubjectClusterer.Cluster(observations);
			var merged = Assert.Single(subjects);
			Assert.Equal(20, merged.AppearanceCount);
		}

		[Fact]
		public void Cluster_DropsIsolatedSingleLowQualityNoise_AndOrdersEqualScreenTimeByFirstSeenAscending()
		{
			var embA = MakeUnitBasis(0);
			var embB = MakeUnitBasis(1);
			var embNoise = MakeUnitBasis(2);

			var obs = new List<FaceObservation>
			{
				// Subject B appears later (t=10s) with 1 high-quality detection (same screen time as Subject A).
				new() { FrameIndex = 1, ShotId = 1, TimestampMs = 10_000, Confidence = 0.94f, QualityScore = 0.85f, Embedding = embB, Gender = "Male" },
				// Subject A appears earlier (t=2s) with 1 high-quality detection.
				new() { FrameIndex = 0, ShotId = 0, TimestampMs = 2_000, Confidence = 0.94f, QualityScore = 0.85f, Embedding = embA, Gender = "Female" },
				// Isolated single low-quality stray false detection -> must not spawn a 3rd subject.
				new() { FrameIndex = 2, ShotId = 2, TimestampMs = 15_000, Confidence = 0.55f, QualityScore = 0.18f, IsGoodForAttributes = false, Embedding = embNoise }
			};

			var subjects = FaceSubjectClusterer.Cluster(obs);

			Assert.Equal(2, subjects.Count);
			Assert.Equal(2_000, subjects[0].FirstSeenMs);
			Assert.Equal("Female", subjects[0].Gender);
			Assert.Equal(10_000, subjects[1].FirstSeenMs);
			Assert.Equal("Male", subjects[1].Gender);
		}

		// ----------------------------------------------------------------
		// App2-B8: Scale-invariant 112x112 area-averaged sharpness + strict "uncertain" when all faces low quality
		// ----------------------------------------------------------------

		[Fact]
		public void QualityScorer_SameFaceAt60PxAnd400PxWithSameRelativeBlur_GetsSharpnessWithinZeroPointOne()
		{
			// Build a high-resolution face template with moderate smooth detail, then render the exact same
			// template scaled to 60x60 and 400x400 inside padded canvases so both have identical relative blur.
			using var master = new Bitmap(200, 200, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(master))
			{
				g.Clear(Color.FromArgb(180, 150, 130));
				using var browBrush = new SolidBrush(Color.FromArgb(70, 55, 45));
				using var cheekBrush = new SolidBrush(Color.FromArgb(215, 185, 165));
				// Low-to-mid-frequency facial features scaled proportionally to face size.
				g.FillEllipse(cheekBrush, 20, 25, 160, 150);
				g.FillRectangle(browBrush, 44, 66, 36, 10);
				g.FillRectangle(browBrush, 120, 66, 36, 10);
				g.FillEllipse(browBrush, 52, 82, 22, 14);
				g.FillEllipse(browBrush, 126, 82, 22, 14);
				g.FillRectangle(browBrush, 92, 92, 16, 38);
				g.FillRectangle(browBrush, 68, 146, 64, 12);
			}

			using var smallCanvas = RenderScaledFace(master, faceSize: 60, out var smallBox);
			using var largeCanvas = RenderScaledFace(master, faceSize: 400, out var largeBox);

			// Apply a genuine multi-pass box blur (Gaussian approximation) to the master template before scaling
			// so both 60px and 400px carry identical relative blur (App2-B8).
			using var blurredMaster = ApplyBoxBlur(master, radius: 5, passes: 3);
			using var blurredSmallCanvas = RenderScaledFace(blurredMaster, faceSize: 60, out var blurredSmallBox);
			using var blurredLargeCanvas = RenderScaledFace(blurredMaster, faceSize: 400, out var blurredLargeBox);

			var qSmall = FaceQualityScorer.Assess(smallCanvas, smallBox);
			var qLarge = FaceQualityScorer.Assess(largeCanvas, largeBox);
			var qBlurredSmall = FaceQualityScorer.Assess(blurredSmallCanvas, blurredSmallBox);
			var qBlurredLarge = FaceQualityScorer.Assess(blurredLargeCanvas, blurredLargeBox);

			float diffSharp = MathF.Abs(qSmall.SharpnessScore - qLarge.SharpnessScore);
			float diffBlurred = MathF.Abs(qBlurredSmall.SharpnessScore - qBlurredLarge.SharpnessScore);
			Assert.True(diffSharp <= 0.10f,
				$"Expected sharp 60px ({qSmall.SharpnessScore:F3}) and 400px ({qLarge.SharpnessScore:F3}) sharpness within 0.10, got diff={diffSharp:F3}.");
			Assert.True(diffBlurred <= 0.10f,
				$"Expected blurred 60px ({qBlurredSmall.SharpnessScore:F3}) and 400px ({qBlurredLarge.SharpnessScore:F3}) sharpness within 0.10, got diff={diffBlurred:F3}.");
			Assert.True(qBlurredSmall.SharpnessScore < qSmall.SharpnessScore - 0.15f,
				$"Expected real blur to lower 60px sharpness by >0.15 (sharp={qSmall.SharpnessScore:F3}, blurred={qBlurredSmall.SharpnessScore:F3}).");
			Assert.True(qBlurredLarge.SharpnessScore < qLarge.SharpnessScore - 0.15f,
				$"Expected real blur to lower 400px sharpness by >0.15 (sharp={qLarge.SharpnessScore:F3}, blurred={qBlurredLarge.SharpnessScore:F3}).");
		}

		[Fact]
		public void QualityScorer_ReadableThreeQuarterYaw_RemainsAttributeEligible_WhileExtremeDistortedPoseFails()
		{
			// Readable 3/4 yaw (yawRatio ~ 1.55, level eyes, normal pitch) should be down-weighted vs frontal
			// without hitting a discontinuous cliff below MinPoseForAttributes (0.20).
			var threeQuarter = new FaceBox(100, 100, 120, 140, 0.90f, new[]
			{
				new PointF(140, 155),
				new PointF(180, 155),
				new PointF(191, 180), // noseRelX = 31 -> yawRatio = 31 / 20 = 1.55
				new PointF(145, 210),
				new PointF(185, 210)
			});
			var (poseThreeQuarter, yawThreeQuarter, _) = FaceQualityScorer.ScorePose(threeQuarter);
			Assert.True(yawThreeQuarter > 1.45f, $"Expected yawRatio > 1.45, got {yawThreeQuarter:F2}");
			Assert.True(poseThreeQuarter < 0.50f, $"Expected 3/4 pose down-weighted < 0.50, got {poseThreeQuarter:F3}");
			Assert.True(poseThreeQuarter >= FaceQualityScorer.MinPoseForAttributes,
				$"Expected readable 3/4 pose >= MinPoseForAttributes ({FaceQualityScorer.MinPoseForAttributes}), got {poseThreeQuarter:F3}");

			// Extreme combined yaw (nose pushed along rotated eye axis) + steep roll (~75 deg) + collapsed pitch
			// should fail MinPoseForAttributes.
			var distorted = new FaceBox(100, 100, 120, 140, 0.90f, new[]
			{
				new PointF(140, 140),
				new PointF(155, 195), // ~75 deg roll
				new PointF(165, 225), // extreme yaw along eye axis
				new PointF(138, 173), // collapsed pitch (mouthRelY < 0.35 * eyeDist)
				new PointF(142, 177)
			});
			var (poseDistorted, _, _) = FaceQualityScorer.ScorePose(distorted);
			Assert.True(poseDistorted < FaceQualityScorer.MinPoseForAttributes,
				$"Expected extreme multi-axis distortion < MinPoseForAttributes ({FaceQualityScorer.MinPoseForAttributes}), got {poseDistorted:F3}");
		}

		private static Bitmap ApplyBoxBlur(Bitmap source, int radius, int passes)
		{
			int w = source.Width;
			int h = source.Height;
			var cur = new Color[w * h];
			for (int y = 0; y < h; y++)
				for (int x = 0; x < w; x++)
					cur[y * w + x] = source.GetPixel(x, y);

			var tmp = new Color[w * h];
			for (int p = 0; p < passes; p++)
			{
				// Horizontal pass
				for (int y = 0; y < h; y++)
				{
					for (int x = 0; x < w; x++)
					{
						int r = 0, g = 0, b = 0, n = 0;
						for (int dx = -radius; dx <= radius; dx++)
						{
							int sx = Math.Clamp(x + dx, 0, w - 1);
							var c = cur[y * w + sx];
							r += c.R; g += c.G; b += c.B; n++;
						}
						tmp[y * w + x] = Color.FromArgb(255, r / n, g / n, b / n);
					}
				}
				// Vertical pass
				for (int y = 0; y < h; y++)
				{
					for (int x = 0; x < w; x++)
					{
						int r = 0, g = 0, b = 0, n = 0;
						for (int dy = -radius; dy <= radius; dy++)
						{
							int sy = Math.Clamp(y + dy, 0, h - 1);
							var c = tmp[sy * w + x];
							r += c.R; g += c.G; b += c.B; n++;
						}
						cur[y * w + x] = Color.FromArgb(255, r / n, g / n, b / n);
					}
				}
			}

			var result = new Bitmap(w, h, PixelFormat.Format32bppArgb);
			for (int y = 0; y < h; y++)
				for (int x = 0; x < w; x++)
					result.SetPixel(x, y, cur[y * w + x]);
			return result;
		}

		[Fact]
		public void SubjectWithOnlyLowQualityFaces_EmitsUncertainForAgeGenderAndRace()
		{
			var emb = MakeUnitBasis(0);
			var lowQualityOnly = new List<FaceObservation>
			{
				new()
				{
					FrameIndex = 0, ShotId = 0, TimestampMs = 1000, Confidence = 0.62f, QualityScore = 0.22f,
					IsGoodForAttributes = false, Embedding = emb,
					FairFaceGenderLogits = new[] { 4.0f, -4.0f },
					FairFaceAgeLogits = new[] { -4f, -4f, -2f, 4.0f, 0f, -2f, -4f, -4f, -4f },
					RaceLogits = new[] { 4.0f, -2f, -2f, -2f, -2f, -2f, -2f }
				},
				new()
				{
					FrameIndex = 1, ShotId = 0, TimestampMs = 1350, Confidence = 0.64f, QualityScore = 0.24f,
					IsGoodForAttributes = false, Embedding = PerturbUnit(emb, 0.03f, 1),
					FairFaceGenderLogits = new[] { 4.0f, -4.0f },
					FairFaceAgeLogits = new[] { -4f, -4f, -2f, 4.0f, 0f, -2f, -4f, -4f, -4f },
					RaceLogits = new[] { 4.0f, -2f, -2f, -2f, -2f, -2f, -2f }
				}
			};

			var subject = Assert.Single(FaceSubjectClusterer.Cluster(lowQualityOnly));
			Assert.True(subject.AgeUncertain);
			Assert.Equal(FaceModelLabelSet.UncertainLabel, subject.AgeBucket);
			Assert.True(subject.GenderUncertain);
			Assert.Equal(FaceModelLabelSet.UncertainLabel, subject.Gender);
			Assert.True(subject.RaceUncertain);
			Assert.Equal(FaceModelLabelSet.UncertainLabel, subject.Race);
		}

		// ----------------------------------------------------------------
		// App2-B9: Live in-memory analysis writes ZERO files under FaceAnalysisSnapshots\
		// ----------------------------------------------------------------

		[Fact]
		public void LiveFaceAnalysis_CapturesInMemory_WritesZeroSnapshotFiles_AndSmoothsBoxes()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_live_mem_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var form = new MainForm();
					var backend = new FakePlaybackBackend
					{
						HasMedia = true,
						IsPlaying = true,
						CaptureFrameOverride = () =>
						{
							var bmp = new Bitmap(320, 180, PixelFormat.Format32bppArgb);
							using var g = Graphics.FromImage(bmp);
							g.Clear(Color.FromArgb(60, 70, 80));
							return bmp;
						}
					};
					form.InitializeForTestsWithBackend(backend);

					var detector = new StubFaceDetector(new FaceBox(80, 40, 60, 70, 0.92f));
					using var analyzer = new FacialAnalyzer(detector);
					form.AttachLiveFaceAnalyzerForTests(analyzer, enableFaceAnalysis: true);

					for (int i = 0; i < 3; i++)
					{
						form.ProcessOneFaceAnalysisFrameAsync(CancellationToken.None).GetAwaiter().GetResult();
					}

					Assert.Equal(3, backend.CaptureFrameInMemoryCalls);
					Assert.Equal(0, backend.TakeSnapshotCalls);
					Assert.Equal(Constants.FaceLiveMinDetectionScore, detector.LastScoreThresholdOverride);
					Assert.False(detector.LastSmallFaceTiling);

					// Confirm ZERO files or directories were created in FaceAnalysisSnapshots\.
					var snapDir = AppPaths.FaceSnapshotsDirectory;
					Assert.True(!Directory.Exists(snapDir) || !Directory.EnumerateFileSystemEntries(snapDir).Any(),
						"Live face analysis must never write temporary snapshot files to FaceAnalysisSnapshots.");

					// D-16: Verify box smoothing actually damps sudden detection jitter between frames.
					detector.NextBox = new FaceBox(100, 40, 60, 70, 0.92f); // +20 px jump in X
					form.ProcessOneFaceAnalysisFrameAsync(CancellationToken.None).GetAwaiter().GetResult();
					Assert.Single(form.LastLiveOverlayItemsForTests);
					float smoothedX = form.LastLiveOverlayItemsForTests[0].NormalizedBox.X * 320f;
					Assert.True(smoothedX > 80.5f && smoothedX < 99.5f,
						$"Expected smoothed X strictly between 80 and 100 (damping +20px jump), got {smoothedX:F2}.");

					// D-16: Verify 5 consecutive black frames (hardware D3D surface) raise an explicit user-facing notice.
					backend.CaptureFrameOverride = () =>
					{
						var black = new Bitmap(320, 180, PixelFormat.Format32bppArgb);
						using var g = Graphics.FromImage(black);
						g.Clear(Color.Black);
						return black;
					};
					for (int i = 0; i < MainForm.ConsecutiveBlackFramesWarnThreshold; i++)
					{
						form.ProcessOneFaceAnalysisFrameAsync(CancellationToken.None).GetAwaiter().GetResult();
					}
					Assert.Contains("hardware video surface", form.FaceAnalysisSummaryTextForTests, StringComparison.OrdinalIgnoreCase);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		// ----------------------------------------------------------------
		// D-11: Long-video streaming scan keeps peak live Bitmaps <= 3 across 30 min / 3 h clips
		// ----------------------------------------------------------------

		[Theory]
		[InlineData(1_800_000L)]    // 30 min
		[InlineData(10_800_000L)]   // 3 hours
		public async Task PlaylistFaceScanner_LongVideoStreaming_BoundsPeakLiveBitmapsAndSpans95Percent(long durationMs)
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_stream_d11_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var fakeVideo = Path.Combine(tempDir, "long_clip.mp4");
				File.WriteAllBytes(fakeVideo, new byte[1024]);

				int liveBitmaps = 0;
				int peakLiveBitmaps = 0;
				int totalStreamed = 0;

				var streamingExtractor = new FakeStreamingFrameExtractor(
					durationMs,
					onAllocate: () =>
					{
						int cur = Interlocked.Increment(ref liveBitmaps);
						int prev;
						while (cur > (prev = Volatile.Read(ref peakLiveBitmaps)))
						{
							Interlocked.CompareExchange(ref peakLiveBitmaps, cur, prev);
						}
						Interlocked.Increment(ref totalStreamed);
					},
					onDispose: () => Interlocked.Decrement(ref liveBitmaps));

				var detector = new StubFaceDetector(new FaceBox(40, 20, 48, 56, 0.92f));
				using var analyzer = new FacialAnalyzer(detector);
				var scanner = new PlaylistFaceScanner(streamingExtractor, analyzer, new NoOpFaceMetadataStore());

				var diag = await scanner.ScanSingleVideoCoreAsync(
					fakeVideo,
					effectiveDurationMs: durationMs,
					new FaceScanOptions(EstimateAgeGender: false, EstimateRace: false, MaxFramesPerVideo: 24));

				Assert.True(totalStreamed >= 150, $"Expected duration-scaled streaming budget (>=150 frames), got {totalStreamed}.");
				Assert.True(peakLiveBitmaps <= 1, $"D-11 violation: expected <= 1 live Bitmap during streaming scan, peaked at {peakLiveBitmaps}.");
				Assert.Equal(0, liveBitmaps);
				Assert.True(diag.SampledTimestampsMs.Count == totalStreamed);
				double spanFraction = diag.SampledTimestampsMs[^1] / (double)durationMs;
				Assert.True(spanFraction >= 0.95, $"Expected >=95% span on {durationMs}ms clip, got {spanFraction:P1}.");
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		// ----------------------------------------------------------------
		// App2-B11: FFmpeg TimeoutException triggers uniform SDR fallback
		// ----------------------------------------------------------------

		[Fact]
		public async Task FfmpegVideoFrameExtractor_TimeoutOnAdaptivePass_FallsBackToUniformSdr()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_timeout_fb_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				int callCount = 0;
				var invokedArgs = new List<IReadOnlyList<string>>();
				var extractor = new FfmpegVideoFrameExtractor((args, _, _, _) =>
				{
					callCount++;
					invokedArgs.Add(args);
					if (callCount == 1)
					{
						throw new TimeoutException("Simulated adaptive FFmpeg timeout");
					}
					return Task.CompletedTask;
				});

				await extractor.ExtractWithFallbackAsync(
					@"C:\Videos\clip.mp4",
					effectiveDurationMs: 15_000,
					candidateBudget: 24,
					maxFrames: 12,
					workDir: tempDir,
					outputPatternRelative: "frame_%04d.bmp",
					metadataFileName: "pts.txt",
					probe: null,
					CancellationToken.None);

				Assert.Equal(2, callCount);
				// Second invocation must be the uniform SDR fallback (contains fps= and no scene select).
				var fallbackFilter = invokedArgs[1][invokedArgs[1].ToList().IndexOf("-vf") + 1];
				Assert.Contains("fps=", fallbackFilter, StringComparison.Ordinal);
				Assert.DoesNotContain("gt(scene", fallbackFilter, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		// ----------------------------------------------------------------
		// App2-B17: FacialAnalyzer.Load* fails closed on tampered / unverified ONNX files
		// ----------------------------------------------------------------

		[Fact]
		public void FacialAnalyzer_LoadMethods_FailClosedOnTamperedOrUnverifiedOnnxFiles()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_failclosed_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var fakeBytes = new byte[8192];
				fakeBytes[0] = 0x08;
				fakeBytes[1] = 0x07;

				var tamperedYuNet = Path.Combine(tempDir, FaceOnnxModelManager.YuNetFileName);
				var tamperedSFace = Path.Combine(tempDir, FaceOnnxModelManager.SFaceRecognitionFileName);
				var tamperedGa = Path.Combine(tempDir, FaceOnnxModelManager.BuffaloGenderAgeFileName);
				var tamperedFf = Path.Combine(tempDir, FaceOnnxModelManager.FairFaceEthnicityFileName);
				var unknownModel = Path.Combine(tempDir, "unpinned_custom.onnx");
				foreach (var p in new[] { tamperedYuNet, tamperedSFace, tamperedGa, tamperedFf, unknownModel })
				{
					File.WriteAllBytes(p, fakeBytes);
				}

				using var analyzer = new FacialAnalyzer();
				analyzer.LoadDetector(tamperedYuNet);
				analyzer.LoadDetector(unknownModel);
				analyzer.LoadRecognitionModel(tamperedSFace);
				analyzer.LoadGenderAgeModel(tamperedGa);
				analyzer.LoadEthnicityModel(tamperedFf);

				Assert.False(analyzer.HasWorkingDetector);
				Assert.False(analyzer.HasRecognitionModel);
				Assert.False(analyzer.HasGenderAgeModel);
				Assert.False(analyzer.HasEthnicityModel);

				// App2-B17: Public detector constructors must also fail closed BEFORE creating an ONNX session.
				Assert.Throws<InvalidDataException>(() => new YuNetFaceDetector(tamperedYuNet));
				Assert.Throws<InvalidDataException>(() => new ScfrdFaceDetector(Path.Combine(tempDir, FaceOnnxModelManager.BuffaloDetFileName)));

				// App2-B17: VerifyModelFileStrict must reject an in-place same-length/same-mtime byte flip.
				var tamperedScfrd = Path.Combine(tempDir, FaceOnnxModelManager.BuffaloDetFileName);
				File.WriteAllBytes(tamperedScfrd, fakeBytes);
				var originalWrite = File.GetLastWriteTimeUtc(tamperedScfrd);
				var flipped = (byte[])fakeBytes.Clone();
				flipped[128] ^= 0xFF;
				File.WriteAllBytes(tamperedScfrd, flipped);
				File.SetLastWriteTimeUtc(tamperedScfrd, originalWrite);
				Assert.False(FaceOnnxModelManager.VerifyModelFileStrict(tamperedScfrd, FaceOnnxModelManager.BuffaloDetFileName));
				Assert.Throws<InvalidDataException>(() => new ScfrdFaceDetector(tamperedScfrd));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void OverlapsBaseDetection_SuppressesNestedTileDuplicates_AndKeepsAdjacentSmallFaces()
		{
			var baseFaces = new[] { new FaceBox(490f, 100f, 300f, 350f, 0.94f) };

			// Nested partial sub-face detected inside the large close-up face (IoU ~ 0.32 < NMS 0.35, but IoMin = 1.0).
			var nestedTileDup = new FaceBox(550f, 170f, 180f, 190f, 0.78f);
			Assert.True(ScfrdFaceDetector.OverlapsBaseDetection(nestedTileDup, baseFaces));

			// Shifted partial tile box whose center lies inside the large base box.
			var shiftedTileDup = new FaceBox(420f, 150f, 180f, 200f, 0.74f);
			Assert.True(ScfrdFaceDetector.OverlapsBaseDetection(shiftedTileDup, baseFaces));

			// Distinct small face standing beside the large close-up face must be kept.
			var adjacentSmallFace = new FaceBox(220f, 210f, 48f, 56f, 0.82f);
			Assert.False(ScfrdFaceDetector.OverlapsBaseDetection(adjacentSmallFace, baseFaces));

			// Tile box whose center falls barely inside the corner of a base box with low IoMin (< 0.45)
			// must NOT be blindly dropped by a center-in-box rule (N-6).
			var cornerSmallFace = new FaceBox(455f, 70f, 80f, 80f, 0.80f); // center (495,110) inside base, overlap 45x50 = 2250 / 6400 = 0.35 < 0.45
			Assert.False(ScfrdFaceDetector.OverlapsBaseDetection(cornerSmallFace, baseFaces));

			// ComputeMaxTileFacePx scales proportionally with content height (>= 140 px on 720p, not capped at 112 px).
			Assert.True(ScfrdFaceDetector.ComputeMaxTileFacePx(new Rectangle(0, 0, 1280, 720)) >= 200f);
			Assert.Equal(140f, ScfrdFaceDetector.ComputeMaxTileFacePx(new Rectangle(0, 0, 640, 480)), precision: 2);
		}

		// ----------------------------------------------------------------
		// Helpers
		// ----------------------------------------------------------------

		private static Bitmap RenderScaledFace(Bitmap master, int faceSize, out FaceBox box)
		{
			int pad = Math.Max(40, faceSize / 4);
			int canvasSize = faceSize + pad * 2;
			var canvas = new Bitmap(canvasSize, canvasSize, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(canvas))
			{
				g.Clear(Color.FromArgb(90, 95, 100));
				g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
				g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
				g.DrawImage(master, new Rectangle(pad, pad, faceSize, faceSize));
			}

			var kps = new[]
			{
				new PointF(pad + faceSize * 0.315f, pad + faceSize * 0.445f),
				new PointF(pad + faceSize * 0.685f, pad + faceSize * 0.445f),
				new PointF(pad + faceSize * 0.500f, pad + faceSize * 0.580f),
				new PointF(pad + faceSize * 0.360f, pad + faceSize * 0.760f),
				new PointF(pad + faceSize * 0.640f, pad + faceSize * 0.760f)
			};
			box = new FaceBox(pad, pad, faceSize, faceSize, 0.94f, kps);
			return canvas;
		}

		private static float[] MakeUnitBasis(int axis, int dims = 16)
		{
			var v = new float[dims];
			v[axis % dims] = 1.0f;
			return v;
		}

		private static float[] PerturbUnit(float[] basis, float eps, int axis2)
		{
			var v = (float[])basis.Clone();
			v[axis2 % v.Length] += eps;
			return FaceAligner.NormalizeL2(v);
		}

		private static float[] Negate(float[] v)
		{
			var neg = new float[v.Length];
			for (int i = 0; i < v.Length; i++) neg[i] = -v[i];
			return neg;
		}

		private static float[] BlendUnit(float[] a, float[] b, float weightA)
		{
			float weightB = MathF.Sqrt(MathF.Max(0f, 1f - weightA * weightA));
			var v = new float[a.Length];
			for (int i = 0; i < a.Length; i++) v[i] = (a[i] * weightA) + (b[i] * weightB);
			return FaceAligner.NormalizeL2(v);
		}

		private sealed class StubFaceDetector : IFaceDetector
		{
			public FaceBox NextBox { get; set; }
			public StubFaceDetector(FaceBox box) => NextBox = box;

			public string ModelName => "stub_detector.onnx";
			public int InputSize => 640;
			public bool LastSmallFaceTiling { get; private set; }
			public float? LastScoreThresholdOverride { get; private set; }

			public IReadOnlyList<FaceBox> Detect(Bitmap bitmap) => Detect(bitmap, false, null);

			public IReadOnlyList<FaceBox> Detect(Bitmap bitmap, bool enableSmallFaceTiling, float? scoreThresholdOverride = null)
			{
				LastSmallFaceTiling = enableSmallFaceTiling;
				LastScoreThresholdOverride = scoreThresholdOverride;
				return new[] { NextBox };
			}

			public void Dispose() { }
		}

		private sealed class FakeStreamingFrameExtractor : IVideoFrameExtractor
		{
			private readonly long _durationMs;
			private readonly Action _onAllocate;
			private readonly Action _onDispose;

			public FakeStreamingFrameExtractor(long durationMs, Action onAllocate, Action onDispose)
			{
				_durationMs = durationMs;
				_onAllocate = onAllocate;
				_onDispose = onDispose;
			}

			public Task<IReadOnlyList<SampledVideoFrame>> ExtractFramesAsync(string videoPath, long durationMs, int maxFrames, CancellationToken cancellationToken) =>
				throw new InvalidOperationException("ScanSingleVideoCoreAsync must use ExtractFramesStreamingAsync (D-11).");

			public async Task ExtractFramesStreamingAsync(
				string videoPath,
				long durationMs,
				int maxFrames,
				Func<SampledVideoFrame, int, Task> onFrameAsync,
				CancellationToken cancellationToken)
			{
				int budget = FfmpegProcessRunner.ComputeTargetFrameBudget(_durationMs, maxFrames);
				var anchors = FfmpegProcessRunner.ComputeBurstAnchorTimestampsMs(_durationMs, budget, burstLength: 3, burstStepMs: 350);
				int estimatedTotal = anchors.Count * 3;
				int idx = 0;
				foreach (var anchor in anchors)
				{
					for (int b = 0; b < 3; b++)
					{
						cancellationToken.ThrowIfCancellationRequested();
						_onAllocate();
						try
						{
							using var bmp = new Bitmap(160, 90, PixelFormat.Format32bppArgb);
							using var frame = new SampledVideoFrame(idx++, Math.Min(_durationMs, anchor + b * 350L), bmp);
							await onFrameAsync(frame, estimatedTotal).ConfigureAwait(false);
						}
						finally
						{
							_onDispose();
						}
					}
				}
			}
		}

		private sealed class NoOpFaceMetadataStore : IFaceMetadataStore
		{
			public Task<VideoFileInfo?> GetCachedFileAsync(string filePath) => Task.FromResult<VideoFileInfo?>(null);
			public Task SaveFileAsync(VideoFileInfo file) => Task.CompletedTask;
		}
	}
}
