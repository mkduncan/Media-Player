using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MediaPlayer.Resources;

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
		bool LinkAcrossVideos = false,
		string? DetectorModelName = null,
		string? RecognitionModelName = null)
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
			var parts = new List<string>(4)
			{
				UiStrings.Get("Face_ModuleDetection"),
				UiStrings.Get("Face_ModuleRecognition")
			};
			if (EstimateAgeGender) parts.Add(UiStrings.Get("Face_ModuleAgeGender"));
			if (EstimateRace) parts.Add(UiStrings.Get("Face_ModuleRace"));
			return string.Join(" + ", parts);
		}
	}

	/// <summary>
	/// Computes deterministic face-scan cache hashes and reads/writes indexable, searchable unique-subject
	/// metadata tags on <see cref="VideoFileInfo.Metadata"/>.
	/// </summary>
	public static class FaceScanMetadata
	{
		public const int ScannerVersion = 3;
		public const string KeyPrefix = "face_";
		public const string ScanHashKey = "face_scan_hash";
		public const string ScanModulesKey = "face_scan_modules";
		public const string LabelSetVersionKey = "face_label_set_version";
		public const string ScanUtcKey = "face_scan_utc";
		public const string ScanFramesKey = "face_scan_frames";
		public const string ScanCoverageKey = "face_scan_coverage";
		public const string SubjectsCountKey = "face_subjects_count";
		public const string SubjectsSummaryKey = "face_subjects_summary";
		public const string AgesKey = "face_ages";
		public const string AgeRangesKey = "face_age_ranges";
		public const string GendersKey = "face_genders";
		public const string RacesKey = "face_races";
		public const string UncertainKey = "face_uncertain";
		public const string SubjectKeyPrefix = "face_subject_";

		public static bool IsFaceMetadataKey(string key) =>
			!string.IsNullOrEmpty(key) && key.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase);

		/// <summary>Number of bytes sampled at start, middle, and end of a file for fast partial content hashing.</summary>
		public const int PartialHashChunkBytes = 64 * 1024;

		/// <summary>
		/// Computes a fast partial content SHA-256 hash over file byte length plus the first, middle, and last
		/// 64 KB chunks (or the entire file if smaller than 192 KB). Path- and timestamp-independent so moving
		/// or touching a video never forces a re-scan while content edits invalidate immediately.
		/// </summary>
		public static string ComputePartialContentHash(string filePath)
		{
			using var fs = new FileStream(
				filePath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: PartialHashChunkBytes,
				useAsync: false);
			return ComputePartialContentHash(fs);
		}

		/// <summary>Computes the partial content SHA-256 hash over a seekable stream.</summary>
		public static string ComputePartialContentHash(Stream stream)
		{
			ArgumentNullException.ThrowIfNull(stream);
			long length = stream.Length;
			using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

			Span<byte> lengthBytes = stackalloc byte[sizeof(long)];
			System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, length);
			hasher.AppendData(lengthBytes);

			var buffer = new byte[PartialHashChunkBytes];
			if (length <= PartialHashChunkBytes * 3L)
			{
				stream.Seek(0, SeekOrigin.Begin);
				int read;
				while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
				{
					hasher.AppendData(buffer, 0, read);
				}
			}
			else
			{
				// First 64 KB
				AppendChunk(stream, hasher, 0, buffer);
				// Middle 64 KB
				long midOffset = (length - PartialHashChunkBytes) / 2;
				AppendChunk(stream, hasher, midOffset, buffer);
				// Last 64 KB
				long tailOffset = length - PartialHashChunkBytes;
				AppendChunk(stream, hasher, tailOffset, buffer);
			}

			return Convert.ToHexStringLower(hasher.GetHashAndReset());
		}

		private static void AppendChunk(Stream stream, IncrementalHash hasher, long offset, byte[] buffer)
		{
			stream.Seek(offset, SeekOrigin.Begin);
			int remaining = buffer.Length;
			int totalRead = 0;
			while (remaining > 0)
			{
				int read = stream.Read(buffer, totalRead, remaining);
				if (read <= 0) break;
				totalRead += read;
				remaining -= read;
			}
			if (totalRead > 0)
			{
				hasher.AppendData(buffer, 0, totalRead);
			}
		}

		/// <summary>
		/// Fallback identity hash (full path + byte size + UTC write ticks) used when a file stream cannot be
		/// sampled (for example in synthetic unit tests without a backing file).
		/// </summary>
		public static string ComputeFileIdentityHash(string fullPath, long fileSize, DateTime lastModifiedUtc) =>
			MediaScanner.ComputeQuickHash(fullPath, fileSize, lastModifiedUtc.ToUniversalTime());

		/// <summary>
		/// Computes the deterministic SHA-256 scan signature for a specific file state, enabled module set,
		/// and pinned model + label-set versions.
		/// </summary>
		public static string ComputeScanHash(string fileIdentityHash, FaceScanOptions options)
		{
			ArgumentNullException.ThrowIfNull(options);
			var versionSig = FaceModelLabelSet.BuildVersionSignature(
				options.EstimateAgeGender,
				options.EstimateRace,
				options.DetectorModelName,
				options.RecognitionModelName);
			var payload = $"v{ScannerVersion}|{fileIdentityHash ?? string.Empty}|{options.ModulesSignature}|{versionSig}";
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
		/// <summary>Sanitizes a user-supplied display name by removing control characters and collapsing whitespace.</summary>
		public static string SanitizeDisplayName(string? name)
		{
			if (string.IsNullOrWhiteSpace(name)) return string.Empty;
			var sb = new StringBuilder(name.Length);
			bool prevSpace = false;
			foreach (var ch in name.Trim())
			{
				if (char.IsControl(ch))
				{
					if (!prevSpace)
					{
						sb.Append(' ');
						prevSpace = true;
					}
					continue;
				}
				if (char.IsWhiteSpace(ch))
				{
					if (!prevSpace)
					{
						sb.Append(' ');
						prevSpace = true;
					}
					continue;
				}
				sb.Append(ch);
				prevSpace = false;
			}
			return sb.ToString().Trim();
		}

		/// <summary>
		/// Rebuilds derived display and search metadata tags for a video strictly from its structured
		/// <see cref="VideoFaceSubjectRecord"/> rows, avoiding fragile delimiter splitting of user-edited names.
		/// Deduplicates canonical subject keys when multiple local subjects were merged.
		/// </summary>
		public static Dictionary<string, string> RebuildMetadataFromStructuredRecords(
			IReadOnlyDictionary<string, string>? existingMetadata,
			IReadOnlyList<VideoFaceSubjectRecord> records)
		{
			var updated = existingMetadata != null
				? new Dictionary<string, string>(existingMetadata, StringComparer.OrdinalIgnoreCase)
				: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			if (records == null || records.Count == 0)
			{
				return updated;
			}

			// Preserve non-subject scan header tags (hash, modules, label set version, scan utc, frames, coverage).
			var preservedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var headerKey in new[] { ScanHashKey, ScanModulesKey, LabelSetVersionKey, ScanUtcKey, ScanFramesKey, ScanCoverageKey })
			{
				if (TryGetValueIgnoreCase(updated, headerKey, out var value))
				{
					preservedHeaders[headerKey] = value;
				}
			}

			// Deduplicate records that point to the same canonical SubjectKey (e.g. after user merge).
			var grouped = new List<ClassifiedFaceSubject>();
			var seenCanonical = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var rec in records.OrderBy(r => r.LocalSubjectId))
			{
				var key = string.IsNullOrWhiteSpace(rec.SubjectKey) ? $"local:{rec.LocalSubjectId}" : rec.SubjectKey;
				if (seenCanonical.TryGetValue(key, out var existingIdx))
				{
					var prev = grouped[existingIdx];
					grouped[existingIdx] = new ClassifiedFaceSubject
					{
						SubjectId = prev.SubjectId,
						SubjectKey = prev.SubjectKey,
						DisplayName = !string.IsNullOrWhiteSpace(rec.DisplayName) ? SanitizeDisplayName(rec.DisplayName) : prev.DisplayName,
						AppearanceCount = prev.AppearanceCount + rec.AppearanceCount,
						ScreenTimeMs = prev.ScreenTimeMs + rec.ScreenTimeMs,
						FirstSeenMs = Math.Min(prev.FirstSeenMs, rec.FirstSeenMs),
						LastSeenMs = Math.Max(prev.LastSeenMs, rec.LastSeenMs),
						CentroidEmbedding = prev.CentroidEmbedding,
						EstimatedAge = prev.EstimatedAge ?? rec.EstimatedAge,
						AgeMin = prev.AgeMin ?? rec.AgeMin,
						AgeMax = prev.AgeMax ?? rec.AgeMax,
						AgeBucket = prev.AgeBucket ?? rec.AgeBucket,
						AgeConfidence = prev.AgeConfidence > 0 ? prev.AgeConfidence : rec.AgeConfidence,
						AgeUncertain = prev.AgeUncertain && rec.AgeUncertain,
						Gender = prev.Gender ?? rec.Gender,
						GenderConfidence = prev.GenderConfidence > 0 ? prev.GenderConfidence : rec.GenderConfidence,
						GenderUncertain = prev.GenderUncertain && rec.GenderUncertain,
						Race = prev.Race ?? rec.Race,
						RaceConfidence = prev.RaceConfidence > 0 ? prev.RaceConfidence : rec.RaceConfidence,
						RaceUncertain = prev.RaceUncertain && rec.RaceUncertain
					};
				}
				else
				{
					seenCanonical[key] = grouped.Count;
					var subj = rec.ToClassifiedSubject();
					var cleanName = SanitizeDisplayName(subj.DisplayName);
					grouped.Add(new ClassifiedFaceSubject
					{
						SubjectId = grouped.Count + 1,
						SubjectKey = subj.SubjectKey,
						DisplayName = string.IsNullOrWhiteSpace(cleanName) ? null : cleanName,
						AppearanceCount = subj.AppearanceCount,
						ScreenTimeMs = subj.ScreenTimeMs,
						FirstSeenMs = subj.FirstSeenMs,
						LastSeenMs = subj.LastSeenMs,
						CentroidEmbedding = subj.CentroidEmbedding,
						EstimatedAge = subj.EstimatedAge,
						AgeMin = subj.AgeMin,
						AgeMax = subj.AgeMax,
						AgeBucket = subj.AgeBucket,
						AgeConfidence = subj.AgeConfidence,
						AgeUncertain = subj.AgeUncertain,
						Gender = subj.Gender,
						GenderConfidence = subj.GenderConfidence,
						GenderUncertain = subj.GenderUncertain,
						Race = subj.Race,
						RaceConfidence = subj.RaceConfidence,
						RaceUncertain = subj.RaceUncertain
					});
				}
			}

			RemoveFaceTags(updated);
			foreach (var kvp in preservedHeaders)
			{
				updated[kvp.Key] = kvp.Value;
			}
			WriteDerivedSubjectTags(updated, grouped);
			return updated;
		}

		private static void WriteDerivedSubjectTags(
			IDictionary<string, string> metadata,
			IReadOnlyList<ClassifiedFaceSubject> subjects)
		{
			metadata[SubjectsCountKey] = subjects.Count.ToString(CultureInfo.InvariantCulture);
			metadata[SubjectsSummaryKey] = FormatSubjectsSummary(subjects);

			// Only confident labels populate face_ages / face_genders / face_races so searches return confident matches by default.
			var ages = subjects
				.Where(s => s.EstimatedAge.HasValue && !s.AgeUncertain)
				.Select(s => s.EstimatedAge!.Value.ToString(CultureInfo.InvariantCulture))
				.Distinct(StringComparer.Ordinal)
				.ToList();
			if (ages.Count > 0)
			{
				metadata[AgesKey] = string.Join(", ", ages);
			}

			var ageRanges = subjects
				.Where(s => s.EstimatedAge.HasValue && !s.AgeUncertain)
				.Select(s =>
				{
					int low = s.AgeMin ?? s.EstimatedAge!.Value;
					int high = s.AgeMax ?? s.EstimatedAge!.Value;
					return low == high
						? low.ToString(CultureInfo.InvariantCulture)
						: $"{low}-{high}";
				})
				.Distinct(StringComparer.Ordinal)
				.ToList();
			if (ageRanges.Count > 0)
			{
				metadata[AgeRangesKey] = string.Join(", ", ageRanges);
			}

			var genders = subjects
				.Where(s => !string.IsNullOrWhiteSpace(s.Gender) && !s.GenderUncertain && !FaceModelLabelSet.IsUncertain(s.Gender))
				.Select(s => s.Gender!)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
			if (genders.Count > 0)
			{
				metadata[GendersKey] = string.Join(", ", genders);
			}

			var races = subjects
				.Where(s => !string.IsNullOrWhiteSpace(s.Race) && !s.RaceUncertain && !FaceModelLabelSet.IsUncertain(s.Race))
				.Select(s => s.Race!)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();
			if (races.Count > 0)
			{
				metadata[RacesKey] = string.Join(", ", races);
			}

			var uncertainAttrs = new List<string>(3);
			if (subjects.Any(s => s.AgeUncertain || FaceModelLabelSet.IsUncertain(s.AgeBucket))) uncertainAttrs.Add("age");
			if (subjects.Any(s => s.GenderUncertain || FaceModelLabelSet.IsUncertain(s.Gender))) uncertainAttrs.Add("gender");
			if (subjects.Any(s => s.RaceUncertain || FaceModelLabelSet.IsUncertain(s.Race))) uncertainAttrs.Add("race");
			if (uncertainAttrs.Count > 0)
			{
				metadata[UncertainKey] = string.Join(", ", uncertainAttrs);
			}

			foreach (var subject in subjects)
			{
				metadata[$"{SubjectKeyPrefix}{subject.SubjectId}"] = FormatSubjectEntry(subject);
			}
		}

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
			metadata[LabelSetVersionKey] = FaceModelLabelSet.BuildVersionSignature(
				options.EstimateAgeGender,
				options.EstimateRace,
				options.DetectorModelName,
				options.RecognitionModelName);
			metadata[ScanUtcKey] = (scannedUtc ?? DateTime.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
			metadata[ScanFramesKey] = result.SampledFrameCount.ToString(CultureInfo.InvariantCulture);
			if (!string.IsNullOrWhiteSpace(result.CoverageSummary))
			{
				metadata[ScanCoverageKey] = result.CoverageSummary!;
			}
			WriteDerivedSubjectTags(metadata, subjects);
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
				if (s.AgeUncertain || FaceModelLabelSet.IsUncertain(s.AgeBucket))
				{
					attrs.Add(FormatWithConfidence("Age uncertain", s.AgeConfidence));
				}
				else if (s.EstimatedAge.HasValue)
				{
					var ageCore = s.AgeMin.HasValue && s.AgeMax.HasValue && s.AgeMin.Value != s.AgeMax.Value
						? $"Age {s.AgeMin.Value}-{s.AgeMax.Value}"
						: $"Age {s.EstimatedAge.Value}";
					attrs.Add(FormatWithConfidence(ageCore, s.AgeConfidence));
				}

				if (s.GenderUncertain || FaceModelLabelSet.IsUncertain(s.Gender))
				{
					attrs.Add(FormatWithConfidence("Gender uncertain", s.GenderConfidence));
				}
				else if (!string.IsNullOrWhiteSpace(s.Gender))
				{
					attrs.Add(FormatWithConfidence(s.Gender!, s.GenderConfidence));
				}

				if (s.RaceUncertain || FaceModelLabelSet.IsUncertain(s.Race))
				{
					attrs.Add(FormatWithConfidence("Race uncertain", s.RaceConfidence));
				}
				else if (!string.IsNullOrWhiteSpace(s.Race))
				{
					attrs.Add(FormatWithConfidence(s.Race!, s.RaceConfidence));
				}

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
			var parts = new List<string>(7) { subject.EffectiveName };
			if (subject.AgeUncertain || FaceModelLabelSet.IsUncertain(subject.AgeBucket))
			{
				parts.Add(FormatWithConfidence("Age: uncertain", subject.AgeConfidence));
			}
			else if (subject.EstimatedAge.HasValue)
			{
				var ageText = subject.AgeMin.HasValue && subject.AgeMax.HasValue && subject.AgeMin.Value != subject.AgeMax.Value
					? $"Age: {subject.AgeMin.Value}-{subject.AgeMax.Value} (median {subject.EstimatedAge.Value})"
					: $"Age: {subject.EstimatedAge.Value}";
				parts.Add(FormatWithConfidence(ageText, subject.AgeConfidence));
			}

			if (subject.GenderUncertain || FaceModelLabelSet.IsUncertain(subject.Gender))
			{
				parts.Add(FormatWithConfidence("Gender: uncertain", subject.GenderConfidence));
			}
			else if (!string.IsNullOrWhiteSpace(subject.Gender))
			{
				parts.Add(FormatWithConfidence($"Gender: {subject.Gender}", subject.GenderConfidence));
			}

			if (subject.RaceUncertain || FaceModelLabelSet.IsUncertain(subject.Race))
			{
				parts.Add(FormatWithConfidence("Race: uncertain", subject.RaceConfidence));
			}
			else if (!string.IsNullOrWhiteSpace(subject.Race))
			{
				parts.Add(FormatWithConfidence($"Race: {subject.Race}", subject.RaceConfidence));
			}

			parts.Add($"Frames: {subject.AppearanceCount}");
			parts.Add($"Seen: {VideoFileInfo.FormatTime(subject.FirstSeenMs)}-{VideoFileInfo.FormatTime(subject.LastSeenMs)}");
			return string.Join(" | ", parts);
		}

		private static string FormatWithConfidence(string label, float confidence)
		{
			if (confidence > 0.005f && confidence < 0.999f)
			{
				int pct = Math.Clamp((int)MathF.Round(confidence * 100f), 1, 99);
				return $"{label} [{pct}%]";
			}

			return label;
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

		/// <summary>Returns the canonical invariant English display summary for database persistence.</summary>
		public static string GetCanonicalSubjectsDisplay(VideoFileInfo file)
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

		/// <summary>Returns the localized display summary for UI rendering, translating stored canonical tags on display.</summary>
		public static string GetSubjectsDisplay(VideoFileInfo file)
		{
			var count = GetSubjectCount(file);
			if (count < 0)
			{
				return string.Empty;
			}

			if (count == 0)
			{
				return UiStrings.Get("FaceMeta_ZeroSubjects");
			}

			var summary = TryGetValueIgnoreCase(file.Metadata, SubjectsSummaryKey, out var s) ? s : string.Empty;
			var prefix = count == 1
				? UiStrings.Get("FaceMeta_OneSubject")
				: UiStrings.Format("FaceMeta_ManySubjects", count);
			if (string.IsNullOrWhiteSpace(summary))
			{
				return prefix;
			}

			return $"{prefix}: {LocalizeStoredSummaryText(summary)}";
		}

		private static readonly System.Text.RegularExpressions.Regex s_confSuffixRegex =
			new(@"^(?<core>.+?)(?<suffix>\s+\[\d+%\])?$", System.Text.RegularExpressions.RegexOptions.Compiled);
		private static readonly System.Text.RegularExpressions.Regex s_ageRangeTokenRegex =
			new(@"^Age\s+(?<lo>\d+)-(?<hi>\d+)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
		private static readonly System.Text.RegularExpressions.Regex s_ageSingleTokenRegex =
			new(@"^Age\s+(?<val>\d+)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
		private static readonly System.Text.RegularExpressions.Regex s_manyFramesTokenRegex =
			new(@"^(?<n>\d+)\s+frames$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
		private static readonly System.Text.RegularExpressions.Regex s_defaultSubjectNameRegex =
			new(@"^Subject\s+(?<id>\d+)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

		/// <summary>Translates default canonical <c>Subject N</c> names for UI display while keeping user-assigned names unchanged.</summary>
		public static string LocalizeSubjectName(string? canonicalName)
		{
			if (string.IsNullOrWhiteSpace(canonicalName))
			{
				return string.Empty;
			}

			var trimmed = canonicalName.Trim();
			var match = s_defaultSubjectNameRegex.Match(trimmed);
			return match.Success
				? UiStrings.Format("Face_DefaultSubjectName", match.Groups["id"].Value)
				: trimmed;
		}

		internal static string LocalizeStoredSummaryText(string canonicalSummary)
		{
			if (string.IsNullOrWhiteSpace(canonicalSummary))
			{
				return canonicalSummary;
			}

			if (string.Equals(canonicalSummary, "None", StringComparison.Ordinal))
			{
				return UiStrings.Get("FaceMeta_None");
			}

			var entries = canonicalSummary.Split("; ");
			for (int i = 0; i < entries.Length; i++)
			{
				var entry = entries[i];
				int openIdx = entry.LastIndexOf(" (", StringComparison.Ordinal);
				if (openIdx <= 0 || !entry.EndsWith(')'))
				{
					continue;
				}

				var namePart = LocalizeSubjectName(entry[..openIdx]);
				var attrsRaw = entry[(openIdx + 2)..^1];
				var tokens = attrsRaw.Split(", ");
				for (int j = 0; j < tokens.Length; j++)
				{
					tokens[j] = LocalizeSummaryAttributeToken(tokens[j]);
				}

				entries[i] = $"{namePart} ({string.Join(", ", tokens)})";
			}

			return string.Join("; ", entries);
		}

		private static string LocalizeSummaryAttributeToken(string token)
		{
			var m = s_confSuffixRegex.Match(token);
			if (!m.Success)
			{
				return token;
			}

			var core = m.Groups["core"].Value;
			var suffix = m.Groups["suffix"].Value;
			string localizedCore;
			if (string.Equals(core, "Age uncertain", StringComparison.Ordinal))
			{
				localizedCore = UiStrings.Get("FaceMeta_AgeUncertain");
			}
			else if (string.Equals(core, "Gender uncertain", StringComparison.Ordinal))
			{
				localizedCore = UiStrings.Get("FaceMeta_GenderUncertain");
			}
			else if (string.Equals(core, "Race uncertain", StringComparison.Ordinal))
			{
				localizedCore = UiStrings.Get("FaceMeta_RaceUncertain");
			}
			else if (string.Equals(core, "1 frame", StringComparison.Ordinal))
			{
				localizedCore = UiStrings.Get("FaceMeta_OneFrame");
			}
			else if (s_ageRangeTokenRegex.Match(core) is { Success: true } ar)
			{
				localizedCore = UiStrings.Format("FaceMeta_AgeRange", ar.Groups["lo"].Value, ar.Groups["hi"].Value);
			}
			else if (s_ageSingleTokenRegex.Match(core) is { Success: true } ag)
			{
				localizedCore = UiStrings.Format("FaceMeta_AgeSingle", ag.Groups["val"].Value);
			}
			else if (s_manyFramesTokenRegex.Match(core) is { Success: true } fr)
			{
				localizedCore = UiStrings.Format("FaceMeta_ManyFrames", int.Parse(fr.Groups["n"].Value, CultureInfo.InvariantCulture));
			}
			else
			{
				var localizedLabel = FaceModelLabelSet.LocalizeLabel(core);
				if (!string.Equals(localizedLabel, core, StringComparison.Ordinal))
				{
					return localizedLabel + suffix;
				}
				return token;
			}

			return localizedCore + suffix;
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

		public static bool MatchesAgeFilter(VideoFileInfo file, string term, bool includeUncertain = false)
		{
			if (string.IsNullOrWhiteSpace(term)) return true;
			var trimmed = term.Trim();

			if (FaceModelLabelSet.IsUncertain(trimmed))
			{
				return HasUncertainAttribute(file, "age");
			}

			var ranges = ExtractSubjectAgeRanges(file);
			if (TryParseAgeRangePredicate(trimmed, out var rangePredicate))
			{
				if (ranges.Any(rangePredicate))
				{
					return true;
				}
				return includeUncertain && HasUncertainAttribute(file, "age");
			}

			if (TryGetValueIgnoreCase(file.Metadata, AgeRangesKey, out var rangesText) &&
				rangesText.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}

			if (TryGetValueIgnoreCase(file.Metadata, AgesKey, out var agesText) &&
				agesText.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}

			return includeUncertain && HasUncertainAttribute(file, "age");
		}

		public static bool MatchesGenderFilter(VideoFileInfo file, string term, bool includeUncertain = false)
		{
			if (string.IsNullOrWhiteSpace(term)) return true;
			var target = FaceModelLabelSet.NormalizeGenderLabel(term);

			if (FaceModelLabelSet.IsUncertain(target))
			{
				return HasUncertainAttribute(file, "gender");
			}

			if (TryGetValueIgnoreCase(file.Metadata, GendersKey, out var gendersText) &&
				!string.IsNullOrWhiteSpace(gendersText))
			{
				foreach (var token in gendersText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
				{
					if (string.Equals(FaceModelLabelSet.NormalizeGenderLabel(token), target, StringComparison.OrdinalIgnoreCase))
					{
						return true;
					}
				}
			}

			return includeUncertain && HasUncertainAttribute(file, "gender");
		}

		public static bool MatchesRaceFilter(VideoFileInfo file, string term, bool includeUncertain = false)
		{
			if (string.IsNullOrWhiteSpace(term)) return true;
			var trimmed = term.Trim();

			if (FaceModelLabelSet.IsUncertain(trimmed))
			{
				return HasUncertainAttribute(file, "race");
			}

			if (TryGetValueIgnoreCase(file.Metadata, RacesKey, out var racesText) &&
				!string.IsNullOrWhiteSpace(racesText))
			{
				foreach (var token in racesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
				{
					if (FaceModelLabelSet.RaceMatchesQuery(token, trimmed))
					{
						return true;
					}
				}
			}

			return includeUncertain && HasUncertainAttribute(file, "race");
		}

		public static bool HasUncertainAttribute(VideoFileInfo file, string? attributeName = null)
		{
			if (!TryGetValueIgnoreCase(file.Metadata, UncertainKey, out var raw) || string.IsNullOrWhiteSpace(raw))
			{
				// Fallback check for older/imported summary tags containing "uncertain".
				return string.IsNullOrWhiteSpace(attributeName) &&
					TryGetValueIgnoreCase(file.Metadata, SubjectsSummaryKey, out var sum) &&
					sum.Contains(FaceModelLabelSet.UncertainLabel, StringComparison.OrdinalIgnoreCase);
			}

			if (string.IsNullOrWhiteSpace(attributeName))
			{
				return true;
			}

			foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				if (string.Equals(token, attributeName, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}

			return false;
		}

		private static List<(int Low, int High)> ExtractSubjectAgeRanges(VideoFileInfo file)
		{
			var result = new List<(int Low, int High)>();
			if (TryGetValueIgnoreCase(file.Metadata, AgeRangesKey, out var rangesText) && !string.IsNullOrWhiteSpace(rangesText))
			{
				foreach (var token in rangesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
				{
					int dash = token.IndexOf('-', 1);
					if (dash > 0 && dash < token.Length - 1 &&
						int.TryParse(token[..dash].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var low) &&
						int.TryParse(token[(dash + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var high))
					{
						result.Add((Math.Min(low, high), Math.Max(low, high)));
					}
					else if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact))
					{
						result.Add((exact, exact));
					}
				}
			}

			if (result.Count == 0 &&
				TryGetValueIgnoreCase(file.Metadata, AgesKey, out var agesText) &&
				!string.IsNullOrWhiteSpace(agesText))
			{
				foreach (var token in agesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
				{
					if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var age))
					{
						result.Add((age, age));
					}
				}
			}

			return result;
		}

		private static bool TryParseAgeRangePredicate(string trimmed, out Func<(int Low, int High), bool> predicate)
		{
			predicate = null!;
			if (trimmed.StartsWith(">=", StringComparison.Ordinal) &&
				int.TryParse(trimmed[2..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var gte))
			{
				predicate = r => r.High >= gte;
				return true;
			}
			if (trimmed.StartsWith("<=", StringComparison.Ordinal) &&
				int.TryParse(trimmed[2..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lte))
			{
				predicate = r => r.Low <= lte;
				return true;
			}
			if (trimmed.StartsWith('>') &&
				int.TryParse(trimmed[1..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var gt))
			{
				predicate = r => r.High > gt;
				return true;
			}
			if (trimmed.StartsWith('<') &&
				int.TryParse(trimmed[1..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lt))
			{
				predicate = r => r.Low < lt;
				return true;
			}

			var dash = trimmed.IndexOf('-', 1);
			if (dash > 0 && dash < trimmed.Length - 1 &&
				int.TryParse(trimmed[..dash].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var low) &&
				int.TryParse(trimmed[(dash + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var high))
			{
				int min = Math.Min(low, high);
				int max = Math.Max(low, high);
				// Intervals [r.Low, r.High] and [min, max] overlap iff r.Low <= max && r.High >= min.
				predicate = r => r.Low <= max && r.High >= min;
				return true;
			}

			if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact))
			{
				predicate = r => exact >= r.Low && exact <= r.High;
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
