using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Configuration controlling which facial analysis modules participate in an automated playlist scan.
	/// </summary>
	public sealed record FaceScanOptions(
		bool EstimateAgeGender = false,
		bool EstimateRace = false,
		int MaxFramesPerVideo = Constants.FaceScanDefaultMaxFramesPerVideo,
		bool ForceRescan = false,
		bool LinkAcrossVideos = false)
	{
		/// <summary>
		/// Canonical module fingerprint folded into <see cref="FaceScanMetadata.ScanHashKey"/> so changing
		/// the enabled modules automatically invalidates cached scans that lack the newly enabled classifiers.
		/// </summary>
		public string ModulesSignature
		{
			get
			{
				var parts = new List<string>(4) { "det", "rec" };
				if (EstimateAgeGender) parts.Add("age_gender");
				if (EstimateRace) parts.Add("race");
				return string.Join("+", parts);
			}
		}

		public string DescribeEnabledModules()
		{
			var parts = new List<string>(4) { "detection", "recognition" };
			if (EstimateAgeGender) parts.Add("age/gender");
			if (EstimateRace) parts.Add("race/ethnicity");
			return string.Join(" + ", parts);
		}
	}

	/// <summary>
	/// Computes deterministic face-scan cache hashes and reads/writes indexable, searchable unique-subject
	/// metadata tags on <see cref="VideoFileInfo.Metadata"/>.
	/// </summary>
	public static class FaceScanMetadata
	{
		public const int ScannerVersion = 1;
		public const string KeyPrefix = "face_";
		public const string ScanHashKey = "face_scan_hash";
		public const string ScanModulesKey = "face_scan_modules";
		public const string ScanUtcKey = "face_scan_utc";
		public const string ScanFramesKey = "face_scan_frames";
		public const string SubjectsCountKey = "face_subjects_count";
		public const string SubjectsSummaryKey = "face_subjects_summary";
		public const string AgesKey = "face_ages";
		public const string GendersKey = "face_genders";
		public const string RacesKey = "face_races";
		public const string SubjectKeyPrefix = "face_subject_";

		public static bool IsFaceMetadataKey(string key) =>
			!string.IsNullOrEmpty(key) && key.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase);

		/// <summary>
		/// Computes the file identity hash matching <see cref="MediaScanner"/> (full path + byte size + UTC write ticks).
		/// </summary>
		public static string ComputeFileIdentityHash(string fullPath, long fileSize, DateTime lastModifiedUtc) =>
			MediaScanner.ComputeQuickHash(fullPath, fileSize, lastModifiedUtc.ToUniversalTime());

		/// <summary>
		/// Computes the deterministic SHA-256 scan signature for a specific file state and enabled module set.
		/// </summary>
		public static string ComputeScanHash(string fileIdentityHash, FaceScanOptions options)
		{
			ArgumentNullException.ThrowIfNull(options);
			var payload = $"v{ScannerVersion}|{fileIdentityHash ?? string.Empty}|{options.ModulesSignature}";
			return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
		}

		/// <summary>
		/// Returns true when the video must be scanned (no saved hash, file modified, enabled modules changed,
		/// or <see cref="FaceScanOptions.ForceRescan"/> is set). Returns false when the saved hash matches and
		/// re-scanning can be skipped safely.
		/// </summary>
		public static bool NeedsScan(
			IReadOnlyDictionary<string, string>? metadata,
			string fileIdentityHash,
			FaceScanOptions options)
		{
			ArgumentNullException.ThrowIfNull(options);
			if (options.ForceRescan) return true;
			if (metadata == null || string.IsNullOrWhiteSpace(fileIdentityHash)) return true;
			if (!TryGetValueIgnoreCase(metadata, ScanHashKey, out var savedHash) || string.IsNullOrWhiteSpace(savedHash))
			{
				return true;
			}

			var expected = ComputeScanHash(fileIdentityHash, options);
			return !string.Equals(savedHash.Trim(), expected, StringComparison.OrdinalIgnoreCase);
		}

		public static void RemoveFaceTags(IDictionary<string, string> metadata)
		{
			ArgumentNullException.ThrowIfNull(metadata);
			var toRemove = metadata.Keys.Where(IsFaceMetadataKey).ToList();
			foreach (var key in toRemove)
			{
				metadata.Remove(key);
			}
		}

		public static void CopyFaceTags(
			IReadOnlyDictionary<string, string> source,
			IDictionary<string, string> destination)
		{
			ArgumentNullException.ThrowIfNull(source);
			ArgumentNullException.ThrowIfNull(destination);
			RemoveFaceTags(destination);
			foreach (var kvp in source)
			{
				if (IsFaceMetadataKey(kvp.Key))
				{
					destination[kvp.Key] = kvp.Value;
				}
			}
		}

		/// <summary>
		/// Merges container metadata from <paramref name="existing"/> and <paramref name="incoming"/> while
		/// keeping face-scan tags intact (preferring <paramref name="incoming"/>'s face tags when it carries
		/// a <see cref="ScanHashKey"/>, otherwise preserving <paramref name="existing"/>'s face tags).
		/// </summary>
		public static Dictionary<string, string> MergeMetadataPreservingFaceTags(
			IReadOnlyDictionary<string, string>? existing,
			IReadOnlyDictionary<string, string>? incoming)
		{
			var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			if (existing != null)
			{
				foreach (var kvp in existing)
				{
					if (!IsFaceMetadataKey(kvp.Key))
					{
						merged[kvp.Key] = kvp.Value;
					}
				}
			}

			if (incoming != null)
			{
				foreach (var kvp in incoming)
				{
					if (!IsFaceMetadataKey(kvp.Key))
					{
						merged[kvp.Key] = kvp.Value;
					}
				}
			}

			var incomingHasFaceScan = incoming != null &&
				TryGetValueIgnoreCase(incoming, ScanHashKey, out var incomingHash) &&
				!string.IsNullOrWhiteSpace(incomingHash);
			var faceSource = incomingHasFaceScan ? incoming : existing;

			if (faceSource != null)
			{
				foreach (var kvp in faceSource)
				{
					if (IsFaceMetadataKey(kvp.Key))
					{
						merged[kvp.Key] = kvp.Value;
					}
				}
			}

			return merged;
		}

		/// <summary>
		/// Writes all indexable unique-subject tags and the saved <see cref="ScanHashKey"/> onto
		/// <paramref name="metadata"/>, replacing any prior <c>face_*</c> tags while preserving container tags.
		/// </summary>
		public static void ApplyScanResult(
			IDictionary<string, string> metadata,
			string fileIdentityHash,
			FaceScanOptions options,
			VideoFaceScanResult result,
			DateTime? scannedUtc = null)
		{
			ArgumentNullException.ThrowIfNull(metadata);
			ArgumentNullException.ThrowIfNull(options);
			ArgumentNullException.ThrowIfNull(result);

			RemoveFaceTags(metadata);

			var scanHash = ComputeScanHash(fileIdentityHash, options);
			var subjects = result.Subjects ?? Array.Empty<ClassifiedFaceSubject>();

			metadata[ScanHashKey] = scanHash;
			metadata[ScanModulesKey] = options.ModulesSignature;
			metadata[ScanUtcKey] = (scannedUtc ?? DateTime.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
			metadata[ScanFramesKey] = result.SampledFrameCount.ToString(CultureInfo.InvariantCulture);
			metadata[SubjectsCountKey] = subjects.Count.ToString(CultureInfo.InvariantCulture);
			metadata[SubjectsSummaryKey] = FormatSubjectsSummary(subjects);

			var ages = subjects
				.Where(s => s.EstimatedAge.HasValue)
				.Select(s => s.EstimatedAge!.Value.ToString(CultureInfo.InvariantCulture))
				.Distinct(StringComparer.Ordinal)
				.ToList();
			if (ages.Count > 0)
			{
				metadata[AgesKey] = string.Join(", ", ages);
			}

			var genders = subjects
				.Where(s => !string.IsNullOrWhiteSpace(s.Gender))
				.Select(s => s.Gender!)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
			if (genders.Count > 0)
			{
				metadata[GendersKey] = string.Join(", ", genders);
			}

			var races = subjects
				.Where(s => !string.IsNullOrWhiteSpace(s.Race))
				.Select(s => s.Race!)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
			if (races.Count > 0)
			{
				metadata[RacesKey] = string.Join(", ", races);
			}

			foreach (var subject in subjects)
			{
				metadata[$"{SubjectKeyPrefix}{subject.SubjectId}"] = FormatSubjectEntry(subject);
			}
		}

		public static string FormatSubjectsSummary(IReadOnlyList<ClassifiedFaceSubject> subjects)
		{
			if (subjects == null || subjects.Count == 0)
			{
				return "None";
			}

			var entries = new List<string>(subjects.Count);
			foreach (var s in subjects)
			{
				var attrs = new List<string>(4);
				if (s.EstimatedAge.HasValue) attrs.Add($"Age {s.EstimatedAge.Value}");
				if (!string.IsNullOrWhiteSpace(s.Gender)) attrs.Add(s.Gender!);
				if (!string.IsNullOrWhiteSpace(s.Race)) attrs.Add(s.Race!);
				if (attrs.Count == 0)
				{
					attrs.Add(s.AppearanceCount == 1 ? "1 frame" : $"{s.AppearanceCount} frames");
				}
				entries.Add($"{s.EffectiveName} ({string.Join(", ", attrs)})");
			}

			return string.Join("; ", entries);
		}

		public static string FormatSubjectEntry(ClassifiedFaceSubject subject)
		{
			var parts = new List<string>(6) { subject.EffectiveName };
			if (subject.EstimatedAge.HasValue)
			{
				var ageText = subject.AgeMin.HasValue && subject.AgeMax.HasValue && subject.AgeMin.Value != subject.AgeMax.Value
					? $"Age: {subject.EstimatedAge.Value} ({subject.AgeMin.Value}-{subject.AgeMax.Value})"
					: $"Age: {subject.EstimatedAge.Value}";
				parts.Add(ageText);
			}
			if (!string.IsNullOrWhiteSpace(subject.Gender))
			{
				parts.Add($"Gender: {subject.Gender}");
			}
			if (!string.IsNullOrWhiteSpace(subject.Race))
			{
				parts.Add($"Race: {subject.Race}");
			}
			parts.Add($"Frames: {subject.AppearanceCount}");
			parts.Add($"Seen: {VideoFileInfo.FormatTime(subject.FirstSeenMs)}-{VideoFileInfo.FormatTime(subject.LastSeenMs)}");
			return string.Join(" | ", parts);
		}

		public static string GetScanHash(VideoFileInfo file) =>
			TryGetValueIgnoreCase(file.Metadata, ScanHashKey, out var value) ? value : string.Empty;

		/// <summary>Returns the count of unique human subjects, or -1 if the file has not been scanned.</summary>
		public static int GetSubjectCount(VideoFileInfo file)
		{
			if (TryGetValueIgnoreCase(file.Metadata, SubjectsCountKey, out var raw) &&
				int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
			{
				return Math.Max(0, count);
			}
			return -1;
		}

		public static string GetSubjectsDisplay(VideoFileInfo file)
		{
			var count = GetSubjectCount(file);
			if (count < 0)
			{
				return string.Empty;
			}

			if (count == 0)
			{
				return "0 subjects";
			}

			var summary = TryGetValueIgnoreCase(file.Metadata, SubjectsSummaryKey, out var s) ? s : string.Empty;
			var prefix = count == 1 ? "1 subject" : $"{count} subjects";
			return string.IsNullOrWhiteSpace(summary) ? prefix : $"{prefix}: {summary}";
		}

		public static string GetSearchableSubjectsText(VideoFileInfo file)
		{
			if (file.Metadata.Count == 0)
			{
				return string.Empty;
			}

			var parts = new List<string>();
			foreach (var kvp in file.Metadata)
			{
				if (!IsFaceMetadataKey(kvp.Key)) continue;
				if (kvp.Key.Equals(ScanHashKey, StringComparison.OrdinalIgnoreCase) ||
					kvp.Key.Equals(ScanUtcKey, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				parts.Add(kvp.Value);
			}

			return parts.Count == 0 ? string.Empty : string.Join("; ", parts);
		}

		public static bool MatchesAgeFilter(VideoFileInfo file, string term)
		{
			if (string.IsNullOrWhiteSpace(term)) return true;
			var trimmed = term.Trim();
			var ages = ExtractSubjectAges(file);

			if (TryParseAgePredicate(trimmed, out var predicate))
			{
				return ages.Any(predicate);
			}

			if (TryGetValueIgnoreCase(file.Metadata, AgesKey, out var agesText) &&
				agesText.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}

			return false;
		}

		public static bool MatchesGenderFilter(VideoFileInfo file, string term)
		{
			if (string.IsNullOrWhiteSpace(term)) return true;
			if (!TryGetValueIgnoreCase(file.Metadata, GendersKey, out var gendersText) ||
				string.IsNullOrWhiteSpace(gendersText))
			{
				return false;
			}

			var target = term.Trim().ToLowerInvariant() switch
			{
				"f" => "female",
				"m" => "male",
				var other => other
			};

			foreach (var token in gendersText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				if (string.Equals(token, target, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}

			return false;
		}

		public static bool MatchesRaceFilter(VideoFileInfo file, string term)
		{
			if (string.IsNullOrWhiteSpace(term)) return true;
			var trimmed = term.Trim();
			if (TryGetValueIgnoreCase(file.Metadata, RacesKey, out var racesText) &&
				racesText.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}

			return false;
		}

		private static List<int> ExtractSubjectAges(VideoFileInfo file)
		{
			var result = new List<int>();
			if (TryGetValueIgnoreCase(file.Metadata, AgesKey, out var agesText) && !string.IsNullOrWhiteSpace(agesText))
			{
				foreach (var token in agesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
				{
					if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var age))
					{
						result.Add(age);
					}
				}
			}
			return result;
		}

		private static bool TryParseAgePredicate(string trimmed, out Func<int, bool> predicate)
		{
			predicate = null!;
			if (trimmed.StartsWith(">=", StringComparison.Ordinal) &&
				int.TryParse(trimmed[2..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var gte))
			{
				predicate = a => a >= gte;
				return true;
			}
			if (trimmed.StartsWith("<=", StringComparison.Ordinal) &&
				int.TryParse(trimmed[2..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lte))
			{
				predicate = a => a <= lte;
				return true;
			}
			if (trimmed.StartsWith('>') &&
				int.TryParse(trimmed[1..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var gt))
			{
				predicate = a => a > gt;
				return true;
			}
			if (trimmed.StartsWith('<') &&
				int.TryParse(trimmed[1..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lt))
			{
				predicate = a => a < lt;
				return true;
			}

			var dash = trimmed.IndexOf('-', 1);
			if (dash > 0 && dash < trimmed.Length - 1 &&
				int.TryParse(trimmed[..dash].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var low) &&
				int.TryParse(trimmed[(dash + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var high))
			{
				int min = Math.Min(low, high);
				int max = Math.Max(low, high);
				predicate = a => a >= min && a <= max;
				return true;
			}

			if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact))
			{
				predicate = a => a == exact;
				return true;
			}

			return false;
		}

		private static bool TryGetValueIgnoreCase(IReadOnlyDictionary<string, string> dictionary, string key, out string value)
		{
			if (dictionary.TryGetValue(key, out value!))
			{
				return true;
			}

			foreach (var kvp in dictionary)
			{
				if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
				{
					value = kvp.Value;
					return true;
				}
			}

			value = string.Empty;
			return false;
		}
	}
}
