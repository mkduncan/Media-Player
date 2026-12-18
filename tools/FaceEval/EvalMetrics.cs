using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MediaPlayer.FaceEval
{
	public readonly record struct ConfidenceInterval(double Lower, double Upper)
	{
		public string FormatPercent() => string.Create(CultureInfo.InvariantCulture, $"[{Lower:P1}, {Upper:P1}]");
		public string FormatDecimal(string fmt = "F3") => string.Create(CultureInfo.InvariantCulture, $"[{Lower.ToString(fmt, CultureInfo.InvariantCulture)}, {Upper.ToString(fmt, CultureInfo.InvariantCulture)}]");
	}

	public sealed class DetectionBucketMetrics
	{
		public string Bucket { get; init; } = string.Empty;
		public int GroundTruthCount { get; set; }
		public int PredictedCount { get; set; }
		public int TruePositives { get; set; }
		public int FalsePositives { get; set; }
		public int DuplicateDetections { get; set; }
		public int FalseNegatives { get; set; }
		public double Precision => TruePositives + FalsePositives == 0 ? 1.0 : TruePositives / (double)(TruePositives + FalsePositives);
		public double Recall => GroundTruthCount == 0 ? 1.0 : TruePositives / (double)GroundTruthCount;
		public double F1 => Precision + Recall <= 0 ? 0.0 : 2.0 * Precision * Recall / (Precision + Recall);
		public ConfidenceInterval? PrecisionCi { get; set; }
		public ConfidenceInterval? RecallCi { get; set; }
		public ConfidenceInterval? F1Ci { get; set; }
	}

	public sealed class DetectionEvalReport
	{
		public string Dataset { get; init; } = string.Empty;
		public int TotalScenes { get; set; }
		public int NegativeScenes { get; set; }
		public int NegativeFalsePositives { get; set; }
		public double FalsePositivesPerFrame => TotalScenes == 0 ? 0.0 : Overall.FalsePositives / (double)TotalScenes;
		public DetectionBucketMetrics Overall { get; set; } = new() { Bucket = "overall" };
		public List<DetectionBucketMetrics> BySize { get; init; } = new();
	}

	public sealed class ClassificationSample
	{
		public string GroundTruth { get; init; } = string.Empty;
		public string Predicted { get; init; } = string.Empty;
		public double? Confidence { get; init; } = 1.0;
		public bool IsUncertain { get; init; }
		public string? Group { get; init; }
		public double? PredictedAgeYears { get; init; }
		public int? PredictedAgeMin { get; init; }
		public int? PredictedAgeMax { get; init; }
	}

	public sealed class AttributeHeadMetrics
	{
		public string Name { get; init; } = string.Empty;
		public int TotalEvaluated { get; set; }
		/// <summary>Number of detected faces that passed quality gating and produced a classifier prediction.</summary>
		public int QualityEligibleCount { get; set; }
		public int ConfidentCount { get; set; }
		public int UncertainCount { get; set; }
		public double Coverage => TotalEvaluated == 0 ? 0.0 : ConfidentCount / (double)TotalEvaluated;
		public ConfidenceInterval? CoverageCi { get; set; }
		public double OverallAccuracy { get; set; }
		public double Top1Accuracy { get; set; }
		public ConfidenceInterval? Top1AccuracyCi { get; set; }
		/// <summary>Forced-choice top-1 accuracy strictly among faces that passed quality gating.</summary>
		public double QualityEligibleTop1Accuracy { get; set; }
		public ConfidenceInterval? QualityEligibleTop1AccuracyCi { get; set; }
		public double Top1MacroF1 { get; set; }
		public ConfidenceInterval? Top1MacroF1Ci { get; set; }
		public double SelectiveAccuracy { get; set; }
		public ConfidenceInterval? SelectiveAccuracyCi { get; set; }
		public double MacroF1 { get; set; }
		/// <summary>Null when the evaluated model emitted no probabilities (rendered as "not applicable").</summary>
		public double? ExpectedCalibrationError { get; set; }
		public ConfidenceInterval? EceCi { get; set; }
		public double? AdjacentBucketAccuracy { get; set; }
		public double? Top1AdjacentBucketAccuracy { get; set; }
		/// <summary>Forced-choice ±1 bucket accuracy strictly among faces that passed quality gating.</summary>
		public double? QualityEligibleAdjacentBucketAccuracy { get; set; }
		public double? MidpointMaeYears { get; set; }
		public ConfidenceInterval? MidpointMaeCi { get; set; }
		/// <summary>Fraction of samples whose ground-truth bucket midpoint lies within [PredictedAgeMin, PredictedAgeMax].</summary>
		public double? AgeIntervalCoverage { get; set; }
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
		public ConfidenceInterval? DetectionRateCi { get; set; }
		public AttributeHeadMetrics Race { get; set; } = new() { Name = "race" };
		public AttributeHeadMetrics Gender { get; set; } = new() { Name = "gender" };
		public AttributeHeadMetrics Age { get; set; } = new() { Name = "age" };
	}

	public sealed class ClipGroupingMetrics
	{
		public string ClipName { get; init; } = string.Empty;
		public int TrueSubjects { get; set; }
		public int PredictedSubjects { get; set; }
		public int SampledFrames { get; set; }
		public double? WallTimeMs { get; set; }
		public string? CoverageSummary { get; set; }
		public int MatchedObservations { get; set; }
		/// <summary>Matched ground-truth observations that were dropped/unassigned by the clusterer (subjectId &lt;= 0, D-13).</summary>
		public int DroppedGtObservations { get; set; }
		/// <summary>Predicted subjects composed purely of unmatched false detections (0 matched GT observations, D-13).</summary>
		public int SpuriousPredictedSubjects { get; set; }
		/// <summary>Detections that matched no labelled ground-truth person (counted as an explicit error class).</summary>
		public int UnmatchedDetections { get; set; }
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
		public double? WallTimeMs { get; set; }
		public bool Passed => PredictedSubjects == ExpectedSubjects;
	}

	public sealed class GroupingEvalReport
	{
		public EvalProvenance? Provenance { get; set; }
		public string Dataset { get; init; } = string.Empty;
		public List<ClipGroupingMetrics> Clips { get; init; } = new();
		public List<VideoEdgeCaseResult> VideoEdgeCases { get; init; } = new();
		public AttributeEvalReport? SubjectAttributes { get; set; }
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
		public int TotalDroppedGtObservations => Clips.Sum(c => c.DroppedGtObservations);
		public int TotalSpuriousPredictedSubjects => Clips.Sum(c => c.SpuriousPredictedSubjects);
		public int TotalUnmatchedDetections => Clips.Sum(c => c.UnmatchedDetections);
		public double PredToTrueSubjectRatio => TotalTrueSubjects == 0 ? 1.0 : TotalPredictedSubjects / (double)TotalTrueSubjects;
		public int EdgeCasesPassed => VideoEdgeCases.Count(e => e.Passed);
	}

	public sealed class EvalRunConfiguration
	{
		public string Mode { get; init; } = "scan";
		public string DetectorModel { get; init; } = string.Empty;
		public string RecognitionModel { get; init; } = string.Empty;
		public string FairFaceTemplate { get; init; } = string.Empty;
		public float FairFaceZoom { get; init; }
		public float FairFaceOffsetX { get; init; }
		public float FairFaceOffsetY { get; init; }
		public float FairFaceVerticalStretch { get; init; } = 1.0f;
		public bool SkipAttributesOnLowQualityFaces { get; init; }
		public bool EnableSmallFaceTiling { get; init; }
		public float DetectionScoreThreshold { get; init; }
		public float MinFaceSizePx { get; init; }
		public int MaxAttrSamples { get; init; }
		public int SpeedReps { get; init; }
		public float QualityMinOverall { get; init; }
		public float QualityMinSharpness { get; init; }
		public float QualityMinLighting { get; init; }
		public float QualityMinPose { get; init; }
		public float QualityMinOcclusion { get; init; }
		public float QualityMinSize { get; init; }
	}

	public sealed class EvalProvenance
	{
		public string GitCommitFull { get; init; } = string.Empty;
		public string GitCommitShort { get; init; } = string.Empty;
		public bool IsDirtyTree { get; init; }
		public string TimestampUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
		public string CommandLine { get; init; } = string.Empty;
		public string CpuModel { get; init; } = string.Empty;
		public int LogicalProcessors { get; init; } = Environment.ProcessorCount;
		public string OperatingSystem { get; init; } = Environment.OSVersion.ToString();
		public string OnnxRuntimeVersion { get; init; } = string.Empty;
		public string SqliteVersion { get; init; } = string.Empty;
		public string DatasetRevision { get; init; } = string.Empty;
		public string SourceChecksumManifestSha256 { get; init; } = string.Empty;
		public Dictionary<string, string> ModelVersions { get; init; } = new(StringComparer.OrdinalIgnoreCase);
		public EvalRunConfiguration Configuration { get; init; } = new();
	}

	public sealed class SpeedEvalReport
	{
		public string ExecutionProvider { get; init; } = "CPUExecutionProvider";
		public string HardwareDescription { get; init; } = $"{Environment.ProcessorCount}-core {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}";
		public int WarmRepetitions { get; set; } = 1;
		public double DecodeMsMedian { get; set; }
		public double DecodeMsMin { get; set; }
		public double DecodeMsMax { get; set; }
		public double DetectionFps { get; set; }
		public double DetectionFpsMin { get; set; }
		public double DetectionFpsMax { get; set; }
		public double EmbeddingFps { get; set; }
		public double AttributeFps { get; set; }
		public double EndToEndFrameFps { get; set; }
		public double PeakWorkingSetMb { get; set; }
		public double PeakManagedHeapMb { get; set; }
	}

	public sealed class FullEvalReport
	{
		public string SchemaVersion { get; init; } = "1.3.1";
		public string RunLabel { get; init; } = string.Empty;
		public string GitCommit { get; init; } = string.Empty;
		public bool IsDirtyTree { get; init; }
		public string TimestampUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
		public string OperatingSystem { get; init; } = Environment.OSVersion.ToString();
		public EvalProvenance? Provenance { get; set; }
		public Dictionary<string, string> ModelVersions { get; init; } = new(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, string> DatasetChecksums { get; init; } = new(StringComparer.OrdinalIgnoreCase);
		public DetectionEvalReport Detection { get; set; } = new();
		public AttributeEvalReport AttributesFullFrame { get; set; } = new();
		public AttributeEvalReport AttributesAlignedCrop { get; set; } = new();
		public GroupingEvalReport Grouping { get; set; } = new();
		public SpeedEvalReport Speed { get; set; } = new();
	}

	public sealed record AccuracyFloorResult(bool Passed, IReadOnlyList<string> Failures, int CheckedCount);

	/// <summary>
	/// Strict accuracy-floor validator (EVL-R8): fails non-zero on ANY unknown/misspelled key or missing required key,
	/// and checks both minimum lower-bound floors and maximum upper-bound ceilings (ECE, negative-scene FP, pred/true ratio).
	/// </summary>
	public static class AccuracyFloorChecker
	{
		private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

		public static readonly IReadOnlySet<string> LowerBoundKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"detection_f1",
			"detection_recall",
			"race_accuracy",
			"race_selective_accuracy",
			"race_macro_f1",
			"race_coverage",
			"gender_accuracy",
			"gender_selective_accuracy",
			"gender_coverage",
			"age_bucket_accuracy",
			"age_adjacent_accuracy",
			"age_coverage",
			"grouping_bcubed_f1",
			"grouping_pairwise_f1",
			"grouping_pred_true_ratio_min",
			"edge_cases_passed"
		};

		public static readonly IReadOnlySet<string> UpperBoundKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"max_race_ece",
			"max_gender_ece",
			"max_age_ece",
			"max_negative_fp",
			"grouping_pred_true_ratio_max"
		};

		public static IReadOnlySet<string> AllRequiredKeys { get; } = new HashSet<string>(
			LowerBoundKeys.Concat(UpperBoundKeys),
			StringComparer.OrdinalIgnoreCase);

		public static AccuracyFloorResult EvaluateFile(FullEvalReport report, string floorFilePath)
		{
			var json = File.ReadAllText(floorFilePath);
			return EvaluateJson(report, json);
		}

		public static AccuracyFloorResult EvaluateJson(FullEvalReport report, string floorJson)
		{
			Dictionary<string, double>? floors;
			try
			{
				floors = JsonSerializer.Deserialize<Dictionary<string, double>>(floorJson, JsonOptions);
			}
			catch (JsonException ex)
			{
				return new AccuracyFloorResult(false, new[] { $"Invalid floor JSON: {ex.Message}" }, 0);
			}

			if (floors == null || floors.Count == 0)
			{
				return new AccuracyFloorResult(false, new[] { "Accuracy floor file is empty." }, 0);
			}

			var failures = new List<string>();
			foreach (var key in floors.Keys)
			{
				if (!AllRequiredKeys.Contains(key))
				{
					failures.Add($"Unknown floor key '{key}' (check spelling).");
				}
			}
			foreach (var required in AllRequiredKeys)
			{
				if (!floors.Keys.Any(k => string.Equals(k, required, StringComparison.OrdinalIgnoreCase)))
				{
					failures.Add($"Missing required floor key '{required}'.");
				}
			}
			if (failures.Count > 0)
			{
				return new AccuracyFloorResult(false, failures, floors.Count);
			}

			var actuals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
			{
				["detection_f1"] = report.Detection.Overall.F1,
				["detection_recall"] = report.Detection.Overall.Recall,
				["race_accuracy"] = report.AttributesFullFrame.Race.Top1Accuracy,
				["race_selective_accuracy"] = report.AttributesFullFrame.Race.SelectiveAccuracy,
				["race_macro_f1"] = report.AttributesFullFrame.Race.Top1MacroF1,
				["race_coverage"] = report.AttributesFullFrame.Race.Coverage,
				["gender_accuracy"] = report.AttributesFullFrame.Gender.Top1Accuracy,
				["gender_selective_accuracy"] = report.AttributesFullFrame.Gender.SelectiveAccuracy,
				["gender_coverage"] = report.AttributesFullFrame.Gender.Coverage,
				["age_bucket_accuracy"] = report.AttributesFullFrame.Age.Top1Accuracy,
				["age_adjacent_accuracy"] = report.AttributesFullFrame.Age.Top1AdjacentBucketAccuracy ?? 0.0,
				["age_coverage"] = report.AttributesFullFrame.Age.Coverage,
				["grouping_bcubed_f1"] = report.Grouping.MeanBCubedF1,
				["grouping_pairwise_f1"] = report.Grouping.MeanPairwiseF1,
				["grouping_pred_true_ratio_min"] = report.Grouping.PredToTrueSubjectRatio,
				["grouping_pred_true_ratio_max"] = report.Grouping.PredToTrueSubjectRatio,
				["edge_cases_passed"] = report.Grouping.EdgeCasesPassed,
				["max_race_ece"] = report.AttributesFullFrame.Race.ExpectedCalibrationError ?? double.PositiveInfinity,
				["max_gender_ece"] = report.AttributesFullFrame.Gender.ExpectedCalibrationError ?? double.PositiveInfinity,
				["max_age_ece"] = report.AttributesFullFrame.Age.ExpectedCalibrationError ?? double.PositiveInfinity,
				["max_negative_fp"] = report.Detection.NegativeFalsePositives
			};

			foreach (var (metric, bound) in floors)
			{
				var actual = actuals[metric];
				if (UpperBoundKeys.Contains(metric))
				{
					if (actual > bound)
					{
						failures.Add($"{metric}: actual {actual:F4} > ceiling {bound:F4}");
					}
				}
				else if (actual < bound)
				{
					failures.Add($"{metric}: actual {actual:F4} < floor {bound:F4}");
				}
			}

			return new AccuracyFloorResult(failures.Count == 0, failures, floors.Count);
		}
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

		/// <summary>Computes the two-sided Wilson score confidence interval for a binomial proportion (default 95%, z = 1.95996).</summary>
		public static ConfidenceInterval WilsonInterval(int successes, int total, double z = 1.959963984540054)
		{
			if (total <= 0) return new ConfidenceInterval(0.0, 1.0);
			int k = Math.Clamp(successes, 0, total);
			double n = total;
			double p = k / n;
			double z2 = z * z;
			double denom = 1.0 + z2 / n;
			double center = (p + z2 / (2.0 * n)) / denom;
			double half = (z * Math.Sqrt((p * (1.0 - p) + z2 / (4.0 * n)) / n)) / denom;
			return new ConfidenceInterval(Math.Clamp(center - half, 0.0, 1.0), Math.Clamp(center + half, 0.0, 1.0));
		}

		/// <summary>Computes a deterministic seeded percentile bootstrap confidence interval (default 95%, 1000 resamples).</summary>
		public static ConfidenceInterval BootstrapInterval<T>(
			IReadOnlyList<T> items,
			Func<IReadOnlyList<T>, double> statistic,
			int resamples = 1000,
			int seed = 20261207,
			double alpha = 0.05)
		{
			if (items.Count == 0 || resamples <= 0)
			{
				return new ConfidenceInterval(0.0, 0.0);
			}

			var rng = new Random(seed);
			var estimates = new double[resamples];
			var sample = new T[items.Count];
			for (int r = 0; r < resamples; r++)
			{
				for (int i = 0; i < items.Count; i++)
				{
					sample[i] = items[rng.Next(items.Count)];
				}
				estimates[r] = statistic(sample);
			}
			Array.Sort(estimates);
			int loIdx = Math.Clamp((int)Math.Floor((alpha * 0.5) * resamples), 0, resamples - 1);
			int hiIdx = Math.Clamp((int)Math.Ceiling((1.0 - alpha * 0.5) * resamples) - 1, 0, resamples - 1);
			return new ConfidenceInterval(estimates[loIdx], estimates[hiIdx]);
		}

		/// <summary>Computes the median of a non-empty sequence of numbers.</summary>
		public static double Median(IReadOnlyList<double> values)
		{
			if (values.Count == 0) return 0.0;
			var sorted = values.OrderBy(v => v).ToArray();
			int mid = sorted.Length / 2;
			return sorted.Length % 2 == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
		}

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
			bool computeAgeMetrics = false,
			int bootstrapResamples = 500)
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
			int qualityEligible = 0;
			int correctQualityEligibleTop1 = 0;
			int confident = 0;
			int correctConfident = 0;
			int adjacentCorrect = 0;
			int top1AdjacentCorrect = 0;
			double maeSum = 0;
			int maeCount = 0;
			int intervalTotal = 0;
			int intervalCovered = 0;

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

				bool hasPrediction = !string.IsNullOrWhiteSpace(s.Predicted) && !string.Equals(s.Predicted, "uncertain", StringComparison.OrdinalIgnoreCase);
				if (hasPrediction)
				{
					qualityEligible++;
					if (isTop1Correct) correctQualityEligibleTop1++;
				}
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

					if (s.PredictedAgeYears.HasValue || rawPredIdx >= 0)
					{
						double predYears = s.PredictedAgeYears ?? BucketToMidpointYears(s.Predicted);
						double gtYears = BucketToMidpointYears(gt);
						maeSum += Math.Abs(predYears - gtYears);
						maeCount++;
					}

					if (s.PredictedAgeMin.HasValue && s.PredictedAgeMax.HasValue)
					{
						double gtYears = BucketToMidpointYears(gt);
						intervalTotal++;
						if (gtYears >= s.PredictedAgeMin.Value && gtYears <= s.PredictedAgeMax.Value)
						{
							intervalCovered++;
						}
					}
				}
			}

			metrics.QualityEligibleCount = qualityEligible;
			metrics.QualityEligibleTop1Accuracy = qualityEligible == 0 ? 0.0 : correctQualityEligibleTop1 / (double)qualityEligible;
			metrics.QualityEligibleTop1AccuracyCi = qualityEligible == 0 ? null : WilsonInterval(correctQualityEligibleTop1, qualityEligible);
			metrics.ConfidentCount = confident;
			metrics.UncertainCount = samples.Count - confident;
			metrics.CoverageCi = WilsonInterval(confident, samples.Count);
			metrics.OverallAccuracy = correctAll / (double)samples.Count;
			metrics.Top1Accuracy = correctTop1 / (double)samples.Count;
			metrics.Top1AccuracyCi = WilsonInterval(correctTop1, samples.Count);
			metrics.SelectiveAccuracy = confident == 0 ? 0.0 : correctConfident / (double)confident;
			metrics.SelectiveAccuracyCi = confident == 0 ? null : WilsonInterval(correctConfident, confident);

			metrics.MacroF1 = ComputeMacroF1(metrics.ConfusionMatrix, classes);
			metrics.Top1MacroF1 = ComputeMacroF1(top1ConfMat, classes);
			if (bootstrapResamples > 0)
			{
				metrics.Top1MacroF1Ci = BootstrapInterval(samples, sub => ComputeTop1MacroF1FromSamples(sub, classes), bootstrapResamples);
			}

			foreach (var kvp in groupTotals.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
			{
				metrics.PerGroupAccuracy[kvp.Key] = kvp.Value.TotalConf == 0 ? 0.0 : kvp.Value.CorrectConf / (double)kvp.Value.TotalConf;
				metrics.Top1PerGroupAccuracy[kvp.Key] = kvp.Value.Total == 0 ? 0.0 : kvp.Value.CorrectTop1 / (double)kvp.Value.Total;
			}

			if (computeAgeMetrics)
			{
				metrics.AdjacentBucketAccuracy = confident == 0 ? 0.0 : adjacentCorrect / (double)confident;
				metrics.Top1AdjacentBucketAccuracy = samples.Count == 0 ? 0.0 : top1AdjacentCorrect / (double)samples.Count;
				metrics.QualityEligibleAdjacentBucketAccuracy = qualityEligible == 0 ? 0.0 : top1AdjacentCorrect / (double)qualityEligible;
				metrics.MidpointMaeYears = maeCount == 0 ? 0.0 : maeSum / maeCount;
				if (intervalTotal > 0)
				{
					metrics.AgeIntervalCoverage = intervalCovered / (double)intervalTotal;
				}
				var maeSamples = samples.Where(x => x.PredictedAgeYears.HasValue || BucketIndex(x.Predicted) >= 0).ToList();
				if (bootstrapResamples > 0 && maeSamples.Count > 0)
				{
					metrics.MidpointMaeCi = BootstrapInterval(maeSamples, sub =>
						sub.Average(x => Math.Abs((x.PredictedAgeYears ?? BucketToMidpointYears(x.Predicted)) - BucketToMidpointYears(x.GroundTruth))),
						bootstrapResamples);
				}
			}

			// Report ECE whenever the model emitted calibrated probabilities (NUM-R8);
			// quality-gated abstentions without a probability score are excluded rather than erasing ECE.
			var probSamples = samples.Where(s => s.Confidence.HasValue && double.IsFinite(s.Confidence.Value)).ToList();
			if (probSamples.Count > 0)
			{
				metrics.ExpectedCalibrationError = ComputeEce(probSamples, bins: 10);
				if (bootstrapResamples > 0)
				{
					metrics.EceCi = BootstrapInterval(probSamples, sub => ComputeEce(sub, bins: 10), bootstrapResamples);
				}
			}
			else
			{
				metrics.ExpectedCalibrationError = null;
				metrics.EceCi = null;
			}

			return metrics;
		}

		private static double ComputeTop1MacroF1FromSamples(IReadOnlyList<ClassificationSample> samples, IReadOnlyList<string> classes)
		{
			var matrix = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
			foreach (var cls in classes)
			{
				matrix[cls] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				foreach (var pred in classes) matrix[cls][pred] = 0;
			}
			foreach (var s in samples)
			{
				if (matrix.TryGetValue(s.GroundTruth, out var row) && !string.IsNullOrWhiteSpace(s.Predicted))
				{
					if (!row.ContainsKey(s.Predicted)) row[s.Predicted] = 0;
					row[s.Predicted]++;
				}
			}
			return ComputeMacroF1(matrix, classes);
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
			int counted = 0;

			foreach (var s in samples)
			{
				if (!s.Confidence.HasValue || !double.IsFinite(s.Confidence.Value)) continue;
				double conf = Math.Clamp(s.Confidence.Value, 0.0, 1.0);
				int b = Math.Min(bins - 1, (int)(conf * bins));
				bool correct = string.Equals(s.GroundTruth, s.Predicted, StringComparison.OrdinalIgnoreCase);
				binCount[b]++;
				binConf[b] += conf;
				binAcc[b] += correct ? 1.0 : 0.0;
				counted++;
			}

			if (counted == 0) return 0.0;
			double ece = 0.0;
			for (int b = 0; b < bins; b++)
			{
				if (binCount[b] == 0) continue;
				double avgConf = binConf[b] / binCount[b];
				double avgAcc = binAcc[b] / binCount[b];
				ece += (binCount[b] / (double)counted) * Math.Abs(avgAcc - avgConf);
			}
			return ece;
		}

		/// <summary>
		/// Computes pairwise P/R/F1, BCubed P/R/F1, over-split rate, over-merge rate, and records unmatched detections,
		/// dropped/unassigned ground-truth observations (D-13), and spurious predicted subjects (D-13).
		/// Unassigned GT observations (PredictedCluster &lt;= 0) are mapped to distinct negative singleton IDs so they
		/// never inflate precision/recall by collapsing into a fake shared cluster "0". Extra predicted subjects with
		/// zero matched GT observations penalize both BCubed and Pairwise precision so spurious subjects cannot score 100%.
		/// </summary>
		public static void ComputeClusteringMetrics(
			IReadOnlyList<(int PredictedCluster, string TruePerson)> assignments,
			int trueSubjectCount,
			int predictedSubjectCount,
			ClipGroupingMetrics target,
			int unmatchedDetections = 0,
			IReadOnlyList<int>? spuriousPredictedClusterObservationCounts = null)
		{
			target.TrueSubjects = trueSubjectCount;
			target.PredictedSubjects = predictedSubjectCount;
			target.MatchedObservations = assignments.Count;
			target.UnmatchedDetections = Math.Max(0, unmatchedDetections);
			target.DroppedGtObservations = 0;
			target.SpuriousPredictedSubjects = 0;

			if (assignments.Count == 0)
			{
				target.SpuriousPredictedSubjects = Math.Max(0, predictedSubjectCount);
				return;
			}

			// D-13: Never collapse dropped/unassigned observations (PredictedCluster <= 0) into one shared cluster "0".
			var normalized = new List<(int PredictedCluster, string TruePerson)>(assignments.Count);
			int droppedCount = 0;
			var matchedPositiveClusters = new HashSet<int>();
			foreach (var (predCluster, truePerson) in assignments)
			{
				if (predCluster <= 0)
				{
					droppedCount++;
					normalized.Add((-droppedCount, truePerson));
				}
				else
				{
					matchedPositiveClusters.Add(predCluster);
					normalized.Add((predCluster, truePerson));
				}
			}
			target.DroppedGtObservations = droppedCount;

			// D-13: Penalize extra predicted subjects composed purely of unmatched false detections.
			int spuriousSubjects = spuriousPredictedClusterObservationCounts?.Count
				?? Math.Max(0, predictedSubjectCount - matchedPositiveClusters.Count);
			target.SpuriousPredictedSubjects = Math.Max(0, spuriousSubjects);

			int spuriousItemCount = 0;
			long spuriousFpPairs = 0;
			if (spuriousPredictedClusterObservationCounts != null)
			{
				foreach (var count in spuriousPredictedClusterObservationCounts)
				{
					int k = Math.Max(1, count);
					spuriousItemCount += k;
					spuriousFpPairs += Math.Max(1L, (long)k * (k - 1) / 2);
				}
			}
			else if (target.SpuriousPredictedSubjects > 0)
			{
				spuriousItemCount = target.SpuriousPredictedSubjects;
				spuriousFpPairs = target.SpuriousPredictedSubjects;
			}

			long tp = 0, fp = spuriousFpPairs, fn = 0;
			for (int i = 0; i < normalized.Count; i++)
			{
				for (int j = i + 1; j < normalized.Count; j++)
				{
					bool samePred = normalized[i].PredictedCluster == normalized[j].PredictedCluster;
					bool sameTrue = string.Equals(normalized[i].TruePerson, normalized[j].TruePerson, StringComparison.OrdinalIgnoreCase);
					if (samePred && sameTrue) tp++;
					else if (samePred) fp++;
					else if (sameTrue) fn++;
				}
			}

			target.PairwisePrecision = tp + fp == 0 ? 1.0 : tp / (double)(tp + fp);
			target.PairwiseRecall = tp + fn == 0 ? 1.0 : tp / (double)(tp + fn);

			var byCluster = normalized.GroupBy(a => a.PredictedCluster).ToDictionary(g => g.Key, g => g.ToList());
			var byPerson = normalized.GroupBy(a => a.TruePerson, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

			double bcPrecSum = 0;
			double bcRecSum = 0;
			foreach (var item in normalized)
			{
				var clusterItems = byCluster[item.PredictedCluster];
				var personItems = byPerson[item.TruePerson];
				int sameInCluster = clusterItems.Count(x => string.Equals(x.TruePerson, item.TruePerson, StringComparison.OrdinalIgnoreCase));
				// Dropped/unassigned GT observations received no predicted subject -> BCubed precision for those is 0.
				bcPrecSum += item.PredictedCluster < 0 ? 0.0 : sameInCluster / (double)clusterItems.Count;
				bcRecSum += sameInCluster / (double)personItems.Count;
			}

			// Spurious predicted clusters contribute 0 precision across their spuriousItemCount detections.
			target.BCubedPrecision = bcPrecSum / (normalized.Count + spuriousItemCount);
			target.BCubedRecall = bcRecSum / normalized.Count;

			int splitIdentities = byPerson.Values.Count(items => items.Select(x => x.PredictedCluster).Distinct().Count() > 1);
			target.OverSplitRate = byPerson.Count == 0 ? 0.0 : splitIdentities / (double)byPerson.Count;

			var positiveClusters = byCluster.Where(kv => kv.Key > 0).ToList();
			int mergedClusters = positiveClusters.Count(kv => kv.Value.Select(x => x.TruePerson).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);
			target.OverMergeRate = positiveClusters.Count == 0 ? 0.0 : mergedClusters / (double)positiveClusters.Count;
		}
	}
}
