using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.FaceEval;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class FaceEvalHarnessTests
	{
		private static FullEvalReport CreatePassingReport()
		{
			var report = new FullEvalReport
			{
				RunLabel = "unit-test",
				Detection = new DetectionEvalReport
				{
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
						FalseNegatives = 15
					}
				},
				AttributesFullFrame = new AttributeEvalReport
				{
					TotalImages = 100,
					FacesDetected = 99,
					Race = new AttributeHeadMetrics
					{
						Name = "race",
						TotalEvaluated = 100,
						ConfidentCount = 78,
						Top1Accuracy = 0.72,
						SelectiveAccuracy = 0.81,
						Top1MacroF1 = 0.70,
						ExpectedCalibrationError = 0.032
					},
					Gender = new AttributeHeadMetrics
					{
						Name = "gender",
						TotalEvaluated = 100,
						ConfidentCount = 94,
						Top1Accuracy = 0.95,
						SelectiveAccuracy = 0.97,
						Top1MacroF1 = 0.95,
						ExpectedCalibrationError = 0.012
					},
					Age = new AttributeHeadMetrics
					{
						Name = "age",
						TotalEvaluated = 100,
						ConfidentCount = 75,
						Top1Accuracy = 0.60,
						Top1AdjacentBucketAccuracy = 0.94,
						ExpectedCalibrationError = 0.035
					}
				},
				Grouping = new GroupingEvalReport
				{
					Clips =
					{
						new ClipGroupingMetrics
						{
							ClipName = "clip1",
							TrueSubjects = 4,
							PredictedSubjects = 4,
							PairwisePrecision = 0.98,
							PairwiseRecall = 0.98,
							BCubedPrecision = 0.98,
							BCubedRecall = 0.98
						}
					},
					VideoEdgeCases =
					{
						new VideoEdgeCaseResult { Name = "e1", ExpectedSubjects = 1, PredictedSubjects = 1 },
						new VideoEdgeCaseResult { Name = "e2", ExpectedSubjects = 1, PredictedSubjects = 1 },
						new VideoEdgeCaseResult { Name = "e3", ExpectedSubjects = 1, PredictedSubjects = 1 },
						new VideoEdgeCaseResult { Name = "e4", ExpectedSubjects = 1, PredictedSubjects = 1 },
						new VideoEdgeCaseResult { Name = "e5", ExpectedSubjects = 1, PredictedSubjects = 1 }
					}
				}
			};
			return report;
		}

		[Fact]
		public void WilsonInterval_MatchesKnownReferenceValues()
		{
			// 131 / 150 = 87.33% -> 95% Wilson CI is [81.08%, 91.73%] (EVL-R9).
			var ci = EvalMetricsCalculator.WilsonInterval(131, 150);
			Assert.InRange(ci.Lower, 0.810, 0.812);
			Assert.InRange(ci.Upper, 0.916, 0.919);

			// Edge cases: 0/0, 0/10, 10/10.
			var empty = EvalMetricsCalculator.WilsonInterval(0, 0);
			Assert.Equal(0.0, empty.Lower);
			Assert.Equal(1.0, empty.Upper);

			var zero = EvalMetricsCalculator.WilsonInterval(0, 10);
			Assert.Equal(0.0, zero.Lower, precision: 6);
			Assert.True(zero.Upper > 0.25 && zero.Upper < 0.35);

			var full = EvalMetricsCalculator.WilsonInterval(10, 10);
			Assert.True(full.Lower > 0.65 && full.Lower < 0.75);
			Assert.Equal(1.0, full.Upper, precision: 6);
		}

		[Fact]
		public void BootstrapInterval_IsDeterministicAndBracketsEstimate()
		{
			var values = Enumerable.Range(1, 50).Select(i => (double)i).ToList();
			var ci1 = EvalMetricsCalculator.BootstrapInterval(values, sub => sub.Average(), resamples: 500, seed: 42);
			var ci2 = EvalMetricsCalculator.BootstrapInterval(values, sub => sub.Average(), resamples: 500, seed: 42);

			Assert.Equal(ci1, ci2);
			Assert.True(ci1.Lower < 25.5 && ci1.Upper > 25.5);
		}

		[Fact]
		public void AccuracyFloorChecker_PassesValidFloorFile_AndRejectsMisspelledOrMissingKeys()
		{
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var realFloorPath = Path.Combine(repoRoot, "tools", "FaceEval", "accuracy-floor.json");
			Assert.True(File.Exists(realFloorPath), $"Missing {realFloorPath}");

			var report = CreatePassingReport();
			var passResult = AccuracyFloorChecker.EvaluateFile(report, realFloorPath);
			Assert.True(passResult.Passed, string.Join("; ", passResult.Failures));

			// Misspelled key MUST fail (EVL-R8 acceptance test).
			var misspelledJson = File.ReadAllText(realFloorPath).Replace("\"detection_f1\"", "\"detection_f1_typo\"");
			var typoResult = AccuracyFloorChecker.EvaluateJson(report, misspelledJson);
			Assert.False(typoResult.Passed);
			Assert.Contains(typoResult.Failures, f => f.Contains("detection_f1_typo", StringComparison.Ordinal));

			// Missing required key MUST fail.
			var incompleteResult = AccuracyFloorChecker.EvaluateJson(report, "{\"detection_f1\": 0.5}");
			Assert.False(incompleteResult.Passed);
			Assert.Contains(incompleteResult.Failures, f => f.Contains("Missing required floor key", StringComparison.Ordinal));

			// Rule 6 / D-15 guardrail: accuracy-floor.json must stay at or above ead1457 on every original key and <= 0.08/0.06 ECE ceilings.
			var floors = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(realFloorPath))!;
			Assert.True(floors["detection_f1"] >= 0.80);
			Assert.True(floors["detection_recall"] >= 0.82);
			Assert.True(floors["race_accuracy"] >= 0.66);
			Assert.True(floors["race_selective_accuracy"] >= 0.74);
			Assert.True(floors["race_macro_f1"] >= 0.64);
			Assert.True(floors["gender_accuracy"] >= 0.90);
			Assert.True(floors["gender_selective_accuracy"] >= 0.93);
			Assert.True(floors["gender_coverage"] >= 0.85);
			Assert.True(floors["age_bucket_accuracy"] >= 0.52);
			Assert.True(floors["age_adjacent_accuracy"] >= 0.91);
			Assert.True(floors["grouping_bcubed_f1"] >= 0.95);
			Assert.True(floors["grouping_pairwise_f1"] >= 0.95);
			Assert.True(floors["max_race_ece"] <= 0.08);
			Assert.True(floors["max_gender_ece"] <= 0.06);
			Assert.True(floors["max_age_ece"] <= 0.08);

			// Exceeding upper-bound ECE or negative-scene FP ceiling MUST fail.
			report.Detection.NegativeFalsePositives = 2;
			var fpResult = AccuracyFloorChecker.EvaluateFile(report, realFloorPath);
			Assert.False(fpResult.Passed);
			Assert.Contains(fpResult.Failures, f => f.Contains("max_negative_fp", StringComparison.Ordinal));
		}

		[Fact]
		public void ComputeAttributeMetrics_ReportsNullEceWhenSamplesHaveNoProbabilities()
		{
			// NUM-R8: Baseline without probability outputs must emit null ECE ("not applicable").
			var samples = new List<ClassificationSample>
			{
				new() { GroundTruth = "Female", Predicted = "Female", Confidence = null },
				new() { GroundTruth = "Male", Predicted = "Female", Confidence = null },
				new() { GroundTruth = "Male", Predicted = "Male", Confidence = null }
			};

			var metrics = EvalMetricsCalculator.ComputeAttributeMetrics("gender", samples, EvalMetricsCalculator.CanonicalGenders, bootstrapResamples: 100);
			Assert.Null(metrics.ExpectedCalibrationError);
			Assert.Null(metrics.EceCi);
			Assert.NotNull(metrics.Top1AccuracyCi);

			// Mixed quality-gated skips (Confidence == null) + calibrated samples must still compute ECE over scored samples.
			var mixed = new List<ClassificationSample>
			{
				new() { GroundTruth = "Female", Predicted = "Female", Confidence = 0.90, IsUncertain = false },
				new() { GroundTruth = "Male", Predicted = "Male", Confidence = 0.85, IsUncertain = false },
				new() { GroundTruth = "Female", Predicted = "uncertain", Confidence = null, IsUncertain = true }
			};
			var mixedMetrics = EvalMetricsCalculator.ComputeAttributeMetrics("gender", mixed, EvalMetricsCalculator.CanonicalGenders, bootstrapResamples: 50);
			Assert.NotNull(mixedMetrics.ExpectedCalibrationError);
			Assert.Equal(2, mixedMetrics.QualityEligibleCount);
			Assert.Equal(1.0, mixedMetrics.QualityEligibleTop1Accuracy, precision: 6);
			Assert.Equal(2.0 / 3.0, mixedMetrics.Coverage, precision: 6);
		}

		[Fact]
		public void ComputeClusteringMetrics_TracksUnmatchedDetectionsSeparately()
		{
			var assignments = new List<(int PredictedCluster, string TruePerson)>
			{
				(1, "p1"), (1, "p1"),
				(2, "p2"), (3, "p2") // p2 split across clusters 2 and 3
			};
			var target = new ClipGroupingMetrics { ClipName = "clip" };
			EvalMetricsCalculator.ComputeClusteringMetrics(assignments, trueSubjectCount: 2, predictedSubjectCount: 3, target, unmatchedDetections: 4);

			Assert.Equal(4, target.UnmatchedDetections);
			Assert.Equal(0.5, target.OverSplitRate, precision: 4);
			Assert.Equal(0.0, target.OverMergeRate, precision: 4);
		}

		[Fact]
		public void ComputeClusteringMetrics_PenalizesDroppedObservationsAndSpuriousPredictedSubjects()
		{
			// D-13 part 1: Dropped/unassigned GT observations (cluster <= 0) must NEVER be grouped into one fake cluster "0".
			var droppedAssignments = new (int, string)[]
			{
				(1, "Alice"),
				(1, "Alice"),
				(0, "Alice"),
				(0, "Alice")
			};
			var droppedTarget = new ClipGroupingMetrics { ClipName = "dropped_obs" };
			EvalMetricsCalculator.ComputeClusteringMetrics(droppedAssignments, trueSubjectCount: 1, predictedSubjectCount: 1, droppedTarget);
			Assert.Equal(2, droppedTarget.DroppedGtObservations);
			Assert.True(droppedTarget.PairwiseRecall < 0.5, $"Expected dropped observations to reduce PairwiseRecall, got {droppedTarget.PairwiseRecall}");
			Assert.True(droppedTarget.BCubedF1 < 0.85, $"Expected dropped observations to reduce BCubedF1, got {droppedTarget.BCubedF1}");
			Assert.Equal(1.0, droppedTarget.OverSplitRate, precision: 4);

			// D-13 part 2: Extra predicted subject composed purely of false detections must penalize Pairwise and BCubed F1 (< 1.0).
			var spuriousAssignments = new (int, string)[]
			{
				(1, "P1"), (1, "P1"),
				(2, "P2"), (2, "P2"),
				(3, "P3"), (3, "P3"),
				(4, "P4"), (4, "P4"),
				(5, "P5"), (5, "P5")
			};
			var spuriousTarget = new ClipGroupingMetrics { ClipName = "spurious_extra_subject" };
			EvalMetricsCalculator.ComputeClusteringMetrics(
				spuriousAssignments,
				trueSubjectCount: 5,
				predictedSubjectCount: 6,
				spuriousTarget,
				unmatchedDetections: 2,
				spuriousPredictedClusterObservationCounts: new[] { 2 });
			Assert.Equal(1, spuriousTarget.SpuriousPredictedSubjects);
			Assert.True(spuriousTarget.BCubedF1 < 1.0, "Spurious extra predicted subject must reduce BCubedF1 below 1.0.");
			Assert.True(spuriousTarget.PairwiseF1 < 1.0, "Spurious extra predicted subject must reduce PairwiseF1 below 1.0.");
		}

		[Fact]
		public void ValidateCleanTreeForCommittedRecord_RefusesDirtyWriteJson_UnlessAllowDirty()
		{
			Assert.False(MediaPlayer.FaceEval.Program.ValidateCleanTreeForCommittedRecord(isDirtyTree: true, allowDirty: false, writeJsonPath: "docs/eval/record.json", out var err));
			Assert.Contains("dirty", err, StringComparison.OrdinalIgnoreCase);

			Assert.True(MediaPlayer.FaceEval.Program.ValidateCleanTreeForCommittedRecord(isDirtyTree: false, allowDirty: false, writeJsonPath: "docs/eval/record.json", out _));
			Assert.True(MediaPlayer.FaceEval.Program.ValidateCleanTreeForCommittedRecord(isDirtyTree: true, allowDirty: false, writeJsonPath: null, out _));
			Assert.True(MediaPlayer.FaceEval.Program.ValidateCleanTreeForCommittedRecord(isDirtyTree: true, allowDirty: true, writeJsonPath: "artifacts/tmp.json", out _));
		}

		[Fact]
		public void CommittedSourceChecksumManifest_ContainsPinnedSourceFilesOnly()
		{
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var manifestPath = Path.Combine(repoRoot, "tools", "FaceEval", "fairface-source-checksums.json");
			Assert.True(File.Exists(manifestPath), $"Missing committed source manifest: {manifestPath}");

			using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
			var root = doc.RootElement;
			Assert.Equal("54d573cdb8b5af490ba8da9da2799628f6e5c496", root.GetProperty("revision").GetString());
			var files = root.GetProperty("files");
			var entries = files.EnumerateObject().ToList();
			Assert.True(entries.Count >= 2000, $"Expected >= 2000 pinned source files, found {entries.Count}.");
			Assert.Contains(entries, e => e.Name == "_parquet/fairface_125_val.parquet");
			Assert.Contains(entries, e => e.Name == "_parquet/fairface_025_val.parquet");
			// Source-only manifest must never pin locally rendered MP4s or Pillow collages.
			Assert.DoesNotContain(entries, e => e.Name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
			Assert.DoesNotContain(entries, e => e.Name.StartsWith("detection/", StringComparison.OrdinalIgnoreCase));
			Assert.DoesNotContain(entries, e => e.Name.StartsWith("grouping/", StringComparison.OrdinalIgnoreCase));
		}

		[Fact]
		public void FetchEvalDataScript_EnforcesDisjointFastSplit_AndExitsNonZeroOnSingleByteCorruption()
		{
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var scriptPath = Path.Combine(repoRoot, "tools", "FaceEval", "fetch_eval_data.py");
			Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

			// 1. Verify --fast split planning is strictly disjoint from calibration [0..699], overlap raises ValueError,
			//    and importing fetch_eval_data requires only Python stdlib (no numpy/requests/PIL, D-6).
			var pyCheck = "import sys; " +
				"sys.modules['numpy'] = None; sys.modules['requests'] = None; sys.modules['PIL'] = None; " +
				"sys.path.insert(0, r'" + Path.GetDirectoryName(scriptPath)!.Replace("\\", "\\\\") + "'); " +
				"import fetch_eval_data as m; " +
				"r = m.plan_split_ranges(700, 700, 120, fast=True); " +
				"assert r['cal'] == (0, 140) and r['test'][0] >= 700 and r['pool'][0] >= 1400, r; " +
				"bad = False\n" +
				"try:\n" +
				"  m.assert_disjoint_splits([0,1], [1,700], [1400])\n" +
				"except ValueError:\n" +
				"  bad = True\n" +
				"assert bad";

			var psi1 = new ProcessStartInfo
			{
				FileName = "python",
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			psi1.ArgumentList.Add("-c");
			psi1.ArgumentList.Add(pyCheck);
			using (var p1 = Process.Start(psi1)!)
			{
				var err = p1.StandardError.ReadToEnd();
				Assert.True(p1.WaitForExit(15_000));
				Assert.True(p1.ExitCode == 0, $"Python split check failed: {err}");
			}

			// 2. Verify --verify-only passes on intact file and exits non-zero (1) when a single byte is flipped (EVL-R7).
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_eval_sha_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var sampleFile = Path.Combine(tempDir, "sample.bin");
				var bytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
				File.WriteAllBytes(sampleFile, bytes);
				var expectedHex = Convert.ToHexStringLower(SHA256.HashData(bytes));
				var manifestPath = Path.Combine(tempDir, "checksums.json");
				File.WriteAllText(manifestPath, JsonSerializer.Serialize(new { files = new Dictionary<string, string> { ["sample.bin"] = expectedHex } }));

				int RunVerify()
				{
					var psi = new ProcessStartInfo
					{
						FileName = "python",
						UseShellExecute = false,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						CreateNoWindow = true
					};
					psi.ArgumentList.Add(scriptPath);
					psi.ArgumentList.Add("--out");
					psi.ArgumentList.Add(tempDir);
					psi.ArgumentList.Add("--checksum-manifest");
					psi.ArgumentList.Add(manifestPath);
					psi.ArgumentList.Add("--verify-only");
					using var p = Process.Start(psi)!;
					_ = p.StandardOutput.ReadToEnd();
					_ = p.StandardError.ReadToEnd();
					Assert.True(p.WaitForExit(15_000));
					return p.ExitCode;
				}

				Assert.Equal(0, RunVerify());

				// Flip 1 byte -> MUST exit non-zero!
				bytes[0] ^= 0x01;
				File.WriteAllBytes(sampleFile, bytes);
				Assert.Equal(1, RunVerify());
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void CommittedEvalJsonRecords_PassFloorCheck_AndMatchCodeCalibrationAndTemplate()
		{
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var evalDir = Path.Combine(repoRoot, "docs", "eval");
			var floorPath = Path.Combine(repoRoot, "tools", "FaceEval", "accuracy-floor.json");

			string[] expectedFiles =
			{
				"v1.3.0.json",
				"v1.3.0-live-config.json",
				"v1.3.0-arcface-grouping.json",
				"v1.3.0-calibration-fit.json",
				"v1.3.0-fairface-template-fit.json",
				"v1.3.0-grouping-fit-sface.json",
				"v1.3.0-grouping-fit-arcface.json"
			};
			foreach (var file in expectedFiles)
			{
				Assert.True(File.Exists(Path.Combine(evalDir, file)), $"Missing committed eval record: docs/eval/{file}");
			}

			var report = JsonSerializer.Deserialize<FullEvalReport>(File.ReadAllText(Path.Combine(evalDir, "v1.3.0.json")));
			Assert.NotNull(report);
			Assert.Equal("1.3.0", report.SchemaVersion);
			Assert.False(string.IsNullOrWhiteSpace(report.GitCommit));
			Assert.True(report.ModelVersions.Count >= 4);
			Assert.True(report.DatasetChecksums.Count >= 3);

			var floorResult = AccuracyFloorChecker.EvaluateFile(report, floorPath);
			Assert.True(floorResult.Passed, $"Committed v1.3.0.json failed accuracy floor: {string.Join("; ", floorResult.Failures)}");

			// Verify FaceAttributeAggregator constants match docs/eval/v1.3.0-calibration-fit.json.
			using (var calDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(evalDir, "v1.3.0-calibration-fit.json"))))
			{
				var root = calDoc.RootElement;
				Assert.True(root.GetProperty("calibration_samples").GetInt32() >= 500);
				Assert.Equal((double)FaceAttributeAggregator.RaceTemperature, root.GetProperty("race_temperature").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.FairFaceGenderTemperature, root.GetProperty("fairface_gender_temperature").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.GenderAgeGenderTemperature, root.GetProperty("genderage_gender_temperature").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.GenderEnsembleFairFaceWeight, root.GetProperty("best_gender_fairface_weight").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.GenderEnsembleTemperature, root.GetProperty("best_gender_ensemble_temperature").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.FairFaceAgeTemperature, root.GetProperty("fairface_age_temperature").GetDouble(), precision: 2);
			}

			// Verify FaceAligner.FairFaceDlib025Reference224 matches symmetrized empirical medians from calibration_025.
			using (var tplDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(evalDir, "v1.3.0-fairface-template-fit.json"))))
			{
				var pts = tplDoc.RootElement.EnumerateArray().ToList();
				Assert.Equal(5, pts.Count);
				Assert.All(pts, p => Assert.True(p.GetProperty("count").GetInt32() >= 300));

				double lx = pts[0].GetProperty("x").GetDouble();
				double ly = pts[0].GetProperty("y").GetDouble();
				double rx = pts[1].GetProperty("x").GetDouble();
				double ry = pts[1].GetProperty("y").GetDouble();
				double ny = pts[2].GetProperty("y").GetDouble();
				double mlx = pts[3].GetProperty("x").GetDouble();
				double mly = pts[3].GetProperty("y").GetDouble();
				double mrx = pts[4].GetProperty("x").GetDouble();
				double mry = pts[4].GetProperty("y").GetDouble();

				double eyeHalfSpan = (rx - lx) / 2.0;
				double eyeY = (ly + ry) / 2.0;
				double mouthHalfSpan = (mrx - mlx) / 2.0;
				double mouthY = (mly + mry) / 2.0;

				var reference = FaceAligner.FairFaceDlib025Reference224;
				Assert.InRange(Math.Abs(reference[0].X - (112.0 - eyeHalfSpan)), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[1].X - (112.0 + eyeHalfSpan)), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[0].Y - eyeY), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[1].Y - eyeY), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[2].X - 112.0), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[2].Y - ny), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[3].X - (112.0 - mouthHalfSpan)), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[4].X - (112.0 + mouthHalfSpan)), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[3].Y - mouthY), 0.0, 0.2);
				Assert.InRange(Math.Abs(reference[4].Y - mouthY), 0.0, 0.2);
			}
		}

		[Fact]
		public void CommittedEvalJsonRecords_MatchPublishedHeadlineNumbersInDocs()
		{
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var evalDir = Path.Combine(repoRoot, "docs", "eval");

			var scan = JsonSerializer.Deserialize<FullEvalReport>(File.ReadAllText(Path.Combine(evalDir, "v1.3.0.json")));
			var live = JsonSerializer.Deserialize<FullEvalReport>(File.ReadAllText(Path.Combine(evalDir, "v1.3.0-live-config.json")));
			var arcface = JsonSerializer.Deserialize<GroupingEvalReport>(File.ReadAllText(Path.Combine(evalDir, "v1.3.0-arcface-grouping.json")));
			Assert.NotNull(scan);
			Assert.NotNull(live);
			Assert.NotNull(arcface);
			Assert.NotNull(scan.Detection);
			Assert.NotNull(scan.AttributesFullFrame);
			Assert.NotNull(scan.AttributesAlignedCrop);
			Assert.NotNull(scan.Grouping);
			Assert.NotNull(scan.Speed);
			Assert.NotNull(live.Detection);
			Assert.NotNull(live.Speed);

			static string Pct1(double value) => string.Create(CultureInfo.InvariantCulture, $"{value * 100.0:0.0}%");
			static string F3(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);
			static string F2(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

			var faceDoc = File.ReadAllText(Path.Combine(repoRoot, "docs", "face-analysis.md"));
			var readme = File.ReadAllText(Path.Combine(repoRoot, "README.md"));

			string[] requiredInFaceDoc =
			{
				scan.GitCommit,
				Pct1(scan.Detection.Overall.Precision),
				Pct1(scan.Detection.Overall.Recall),
				Pct1(scan.Detection.Overall.F1),
				F3(scan.Detection.FalsePositivesPerFrame),
				Pct1(live.Detection.Overall.Precision),
				Pct1(live.Detection.Overall.Recall),
				Pct1(live.Detection.Overall.F1),
				Pct1(scan.AttributesFullFrame.Race.Top1Accuracy),
				Pct1(scan.AttributesFullFrame.Race.QualityEligibleTop1Accuracy),
				Pct1(scan.AttributesFullFrame.Race.SelectiveAccuracy),
				Pct1(scan.AttributesFullFrame.Race.Coverage),
				F3(scan.AttributesFullFrame.Race.ExpectedCalibrationError!.Value),
				Pct1(scan.AttributesFullFrame.Gender.Top1Accuracy),
				Pct1(scan.AttributesFullFrame.Gender.QualityEligibleTop1Accuracy),
				Pct1(scan.AttributesFullFrame.Gender.SelectiveAccuracy),
				Pct1(scan.AttributesFullFrame.Gender.Coverage),
				F3(scan.AttributesFullFrame.Gender.ExpectedCalibrationError!.Value),
				Pct1(scan.AttributesFullFrame.Age.Top1Accuracy),
				Pct1(scan.AttributesFullFrame.Age.QualityEligibleTop1Accuracy),
				Pct1(scan.AttributesFullFrame.Age.SelectiveAccuracy),
				Pct1(scan.AttributesFullFrame.Age.Coverage),
				Pct1(scan.AttributesFullFrame.Age.Top1AdjacentBucketAccuracy!.Value),
				Pct1(scan.AttributesFullFrame.Age.QualityEligibleAdjacentBucketAccuracy!.Value),
				$"{F2(scan.AttributesFullFrame.Age.MidpointMaeYears!.Value)} yr",
				F3(scan.AttributesFullFrame.Age.ExpectedCalibrationError!.Value),
				Pct1(scan.Grouping.MeanPairwiseF1),
				Pct1(scan.Grouping.MeanBCubedF1),
				$"{scan.Grouping.EdgeCasesPassed}/{scan.Grouping.VideoEdgeCases.Count}",
				$"{F2(scan.Speed.DetectionFps)} FPS",
				$"{F2(scan.Speed.DecodeMsMedian)} ms",
				$"{F2(live.Speed.DetectionFps)} FPS",
				$"{F2(live.Speed.DecodeMsMedian)} ms"
			};

			foreach (var expected in requiredInFaceDoc)
			{
				Assert.Contains(expected, faceDoc, StringComparison.Ordinal);
			}

			// ArcFace comparison JSON must match SFace grouping accuracy & edge cases.
			Assert.Equal(scan.Grouping.MeanPairwiseF1, arcface.MeanPairwiseF1, precision: 6);
			Assert.Equal(scan.Grouping.MeanBCubedF1, arcface.MeanBCubedF1, precision: 6);
			Assert.Equal(scan.Grouping.EdgeCasesPassed, arcface.EdgeCasesPassed);

			// README headline figures must also stay in sync with docs/eval/v1.3.0.json and v1.3.0-live-config.json.
			string[] requiredInReadme =
			{
				Pct1(scan.Detection.Overall.F1),
				Pct1(scan.AttributesFullFrame.Race.SelectiveAccuracy),
				Pct1(scan.AttributesFullFrame.Gender.SelectiveAccuracy),
				Pct1(scan.AttributesFullFrame.Age.SelectiveAccuracy),
				$"{F2(scan.AttributesFullFrame.Age.MidpointMaeYears!.Value)} yr",
				F3(scan.AttributesFullFrame.Race.ExpectedCalibrationError!.Value),
				F3(scan.AttributesFullFrame.Gender.ExpectedCalibrationError!.Value),
				F3(scan.AttributesFullFrame.Age.ExpectedCalibrationError!.Value),
				$"{scan.Grouping.EdgeCasesPassed}/{scan.Grouping.VideoEdgeCases.Count}",
				$"{F2(scan.Speed.DetectionFps)} FPS",
				$"{F2(live.Speed.DetectionFps)} FPS"
			};

			foreach (var expected in requiredInReadme)
			{
				Assert.Contains(expected, readme, StringComparison.Ordinal);
			}
		}
	}
}
