using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace MediaPlayer
{
	/// <summary>Tracks A–B repeat loop markers for the currently loaded media file.</summary>
	public sealed class AbRepeatLoop
	{
		public long? PointAMs { get; private set; }
		public long? PointBMs { get; private set; }

		public bool IsActive => PointAMs.HasValue && PointBMs.HasValue && PointBMs.Value > PointAMs.Value;

		public void MarkA(long timeMs)
		{
			long clamped = Math.Max(0L, timeMs);
			PointAMs = clamped;
			if (PointBMs.HasValue && PointBMs.Value <= clamped)
			{
				PointBMs = null;
			}
		}

		public bool MarkB(long timeMs)
		{
			if (!PointAMs.HasValue) return false;
			long clamped = Math.Max(0L, timeMs);
			if (clamped <= PointAMs.Value) return false;
			PointBMs = clamped;
			return true;
		}

		public void Clear()
		{
			PointAMs = null;
			PointBMs = null;
		}

		public bool ShouldLoopBack(long currentTimeMs) =>
			IsActive && currentTimeMs >= PointBMs!.Value;

		public string FormatIndicator()
		{
			if (IsActive)
			{
				return $"A-B {VideoFileInfo.FormatTime(PointAMs!.Value)}-{VideoFileInfo.FormatTime(PointBMs!.Value)}";
			}
			if (PointAMs.HasValue)
			{
				return $"A {VideoFileInfo.FormatTime(PointAMs.Value)}";
			}
			return string.Empty;
		}
	}

	/// <summary>Builds sanitized PNG filenames and commits still-frame snapshots atomically without overwriting.</summary>
	public static class StillFrameNamer
	{
		private const int MaxCollisionSuffix = 10_000;
		private static readonly HashSet<char> InvalidFileChars = Path.GetInvalidFileNameChars().ToHashSet();

		public static string GetDefaultSnapshotDirectory()
		{
			var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
			var root = !string.IsNullOrWhiteSpace(pictures)
				? pictures
				: AppPaths.DataDirectory;
			return Path.Combine(root, Constants.AppName);
		}

		public static string SanitizeMediaName(string? mediaFilePath)
		{
			var raw = string.IsNullOrWhiteSpace(mediaFilePath)
				? string.Empty
				: Path.GetFileNameWithoutExtension(mediaFilePath);
			if (string.IsNullOrWhiteSpace(raw)) return "frame";

			var sb = new StringBuilder(raw.Length);
			foreach (char ch in raw)
			{
				sb.Append(InvalidFileChars.Contains(ch) ? '_' : ch);
			}
			var cleaned = sb.ToString().Trim().TrimEnd('.', '_');
			if (cleaned.Length > 100) cleaned = cleaned[..100].TrimEnd();
			return string.IsNullOrWhiteSpace(cleaned) ? "frame" : cleaned;
		}

		public static string FormatTimestamp(long timeMs)
		{
			var ts = TimeSpan.FromMilliseconds(Math.Max(0L, timeMs));
			return string.Create(CultureInfo.InvariantCulture,
				$"{(int)ts.TotalHours:D2}-{ts.Minutes:D2}-{ts.Seconds:D2}-{ts.Milliseconds:D3}");
		}

		public static string BuildBaseStem(string? mediaFilePath, long timeMs) =>
			$"{SanitizeMediaName(mediaFilePath)}_{FormatTimestamp(timeMs)}";

		public static string BuildTempPath(string directory, string baseStem) =>
			Path.Combine(directory, $"{baseStem}.tmp.{Guid.NewGuid():N}.png");

		/// <summary>
		/// Moves a completed sibling temp PNG into <paramref name="directory"/> using <paramref name="baseStem"/>
		/// with <c>overwrite: false</c>, appending <c>_1</c>, <c>_2</c>, ... when a file already exists.
		/// </summary>
		public static string CommitAtomicallyWithoutOverwrite(string tempFilePath, string directory, string baseStem)
		{
			for (int suffix = 0; suffix <= MaxCollisionSuffix; suffix++)
			{
				string fileName = suffix == 0 ? $"{baseStem}.png" : $"{baseStem}_{suffix}.png";
				string candidate = Path.Combine(directory, fileName);
				if (File.Exists(candidate)) continue;
				try
				{
					File.Move(tempFilePath, candidate, overwrite: false);
					return candidate;
				}
				catch (IOException) when (File.Exists(candidate))
				{
					// Another concurrent save claimed this candidate name; try the next suffix.
				}
			}
			throw new IOException($"Could not allocate a unique still-frame filename in '{directory}'.");
		}
	}

	/// <summary>Validates local external subtitle paths and discovers matching sidecar subtitle files.</summary>
	public static class SubtitleFileDiscovery
	{
		public static readonly IReadOnlyList<string> SupportedExtensions = new[] { ".srt", ".ass", ".vtt" };

		public static bool IsSupportedSubtitleExtension(string? path)
		{
			if (string.IsNullOrWhiteSpace(path)) return false;
			var ext = Path.GetExtension(path);
			return SupportedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
		}

		public static bool TryValidateLocalSubtitlePath(string? input, out string normalizedPath)
		{
			normalizedPath = string.Empty;
			if (string.IsNullOrWhiteSpace(input)) return false;
			if (!PathValidator.TryGetLocalFilePath(input, out var resolved)) return false;
			if (!IsSupportedSubtitleExtension(resolved)) return false;
			normalizedPath = resolved;
			return true;
		}

		public static string? FindMatchingSidecar(string? videoFilePath)
		{
			if (string.IsNullOrWhiteSpace(videoFilePath)) return null;
			if (!PathValidator.TryGetLocalFilePath(videoFilePath, out var normalizedVideo)) return null;
			var dir = Path.GetDirectoryName(normalizedVideo);
			var stem = Path.GetFileNameWithoutExtension(normalizedVideo);
			if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem)) return null;

			foreach (var ext in SupportedExtensions)
			{
				var candidate = Path.Combine(dir, stem + ext);
				if (TryValidateLocalSubtitlePath(candidate, out var valid) && File.Exists(valid))
				{
					return valid;
				}
			}
			return null;
		}
	}

	/// <summary>Formatting and clamping helpers for subtitle/audio delay steps and status bar indicators.</summary>
	public static class PlaybackDelayPolicy
	{
		public const int StepMs = 50;
		public const int MinDelayMs = -60_000;
		public const int MaxDelayMs = 60_000;

		public static int Step(int currentDelayMs, int deltaSteps) =>
			Math.Clamp(currentDelayMs + deltaSteps * StepMs, MinDelayMs, MaxDelayMs);

		public static string FormatStatus(int subtitleDelayMs, int audioDelayMs, AbRepeatLoop loop)
		{
			var parts = new List<string>(3);
			var ab = loop.FormatIndicator();
			if (!string.IsNullOrEmpty(ab)) parts.Add(ab);
			if (subtitleDelayMs != 0)
			{
				parts.Add(string.Create(CultureInfo.InvariantCulture, $"Sub {subtitleDelayMs:+0;-0;0} ms"));
			}
			if (audioDelayMs != 0)
			{
				parts.Add(string.Create(CultureInfo.InvariantCulture, $"Audio {audioDelayMs:+0;-0;0} ms"));
			}
			return string.Join("  |  ", parts);
		}
	}
}
