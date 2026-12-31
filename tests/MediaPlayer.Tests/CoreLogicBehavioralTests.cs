using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class CoreLogicBehavioralTests
	{
		private static float[] MakeEmbedding(int seed, float dominantAngle = 0f, int dims = 8)
		{
			var v = new float[dims];
			v[0] = MathF.Cos(dominantAngle);
			v[1] = MathF.Sin(dominantAngle);
			for (int i = 2; i < dims; i++)
			{
				v[i] = ((seed * (i + 3)) % 7) * 0.01f;
			}
			float norm = MathF.Sqrt(v.Sum(x => x * x));
			for (int i = 0; i < dims; i++) v[i] /= norm;
			return v;
		}

		// ================================================================
		// PlaylistColumns & PlaylistExtendedColumns contract catalogs
		// ================================================================

		[Fact]
		public void PlaylistColumns_DefaultCatalog_ExposesAllExpectedColumnsAndComparers()
		{
			var specs = PlaylistColumns.GetSpecs(extended: false);
			var actualPairs = specs.Select(s => (s.Key, s.Header)).ToArray();

			var expectedPairs = new (string Key, string Header)[]
			{
				("displayName", "Display Name"),
				("duration", "Duration"),
				("resolution", "Resolution"),
				("hasAudio", "Has Audio"),
				("watched", "Seen"),
				("lastPlayed", "Last played"),
				("videoCodec", "Video Codec"),
				("audioCodec", "Audio Codec"),
				("fileSize", "File Size"),
				("title", "Title"),
				("artist", "Artist"),
				("album", "Album"),
				("genre", "Genre"),
				("comment", "Comment"),
				("frameRate", "Frame Rate"),
				("format", "Format"),
				("filename", "Filename"),
				("extension", "Extension"),
				("directory", "Directory"),
				("faceSubjects", "Face Subjects"),
				("probeError", "Probe Error")
			};

			Assert.Equal(expectedPairs, actualPairs);

			// Canonicalization uses the populated DefaultSpecs map
			Assert.Equal("resolution", PlaylistColumns.TryCanonicalizeColumnKey("RESOLUTION"));
			Assert.Equal("filePath", PlaylistColumns.TryCanonicalizeColumnKey("FILEPATH"));
			Assert.Null(PlaylistColumns.TryCanonicalizeColumnKey("not_a_column"));

			// Resolution sorts by width first, even when the narrower clip is taller
			int resIdx = PlaylistColumns.IndexOfKey("resolution", extended: false);
			var wideShort = new VideoFileInfo { FilePath = @"C:\a.mp4", Width = 1920, Height = 720 };
			var narrowTall = new VideoFileInfo { FilePath = @"C:\b.mp4", Width = 1280, Height = 1080 };
			Assert.True(PlaylistColumns.Compare(wideShort, narrowTall, resIdx, extended: false, SortOrder.Ascending) > 0);
			Assert.True(PlaylistColumns.Compare(narrowTall, wideShort, resIdx, extended: false, SortOrder.Ascending) < 0);

			// Face subjects comparator breaks ties by subject count before alphabetical name
			int faceIdx = PlaylistColumns.IndexOfKey("faceSubjects", extended: false);
			var oneSubj = new VideoFileInfo
			{
				FilePath = @"C:\1.mp4",
				Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
				{
					[FaceScanMetadata.SubjectsCountKey] = "1",
					[FaceScanMetadata.SubjectsSummaryKey] = "Zoe"
				}
			};
			var twoSubj = new VideoFileInfo
			{
				FilePath = @"C:\2.mp4",
				Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
				{
					[FaceScanMetadata.SubjectsCountKey] = "2",
					[FaceScanMetadata.SubjectsSummaryKey] = "Ada, Bob"
				}
			};
			var oneSubjAlpha = new VideoFileInfo
			{
				FilePath = @"C:\3.mp4",
				Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
				{
					[FaceScanMetadata.SubjectsCountKey] = "1",
					[FaceScanMetadata.SubjectsSummaryKey] = "Ada"
				}
			};
			Assert.True(PlaylistColumns.Compare(oneSubj, twoSubj, faceIdx, extended: false, SortOrder.Ascending) < 0);
			Assert.True(PlaylistColumns.Compare(oneSubjAlpha, oneSubj, faceIdx, extended: false, SortOrder.Ascending) < 0);
		}

		[Fact]
		public void PlaylistExtendedColumns_Catalog_ExposesAllExpectedColumnsAndWidthFirstResolutionSort()
		{
			var specs = PlaylistColumns.GetSpecs(extended: true);
			var actualPairs = specs.Select(s => (s.Key, s.Header)).ToArray();

			var expectedPairs = new (string Key, string Header)[]
			{
				("displayName", "Display Name"),
				("title", "Title"),
				("artist", "Artist"),
				("album", "Album"),
				("genre", "Genre"),
				("comment", "Comment"),
				("duration", "Duration"),
				("durationMs", "Duration (ms)"),
				("watched", "Seen"),
				("lastPlayed", "Last played"),
				("resolution", "Resolution"),
				("width", "Width"),
				("height", "Height"),
				("frameRate", "Frame Rate"),
				("aspectRatio", "Aspect Ratio"),
				("pixelFormat", "Pixel Format"),
				("format", "Format"),
				("videoCodec", "Video Codec"),
				("videoBitrate", "Video Bitrate"),
				("hasVideo", "Has Video"),
				("hasAudio", "Has Audio"),
				("audioCodec", "Audio Codec"),
				("audioChannels", "Audio Channels"),
				("audioSampleRate", "Audio Sample Rate"),
				("audioBitrate", "Audio Bitrate"),
				("filename", "Filename"),
				("extension", "Extension"),
				("directory", "Directory"),
				("filePath", "File Path"),
				("fileSize", "File Size"),
				("fileSizeBytes", "File Size (bytes)"),
				("createdUtc", "Created (UTC)"),
				("modifiedUtc", "Modified (UTC)"),
				("accessedUtc", "Accessed (UTC)"),
				("fileHash", "File Hash"),
				("thumbnailPath", "Thumbnail Path"),
				("lastScannedUtc", "Last Scanned (UTC)"),
				("scanCount", "Scan Count"),
				("probeError", "Probe Error"),
				("probeErrorMessage", "Probe Error Message"),
				("faceSubjectsCount", "Unique Subjects"),
				("faceSubjects", "Face Subjects"),
				("faceScanHash", "Face Scan Hash"),
				("metadata", "Metadata")
			};

			Assert.Equal(expectedPairs, actualPairs);

			int resIdx = PlaylistColumns.IndexOfKey("resolution", extended: true);
			var wideShort = new VideoFileInfo { FilePath = @"C:\a.mp4", Width = 1920, Height = 720 };
			var narrowTall = new VideoFileInfo { FilePath = @"C:\b.mp4", Width = 1280, Height = 1080 };
			Assert.True(PlaylistColumns.Compare(wideShort, narrowTall, resIdx, extended: true, SortOrder.Ascending) > 0);
		}

		// ================================================================
		// PathValidator behavioral checks
		// ================================================================

		[Fact]
		public void PathValidator_SupportedExtensionsAndDialogFilter_CoverFullMediaSet()
		{
			var expectedExtensions = new[]
			{
				".mp4", ".avi", ".mkv", ".mov", ".wmv", ".flv", ".webm", ".m4v",
				".mpg", ".mpeg", ".3gp", ".3g2", ".asf", ".rm", ".rmvb", ".vob",
				".ts", ".mts", ".m2ts", ".f4v", ".ogv", ".divx", ".xvid", ".qt",
				".mxf", ".gxf", ".dv", ".amv", ".nsv", ".yuv", ".y4m", ".mjpeg",
				".h264", ".h265", ".hevc", ".265", ".264", ".vc1", ".av1", ".vp8", ".vp9",
				".webp", ".gif", ".apng", ".heif", ".heic", ".avif"
			};

			Assert.StartsWith("Video files|", PathValidator.VideoOpenDialogFilter);
			foreach (var ext in expectedExtensions)
			{
				Assert.True(PathValidator.IsVideoFile(ext), $"Expected {ext} to be accepted.");
				Assert.True(PathValidator.IsVideoFile(ext.TrimStart('.').ToUpperInvariant()), $"Expected {ext} without dot to be accepted.");
				Assert.Contains("*" + ext, PathValidator.VideoOpenDialogFilter, StringComparison.OrdinalIgnoreCase);
			}

			Assert.False(PathValidator.IsVideoFile(".txt"));
			Assert.False(PathValidator.IsVideoFile("exe"));
			Assert.False(PathValidator.IsVideoFile(string.Empty));
		}

		[Fact]
		public void PathValidator_PrefixDriveRootUriAndDirectorySafety_EnforceSecurityBoundaries()
		{
			// Exact 2-char prefixes vs 1-char
			Assert.True(PathValidator.IsNonLocalOrDevicePrefix(@"\\server\share"));
			Assert.True(PathValidator.IsNonLocalOrDevicePrefix("//server/share"));
			Assert.False(PathValidator.IsNonLocalOrDevicePrefix(@"\"));
			Assert.False(PathValidator.IsNonLocalOrDevicePrefix("/"));
			Assert.False(PathValidator.IsNonLocalOrDevicePrefix("C"));

			// Exact 3-char local drive root boundary
			Assert.True(PathValidator.IsLocalAbsolutePath(@"C:\"));
			Assert.True(PathValidator.IsLocalAbsolutePath("C:/"));
			Assert.False(PathValidator.IsLocalAbsolutePath("C:"));
			Assert.False(PathValidator.IsLocalAbsolutePath(@"\\server\share\clip.mp4"));

			// TryCreateFileUri valid & invalid paths
			Assert.True(PathValidator.TryCreateFileUri(@"C:\Videos\clip.mp4", out var fileUri));
			Assert.NotNull(fileUri);
			Assert.True(fileUri!.IsFile);
			Assert.False(fileUri.IsUnc);
			Assert.True(string.IsNullOrEmpty(fileUri.Host));

			Assert.False(PathValidator.TryCreateFileUri(@"\\server\share\clip.mp4", out var uncUri));
			Assert.Null(uncUri);

			// TryGetLocalFilePath valid & invalid paths and out-parameter clearing
			Assert.True(PathValidator.TryGetLocalFilePath(@"file:///C:/Videos/my%20clip.mp4", out var uriResolved));
			Assert.Equal(@"C:\Videos\my clip.mp4", uriResolved);

			Assert.True(PathValidator.TryGetLocalFilePath(@"C:\Videos\..\Clips\clip.mp4", out var plainResolved));
			Assert.Equal(@"C:\Clips\clip.mp4", plainResolved);

			Assert.False(PathValidator.TryGetLocalFilePath("http://example.com/clip.mp4", out var httpOut));
			Assert.Equal(string.Empty, httpOut);
			Assert.False(PathValidator.TryGetLocalFilePath("file://remotehost/share/clip.mp4", out var hostOut));
			Assert.Equal(string.Empty, hostOut);
			Assert.False(PathValidator.IsLocalAbsolutePath("relative.mp4"));
			Assert.False(PathValidator.TryGetLocalFilePath(@"\\?\C:\Videos\clip.mp4", out var extOut));
			Assert.Equal(string.Empty, extOut);
			Assert.False(PathValidator.TryGetLocalFilePath("C:\\bad\0clip.mp4", out var nullCharOut));
			Assert.Equal(string.Empty, nullCharOut);
		}

		// ================================================================
		// PlaylistFiles readers, writers, encoding, and error contracts
		// ================================================================

		[Fact]
		public void PlaylistFiles_SaveAndLoadRoundTrip_CoversXspfM3uJsonBomsAndValidationErrors()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_plfiles_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				Assert.True(PlaylistFiles.IsSupportedExtension("a.m3u"));
				Assert.True(PlaylistFiles.IsSupportedExtension("a.M3U8"));
				Assert.True(PlaylistFiles.IsSupportedExtension("a.xspf"));
				Assert.True(PlaylistFiles.IsSupportedExtension("a.json"));
				Assert.False(PlaylistFiles.IsSupportedExtension("a.pls"));

				var emptyEntry = new PlaylistEntry();
				Assert.Equal(string.Empty, emptyEntry.FilePath);
				Assert.Equal(string.Empty, emptyEntry.Title);
				Assert.Equal(string.Empty, emptyEntry.Artist);
				Assert.Equal(string.Empty, emptyEntry.Album);
				Assert.Equal(string.Empty, emptyEntry.Genre);
				Assert.Equal(string.Empty, emptyEntry.Comment);

				var emojiTitle = "Movie \U0001F3AC Take 1";
				var richVideo = new VideoFileInfo
				{
					FilePath = @"C:\Videos\rich.mp4",
					Filename = "rich.mp4",
					Title = emojiTitle + "\u0007",
					Artist = "Director X",
					Album = "Collection 1",
					Genre = "Sci-Fi",
					Comment = "Remastered\u0001",
					DurationMs = 12_345,
					Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
					{
						["encoder"] = "x264",
						[FaceScanMetadata.SubjectsCountKey] = "1",
						[FaceScanMetadata.SubjectsSummaryKey] = "Alice"
					}
				};
				var faceOnlyMetaVideo = new VideoFileInfo
				{
					FilePath = @"C:\Videos\faceonly.mp4",
					Filename = "faceonly.mp4",
					Title = string.Empty,
					DurationMs = 0,
					Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
					{
						[FaceScanMetadata.SubjectsCountKey] = "2"
					}
				};

				// 1. XSPF save writes UTF-8 declaration, namespace, version=1, surrogate-safe text, omits duration when 0
				var xspfPath = Path.Combine(tempDir, "list.xspf");
				PlaylistFiles.Save(xspfPath, new[] { richVideo, faceOnlyMetaVideo });
				var xdoc = XDocument.Load(xspfPath);
				Assert.Equal("1.0", xdoc.Declaration?.Version);
				Assert.Equal("utf-8", xdoc.Declaration?.Encoding);
				Assert.Equal("http://xspf.org/ns/0/", xdoc.Root?.Name.NamespaceName);
				Assert.Equal("1", xdoc.Root?.Attribute("version")?.Value);
				var xspfTracks = xdoc.Descendants(XName.Get("track", "http://xspf.org/ns/0/")).ToList();
				Assert.NotNull(xspfTracks[0].Element(XName.Get("duration", "http://xspf.org/ns/0/")));
				Assert.Null(xspfTracks[1].Element(XName.Get("duration", "http://xspf.org/ns/0/")));

				var loadedXspf = PlaylistFiles.Load(xspfPath);
				Assert.Equal(2, loadedXspf.Count);
				Assert.Equal(emojiTitle, loadedXspf[0].Title);
				Assert.Equal("Director X", loadedXspf[0].Artist);
				Assert.Equal("Collection 1", loadedXspf[0].Album);
				Assert.Equal("Remastered", loadedXspf[0].Comment);
				Assert.Equal(12_345, loadedXspf[0].DurationMs);

				// 2. M3U save writes UTF-8 without BOM starting with #EXTM3U
				var m3uPath = Path.Combine(tempDir, "list.m3u8");
				PlaylistFiles.Save(m3uPath, new[] { richVideo });
				var m3uBytes = File.ReadAllBytes(m3uPath);
				Assert.NotEqual((byte)0xEF, m3uBytes[0]);
				var m3uText = Encoding.UTF8.GetString(m3uBytes);
				Assert.StartsWith("#EXTM3U", m3uText);

				// ParseM3uWithReport handles blank lines, -1 / 0 / comma-less #EXTINF, and duration clamping
				var m3uParsed = PlaylistFiles.ParseM3u(
					"#EXTM3U\n\n#EXTINF:0,Zero\nC:\\Videos\\z.mp4\n#EXTINF:-1,Unknown\nC:\\Videos\\u.mp4\n#EXTINF:15\nC:\\Videos\\nocomma.mp4\n#EXTINF:99999999999,Huge\nC:\\Videos\\huge.mp4\n",
					tempDir);
				Assert.Equal(4, m3uParsed.Count);
				Assert.Equal(0, m3uParsed[0].DurationMs);
				Assert.Equal(0, m3uParsed[1].DurationMs);
				Assert.Equal(15_000, m3uParsed[2].DurationMs);
				Assert.Equal(string.Empty, m3uParsed[2].Title);
				Assert.Equal(VideoFileInfo.MaxSafeDurationMs, m3uParsed[3].DurationMs);

				// 3. JSON save strips face_* metadata by default, keeps non-face metadata, falls back Title->Filename, no BOM
				var jsonPath = Path.Combine(tempDir, "list.json");
				PlaylistFiles.Save(jsonPath, new[] { richVideo, faceOnlyMetaVideo }, includeFaceMetadata: false);
				var jsonBytes = File.ReadAllBytes(jsonPath);
				Assert.NotEqual((byte)0xEF, jsonBytes[0]);
				var jsonText = Encoding.UTF8.GetString(jsonBytes);
				Assert.Contains("\n", jsonText); // Indented formatting
				var loadedJsonNoFace = PlaylistFiles.Load(jsonPath);
				Assert.Equal("faceonly.mp4", loadedJsonNoFace[1].Title);
				Assert.Null(loadedJsonNoFace[1].Metadata);
				Assert.NotNull(loadedJsonNoFace[0].Metadata);
				Assert.True(loadedJsonNoFace[0].Metadata!.ContainsKey("encoder"));
				Assert.False(loadedJsonNoFace[0].Metadata!.ContainsKey(FaceScanMetadata.SubjectsCountKey));

				// With includeFaceMetadata: true, face keys remain
				PlaylistFiles.Save(jsonPath, new[] { richVideo }, includeFaceMetadata: true);
				var loadedJsonWithFace = PlaylistFiles.Load(jsonPath);
				Assert.Equal("1", loadedJsonWithFace[0].Metadata![FaceScanMetadata.SubjectsCountKey]);

				// 4. BOM decoding (UTF-8 BOM, UTF-16 LE BOM, UTF-16 BE BOM) + Latin-1 fallback
				var utf8BomText = PlaylistFiles.DecodeText(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("#EXTM3U\nClip")).ToArray());
				Assert.StartsWith("#EXTM3U", utf8BomText);
				Assert.False(utf8BomText.StartsWith('\uFEFF'));

				var utf16LeBytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("#EXTM3U\nLeClip")).ToArray();
				Assert.Contains("LeClip", PlaylistFiles.DecodeText(utf16LeBytes));

				var utf16BeBytes = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("#EXTM3U\nBeClip")).ToArray();
				Assert.Contains("BeClip", PlaylistFiles.DecodeText(utf16BeBytes));

				// 5. Validation errors preserve informative messages
				var missingEx = Assert.Throws<FileNotFoundException>(() => PlaylistFiles.Load(Path.Combine(tempDir, "missing.m3u")));
				Assert.False(string.IsNullOrWhiteSpace(missingEx.Message));

				var badExtPath = Path.Combine(tempDir, "unknown.pls");
				File.WriteAllText(badExtPath, "not a playlist");
				var unsupportedEx = Assert.Throws<NotSupportedException>(() => PlaylistFiles.Load(badExtPath));
				Assert.Contains(".pls", unsupportedEx.Message);

				var tooMany = Enumerable.Range(0, PlaylistFiles.MaxEntries + 1)
					.Select(i => new VideoFileInfo { FilePath = $@"C:\Videos\v{i}.mp4", Filename = $"v{i}.mp4" })
					.ToList();
				var maxEntriesEx = Assert.Throws<InvalidDataException>(() => PlaylistFiles.Save(m3uPath, tooMany));
				Assert.Contains(PlaylistFiles.MaxEntries.ToString("N0", CultureInfo.CurrentCulture), maxEntriesEx.Message);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		// ================================================================
		// UserSettings behavioral checks
		// ================================================================

		[Fact]
		public void UserSettings_SaveAutoCreatesMissingDirectoryAndVersionMigrationPreservesOnlyStrictlyNewer()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_settings_behav_{Guid.NewGuid():N}");
			var nestedDataDir = Path.Combine(tempDir, "Nested", "Profile");
			try
			{
				using var dataScope = AppPaths.OverrideDataDirectoryForTests(nestedDataDir);
				var settings = new UserSettings
				{
					VolumePercent = 73,
					Theme = UITheme.Retro,
					PlaylistColumnWidths = new Dictionary<string, int> { ["displayName"] = 210 }
				};

				// DataDirectory does not exist yet -> Save() creates it and writes indented JSON
				Assert.False(Directory.Exists(nestedDataDir));
				settings.Save();
				var settingsFile = Path.Combine(nestedDataDir, "settings.json");
				Assert.True(File.Exists(settingsFile));
				var json = File.ReadAllText(settingsFile);
				Assert.Contains("\n  ", json);

				var loaded = UserSettings.Load();
				Assert.Equal(73, loaded.VolumePercent);
				Assert.Equal(UITheme.Retro, loaded.Theme);
				Assert.Equal(210, loaded.PlaylistColumnWidths["displayName"]);

				// Version equality boundary: CurrentSettingsVersion normalizes cleanly, strictly newer is preserved
				var currentVerSettings = new UserSettings
				{
					SettingsVersion = UserSettings.CurrentSettingsVersion.ToString(CultureInfo.InvariantCulture)
				};
				currentVerSettings.MigrateLegacySettings();
				Assert.Equal(UserSettings.CurrentSettingsVersion.ToString(CultureInfo.InvariantCulture), currentVerSettings.SettingsVersion);

				var futureVerSettings = new UserSettings { SettingsVersion = "99" };
				futureVerSettings.MigrateLegacySettings();
				Assert.Equal("99", futureVerSettings.SettingsVersion);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		// ================================================================
		// PlaylistColumnLayout & PlaylistSortStack behavioral checks
		// ================================================================

		[Fact]
		public void PlaylistColumnLayout_VisibilityWidthsAndDisplayIndexReordering_HandleBoundariesCleanly()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);
			var defaultSpecs = PlaylistColumns.GetSpecs(extended: false);
			int lastDisplay = defaultSpecs.Count - 1;

			// Hide one column: GetOrderedVisibleKeys omits it, GetColumnOrderKeysForSave keeps it
			layout.HideColumn("duration");
			var visibleKeys = layout.GetOrderedVisibleKeys(extended: false);
			var savedKeys = layout.GetColumnOrderKeysForSave(extended: false);
			Assert.DoesNotContain("duration", visibleKeys);
			Assert.Contains("duration", savedKeys);

			// Valid stored width vs default fallback width
			Assert.True(layout.SetColumnWidth("displayName", 250));
			Assert.Equal(250, layout.GetColumnWidth(defaultSpecs[0]));
			Assert.Equal(defaultSpecs[2].Width, layout.GetColumnWidth(defaultSpecs[2]));

			// SpecIndexFromDisplay boundaries
			int visibleCount = visibleKeys.Count;
			Assert.Equal(-1, layout.SpecIndexFromDisplay(-1, extended: false));
			Assert.True(layout.SpecIndexFromDisplay(0, extended: false) >= 0);
			Assert.Equal(-1, layout.SpecIndexFromDisplay(visibleCount, extended: false));

			// MoveDisplayIndex out-of-range boundaries no-op, while valid left/right/0 moves reorder properly
			var beforeKeys = layout.GetOrderedVisibleKeys(extended: false).ToArray();
			layout.MoveDisplayIndex(-1, 1, extended: false);
			layout.MoveDisplayIndex(visibleCount, 1, extended: false);
			layout.MoveDisplayIndex(1, -1, extended: false);
			layout.MoveDisplayIndex(1, visibleCount, extended: false);
			Assert.Equal(beforeKeys, layout.GetOrderedVisibleKeys(extended: false));

			// Move index 1 -> index 0 (moving left)
			layout.MoveDisplayIndex(1, 0, extended: false);
			var afterMoveLeft = layout.GetOrderedVisibleKeys(extended: false);
			Assert.Equal(beforeKeys[1], afterMoveLeft[0]);

			// Move index 0 -> index 2 (moving right)
			layout.MoveDisplayIndex(0, 2, extended: false);
			var afterMoveRight = layout.GetOrderedVisibleKeys(extended: false);
			Assert.Equal(afterMoveLeft[0], afterMoveRight[2]);
			Assert.True(lastDisplay > 0);
		}

		[Fact]
		public void PlaylistSortStack_MultiLevelPaddingNullLoadAndUnknownColumnSkipping_WorkCorrectly()
		{
			var stack = new PlaylistSortStack();
			stack.SetLevel(3, "duration", SortOrder.Descending);
			Assert.Equal(3, stack.Entries.Count);
			Assert.Equal(string.Empty, stack.Entries[0].ColumnKey);
			Assert.Equal(string.Empty, stack.Entries[1].ColumnKey);

			stack.SetLevel(1, "displayName", SortOrder.Ascending);
			// Level 2 remained empty at index 1 (< level 3? SetLevel trims indices >= level when empty)
			stack.Load(new[]
			{
				new PlaylistSortEntry("unknown_col", SortOrder.Ascending),
				new PlaylistSortEntry("displayName", SortOrder.Ascending)
			});

			var files = new[]
			{
				new VideoFileInfo { FilePath = @"C:\b.mp4", Filename = "b.mp4", Title = "Bravo" },
				new VideoFileInfo { FilePath = @"C:\a.mp4", Filename = "a.mp4", Title = "Alpha" }
			};
			var sorted = stack.Apply(files, extended: false);
			Assert.Equal("Alpha", sorted[0].Title);
			Assert.Equal("Bravo", sorted[1].Title);

			// Trimming trailing empty entries when updating a lower level after padding
			var padTrimStack = new PlaylistSortStack();
			padTrimStack.SetLevel(3, string.Empty, SortOrder.Ascending);
			Assert.Equal(3, padTrimStack.Entries.Count);
			padTrimStack.SetLevel(1, "title", SortOrder.Ascending);
			Assert.Single(padTrimStack.Entries);
			Assert.Equal("title", padTrimStack.Entries[0].ColumnKey);

			padTrimStack.Load(null);
			Assert.Empty(padTrimStack.Entries);
		}

		// ================================================================
		// PlaylistFilterParser behavioral checks
		// ================================================================

		[Fact]
		public void PlaylistFilterParser_CompoundClausesUncertainModifiersAndEdgeTokens_MatchAccurately()
		{
			var file = new VideoFileInfo
			{
				FilePath = @"C:\Videos\clip.mp4",
				Filename = "clip.mp4",
				Title = "Sunset Clip",
				Artist = "Ada",
				Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
				{
					["camera"] = "A7S",
					[FaceScanMetadata.SubjectsCountKey] = "1",
					[FaceScanMetadata.SubjectsSummaryKey] = "Ada",
					[FaceScanMetadata.RacesKey] = "Uncertain",
					[FaceScanMetadata.UncertainKey] = "race"
				}
			};
			var emptyMetaFile = new VideoFileInfo { FilePath = @"C:\Videos\plain.mp4", Filename = "plain.mp4" };

			// Multi-clause search returns false when any clause fails
			Assert.True(PlaylistFilterParser.MatchesFilter(file, "artist:Ada ; Sunset", PlaylistFilterField.All));
			Assert.False(PlaylistFilterParser.MatchesFilter(file, "artist:Ada ; MissingTerm", PlaylistFilterField.All));

			// include:uncertain works at start, middle, and end (with semicolon separators)
			Assert.False(PlaylistFilterParser.MatchesFilter(file, "race:East Asian", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(file, "include:uncertain ; race:East Asian", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(file, "artist:Ada ; include:uncertain ; race:East Asian", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(file, "race:East Asian ; include:uncertain", PlaylistFilterField.All));

			// Trailing whitespace after tagged queries & leading colon in un-tagged token
			Assert.True(PlaylistFilterParser.MatchesFilter(file, "artist:Ada title:Sunset   ", PlaylistFilterField.All));
			Assert.False(PlaylistFilterParser.MatchesFilter(file, ":missingtag", PlaylistFilterField.All));

			// Race match in FaceSubjects field vs non-match in Title field
			Assert.True(PlaylistFilterParser.MatchesFilter(file, "East Asian ; include:uncertain", PlaylistFilterField.FaceSubjects));
			Assert.False(PlaylistFilterParser.MatchesFilter(file, "East Asian ; include:uncertain", PlaylistFilterField.Title));

			// Unknown enum field returns false gracefully
			Assert.False(PlaylistFilterParser.MatchesFilter(file, "Ada", (PlaylistFilterField)999));

			// FormatMetadata formats populated metadata cleanly and returns empty when empty
			Assert.Equal(string.Empty, PlaylistFilterParser.FormatMetadata(emptyMetaFile));
			var formatted = PlaylistFilterParser.FormatMetadata(file);
			Assert.Contains("camera=A7S", formatted);
		}

		// ================================================================
		// PlaylistDatabase migration, recovery, face resolution & disposal
		// ================================================================

		[Fact]
		public async Task PlaylistDatabase_AutoCreatesDirQuarantinesCorruptionMigratesLegacySchemaAndDisposesIdempotently()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_db_behav_{Guid.NewGuid():N}");
			var nestedDir = Path.Combine(tempDir, "Sub", "Data");
			var dbPath = Path.Combine(nestedDir, "playlist.db");
			try
			{
				// 1. Auto-creates missing parent directories & stores empty Metadata as empty string
				using (var db = new PlaylistDatabase(dbPath))
				{
					Assert.True(Directory.Exists(nestedDir));
					var ok = await db.UpsertFileAsync(new VideoFileInfo
					{
						FilePath = @"C:\Videos\clean.mp4",
						Filename = "clean.mp4",
						Directory = @"C:\Videos"
					});
					Assert.True(ok);
				}

				using (var rawConn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					rawConn.Open();
					using var checkCmd = new SqliteCommand("SELECT LastPlayed, Metadata FROM MediaFiles WHERE FilePath = @P;", rawConn);
					checkCmd.Parameters.AddWithValue("@P", @"C:\Videos\clean.mp4");
					using var r = checkCmd.ExecuteReader();
					Assert.True(r.Read());
					Assert.False(string.IsNullOrWhiteSpace(r.GetString(0)));
					Assert.Equal(string.Empty, r.GetString(1));
				}

				// 2. Corrupt DB file + sidecars trigger quarantine and notice with filename
				var corruptDbPath = Path.Combine(tempDir, "corrupt_playlist.db");
				File.WriteAllBytes(corruptDbPath, Encoding.ASCII.GetBytes("NOT_A_VALID_SQLITE_HEADER_AT_ALL"));
				File.WriteAllBytes(corruptDbPath + "-wal", new byte[] { 1, 2, 3 });
				using (var recovered = new PlaylistDatabase(corruptDbPath))
				{
					Assert.False(string.IsNullOrWhiteSpace(recovered.StartupQuarantineNotice));
					Assert.Contains("corrupt_playlist.db", recovered.StartupQuarantineNotice);
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, recovered.GetSchemaVersion());
				}

				// 3. Legacy schema v1 migration adds missing columns and backfills InPlaylist = 1
				var legacyDbPath = Path.Combine(tempDir, "legacy_v1.db");
				using (var legacyConn = new SqliteConnection($"Data Source={legacyDbPath};Pooling=False"))
				{
					legacyConn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE MediaFiles (
							FilePath TEXT PRIMARY KEY,
							Filename TEXT NOT NULL,
							Directory TEXT NOT NULL,
							FileSize INTEGER NOT NULL,
							DurationMs INTEGER NOT NULL,
							Width INTEGER NOT NULL,
							Height INTEGER NOT NULL,
							FrameRate REAL NOT NULL,
							VideoBitrate INTEGER NOT NULL,
							VideoCodec TEXT NOT NULL,
							FormatName TEXT NOT NULL,
							PixelFormat TEXT NOT NULL,
							AspectRatio TEXT NOT NULL,
							HasVideo INTEGER NOT NULL,
							HasAudio INTEGER NOT NULL,
							AudioChannels INTEGER NOT NULL,
							AudioSampleRate INTEGER NOT NULL,
							AudioBitrate INTEGER NOT NULL,
							Title TEXT NOT NULL,
							Artist TEXT NOT NULL,
							Album TEXT NOT NULL,
							Genre TEXT NOT NULL,
							Comment TEXT NOT NULL,
							ProbingError INTEGER NOT NULL,
							ProbeErrorMessage TEXT NOT NULL,
							ThumbnailPath TEXT NOT NULL,
							FileHash TEXT NOT NULL,
							ScanCount INTEGER NOT NULL,
							LastModified TEXT NOT NULL,
							LastAccessed TEXT NOT NULL,
							CreationDate TEXT NOT NULL,
							LastScanned TEXT NOT NULL
						);
						CREATE TABLE FaceSubjects (
							SubjectKey TEXT PRIMARY KEY,
							DisplayName TEXT NOT NULL DEFAULT '',
							MergedIntoKey TEXT,
							EmbeddingBlob BLOB NOT NULL,
							EmbeddingDim INTEGER NOT NULL DEFAULT 0,
							SampleCount INTEGER NOT NULL DEFAULT 1,
							IsUserEdited INTEGER NOT NULL DEFAULT 0,
							UpdatedUtc TEXT NOT NULL
						);
						CREATE TABLE VideoFaceSubjects (
							FilePath TEXT NOT NULL,
							LocalSubjectId INTEGER NOT NULL,
							SubjectKey TEXT NOT NULL,
							DisplayName TEXT NOT NULL DEFAULT '',
							EmbeddingBlob BLOB NOT NULL,
							AppearanceCount INTEGER NOT NULL DEFAULT 1,
							ScreenTimeMs INTEGER NOT NULL DEFAULT 0,
							FirstSeenMs INTEGER NOT NULL DEFAULT 0,
							LastSeenMs INTEGER NOT NULL DEFAULT 0,
							PRIMARY KEY (FilePath, LocalSubjectId)
						);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, FileSize, DurationMs, Width, Height, FrameRate, VideoBitrate, VideoCodec, FormatName, PixelFormat, AspectRatio, HasVideo, HasAudio, AudioChannels, AudioSampleRate, AudioBitrate, Title, Artist, Album, Genre, Comment, ProbingError, ProbeErrorMessage, ThumbnailPath, FileHash, ScanCount, LastModified, LastAccessed, CreationDate, LastScanned)
						VALUES ('C:\old\clip.mp4', 'clip.mp4', 'C:\old', 100, 1000, 640, 360, 30, 1000, 'h264', 'mp4', 'yuv420p', '16:9', 1, 1, 2, 48000, 128000, 'Old', '', '', '', '', 0, '', '', '', 1, '', '', '', '');
						PRAGMA user_version = 1;", legacyConn);
					cmd.ExecuteNonQuery();
				}

				using (var migrated = new PlaylistDatabase(legacyDbPath))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, migrated.GetSchemaVersion());
					// D-4: Legacy pre-v3 rows are retained in MediaFiles with InPlaylist = 0 rather than restored.
					Assert.Empty(await migrated.GetAllFilesAsync());
				}

				using (var inspectMigrated = new SqliteConnection($"Data Source={legacyDbPath};Pooling=False"))
				{
					inspectMigrated.Open();
					using var rowCmd = new SqliteCommand("SELECT InPlaylist FROM MediaFiles WHERE FilePath = 'C:\\old\\clip.mp4';", inspectMigrated);
					Assert.Equal(0L, Convert.ToInt64(rowCmd.ExecuteScalar()));

					using var colCmd = new SqliteCommand("PRAGMA table_info('VideoFaceSubjects');", inspectMigrated);
					var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					using var r = colCmd.ExecuteReader();
					while (r.Read()) cols.Add(r.GetString(1));
					Assert.Contains("EstimatedAge", cols);
					Assert.Contains("AgeBucket", cols);
					Assert.Contains("GenderConfidence", cols);
					Assert.Contains("RaceUncertain", cols);
				}

				// 4. Double Dispose & post-dispose behavior
				var disposeDb = new PlaylistDatabase(Path.Combine(tempDir, "dispose.db"));
				disposeDb.Dispose();
				disposeDb.Dispose();
				Assert.Equal(0, disposeDb.GetSchemaVersion());
				Assert.False(await disposeDb.DeleteFileAsync(@"C:\nope.mp4"));
				Assert.Empty(await disposeDb.GetVideoFaceSubjectsAsync(@"C:\nope.mp4"));
				Assert.Empty(await disposeDb.RenameFaceSubjectAsync("k", "Name"));
				await Assert.ThrowsAsync<ObjectDisposedException>(() => disposeDb.ClearAllFaceDataAsync());
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task PlaylistDatabase_FaceSubjectRelinkMergePruneAndAttributeRoundTrip_FollowsRules()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_db_faces_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "faces.db");
			try
			{
				using var db = new PlaylistDatabase(dbPath);
				var clipA = @"C:\Videos\clipA.mp4";
				var clipB = @"C:\Videos\clipB.mp4";
				var clipC = @"C:\Videos\clipC.mp4";
				await db.UpsertFilesAsync(new[]
				{
					new VideoFileInfo
					{
						FilePath = clipA,
						Filename = "clipA.mp4",
						Directory = @"C:\Videos",
						Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
						{
							["encoder"] = "x264",
							[FaceScanMetadata.SubjectsSummaryKey] = "Alice"
						}
					},
					new VideoFileInfo
					{
						FilePath = clipB,
						Filename = "clipB.mp4",
						Directory = @"C:\Videos",
						Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
						{
							[FaceScanMetadata.SubjectsCountKey] = "1"
						}
					},
					new VideoFileInfo { FilePath = clipC, Filename = "clipC.mp4", Directory = @"C:\Videos" }
				});

				Assert.False(await db.DeleteFileAsync(@"C:\Videos\never_added.mp4"));

				var emb1 = MakeEmbedding(1, 0.0f);
				var emb2 = MakeEmbedding(2, 1.55f); // Orthogonal to emb1

				// Save initial 2 subjects in clipA with full age/gender/race attributes
				var initialA = await db.ResolveAndSaveVideoSubjectsAsync(clipA, new[]
				{
					new ClassifiedFaceSubject
					{
						SubjectId = 1,
						CentroidEmbedding = emb1,
						AppearanceCount = 4,
						EstimatedAge = 30,
						AgeMin = 28,
						AgeMax = 33,
						AgeBucket = "30-39",
						AgeConfidence = 0.88f,
						AgeUncertain = false,
						Gender = "Female",
						GenderConfidence = 0.94f,
						GenderUncertain = false,
						Race = "East Asian",
						RaceConfidence = 0.72f,
						RaceUncertain = true
					},
					new ClassifiedFaceSubject
					{
						SubjectId = 2,
						CentroidEmbedding = emb2,
						AppearanceCount = 2
					}
				}, linkAcrossVideos: false);
				Assert.Equal(2, initialA.Count);

				var key1 = initialA[0].SubjectKey!;
				var key2 = initialA[1].SubjectKey!;
				await db.RenameFaceSubjectAsync(key1, "Alice");

				// Verify attribute summary, detailed attributes & SampleVideoName in GetAllFaceSubjects / GetVideoFaceSubjects
				var allSubjects1 = await db.GetAllFaceSubjectsAsync();
				var alice = allSubjects1.Single(s => s.SubjectKey == key1);
				Assert.Equal("Alice", alice.DisplayName);
				Assert.Equal("clipA.mp4", alice.SampleVideoName);
				Assert.Contains("Age 30", alice.AttributesSummary);
				Assert.Contains("Female", alice.AttributesSummary);
				Assert.Contains("East Asian", alice.AttributesSummary);

				var videoRowsA = await db.GetVideoFaceSubjectsAsync(clipA);
				var row1 = videoRowsA.Single(r => r.SubjectKey == key1);
				Assert.Equal("30-39", row1.AgeBucket);
				Assert.Equal(0.88f, row1.AgeConfidence, 2);
				Assert.False(row1.AgeUncertain);
				Assert.Equal("Female", row1.Gender);
				Assert.Equal(0.94f, row1.GenderConfidence, 2);
				Assert.False(row1.GenderUncertain);
				Assert.Equal("East Asian", row1.Race);
				Assert.Equal(0.72f, row1.RaceConfidence, 2);
				Assert.True(row1.RaceUncertain);

				// Swapping detection order on rescan still relinks by embedding similarity, keeps Alice & preserves orphaned user-edited key2?
				// Wait: first test swapping BOTH embeddings so ID 1 becomes emb2 and ID 2 becomes emb1
				var swapped = await db.ResolveAndSaveVideoSubjectsAsync(clipA, new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, CentroidEmbedding = emb2, AppearanceCount = 2 },
					new ClassifiedFaceSubject { SubjectId = 2, CentroidEmbedding = emb1, AppearanceCount = 6 }
				}, linkAcrossVideos: false);
				Assert.Equal(key2, swapped[0].SubjectKey);
				Assert.Equal(key1, swapped[1].SubjectKey);
				Assert.Equal("Alice", swapped[1].DisplayName);

				// Rescan clipA with ONLY key2 (leaving Alice orphaned, user-edited) -> Resolve keeps user-edited orphan Alice in FaceSubjects
				await db.ResolveAndSaveVideoSubjectsAsync(clipA, new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, CentroidEmbedding = emb2, AppearanceCount = 2 }
				}, linkAcrossVideos: false);
				var afterRescanDrop = await db.GetAllFaceSubjectsAsync();
				Assert.Contains(afterRescanDrop, s => s.SubjectKey == key1);
				Assert.Contains(afterRescanDrop, s => s.SubjectKey == key2);

				// Re-link clipB with cross-video linking to Alice (matching emb1 + user-edited bonus), accumulating SampleCount
				var resolvedB = await db.ResolveAndSaveVideoSubjectsAsync(clipB, new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, CentroidEmbedding = emb1, AppearanceCount = 3 }
				}, linkAcrossVideos: true);
				Assert.Equal(key1, resolvedB[0].SubjectKey);
				Assert.Equal("Alice", resolvedB[0].DisplayName);

				// Merge unnamed target into named source inherits source name & marks MergedIntoKey on source
				await db.ResolveAndSaveVideoSubjectsAsync(clipC, new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, CentroidEmbedding = MakeEmbedding(3, 0.78f), AppearanceCount = 5 }
				}, linkAcrossVideos: false);
				var keyC = (await db.GetVideoFaceSubjectsAsync(clipC)).Single().SubjectKey!;

				Assert.Empty(await db.MergeFaceSubjectsAsync(string.Empty, new[] { key1 }));
				Assert.Empty(await db.MergeFaceSubjectsAsync(keyC, Array.Empty<string>()));
				var mergedPaths = await db.MergeFaceSubjectsAsync(keyC, new[] { "", keyC, "nonexistent_key", key1 });
				Assert.Contains(clipB, mergedPaths);
				Assert.Contains(clipC, mergedPaths);

				var afterMerge = await db.GetAllFaceSubjectsAsync();
				var targetMerged = afterMerge.Single(s => s.SubjectKey == keyC);
				Assert.DoesNotContain(afterMerge, s => s.SubjectKey == key1);
				Assert.Equal("Alice", targetMerged.DisplayName);
				Assert.True(targetMerged.IsUserEdited);
				Assert.True(targetMerged.SampleCount > 5);

				using (var mergeCheckConn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					mergeCheckConn.Open();
					using var mergedCmd = new SqliteCommand("SELECT MergedIntoKey FROM FaceSubjects WHERE SubjectKey = @K;", mergeCheckConn);
					mergedCmd.Parameters.AddWithValue("@K", key1);
					Assert.Equal(keyC, Convert.ToString(mergedCmd.ExecuteScalar()));
				}

				// DeleteFileAsync prunes orphaned user-edited subjects (`includeUserEdited: true`)
				await db.RenameFaceSubjectAsync(key2, "Bob");
				Assert.True(await db.DeleteFileAsync(clipA));
				var afterDeleteA = await db.GetAllFaceSubjectsAsync();
				Assert.DoesNotContain(afterDeleteA, s => s.SubjectKey == key2);

				// ClearAllFaceDataAsync strips face_* keys while preserving non-face keys, and wipes FaceSubjects/VideoFaceSubjects
				await db.ClearAllFaceDataAsync();
				Assert.Empty(await db.GetAllFaceSubjectsAsync());
				var filesAfterClear = await db.GetAllFilesAsync();
				var dbB = filesAfterClear.Single(f => f.FilePath == clipB);
				Assert.False(dbB.Metadata.ContainsKey(FaceScanMetadata.SubjectsCountKey));
				await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = clipC,
					Filename = "clipC.mp4",
					Directory = @"C:\Videos",
					Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
					{
						["encoder"] = "hevc",
						[FaceScanMetadata.SubjectsSummaryKey] = "Alice"
					}
				});
				await db.ClearAllFaceDataAsync();
				var dbC = (await db.GetAllFilesAsync()).Single(f => f.FilePath == clipC);
				Assert.Equal("hevc", dbC.Metadata["encoder"]);
				Assert.False(dbC.Metadata.ContainsKey(FaceScanMetadata.SubjectsSummaryKey));
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
