using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MediaPlayer.Resources;
using Newtonsoft.Json;

namespace MediaPlayer
{
	/// <summary>One bookmark exported alongside a playlist entry.</summary>
	internal sealed class PlaylistBookmarkEntry
	{
		public string Name { get; set; } = string.Empty;
		public long PositionMs { get; set; }
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public string? CreatedUtc { get; set; }
	}

	/// <summary>Bookmarks and optional content fingerprint exported for one playlist file.</summary>
	internal sealed class PlaylistFileBookmarks
	{
		public string ContentFingerprint { get; set; } = string.Empty;
		public List<PlaylistBookmarkEntry> Bookmarks { get; set; } = new();
	}

	/// <summary>One entry read from or written to a playlist file. Paths are absolute after loading.</summary>
	internal sealed class PlaylistEntry
	{
		public string FilePath { get; set; } = string.Empty;
		public string Title { get; set; } = string.Empty;
		public string Artist { get; set; } = string.Empty;
		public string Album { get; set; } = string.Empty;
		public string Genre { get; set; } = string.Empty;
		public string Comment { get; set; } = string.Empty;
		public long DurationMs { get; set; }
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public Dictionary<string, string>? Metadata { get; set; }
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public string? ContentFingerprint { get; set; }
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public List<PlaylistBookmarkEntry>? Bookmarks { get; set; }
	}

	internal readonly record struct PlaylistLoadResult(List<PlaylistEntry> Entries, bool Truncated);

	/// <summary>Reads and writes M3U/M3U8, XSPF, and JSON playlists.</summary>
	internal static class PlaylistFiles
	{
		public const long MaxFileBytes = 16L * 1024 * 1024;
		public const int MaxEntries = 100_000;
		private const string LocalizedUserMessageKey = "MediaPlayer.LocalizedUserMessage";

		private static T WithLocalizedUserMessage<T>(T exception, string localizedMessage) where T : Exception
		{
			exception.Data[LocalizedUserMessageKey] = localizedMessage;
			return exception;
		}

		internal static bool TryGetLocalizedUserMessage(Exception? ex, out string message)
		{
			if (ex?.Data[LocalizedUserMessageKey] is string localized && !string.IsNullOrWhiteSpace(localized))
			{
				message = localized;
				return true;
			}
			message = string.Empty;
			return false;
		}

		private static NotSupportedException CreateUnsupportedFormatException(string ext)
		{
			var msg = UiStrings.Format("Playlist_UnsupportedFormat", ext);
			return WithLocalizedUserMessage(new NotSupportedException(msg), msg);
		}

		public static string OpenDialogFilter =>
			$"{UiStrings.Get("Filter_PlaylistsAll")} (*.m3u8;*.m3u;*.xspf;*.json)|*.m3u8;*.m3u;*.xspf;*.json|" +
			$"{UiStrings.Get("Filter_PlaylistM3u")} (*.m3u8;*.m3u)|*.m3u8;*.m3u|{UiStrings.Get("Filter_PlaylistXspf")} (*.xspf)|*.xspf|{UiStrings.Get("Filter_PlaylistJson")} (*.json)|*.json";

		public static string SaveDialogFilter =>
			$"{UiStrings.Get("Filter_PlaylistM3u8")} (*.m3u8)|*.m3u8|{UiStrings.Get("Filter_PlaylistM3u")} (*.m3u)|*.m3u|{UiStrings.Get("Filter_PlaylistXspf")} (*.xspf)|*.xspf|{UiStrings.Get("Filter_PlaylistJson")} (*.json)|*.json";

		private static readonly XNamespace XspfNamespace = "http://xspf.org/ns/0/";
		internal const string MediaPlayerXspfExtensionApp = "https://github.com/mkduncan/Media-Player/ns/xspf/1";
		internal static readonly XNamespace MediaPlayerXspfNamespace = MediaPlayerXspfExtensionApp;

		public static bool IsSupportedExtension(string filePath) =>
			Path.GetExtension(filePath).ToLowerInvariant() is ".m3u" or ".m3u8" or ".xspf" or ".json";

		/// <summary>Loads a playlist. Throws <see cref="NotSupportedException"/> for unknown formats and
		/// <see cref="InvalidDataException"/> for files over <see cref="MaxFileBytes"/>.</summary>
		public static List<PlaylistEntry> Load(string filePath) => LoadWithReport(filePath).Entries;

		/// <summary>Loads a playlist and reports whether reading stopped at <see cref="MaxEntries"/>.</summary>
		public static PlaylistLoadResult LoadWithReport(string filePath)
		{
			var info = new FileInfo(filePath);
			if (!info.Exists)
			{
				var msg = UiStrings.Get("Playlist_FileNotFound");
				throw WithLocalizedUserMessage(new FileNotFoundException(msg, filePath), msg);
			}
			if (info.Length > MaxFileBytes)
			{
				var msg = UiStrings.Format("Playlist_FileTooLarge", info.Length / (1024 * 1024), MaxFileBytes / (1024 * 1024));
				throw WithLocalizedUserMessage(new InvalidDataException(msg), msg);
			}

			var baseDir = info.DirectoryName ?? string.Empty;
			var bytes = File.ReadAllBytes(filePath);
			return Path.GetExtension(filePath).ToLowerInvariant() switch
			{
				".m3u" or ".m3u8" => ParseM3uWithReport(DecodeText(bytes), baseDir),
				".xspf" => ParseXspfWithReport(bytes, baseDir),
				".json" => ParseJsonWithReport(DecodeText(bytes), baseDir),
				_ when LooksLikeM3u(bytes) => ParseM3uWithReport(DecodeText(bytes), baseDir),
				var ext => throw CreateUnsupportedFormatException(ext)
			};
		}

		/// <summary>Writes the playlist in the format named by the extension. The file is written to a temp
		/// sibling first and moved into place, so a failed save never destroys an existing playlist.
		/// Enforces <see cref="MaxEntries"/> and <see cref="MaxFileBytes"/> so saved files can always be reopened,
		/// and omits <c>face_*</c> metadata tags unless <paramref name="includeFaceMetadata"/> is explicitly true.</summary>
		public static void Save(
			string filePath,
			IReadOnlyList<VideoFileInfo> files,
			bool includeFaceMetadata = false,
			IReadOnlyDictionary<string, PlaylistFileBookmarks>? bookmarksByPath = null)
		{
			if (files.Count > MaxEntries)
			{
				var msg = UiStrings.Format("Playlist_TooManyEntries", files.Count, MaxEntries);
				throw WithLocalizedUserMessage(new InvalidDataException(msg), msg);
			}

			var tempPath = filePath + ".tmp";
			try
			{
				var ext = Path.GetExtension(filePath).ToLowerInvariant();
				switch (ext)
				{
					case ".xspf":
						using (var stream = File.Create(tempPath))
						{
							BuildXspf(files, bookmarksByPath).Save(stream);
						}
						break;
					case ".json":
						var json = BuildJson(files, includeFaceMetadata, indented: files.Count <= 2_000, includeMetadata: true, bookmarksByPath: bookmarksByPath);
						File.WriteAllText(tempPath, json, new UTF8Encoding(false));
						if (new FileInfo(tempPath).Length > MaxFileBytes && files.Count <= 2_000)
						{
							// D-19: Retry compact JSON (no indentation) without silently dropping metadata;
							// if still above 16 MB, the MaxFileBytes check below throws InvalidDataException.
							var compactJson = BuildJson(files, includeFaceMetadata, indented: false, includeMetadata: true, bookmarksByPath: bookmarksByPath);
							File.WriteAllText(tempPath, compactJson, new UTF8Encoding(false));
						}
						break;
					default:
						File.WriteAllText(tempPath, BuildM3u(files), new UTF8Encoding(false));
						break;
				}

				var writtenBytes = new FileInfo(tempPath).Length;
				if (writtenBytes > MaxFileBytes)
				{
					var msg = UiStrings.Format("Playlist_ExportTooLarge", writtenBytes / (1024 * 1024.0), MaxFileBytes / (1024 * 1024));
					throw WithLocalizedUserMessage(new InvalidDataException(msg), msg);
				}

				File.Move(tempPath, filePath, overwrite: true);
			}
			finally
			{
				if (File.Exists(tempPath)) File.Delete(tempPath);
			}
		}

		internal static List<PlaylistEntry> ParseM3u(string text, string baseDir) =>
			ParseM3uWithReport(text, baseDir).Entries;

		internal static PlaylistLoadResult ParseM3uWithReport(string text, string baseDir)
		{
			var entries = new List<PlaylistEntry>();
			bool truncated = false;
			string? pendingTitle = null;
			long pendingDurationMs = 0;
			foreach (var rawLine in text.Split('\n'))
			{
				var line = rawLine.Trim();
				if (line.Length == 0) continue;
				if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
				{
					var parts = line.Substring(8).Split(',', 2);
					if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds > 0)
					{
						var ms = seconds * 1000.0;
						pendingDurationMs = ms >= VideoFileInfo.MaxSafeDurationMs
							? VideoFileInfo.MaxSafeDurationMs
							: (long)ms;
					}
					if (parts.Length > 1) pendingTitle = parts[1].Trim();
				}
				else if (!line.StartsWith('#'))
				{
					if (TryResolveLocation(line, baseDir, out var path))
					{
						if (entries.Count >= MaxEntries)
						{
							truncated = true;
							break;
						}
						entries.Add(new PlaylistEntry
						{
							FilePath = path,
							Title = pendingTitle ?? string.Empty,
							DurationMs = pendingDurationMs
						});
					}
					pendingTitle = null;
					pendingDurationMs = 0;
				}
			}
			return new PlaylistLoadResult(entries, truncated);
		}

		internal static List<PlaylistEntry> ParseXspf(byte[] content, string baseDir) =>
			ParseXspfWithReport(content, baseDir).Entries;

		internal static PlaylistLoadResult ParseXspfWithReport(byte[] content, string baseDir)
		{
			var settings = new XmlReaderSettings
			{
				DtdProcessing = DtdProcessing.Prohibit,
				XmlResolver = null,
				MaxCharactersFromEntities = 0,
				IgnoreComments = true
			};
			XDocument doc;
			using (var stream = new MemoryStream(content, writable: false))
			using (var reader = XmlReader.Create(stream, settings))
			{
				doc = XDocument.Load(reader);
			}

			var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
			var entries = new List<PlaylistEntry>();
			bool truncated = false;
			foreach (var track in doc.Descendants(ns + "track"))
			{
				var location = track.Element(ns + "location")?.Value;
				if (location == null || !TryResolveLocation(location, baseDir, out var path, uriEscaped: true)) continue;
				if (entries.Count >= MaxEntries)
				{
					truncated = true;
					break;
				}

				long.TryParse(track.Element(ns + "duration")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var durationMs);
				var (xspfFp, xspfBookmarks) = ParseXspfBookmarks(track, ns);
				entries.Add(new PlaylistEntry
				{
					FilePath = path,
					Title = track.Element(ns + "title")?.Value ?? string.Empty,
					Artist = track.Element(ns + "creator")?.Value ?? string.Empty,
					Album = track.Element(ns + "album")?.Value ?? string.Empty,
					Comment = track.Element(ns + "annotation")?.Value ?? string.Empty,
					DurationMs = Math.Clamp(durationMs, 0, VideoFileInfo.MaxSafeDurationMs),
					ContentFingerprint = xspfFp,
					Bookmarks = xspfBookmarks
				});
			}
			return new PlaylistLoadResult(entries, truncated);
		}

		internal static List<PlaylistEntry> ParseJson(string json, string baseDir) =>
			ParseJsonWithReport(json, baseDir).Entries;

		internal static PlaylistLoadResult ParseJsonWithReport(string json, string baseDir)
		{
			var parsed = JsonConvert.DeserializeObject<List<PlaylistEntry?>>(json, new JsonSerializerSettings
			{
				TypeNameHandling = TypeNameHandling.None,
				MaxDepth = 8
			}) ?? new List<PlaylistEntry?>();

			var entries = new List<PlaylistEntry>();
			bool truncated = false;
			foreach (var entry in parsed)
			{
				if (entry == null || !TryResolveLocation(entry.FilePath ?? string.Empty, baseDir, out var path)) continue;
				if (entries.Count >= MaxEntries)
				{
					truncated = true;
					break;
				}
				var sanitizedBookmarks = SanitizeBookmarkEntries(entry.Bookmarks);
				var sanitizedFp = sanitizedBookmarks != null && !string.IsNullOrWhiteSpace(entry.ContentFingerprint)
					? entry.ContentFingerprint.Trim()
					: null;
				entries.Add(new PlaylistEntry
				{
					FilePath = path,
					Title = entry.Title ?? string.Empty,
					Artist = entry.Artist ?? string.Empty,
					Album = entry.Album ?? string.Empty,
					Genre = entry.Genre ?? string.Empty,
					Comment = entry.Comment ?? string.Empty,
					DurationMs = Math.Clamp(entry.DurationMs, 0, VideoFileInfo.MaxSafeDurationMs),
					Metadata = entry.Metadata is { Count: > 0 } ? new Dictionary<string, string>(entry.Metadata) : null,
					ContentFingerprint = sanitizedFp,
					Bookmarks = sanitizedBookmarks
				});
			}
			return new PlaylistLoadResult(entries, truncated);
		}

		internal static string BuildM3u(IReadOnlyList<VideoFileInfo> files)
		{
			var sb = new StringBuilder("#EXTM3U\r\n");
			foreach (var file in files)
			{
				var seconds = file.DurationMs > 0 ? file.DurationMs / 1000 : -1;
				var title = (string.IsNullOrWhiteSpace(file.Title) ? file.Filename : file.Title).Replace('\r', ' ').Replace('\n', ' ');
				sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:{seconds},{title}\r\n");
				sb.Append(file.FilePath).Append("\r\n");
			}
			return sb.ToString();
		}

		internal static XDocument BuildXspf(
			IReadOnlyList<VideoFileInfo> files,
			IReadOnlyDictionary<string, PlaylistFileBookmarks>? bookmarksByPath = null)
		{
			var ns = XspfNamespace;
			var mpNs = MediaPlayerXspfNamespace;
			return new XDocument(
				new XDeclaration("1.0", "utf-8", null),
				new XElement(ns + "playlist",
					new XAttribute("version", "1"),
					new XElement(ns + "trackList",
						files.Select(file =>
						{
							var location = PathValidator.TryCreateFileUri(file.FilePath, out var uri)
								? uri.AbsoluteUri
								: file.FilePath;
							var title = string.IsNullOrWhiteSpace(file.Title) ? file.Filename : file.Title;
							XElement? extensionEl = null;
							if (bookmarksByPath != null &&
								bookmarksByPath.TryGetValue(file.FilePath, out var bmGroup) &&
								bmGroup.Bookmarks.Count > 0)
							{
								var fp = string.IsNullOrWhiteSpace(bmGroup.ContentFingerprint) ? null : XmlSafe(bmGroup.ContentFingerprint.Trim());
								var bookmarksEl = new XElement(mpNs + "bookmarks",
									new XAttribute(XNamespace.Xmlns + "mp", MediaPlayerXspfExtensionApp),
									fp != null ? new XAttribute("fingerprint", fp) : null,
									bmGroup.Bookmarks.Select(bm =>
									{
										long posMs = Math.Clamp(bm.PositionMs, 0L, VideoFileInfo.MaxSafeDurationMs);
										var created = string.IsNullOrWhiteSpace(bm.CreatedUtc) ? null : XmlSafe(bm.CreatedUtc.Trim());
										return new XElement(mpNs + "bookmark",
											new XAttribute("positionMs", posMs.ToString(CultureInfo.InvariantCulture)),
											created != null ? new XAttribute("createdUtc", created) : null,
											XmlSafe(BookmarkHelper.SanitizeName(bm.Name, posMs)));
									}));
								extensionEl = new XElement(ns + "extension",
									new XAttribute("application", MediaPlayerXspfExtensionApp),
									bookmarksEl);
							}
							return new XElement(ns + "track",
								new XElement(ns + "location", location),
								new XElement(ns + "title", XmlSafe(title)),
								string.IsNullOrWhiteSpace(file.Artist) ? null : new XElement(ns + "creator", XmlSafe(file.Artist)),
								string.IsNullOrWhiteSpace(file.Album) ? null : new XElement(ns + "album", XmlSafe(file.Album)),
								string.IsNullOrWhiteSpace(file.Comment) ? null : new XElement(ns + "annotation", XmlSafe(file.Comment)),
								file.DurationMs > 0 ? new XElement(ns + "duration", file.DurationMs) : null,
								extensionEl);
						}))));
		}

		private static (string? Fingerprint, List<PlaylistBookmarkEntry>? Bookmarks) ParseXspfBookmarks(XElement track, XNamespace xspfNs)
		{
			var mpNs = MediaPlayerXspfNamespace;
			List<PlaylistBookmarkEntry>? bookmarks = null;
			string? fingerprint = null;
			foreach (var ext in track.Elements(xspfNs + "extension"))
			{
				if (!string.Equals((string?)ext.Attribute("application"), MediaPlayerXspfExtensionApp, StringComparison.Ordinal))
				{
					continue;
				}
				var group = ext.Element(mpNs + "bookmarks");
				if (group == null) continue;
				var rawFp = (string?)group.Attribute("fingerprint");
				if (fingerprint == null && !string.IsNullOrWhiteSpace(rawFp))
				{
					fingerprint = rawFp.Trim();
				}
				foreach (var el in group.Elements(mpNs + "bookmark"))
				{
					var posRaw = (string?)el.Attribute("positionMs");
					if (!long.TryParse(posRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawPos))
					{
						continue;
					}
					long posMs = Math.Clamp(rawPos, 0L, VideoFileInfo.MaxSafeDurationMs);
					var createdRaw = (string?)el.Attribute("createdUtc");
					bookmarks ??= new List<PlaylistBookmarkEntry>();
					bookmarks.Add(new PlaylistBookmarkEntry
					{
						Name = BookmarkHelper.SanitizeName(el.Value, posMs),
						PositionMs = posMs,
						CreatedUtc = string.IsNullOrWhiteSpace(createdRaw) ? null : createdRaw.Trim()
					});
				}
			}
			return bookmarks != null ? (fingerprint, bookmarks) : (null, null);
		}

		private static List<PlaylistBookmarkEntry>? SanitizeBookmarkEntries(List<PlaylistBookmarkEntry>? raw)
		{
			if (raw == null || raw.Count == 0) return null;
			var result = new List<PlaylistBookmarkEntry>(raw.Count);
			for (int i = 0; i < raw.Count; i++)
			{
				var item = raw[i];
				if (item == null) continue;
				long posMs = Math.Clamp(item.PositionMs, 0L, VideoFileInfo.MaxSafeDurationMs);
				result.Add(new PlaylistBookmarkEntry
				{
					Name = BookmarkHelper.SanitizeName(item.Name, posMs),
					PositionMs = posMs,
					CreatedUtc = string.IsNullOrWhiteSpace(item.CreatedUtc) ? null : item.CreatedUtc.Trim()
				});
			}
			return result.Count > 0 ? result : null;
		}

		/// <summary>Drops characters XML 1.0 cannot represent (control characters from tag metadata),
		/// which would otherwise make the whole save throw.</summary>
		internal static string XmlSafe(string text)
		{
			if (text.All(XmlConvert.IsXmlChar)) return text;
			var sb = new StringBuilder(text.Length);
			for (int i = 0; i < text.Length; i++)
			{
				if (XmlConvert.IsXmlChar(text[i]))
				{
					sb.Append(text[i]);
				}
				else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
				{
					sb.Append(text[i]).Append(text[i + 1]);
					i++;
				}
			}
			return sb.ToString();
		}

		internal static string BuildJson(
			IReadOnlyList<VideoFileInfo> files,
			bool includeFaceMetadata = false,
			bool indented = true,
			bool includeMetadata = true,
			IReadOnlyDictionary<string, PlaylistFileBookmarks>? bookmarksByPath = null) =>
			JsonConvert.SerializeObject(files.Select(f =>
			{
				Dictionary<string, string>? exportedMeta = null;
				if (includeMetadata)
				{
					var filtered = includeFaceMetadata
						? new Dictionary<string, string>(f.Metadata)
						: f.Metadata
							.Where(kv => !FaceAnalysis.FaceScanMetadata.IsFaceMetadataKey(kv.Key))
							.ToDictionary(kv => kv.Key, kv => kv.Value);
					if (filtered.Count > 0) exportedMeta = filtered;
				}
				string? exportedFp = null;
				List<PlaylistBookmarkEntry>? exportedBookmarks = null;
				if (bookmarksByPath != null &&
					bookmarksByPath.TryGetValue(f.FilePath, out var bmGroup))
				{
					exportedBookmarks = SanitizeBookmarkEntries(bmGroup.Bookmarks);
					exportedFp = exportedBookmarks != null && !string.IsNullOrWhiteSpace(bmGroup.ContentFingerprint)
						? bmGroup.ContentFingerprint.Trim()
						: null;
				}
				return new PlaylistEntry
				{
					FilePath = f.FilePath,
					Title = string.IsNullOrWhiteSpace(f.Title) ? f.Filename : f.Title,
					Artist = f.Artist,
					Album = f.Album,
					Genre = f.Genre,
					Comment = f.Comment,
					DurationMs = f.DurationMs,
					Metadata = exportedMeta,
					ContentFingerprint = exportedFp,
					Bookmarks = exportedBookmarks
				};
			}), indented ? Newtonsoft.Json.Formatting.Indented : Newtonsoft.Json.Formatting.None);

		/// <summary>Resolves a playlist location (absolute local path, relative path, or hostless file:/// URI)
		/// to an absolute local filesystem path. UNC paths, <c>file://host</c> URIs, device/extended paths
		/// (<c>\\.\</c>, <c>\\?\</c>), and network stream schemes are rejected before any filesystem access.</summary>
		/// <param name="uriEscaped">True for XSPF, whose relative locations are URI references
		/// (<c>My%20Clip.mp4</c>); M3U and JSON paths are literal and may legitimately contain '%'.</param>
		internal static bool TryResolveLocation(string location, string baseDir, out string path, bool uriEscaped = false)
		{
			path = string.Empty;
			location = location.Trim();
			if (location.Length == 0) return false;
			if (PathValidator.IsNonLocalOrDevicePrefix(location)) return false;

			if (uriEscaped && !location.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && location.Contains('%'))
			{
				try
				{
					location = Uri.UnescapeDataString(location).Trim();
				}
				catch (UriFormatException)
				{
					return false;
				}
				if (location.Length == 0 || PathValidator.IsNonLocalOrDevicePrefix(location)) return false;
			}

			if (Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Scheme.Length > 1)
			{
				return PathValidator.TryGetLocalFilePath(location, out path);
			}

			// IsPathFullyQualified, not IsPathRooted: "\clip.mp4" and "C:clip.mp4" are relative to the playlist.
			if (!Path.IsPathFullyQualified(location))
			{
				if (baseDir.Length == 0)
				{
					return PathValidator.TryGetLocalFilePath(location, out path);
				}
				if (!PathValidator.IsLocalAbsolutePath(baseDir))
				{
					return false;
				}
				string combined;
				try
				{
					// Resolves "\x" against the playlist's drive and "..\x" against its folder.
					combined = Path.GetFullPath(location, baseDir);
				}
				catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
				{
					return false;
				}
				if (!PathValidator.TryGetLocalFilePath(combined, out path)) return false;
				return true;
			}

			return PathValidator.TryGetLocalFilePath(location, out path);
		}

		/// <summary>Decodes UTF-8 (with or without BOM) and UTF-16 with BOM; legacy .m3u files that are not
		/// valid UTF-8 are read as Latin-1 so every byte still maps to a character.</summary>
		internal static string DecodeText(byte[] bytes)
		{
			if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
			{
				using var reader = new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true);
				return reader.ReadToEnd();
			}
			var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
			try
			{
				return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, offset, bytes.Length - offset);
			}
			catch (DecoderFallbackException)
			{
				return Encoding.Latin1.GetString(bytes);
			}
		}

		private static bool LooksLikeM3u(byte[] bytes)
		{
			var head = DecodeText(bytes.AsSpan(0, Math.Min(bytes.Length, 64)).ToArray()).TrimStart('﻿', ' ', '\t', '\r', '\n');
			return head.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase);
		}
	}
}
