using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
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
			var sourceManifestPath = Path.Combine(repoRoot, "tools", "FaceEval", "fairface-source-checksums.json");
			var expectedManifestSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(sourceManifestPath)));

			string[] expectedFiles =
			{
				"v1.3.1.json",
				"v1.3.1-live-config.json",
				"v1.3.1-arcface-grouping.json",
				"v1.3.1-calibration-fit.json",
				"v1.3.1-align-sweep.json",
				"v1.3.1-fairface-template-fit.json",
				"v1.3.1-grouping-fit-sface.json",
				"v1.3.1-grouping-fit-arcface.json",
				"v1.3.1-quality-audit-cal.json",
				"baseline-ead1457.json",
				"baseline-v130-on-pinned.json",
				"ablation-1-quality-gate.json",
				"ablation-2-arcface-template.json",
				"ablation-3-calibration.json",
				"ablation-4-tile-revert.json"
			};
			foreach (var file in expectedFiles)
			{
				var fullPath = Path.Combine(evalDir, file);
				Assert.True(File.Exists(fullPath), $"Missing committed eval record: docs/eval/{file}");

				using var doc = JsonDocument.Parse(File.ReadAllText(fullPath));
				var root = doc.RootElement;
				var prov = root.TryGetProperty("Provenance", out var upper) ? upper : root.GetProperty("provenance");
				Assert.False(prov.GetProperty("IsDirtyTree").GetBoolean(), $"Committed eval record {file} must come from a clean tree (IsDirtyTree == false).");
				Assert.False(string.IsNullOrWhiteSpace(prov.GetProperty("GitCommitFull").GetString()), $"{file} missing GitCommitFull.");
				Assert.False(string.IsNullOrWhiteSpace(prov.GetProperty("CommandLine").GetString()), $"{file} missing CommandLine.");
				Assert.Equal("54d573cdb8b5af490ba8da9da2799628f6e5c496", prov.GetProperty("DatasetRevision").GetString());
				Assert.Equal(expectedManifestSha, prov.GetProperty("SourceChecksumManifestSha256").GetString());
				Assert.Equal("1.32.0.0", prov.GetProperty("OnnxRuntimeVersion").GetString());
				Assert.Equal("11.0.0.0", prov.GetProperty("SqliteVersion").GetString());
			}

			var report = JsonSerializer.Deserialize<FullEvalReport>(File.ReadAllText(Path.Combine(evalDir, "v1.3.1.json")));
			Assert.NotNull(report);
			Assert.False(string.IsNullOrWhiteSpace(report.GitCommit));
			Assert.True(report.ModelVersions.Count >= 4);
			Assert.True(report.DatasetChecksums.Count >= 5);

			// Non-circular floor check: v1.3.1 MUST pass the restored >= ead1457 floors, while v1.3.0 baseline MUST FAIL them (N-2, N-3, N-12).
			var floorResult = AccuracyFloorChecker.EvaluateFile(report, floorPath);
			Assert.True(floorResult.Passed, $"Committed v1.3.1.json failed restored accuracy floor: {string.Join("; ", floorResult.Failures)}");

			var v130Baseline = JsonSerializer.Deserialize<FullEvalReport>(File.ReadAllText(Path.Combine(evalDir, "baseline-v130-on-pinned.json")));
			Assert.NotNull(v130Baseline);
			var v130FloorResult = AccuracyFloorChecker.EvaluateFile(v130Baseline, floorPath);
			Assert.False(v130FloorResult.Passed, "Restored accuracy floor must reject the regressed v1.3.0 configuration (N-3).");
			Assert.Contains(v130FloorResult.Failures, f => f.Contains("gender_accuracy", StringComparison.Ordinal));

			// Verify FaceAttributeAggregator constants match docs/eval/v1.3.1-calibration-fit.json.
			using (var calDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(evalDir, "v1.3.1-calibration-fit.json"))))
			{
				var root = calDoc.RootElement;
				Assert.True(root.GetProperty("calibration_samples").GetInt32() >= 600);
				Assert.Equal((double)FaceAttributeAggregator.RaceTemperature, root.GetProperty("race_temperature").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.FairFaceGenderTemperature, root.GetProperty("fairface_gender_temperature").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.GenderAgeGenderTemperature, root.GetProperty("genderage_gender_temperature").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.GenderEnsembleFairFaceWeight, root.GetProperty("best_gender_fairface_weight").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.GenderEnsembleTemperature, root.GetProperty("best_gender_ensemble_temperature").GetDouble(), precision: 2);
				Assert.Equal((double)FaceAttributeAggregator.FairFaceAgeTemperature, root.GetProperty("fairface_age_temperature").GetDouble(), precision: 2);
			}

			// Verify Rule 12 alignment default (ArcFaceScaled, zoom 1.15) and FairFaceFitted025 reference match calibration_025 fit.
			Assert.Equal(FairFaceAlignmentTemplate.ArcFaceScaled, FaceAligner.DefaultFairFaceTemplate);
			Assert.Equal(1.15f, FaceAligner.DefaultFairFaceZoom, precision: 2);

			using (var tplDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(evalDir, "v1.3.1-fairface-template-fit.json"))))
			{
				var pts = tplDoc.RootElement.GetProperty("landmarks").EnumerateArray().ToList();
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

			// Verify 50k-pair disjoint FMR calibration fits for SFace and ArcFace (D-12).
			foreach (var fitFile in new[] { "v1.3.1-grouping-fit-sface.json", "v1.3.1-grouping-fit-arcface.json" })
			{
				using var fitDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(evalDir, fitFile)));
				var root = fitDoc.RootElement;
				Assert.True(root.GetProperty("impostor_pairs").GetInt32() >= 40_000, $"{fitFile} must evaluate >= 40,000 impostor pairs.");
				Assert.True(root.GetProperty("fmr_resolution").GetDouble() <= 0.0001, $"{fitFile} FMR resolution must support 0.1% FMR estimation.");
			}
		}

		[Fact]
		public void CommittedEvalJsonRecords_MatchPublishedHeadlineNumbersInDocs()
		{
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var evalDir = Path.Combine(repoRoot, "docs", "eval");

			var scan = JsonSerializer.Deserialize<FullEvalReport>(File.ReadAllText(Path.Combine(evalDir, "v1.3.1.json")));
			var live = JsonSerializer.Deserialize<FullEvalReport>(File.ReadAllText(Path.Combine(evalDir, "v1.3.1-live-config.json")));
			var arcface = JsonSerializer.Deserialize<GroupingEvalReport>(File.ReadAllText(Path.Combine(evalDir, "v1.3.1-arcface-grouping.json")));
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
			static string Esc(string s) => Regex.Escape(s);

			var faceDoc = File.ReadAllText(Path.Combine(repoRoot, "docs", "face-analysis.md"));
			var readme = File.ReadAllText(Path.Combine(repoRoot, "README.md"));

			// N-12: Assert anchored Markdown table rows and bullets rather than loose substring matches.
			Assert.Matches(new Regex($@"`v1\.3\.1`, commit `{Esc(scan.GitCommit)}`"), faceDoc);

			// Offline scan detection overall row
			var sd = scan.Detection.Overall;
			Assert.Matches(
				new Regex($@"(?m)^\|\s*\*\*overall\*\*\s*\|\s*{sd.GroundTruthCount}\s*\|\s*{sd.PredictedCount}\s*\|\s*{sd.TruePositives}\s*\|\s*{sd.FalsePositives}\s*\|\s*{sd.DuplicateDetections}\s*\|\s*{sd.FalseNegatives}\s*\|\s*\*\*{Esc(Pct1(sd.Precision))}\*\*.*\|\s*\*\*{Esc(Pct1(sd.Recall))}\*\*.*\|\s*\*\*{Esc(Pct1(sd.F1))}\*\*"),
				faceDoc);

			// Live single-pass detection overall row
			var ld = live.Detection.Overall;
			Assert.Matches(
				new Regex($@"(?m)^\|\s*\*\*overall\*\*\s*\|\s*{ld.GroundTruthCount}\s*\|\s*{ld.PredictedCount}\s*\|\s*{ld.TruePositives}\s*\|\s*{ld.FalsePositives}\s*\|\s*{ld.DuplicateDetections}\s*\|\s*{ld.FalseNegatives}\s*\|\s*\*\*{Esc(Pct1(ld.Precision))}\*\*.*\|\s*\*\*{Esc(Pct1(ld.Recall))}\*\*.*\|\s*\*\*{Esc(Pct1(ld.F1))}\*\*"),
				faceDoc);

			// Full-frame 1.25 attribute table rows
			var r = scan.AttributesFullFrame.Race;
			Assert.Matches(
				new Regex($@"(?m)^\|\s*\*\*Race / Ethnicity \(7-class\)\*\*\s*\|\s*{r.TotalEvaluated}\s*\({r.QualityEligibleCount}\)\s*\|\s*\*\*{Esc(Pct1(r.Coverage))}\*\*.*\|\s*\*\*{Esc(Pct1(r.Top1Accuracy))}\*\*.*\|\s*{Esc(Pct1(r.QualityEligibleTop1Accuracy))}\s*\|\s*\*\*{Esc(Pct1(r.SelectiveAccuracy))}\*\*.*\|\s*{Esc(Pct1(r.Top1MacroF1))}\s*\|\s*\*\*{Esc(F3(r.ExpectedCalibrationError!.Value))}\*\*"),
				faceDoc);

			var g = scan.AttributesFullFrame.Gender;
			Assert.Matches(
				new Regex($@"(?m)^\|\s*\*\*Gender \(2-class ensemble\)\*\*\s*\|\s*{g.TotalEvaluated}\s*\({g.QualityEligibleCount}\)\s*\|\s*\*\*{Esc(Pct1(g.Coverage))}\*\*.*\|\s*\*\*{Esc(Pct1(g.Top1Accuracy))}\*\*.*\|\s*{Esc(Pct1(g.QualityEligibleTop1Accuracy))}\s*\|\s*\*\*{Esc(Pct1(g.SelectiveAccuracy))}\*\*.*\|\s*{Esc(Pct1(g.Top1MacroF1))}\s*\|\s*\*\*{Esc(F3(g.ExpectedCalibrationError!.Value))}\*\*"),
				faceDoc);

			var a = scan.AttributesFullFrame.Age;
			Assert.Matches(
				new Regex($@"(?m)^\|\s*\*\*Age \(9-bucket\)\*\*\s*\|\s*{a.TotalEvaluated}\s*\({a.QualityEligibleCount}\)\s*\|\s*\*\*{Esc(Pct1(a.Coverage))}\*\*.*\|\s*\*\*{Esc(Pct1(a.Top1Accuracy))}\*\*.*\|\s*{Esc(Pct1(a.QualityEligibleTop1Accuracy))}\s*\|\s*\*\*{Esc(Pct1(a.SelectiveAccuracy))}\*\*.*\|\s*{Esc(Pct1(a.Top1MacroF1))}\s*\|\s*\*\*{Esc(F3(a.ExpectedCalibrationError!.Value))}\*\*.*±1 bucket:\s*\*\*{Esc(Pct1(a.Top1AdjacentBucketAccuracy!.Value))}\*\*.*\*\*{Esc(Pct1(a.QualityEligibleAdjacentBucketAccuracy!.Value))}\*\*.*MAE:\s*\*\*{Esc(F2(a.MidpointMaeYears!.Value))} yr\*\*"),
				faceDoc);

			// Grouping summary row & speed rows
			Assert.Matches(
				new Regex($@"(?m)^\|\s*\*\*Mean / Total \(SFace & ArcFace\)\*\*\s*\|\s*\*\*{scan.Grouping.TotalTrueSubjects}\*\*\s*\|\s*\*\*{scan.Grouping.TotalPredictedSubjects}\*\*\s*\|\s*\*\*150\*\*\s*\|\s*\*\*{scan.Grouping.TotalDroppedGtObservations}\*\*\s*\|\s*\*\*{scan.Grouping.TotalSpuriousPredictedSubjects}\*\*\s*\|\s*\*\*{scan.Grouping.TotalUnmatchedDetections}\*\*\s*\|\s*\*\*{Esc(Pct1(scan.Grouping.MeanPairwiseF1))}\*\*\s*\|\s*\*\*{Esc(Pct1(scan.Grouping.MeanBCubedF1))}\*\*"),
				faceDoc);

			Assert.Matches(
				new Regex($@"(?m)^\|\s*Image decode latency.*\|\s*\*\*{Esc(F2(scan.Speed.DecodeMsMedian))} ms\*\*.*\|\s*\*\*{Esc(F2(live.Speed.DecodeMsMedian))} ms\*\*"),
				faceDoc);
			Assert.Matches(
				new Regex($@"(?m)^\|\s*Isolated detector inference throughput.*\|\s*\*\*{Esc(F2(scan.Speed.DetectionFps))} FPS\*\*.*\|\s*\*\*{Esc(F2(live.Speed.DetectionFps))} FPS\*\*"),
				faceDoc);

			// ArcFace comparison JSON must match SFace grouping accuracy & edge cases.
			Assert.Equal(scan.Grouping.MeanPairwiseF1, arcface.MeanPairwiseF1, precision: 6);
			Assert.Equal(scan.Grouping.MeanBCubedF1, arcface.MeanBCubedF1, precision: 6);
			Assert.Equal(scan.Grouping.EdgeCasesPassed, arcface.EdgeCasesPassed);
			Assert.Equal(0, arcface.TotalUnmatchedDetections);
			Assert.Equal(0, arcface.TotalDroppedGtObservations);
			Assert.Equal(0, arcface.TotalSpuriousPredictedSubjects);

			// Anchored README headline checks bound to each bullet line (N-12).
			Assert.Matches(
				new Regex($@"(?m)^-\s*\*\*Detection\b.*\*\*{Esc(Pct1(sd.F1))} F1\*\*.*`{Esc(Pct1(sd.Precision))}` precision.*`{Esc(Pct1(sd.Recall))}` recall.*`{Esc(F2(scan.Speed.DetectionFps))} FPS`.*\*\*{Esc(Pct1(ld.F1))} F1\*\*.*`{Esc(F2(live.Speed.DetectionFps))} FPS`"),
				readme);
			Assert.Matches(
				new Regex($@"(?m)^\s*-\s*\*\*Gender\b.*\*\*{Esc(Pct1(g.SelectiveAccuracy))}\*\* selective accuracy @ `{Esc(Pct1(g.Coverage))}` coverage.*`{Esc(Pct1(g.Top1Accuracy))}` E2E top-1.*\*\*ECE `{Esc(F3(g.ExpectedCalibrationError!.Value))}`\*\*"),
				readme);
			Assert.Matches(
				new Regex($@"(?m)^\s*-\s*\*\*Race / Ethnicity\b.*\*\*{Esc(Pct1(r.SelectiveAccuracy))}\*\* selective accuracy @ `{Esc(Pct1(r.Coverage))}` coverage.*`{Esc(Pct1(r.Top1Accuracy))}` E2E top-1.*\*\*ECE `{Esc(F3(r.ExpectedCalibrationError!.Value))}`\*\*"),
				readme);
			Assert.Matches(
				new Regex($@"(?m)^\s*-\s*\*\*Age\b.*\*\*{Esc(Pct1(a.SelectiveAccuracy))}\*\* selective accuracy @ `{Esc(Pct1(a.Coverage))}` coverage.*`{Esc(Pct1(a.Top1Accuracy))}` E2E top-1.*`{Esc(Pct1(a.Top1AdjacentBucketAccuracy!.Value))}` E2E ±1 bucket.*\*\*MAE `{Esc(F2(a.MidpointMaeYears!.Value))} yr`\*\*.*\*\*ECE `{Esc(F3(a.ExpectedCalibrationError!.Value))}`\*\*"),
				readme);
			Assert.Matches(
				new Regex($@"(?m)^-\s*\*\*Grouping & Video Edge Cases\b.*`{scan.Grouping.TotalPredictedSubjects}/{scan.Grouping.TotalTrueSubjects}` Pred/True.*`{scan.Grouping.TotalUnmatchedDetections}` unmatched.*\*\*`{scan.Grouping.EdgeCasesPassed}/{scan.Grouping.VideoEdgeCases.Count}`\*\*"),
				readme);
		}
	}
}
