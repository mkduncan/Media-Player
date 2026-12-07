using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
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
						Top1AdjacentBucketAccuracy = 0.90,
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
		public void FetchEvalDataScript_EnforcesDisjointFastSplit_AndExitsNonZeroOnSingleByteCorruption()
		{
			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var scriptPath = Path.Combine(repoRoot, "tools", "FaceEval", "fetch_eval_data.py");
			Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

			// 1. Verify --fast split planning is strictly disjoint from calibration [0..699] and overlap raises ValueError.
			var pyCheck = "import sys; sys.path.insert(0, r'" + Path.GetDirectoryName(scriptPath)!.Replace("\\", "\\\\") + "'); " +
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
	}
}
