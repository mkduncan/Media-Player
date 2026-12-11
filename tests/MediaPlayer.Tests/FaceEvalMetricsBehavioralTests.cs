using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.FaceEval;
using Xunit;
using EvalProgram = MediaPlayer.FaceEval.Program;

namespace MediaPlayer.Tests
{
	public sealed class FaceEvalMetricsBehavioralTests
	{
		[Theory]
		[InlineData(null, "uncertain")]
		[InlineData("", "uncertain")]
		[InlineData("   ", "uncertain")]
		[InlineData("white", "White")]
		[InlineData("BLACK", "Black")]
		[InlineData("latino_hispanic", "Latino/Hispanic")]
		[InlineData("Hispanic", "Latino/Hispanic")]
		[InlineData("Latino", "Latino/Hispanic")]
		[InlineData("east_asian", "East Asian")]
		[InlineData("se asian", "Southeast Asian")]
		[InlineData("southeast_asian", "Southeast Asian")]
		[InlineData("Indian", "Indian")]
		[InlineData("middle_eastern", "Middle Eastern")]
		[InlineData("uncertain", "uncertain")]
		[InlineData("OtherGroup", "OtherGroup")]
		public void NormalizeRace_MapsKnownAliasesAndPreservesUnknowns(string? input, string expected)
		{
			Assert.Equal(expected, EvalMetricsCalculator.NormalizeRace(input));
		}

		[Theory]
		[InlineData(null, "uncertain")]
		[InlineData(" ", "uncertain")]
		[InlineData("f", "Female")]
		[InlineData("FEMALE", "Female")]
		[InlineData("m", "Male")]
		[InlineData("male", "Male")]
		[InlineData("uncertain", "uncertain")]
		[InlineData("NonBinary", "NonBinary")]
		public void NormalizeGender_MapsKnownAliasesAndPreservesUnknowns(string? input, string expected)
		{
			Assert.Equal(expected, EvalMetricsCalculator.NormalizeGender(input));
		}

		[Theory]
		[InlineData(null, "uncertain", -1, 34.5)]
		[InlineData("   ", "uncertain", -1, 34.5)]
		[InlineData("0-2", "0-2", 0, 1.0)]
		[InlineData("3-9", "3-9", 1, 6.0)]
		[InlineData("10-19", "10-19", 2, 14.5)]
		[InlineData("20-29", "20-29", 3, 24.5)]
		[InlineData("30-39", "30-39", 4, 34.5)]
		[InlineData("40-49", "40-49", 5, 44.5)]
		[InlineData("50-59", "50-59", 6, 54.5)]
		[InlineData("60-69", "60-69", 7, 64.5)]
		[InlineData("more than 70", "70+", 8, 75.0)]
		[InlineData("70-100", "70+", 8, 75.0)]
		[InlineData("27", "20-29", 3, 24.5)]
		[InlineData("unknown", "unknown", -1, 34.5)]
		public void AgeBucketHelpers_MapAllCanonicalBucketsMidpointsAndIndices(
			string? raw,
			string expectedNormalized,
			int expectedIndex,
			double expectedMidpoint)
		{
			Assert.Equal(expectedNormalized, EvalMetricsCalculator.NormalizeAgeBucket(raw));
			Assert.Equal(expectedIndex, EvalMetricsCalculator.BucketIndex(raw ?? string.Empty));
			Assert.Equal(expectedMidpoint, EvalMetricsCalculator.BucketToMidpointYears(raw ?? string.Empty), precision: 4);
		}

		[Theory]
		[InlineData(0.5, "0-2")]
		[InlineData(3.0, "3-9")]
		[InlineData(15.0, "10-19")]
		[InlineData(29.9, "20-29")]
		[InlineData(35.0, "30-39")]
		[InlineData(45.0, "40-49")]
		[InlineData(59.0, "50-59")]
		[InlineData(65.0, "60-69")]
		[InlineData(80.0, "70+")]
		public void YearsToFairFaceBucket_CoversFullAgeSpan(double years, string expectedBucket)
		{
			Assert.Equal(expectedBucket, EvalMetricsCalculator.YearsToFairFaceBucket(years));
		}

		[Fact]
		public void MedianAndConfidenceIntervals_HandleEmptyOddEvenAndFormatting()
		{
			Assert.Equal(0.0, EvalMetricsCalculator.Median(Array.Empty<double>()));
			Assert.Equal(7.0, EvalMetricsCalculator.Median(new[] { 12.0, 2.0, 7.0 }));
			Assert.Equal(6.5, EvalMetricsCalculator.Median(new[] { 10.0, 3.0, 20.0, 2.0 }));

			var emptyBoot = EvalMetricsCalculator.BootstrapInterval(Array.Empty<double>(), static xs => xs.Average(), resamples: 100);
			Assert.Equal(0.0, emptyBoot.Lower);
			Assert.Equal(0.0, emptyBoot.Upper);

			var zeroResampleBoot = EvalMetricsCalculator.BootstrapInterval(new[] { 1.0, 2.0 }, static xs => xs.Average(), resamples: 0);
			Assert.Equal(0.0, zeroResampleBoot.Lower);
			Assert.Equal(0.0, zeroResampleBoot.Upper);

			var data = new[] { 0.2, 0.4, 0.6, 0.8, 1.0 };
			var boot1 = EvalMetricsCalculator.BootstrapInterval(data, static xs => xs.Average(), resamples: 200, seed: 42);
			var boot2 = EvalMetricsCalculator.BootstrapInterval(data, static xs => xs.Average(), resamples: 200, seed: 42);
			Assert.Equal(boot1, boot2);
			Assert.InRange(boot1.Lower, 0.2, 0.7);
			Assert.InRange(boot1.Upper, 0.5, 1.0);
			Assert.True(boot1.Lower <= boot1.Upper);

			var ci = new ConfidenceInterval(0.75, 0.90);
			Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"[{0.75:P1}, {0.90:P1}]"), ci.FormatPercent());
			Assert.Equal("[0.750, 0.900]", ci.FormatDecimal("F3"));
		}

		[Fact]
		public void ComputeAttributeMetrics_ComputesAccuracyCoverageGroupsIntervalsAndEce()
		{
			var empty = EvalMetricsCalculator.ComputeAttributeMetrics("race", Array.Empty<ClassificationSample>(), EvalMetricsCalculator.CanonicalRaces);
			Assert.Equal(0, empty.TotalEvaluated);
			Assert.Null(empty.ExpectedCalibrationError);

			var genderSamples = new List<ClassificationSample>
			{
				new() { GroundTruth = "Female", Predicted = "Female", Confidence = 0.95, IsUncertain = false, Group = "White" },
				new() { GroundTruth = "Female", Predicted = "Female", Confidence = 0.85, IsUncertain = false, Group = "Black" },
				new() { GroundTruth = "Male", Predicted = "Male", Confidence = 0.90, IsUncertain = false, Group = "White" },
				new() { GroundTruth = "Male", Predicted = "Female", Confidence = 0.62, IsUncertain = true, Group = "Black" },
				new() { GroundTruth = "Male", Predicted = "uncertain", Confidence = null, IsUncertain = true, Group = "Black" }
			};

			var gender = EvalMetricsCalculator.ComputeAttributeMetrics(
				"gender",
				genderSamples,
				EvalMetricsCalculator.CanonicalGenders,
				computeAgeMetrics: false,
				bootstrapResamples: 100);

			Assert.Equal(5, gender.TotalEvaluated);
			Assert.Equal(4, gender.QualityEligibleCount);
			Assert.Equal(3, gender.ConfidentCount);
			Assert.Equal(2, gender.UncertainCount);
			Assert.Equal(0.6, gender.Coverage, precision: 6);
			Assert.Equal(0.6, gender.OverallAccuracy, precision: 6);
			Assert.Equal(0.6, gender.Top1Accuracy, precision: 6);
			Assert.Equal(0.75, gender.QualityEligibleTop1Accuracy, precision: 6);
			Assert.Equal(1.0, gender.SelectiveAccuracy, precision: 6);
			Assert.NotNull(gender.Top1MacroF1Ci);
			Assert.Equal(1.0, gender.Top1PerGroupAccuracy["White"], precision: 6);
			Assert.Equal(1.0 / 3.0, gender.Top1PerGroupAccuracy["Black"], precision: 6);
			Assert.Equal(1.0, gender.PerGroupAccuracy["White"], precision: 6);
			Assert.Equal(1.0, gender.PerGroupAccuracy["Black"], precision: 6);
			Assert.NotNull(gender.ExpectedCalibrationError);
			Assert.NotNull(gender.EceCi);

			var noProbSamples = new List<ClassificationSample>
			{
				new() { GroundTruth = "White", Predicted = "White", Confidence = null, IsUncertain = false },
				new() { GroundTruth = "Black", Predicted = "Black", Confidence = double.NaN, IsUncertain = false }
			};
			var noProb = EvalMetricsCalculator.ComputeAttributeMetrics(
				"race",
				noProbSamples,
				EvalMetricsCalculator.CanonicalRaces,
				bootstrapResamples: 0);
			Assert.Null(noProb.ExpectedCalibrationError);
			Assert.Null(noProb.EceCi);
			Assert.Equal(0.0, EvalMetricsCalculator.ComputeEce(noProbSamples));
			Assert.Equal(0.0, EvalMetricsCalculator.ComputeEce(Array.Empty<ClassificationSample>()));
		}

		[Fact]
		public void ComputeAttributeMetrics_AgeMetrics_ComputesAdjacentMaeAndIntervalCoverage()
		{
			var ageSamples = new List<ClassificationSample>
			{
				// Exact: 20-29 midpoint 24.5, pred 25 in [20, 30] -> covered, |25 - 24.5| = 0.5
				new() { GroundTruth = "20-29", Predicted = "20-29", Confidence = 0.90, IsUncertain = false, PredictedAgeYears = 25, PredictedAgeMin = 20, PredictedAgeMax = 30 },
				// Adjacent (+1 bucket): 20-29 vs 30-39 midpoint 34.5, not in [30, 40] -> not covered, |34.5 - 24.5| = 10
				new() { GroundTruth = "20-29", Predicted = "30-39", Confidence = 0.65, IsUncertain = false, PredictedAgeYears = null, PredictedAgeMin = 30, PredictedAgeMax = 40 },
				// Uncertain far prediction (distance > 1 bucket)
				new() { GroundTruth = "20-29", Predicted = "60-69", Confidence = 0.45, IsUncertain = true, PredictedAgeYears = 64.5, PredictedAgeMin = 58, PredictedAgeMax = 70 }
			};

			var age = EvalMetricsCalculator.ComputeAttributeMetrics(
				"age",
				ageSamples,
				EvalMetricsCalculator.CanonicalAges,
				computeAgeMetrics: true,
				bootstrapResamples: 50);

			Assert.NotNull(age.AdjacentBucketAccuracy);
			Assert.NotNull(age.Top1AdjacentBucketAccuracy);
			Assert.NotNull(age.QualityEligibleAdjacentBucketAccuracy);
			Assert.Equal(1.0, age.AdjacentBucketAccuracy!.Value, precision: 6);
			Assert.Equal(2.0 / 3.0, age.Top1AdjacentBucketAccuracy!.Value, precision: 6);
			Assert.Equal(2.0 / 3.0, age.QualityEligibleAdjacentBucketAccuracy!.Value, precision: 6);
			Assert.NotNull(age.MidpointMaeYears);
			Assert.InRange(age.MidpointMaeYears!.Value, 16.5, 17.5);
			Assert.NotNull(age.MidpointMaeCi);
			Assert.Equal(1.0 / 3.0, age.AgeIntervalCoverage!.Value, precision: 6);
		}

		[Fact]
		public void ComputeClusteringMetrics_HandlesPerfectDroppedSpuriousAndOverMergedCases()
		{
			var emptyTarget = new ClipGroupingMetrics { ClipName = "empty" };
			EvalMetricsCalculator.ComputeClusteringMetrics(Array.Empty<(int, string)>(), trueSubjectCount: 2, predictedSubjectCount: 3, emptyTarget);
			Assert.Equal(3, emptyTarget.SpuriousPredictedSubjects);

			var perfect = new ClipGroupingMetrics { ClipName = "perfect" };
			EvalMetricsCalculator.ComputeClusteringMetrics(
				new[] { (1, "Alice"), (1, "Alice"), (2, "Bob"), (2, "Bob") },
				trueSubjectCount: 2,
				predictedSubjectCount: 2,
				perfect);
			Assert.Equal(1.0, perfect.PairwiseF1, precision: 6);
			Assert.Equal(1.0, perfect.BCubedF1, precision: 6);
			Assert.Equal(0.0, perfect.OverSplitRate, precision: 6);
			Assert.Equal(0.0, perfect.OverMergeRate, precision: 6);

			// D-13: Dropped observations (cluster <= 0) must stay distinct singletons & spurious clusters penalize precision.
			var penalized = new ClipGroupingMetrics { ClipName = "penalized" };
			EvalMetricsCalculator.ComputeClusteringMetrics(
				new[]
				{
					(1, "Alice"),
					(0, "Alice"),   // dropped GT #1
					(-1, "Bob"),    // dropped GT #2 — must NOT merge with dropped GT #1
					(2, "Bob"),
					(2, "Carol")    // over-merge in cluster 2
				},
				trueSubjectCount: 3,
				predictedSubjectCount: 4,
				penalized,
				unmatchedDetections: 3,
				spuriousPredictedClusterObservationCounts: new[] { 2, 1 });

			Assert.Equal(2, penalized.DroppedGtObservations);
			Assert.Equal(2, penalized.SpuriousPredictedSubjects);
			Assert.Equal(3, penalized.UnmatchedDetections);
			Assert.True(penalized.BCubedPrecision < 1.0);
			Assert.True(penalized.PairwisePrecision < 1.0);
			Assert.True(penalized.OverSplitRate > 0.0);
			Assert.True(penalized.OverMergeRate > 0.0);

			// Implicit spurious subject count when spuriousPredictedClusterObservationCounts is null.
			var implicitSpurious = new ClipGroupingMetrics { ClipName = "spurious_no_counts" };
			EvalMetricsCalculator.ComputeClusteringMetrics(
				new[] { (1, "Alice"), (1, "Alice") },
				trueSubjectCount: 1,
				predictedSubjectCount: 3,
				implicitSpurious);
			Assert.Equal(2, implicitSpurious.SpuriousPredictedSubjects);
			Assert.Equal(0.5, implicitSpurious.BCubedPrecision, precision: 6);
		}

		[Fact]
		public void AccuracyFloorChecker_ValidatesSyntaxMissingUnknownAndThresholdViolations()
		{
			var report = BuildSampleReport(eceNull: false);

			var badJson = AccuracyFloorChecker.EvaluateJson(report, "{not valid json");
			Assert.False(badJson.Passed);
			Assert.Contains(badJson.Failures, static f => f.Contains("Invalid floor JSON", StringComparison.Ordinal));

			var emptyJson = AccuracyFloorChecker.EvaluateJson(report, "{}");
			Assert.False(emptyJson.Passed);
			Assert.Contains(emptyJson.Failures, static f => f.Contains("empty", StringComparison.OrdinalIgnoreCase));

			var unknownAndMissing = AccuracyFloorChecker.EvaluateJson(report, "{\"unknown_key\": 0.5}");
			Assert.False(unknownAndMissing.Passed);
			Assert.Contains(unknownAndMissing.Failures, static f => f.Contains("Unknown floor key", StringComparison.Ordinal));
			Assert.Contains(unknownAndMissing.Failures, static f => f.Contains("Missing required floor key", StringComparison.Ordinal));

			var validDict = AccuracyFloorChecker.AllRequiredKeys.ToDictionary(
				static k => k,
				k => AccuracyFloorChecker.UpperBoundKeys.Contains(k) ? 5.0 : 0.1,
				StringComparer.OrdinalIgnoreCase);

			var tempFile = Path.Combine(Path.GetTempPath(), $"floor_{Guid.NewGuid():N}.json");
			try
			{
				File.WriteAllText(tempFile, JsonSerializer.Serialize(validDict));
				var pass = AccuracyFloorChecker.EvaluateFile(report, tempFile);
				Assert.True(pass.Passed);
				Assert.Equal(21, pass.CheckedCount);

				validDict["detection_f1"] = 0.99;
				validDict["max_negative_fp"] = 0.0;
				report.Detection.NegativeFalsePositives = 2;
				var fail = AccuracyFloorChecker.EvaluateJson(report, JsonSerializer.Serialize(validDict));
				Assert.False(fail.Passed);
				Assert.Contains(fail.Failures, static f => f.Contains("detection_f1", StringComparison.Ordinal) && f.Contains("< floor", StringComparison.Ordinal));
				Assert.Contains(fail.Failures, static f => f.Contains("max_negative_fp", StringComparison.Ordinal) && f.Contains("> ceiling", StringComparison.Ordinal));
			}
			finally
			{
				if (File.Exists(tempFile)) File.Delete(tempFile);
			}

			// Null ECE fails upper-bound check (+Infinity > ceiling).
			var nullEceReport = BuildSampleReport(eceNull: true);
			var passFloor = AccuracyFloorChecker.AllRequiredKeys.ToDictionary(
				static k => k,
				k => AccuracyFloorChecker.UpperBoundKeys.Contains(k) ? 5.0 : 0.1,
				StringComparer.OrdinalIgnoreCase);
			var eceFail = AccuracyFloorChecker.EvaluateJson(nullEceReport, JsonSerializer.Serialize(passFloor));
			Assert.False(eceFail.Passed);
			Assert.Contains(eceFail.Failures, static f => f.Contains("max_race_ece", StringComparison.Ordinal));
		}

		[Fact]
		public void FaceEvalProgram_DetectionAndCalibrationAndGroupingHelpers_ProduceAccurateMetrics()
		{
			Assert.Equal(2, EvalProgram.ArgMax(new[] { 0.1f, 0.2f, 0.9f }));
			Assert.Equal(0.5, EvalProgram.QuantileThreshold(new List<double>(), 0.9));
			Assert.Equal(0.4, EvalProgram.QuantileThreshold(new List<double> { 0.5, 0.1, 0.3, 0.2, 0.4 }, 0.8), precision: 6);
			Assert.Equal(1.0, EvalProgram.CosineSimilarity(new[] { 3f, 4f }, new[] { 6f, 8f }), precision: 6);
			Assert.Equal(0.0, EvalProgram.CosineSimilarity(new[] { 1f, 0f }, new[] { 0f, 1f }), precision: 6);
			Assert.Equal(0.0, EvalProgram.CosineSimilarity(new[] { 1f }, new[] { 1f, 2f }), precision: 6);
			Assert.Equal(0.0, EvalProgram.CosineSimilarity(new[] { 0f, 0f }, new[] { 1f, 0f }), precision: 6);

			var calSamples = new List<(float[] Logits, int GtIdx)>
			{
				(new[] { 4.0f, 0.0f }, 0),
				(new[] { 0.0f, 3.0f }, 1),
				(new[] { 2.5f, 0.5f }, 0),
				(new[] { 0.2f, 2.0f }, 1)
			};
			var emptyFit = EvalProgram.FitTemperature(new List<(float[] Logits, int GtIdx)>());
			Assert.Equal(1.0f, emptyFit.BestT);

			var fit = EvalProgram.FitTemperature(calSamples);
			Assert.Equal(1.0, fit.Acc, precision: 6);
			Assert.True(fit.NllAfter <= fit.NllBefore + 1e-6);

			var ensemble = EvalProgram.BuildGenderEnsembleLogits(
				new List<(float[] FfLogits, float[] GaLogits, int GtIdx)>
				{
					(new[] { 2.0f, 0.0f }, new[] { 1.5f, 0.2f }, 0),
					(new[] { 0.0f, 2.0f }, new[] { 0.1f, 1.8f }, 1)
				},
				tFf: 1.0f,
				tGa: 1.0f,
				weightFf: 0.6f);
			Assert.Equal(2, ensemble.Count);
			Assert.True(ensemble[0].Logits[0] > ensemble[0].Logits[1]);
			Assert.True(ensemble[1].Logits[1] > ensemble[1].Logits[0]);

			var curve = EvalProgram.ComputeAbstentionCurve("gender", calSamples, fit.BestT, new[] { 0.5f, 0.9f });
			Assert.Equal(2, curve.Count);

			Assert.Equal("tiny", EvalProgram.ResolveSizeBucket(new EvalProgram.DetectionGtBox { Width = 20, Height = 24 }));
			Assert.Equal("small", EvalProgram.ResolveSizeBucket(new EvalProgram.DetectionGtBox { Width = 40, Height = 50 }));
			Assert.Equal("medium", EvalProgram.ResolveSizeBucket(new EvalProgram.DetectionGtBox { Width = 80, Height = 90 }));
			Assert.Equal("large", EvalProgram.ResolveSizeBucket(new EvalProgram.DetectionGtBox { Width = 140, Height = 150 }));
			Assert.Equal("tiny", EvalProgram.ResolveSizeBucket(new EvalProgram.DetectionGtBox { Width = 200, Height = 200, SizeBucket = "tiny" }));

			var tempDir = Path.Combine(Path.GetTempPath(), $"faceeval_det_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				CreateSolidPng(Path.Combine(tempDir, "pos1.png"), 120, 120, Color.SteelBlue);
				CreateSolidPng(Path.Combine(tempDir, "neg1.png"), 120, 120, Color.DarkSlateGray);

				var manifest = new EvalProgram.DetectionManifest
				{
					Dataset = "synthetic-det",
					Scenes =
					{
						new EvalProgram.DetectionScene
						{
							Id = "pos1",
							File = "pos1.png",
							Bucket = "medium",
							Boxes =
							{
								new EvalProgram.DetectionGtBox { X = 10, Y = 10, Width = 80, Height = 80 },
								new EvalProgram.DetectionGtBox { X = 95, Y = 95, Width = 20, Height = 20 }
							}
						},
						new EvalProgram.DetectionScene
						{
							Id = "neg1",
							File = "neg1.png",
							Bucket = "medium",
							Boxes = new List<EvalProgram.DetectionGtBox>()
						}
					}
				};
				var manifestPath = Path.Combine(tempDir, "det_manifest.json");
				File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));

				int callCount = 0;
				var (detReport, timing) = EvalProgram.EvaluateDetectionFn(_ =>
				{
					int idx = callCount++;
					// Call 0 is warmup (pos1), Call 1 is rep0 pos1, Call 2 is rep0 neg1, Calls 3..4 are rep1
					if (idx % 2 == 1 || idx == 0)
					{
						return new[]
						{
							new FaceBox(10, 10, 80, 80, 0.98f), // TP for GT0
							new FaceBox(12, 12, 78, 78, 0.80f), // duplicate overlapping GT0
							new FaceBox(0, 0, 15, 15, 0.55f)    // pure FP
						};
					}
					return new[] { new FaceBox(5, 5, 30, 30, 0.60f) }; // negative scene FP
				}, manifestPath, warmReps: 2);

				Assert.Equal(2, detReport.TotalScenes);
				Assert.Equal(1, detReport.NegativeScenes);
				Assert.Equal(1, detReport.NegativeFalsePositives);
				Assert.Equal(2, detReport.Overall.GroundTruthCount);
				Assert.Equal(1, detReport.Overall.TruePositives);
				Assert.Equal(3, detReport.Overall.FalsePositives);
				Assert.Equal(1, detReport.Overall.DuplicateDetections);
				Assert.Equal(1, detReport.Overall.FalseNegatives);
				Assert.NotNull(detReport.Overall.F1Ci);
				Assert.True(timing.DecodeMsMax >= timing.DecodeMsMin);
				Assert.True(timing.FpsMax >= timing.FpsMin);
				Assert.True(timing.FpsMedian > 0);
			}
			finally
			{
				Directory.Delete(tempDir, recursive: true);
			}
		}

		[Fact]
		public void FaceEvalProgram_FrameMatchingSampleBuildersAndReportRendering_WorkEndToEnd()
		{
			var emptyClip = new EvalProgram.GroupingClip { Name = "empty", DurationMs = 4000 };
			Assert.Null(EvalProgram.FindNearestFrameMeta(emptyClip, 1000));

			var clip = new EvalProgram.GroupingClip
			{
				Name = "clipA",
				DurationMs = 4000,
				Frames =
				{
					new EvalProgram.GroupingFrame
					{
						FrameIndex = 0,
						TimestampMs = 0,
						Faces =
						{
							new EvalProgram.GroupingFace { PersonId = "Alice", X = 10, Y = 10, Width = 50, Height = 50 }
						}
					},
					new EvalProgram.GroupingFrame
					{
						FrameIndex = 1,
						TimestampMs = null, // fallback FrameIndex * stepMs = 2000ms
						Faces =
						{
							new EvalProgram.GroupingFace { PersonId = "Bob", X = 80, Y = 20, Width = 60, Height = 60 }
						}
					}
				}
			};

			var nearest = EvalProgram.FindNearestFrameMeta(clip, 1900);
			Assert.NotNull(nearest);
			Assert.Equal(1, nearest!.FrameIndex);

			var obsMatch = new FaceObservation { Box = new FaceBox(82, 22, 58, 58, 0.9f) };
			Assert.Equal("Bob", EvalProgram.MatchObservationToGtPerson(obsMatch, nearest));

			var obsMiss = new FaceObservation { Box = new FaceBox(0, 0, 10, 10, 0.9f) };
			Assert.Null(EvalProgram.MatchObservationToGtPerson(obsMiss, nearest));

			var obsCenterFar = new FaceObservation { Box = new FaceBox(0, 0, 20, 20, 0.9f) };
			var obsCenterNear = new FaceObservation { Box = new FaceBox(90, 90, 20, 20, 0.9f) };
			Assert.Same(obsCenterNear, EvalProgram.PickCenterFace(new[] { obsCenterFar, obsCenterNear }, width: 200, height: 200));

			var logitObs = new FaceObservation
			{
				Box = new FaceBox(10, 10, 50, 50, 0.95f),
				Race = "White",
				RaceLogits = new[] { 3.0f, 0f, 0f, 0f, 0f, 0f, 0f },
				Gender = "Male",
				FairFaceGenderLogits = new[] { 0.1f, 3.0f },
				AgeBucket = "30-39",
				FairFaceAgeLogits = new[] { 0f, 0f, 0f, 0f, 3.0f, 0f, 0f, 0f, 0f }
			};
			Assert.Equal("White", EvalProgram.BuildRaceEvalSample(logitObs, "White").Predicted);
			Assert.Equal("Male", EvalProgram.BuildGenderEvalSample(logitObs, "Male", "White").Predicted);
			Assert.Equal("30-39", EvalProgram.BuildAgeEvalSample(logitObs, "30-39").Predicted);

			var fallbackObs = new FaceObservation
			{
				Box = new FaceBox(10, 10, 50, 50, 0.95f),
				Race = "latino_hispanic",
				RaceConfidence = 0.77f,
				Gender = "f",
				GenderConfidence = 0.88f,
				EstimatedAge = 44
			};
			var raceSample = EvalProgram.BuildRaceEvalSample(fallbackObs, "Latino/Hispanic");
			var genderSample = EvalProgram.BuildGenderEvalSample(fallbackObs, "Female", "Latino/Hispanic");
			var ageSample = EvalProgram.BuildAgeEvalSample(fallbackObs, "40-49");
			Assert.Equal("Latino/Hispanic", raceSample.Predicted);
			Assert.False(raceSample.IsUncertain);
			Assert.Equal("Female", genderSample.Predicted);
			Assert.Equal("40-49", ageSample.Predicted);
			Assert.False(ageSample.IsUncertain);

			Assert.Equal("not applicable", EvalProgram.FormatEce(null, null));
			Assert.Equal("0.025", EvalProgram.FormatEce(0.025, null));
			Assert.Equal("0.025 [0.010, 0.040]", EvalProgram.FormatEce(0.025, new ConfidenceInterval(0.01, 0.04)));

			var report = BuildSampleReport(eceNull: false);
			var markdown = EvalProgram.RenderMarkdownReport(report);
			Assert.Contains("Face Analysis Evaluation", markdown, StringComparison.Ordinal);
			Assert.Contains("Gender Accuracy by Race Group", markdown, StringComparison.Ordinal);
			Assert.Contains("Video Geometry & Color-Space Edge Cases", markdown, StringComparison.Ordinal);
			Assert.Contains("Subject-Level Pooled Attributes", markdown, StringComparison.Ordinal);

			EvalProgram.PrintConsoleSummary(report);
		}

		private static void CreateSolidPng(string path, int width, int height, Color color)
		{
			using var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
			using (var g = Graphics.FromImage(bmp))
			{
				g.Clear(color);
			}
			bmp.Save(path, ImageFormat.Png);
		}

		private static FullEvalReport BuildSampleReport(bool eceNull)
		{
			var attrReport = new AttributeEvalReport
			{
				Dataset = "FairFace",
				Split = "test_125",
				TotalImages = 100,
				FacesDetected = 99,
				DetectionRateCi = new ConfidenceInterval(0.95, 1.0),
				Race = new AttributeHeadMetrics
				{
					Name = "race",
					TotalEvaluated = 100,
					ConfidentCount = 80,
					Top1Accuracy = 0.72,
					Top1AccuracyCi = new ConfidenceInterval(0.62, 0.80),
					SelectiveAccuracy = 0.81,
					SelectiveAccuracyCi = new ConfidenceInterval(0.71, 0.88),
					Top1MacroF1 = 0.70,
					ExpectedCalibrationError = eceNull ? null : 0.032,
					EceCi = eceNull ? null : new ConfidenceInterval(0.02, 0.05)
				},
				Gender = new AttributeHeadMetrics
				{
					Name = "gender",
					TotalEvaluated = 100,
					ConfidentCount = 94,
					Top1Accuracy = 0.95,
					SelectiveAccuracy = 0.97,
					Top1MacroF1 = 0.95,
					ExpectedCalibrationError = eceNull ? null : 0.012,
					Top1PerGroupAccuracy = { ["White"] = 0.96 },
					PerGroupAccuracy = { ["White"] = 0.98 }
				},
				Age = new AttributeHeadMetrics
				{
					Name = "age",
					TotalEvaluated = 100,
					ConfidentCount = 75,
					Top1Accuracy = 0.60,
					Top1AdjacentBucketAccuracy = 0.94,
					MidpointMaeYears = 4.5,
					AgeIntervalCoverage = 0.82,
					ExpectedCalibrationError = eceNull ? null : 0.035
				}
			};

			return new FullEvalReport
			{
				RunLabel = "behavioral-test",
				GitCommit = "abc1234",
				Detection = new DetectionEvalReport
				{
					Dataset = "det",
					TotalScenes = 70,
					NegativeScenes = 10,
					NegativeFalsePositives = 0,
					Overall = new DetectionBucketMetrics
					{
						Bucket = "overall",
						GroundTruthCount = 150,
						PredictedCount = 140,
						TruePositives = 135,
						FalsePositives = 5,
						FalseNegatives = 15,
						PrecisionCi = new ConfidenceInterval(0.90, 0.99),
						RecallCi = new ConfidenceInterval(0.84, 0.94),
						F1Ci = new ConfidenceInterval(0.88, 0.96)
					},
					BySize =
					{
						new DetectionBucketMetrics { Bucket = "tiny", GroundTruthCount = 10, TruePositives = 8, FalseNegatives = 2 }
					}
				},
				AttributesFullFrame = attrReport,
				AttributesAlignedCrop = attrReport,
				Grouping = new GroupingEvalReport
				{
					Dataset = "grouping",
					SubjectAttributes = attrReport,
					Clips =
					{
						new ClipGroupingMetrics
						{
							ClipName = "clip1",
							TrueSubjects = 4,
							PredictedSubjects = 4,
							MatchedObservations = 40,
							PairwisePrecision = 0.98,
							PairwiseRecall = 0.98,
							BCubedPrecision = 0.98,
							BCubedRecall = 0.98
						}
					},
					VideoEdgeCases =
					{
						new VideoEdgeCaseResult { Name = "e1", SampledFrames = 12, ExpectedSubjects = 1, PredictedSubjects = 1 },
						new VideoEdgeCaseResult { Name = "e2", SampledFrames = 12, ExpectedSubjects = 1, PredictedSubjects = 1 },
						new VideoEdgeCaseResult { Name = "e3", SampledFrames = 12, ExpectedSubjects = 1, PredictedSubjects = 1 },
						new VideoEdgeCaseResult { Name = "e4", SampledFrames = 12, ExpectedSubjects = 1, PredictedSubjects = 1 },
						new VideoEdgeCaseResult { Name = "e5", SampledFrames = 12, ExpectedSubjects = 1, PredictedSubjects = 1 }
					}
				},
				Speed = new SpeedEvalReport
				{
					ExecutionProvider = "CPUExecutionProvider",
					HardwareDescription = "4-core X64",
					WarmRepetitions = 1,
					DecodeMsMedian = 5.0,
					DetectionFps = 10.0,
					PeakWorkingSetMb = 120.0
				}
			};
		}
	}
}
