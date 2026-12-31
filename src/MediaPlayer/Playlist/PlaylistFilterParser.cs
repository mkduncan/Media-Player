using System;
using System.Collections.Generic;
using System.Linq;
using MediaPlayer.FaceAnalysis;

namespace MediaPlayer
{
	internal static class PlaylistFilterParser
	{
		internal static bool MatchesFilter(VideoFileInfo file, string? filterText, PlaylistFilterField field)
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
			var before = text[..idx].Trim().TrimEnd(';').Trim();
			var after = text[(idx + "include:uncertain".Length)..].Trim().TrimStart(';').Trim();
			return $"{before} {after}".Trim();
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
			int tokenStart = -1;
			for (int i = 0; i <= text.Length; i++)
			{
				bool isSeparator = i == text.Length || char.IsWhiteSpace(text[i]);
				if (!isSeparator)
				{
					if (tokenStart < 0) tokenStart = i;
					continue;
				}
				if (tokenStart >= 0)
				{
					int colon = text.IndexOf(':', tokenStart, i - tokenStart);
					if (colon > tokenStart && TryMapTagToField(text[tokenStart..colon], out var mapped))
					{
						markers.Add((tokenStart, colon, mapped));
					}
					tokenStart = -1;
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
				case "seen":
				case "watched":
					field = PlaylistFilterField.Watched;
					return true;
				case "played":
				case "lastplayed":
					field = PlaylistFilterField.LastPlayed;
					return true;
				default:
					field = PlaylistFilterField.All;
					return false;
			}
		}

		private static readonly PlaylistFilterField[] AllSearchableFields =
		{
			PlaylistFilterField.DisplayName,
			PlaylistFilterField.Title,
			PlaylistFilterField.Artist,
			PlaylistFilterField.Album,
			PlaylistFilterField.Genre,
			PlaylistFilterField.Comment,
			PlaylistFilterField.Filename,
			PlaylistFilterField.Directory,
			PlaylistFilterField.FilePath,
			PlaylistFilterField.Extension,
			PlaylistFilterField.Format,
			PlaylistFilterField.VideoCodec,
			PlaylistFilterField.AudioCodec,
			PlaylistFilterField.Resolution,
			PlaylistFilterField.Metadata,
			PlaylistFilterField.FaceSubjects
		};

		private static bool MatchesAllFields(VideoFileInfo file, string term, bool includeUncertain)
		{
			foreach (var f in AllSearchableFields)
			{
				if (MatchesField(file, f, term, includeUncertain)) return true;
			}
			return false;
		}

		private static bool MatchesField(VideoFileInfo file, PlaylistFilterField field, string term, bool includeUncertain = false)
		{
			if (field == PlaylistFilterField.FaceAge) return FaceScanMetadata.MatchesAgeFilter(file, term, includeUncertain);
			if (field == PlaylistFilterField.FaceGender) return FaceScanMetadata.MatchesGenderFilter(file, term, includeUncertain);
			if (field == PlaylistFilterField.FaceRace) return FaceScanMetadata.MatchesRaceFilter(file, term, includeUncertain);
			if (field == PlaylistFilterField.Watched) return PlaylistWatchColumns.MatchesState(file, term);
			if (field == PlaylistFilterField.LastPlayed) return PlaylistWatchColumns.MatchesLastPlayed(file, term, DateTime.Today);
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

			if (field is PlaylistFilterField.VideoCodec or PlaylistFilterField.AudioCodec)
			{
				if (file.VideoCodec.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
				if (file.AudioCodec.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
			}

			return false;
		}

		internal static string GetDisplayName(VideoFileInfo file) =>
			string.IsNullOrWhiteSpace(file.Title) ? file.Filename : file.Title;

		internal static string FormatMetadata(VideoFileInfo file) =>
			string.Join("; ", file.Metadata.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(kvp => $"{kvp.Key}={kvp.Value}"));
	}
}
