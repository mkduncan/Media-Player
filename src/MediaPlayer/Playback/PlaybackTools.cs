using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaPlayer.Resources;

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
		/// <summary>
		/// Subtitle file extensions supported by LibVLC (ordered by sidecar selection preference).
		/// Excludes <c>.txt</c> so plain text notes beside a video are not auto-loaded as subtitles.
		/// </summary>
		public static readonly IReadOnlyList<string> SupportedExtensions = new[]
		{
			".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".smi", ".sami",
			".mks", ".ttml", ".dfxp", ".usf", ".stl", ".scc", ".jss", ".rt",
			".aqt", ".dks", ".pjs", ".mpl2", ".psb", ".smil", ".utf", ".cdg", ".tt"
		};

		public static readonly IReadOnlyList<string> SidecarSubdirectories = new[] { "Subs", "Subtitles" };

		public static string BuildOpenFileDialogFilter()
		{
			var patterns = string.Join(";", SupportedExtensions.Select(e => "*" + e));
			return $"{UiStrings.Get("Filter_SubtitleFiles")} ({patterns})|{patterns}";
		}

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

		internal static bool MatchesVideoStem(string subtitleStem, string videoStem)
		{
			if (string.IsNullOrEmpty(subtitleStem) || string.IsNullOrEmpty(videoStem)) return false;
			if (string.Equals(subtitleStem, videoStem, StringComparison.OrdinalIgnoreCase)) return true;
			if (subtitleStem.Length <= videoStem.Length) return false;
			if (!subtitleStem.StartsWith(videoStem, StringComparison.OrdinalIgnoreCase)) return false;
			return subtitleStem[videoStem.Length] is '.' or '_' or '-' or ' ';
		}

		private static int GetExtensionPriority(string path)
		{
			var ext = Path.GetExtension(path);
			for (int i = 0; i < SupportedExtensions.Count; i++)
			{
				if (string.Equals(SupportedExtensions[i], ext, StringComparison.OrdinalIgnoreCase))
				{
					return i;
				}
			}
			return SupportedExtensions.Count;
		}

		private static bool IsReparsePoint(string path)
		{
			try
			{
				return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				return true;
			}
		}

		/// <summary>
		/// Discovers all matching local sidecar subtitle files for <paramref name="videoFilePath"/>
		/// in the video's folder, <c>Subs/</c> and <c>Subtitles/</c> subfolders, and any configured
		/// local <paramref name="extraFolders"/>, matching exact stems and language/variant suffixes
		/// (e.g. <c>clip.en.srt</c>, <c>clip_forced.ass</c>).
		/// Skips reparse points, rejects non-local paths, and deduplicates by canonical path.
		/// </summary>
		public static IReadOnlyList<string> FindMatchingSidecars(string? videoFilePath) =>
			FindMatchingSidecars(videoFilePath, extraFolders: null);

		public static IReadOnlyList<string> FindMatchingSidecars(string? videoFilePath, IEnumerable<string>? extraFolders)
		{
			if (string.IsNullOrWhiteSpace(videoFilePath)) return Array.Empty<string>();
			if (!PathValidator.TryGetLocalFilePath(videoFilePath, out var normalizedVideo)) return Array.Empty<string>();
			var dir = Path.GetDirectoryName(normalizedVideo);
			var stem = Path.GetFileNameWithoutExtension(normalizedVideo);
			if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem)) return Array.Empty<string>();

			var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var searchDirs = new List<(string Dir, int Rank)>();
			void AddSearchDir(string candidate, int rank)
			{
				var trimmed = Path.TrimEndingDirectorySeparator(candidate);
				if (!string.IsNullOrWhiteSpace(trimmed) && seenDirs.Add(trimmed))
				{
					searchDirs.Add((trimmed, rank));
				}
			}

			AddSearchDir(dir, 0);
			for (int i = 0; i < SidecarSubdirectories.Count; i++)
			{
				AddSearchDir(Path.Combine(dir, SidecarSubdirectories[i]), i + 1);
			}
			int extraRankBase = 1 + SidecarSubdirectories.Count;
			var sanitizedExtras = UserSettings.SanitizeExtraSubtitleFolders(extraFolders);
			for (int i = 0; i < sanitizedExtras.Count; i++)
			{
				AddSearchDir(sanitizedExtras[i], extraRankBase + i);
			}

			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var matches = new List<(string Path, int FolderRank, int StemRank, int ExtRank)>();
			foreach (var (searchDir, folderRank) in searchDirs)
			{
				if (!Directory.Exists(searchDir) || IsReparsePoint(searchDir)) continue;
				IEnumerable<string> entries;
				try
				{
					entries = Directory.EnumerateFiles(searchDir);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Debug, $"Skipped sidecar subtitle scan of '{searchDir}': {ex.Message}");
					continue;
				}
				foreach (var entry in entries)
				{
					if (!TryValidateLocalSubtitlePath(entry, out var valid)) continue;
					var fileStem = Path.GetFileNameWithoutExtension(valid);
					if (!MatchesVideoStem(fileStem, stem)) continue;
					if (IsReparsePoint(valid)) continue;
					if (!seen.Add(valid)) continue;
					int stemRank = string.Equals(fileStem, stem, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
					matches.Add((valid, folderRank, stemRank, GetExtensionPriority(valid)));
				}
			}

			return matches
				.OrderBy(m => m.FolderRank)
				.ThenBy(m => m.StemRank)
				.ThenBy(m => m.ExtRank)
				.ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
				.Select(m => m.Path)
				.ToList();
		}

		public static string? FindMatchingSidecar(string? videoFilePath, IEnumerable<string>? extraFolders = null)
		{
			var all = FindMatchingSidecars(videoFilePath, extraFolders);
			return all.Count > 0 ? all[0] : null;
		}
	}

	/// <summary>Formatting and clamping helpers for subtitle/audio delay steps and status bar indicators.</summary>
	public static class PlaybackDelayPolicy
	{
		public const int StepMs = 50;
		public const int MinDelayMs = -60_000;
		public const int MaxDelayMs = 60_000;

		public static int Clamp(int delayMs) =>
			Math.Clamp(delayMs, MinDelayMs, MaxDelayMs);

		public static int Step(int currentDelayMs, int deltaSteps) =>
			Clamp(currentDelayMs + deltaSteps * StepMs);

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
