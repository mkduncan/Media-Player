using System;
using System.Collections.Generic;
using System.Linq;
using MediaPlayer.Resources;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Immutable, versioned label set tied to a specific pinned ONNX attribute model file and SHA-256 prefix,
	/// replacing hard-coded label arrays and folded into <see cref="FaceScanMetadata.ComputeScanHash"/> so label
	/// or model updates automatically invalidate stale cached scans.
	/// </summary>
	public sealed class FaceModelLabelSet
	{
		public const string CurrentSchemaVersion = "labels-v2";
		public const string UncertainLabel = "uncertain";

		public string Version { get; init; } = CurrentSchemaVersion;
		public string ModelFileName { get; init; } = string.Empty;
		public string ModelSha256Prefix { get; init; } = string.Empty;
		public IReadOnlyList<string> GenderLabels { get; init; } = Array.Empty<string>();
		public IReadOnlyList<string> RaceLabels { get; init; } = Array.Empty<string>();
		public IReadOnlyList<string> AgeBuckets { get; init; } = Array.Empty<string>();
		public IReadOnlyList<float> AgeBucketMidpoints { get; init; } = Array.Empty<float>();
		public IReadOnlyList<(int Low, int High)> AgeBucketBounds { get; init; } = Array.Empty<(int Low, int High)>();

		/// <summary>Canonical InsightFace <c>genderage.onnx</c> gender head labels ([0]=Female, [1]=Male).</summary>
		public static FaceModelLabelSet InsightFaceGenderAge { get; } = new()
		{
			Version = CurrentSchemaVersion,
			ModelFileName = FaceOnnxModelManager.BuffaloGenderAgeFileName,
			ModelSha256Prefix = GetShaPrefix(FaceOnnxModelManager.BuffaloGenderAgeFileName),
			GenderLabels = new[] { "Female", "Male" },
			RaceLabels = Array.Empty<string>(),
			AgeBuckets = new[] { "0-2", "3-9", "10-19", "20-29", "30-39", "40-49", "50-59", "60-69", "70+" },
			AgeBucketMidpoints = new[] { 1.0f, 6.0f, 14.5f, 24.5f, 34.5f, 44.5f, 54.5f, 64.5f, 76.0f },
			AgeBucketBounds = new (int, int)[]
			{
				(0, 2), (3, 9), (10, 19), (20, 29), (30, 39), (40, 49), (50, 59), (60, 69), (70, 85)
			}
		};

		/// <summary>Canonical FairFace (<c>fairface_ethnicity.onnx</c>) 3-head label set (race [7], gender [2], age [9]).</summary>
		public static FaceModelLabelSet FairFace { get; } = new()
		{
			Version = CurrentSchemaVersion,
			ModelFileName = FaceOnnxModelManager.FairFaceEthnicityFileName,
			ModelSha256Prefix = GetShaPrefix(FaceOnnxModelManager.FairFaceEthnicityFileName),
			GenderLabels = new[] { "Female", "Male" },
			RaceLabels = new[]
			{
				"White",
				"Black",
				"Latino/Hispanic",
				"East Asian",
				"Southeast Asian",
				"Indian",
				"Middle Eastern"
			},
			AgeBuckets = new[] { "0-2", "3-9", "10-19", "20-29", "30-39", "40-49", "50-59", "60-69", "70+" },
			AgeBucketMidpoints = new[] { 1.0f, 6.0f, 14.5f, 24.5f, 34.5f, 44.5f, 54.5f, 64.5f, 76.0f },
			AgeBucketBounds = new (int, int)[]
			{
				(0, 2), (3, 9), (10, 19), (20, 29), (30, 39), (40, 49), (50, 59), (60, 69), (70, 85)
			}
		};

		/// <summary>Looks up the versioned label set bound to a model file name.</summary>
		public static FaceModelLabelSet ForModel(string modelFileName)
		{
			if (string.Equals(modelFileName, FaceOnnxModelManager.BuffaloGenderAgeFileName, StringComparison.OrdinalIgnoreCase))
			{
				return InsightFaceGenderAge;
			}

			return FairFace;
		}

		/// <summary>Deterministic model + label-set version signature folded into <see cref="FaceScanMetadata.ScanHashKey"/>.</summary>
		public static string BuildVersionSignature(
			bool includeAgeGender,
			bool includeRace,
			string? detectorFileName = null,
			string? recognitionFileName = null)
		{
			var detName = string.IsNullOrWhiteSpace(detectorFileName)
				? FaceOnnxModelManager.YuNetFileName
				: detectorFileName;
			var recName = string.IsNullOrWhiteSpace(recognitionFileName)
				? FaceOnnxModelManager.SFaceRecognitionFileName
				: recognitionFileName;
			var parts = new List<string>(5)
			{
				CurrentSchemaVersion,
				$"det={detName}:{GetShaPrefix(detName)}",
				$"rec={recName}:{GetShaPrefix(recName)}"
			};
			if (includeAgeGender)
			{
				parts.Add($"ga={InsightFaceGenderAge.ModelFileName}:{InsightFaceGenderAge.ModelSha256Prefix}");
				parts.Add($"ff={FairFace.ModelFileName}:{FairFace.ModelSha256Prefix}");
			}
			else if (includeRace)
			{
				parts.Add($"ff={FairFace.ModelFileName}:{FairFace.ModelSha256Prefix}");
			}

			return string.Join("|", parts);
		}

		/// <summary>Normalizes legacy and variant race/ethnicity spellings to the canonical label (or <c>uncertain</c>).</summary>
		public static string NormalizeRaceLabel(string? raw)
		{
			if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
			var trimmed = raw.Trim();
			return trimmed.ToLowerInvariant().Replace('_', ' ').Replace('-', ' ') switch
			{
				"uncertain" or "unknown" => UncertainLabel,
				"white" => "White",
				"black" => "Black",
				"latino" or "hispanic" or "latino hispanic" or "latino/hispanic" => "Latino/Hispanic",
				"east asian" => "East Asian",
				"se asian" or "southeast asian" or "south east asian" => "Southeast Asian",
				"indian" => "Indian",
				"middle eastern" => "Middle Eastern",
				_ => trimmed
			};
		}

		/// <summary>Normalizes gender search terms and aliases.</summary>
		public static string NormalizeGenderLabel(string? raw)
		{
			if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
			var trimmed = raw.Trim();
			return trimmed.ToLowerInvariant() switch
			{
				"f" or "female" or "woman" => "Female",
				"m" or "male" or "man" => "Male",
				"uncertain" or "unknown" => UncertainLabel,
				_ => trimmed
			};
		}

		/// <summary>
		/// Returns true when a stored race tag (canonical or legacy v1.0/v1.1 spelling like <c>SE Asian</c>)
		/// matches a user search term (also accepting <c>SE Asian</c>, <c>Southeast Asian</c>, <c>Latino/Hispanic</c>,
		/// <c>Latino_Hispanic</c>, <c>Latino</c>, <c>Hispanic</c>, etc.).
		/// </summary>
		public static bool RaceMatchesQuery(string storedLabel, string queryTerm)
		{
			if (string.IsNullOrWhiteSpace(storedLabel) || string.IsNullOrWhiteSpace(queryTerm))
			{
				return false;
			}

			var normStored = NormalizeRaceLabel(storedLabel);
			var normQuery = NormalizeRaceLabel(queryTerm);

			if (string.Equals(normStored, normQuery, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}

			// Allow substring matching (e.g. "Asian" matches "East Asian" and "Southeast Asian",
			// "Latino" or "Hispanic" matches "Latino/Hispanic") while keeping "uncertain" distinct.
			if (string.Equals(normStored, UncertainLabel, StringComparison.OrdinalIgnoreCase) ||
				string.Equals(normQuery, UncertainLabel, StringComparison.OrdinalIgnoreCase))
			{
				return string.Equals(normStored, normQuery, StringComparison.OrdinalIgnoreCase);
			}

			return normStored.Contains(queryTerm.Trim(), StringComparison.OrdinalIgnoreCase) ||
				storedLabel.Contains(queryTerm.Trim(), StringComparison.OrdinalIgnoreCase);
		}

		public static bool IsUncertain(string? label) =>
			string.Equals(label?.Trim(), UncertainLabel, StringComparison.OrdinalIgnoreCase);

		/// <summary>Translates a canonical stored face attribute label for UI display without changing stored values.</summary>
		public static string LocalizeLabel(string? canonicalLabel)
		{
			if (string.IsNullOrWhiteSpace(canonicalLabel))
			{
				return canonicalLabel ?? string.Empty;
			}

			var trimmed = canonicalLabel.Trim();
			return trimmed.ToLowerInvariant().Replace('_', ' ').Replace('-', ' ') switch
			{
				"uncertain" or "unknown" => UiStrings.Get("FaceLabel_Uncertain"),
				"female" => UiStrings.Get("FaceLabel_Female"),
				"male" => UiStrings.Get("FaceLabel_Male"),
				"white" => UiStrings.Get("FaceLabel_White"),
				"black" => UiStrings.Get("FaceLabel_Black"),
				"latino/hispanic" or "latino hispanic" => UiStrings.Get("FaceLabel_LatinoHispanic"),
				"east asian" => UiStrings.Get("FaceLabel_EastAsian"),
				"southeast asian" or "se asian" or "south east asian" => UiStrings.Get("FaceLabel_SoutheastAsian"),
				"indian" => UiStrings.Get("FaceLabel_Indian"),
				"middle eastern" => UiStrings.Get("FaceLabel_MiddleEastern"),
				_ => canonicalLabel
			};
		}

		private static string GetShaPrefix(string modelFileName)
		{
			if (FaceOnnxModelManager.ExpectedSha256.TryGetValue(modelFileName, out var sha) && sha.Length >= 8)
			{
				return sha[..8];
			}

			return "unknown";
		}
	}
}
