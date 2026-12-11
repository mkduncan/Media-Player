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
			extended ? ExtendedSpecs : DefaultSpecs;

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

		public static bool MatchesFilter(VideoFileInfo file, string? filterText, PlaylistFilterField field)
		{
			if (string.IsNullOrWhiteSpace(filterText)) return true;
			var text = ExtractIncludeUncertainModifier(filterText.Trim(), out bool includeUncertain);
			if (string.IsNullOrEmpty(text))
			{
				return FaceScanMetadata.HasUncertainAttribute(file);
			}

			if (text.Contains(';'))
			{
				var clauses = text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				if (clauses.Length > 0)
				{
					foreach (var clause in clauses)
					{
						if (!MatchesSingleClause(file, clause, field, includeUncertain)) return false;
					}
					return true;
				}
			}

			var taggedClauses = SplitTaggedClauses(text);
			if (taggedClauses != null)
			{
				foreach (var (tagField, value) in taggedClauses)
				{
					if (!MatchesField(file, tagField, value, includeUncertain)) return false;
				}
				return true;
			}

			return MatchesSingleClause(file, text, field, includeUncertain);
		}

		private static string ExtractIncludeUncertainModifier(string text, out bool includeUncertain)
		{
			includeUncertain = false;
			int idx = text.IndexOf("include:uncertain", StringComparison.OrdinalIgnoreCase);
			if (idx < 0) return text;
			includeUncertain = true;
			var before = text[..idx].Trim();
			var after = text[(idx + "include:uncertain".Length)..].Trim();
			if (string.IsNullOrEmpty(before)) return after.TrimStart(';').Trim();
			if (string.IsNullOrEmpty(after)) return before.TrimEnd(';').Trim();
			return $"{before.TrimEnd(';').Trim()} {after.TrimStart(';').Trim()}".Trim();
		}

		private static bool MatchesSingleClause(VideoFileInfo file, string text, PlaylistFilterField field, bool includeUncertain)
		{
			if (text.Contains(':'))
			{
				var colon = text.IndexOf(':');
				var tag = text[..colon].Trim();
				var value = text[(colon + 1)..].Trim();
				if (!string.IsNullOrEmpty(tag) && !string.IsNullOrEmpty(value) && TryMapTagToField(tag, out var mappedField))
				{
					return MatchesField(file, mappedField, value, includeUncertain);
				}
			}

			return field switch
			{
				PlaylistFilterField.All => MatchesAllFields(file, text, includeUncertain),
				_ => MatchesField(file, field, text, includeUncertain)
			};
		}

		/// <summary>
		/// Splits compound space-separated <c>tag:value</c> queries (e.g. <c>gender:female race:east asian age:25-40</c>)
		/// when two or more recognized tags appear, preserving multi-word values inside each tag.
		/// </summary>
		private static List<(PlaylistFilterField Field, string Value)>? SplitTaggedClauses(string text)
		{
			var markers = new List<(int Start, int Colon, PlaylistFilterField Field)>();
			int pos = 0;
			while (pos < text.Length)
			{
				while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++;
				if (pos >= text.Length) break;

				int tokenStart = pos;
				while (pos < text.Length && !char.IsWhiteSpace(text[pos])) pos++;
				int tokenEnd = pos;

				int colon = text.IndexOf(':', tokenStart, tokenEnd - tokenStart);
				if (colon > tokenStart)
				{
					var candidateTag = text[tokenStart..colon];
					if (TryMapTagToField(candidateTag, out var mapped))
					{
						markers.Add((tokenStart, colon, mapped));
					}
				}
			}

			if (markers.Count < 2 || markers[0].Start != 0)
			{
				return null;
			}

			var result = new List<(PlaylistFilterField Field, string Value)>(markers.Count);
			for (int i = 0; i < markers.Count; i++)
			{
				int valueStart = markers[i].Colon + 1;
				int valueEnd = i + 1 < markers.Count ? markers[i + 1].Start : text.Length;
				var value = text[valueStart..valueEnd].Trim();
				if (string.IsNullOrEmpty(value))
				{
					return null;
				}
				result.Add((markers[i].Field, value));
			}

			return result;
		}

		private static bool TryMapTagToField(string tag, out PlaylistFilterField field)
		{
			switch (tag.ToLowerInvariant())
			{
				case "name":
				case "display":
				case "displayname":
					field = PlaylistFilterField.DisplayName;
					return true;
				case "title":
					field = PlaylistFilterField.Title;
					return true;
				case "artist":
					field = PlaylistFilterField.Artist;
					return true;
				case "album":
					field = PlaylistFilterField.Album;
					return true;
				case "genre":
					field = PlaylistFilterField.Genre;
					return true;
				case "comment":
					field = PlaylistFilterField.Comment;
					return true;
				case "file":
				case "filename":
					field = PlaylistFilterField.Filename;
					return true;
				case "dir":
				case "directory":
				case "folder":
					field = PlaylistFilterField.Directory;
					return true;
				case "path":
					field = PlaylistFilterField.FilePath;
					return true;
				case "ext":
				case "extension":
					field = PlaylistFilterField.Extension;
					return true;
				case "format":
				case "container":
					field = PlaylistFilterField.Format;
					return true;
				case "codec":
				case "vcodec":
				case "video":
					field = PlaylistFilterField.VideoCodec;
					return true;
				case "acodec":
				case "audio":
					field = PlaylistFilterField.AudioCodec;
					return true;
				case "res":
				case "resolution":
					field = PlaylistFilterField.Resolution;
					return true;
				case "meta":
				case "metadata":
				case "tag":
				case "facehash":
				case "scanhash":
					field = PlaylistFilterField.Metadata;
					return true;
				case "subject":
				case "subjects":
				case "person":
				case "people":
				case "face":
				case "faces":
					field = PlaylistFilterField.FaceSubjects;
					return true;
				case "age":
				case "ages":
					field = PlaylistFilterField.FaceAge;
					return true;
				case "gender":
				case "genders":
				case "sex":
					field = PlaylistFilterField.FaceGender;
					return true;
				case "race":
				case "races":
				case "ethnicity":
					field = PlaylistFilterField.FaceRace;
					return true;
				default:
					field = PlaylistFilterField.All;
					return false;
			}
		}

		private static bool MatchesAllFields(VideoFileInfo file, string term, bool includeUncertain)
		{
			foreach (PlaylistFilterField f in Enum.GetValues(typeof(PlaylistFilterField)))
			{
				if (f is PlaylistFilterField.All or PlaylistFilterField.FaceAge or PlaylistFilterField.FaceGender or PlaylistFilterField.FaceRace)
				{
					continue;
				}
				if (MatchesField(file, f, term, includeUncertain)) return true;
			}
			return false;
		}

		private static bool MatchesField(VideoFileInfo file, PlaylistFilterField field, string term, bool includeUncertain = false)
		{
			if (field == PlaylistFilterField.All) return MatchesAllFields(file, term, includeUncertain);
			if (field == PlaylistFilterField.FaceAge) return FaceScanMetadata.MatchesAgeFilter(file, term, includeUncertain);
			if (field == PlaylistFilterField.FaceGender) return FaceScanMetadata.MatchesGenderFilter(file, term, includeUncertain);
			if (field == PlaylistFilterField.FaceRace) return FaceScanMetadata.MatchesRaceFilter(file, term, includeUncertain);
			if (field == PlaylistFilterField.FaceSubjects && FaceScanMetadata.MatchesRaceFilter(file, term, includeUncertain))
			{
				return true;
			}

			var haystack = field switch
			{
				PlaylistFilterField.DisplayName => GetDisplayName(file),
				PlaylistFilterField.Title => file.Title,
				PlaylistFilterField.Artist => file.Artist,
				PlaylistFilterField.Album => file.Album,
				PlaylistFilterField.Genre => file.Genre,
				PlaylistFilterField.Comment => file.Comment,
				PlaylistFilterField.Filename => file.Filename,
				PlaylistFilterField.Directory => file.Directory,
				PlaylistFilterField.FilePath => file.FilePath,
				PlaylistFilterField.Extension => file.Extension,
				PlaylistFilterField.Format => file.FormatName,
				PlaylistFilterField.VideoCodec => file.VideoCodec,
				PlaylistFilterField.AudioCodec => file.AudioCodec,
				PlaylistFilterField.Resolution => file.Resolution,
				PlaylistFilterField.Metadata => FormatMetadata(file),
				PlaylistFilterField.FaceSubjects => FaceScanMetadata.GetSearchableSubjectsText(file),
				_ => string.Empty
			};

			if (haystack.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;

			if (field is PlaylistFilterField.VideoCodec or PlaylistFilterField.AudioCodec or PlaylistFilterField.All)
			{
				if (file.VideoCodec.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
				if (file.AudioCodec.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
			}

			return false;
		}

		private static string GetDisplayName(VideoFileInfo file) =>
			string.IsNullOrWhiteSpace(file.Title) ? file.Filename : file.Title;

		private static string FormatMetadata(VideoFileInfo file) => file.Metadata.Count == 0
			? string.Empty
			: string.Join("; ", file.Metadata.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(kvp => $"{kvp.Key}={kvp.Value}"));

		private static readonly IReadOnlyList<PlaylistColumnSpec> DefaultSpecs = new List<PlaylistColumnSpec>
		{
			new("displayName", "Display Name", 145, f => GetDisplayName(f)),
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

		private static readonly IReadOnlyList<PlaylistColumnSpec> ExtendedSpecs = new List<PlaylistColumnSpec>
		{
			new("displayName", "Display Name", 220, f => GetDisplayName(f)),
			new("title", "Title", 160, f => f.Title),
			new("artist", "Artist", 120, f => f.Artist),
			new("album", "Album", 120, f => f.Album),
			new("genre", "Genre", 100, f => f.Genre),
			new("comment", "Comment", 160, f => f.Comment),
			new("duration", "Duration", 90, f => f.DurationFormatted, (a, b) => a.DurationMs.CompareTo(b.DurationMs)),
			new("durationMs", "Duration (ms)", 100, f => f.DurationMs.ToString(), (a, b) => a.DurationMs.CompareTo(b.DurationMs)),
			new("resolution", "Resolution", 100, f => f.Resolution, (a, b) => a.Width != b.Width ? a.Width.CompareTo(b.Width) : a.Height.CompareTo(b.Height)),
			new("width", "Width", 70, f => f.Width.ToString(), (a, b) => a.Width.CompareTo(b.Width)),
			new("height", "Height", 70, f => f.Height.ToString(), (a, b) => a.Height.CompareTo(b.Height)),
			new("frameRate", "Frame Rate", 90, f => f.FrameRate > 0 ? f.FrameRate.ToString("0.###") : string.Empty, (a, b) => a.FrameRate.CompareTo(b.FrameRate)),
			new("aspectRatio", "Aspect Ratio", 90, f => f.AspectRatio),
			new("pixelFormat", "Pixel Format", 100, f => f.PixelFormat),
			new("format", "Format", 100, f => f.FormatName),
			new("videoCodec", "Video Codec", 110, f => f.VideoCodec),
			new("videoBitrate", "Video Bitrate", 110, f => f.VideoBitrate > 0 ? f.VideoBitrate.ToString() : string.Empty, (a, b) => a.VideoBitrate.CompareTo(b.VideoBitrate)),
			new("hasVideo", "Has Video", 80, f => f.HasVideo ? "Yes" : "No"),
			new("hasAudio", "Has Audio", 80, f => f.HasAudio ? "Yes" : "No"),
			new("audioCodec", "Audio Codec", 110, f => f.AudioCodec),
			new("audioChannels", "Audio Channels", 100, f => f.AudioChannels > 0 ? f.AudioChannels.ToString() : string.Empty, (a, b) => a.AudioChannels.CompareTo(b.AudioChannels)),
			new("audioSampleRate", "Audio Sample Rate", 120, f => f.AudioSampleRate > 0 ? f.AudioSampleRate.ToString() : string.Empty, (a, b) => a.AudioSampleRate.CompareTo(b.AudioSampleRate)),
			new("audioBitrate", "Audio Bitrate", 110, f => f.AudioBitrate > 0 ? f.AudioBitrate.ToString() : string.Empty, (a, b) => a.AudioBitrate.CompareTo(b.AudioBitrate)),
			new("filename", "Filename", 180, f => f.Filename),
			new("extension", "Extension", 90, f => f.Extension),
			new("directory", "Directory", 260, f => f.Directory),
			new("filePath", "File Path", 360, f => f.FilePath),
			new("fileSize", "File Size", 100, f => f.FileSizeFormatted, (a, b) => a.FileSize.CompareTo(b.FileSize)),
			new("fileSizeBytes", "File Size (bytes)", 120, f => f.FileSize.ToString(), (a, b) => a.FileSize.CompareTo(b.FileSize)),
			new("createdUtc", "Created (UTC)", 140, f => f.CreationDate == DateTime.MinValue ? string.Empty : f.CreationDate.ToString("u"), (a, b) => a.CreationDate.CompareTo(b.CreationDate)),
			new("modifiedUtc", "Modified (UTC)", 140, f => f.LastModified == DateTime.MinValue ? string.Empty : f.LastModified.ToString("u"), (a, b) => a.LastModified.CompareTo(b.LastModified)),
			new("accessedUtc", "Accessed (UTC)", 140, f => f.LastAccessed == DateTime.MinValue ? string.Empty : f.LastAccessed.ToString("u"), (a, b) => a.LastAccessed.CompareTo(b.LastAccessed)),
			new("fileHash", "File Hash", 220, f => f.FileHash),
			new("thumbnailPath", "Thumbnail Path", 180, f => f.ThumbnailPath),
			new("lastScannedUtc", "Last Scanned (UTC)", 150, f => f.LastScanned == DateTime.MinValue ? string.Empty : f.LastScanned.ToString("u"), (a, b) => a.LastScanned.CompareTo(b.LastScanned)),
			new("scanCount", "Scan Count", 90, f => f.ScanCount.ToString(), (a, b) => a.ScanCount.CompareTo(b.ScanCount)),
			new("probeError", "Probe Error", 90, f => f.ProbingError ? "Yes" : "No"),
			new("probeErrorMessage", "Probe Error Message", 220, f => f.ProbeErrorMessage),
			new("faceSubjectsCount", "Unique Subjects", 105, f => FaceScanMetadata.GetSubjectCount(f) is var c && c >= 0 ? c.ToString() : string.Empty, (a, b) => FaceScanMetadata.GetSubjectCount(a).CompareTo(FaceScanMetadata.GetSubjectCount(b))),
			new("faceSubjects", "Face Subjects", 420, FaceScanMetadata.GetSubjectsDisplay, CompareFaceSubjects),
			new("faceScanHash", "Face Scan Hash", 180, FaceScanMetadata.GetScanHash),
			new("metadata", "Metadata", 300, FormatMetadata)
		};

		private static readonly Dictionary<string, string> CanonicalColumnKeys = BuildCanonicalColumnKeys();

		private static Dictionary<string, string> BuildCanonicalColumnKeys()
		{
			var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var spec in DefaultSpecs)
			{
				map.TryAdd(spec.Key, spec.Key);
			}
			foreach (var spec in ExtendedSpecs)
			{
				map.TryAdd(spec.Key, spec.Key);
			}
			return map;
		}

		private static int CompareFaceSubjects(VideoFileInfo a, VideoFileInfo b)
		{
			var countCompare = FaceScanMetadata.GetSubjectCount(a).CompareTo(FaceScanMetadata.GetSubjectCount(b));
			return countCompare != 0
				? countCompare
				: string.Compare(FaceScanMetadata.GetSubjectsDisplay(a), FaceScanMetadata.GetSubjectsDisplay(b), StringComparison.OrdinalIgnoreCase);
		}
	}
}
