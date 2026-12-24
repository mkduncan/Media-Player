using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	internal sealed record ChapterBookmarkImportResult(
		bool Succeeded,
		int ImportedCount,
		int SkippedDuplicateCount,
		int TotalChapterCount,
		string Message);

	/// <summary>
	/// Imports embedded media chapters as persistent bookmarks, reading exact chapter timestamps
	/// via <c>ffprobe</c> (falling back to LibVLC chapter metadata when <c>ffprobe</c> is unavailable)
	/// and skipping entries that already exist in the bookmark list.
	/// </summary>
	internal static class ChapterBookmarkImporter
	{
		internal static IReadOnlyList<MediaChapterInfo> ParseFfprobeChaptersJson(string? json)
		{
			if (string.IsNullOrWhiteSpace(json))
			{
				return Array.Empty<MediaChapterInfo>();
			}

			try
			{
				using var doc = JsonDocument.Parse(json);
				if (!TryGetPropertyIgnoreCase(doc.RootElement, "chapters", out var chaptersEl) ||
					chaptersEl.ValueKind != JsonValueKind.Array)
				{
					return Array.Empty<MediaChapterInfo>();
				}

				var result = new List<MediaChapterInfo>(chaptersEl.GetArrayLength());
				int index = 0;
				foreach (var item in chaptersEl.EnumerateArray())
				{
					if (item.ValueKind != JsonValueKind.Object)
					{
						index++;
						continue;
					}

					long startMs = ParseStartTimeMs(item);
					long endMs = ParseEndTimeMs(item);
					long durationMs = endMs > startMs ? endMs - startMs : 0L;

					string rawTitle = string.Empty;
					if (TryGetPropertyIgnoreCase(item, "tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Object)
					{
						if (TryGetPropertyIgnoreCase(tagsEl, "title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
						{
							rawTitle = titleEl.GetString() ?? string.Empty;
						}
					}

					string cleanedTitle = BookmarkHelper.SanitizeOptionalName(rawTitle);
					if (string.IsNullOrWhiteSpace(cleanedTitle))
					{
						cleanedTitle = UiStrings.Format("Chapter_DefaultName", index + 1);
					}

					result.Add(new MediaChapterInfo(index, cleanedTitle, startMs, durationMs));
					index++;
				}

				return result
					.OrderBy(c => c.TimeOffsetMs)
					.ThenBy(c => c.Index)
					.ToList();
			}
			catch (JsonException ex)
			{
				Logger.Log(Logger.Level.Debug, $"Failed to parse ffprobe chapters JSON: {ex.Message}");
				return Array.Empty<MediaChapterInfo>();
			}
		}

		private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
		{
			if (obj.TryGetProperty(name, out value))
			{
				return true;
			}
			foreach (var prop in obj.EnumerateObject())
			{
				if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
				{
					value = prop.Value;
					return true;
				}
			}
			value = default;
			return false;
		}

		private static long ParseStartTimeMs(JsonElement item) =>
			ParseTimestampMs(item, "start_time", "start");

		private static long ParseEndTimeMs(JsonElement item) =>
			ParseTimestampMs(item, "end_time", "end");

		private static long ParseTimestampMs(JsonElement item, string secondsProp, string ticksProp)
		{
			if (TryGetPropertyIgnoreCase(item, secondsProp, out var secEl))
			{
				if (secEl.ValueKind == JsonValueKind.String &&
					double.TryParse(secEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSec) &&
					double.IsFinite(parsedSec))
				{
					return ClampToSafeMs(Math.Round(parsedSec * 1000.0, MidpointRounding.AwayFromZero));
				}
				if (secEl.ValueKind == JsonValueKind.Number && secEl.TryGetDouble(out var numSec) && double.IsFinite(numSec))
				{
					return ClampToSafeMs(Math.Round(numSec * 1000.0, MidpointRounding.AwayFromZero));
				}
			}

			if (TryGetPropertyIgnoreCase(item, ticksProp, out var ticksEl) &&
				TryGetPropertyIgnoreCase(item, "time_base", out var tbEl) &&
				tbEl.ValueKind == JsonValueKind.String &&
				TryReadInt64(ticksEl, out var ticks) &&
				TryParseRational(tbEl.GetString(), out var num, out var den) &&
				den != 0)
			{
				double sec = (double)ticks * num / den;
				if (double.IsFinite(sec))
				{
					return ClampToSafeMs(Math.Round(sec * 1000.0, MidpointRounding.AwayFromZero));
				}
			}

			return 0L;
		}

		private static bool TryReadInt64(JsonElement el, out long value)
		{
			value = 0;
			if (el.ValueKind == JsonValueKind.Number)
			{
				return el.TryGetInt64(out value);
			}
			if (el.ValueKind == JsonValueKind.String)
			{
				return long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
			}
			return false;
		}

		private static bool TryParseRational(string? text, out long num, out long den)
		{
			num = 0;
			den = 0;
			if (string.IsNullOrWhiteSpace(text)) return false;
			int slash = text.IndexOf('/');
			if (slash <= 0 || slash >= text.Length - 1) return false;
			return long.TryParse(text.AsSpan(0, slash), NumberStyles.Integer, CultureInfo.InvariantCulture, out num) &&
				long.TryParse(text.AsSpan(slash + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out den) &&
				den != 0;
		}

		private static long ClampToSafeMs(double value)
		{
			if (!double.IsFinite(value) || value <= 0.0) return 0L;
			if (value >= VideoFileInfo.MaxSafeDurationMs) return VideoFileInfo.MaxSafeDurationMs;
			return (long)value;
		}

		internal static async Task<IReadOnlyList<MediaChapterInfo>?> ReadChaptersViaFfprobeAsync(
			string filePath,
			CancellationToken cancellationToken)
		{
			if (!PathValidator.TryGetLocalFilePath(filePath, out var normalizedPath) || !File.Exists(normalizedPath))
			{
				return null;
			}

			var ffprobePath = FfmpegBinaryResolver.GetFfprobePath();
			if (string.IsNullOrWhiteSpace(ffprobePath) || !File.Exists(ffprobePath))
			{
				return null;
			}

			try
			{
				var result = await FfmpegProcessRunner.RunAsync(
					ffprobePath,
					new[] { "-v", "error", "-show_chapters", "-of", "json", normalizedPath },
					TimeSpan.FromSeconds(Constants.FFmpegTimeoutSeconds),
					cancellationToken).ConfigureAwait(false);

				if (result.ExitCode != 0)
				{
					Logger.Log(Logger.Level.Debug, $"ffprobe chapter read exited {result.ExitCode} for '{normalizedPath}': {result.StandardError.Trim()}");
					return null;
				}

				return ParseFfprobeChaptersJson(result.StandardOutput);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
			{
				Logger.Log(Logger.Level.Debug, $"ffprobe chapter read failed for '{normalizedPath}': {ex.Message}");
				return null;
			}
		}

		internal static bool IsDuplicateBookmark(
			IReadOnlyList<VideoBookmark> existing,
			string candidateName,
			long candidatePositionMs)
		{
			string trimmedCandidate = (candidateName ?? string.Empty).Trim();
			for (int i = 0; i < existing.Count; i++)
			{
				var b = existing[i];
				if (Math.Abs(b.PositionMs - candidatePositionMs) <= 1L &&
					string.Equals((b.Name ?? string.Empty).Trim(), trimmedCandidate, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
			return false;
		}

		internal static async Task<ChapterBookmarkImportResult> ImportAsync(
			PlaylistDatabase database,
			string sourceFilePath,
			IReadOnlyList<MediaChapterInfo>? fallbackChapters,
			string? contentFingerprint,
			CancellationToken cancellationToken)
		{
			if (!PathValidator.TryGetLocalFilePath(sourceFilePath, out var normSource) || !File.Exists(normSource))
			{
				return new ChapterBookmarkImportResult(false, 0, 0, 0, UiStrings.Get("Status_ImportChaptersSourceMissing"));
			}

			IReadOnlyList<MediaChapterInfo>? chapters;
			try
			{
				chapters = await ReadChaptersViaFfprobeAsync(normSource, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return new ChapterBookmarkImportResult(false, 0, 0, 0, UiStrings.Format("Status_ImportChaptersFailed", Path.GetFileName(normSource)));
			}

			if (chapters == null)
			{
				if (fallbackChapters != null && fallbackChapters.Count > 0)
				{
					chapters = fallbackChapters
						.Select((c, i) =>
						{
							string name = BookmarkHelper.SanitizeOptionalName(c.Name);
							if (string.IsNullOrWhiteSpace(name))
							{
								name = UiStrings.Format("Chapter_DefaultName", i + 1);
							}
							return new MediaChapterInfo(i, name, Math.Max(0L, c.TimeOffsetMs), Math.Max(0L, c.DurationMs));
						})
						.OrderBy(c => c.TimeOffsetMs)
						.ThenBy(c => c.Index)
						.ToList();
				}
				else
				{
					chapters = Array.Empty<MediaChapterInfo>();
				}
			}

			if (chapters.Count == 0)
			{
				return new ChapterBookmarkImportResult(false, 0, 0, 0, UiStrings.Get("Status_NoChaptersToImport"));
			}

			var existing = await database.GetBookmarksAsync(sourceFilePath).ConfigureAwait(false);
			var acceptedInBatch = new List<VideoBookmark>(existing);
			var toInsert = new List<(string Name, long PositionMs)>(chapters.Count);
			int skippedCount = 0;

			for (int i = 0; i < chapters.Count; i++)
			{
				var ch = chapters[i];
				long posMs = Math.Clamp(ch.TimeOffsetMs, 0L, VideoFileInfo.MaxSafeDurationMs);
				string name = BookmarkHelper.SanitizeOptionalName(ch.Name);
				if (string.IsNullOrWhiteSpace(name))
				{
					name = UiStrings.Format("Chapter_DefaultName", i + 1);
				}

				if (IsDuplicateBookmark(acceptedInBatch, name, posMs))
				{
					skippedCount++;
					continue;
				}

				toInsert.Add((name, posMs));
				acceptedInBatch.Add(new VideoBookmark(0, sourceFilePath, name, posMs, string.Empty));
			}

			if (toInsert.Count == 0)
			{
				return new ChapterBookmarkImportResult(
					true,
					0,
					skippedCount,
					chapters.Count,
					UiStrings.Format("Status_ImportChaptersAllDuplicates", skippedCount));
			}

			var inserted = await database.AddBookmarksAsync(sourceFilePath, toInsert, contentFingerprint).ConfigureAwait(false);
			if (inserted.Count == 0)
			{
				return new ChapterBookmarkImportResult(
					false,
					0,
					skippedCount,
					chapters.Count,
					UiStrings.Format("Status_ImportChaptersFailed", Path.GetFileName(normSource)));
			}

			string message;
			if (skippedCount > 0)
			{
				message = UiStrings.Format("Status_ImportedChaptersWithSkipped", inserted.Count, skippedCount);
			}
			else if (inserted.Count == 1)
			{
				message = UiStrings.Get("Status_ImportedOneChapterAsBookmark");
			}
			else
			{
				message = UiStrings.Format("Status_ImportedChaptersAsBookmarks", inserted.Count);
			}

			return new ChapterBookmarkImportResult(true, inserted.Count, skippedCount, chapters.Count, message);
		}
	}
}
