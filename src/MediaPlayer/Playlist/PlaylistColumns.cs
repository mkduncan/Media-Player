using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	internal enum PlaylistFilterField
	{
		All,
		DisplayName,
		Title,
		Artist,
		Album,
		Genre,
		Comment,
		Filename,
		Directory,
		FilePath,
		Extension,
		Format,
		VideoCodec,
		AudioCodec,
		Resolution,
		Metadata,
		FaceSubjects,
		FaceAge,
		FaceGender,
		FaceRace,
		Watched,
		LastPlayed
	}

	internal readonly record struct PlaylistColumnSpec(
		string Key,
		string Header,
		int Width,
		Func<VideoFileInfo, string> GetValue,
		Func<VideoFileInfo, VideoFileInfo, int>? Compare = null);

	internal static class PlaylistColumns
	{
		private static (string Culture, IReadOnlyList<PlaylistColumnSpec> Specs) s_defaultCache;

		public static IReadOnlyList<PlaylistColumnSpec> GetSpecs(bool extended)
		{
			if (extended) return PlaylistExtendedColumns.Specs;
			if (UiStrings.HasTestResolverOverride) return BuildDefaultSpecs();
			var cultureName = System.Globalization.CultureInfo.CurrentUICulture.Name;
			var cached = s_defaultCache;
			if (cached.Specs != null && string.Equals(cached.Culture, cultureName, StringComparison.Ordinal))
			{
				return cached.Specs;
			}
			var built = BuildDefaultSpecs();
			s_defaultCache = (cultureName, built);
			return built;
		}

		public static bool IsKnownColumnKey(string? key) =>
			TryCanonicalizeColumnKey(key) != null;

		public static string? TryCanonicalizeColumnKey(string? key)
		{
			if (string.IsNullOrWhiteSpace(key)) return null;
			return CanonicalColumnKeys.TryGetValue(key.Trim(), out var canonical) ? canonical : null;
		}

		public static int IndexOfKey(string key, bool extended)
		{
			var specs = GetSpecs(extended);
			for (int i = 0; i < specs.Count; i++)
			{
				if (string.Equals(specs[i].Key, key, StringComparison.OrdinalIgnoreCase))
				{
					return i;
				}
			}
			return -1;
		}

		public static IReadOnlyList<string> BuildRow(VideoFileInfo file, bool extended) =>
			GetSpecs(extended).Select(spec => spec.GetValue(file)).ToList();

		public static IReadOnlyList<string> BuildRowForSpecs(VideoFileInfo file, IReadOnlyList<PlaylistColumnSpec> visibleSpecs) =>
			visibleSpecs.Select(spec => spec.GetValue(file)).ToList();

		public static int Compare(VideoFileInfo a, VideoFileInfo b, int columnIndex, bool extended, SortOrder order)
		{
			var specs = GetSpecs(extended);
			if (columnIndex < 0 || columnIndex >= specs.Count) return 0;
			var spec = specs[columnIndex];
			int result = spec.Compare != null
				? spec.Compare(a, b)
				: string.Compare(spec.GetValue(a), spec.GetValue(b), StringComparison.OrdinalIgnoreCase);
			return order == SortOrder.Descending ? -result : result;
		}

		public static bool MatchesFilter(VideoFileInfo file, string? filterText, PlaylistFilterField field) =>
			PlaylistFilterParser.MatchesFilter(file, filterText, field);

		internal static string FormatDisplayName(VideoFileInfo file)
		{
			var name = PlaylistFilterParser.GetDisplayName(file);
			return file.IsMissing ? UiStrings.Format("Playlist_MissingDisplayName", name) : name;
		}

		private static IReadOnlyList<PlaylistColumnSpec> BuildDefaultSpecs() => new List<PlaylistColumnSpec>
		{
			new("displayName", UiStrings.Get("Col_displayName"), 145, FormatDisplayName),
			new("duration", UiStrings.Get("Col_duration"), 72, f => f.DurationFormatted, (a, b) => a.DurationMs.CompareTo(b.DurationMs)),
			new("resolution", UiStrings.Get("Col_resolution"), 90, f => f.Resolution, (a, b) => a.Width != b.Width ? a.Width.CompareTo(b.Width) : a.Height.CompareTo(b.Height)),
			new("hasAudio", UiStrings.Get("Col_hasAudio"), 72, f => UiStrings.Get(f.HasAudio ? "Col_Yes" : "Col_No")),
			new("watched", UiStrings.Get("Col_watched"), 110, PlaylistWatchColumns.DescribeState, PlaylistWatchColumns.CompareState),
			new("lastPlayed", UiStrings.Get("Col_lastPlayed"), 90, PlaylistWatchColumns.DescribeLastPlayed, PlaylistWatchColumns.CompareLastPlayed),
			new("videoCodec", UiStrings.Get("Col_videoCodec"), 95, f => f.VideoCodec),
			new("audioCodec", UiStrings.Get("Col_audioCodec"), 95, f => f.AudioCodec),
			new("fileSize", UiStrings.Get("Col_fileSize"), 90, f => f.FileSizeFormatted, (a, b) => a.FileSize.CompareTo(b.FileSize)),
			new("title", UiStrings.Get("Col_title"), 110, f => f.Title),
			new("artist", UiStrings.Get("Col_artist"), 95, f => f.Artist),
			new("album", UiStrings.Get("Col_album"), 110, f => f.Album),
			new("genre", UiStrings.Get("Col_genre"), 90, f => f.Genre),
			new("comment", UiStrings.Get("Col_comment"), 140, f => f.Comment),
			new("frameRate", UiStrings.Get("Col_frameRate"), 80, f => f.FrameRate > 0 ? f.FrameRate.ToString("0.###") : string.Empty, (a, b) => a.FrameRate.CompareTo(b.FrameRate)),
			new("format", UiStrings.Get("Col_format"), 90, f => f.FormatName),
			new("filename", UiStrings.Get("Col_filename"), 160, f => f.Filename),
			new("extension", UiStrings.Get("Col_extension"), 70, f => f.Extension),
			new("directory", UiStrings.Get("Col_directory"), 200, f => f.Directory),
			new("faceSubjects", UiStrings.Get("Col_faceSubjects"), 380, FaceScanMetadata.GetSubjectsDisplay, CompareFaceSubjects),
			new("probeError", UiStrings.Get("Col_probeError"), 80, f => UiStrings.Get(f.ProbingError ? "Col_Yes" : "Col_No"))
		};

		private static readonly Dictionary<string, string> CanonicalColumnKeys = BuildCanonicalColumnKeys();

		private static Dictionary<string, string> BuildCanonicalColumnKeys()
		{
			var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var spec in PlaylistExtendedColumns.Specs)
			{
				map.TryAdd(spec.Key, spec.Key);
			}
			return map;
		}

		internal static int CompareFaceSubjects(VideoFileInfo a, VideoFileInfo b)
		{
			var countCompare = FaceScanMetadata.GetSubjectCount(a).CompareTo(FaceScanMetadata.GetSubjectCount(b));
			return countCompare != 0
				? countCompare
				: string.Compare(FaceScanMetadata.GetSubjectsDisplay(a), FaceScanMetadata.GetSubjectsDisplay(b), StringComparison.OrdinalIgnoreCase);
		}
	}
}
