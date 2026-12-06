using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MediaPlayer.FaceEval
{
	public sealed class DetectionBucketMetrics
	{
		public string Bucket { get; init; } = string.Empty;
		public int GroundTruthCount { get; set; }
		public int PredictedCount { get; set; }
		public int TruePositives { get; set; }
		public int FalsePositives { get; set; }
		public int FalseNegatives { get; set; }
		public double Precision => TruePositives + FalsePositives == 0 ? 1.0 : TruePositives / (double)(TruePositives + FalsePositives);
		public double Recall => GroundTruthCount == 0 ? 1.0 : TruePositives / (double)GroundTruthCount;
		public double F1 => Precision + Recall <= 0 ? 0.0 : 2.0 * Precision * Recall / (Precision + Recall);
	}

	public sealed class DetectionEvalReport
	{
		public string Dataset { get; init; } = string.Empty;
		public int TotalScenes { get; set; }
		public int NegativeScenes { get; set; }
		public int NegativeFalsePositives { get; set; }
		public DetectionBucketMetrics Overall { get; set; } = new() { Bucket = "overall" };
		public List<DetectionBucketMetrics> BySize { get; init; } = new();
	}

	public sealed class ClassificationSample
	{
		public string GroundTruth { get; init; } = string.Empty;
		public string Predicted { get; init; } = string.Empty;
		public double Confidence { get; init; } = 1.0;
		public bool IsUncertain { get; init; }
		public string? Group { get; init; }
		public double? PredictedAgeYears { get; init; }
	}

	public sealed class AttributeHeadMetrics
	{
		public string Name { get; init; } = string.Empty;
		public int TotalEvaluated { get; set; }
		public int ConfidentCount { get; set; }
		public int UncertainCount { get; set; }
		public double Coverage => TotalEvaluated == 0 ? 0.0 : ConfidentCount / (double)TotalEvaluated;
		public double OverallAccuracy { get; set; }
		public double Top1Accuracy { get; set; }
		public double Top1MacroF1 { get; set; }
		public double SelectiveAccuracy { get; set; }
		public double MacroF1 { get; set; }
		public double ExpectedCalibrationError { get; set; }
		public double? AdjacentBucketAccuracy { get; set; }
		public double? Top1AdjacentBucketAccuracy { get; set; }
		public double? MidpointMaeYears { get; set; }
		public Dictionary<string, double> PerGroupAccuracy { get; init; } = new(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, double> Top1PerGroupAccuracy { get; init; } = new(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, Dictionary<string, int>> ConfusionMatrix { get; init; } = new(StringComparer.OrdinalIgnoreCase);
	}

	public sealed class AttributeEvalReport
	{
		public string Dataset { get; init; } = string.Empty;
		public string Split { get; init; } = string.Empty;
		public int TotalImages { get; set; }
		public int FacesDetected { get; set; }
		public double DetectionRate => TotalImages == 0 ? 0.0 : FacesDetected / (double)TotalImages;
		public AttributeHeadMetrics Race { get; set; } = new() { Name = "race" };
		public AttributeHeadMetrics Gender { get; set; } = new() { Name = "gender" };
		public AttributeHeadMetrics Age { get; set; } = new() { Name = "age" };
	}

	public sealed class ClipGroupingMetrics
	{
		public string ClipName { get; init; } = string.Empty;
		public int TrueSubjects { get; set; }
		public int PredictedSubjects { get; set; }
		public int MatchedObservations { get; set; }
		public double PairwisePrecision { get; set; }
		public double PairwiseRecall { get; set; }
		public double PairwiseF1 => PairwisePrecision + PairwiseRecall <= 0 ? 0.0 : 2.0 * PairwisePrecision * PairwiseRecall / (PairwisePrecision + PairwiseRecall);
		public double BCubedPrecision { get; set; }
		public double BCubedRecall { get; set; }
		public double BCubedF1 => BCubedPrecision + BCubedRecall <= 0 ? 0.0 : 2.0 * BCubedPrecision * BCubedRecall / (BCubedPrecision + BCubedRecall);
		public double OverSplitRate { get; set; }
		public double OverMergeRate { get; set; }
	}

	public sealed class VideoEdgeCaseResult
	{
		public string Name { get; init; } = string.Empty;
		public int ExpectedSubjects { get; init; }
		public int PredictedSubjects { get; set; }
		public int SampledFrames { get; set; }
		public bool Passed => PredictedSubjects == ExpectedSubjects;
	}

	public sealed class GroupingEvalReport
	{
		public string Dataset { get; init; } = string.Empty;
		public List<ClipGroupingMetrics> Clips { get; init; } = new();
		public List<VideoEdgeCaseResult> VideoEdgeCases { get; init; } = new();
		public double MeanPairwisePrecision => Clips.Count == 0 ? 0 : Clips.Average(c => c.PairwisePrecision);
		public double MeanPairwiseRecall => Clips.Count == 0 ? 0 : Clips.Average(c => c.PairwiseRecall);
		public double MeanPairwiseF1 => Clips.Count == 0 ? 0 : Clips.Average(c => c.PairwiseF1);
		public double MeanBCubedPrecision => Clips.Count == 0 ? 0 : Clips.Average(c => c.BCubedPrecision);
		public double MeanBCubedRecall => Clips.Count == 0 ? 0 : Clips.Average(c => c.BCubedRecall);
		public double MeanBCubedF1 => Clips.Count == 0 ? 0 : Clips.Average(c => c.BCubedF1);
		public double MeanOverSplitRate => Clips.Count == 0 ? 0 : Clips.Average(c => c.OverSplitRate);
		public double MeanOverMergeRate => Clips.Count == 0 ? 0 : Clips.Average(c => c.OverMergeRate);
		public int TotalTrueSubjects => Clips.Sum(c => c.TrueSubjects);
		public int TotalPredictedSubjects => Clips.Sum(c => c.PredictedSubjects);
		public int EdgeCasesPassed => VideoEdgeCases.Count(e => e.Passed);
	}

	public sealed class SpeedEvalReport
	{
		public string ExecutionProvider { get; init; } = "CPUExecutionProvider";
		public double DetectionFps { get; set; }
		public double EmbeddingFps { get; set; }
		public double AttributeFps { get; set; }
		public double EndToEndFrameFps { get; set; }
		public double PeakWorkingSetMb { get; set; }
		public double PeakManagedHeapMb { get; set; }
	}

	public sealed class FullEvalReport
	{
		public string RunLabel { get; init; } = string.Empty;
		public string GitCommit { get; init; } = string.Empty;
		public string TimestampUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
		public string OperatingSystem { get; init; } = Environment.OSVersion.ToString();
		public Dictionary<string, string> ModelVersions { get; init; } = new(StringComparer.OrdinalIgnoreCase);
		public DetectionEvalReport Detection { get; set; } = new();
		public AttributeEvalReport AttributesFullFrame { get; set; } = new();
		public AttributeEvalReport AttributesAlignedCrop { get; set; } = new();
		public GroupingEvalReport Grouping { get; set; } = new();
		public SpeedEvalReport Speed { get; set; } = new();
	}

	public static class EvalMetricsCalculator
	{
		public static readonly string[] CanonicalRaces =
		{
			"White",
			"Black",
			"Latino/Hispanic",
			"East Asian",
			"Southeast Asian",
			"Indian",
			"Middle Eastern"
		};

		public static readonly string[] CanonicalGenders = { "Female", "Male" };

		public static readonly string[] CanonicalAges =
		{
			"0-2", "3-9", "10-19", "20-29", "30-39", "40-49", "50-59", "60-69", "70+"
		};

		private static readonly double[] AgeMidpoints = { 1.0, 6.0, 14.5, 24.5, 34.5, 44.5, 54.5, 64.5, 75.0 };

		public static string NormalizeRace(string? label)
		{
			if (string.IsNullOrWhiteSpace(label)) return "uncertain";
			return label.Trim().ToLowerInvariant() switch
			{
				"white" => "White",
				"black" => "Black",
				"latino/hispanic" or "latino_hispanic" or "latino" or "hispanic" => "Latino/Hispanic",
				"east asian" or "east_asian" => "East Asian",
				"se asian" or "southeast asian" or "southeast_asian" => "Southeast Asian",
				"indian" => "Indian",
				"middle eastern" or "middle_eastern" => "Middle Eastern",
				"uncertain" => "uncertain",
				_ => label.Trim()
			};
		}

		public static string NormalizeGender(string? label)
		{
			if (string.IsNullOrWhiteSpace(label)) return "uncertain";
			return label.Trim().ToLowerInvariant() switch
			{
				"female" or "f" => "Female",
				"male" or "m" => "Male",
				"uncertain" => "uncertain",
				_ => label.Trim()
			};
		}

		public static string NormalizeAgeBucket(string? label)
		{
			if (string.IsNullOrWhiteSpace(label)) return "uncertain";
			var s = label.Trim().ToLowerInvariant();
			if (s is "more than 70" or "70+" or "70-100") return "70+";
			if (s == "uncertain") return "uncertain";
			if (CanonicalAges.Contains(label.Trim(), StringComparer.OrdinalIgnoreCase))
			{
				return CanonicalAges.First(a => a.Equals(label.Trim(), StringComparison.OrdinalIgnoreCase));
			}
			if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var years))
			{
				return YearsToFairFaceBucket(years);
			}
			return label.Trim();
		}

		public static string YearsToFairFaceBucket(double years) => years switch
		{
			< 3 => "0-2",
			< 10 => "3-9",
			< 20 => "10-19",
			< 30 => "20-29",
			< 40 => "30-39",
			< 50 => "40-49",
			< 60 => "50-59",
			< 70 => "60-69",
			_ => "70+"
		};

		public static double BucketToMidpointYears(string bucket)
		{
			var norm = NormalizeAgeBucket(bucket);
			for (int i = 0; i < CanonicalAges.Length; i++)
			{
				if (CanonicalAges[i].Equals(norm, StringComparison.OrdinalIgnoreCase))
				{
					return AgeMidpoints[i];
				}
			}
			return 34.5;
		}

		public static int BucketIndex(string bucket)
		{
			var norm = NormalizeAgeBucket(bucket);
			for (int i = 0; i < CanonicalAges.Length; i++)
			{
				if (CanonicalAges[i].Equals(norm, StringComparison.OrdinalIgnoreCase)) return i;
			}
			return -1;
		}

		public static AttributeHeadMetrics ComputeAttributeMetrics(
			string name,
			IReadOnlyList<ClassificationSample> samples,
			IReadOnlyList<string> classes,
			bool computeAgeMetrics = false)
		{
			var metrics = new AttributeHeadMetrics
			{
				Name = name,
				TotalEvaluated = samples.Count
			};

			if (samples.Count == 0)
			{
				return metrics;
			}

			foreach (var cls in classes)
			{
				metrics.ConfusionMatrix[cls] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				foreach (var pred in classes)
				{
					metrics.ConfusionMatrix[cls][pred] = 0;
				}
				metrics.ConfusionMatrix[cls]["uncertain"] = 0;
			}

			int correctAll = 0;
			int correctTop1 = 0;
			int confident = 0;
			int correctConfident = 0;
			int adjacentCorrect = 0;
			int top1AdjacentCorrect = 0;
			double maeSum = 0;
			int maeCount = 0;

			var groupTotals = new Dictionary<string, (int CorrectConf, int CorrectTop1, int TotalConf, int Total)>(StringComparer.OrdinalIgnoreCase);
			var top1ConfMat = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
			foreach (var cls in classes)
			{
				top1ConfMat[cls] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				foreach (var pred in classes) top1ConfMat[cls][pred] = 0;
			}

			foreach (var s in samples)
			{
				var gt = s.GroundTruth;
				var pred = s.IsUncertain ? "uncertain" : s.Predicted;
				bool isTop1Correct = string.Equals(gt, s.Predicted, StringComparison.OrdinalIgnoreCase);
				bool isCorrect = !s.IsUncertain && isTop1Correct;

				if (isTop1Correct) correctTop1++;
				if (isCorrect) correctAll++;
				if (!s.IsUncertain)
				{
					confident++;
					if (isCorrect) correctConfident++;
				}

				if (metrics.ConfusionMatrix.TryGetValue(gt, out var row))
				{
					if (!row.ContainsKey(pred)) row[pred] = 0;
					row[pred]++;
				}

				if (top1ConfMat.TryGetValue(gt, out var top1Row) && !string.IsNullOrWhiteSpace(s.Predicted))
				{
					if (!top1Row.ContainsKey(s.Predicted)) top1Row[s.Predicted] = 0;
					top1Row[s.Predicted]++;
				}

				if (!string.IsNullOrWhiteSpace(s.Group))
				{
					var existing = groupTotals.TryGetValue(s.Group, out var g) ? g : (0, 0, 0, 0);
					groupTotals[s.Group] = (
						existing.Item1 + (isCorrect ? 1 : 0),
						existing.Item2 + (isTop1Correct ? 1 : 0),
						existing.Item3 + (!s.IsUncertain ? 1 : 0),
						existing.Item4 + 1);
				}

				if (computeAgeMetrics)
				{
					int gtIdx = BucketIndex(gt);
					int rawPredIdx = BucketIndex(s.Predicted);
					if (gtIdx >= 0 && rawPredIdx >= 0 && Math.Abs(gtIdx - rawPredIdx) <= 1)
					{
						top1AdjacentCorrect++;
						if (!s.IsUncertain) adjacentCorrect++;
					}

					double predYears = s.PredictedAgeYears ?? BucketToMidpointYears(s.Predicted);
					double gtYears = BucketToMidpointYears(gt);
					maeSum += Math.Abs(predYears - gtYears);
					maeCount++;
				}
			}

			metrics.ConfidentCount = confident;
			metrics.UncertainCount = samples.Count - confident;
			metrics.OverallAccuracy = correctAll / (double)samples.Count;
			metrics.Top1Accuracy = correctTop1 / (double)samples.Count;
			metrics.SelectiveAccuracy = confident == 0 ? 0.0 : correctConfident / (double)confident;

			// Macro-F1 across all canonical classes (both post-abstention and raw Top-1)
			metrics.MacroF1 = ComputeMacroF1(metrics.ConfusionMatrix, classes);
			metrics.Top1MacroF1 = ComputeMacroF1(top1ConfMat, classes);

			// Per-group accuracy (selective on confident predictions, and Top-1 across all images)
			foreach (var kvp in groupTotals.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
			{
				metrics.PerGroupAccuracy[kvp.Key] = kvp.Value.TotalConf == 0 ? 0.0 : kvp.Value.CorrectConf / (double)kvp.Value.TotalConf;
				metrics.Top1PerGroupAccuracy[kvp.Key] = kvp.Value.Total == 0 ? 0.0 : kvp.Value.CorrectTop1 / (double)kvp.Value.Total;
			}

			if (computeAgeMetrics)
			{
				metrics.AdjacentBucketAccuracy = confident == 0 ? 0.0 : adjacentCorrect / (double)confident;
				metrics.Top1AdjacentBucketAccuracy = samples.Count == 0 ? 0.0 : top1AdjacentCorrect / (double)samples.Count;
				metrics.MidpointMaeYears = maeCount == 0 ? 0.0 : maeSum / maeCount;
			}

			// 10-bin Expected Calibration Error (ECE) on all samples with a predicted probability
			metrics.ExpectedCalibrationError = ComputeEce(samples, bins: 10);
			return metrics;
		}

		private static double ComputeMacroF1(
			Dictionary<string, Dictionary<string, int>> matrix,
			IReadOnlyList<string> classes)
		{
			double f1Sum = 0;
			int presentClasses = 0;
			foreach (var cls in classes)
			{
				int tp = matrix[cls].GetValueOrDefault(cls);
				int fn = matrix[cls].Where(kv => !kv.Key.Equals(cls, StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
				int fp = classes.Where(other => !other.Equals(cls, StringComparison.OrdinalIgnoreCase))
					.Sum(other => matrix[other].GetValueOrDefault(cls));
				if (tp + fn == 0) continue;
				presentClasses++;
				double prec = tp + fp == 0 ? 0.0 : tp / (double)(tp + fp);
				double rec = tp / (double)(tp + fn);
				double f1 = prec + rec <= 0 ? 0.0 : 2.0 * prec * rec / (prec + rec);
				f1Sum += f1;
			}

			return presentClasses == 0 ? 0.0 : f1Sum / presentClasses;
		}

		public static double ComputeEce(IReadOnlyList<ClassificationSample> samples, int bins = 10)
		{
			if (samples.Count == 0) return 0.0;
			var binAcc = new double[bins];
			var binConf = new double[bins];
			var binCount = new int[bins];

			foreach (var s in samples)
			{
				double conf = Math.Clamp(s.Confidence, 0.0, 1.0);
				int b = Math.Min(bins - 1, (int)(conf * bins));
				bool correct = string.Equals(s.GroundTruth, s.Predicted, StringComparison.OrdinalIgnoreCase);
				binCount[b]++;
				binConf[b] += conf;
				binAcc[b] += correct ? 1.0 : 0.0;
			}

			double ece = 0.0;
			for (int b = 0; b < bins; b++)
			{
				if (binCount[b] == 0) continue;
				double avgConf = binConf[b] / binCount[b];
				double avgAcc = binAcc[b] / binCount[b];
				ece += (binCount[b] / (double)samples.Count) * Math.Abs(avgAcc - avgConf);
			}
			return ece;
		}

		/// <summary>
		/// Computes pairwise P/R/F1, BCubed P/R/F1, over-split rate, and over-merge rate given matched
		/// (predictedClusterId, truePersonId) pairs.
		/// </summary>
		public static void ComputeClusteringMetrics(
			IReadOnlyList<(int PredictedCluster, string TruePerson)> assignments,
			int trueSubjectCount,
			int predictedSubjectCount,
			ClipGroupingMetrics target)
		{
			target.TrueSubjects = trueSubjectCount;
			target.PredictedSubjects = predictedSubjectCount;
			target.MatchedObservations = assignments.Count;

			if (assignments.Count == 0)
			{
				return;
			}

			// Pairwise precision & recall
			long tp = 0, fp = 0, fn = 0;
			for (int i = 0; i < assignments.Count; i++)
			{
				for (int j = i + 1; j < assignments.Count; j++)
				{
					bool samePred = assignments[i].PredictedCluster == assignments[j].PredictedCluster;
					bool sameTrue = string.Equals(assignments[i].TruePerson, assignments[j].TruePerson, StringComparison.OrdinalIgnoreCase);
					if (samePred && sameTrue) tp++;
					else if (samePred) fp++;
					else if (sameTrue) fn++;
				}
			}

			target.PairwisePrecision = tp + fp == 0 ? 1.0 : tp / (double)(tp + fp);
			target.PairwiseRecall = tp + fn == 0 ? 1.0 : tp / (double)(tp + fn);

			// BCubed precision & recall
			var byCluster = assignments.GroupBy(a => a.PredictedCluster).ToDictionary(g => g.Key, g => g.ToList());
			var byPerson = assignments.GroupBy(a => a.TruePerson, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

			double bcPrecSum = 0;
			double bcRecSum = 0;
			foreach (var item in assignments)
			{
				var clusterItems = byCluster[item.PredictedCluster];
				var personItems = byPerson[item.TruePerson];
				int sameInCluster = clusterItems.Count(x => string.Equals(x.TruePerson, item.TruePerson, StringComparison.OrdinalIgnoreCase));
				bcPrecSum += sameInCluster / (double)clusterItems.Count;
				bcRecSum += sameInCluster / (double)personItems.Count;
			}

			target.BCubedPrecision = bcPrecSum / assignments.Count;
			target.BCubedRecall = bcRecSum / assignments.Count;

			// Over-split: fraction of true identities spread across >1 predicted cluster
			int splitIdentities = byPerson.Values.Count(items => items.Select(x => x.PredictedCluster).Distinct().Count() > 1);
			target.OverSplitRate = byPerson.Count == 0 ? 0.0 : splitIdentities / (double)byPerson.Count;

			// Over-merge: fraction of predicted clusters containing >1 true identity
			int mergedClusters = byCluster.Values.Count(items => items.Select(x => x.TruePerson).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);
			target.OverMergeRate = byCluster.Count == 0 ? 0.0 : mergedClusters / (double)byCluster.Count;
		}
	}
}
