using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class MutationHardeningTests
	{
		private static VideoFileInfo CreateRichVideo(
			string path = @"C:\videos\alpha.mp4",
			string title = "Alpha Cut",
			int width = 1920,
			int height = 1080,
			long durationMs = 95_000,
			double frameRate = 29.97,
			long videoBitrate = 4_500_000,
			bool hasAudio = true,
			int audioChannels = 2,
			int audioSampleRate = 48_000,
			long audioBitrate = 192_000,
			long fileSize = 12_345_678,
			bool probingError = true,
			int scanCount = 3,
			string faceCountTag = "2",
			string faceSubjectsDisplay = "Alice, Bob")
		{
			var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				["encoder"] = "x264",
				["author"] = "Studio"
			};
			if (!string.IsNullOrEmpty(faceCountTag))
			{
				meta[FaceScanMetadata.SubjectsCountKey] = faceCountTag;
				meta[FaceScanMetadata.SubjectsSummaryKey] = faceSubjectsDisplay;
				meta[FaceScanMetadata.ScanHashKey] = "scan123";
			}

			return new VideoFileInfo
			{
				FilePath = path,
				Filename = Path.GetFileName(path),
				Extension = Path.GetExtension(path),
				Directory = Path.GetDirectoryName(path) ?? string.Empty,
				Title = title,
				Artist = "Director",
				Album = "Reel",
				Genre = "Documentary",
				Comment = "Master print",
				Width = width,
				Height = height,
				DurationMs = durationMs,
				FrameRate = frameRate,
				VideoBitrate = videoBitrate,
				VideoCodec = "h264",
				PixelFormat = "yuv420p",
				AspectRatio = "16:9",
				FormatName = "mp4",
				HasAudio = hasAudio,
				AudioCodec = hasAudio ? "aac" : string.Empty,
				AudioChannels = audioChannels,
				AudioSampleRate = audioSampleRate,
				AudioBitrate = audioBitrate,
				FileSize = fileSize,
				CreationDate = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
				LastModified = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc),
				LastAccessed = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc),
				FileHash = "hash-abc",
				ThumbnailPath = @"C:\thumbs\alpha.png",
				LastScanned = new DateTime(2025, 4, 5, 6, 7, 8, DateTimeKind.Utc),
				ScanCount = scanCount,
				ProbingError = probingError,
				ProbeErrorMessage = probingError ? "Warning" : string.Empty,
				Metadata = meta
			};
		}

		// ================================================================
		// PlaylistColumns & PlaylistExtendedColumns
		// ================================================================

		[Fact]
		public void PlaylistColumns_DefaultAndExtended_BuildExpectedSpecsAndRows()
		{
			var defaultSpecs = PlaylistColumns.GetSpecs(extended: false);
			var extendedSpecs = PlaylistColumns.GetSpecs(extended: true);

			Assert.Equal(19, defaultSpecs.Count);
			Assert.Equal(42, extendedSpecs.Count);

			Assert.True(PlaylistColumns.IsKnownColumnKey("DISPLAYNAME"));
			Assert.True(PlaylistColumns.IsKnownColumnKey(" faceSubjectsCount "));
			Assert.False(PlaylistColumns.IsKnownColumnKey(null));
			Assert.False(PlaylistColumns.IsKnownColumnKey("   "));
			Assert.False(PlaylistColumns.IsKnownColumnKey("nonexistentColumn"));

			var rich = CreateRichVideo();
			var defaultRow = PlaylistColumns.BuildRow(rich, extended: false);
			Assert.Equal(19, defaultRow.Count);
			Assert.Equal("Alpha Cut", defaultRow[PlaylistColumns.IndexOfKey("displayName", false)]);
			Assert.Equal("1920x1080", defaultRow[PlaylistColumns.IndexOfKey("resolution", false)]);
			Assert.Equal("Yes", defaultRow[PlaylistColumns.IndexOfKey("hasAudio", false)]);
			Assert.Equal(29.97.ToString("0.###", CultureInfo.CurrentCulture), defaultRow[PlaylistColumns.IndexOfKey("frameRate", false)]);
			Assert.Equal("Yes", defaultRow[PlaylistColumns.IndexOfKey("probeError", false)]);

			var extRow = PlaylistColumns.BuildRow(rich, extended: true);
			Assert.Equal(42, extRow.Count);
			Assert.Equal("95000", extRow[PlaylistColumns.IndexOfKey("durationMs", true)]);
			Assert.Equal("1920", extRow[PlaylistColumns.IndexOfKey("width", true)]);
			Assert.Equal("1080", extRow[PlaylistColumns.IndexOfKey("height", true)]);
			Assert.Equal(29.97.ToString("0.###", CultureInfo.CurrentCulture), extRow[PlaylistColumns.IndexOfKey("frameRate", true)]);
			Assert.Equal("4500000", extRow[PlaylistColumns.IndexOfKey("videoBitrate", true)]);
			Assert.Equal("Yes", extRow[PlaylistColumns.IndexOfKey("hasVideo", true)]);
			Assert.Equal("Yes", extRow[PlaylistColumns.IndexOfKey("hasAudio", true)]);
			Assert.Equal("2", extRow[PlaylistColumns.IndexOfKey("audioChannels", true)]);
			Assert.Equal("48000", extRow[PlaylistColumns.IndexOfKey("audioSampleRate", true)]);
			Assert.Equal("192000", extRow[PlaylistColumns.IndexOfKey("audioBitrate", true)]);
			Assert.Equal("12345678", extRow[PlaylistColumns.IndexOfKey("fileSizeBytes", true)]);
			Assert.Equal("2025-01-02 03:04:05Z", extRow[PlaylistColumns.IndexOfKey("createdUtc", true)]);
			Assert.Equal("2025-02-03 04:05:06Z", extRow[PlaylistColumns.IndexOfKey("modifiedUtc", true)]);
			Assert.Equal("2025-03-04 05:06:07Z", extRow[PlaylistColumns.IndexOfKey("accessedUtc", true)]);
			Assert.Equal("2025-04-05 06:07:08Z", extRow[PlaylistColumns.IndexOfKey("lastScannedUtc", true)]);
			Assert.Equal("3", extRow[PlaylistColumns.IndexOfKey("scanCount", true)]);
			Assert.Equal("Yes", extRow[PlaylistColumns.IndexOfKey("probeError", true)]);
			Assert.Equal("2", extRow[PlaylistColumns.IndexOfKey("faceSubjectsCount", true)]);
			Assert.Contains("author=Studio; encoder=x264", extRow[PlaylistColumns.IndexOfKey("metadata", true)], StringComparison.Ordinal);

			var empty = new VideoFileInfo
			{
				FilePath = @"C:\videos\bare.mp4",
				Filename = "bare.mp4",
				Directory = @"C:\videos",
				Extension = ".mp4"
			};
			var emptyDefault = PlaylistColumns.BuildRow(empty, extended: false);
			Assert.Equal("bare.mp4", emptyDefault[PlaylistColumns.IndexOfKey("displayName", false)]);
			Assert.Equal("No", emptyDefault[PlaylistColumns.IndexOfKey("hasAudio", false)]);
			Assert.Equal(string.Empty, emptyDefault[PlaylistColumns.IndexOfKey("frameRate", false)]);
			Assert.Equal("No", emptyDefault[PlaylistColumns.IndexOfKey("probeError", false)]);

			var emptyExt = PlaylistColumns.BuildRow(empty, extended: true);
			Assert.Equal("No", emptyExt[PlaylistColumns.IndexOfKey("hasVideo", true)]);
			Assert.Equal("No", emptyExt[PlaylistColumns.IndexOfKey("hasAudio", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("frameRate", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("videoBitrate", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("audioChannels", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("audioSampleRate", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("audioBitrate", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("createdUtc", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("modifiedUtc", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("accessedUtc", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("lastScannedUtc", true)]);
			Assert.Equal("No", emptyExt[PlaylistColumns.IndexOfKey("probeError", true)]);
			Assert.Equal(string.Empty, emptyExt[PlaylistColumns.IndexOfKey("faceSubjectsCount", true)]);
		}

		[Fact]
		public void PlaylistColumns_Compare_CoversEveryComparatorInAscendingAndDescendingOrder()
		{
			var low = CreateRichVideo(
				path: @"C:\a.mp4",
				title: "Alpha",
				width: 640,
				height: 480,
				durationMs: 10_000,
				frameRate: 24.0,
				videoBitrate: 1_000_000,
				audioChannels: 1,
				audioSampleRate: 22_050,
				audioBitrate: 96_000,
				fileSize: 100,
				scanCount: 1,
				faceCountTag: "1",
				faceSubjectsDisplay: "Alice");
			var high = new VideoFileInfo
			{
				FilePath = @"C:\b.mp4",
				Filename = "b.mp4",
				Title = "Zulu",
				Width = 1920,
				Height = 1080,
				DurationMs = 90_000,
				FrameRate = 60.0,
				VideoBitrate = 8_000_000,
				AudioChannels = 6,
				AudioSampleRate = 48_000,
				AudioBitrate = 320_000,
				FileSize = 900_000,
				CreationDate = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
				LastModified = new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc),
				LastAccessed = new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc),
				LastScanned = new DateTime(2026, 4, 2, 0, 0, 0, DateTimeKind.Utc),
				ScanCount = 9,
				Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
				{
					[FaceScanMetadata.SubjectsCountKey] = "3",
					[FaceScanMetadata.SubjectsSummaryKey] = "Zoe, Yara, Xander"
				}
			};

			// Out-of-range indices return 0 regardless of SortOrder.
			Assert.Equal(0, PlaylistColumns.Compare(low, high, -1, false, SortOrder.Ascending));
			Assert.Equal(0, PlaylistColumns.Compare(low, high, 19, false, SortOrder.Descending));
			Assert.Equal(0, PlaylistColumns.Compare(low, high, 42, true, SortOrder.Ascending));

			// Resolution tie-breaker on equal width compares height.
			var wideLowH = CreateRichVideo(width: 1280, height: 720);
			var wideHighH = CreateRichVideo(width: 1280, height: 1080);
			int resIdxDefault = PlaylistColumns.IndexOfKey("resolution", false);
			Assert.True(PlaylistColumns.Compare(wideLowH, wideHighH, resIdxDefault, false, SortOrder.Ascending) < 0);
			Assert.True(PlaylistColumns.Compare(wideLowH, wideHighH, resIdxDefault, false, SortOrder.Descending) > 0);
			int resIdxExt = PlaylistColumns.IndexOfKey("resolution", true);
			Assert.True(PlaylistColumns.Compare(wideLowH, wideHighH, resIdxExt, true, SortOrder.Ascending) < 0);

			// Face subjects tie-breaker on equal count compares display string.
			var subA = CreateRichVideo(faceCountTag: "1", faceSubjectsDisplay: "Alice");
			var subB = CreateRichVideo(faceCountTag: "1", faceSubjectsDisplay: "Zoe");
			int faceIdxDefault = PlaylistColumns.IndexOfKey("faceSubjects", false);
			Assert.True(PlaylistColumns.Compare(subA, subB, faceIdxDefault, false, SortOrder.Ascending) < 0);

			// Check numeric & date comparators across Default and Extended.
			foreach (var key in new[] { "displayName", "duration", "resolution", "fileSize", "frameRate", "faceSubjects" })
			{
				int idx = PlaylistColumns.IndexOfKey(key, false);
				Assert.True(PlaylistColumns.Compare(low, high, idx, false, SortOrder.Ascending) < 0, $"Default {key} asc");
				Assert.True(PlaylistColumns.Compare(low, high, idx, false, SortOrder.Descending) > 0, $"Default {key} desc");
			}

			foreach (var key in new[]
			{
				"displayName", "duration", "durationMs", "resolution", "width", "height", "frameRate",
				"videoBitrate", "audioChannels", "audioSampleRate", "audioBitrate", "fileSize", "fileSizeBytes",
				"createdUtc", "modifiedUtc", "accessedUtc", "lastScannedUtc", "scanCount", "faceSubjectsCount", "faceSubjects"
			})
			{
				int idx = PlaylistColumns.IndexOfKey(key, true);
				Assert.True(PlaylistColumns.Compare(low, high, idx, true, SortOrder.Ascending) < 0, $"Extended {key} asc");
				Assert.True(PlaylistColumns.Compare(low, high, idx, true, SortOrder.Descending) > 0, $"Extended {key} desc");
			}
		}

		// ================================================================
		// PathValidator
		// ================================================================

		[Fact]
		public void PathValidator_ValidatesAllExtensionsPrefixesUrisAndPaths()
		{
			Assert.False(PathValidator.IsVideoFile(null));
			Assert.False(PathValidator.IsVideoFile("   "));
			Assert.False(PathValidator.IsVideoFile(".txt"));
			Assert.True(PathValidator.IsVideoFile("mp4"));
			Assert.True(PathValidator.IsVideoFile(".MKV"));

			var filter = PathValidator.VideoOpenDialogFilter;
			Assert.StartsWith("Video files|", filter, StringComparison.Ordinal);
			Assert.EndsWith("|All files|*.*", filter, StringComparison.Ordinal);
			var filterExts = filter.Split('|')[1].Split(';').Select(x => x.TrimStart('*')).ToArray();
			var sortedFilterExts = filterExts.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToArray();
			Assert.Equal(sortedFilterExts, filterExts);
			Assert.Equal(47, filterExts.Length);

			// Non-local prefixes & local absolute checks
			Assert.False(PathValidator.IsNonLocalOrDevicePrefix(null));
			Assert.False(PathValidator.IsNonLocalOrDevicePrefix("   "));
			Assert.False(PathValidator.IsNonLocalOrDevicePrefix("a"));
			Assert.True(PathValidator.IsNonLocalOrDevicePrefix(@"\\server\share"));
			Assert.True(PathValidator.IsNonLocalOrDevicePrefix("//server/share"));
			Assert.True(PathValidator.IsNonLocalOrDevicePrefix(@"/\server/share"));
			Assert.True(PathValidator.IsNonLocalOrDevicePrefix(@"\\.\COM1"));
			Assert.True(PathValidator.IsNonLocalOrDevicePrefix(@"\\?\C:\clip.mp4"));

			Assert.False(PathValidator.IsLocalAbsolutePath(null));
			Assert.False(PathValidator.IsLocalAbsolutePath("   "));
			Assert.False(PathValidator.IsLocalAbsolutePath("C:"));
			Assert.False(PathValidator.IsLocalAbsolutePath("1:\\clip.mp4"));
			Assert.False(PathValidator.IsLocalAbsolutePath("C:clip.mp4"));
			Assert.True(PathValidator.IsLocalAbsolutePath(@"C:\clip.mp4"));
			Assert.True(PathValidator.IsLocalAbsolutePath("C:/clip.mp4"));

			// TryNormalizePath & TryCreateFileUri
			Assert.False(PathValidator.TryNormalizePath(null, out _));
			Assert.False(PathValidator.TryNormalizePath("  ", out _));
			Assert.False(PathValidator.TryCreateFileUri(@"\\server\share\clip.mp4", out _));
			Assert.False(PathValidator.TryCreateFileUri("C:\0bad", out _));
			Assert.True(PathValidator.TryCreateFileUri(@"C:\videos\test.mp4", out var uri));
			Assert.NotNull(uri);
			Assert.True(uri!.IsFile);

			// TryGetLocalFilePath & TryGetFilePath alias
			Assert.False(PathValidator.TryGetLocalFilePath("   ", out _));
			Assert.False(PathValidator.TryGetLocalFilePath(@"\\server\share\a.mp4", out _));
			Assert.False(PathValidator.TryGetLocalFilePath("http://example.com/a.mp4", out _));
			Assert.False(PathValidator.TryGetLocalFilePath("file://remotehost/share/a.mp4", out _));
			Assert.True(PathValidator.TryGetFilePath("file:///C:/videos/test.mp4", out var resolvedFromUri));
			Assert.Equal(@"C:\videos\test.mp4", resolvedFromUri);
			Assert.True(PathValidator.TryGetLocalFilePath(@" C:\videos\sub\..\clip.mp4 ", out var resolvedFromPath));
			Assert.Equal(@"C:\videos\clip.mp4", resolvedFromPath);
			Assert.False(PathValidator.TryGetLocalFilePath("a\0b.mp4", out _));

			// IsDirectorySafeToScan null/missing/Windows system folder
			Assert.False(PathValidator.IsDirectorySafeToScan(null));
			Assert.False(PathValidator.IsDirectorySafeToScan("C:\0bad"));
			Assert.False(PathValidator.IsDirectorySafeToScan(Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}")));
			Assert.False(PathValidator.IsDirectorySafeToScan(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
		}

		// ================================================================
		// CsvUtils & PlaylistFilterParser
		// ================================================================

		[Fact]
		public void CsvUtils_And_PlaylistFilterParser_HandleBoundariesAndOrdering()
		{
			Assert.Equal(string.Empty, CsvUtils.EscapeCsvField(null));
			Assert.Equal("plain", CsvUtils.EscapeCsvField("plain"));
			Assert.Equal("\"a,b\"", CsvUtils.EscapeCsvField("a,b"));
			Assert.Equal("\"a\"\"b\"", CsvUtils.EscapeCsvField("a\"b"));
			Assert.Equal("\"'=SUM(A1)\"", CsvUtils.EscapeCsvField("=SUM(A1)"));
			Assert.Equal("\"'+1\"", CsvUtils.EscapeCsvField("+1"));
			Assert.Equal("\"'-1\"", CsvUtils.EscapeCsvField("-1"));
			Assert.Equal("\"'@cmd\"", CsvUtils.EscapeCsvField("@cmd"));

			var video = CreateRichVideo(
				title: "Sample",
				faceCountTag: "1",
				faceSubjectsDisplay: "Subject 1 (East Asian)");
			video.Metadata[FaceScanMetadata.GendersKey] = "Female";
			video.Metadata[FaceScanMetadata.RacesKey] = "East Asian";
			video.Metadata[FaceScanMetadata.UncertainKey] = "age";

			Assert.True(PlaylistFilterParser.MatchesFilter(video, null, PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(video, "   ", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(video, "include:uncertain", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(video, "include:uncertain; gender:female", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(video, "gender:female; include:uncertain", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(video, "codec:h264 include:uncertain gender:female", PlaylistFilterField.All));

			// Empty semicolon clauses & malformed colon fallback
			Assert.True(PlaylistFilterParser.MatchesFilter(video, "codec:h264; ; title:Sample", PlaylistFilterField.All));
			Assert.False(PlaylistFilterParser.MatchesFilter(video, "; ;", PlaylistFilterField.All));
			Assert.False(PlaylistFilterParser.MatchesFilter(video, "title:", PlaylistFilterField.Title));
			Assert.False(PlaylistFilterParser.MatchesFilter(video, ":value", PlaylistFilterField.Title));
			Assert.False(PlaylistFilterParser.MatchesFilter(video, "codec:h264 title:", PlaylistFilterField.All));

			// Cross-matching AudioCodec/VideoCodec fields
			Assert.True(PlaylistFilterParser.MatchesFilter(video, "h264", PlaylistFilterField.AudioCodec));
			Assert.True(PlaylistFilterParser.MatchesFilter(video, "aac", PlaylistFilterField.VideoCodec));

			// Metadata ordering is ascending (OrderBy, not OrderByDescending)
			Assert.Equal(string.Empty, PlaylistFilterParser.FormatMetadata(new VideoFileInfo { FilePath = "x.mp4" }));
			var ordered = PlaylistFilterParser.FormatMetadata(new VideoFileInfo
			{
				FilePath = "x.mp4",
				Metadata = new Dictionary<string, string> { ["z"] = "last", ["a"] = "first" }
			});
			Assert.Equal("a=first; z=last", ordered);

			// Unknown enum value returns false
			Assert.False(PlaylistFilterParser.MatchesFilter(video, "Sample", (PlaylistFilterField)999));
		}

		// ================================================================
		// PlaylistFiles
		// ================================================================

		[Fact]
		public void PlaylistFiles_RoundTripsAndValidatesM3uXspfJsonAndBom()
		{
			Assert.True(PlaylistFiles.IsSupportedExtension("a.M3U8"));
			Assert.True(PlaylistFiles.IsSupportedExtension("a.xspf"));
			Assert.True(PlaylistFiles.IsSupportedExtension("a.json"));
			Assert.False(PlaylistFiles.IsSupportedExtension("a.mp4"));

			var tempDir = Path.Combine(Path.GetTempPath(), $"PlFilesMut_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var missing = Path.Combine(tempDir, "missing.m3u8");
				Assert.Throws<FileNotFoundException>(() => PlaylistFiles.LoadWithReport(missing));

				var badExt = Path.Combine(tempDir, "playlist.txt");
				File.WriteAllText(badExt, "hello world");
				Assert.Throws<NotSupportedException>(() => PlaylistFiles.LoadWithReport(badExt));

				// M3U build checks duration == 0 -> -1 and title empty -> Filename
				var noDur = new VideoFileInfo { FilePath = @"C:\v\one.mp4", Filename = "one.mp4", DurationMs = 0, Title = string.Empty };
				var withDur = CreateRichVideo(path: @"C:\v\two.mp4", title: "Line1\nLine2", durationMs: 42_500);
				var m3uText = PlaylistFiles.BuildM3u(new[] { noDur, withDur });
				Assert.Contains("#EXTINF:-1,one.mp4", m3uText);
				Assert.Contains("#EXTINF:42,Line1 Line2", m3uText);

				// UTF-16 LE and UTF-16 BE decoding + duration clamping + # comment skipping
				var utf16Text = "#EXTM3U\r\n# comment\r\n#EXTINF:9999999999999999,Huge, Title\r\nclip.mp4\r\n\\\\unc\\share\\bad.mp4\r\n";
				var utf16LeBytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(utf16Text)).ToArray();
				var utf16BeBytes = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes(utf16Text)).ToArray();
				Assert.Equal(utf16Text, PlaylistFiles.DecodeText(utf16LeBytes));
				Assert.Equal(utf16Text, PlaylistFiles.DecodeText(utf16BeBytes));

				var m3uPath = Path.Combine(tempDir, "utf16.m3u8");
				File.WriteAllBytes(m3uPath, utf16BeBytes);
				var loadedM3u = PlaylistFiles.LoadWithReport(m3uPath);
				var singleM3u = Assert.Single(loadedM3u.Entries);
				Assert.Equal(VideoFileInfo.MaxSafeDurationMs, singleM3u.DurationMs);
				Assert.Equal("Huge, Title", singleM3u.Title);
				Assert.Equal(Path.Combine(tempDir, "clip.mp4"), singleM3u.FilePath);

				// XSPF save & load rejects non-local / http / file://host and escapes invalid XML control chars
				var ctrlTitle = new VideoFileInfo
				{
					FilePath = @"C:\v\ctrl.mp4",
					Filename = "ctrl.mp4",
					Title = "Bad\u0001Ctrl",
					Artist = "Art",
					Album = "Alb",
					Comment = "Cmt",
					DurationMs = 5_000
				};
				var xspfPath = Path.Combine(tempDir, "out.xspf");
				PlaylistFiles.Save(xspfPath, new[] { noDur, ctrlTitle });
				var loadedXspf = PlaylistFiles.LoadWithReport(xspfPath);
				Assert.Equal(2, loadedXspf.Entries.Count);
				Assert.Equal("one.mp4", loadedXspf.Entries[0].Title);
				Assert.Equal("BadCtrl", loadedXspf.Entries[1].Title);

				// JSON export: includeFaceMetadata false omits face_* while true keeps it; empty meta stays omitted
				withDur.Metadata["face_scan_hash"] = "secret-hash";
				var jsonPathFalse = Path.Combine(tempDir, "out_noface.json");
				PlaylistFiles.Save(jsonPathFalse, new[] { noDur, withDur }, includeFaceMetadata: false);
				var rawFalse = File.ReadAllText(jsonPathFalse);
				Assert.Contains("\n", rawFalse); // Indented for small playlist
				Assert.DoesNotContain("face_scan_hash", rawFalse);
				Assert.Contains("x264", rawFalse);

				var jsonPathTrue = Path.Combine(tempDir, "out_face.json");
				PlaylistFiles.Save(jsonPathTrue, new[] { withDur }, includeFaceMetadata: true);
				var loadedJsonTrue = PlaylistFiles.LoadWithReport(jsonPathTrue);
				Assert.Equal("secret-hash", loadedJsonTrue.Entries[0].Metadata!["face_scan_hash"]);

				// TryResolveLocation edge rejections
				Assert.False(PlaylistFiles.TryResolveLocation("", tempDir, out _));
				Assert.False(PlaylistFiles.TryResolveLocation("%2F%2Fserver%2Fshare%2Fa.mp4", tempDir, out _, uriEscaped: true));
				Assert.False(PlaylistFiles.TryResolveLocation("file://host/share/a.mp4", tempDir, out _));
				Assert.False(PlaylistFiles.TryResolveLocation("rel.mp4", @"\\bad\base", out _));
				Assert.False(PlaylistFiles.TryResolveLocation("http://example.com/a.mp4", string.Empty, out _));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		// ================================================================
		// UserSettings, AppPaths, PlaylistColumnLayout, PlaylistSortStack, PlaylistPathIndex
		// ================================================================

		[Fact]
		public async Task UserSettings_AppPaths_ColumnLayout_SortStack_PathIndex_KillMissingAssertions()
		{
			// AppPaths exact paths and malformed override fallback
			var defaultResolved = AppPaths.ResolveDataDirectory("bad\0dir", @"C:\Users\Test\AppData\Local");
			Assert.Equal(@"C:\Users\Test\AppData\Local\MediaPlayer", defaultResolved);

			var tempDir = Path.Combine(Path.GetTempPath(), $"SettingsMut_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using (AppPaths.OverrideDataDirectoryForTests(tempDir))
				{
					Assert.Equal(Path.Combine(tempDir, "settings.json"), AppPaths.SettingsFilePath);
					Assert.Equal(Path.Combine(tempDir, "playlist.db"), AppPaths.PlaylistDatabasePath);
					Assert.Equal(Path.Combine(tempDir, "DiskCache"), AppPaths.DiskCacheDirectory);
					Assert.Equal(Path.Combine(tempDir, "thumbnails"), AppPaths.ThumbnailsDirectory);
					Assert.Equal(Path.Combine(tempDir, "Models"), AppPaths.ModelsDirectory);
					Assert.Equal(Path.Combine(tempDir, "Logs"), AppPaths.LogsDirectory);
					Assert.Equal(Path.Combine(tempDir, "FaceAnalysisSnapshots"), AppPaths.FaceSnapshotsDirectory);
				}

				// UserSettings defaults and migration boundaries
				var defaults = new UserSettings();
				Assert.True(defaults.FaceAnalysisShowBoxes);
				Assert.True(defaults.PlayOnAdd);
				Assert.Equal(string.Empty, defaults.PlaylistFilterSearch);
				Assert.Equal("11", defaults.SettingsVersion);
				var dto = new PlaylistSortEntryDto();
				Assert.Equal(string.Empty, dto.ColumnKey);
				Assert.Equal("Ascending", dto.Order);

				var futureSettings = new UserSettings
				{
					SettingsVersion = "99",
					PlaylistSortStack = new List<PlaylistSortEntryDto> { new() { ColumnKey = "title", Order = "Descending" } }
				};
				futureSettings.MigrateLegacySettings();
				Assert.Equal("99", futureSettings.SettingsVersion);
				Assert.Single(futureSettings.PlaylistSortStack);

				// Saving same snapshot twice updates disk, while older snapshot does not overwrite newer
				var settingsPath = Path.Combine(tempDir, "s.json");
				var older = new UserSettings { VolumePercent = 11 };
				var newer = new UserSettings { VolumePercent = 77 };
				await newer.SaveToPathAsync(settingsPath);
				newer.VolumePercent = 88;
				await newer.SaveToPathAsync(settingsPath);
				Assert.Equal(88, UserSettings.LoadFromPath(settingsPath).VolumePercent);

				await older.SaveToPathAsync(settingsPath);
				Assert.Equal(88, UserSettings.LoadFromPath(settingsPath).VolumePercent);

				// Saving to directory path catches IOException / UnauthorizedAccessException cleanly
				var blockDir = Path.Combine(tempDir, "dir_as_file");
				Directory.CreateDirectory(blockDir);
				await newer.SaveToPathAsync(blockDir);

				// PlaylistColumnLayout boundaries
				var layout = new PlaylistColumnLayout();
				layout.Load(extended: false, orderKeys: new[] { "title", "title", "artist" }, hiddenKeys: new[] { "album" });
				Assert.Equal("title", layout.GetColumnOrderKeysForSave(false)[0]);
				Assert.Equal(-1, layout.SpecIndexFromDisplay(-1, false));
				Assert.Equal(-1, layout.SpecIndexFromDisplay(100, false));
				Assert.Equal(PlaylistColumns.IndexOfKey("title", false), layout.SpecIndexFromDisplay(0, false));
				Assert.Equal(1, layout.DisplayIndexFromSpec(PlaylistColumns.IndexOfKey("artist", false), false));
				layout.MoveDisplayIndex(-1, 0, false);
				layout.MoveDisplayIndex(0, -1, false);
				layout.MoveDisplayIndex(0, 2, false);
				Assert.Equal(PlaylistColumns.IndexOfKey("artist", false), layout.SpecIndexFromDisplay(0, false));
				Assert.True(layout.SetColumnWidth("title", 250));
				Assert.False(layout.SetColumnWidth("title", 250));
				layout.Reset(false, preserveWidths: false);
				Assert.Empty(layout.GetColumnWidthsForSave());

				// PlaylistSortStack null comparison & level bounds
				var stack = new PlaylistSortStack();
				stack.SetLevel(0, "title", SortOrder.Ascending);
				stack.SetLevel(4, "title", SortOrder.Ascending);
				Assert.Empty(stack.Entries);
				stack.SetLevel(3, "artist", SortOrder.Descending);
				Assert.Equal(3, stack.Entries.Count);
				stack.SetLevel(1, "title", SortOrder.Ascending);
				Assert.Equal("title", stack.Entries[0].ColumnKey);
				Assert.Equal(2, stack.Entries.Count);

				stack.Load(new[]
				{
					new PlaylistSortEntry(" ", SortOrder.Ascending),
					new PlaylistSortEntry("unknownCol", SortOrder.Ascending),
					new PlaylistSortEntry("duration", SortOrder.Ascending)
				});
				Assert.Equal(2, stack.Entries.Count);
				Assert.Equal(0, stack.Compare(null, null, false));
				Assert.True(stack.Compare(null, new VideoFileInfo { FilePath = "x.mp4" }, false) < 0);
				Assert.True(stack.Compare(new VideoFileInfo { FilePath = "x.mp4" }, null, false) > 0);
				Assert.True(stack.Compare(CreateRichVideo(durationMs: 1_000), CreateRichVideo(durationMs: 5_000), false) < 0);

				// PlaylistPathIndex Rebuild clears prior stale keys
				var idx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [@"C:\stale.mp4"] = 9 };
				PlaylistPathIndex.Rebuild(new[] { new VideoFileInfo { FilePath = @"C:\fresh.mp4" } }, idx);
				Assert.False(PlaylistPathIndex.TryGetIndex(idx, @"C:\stale.mp4", out _));
				Assert.True(PlaylistPathIndex.TryGetIndex(idx, @"C:\fresh.mp4", out var freshIdx));
				Assert.Equal(0, freshIdx);
				PlaylistPathIndex.SetIndex(idx, @"C:\fresh.mp4", 4);
				Assert.True(PlaylistPathIndex.TryGetIndex(idx, @"C:\fresh.mp4", out var updatedIdx));
				Assert.Equal(4, updatedIdx);
				PlaylistPathIndex.RemovePath(idx, @"C:\fresh.mp4");
				Assert.False(idx.ContainsKey(@"C:\fresh.mp4"));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		// ================================================================
		// PlaylistDatabase
		// ================================================================

		[Fact]
		public async Task PlaylistDatabase_UpgradesLegacySchemas_HandlesPostOpenCorruptionAndCrud()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"PlDbMut_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				// 1. Migrate a pre-v3 schema with user_version = 2 -> legacy rows marked InPlaylist = 0
				var v2Path = Path.Combine(tempDir, "v2.db");
				using (var conn = new SqliteConnection($"Data Source={v2Path};Pooling=False"))
				{
					conn.Open();
					using var cmd = conn.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs) VALUES ('C:\old.mp4', 'old.mp4', 'C:\', 1000);
						PRAGMA user_version = 2;";
					cmd.ExecuteNonQuery();
				}
				using (var db2 = new PlaylistDatabase(v2Path))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, db2.GetSchemaVersion());
					Assert.Empty(await db2.GetAllFilesAsync()); // InPlaylist == 0
				}

				// Verify v2 upgrade created all expected columns and 4 indexes
				using (var v2Check = new SqliteConnection($"Data Source={v2Path};Pooling=False"))
				{
					v2Check.Open();
					using var idxCmd = v2Check.CreateCommand();
					idxCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index';";
					var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					using (var r = idxCmd.ExecuteReader())
					{
						while (r.Read()) indexes.Add(r.GetString(0));
					}
					Assert.Contains("idx_media_filename", indexes);
					Assert.Contains("idx_media_facescanhash", indexes);
					Assert.Contains("idx_media_facesubjects", indexes);
					Assert.Contains("idx_vfs_subjectkey", indexes);

					using var colCmd = v2Check.CreateCommand();
					colCmd.CommandText = "PRAGMA table_info(MediaFiles);";
					var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					using (var r = colCmd.ExecuteReader())
					{
						while (r.Read()) cols.Add(r["name"]?.ToString() ?? string.Empty);
					}
					foreach (var requiredCol in new[] { "LastPlayed", "FaceScanHash", "FaceSubjectsSummary", "Metadata", "InPlaylist" })
					{
						Assert.Contains(requiredCol, cols);
					}
				}

				// 2a. Migrate a v3 schema where ONLY FaceSubjects has a plaintext embedding blob
				var fsOnlyPath = Path.Combine(tempDir, "fs_only_v3.db");
				using (var conn = new SqliteConnection($"Data Source={fsOnlyPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = conn.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE FaceSubjects (
							SubjectKey TEXT PRIMARY KEY,
							DisplayName TEXT NOT NULL DEFAULT '',
							MergedIntoKey TEXT,
							EmbeddingBlob BLOB,
							EmbeddingDim INTEGER NOT NULL DEFAULT 0,
							SampleCount INTEGER NOT NULL DEFAULT 0,
							IsUserEdited INTEGER NOT NULL DEFAULT 0,
							CreatedUtc TEXT NOT NULL,
							UpdatedUtc TEXT NOT NULL
						);
						PRAGMA user_version = 3;";
					cmd.ExecuteNonQuery();
					var rawEmb = new byte[4 * sizeof(float)];
					Buffer.BlockCopy(new float[] { 0.25f, 0.25f, 0.25f, 0.25f }, 0, rawEmb, 0, rawEmb.Length);
					using var ins = conn.CreateCommand();
					ins.CommandText = "INSERT INTO FaceSubjects (SubjectKey, EmbeddingBlob, EmbeddingDim, SampleCount, CreatedUtc, UpdatedUtc) VALUES ('k_fs', @Blob, 4, 1, '2025-01-01', '2025-01-01');";
					ins.Parameters.AddWithValue("@Blob", rawEmb);
					ins.ExecuteNonQuery();
				}
				using (var dbFsOnly = new PlaylistDatabase(fsOnlyPath))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, dbFsOnly.GetSchemaVersion());
					var allFs = await dbFsOnly.GetAllFaceSubjectsAsync();
					Assert.Single(allFs);
					Assert.Equal(4, allFs[0].Embedding.Length);
				}
				using (var checkFsConn = new SqliteConnection($"Data Source={fsOnlyPath};Pooling=False"))
				{
					checkFsConn.Open();
					using var sel = checkFsConn.CreateCommand();
					sel.CommandText = "SELECT EmbeddingBlob FROM FaceSubjects WHERE SubjectKey = 'k_fs';";
					Assert.True(FaceSubjectRegistry.IsProtectedEmbeddingBlob((byte[])sel.ExecuteScalar()!));
				}

				// 2. Migrate a v3 schema (only VideoFaceSubjects has plaintext embedding blob)
				var v3Path = Path.Combine(tempDir, "v3.db");
				using (var conn = new SqliteConnection($"Data Source={v3Path};Pooling=False"))
				{
					conn.Open();
					using var cmd = conn.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, InPlaylist INTEGER NOT NULL DEFAULT 1);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES ('C:\v3.mp4', 'v3.mp4', 'C:\', 2000, 1);
						CREATE TABLE VideoFaceSubjects (
							FilePath TEXT NOT NULL,
							LocalSubjectId INTEGER NOT NULL,
							SubjectKey TEXT NOT NULL,
							DisplayName TEXT NOT NULL DEFAULT '',
							EmbeddingBlob BLOB,
							AppearanceCount INTEGER NOT NULL DEFAULT 0,
							ScreenTimeMs INTEGER NOT NULL DEFAULT 0,
							FirstSeenMs INTEGER NOT NULL DEFAULT 0,
							LastSeenMs INTEGER NOT NULL DEFAULT 0,
							PRIMARY KEY (FilePath, LocalSubjectId)
						);
						PRAGMA user_version = 3;";
					cmd.ExecuteNonQuery();

					var rawEmb = new byte[4 * sizeof(float)];
					Buffer.BlockCopy(new float[] { 0.5f, 0.5f, 0.5f, 0.5f }, 0, rawEmb, 0, rawEmb.Length);
					using var ins = conn.CreateCommand();
					ins.CommandText = "INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey, EmbeddingBlob) VALUES ('C:\\v3.mp4', 0, 'k0', @Blob);";
					ins.Parameters.AddWithValue("@Blob", rawEmb);
					ins.ExecuteNonQuery();
				}

				using (var db3 = new PlaylistDatabase(v3Path))
				{
					Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, db3.GetSchemaVersion());
					var restored = await db3.GetAllFilesAsync();
					Assert.Single(restored);
					var loadedVfs = await db3.GetVideoFaceSubjectsAsync(@"C:\v3.mp4");
					Assert.Single(loadedVfs);
					Assert.Equal(4, loadedVfs[0].Embedding.Length);
				}

				// Verify plaintext embedding was re-encrypted with DPAPI header on v4 upgrade
				using (var checkConn = new SqliteConnection($"Data Source={v3Path};Pooling=False"))
				{
					checkConn.Open();
					using var sel = checkConn.CreateCommand();
					sel.CommandText = "SELECT EmbeddingBlob FROM VideoFaceSubjects;";
					var storedBlob = (byte[])sel.ExecuteScalar()!;
					Assert.True(FaceSubjectRegistry.IsProtectedEmbeddingBlob(storedBlob));
				}

				// 3. Verify indexes, CRUD, Rename/Merge, Dispose GetSchemaVersion == 0, and Quarantine event
				var crudPath = Path.Combine(tempDir, "crud.db");
				var quarantinedMessages = new List<string>();
				using (var db = new PlaylistDatabase(crudPath))
				{
					db.DatabaseQuarantined += msg => quarantinedMessages.Add(msg);
					Assert.Equal((0, 0), await db.UpsertFilesAsync(Array.Empty<VideoFileInfo>()));

					var v1 = CreateRichVideo(path: @"C:\v\crud1.mp4", title: "T1");
					var v2 = new VideoFileInfo { FilePath = @"C:\v\crud2.mp4", Filename = "crud2.mp4", Directory = @"C:\v" };
					Assert.True(await db.UpsertFileAsync(v1));
					Assert.True(await db.UpsertFileAsync(v2));

					var fetched = await db.GetFileAsync(@"C:\v\crud1.mp4");
					Assert.NotNull(fetched);
					Assert.Equal("Studio", fetched!.Metadata["author"]);
					Assert.Null(await db.GetFileAsync(@"C:\v\does_not_exist.mp4"));

					Assert.Empty(await db.SearchFilesAsync("   "));
					Assert.Single(await db.SearchFilesAsync("crud2"));

					var emb1 = new float[] { 1f, 0f, 0f, 0f };
					var emb2 = new float[] { 0f, 1f, 0f, 0f };
					await db.ResolveAndSaveVideoSubjectsAsync(
						@"C:\v\crud1.mp4",
						new[]
						{
							new ClassifiedFaceSubject { SubjectId = 0, CentroidEmbedding = emb1, AppearanceCount = 2, ScreenTimeMs = 2000 },
							new ClassifiedFaceSubject { SubjectId = 1, CentroidEmbedding = emb2, AppearanceCount = 1, ScreenTimeMs = 1000 }
						},
						linkAcrossVideos: false);

					var allSubjects = await db.GetAllFaceSubjectsAsync();
					Assert.Equal(2, allSubjects.Count);
					var renamedPaths = await db.RenameFaceSubjectAsync(allSubjects[0].SubjectKey, "Named Star");
					Assert.Single(renamedPaths);

					var mergedPaths = await db.MergeFaceSubjectsAsync(allSubjects[0].SubjectKey, new[] { allSubjects[1].SubjectKey });
					Assert.Single(mergedPaths);

					Assert.False(await db.DeleteFileAsync("  "));
					Assert.True(await db.DeleteFileAsync(@"C:\v\crud2.mp4"));
					Assert.Equal(1, await db.ClearAllMediaFilesAsync());
					Assert.Empty(await db.GetAllFilesAsync());
					// Face subjects remain preserved on ClearAllMediaFilesAsync
					Assert.Single(await db.GetAllFaceSubjectsAsync());

					db.Dispose();
					Assert.Equal(0, db.GetSchemaVersion());
				}

				Assert.Empty(quarantinedMessages);

				// Open-time corruption raises StartupQuarantineNotice and quarantines file
				var openCorruptPath = Path.Combine(tempDir, "opencorrupt.db");
				File.WriteAllText(openCorruptPath, "definitely not a sqlite database file");
				using (var recovered = new PlaylistDatabase(openCorruptPath))
				{
					Assert.False(string.IsNullOrWhiteSpace(recovered.StartupQuarantineNotice));
					Assert.Contains(Directory.GetFiles(tempDir), f => Path.GetFileName(f).StartsWith("opencorrupt.db.corrupt.", StringComparison.OrdinalIgnoreCase));
				}
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
