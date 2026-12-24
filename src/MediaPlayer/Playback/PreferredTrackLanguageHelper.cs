using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	internal sealed record PreferredLanguageOption(string Code, string ResourceKey);

	/// <summary>
	/// Manages global preferred audio and subtitle language defaults applied to unopened files
	/// (without overriding per-file manually picked <see cref="MediaTrackPreference"/> rows).
	/// </summary>
	internal static class PreferredTrackLanguageHelper
	{
		internal const string OffCode = "off";

		internal static readonly IReadOnlyList<PreferredLanguageOption> AudioPresets = new PreferredLanguageOption[]
		{
			new("", "Lang_Default"),
			new("en", "Lang_English"),
			new("es", "Lang_Spanish"),
			new("fr", "Lang_French"),
			new("de", "Lang_German"),
			new("it", "Lang_Italian"),
			new("pt", "Lang_Portuguese"),
			new("ja", "Lang_Japanese"),
			new("ko", "Lang_Korean"),
			new("zh", "Lang_Chinese"),
			new("ru", "Lang_Russian"),
			new("ar", "Lang_Arabic"),
			new("hi", "Lang_Hindi")
		};

		internal static readonly IReadOnlyList<PreferredLanguageOption> SubtitlePresets = new PreferredLanguageOption[]
		{
			new("", "Lang_Default"),
			new(OffCode, "Lang_Off"),
			new("en", "Lang_English"),
			new("es", "Lang_Spanish"),
			new("fr", "Lang_French"),
			new("de", "Lang_German"),
			new("it", "Lang_Italian"),
			new("pt", "Lang_Portuguese"),
			new("ja", "Lang_Japanese"),
			new("ko", "Lang_Korean"),
			new("zh", "Lang_Chinese"),
			new("ru", "Lang_Russian"),
			new("ar", "Lang_Arabic"),
			new("hi", "Lang_Hindi")
		};

		private static readonly Dictionary<string, string[]> AliasesByCode = new(StringComparer.OrdinalIgnoreCase)
		{
			["en"] = new[] { "en", "eng", "english" },
			["es"] = new[] { "es", "spa", "spanish", "español", "espanol" },
			["fr"] = new[] { "fr", "fra", "fre", "french", "français", "francais" },
			["de"] = new[] { "de", "deu", "ger", "german", "deutsch" },
			["it"] = new[] { "it", "ita", "italian", "italiano" },
			["pt"] = new[] { "pt", "por", "portuguese", "português", "portugues" },
			["ja"] = new[] { "ja", "jpn", "japanese", "日本語" },
			["ko"] = new[] { "ko", "kor", "korean", "한국어" },
			["zh"] = new[] { "zh", "zho", "chi", "chinese", "mandarin", "中文" },
			["ru"] = new[] { "ru", "rus", "russian", "русский" },
			["ar"] = new[] { "ar", "ara", "arabic", "العربية" },
			["hi"] = new[] { "hi", "hin", "hindi", "हिन्दी" }
		};

		private static readonly Dictionary<string, string> CanonicalByAlias = BuildCanonicalMap();

		private static Dictionary<string, string> BuildCanonicalMap()
		{
			var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var (canonical, aliases) in AliasesByCode)
			{
				foreach (var alias in aliases)
				{
					map[alias] = canonical;
				}
			}
			return map;
		}

		internal static string SanitizeLanguageCode(string? raw, bool allowOff)
		{
			if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
			var trimmed = raw.Trim().ToLowerInvariant();
			if (string.Equals(trimmed, OffCode, StringComparison.Ordinal))
			{
				return allowOff ? OffCode : string.Empty;
			}
			if (CanonicalByAlias.TryGetValue(trimmed, out var canonical))
			{
				return canonical;
			}
			if (trimmed.Length > 16) return string.Empty;
			for (int i = 0; i < trimmed.Length; i++)
			{
				char ch = trimmed[i];
				bool ok = (ch >= 'a' && ch <= 'z') || ch == '-';
				if (!ok) return string.Empty;
			}
			if (trimmed.StartsWith('-') || trimmed.EndsWith('-')) return string.Empty;
			return trimmed;
		}

		internal static string GetDisplayName(string? code, bool allowOff)
		{
			var clean = SanitizeLanguageCode(code, allowOff);
			var presets = allowOff ? SubtitlePresets : AudioPresets;
			foreach (var opt in presets)
			{
				if (string.Equals(opt.Code, clean, StringComparison.OrdinalIgnoreCase))
				{
					return UiStrings.Get(opt.ResourceKey);
				}
			}
			return string.IsNullOrEmpty(clean) ? UiStrings.Get("Lang_Default") : clean;
		}

		internal static IReadOnlyList<string> GetVlcLanguageAliases(string? code)
		{
			var clean = SanitizeLanguageCode(code, allowOff: false);
			if (string.IsNullOrEmpty(clean)) return Array.Empty<string>();
			if (AliasesByCode.TryGetValue(clean, out var aliases))
			{
				// Prefer 3-letter ISO-639-2/B/T first for MKV/MP4 compatibility, followed by 2-letter and English name.
				return aliases
					.Where(a => a.All(c => c <= 127))
					.OrderByDescending(a => a.Length == 3)
					.ThenByDescending(a => a.Length == 2)
					.ToArray();
			}
			return new[] { clean };
		}

		internal static IReadOnlyList<string> BuildLibVlcMediaOptions(
			string? preferredAudioLang,
			bool hasSavedAudioPref,
			string? preferredSubtitleLang,
			bool hasSavedSubtitlePref)
		{
			var options = new List<string>(2);
			if (!hasSavedAudioPref)
			{
				var audioAliases = GetVlcLanguageAliases(preferredAudioLang);
				if (audioAliases.Count > 0)
				{
					options.Add($":audio-language={string.Join(',', audioAliases)}");
				}
			}

			if (!hasSavedSubtitlePref)
			{
				var cleanSub = SanitizeLanguageCode(preferredSubtitleLang, allowOff: true);
				if (!string.IsNullOrEmpty(cleanSub) && !string.Equals(cleanSub, OffCode, StringComparison.Ordinal))
				{
					var subAliases = GetVlcLanguageAliases(cleanSub);
					if (subAliases.Count > 0)
					{
						options.Add($":sub-language={string.Join(',', subAliases)}");
					}
				}
			}

			return options;
		}

		internal static int? ResolveTrackIdByLanguage(
			IReadOnlyList<MediaTrackInfo>? tracks,
			string? preferredLang,
			bool allowOff)
		{
			var clean = SanitizeLanguageCode(preferredLang, allowOff);
			if (string.IsNullOrEmpty(clean))
			{
				return null;
			}
			if (allowOff && string.Equals(clean, OffCode, StringComparison.Ordinal))
			{
				return -1;
			}
			if (tracks == null || tracks.Count == 0)
			{
				return null;
			}

			var targetAliases = GetAliasSet(clean);
			int? partial = null;
			foreach (var track in tracks)
			{
				if (track.Id < 0 || !TrackNameMatchesAnyAlias(track.Name, targetAliases)) continue;
				if (!IsPartialTrackName(track.Name)) return track.Id;
				partial ??= track.Id;
			}

			return partial;
		}

		/// <summary>Puts the subtitle files in the preferred language first; the first file is the one that is shown.</summary>
		internal static List<string> OrderSidecarsByLanguage(IReadOnlyList<string> sidecars, string videoFilePath, string? preferredLang)
		{
			var clean = SanitizeLanguageCode(preferredLang, allowOff: true);
			if (sidecars.Count < 2 || clean.Length == 0 || clean == OffCode) return sidecars.ToList();

			var aliases = GetAliasSet(clean);
			int videoStemLength = Path.GetFileNameWithoutExtension(videoFilePath).Length;
			int Rank(string sidecar)
			{
				var stem = Path.GetFileNameWithoutExtension(sidecar);
				var suffix = stem.Substring(Math.Min(videoStemLength, stem.Length));
				if (!suffix.Split('.', '-', '_', ' ', '(', ')', '[', ']').Any(aliases.Contains)) return 2;
				return IsPartialTrackName(suffix) ? 1 : 0;
			}
			return sidecars.OrderBy(Rank).ToList();
		}

		private static HashSet<string> GetAliasSet(string cleanCode) =>
			new(AliasesByCode.TryGetValue(cleanCode, out var known) ? known : new[] { cleanCode }, StringComparer.OrdinalIgnoreCase);

		// Tracks in the right language that do not carry the whole dialogue: they are used only when there is no other.
		private static readonly string[] PartialTrackWords =
		{
			"commentary", "commentaire", "comentario", "kommentar", "forced", "signs", "songs", "descriptive", "description"
		};

		private static bool IsPartialTrackName(string? trackName) =>
			trackName != null && PartialTrackWords.Any(word => trackName.Contains(word, StringComparison.OrdinalIgnoreCase));

		private static bool TrackNameMatchesAnyAlias(string? trackName, HashSet<string> aliases)
		{
			if (string.IsNullOrWhiteSpace(trackName)) return false;

			// LibVLC writes the language last and in brackets: "English HI - [English]". Then the title does not
			// count, because short words in it look like language codes ("HI" is not Hindi there).
			const string languageStart = " - [";
			int open = trackName.LastIndexOf(languageStart, StringComparison.Ordinal);
			if (open >= 0 && trackName.EndsWith(']'))
			{
				open += languageStart.Length;
				return aliases.Contains(trackName.Substring(open, trackName.Length - open - 1).Trim());
			}

			// In a free title only a language's name counts, because its code can be a word: "Make it loud",
			// "Comentado por el director". A code counts when it is the whole title or stands in brackets.
			if (aliases.Contains(trackName.Trim())) return true;
			int len = trackName.Length;
			int start = -1;
			for (int i = 0; i <= len; i++)
			{
				bool isWordChar = i < len && char.IsLetter(trackName[i]);
				if (isWordChar && start < 0)
				{
					start = i;
				}
				else if (!isWordChar && start >= 0)
				{
					var token = trackName.AsSpan(start, i - start);
					bool inBrackets = start > 0 && i < len && trackName[start - 1] is '[' or '(' && trackName[i] is ']' or ')';
					foreach (var alias in aliases)
					{
						bool isCode = alias.Length <= 3 && char.IsAscii(alias[0]);
						if ((!isCode || inBrackets) && token.Equals(alias.AsSpan(), StringComparison.OrdinalIgnoreCase))
						{
							return true;
						}
					}
					start = -1;
				}
			}
			return false;
		}
	}
}
