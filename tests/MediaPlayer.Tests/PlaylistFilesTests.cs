using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaylistFilesTests : IDisposable
	{
		private readonly string _dir = Path.Combine(Path.GetTempPath(), "MediaPlayerTests", Guid.NewGuid().ToString("N"));

		public PlaylistFilesTests() => Directory.CreateDirectory(_dir);

		public void Dispose()
		{
			try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
		}

		[Fact]
		public void ParseM3u_ReadsExtInfAndResolvesRelativePaths()
		{
			var text = "#EXTM3U\r\n#EXTINF:125,My Clip\r\nclips\\a.mp4\r\n\r\n# comment\r\n" + @"D:\b.mkv" + "\r\n";

			var entries = PlaylistFiles.ParseM3u(text, @"C:\Lists");

			Assert.Equal(2, entries.Count);
			Assert.Equal(@"C:\Lists\clips\a.mp4", entries[0].FilePath);
			Assert.Equal("My Clip", entries[0].Title);
			Assert.Equal(125_000, entries[0].DurationMs);
			Assert.Equal(@"D:\b.mkv", entries[1].FilePath);
			Assert.Equal(string.Empty, entries[1].Title);
		}

		[Fact]
		public void ParseM3u_SkipsNetworkStreams()
		{
			var entries = PlaylistFiles.ParseM3u("http://example.com/live.m3u8\nrtsp://cam/stream\nfile:///C:/v/a.mp4\n", @"C:\Lists");

			var entry = Assert.Single(entries);
			Assert.Equal(@"C:\v\a.mp4", entry.FilePath);
		}

		[Fact]
		public void ParseM3u_NormalizesParentSegments()
		{
			var entry = Assert.Single(PlaylistFiles.ParseM3u("..\\Videos\\a.mp4", @"C:\Media\Lists"));
			Assert.Equal(@"C:\Media\Videos\a.mp4", entry.FilePath);
		}

		[Fact]
		public void ParseXspf_ReadsTracks()
		{
			const string xml = """
				<?xml version="1.0" encoding="UTF-8"?>
				<playlist version="1" xmlns="http://xspf.org/ns/0/">
				  <trackList>
				    <track><location>file:///C:/v/a%20b.mp4</location><title>A</title><creator>Me</creator><duration>9000</duration></track>
				    <track><location>https://example.com/x.mp4</location></track>
				  </trackList>
				</playlist>
				""";

			var entry = Assert.Single(PlaylistFiles.ParseXspf(Encoding.UTF8.GetBytes(xml), @"C:\Lists"));

			Assert.Equal(@"C:\v\a b.mp4", entry.FilePath);
			Assert.Equal("A", entry.Title);
			Assert.Equal("Me", entry.Artist);
			Assert.Equal(9000, entry.DurationMs);
		}

		[Fact]
		public void ParseXspf_RejectsDocumentTypeDefinitions()
		{
			const string xml = """
				<?xml version="1.0"?>
				<!DOCTYPE lolz [<!ENTITY lol "lol"><!ENTITY lol2 "&lol;&lol;&lol;">]>
				<playlist xmlns="http://xspf.org/ns/0/"><trackList><track><location>&lol2;</location></track></trackList></playlist>
				""";

			Assert.Throws<System.Xml.XmlException>(() => PlaylistFiles.ParseXspf(Encoding.UTF8.GetBytes(xml), @"C:\Lists"));
		}

		[Fact]
		public void Load_UnknownExtensionWithoutM3uHeader_Throws()
		{
			var path = Path.Combine(_dir, "list.txt");
			File.WriteAllText(path, @"C:\v\a.mp4");

			Assert.Throws<NotSupportedException>(() => PlaylistFiles.Load(path));
		}

		[Fact]
		public void Load_UnknownExtensionWithM3uHeader_ParsesAsM3u()
		{
			var path = Path.Combine(_dir, "list.txt");
			File.WriteAllText(path, "#EXTM3U\n" + @"C:\v\a.mp4");

			Assert.Single(PlaylistFiles.Load(path));
		}

		[Fact]
		public void Load_OversizeFile_ThrowsWithoutParsing()
		{
			var path = Path.Combine(_dir, "huge.xspf");
			using (var fs = File.Create(path))
			{
				fs.SetLength(PlaylistFiles.MaxFileBytes + 1);
			}

			Assert.Throws<InvalidDataException>(() => PlaylistFiles.Load(path));
		}

		[Fact]
		public void DecodeText_FallsBackToLatin1ForLegacyM3u()
		{
			var bytes = new byte[] { (byte)'C', (byte)':', (byte)'\\', 0xE9, (byte)'.', (byte)'m', (byte)'p', (byte)'4' };
			Assert.Equal("C:\\é.mp4", PlaylistFiles.DecodeText(bytes));
		}

		[Fact]
		public void ParseXspf_UnescapesRelativeLocations()
		{
			const string xml = """
				<playlist version="1" xmlns="http://xspf.org/ns/0/">
				  <trackList><track><location>clips/a%20b.mp4</location></track></trackList>
				</playlist>
				""";

			var entry = Assert.Single(PlaylistFiles.ParseXspf(Encoding.UTF8.GetBytes(xml), @"C:\Lists"));

			Assert.Equal(@"C:\Lists\clips\a b.mp4", entry.FilePath);
		}

		[Fact]
		public void ParseM3u_KeepsLiteralPercentAndResolvesRootRelativeAgainstPlaylistDrive()
		{
			var entries = PlaylistFiles.ParseM3u("100%25 done.mp4\r\n\\top.mp4\r\n", @"D:\Lists");

			Assert.Equal(@"D:\Lists\100%25 done.mp4", entries[0].FilePath);
			Assert.Equal(@"D:\top.mp4", entries[1].FilePath);
		}

		[Fact]
		public void Save_Xspf_DropsCharactersXmlCannotHold()
		{
			var path = Path.Combine(_dir, "control.xspf");
			var files = new List<VideoFileInfo>
			{
				new() { FilePath = @"C:\v\a.mp4", Filename = "a.mp4", Title = "Bad\u0001Title" }
			};

			PlaylistFiles.Save(path, files);

			Assert.Equal("BadTitle", Assert.Single(PlaylistFiles.Load(path)).Title);
			Assert.False(File.Exists(path + ".tmp"));
		}

		[Theory]
		[InlineData(@"\\server\share\a.mp4")]
		[InlineData("//server/share/a.mp4")]
		[InlineData("file://server/share/a.mp4")]
		[InlineData("file://localhost/C:/v/a.mp4")]
		[InlineData(@"\\?\UNC\server\share\a.mp4")]
		[InlineData(@"\\?\C:\v\a.mp4")]
		[InlineData(@"\\.\pipe\x.mp4")]
		[InlineData(@"\\.\PhysicalDrive0")]
		public void Parse_RejectsUncDeviceExtendedAndRemoteFileUriPathsInAllFormats(string hostileLocation)
		{
			var m3u = "#EXTM3U\r\n" + hostileLocation + "\r\n";
			Assert.Empty(PlaylistFiles.ParseM3u(m3u, @"C:\Lists"));

			var escapedXml = System.Security.SecurityElement.Escape(hostileLocation);
			var xspf = $"<playlist version=\"1\" xmlns=\"http://xspf.org/ns/0/\"><trackList><track><location>{escapedXml}</location></track></trackList></playlist>";
			Assert.Empty(PlaylistFiles.ParseXspf(Encoding.UTF8.GetBytes(xspf), @"C:\Lists"));

			var json = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { FilePath = hostileLocation } });
			Assert.Empty(PlaylistFiles.ParseJson(json, @"C:\Lists"));
		}

		[Fact]
		public void Parse_RejectsRelativeLocationWhenBaseDirIsUnc()
		{
			Assert.Empty(PlaylistFiles.ParseM3u("clip.mp4\r\n", @"\\server\share\lists"));
		}

		[Fact]
		public void NormalizeEntries_RejectsNonLocalPathsAndClampsExtremeDuration()
		{
			var clip = Path.Combine(_dir, "valid.mp4");
			File.WriteAllBytes(clip, new byte[8]);

			var entries = new[]
			{
				new PlaylistEntry { FilePath = @"\\server\share\evil.mp4", DurationMs = 1000 },
				new PlaylistEntry { FilePath = @"\\.\pipe\evil.mp4", DurationMs = 1000 },
				new PlaylistEntry { FilePath = Path.Combine(_dir, "notvideo.txt"), DurationMs = 1000 },
				new PlaylistEntry { FilePath = clip, DurationMs = long.MaxValue }
			};

			var normalized = MainForm.NormalizeEntries(entries, out var skipped);

			Assert.Equal(3, skipped);
			var valid = Assert.Single(normalized);
			Assert.Equal(clip, valid.FilePath);
			Assert.Equal(VideoFileInfo.MaxSafeDurationMs, valid.DurationMs);
			Assert.False(string.IsNullOrEmpty(valid.DurationFormatted));
		}

		[Fact]
		public void SaveJson_OmitsFaceMetadataByDefault_AndIncludesWhenOptedIn()
		{
			var files = new List<VideoFileInfo>
			{
				new()
				{
					FilePath = @"C:\v\clip.mp4",
					Filename = "clip.mp4",
					Title = "Clip",
					Metadata = new Dictionary<string, string>
					{
						["encoder"] = "Lavf",
						[FaceAnalysis.FaceScanMetadata.ScanHashKey] = "abc123",
						[FaceAnalysis.FaceScanMetadata.SubjectsSummaryKey] = "Alice (Female, White)"
					}
				}
			};
			var defaultPath = Path.Combine(_dir, "default.json");
			var optInPath = Path.Combine(_dir, "optin.json");

			PlaylistFiles.Save(defaultPath, files);
			var loadedDefault = Assert.Single(PlaylistFiles.Load(defaultPath));
			Assert.NotNull(loadedDefault.Metadata);
			Assert.Equal("Lavf", loadedDefault.Metadata!["encoder"]);
			Assert.DoesNotContain(loadedDefault.Metadata.Keys, FaceAnalysis.FaceScanMetadata.IsFaceMetadataKey);

			PlaylistFiles.Save(optInPath, files, includeFaceMetadata: true);
			var loadedOptIn = Assert.Single(PlaylistFiles.Load(optInPath));
			Assert.NotNull(loadedOptIn.Metadata);
			Assert.Equal("Alice (Female, White)", loadedOptIn.Metadata![FaceAnalysis.FaceScanMetadata.SubjectsSummaryKey]);
		}

		[Fact]
		public void ParseM3uWithReport_FlagsTruncationAboveMaxEntries()
		{
			var sb = new StringBuilder("#EXTM3U\n", 2_000_000);
			for (int i = 0; i < PlaylistFiles.MaxEntries + 1; i++)
			{
				sb.Append(@"C:\v\").Append(i).Append(".mp4\n");
			}

			var result = PlaylistFiles.ParseM3uWithReport(sb.ToString(), @"C:\Lists");

			Assert.Equal(PlaylistFiles.MaxEntries, result.Entries.Count);
			Assert.True(result.Truncated);
		}

		[Fact]
		public void Save_RejectsMoreThanMaxEntries()
		{
			var files = Enumerable.Range(0, PlaylistFiles.MaxEntries + 1)
				.Select(i => new VideoFileInfo { FilePath = $@"C:\v\{i}.mp4", Filename = $"{i}.mp4" })
				.ToList();
			var path = Path.Combine(_dir, "toomany.m3u8");

			Assert.Throws<InvalidDataException>(() => PlaylistFiles.Save(path, files));
		}

		[Theory]
		[InlineData("list.m3u8")]
		[InlineData("list.m3u")]
		[InlineData("list.xspf")]
		[InlineData("list.json")]
		public void SaveThenLoad_RoundTripsEntries(string fileName)
		{
			var files = new List<VideoFileInfo>
			{
				new() { FilePath = @"C:\v\first clip.mp4", Filename = "first clip.mp4", Title = "First", DurationMs = 61_000 },
				new() { FilePath = @"C:\v\Ünïcode – second.mkv", Filename = "Ünïcode – second.mkv" }
			};
			var path = Path.Combine(_dir, fileName);

			PlaylistFiles.Save(path, files);
			var loaded = PlaylistFiles.Load(path);

			Assert.Equal(files.Select(f => f.FilePath), loaded.Select(e => e.FilePath));
			Assert.Equal("First", loaded[0].Title);
			Assert.Equal(61_000, loaded[0].DurationMs);
		}

		[Fact]
		public void ParseXspfWithReport_FlagsTruncationAboveMaxEntries()
		{
			var sb = new StringBuilder();
			sb.Append("<playlist version=\"1\" xmlns=\"http://xspf.org/ns/0/\"><trackList>");
			for (int i = 0; i < PlaylistFiles.MaxEntries + 2; i++)
			{
				sb.Append("<track><location>file:///C:/v/").Append(i).Append(".mp4</location></track>");
			}
			sb.Append("</trackList></playlist>");

			var result = PlaylistFiles.ParseXspfWithReport(Encoding.UTF8.GetBytes(sb.ToString()), @"C:\Lists");

			Assert.Equal(PlaylistFiles.MaxEntries, result.Entries.Count);
			Assert.True(result.Truncated);
		}

		[Fact]
		public void ParseJsonWithReport_FlagsTruncationAboveMaxEntries()
		{
			var sb = new StringBuilder();
			sb.Append('[');
			for (int i = 0; i < PlaylistFiles.MaxEntries + 2; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append("{\"FilePath\":\"C:\\\\v\\\\").Append(i).Append(".mp4\"}");
			}
			sb.Append(']');

			var result = PlaylistFiles.ParseJsonWithReport(sb.ToString(), @"C:\Lists");

			Assert.Equal(PlaylistFiles.MaxEntries, result.Entries.Count);
			Assert.True(result.Truncated);
		}

		[Fact]
		public void ParseJson_RejectsNestingDepth9_AndIgnoresDollarType()
		{
			// Depth 9 exceeds MaxDepth = 8 and must throw JsonReaderException.
			const string deepJson = """[{"FilePath":"C:\\v\\a.mp4","Extra":{"a":{"b":{"c":{"d":{"e":{"f":{"g":1}}}}}}}}]""";
			Assert.Throws<Newtonsoft.Json.JsonReaderException>(() => PlaylistFiles.ParseJson(deepJson, @"C:\Lists"));

			// $type hints must be ignored safely (TypeNameHandling.None).
			const string typedJson = """
				[{
				  "$type": "System.Diagnostics.Process, System.Diagnostics.Process",
				  "FilePath": "C:\\v\\safe.mp4",
				  "Title": "Safe Clip"
				}]
				""";
			var entry = Assert.Single(PlaylistFiles.ParseJson(typedJson, @"C:\Lists"));
			Assert.Equal(@"C:\v\safe.mp4", entry.FilePath);
			Assert.Equal("Safe Clip", entry.Title);
		}

		[Fact]
		public void Load_Utf16BomM3u_DecodesProperly()
		{
			var path = Path.Combine(_dir, "utf16.m3u");
			var content = "#EXTM3U\r\n#EXTINF:42,Café Clip\r\nC:\\v\\café.mp4\r\n";
			var preamble = Encoding.Unicode.GetPreamble();
			var body = Encoding.Unicode.GetBytes(content);
			var all = new byte[preamble.Length + body.Length];
			Buffer.BlockCopy(preamble, 0, all, 0, preamble.Length);
			Buffer.BlockCopy(body, 0, all, preamble.Length, body.Length);
			File.WriteAllBytes(path, all);

			var entry = Assert.Single(PlaylistFiles.Load(path));
			Assert.Equal(@"C:\v\café.mp4", entry.FilePath);
			Assert.Equal("Café Clip", entry.Title);
			Assert.Equal(42_000, entry.DurationMs);
		}

		[Fact]
		public void SaveThenLoad_JsonMetadataRoundTripsNonFaceKeys()
		{
			var path = Path.Combine(_dir, "meta.json");
			var files = new List<VideoFileInfo>
			{
				new()
				{
					FilePath = @"C:\v\movie.mp4",
					Filename = "movie.mp4",
					Title = "Movie",
					Artist = "Director",
					Album = "Collection",
					Genre = "Sci-Fi",
					Comment = "Restored",
					DurationMs = 95_000,
					Metadata = new Dictionary<string, string>
					{
						["encoder"] = "Lavf61",
						["custom_tag"] = "value-123"
					}
				}
			};

			PlaylistFiles.Save(path, files);
			var loaded = Assert.Single(PlaylistFiles.Load(path));
			Assert.Equal("Director", loaded.Artist);
			Assert.Equal("Collection", loaded.Album);
			Assert.Equal("Sci-Fi", loaded.Genre);
			Assert.Equal("Restored", loaded.Comment);
			Assert.NotNull(loaded.Metadata);
			Assert.Equal("Lavf61", loaded.Metadata!["encoder"]);
			Assert.Equal("value-123", loaded.Metadata["custom_tag"]);
		}

		[Fact]
		public void Save_WhenValidationFails_LeavesExistingFileIntact()
		{
			var path = Path.Combine(_dir, "existing.m3u8");
			const string original = "#EXTM3U\r\nC:\\v\\keep.mp4\r\n";
			File.WriteAllText(path, original);

			var tooMany = Enumerable.Range(0, PlaylistFiles.MaxEntries + 1)
				.Select(i => new VideoFileInfo { FilePath = $@"C:\v\{i}.mp4", Filename = $"{i}.mp4" })
				.ToList();

			Assert.Throws<InvalidDataException>(() => PlaylistFiles.Save(path, tooMany));
			Assert.Equal(original, File.ReadAllText(path));
			Assert.False(File.Exists(path + ".tmp"));
		}

		[Fact]
		public void Save_JsonExceeding16Mb_ThrowsInsteadOfSilentlyDroppingMetadata()
		{
			// D-19: Export with rich metadata exceeding 16 MB must throw InvalidDataException rather than silently discarding metadata.
			var path = Path.Combine(_dir, "huge_meta.json");
			var bigValue = new string('M', 40_000);
			var files = Enumerable.Range(0, 450)
				.Select(i => new VideoFileInfo
				{
					FilePath = $@"C:\v\clip_{i:D4}.mp4",
					Filename = $"clip_{i:D4}.mp4",
					Metadata = new Dictionary<string, string> { ["notes"] = bigValue }
				})
				.ToList();

			Assert.Throws<InvalidDataException>(() => PlaylistFiles.Save(path, files));
			Assert.False(File.Exists(path));
			Assert.False(File.Exists(path + ".tmp"));
		}

		[Fact]
		public void Save_WhenDestinationMoveFails_PreservesExistingContentAndDeletesTempFile()
		{
			// App1-E7: Real atomic-save failure test — hold an exclusive lock on the destination file so
			// writing the .tmp sibling succeeds but File.Move throws IOException; original content must survive and .tmp be removed.
			var path = Path.Combine(_dir, "locked.m3u8");
			const string original = "#EXTM3U\r\nC:\\v\\original.mp4\r\n";
			File.WriteAllText(path, original);

			var replacement = new List<VideoFileInfo>
			{
				new() { FilePath = @"C:\v\new.mp4", Filename = "new.mp4" }
			};

			using (var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
			{
				var ex = Assert.ThrowsAny<Exception>(() => PlaylistFiles.Save(path, replacement));
				Assert.True(ex is IOException or UnauthorizedAccessException, $"Unexpected exception type: {ex.GetType().Name}");
			}

			Assert.Equal(original, File.ReadAllText(path));
			Assert.False(File.Exists(path + ".tmp"));
		}

		[Fact]
		public void LoadSaveParseAndDecode_CoverBoundarySizesEncodingsXmlSafeAndMalformedInputs()
		{
			// Missing file throws FileNotFoundException.
			Assert.Throws<FileNotFoundException>(() => PlaylistFiles.LoadWithReport(Path.Combine(_dir, "does_not_exist.m3u8")));

			// Exact MaxFileBytes (16 MiB) M3U loads cleanly; MaxFileBytes + 1 throws InvalidDataException naming exact MB limits.
			var exactPath = Path.Combine(_dir, "exact16mb.m3u8");
			var header = System.Text.Encoding.ASCII.GetBytes("#EXTM3U\n");
			var exactBytes = new byte[PlaylistFiles.MaxFileBytes];
			Array.Fill(exactBytes, (byte)' ');
			Array.Copy(header, exactBytes, header.Length);
			exactBytes[^1] = (byte)'\n';
			File.WriteAllBytes(exactPath, exactBytes);
			Assert.Empty(PlaylistFiles.Load(exactPath));

			var over17Path = Path.Combine(_dir, "over17mb.m3u8");
			using (var fs = File.Create(over17Path))
			{
				fs.SetLength(17L * 1024 * 1024);
			}
			var sizeEx = Assert.Throws<InvalidDataException>(() => PlaylistFiles.LoadWithReport(over17Path));
			Assert.Contains("17 MB", sizeEx.Message, StringComparison.Ordinal);
			Assert.Contains("16 MB", sizeEx.Message, StringComparison.Ordinal);

			// Exact MaxEntries (100,000) succeeds on M3U save; MaxEntries + 1 throws.
			var shortItem = new VideoFileInfo { FilePath = @"C:\a.mp4", Filename = "a.mp4" };
			var exact100k = Enumerable.Repeat(shortItem, PlaylistFiles.MaxEntries).ToList();
			var save100kPath = Path.Combine(_dir, "exact100k.m3u8");
			PlaylistFiles.Save(save100kPath, exact100k);
			Assert.True(File.Exists(save100kPath));
			File.Delete(save100kPath);

			// JSON indentation boundary: 2,000 entries -> indented; 2,001 entries -> compact.
			var json2000Path = Path.Combine(_dir, "j2000.json");
			var json2001Path = Path.Combine(_dir, "j2001.json");
			PlaylistFiles.Save(json2000Path, Enumerable.Repeat(shortItem, 2_000).ToList());
			PlaylistFiles.Save(json2001Path, Enumerable.Repeat(shortItem, 2_001).ToList());
			Assert.Contains("\n  {", File.ReadAllText(json2000Path), StringComparison.Ordinal);
			Assert.DoesNotContain("\n  {", File.ReadAllText(json2001Path), StringComparison.Ordinal);

			// JSON compact retry when indented > 16 MiB and compact <= 16 MiB preserves metadata and respects includeFaceMetadata.
			var metaTemplate = Enumerable.Range(0, 460).ToDictionary(i => $"k{i:D3}", _ => "v");
			metaTemplate["face_subjects"] = "SecretFace";
			var compactRetryItems = Enumerable.Range(0, 2_000).Select(i => new VideoFileInfo
			{
				FilePath = $@"C:\v\{i:D4}.mp4",
				Filename = $"{i:D4}.mp4",
				Metadata = metaTemplate
			}).ToList();
			var indentedPreview = PlaylistFiles.BuildJson(compactRetryItems, includeFaceMetadata: true, indented: true);
			var compactPreview = PlaylistFiles.BuildJson(compactRetryItems, includeFaceMetadata: true, indented: false);
			Assert.True(indentedPreview.Length > PlaylistFiles.MaxFileBytes, $"Expected indented > 16 MiB, got {indentedPreview.Length}.");
			Assert.True(compactPreview.Length <= PlaylistFiles.MaxFileBytes, $"Expected compact <= 16 MiB, got {compactPreview.Length}.");
			var retryFaceOff = Path.Combine(_dir, "retry_face_off.json");
			var retryFaceOn = Path.Combine(_dir, "retry_face_on.json");
			PlaylistFiles.Save(retryFaceOff, compactRetryItems, includeFaceMetadata: false);
			PlaylistFiles.Save(retryFaceOn, compactRetryItems, includeFaceMetadata: true);
			var retryOffText = File.ReadAllText(retryFaceOff);
			Assert.DoesNotContain("\n  {", retryOffText, StringComparison.Ordinal);
			Assert.Contains("\"k000\":\"v\"", retryOffText, StringComparison.Ordinal);
			Assert.DoesNotContain("SecretFace", retryOffText, StringComparison.Ordinal);
			Assert.Contains("SecretFace", File.ReadAllText(retryFaceOn), StringComparison.Ordinal);
			File.Delete(retryFaceOff);
			File.Delete(retryFaceOn);

			// M3U exact MaxFileBytes save succeeds (tests writtenBytes > MaxFileBytes vs >=).
			var m3uHeaderLen = System.Text.Encoding.UTF8.GetByteCount("#EXTM3U\r\n");
			var linePrefixLen = System.Text.Encoding.UTF8.GetByteCount("#EXTINF:-1,\r\nC:\\a.mp4\r\n");
			var fillerLen = (int)(PlaylistFiles.MaxFileBytes - m3uHeaderLen - linePrefixLen);
			var exactSavePath = Path.Combine(_dir, "exact_save.m3u8");
			PlaylistFiles.Save(exactSavePath, new[] { new VideoFileInfo { FilePath = @"C:\a.mp4", Filename = "a.mp4", Title = new string('x', fillerLen) } });
			Assert.Equal(PlaylistFiles.MaxFileBytes, new FileInfo(exactSavePath).Length);
			File.Delete(exactSavePath);

			// M3U blank lines between #EXTINF and path preserve pending title/duration; #EXTINF malformed/zero/clamped durations.
			var maxSec = (VideoFileInfo.MaxSafeDurationMs / 1000.0).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
			var m3uText = $"#EXTM3U\r\n#EXTINF:12.5,Kept Title\r\n\r\n   \r\nclip1.mp4\r\n" +
				$"#EXTINF:0,ZeroDur\r\nclip2.mp4\r\n" +
				$"#EXTINF:-5,NegDur\r\nclip3.mp4\r\n" +
				$"#EXTINF:NaN,NanDur\r\nclip4.mp4\r\n" +
				$"#EXTINF:Infinity,InfDur\r\nclip5.mp4\r\n" +
				$"#EXTINF:999999999999999,HugeDur\r\nclip6.mp4\r\n" +
				$"#EXTINF:{maxSec},ExactMax\r\nclip7.mp4\r\n" +
				$"#EXTINF:notanumber,BadDur\r\nclip8.mp4\r\n";
			var m3uEntries = PlaylistFiles.ParseM3u(m3uText, @"C:\Media");
			Assert.Equal(8, m3uEntries.Count);
			Assert.Equal("Kept Title", m3uEntries[0].Title);
			Assert.Equal(12_500L, m3uEntries[0].DurationMs);
			Assert.Equal(@"C:\Media\clip1.mp4", m3uEntries[0].FilePath);
			Assert.Equal(0L, m3uEntries[1].DurationMs);
			Assert.Equal(0L, m3uEntries[2].DurationMs);
			Assert.Equal(0L, m3uEntries[3].DurationMs);
			Assert.Equal(0L, m3uEntries[4].DurationMs);
			Assert.Equal(VideoFileInfo.MaxSafeDurationMs, m3uEntries[5].DurationMs);
			Assert.Equal(VideoFileInfo.MaxSafeDurationMs, m3uEntries[6].DurationMs);
			Assert.Equal(0L, m3uEntries[7].DurationMs);

			// BuildXspf declaration, non-local fallback location, and omission of blank creator/album/annotation elements.
			var xspfDoc = PlaylistFiles.BuildXspf(new[]
			{
				new VideoFileInfo { FilePath = @"C:\Media\ok.mp4", Filename = "ok.mp4", Title = "T", Artist = "   ", Album = "", Comment = "\t" },
				new VideoFileInfo { FilePath = @"\\server\share\nonlocal.mp4", Filename = "nonlocal.mp4", Artist = "Art", Album = "Alb", Comment = "Com", DurationMs = 5_000 }
			});
			Assert.NotNull(xspfDoc.Declaration);
			Assert.Equal("1.0", xspfDoc.Declaration!.Version);
			Assert.Equal("utf-8", xspfDoc.Declaration.Encoding);
			System.Xml.Linq.XNamespace ns = "http://xspf.org/ns/0/";
			var tracks = xspfDoc.Descendants(ns + "track").ToList();
			Assert.Equal(2, tracks.Count);
			Assert.Null(tracks[0].Element(ns + "creator"));
			Assert.Null(tracks[0].Element(ns + "album"));
			Assert.Null(tracks[0].Element(ns + "annotation"));
			Assert.Null(tracks[0].Element(ns + "duration"));
			Assert.Equal(@"\\server\share\nonlocal.mp4", tracks[1].Element(ns + "location")!.Value);
			Assert.Equal("Art", tracks[1].Element(ns + "creator")!.Value);
			Assert.Equal("Alb", tracks[1].Element(ns + "album")!.Value);
			Assert.Equal("Com", tracks[1].Element(ns + "annotation")!.Value);

			// XmlSafe preserves valid UTF-16 surrogate pairs and strips invalid XML 1.0 control chars and unpaired surrogates.
			Assert.Equal("a\U0001F600b", PlaylistFiles.XmlSafe("a\u0001\U0001F600b\u0002"));
			Assert.Equal("xy", PlaylistFiles.XmlSafe("x\uD800y"));
			Assert.Equal("pq", PlaylistFiles.XmlSafe("p\uDC00q"));

			// BuildJson omits Metadata when includeMetadata=false, empty, or containing only face_* keys with includeFaceMetadata=false.
			var faceOnly = new VideoFileInfo { FilePath = @"C:\v\f.mp4", Filename = "f.mp4", Metadata = new Dictionary<string, string> { ["face_count"] = "1" } };
			var withNormal = new VideoFileInfo { FilePath = @"C:\v\n.mp4", Filename = "n.mp4", Metadata = new Dictionary<string, string> { ["codec"] = "h264" } };
			var emptyMeta = new VideoFileInfo { FilePath = @"C:\v\e.mp4", Filename = "e.mp4" };
			Assert.DoesNotContain("\"Metadata\"", PlaylistFiles.BuildJson(new[] { withNormal }, includeMetadata: false, indented: false), StringComparison.Ordinal);
			Assert.DoesNotContain("\"Metadata\"", PlaylistFiles.BuildJson(new[] { emptyMeta }, includeMetadata: true, indented: false), StringComparison.Ordinal);
			Assert.DoesNotContain("\"Metadata\"", PlaylistFiles.BuildJson(new[] { faceOnly }, includeFaceMetadata: false, indented: false), StringComparison.Ordinal);
			Assert.Contains("\"face_count\"", PlaylistFiles.BuildJson(new[] { faceOnly }, includeFaceMetadata: true, indented: false), StringComparison.Ordinal);

			// TryResolveLocation edge cases: out path reset, empty baseDir, percent-encoded whitespace/UNC, single-letter scheme.
			Assert.False(PlaylistFiles.TryResolveLocation("   ", @"C:\Media", out var emptyOut));
			Assert.Equal(string.Empty, emptyOut);
			Assert.False(PlaylistFiles.TryResolveLocation("%20%20", @"C:\Media", out _, uriEscaped: true));
			Assert.False(PlaylistFiles.TryResolveLocation("%5C%5Cserver%5Cshare%5Ca.mp4", @"C:\Media", out _, uriEscaped: true));
			Assert.False(PlaylistFiles.TryResolveLocation("http://example.com/a.mp4", @"C:\Media", out _));
			Assert.False(PlaylistFiles.TryResolveLocation("file://server/share/a.mp4", @"C:\Media", out _));
			Assert.True(PlaylistFiles.TryResolveLocation("C:rel.mp4", @"C:\Media", out var driveRel));
			Assert.StartsWith(@"C:\", driveRel, StringComparison.OrdinalIgnoreCase);
			Assert.True(PlaylistFiles.TryResolveLocation("relative.mp4", "", out var relEmptyBase));
			Assert.Equal(Path.GetFullPath("relative.mp4"), relEmptyBase);
			Assert.True(PlaylistFiles.TryResolveLocation(@"C:\Media\abs.mp4", "", out var absEmptyBase));
			Assert.Equal(@"C:\Media\abs.mp4", absEmptyBase);

			// DecodeText BOM boundary checks (single-byte matches must NOT trigger UTF-16 or throw) and Latin-1 fallback.
			Assert.Equal("\u00FFA", PlaylistFiles.DecodeText(new byte[] { 0xFF, (byte)'A' }));
			Assert.Equal("\u00FEA", PlaylistFiles.DecodeText(new byte[] { 0xFE, (byte)'A' }));
			Assert.Equal("A\u00FF", PlaylistFiles.DecodeText(new byte[] { (byte)'A', 0xFF }));
			Assert.Equal("A\u00FE", PlaylistFiles.DecodeText(new byte[] { (byte)'A', 0xFE }));
			Assert.Equal("\u00EF\u00BB", PlaylistFiles.DecodeText(new byte[] { 0xEF, 0xBB }));
			Assert.Equal("\u00EF\u00BBX", PlaylistFiles.DecodeText(new byte[] { 0xEF, 0xBB, (byte)'X' }));
			Assert.Equal("caf\u00E9", PlaylistFiles.DecodeText(new byte[] { (byte)'c', (byte)'a', (byte)'f', 0xE9 }));
			Assert.Equal("ok", PlaylistFiles.DecodeText(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'o', (byte)'k' }));
		}
	}

	public sealed class PathValidatorTests
	{
		[Theory]
		[InlineData(@"C:\Media\a.mp4", @"C:\Media", true)]
		[InlineData(@"C:\Media", @"C:\Media", true)]
		[InlineData(@"C:\Media\", @"C:\Media", true)]
		[InlineData(@"c:\media\sub\a.mp4", @"C:\Media\", true)]
		[InlineData(@"C:\MediaBackup\a.mp4", @"C:\Media", false)]
		[InlineData(@"C:\Med", @"C:\Media", false)]
		[InlineData(@"D:\a.mp4", @"D:\", true)]
		public void IsSameOrUnder_RespectsDirectoryBoundaries(string path, string root, bool expected)
		{
			Assert.Equal(expected, PathValidator.IsSameOrUnder(path, root));
		}

		[Fact]
		public void IsDirectorySafeToScan_RejectsWindowsDirectory()
		{
			var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
			Assert.False(PathValidator.IsDirectorySafeToScan(Path.Combine(windows, "System32")));
		}
	}
}
