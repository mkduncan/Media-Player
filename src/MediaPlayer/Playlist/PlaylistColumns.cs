using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;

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
		FaceRace
	}

	internal readonly record struct PlaylistColumnSpec(
		string Key,
		string Header,
		int Width,
		Func<VideoFileInfo, string> GetValue,
		Func<VideoFileInfo, VideoFileInfo, int>? Compare = null);

	internal static class PlaylistColumns
	{
		public static IReadOnlyList<PlaylistColumnSpec> GetSpecs(bool extended) =>
			extended ? PlaylistExtendedColumns.Specs : DefaultSpecs;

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

		private static readonly IReadOnlyList<PlaylistColumnSpec> DefaultSpecs = new List<PlaylistColumnSpec>
		{
			new("displayName", "Display Name", 145, f => PlaylistFilterParser.GetDisplayName(f)),
			new("duration", "Duration", 72, f => f.DurationFormatted, (a, b) => a.DurationMs.CompareTo(b.DurationMs)),
			new("resolution", "Resolution", 90, f => f.Resolution, (a, b) => a.Width != b.Width ? a.Width.CompareTo(b.Width) : a.Height.CompareTo(b.Height)),
			new("hasAudio", "Has Audio", 72, f => f.HasAudio ? "Yes" : "No"),
			new("videoCodec", "Video Codec", 95, f => f.VideoCodec),
			new("audioCodec", "Audio Codec", 95, f => f.AudioCodec),
			new("fileSize", "File Size", 90, f => f.FileSizeFormatted, (a, b) => a.FileSize.CompareTo(b.FileSize)),
			new("title", "Title", 110, f => f.Title),
			new("artist", "Artist", 95, f => f.Artist),
			new("album", "Album", 110, f => f.Album),
			new("genre", "Genre", 90, f => f.Genre),
			new("comment", "Comment", 140, f => f.Comment),
			new("frameRate", "Frame Rate", 80, f => f.FrameRate > 0 ? f.FrameRate.ToString("0.###") : string.Empty, (a, b) => a.FrameRate.CompareTo(b.FrameRate)),
			new("format", "Format", 90, f => f.FormatName),
			new("filename", "Filename", 160, f => f.Filename),
			new("extension", "Extension", 70, f => f.Extension),
			new("directory", "Directory", 200, f => f.Directory),
			new("faceSubjects", "Face Subjects", 380, FaceScanMetadata.GetSubjectsDisplay, CompareFaceSubjects),
			new("probeError", "Probe Error", 80, f => f.ProbingError ? "Yes" : "No")
		};

		private static readonly Dictionary<string, string> CanonicalColumnKeys = BuildCanonicalColumnKeys();

		private static Dictionary<string, string> BuildCanonicalColumnKeys()
		{
			var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var spec in DefaultSpecs)
			{
				map.TryAdd(spec.Key, spec.Key);
			}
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
