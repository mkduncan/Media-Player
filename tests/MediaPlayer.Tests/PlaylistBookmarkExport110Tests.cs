using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public class PlaylistBookmarkExport110Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"MediaPlayer_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try
			{
				if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
			}
			catch
			{
				// Best-effort cleanup on Windows.
			}
		}

		private static byte[] MakeDistinctBytes(int seed, int length = (ContentFingerprintHelper.ChunkSizeBytes * 2) + 2048)
		{
			var data = new byte[length];
			new Random(seed).NextBytes(data);
			return data;
		}

		[Fact]
		public void PlaylistFiles_JsonAndXspf_RoundTripBookmarksAndFingerprints_AndIgnoreForeignExtensions()
		{
			var dir = CreateTempDir("bm_io");
			try
			{
				var clip1 = Path.Combine(dir, "clip1.mp4");
				var clip2 = Path.Combine(dir, "clip2.mp4");
				var files = new[]
				{
					new VideoFileInfo { FilePath = clip1, Filename = "clip1.mp4", Title = "Clip One", DurationMs = 60_000 },
					new VideoFileInfo { FilePath = clip2, Filename = "clip2.mp4", Title = "Clip Two", DurationMs = 30_000 }
				};
				var bookmarks = new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase)
				{
					[clip1] = new PlaylistFileBookmarks
					{
						ContentFingerprint = "v1:12345:abcdef",
						Bookmarks = new List<PlaylistBookmarkEntry>
						{
							new() { Name = "Intro\u0007 Mark", PositionMs = 5_000, CreatedUtc = "2026-12-19T10:00:00Z" },
							new() { Name = "   ", PositionMs = 22_500, CreatedUtc = null }
						}
					}
				};

				// JSON round-trip
				var jsonPath = Path.Combine(dir, "list.json");
				PlaylistFiles.Save(jsonPath, files, includeFaceMetadata: false, bookmarksByPath: bookmarks);
				var jsonEntries = PlaylistFiles.Load(jsonPath);
				Assert.Equal(2, jsonEntries.Count);
				Assert.Equal("v1:12345:abcdef", jsonEntries[0].ContentFingerprint);
				Assert.NotNull(jsonEntries[0].Bookmarks);
				Assert.Equal(2, jsonEntries[0].Bookmarks!.Count);
				Assert.Equal("Intro Mark", jsonEntries[0].Bookmarks![0].Name);
				Assert.Equal(5_000L, jsonEntries[0].Bookmarks![0].PositionMs);
				Assert.Equal("2026-12-19T10:00:00Z", jsonEntries[0].Bookmarks![0].CreatedUtc);
				Assert.Equal("Bookmark at 00:22", jsonEntries[0].Bookmarks![1].Name);
				Assert.Equal(22_500L, jsonEntries[0].Bookmarks![1].PositionMs);
				Assert.Null(jsonEntries[1].ContentFingerprint);
				Assert.Null(jsonEntries[1].Bookmarks);

				var rawJson = File.ReadAllText(jsonPath, Encoding.UTF8);
				Assert.DoesNotContain("\"Bookmarks\": null", rawJson, StringComparison.Ordinal);
				Assert.DoesNotContain("\"ContentFingerprint\": null", rawJson, StringComparison.Ordinal);

				// XSPF round-trip + namespace check
				var xspfPath = Path.Combine(dir, "list.xspf");
				PlaylistFiles.Save(xspfPath, files, includeFaceMetadata: false, bookmarksByPath: bookmarks);
				var doc = XDocument.Load(xspfPath);
				XNamespace xspf = "http://xspf.org/ns/0/";
				XNamespace mp = PlaylistFiles.MediaPlayerXspfNamespace;
				var ext = doc.Descendants(xspf + "extension").Single();
				Assert.Equal(PlaylistFiles.MediaPlayerXspfExtensionApp, (string?)ext.Attribute("application"));
				Assert.Equal("v1:12345:abcdef", (string?)ext.Element(mp + "bookmarks")?.Attribute("fingerprint"));

				var xspfEntries = PlaylistFiles.Load(xspfPath);
				Assert.Equal(2, xspfEntries.Count);
				Assert.Equal("v1:12345:abcdef", xspfEntries[0].ContentFingerprint);
				Assert.Equal(2, xspfEntries[0].Bookmarks!.Count);
				Assert.Equal("Intro Mark", xspfEntries[0].Bookmarks![0].Name);
				Assert.Equal(5_000L, xspfEntries[0].Bookmarks![0].PositionMs);
				Assert.Equal("2026-12-19T10:00:00Z", xspfEntries[0].Bookmarks![0].CreatedUtc);
				Assert.Equal("Bookmark at 00:22", xspfEntries[0].Bookmarks![1].Name);
				Assert.Null(xspfEntries[1].Bookmarks);

				// Foreign extension, malformed positionMs, and negative/oversized clamping
				var handcrafted = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<playlist version=""1"" xmlns=""http://xspf.org/ns/0/"">
  <trackList>
    <track>
      <location>{new Uri(clip1).AbsoluteUri}</location>
      <title>Clip One</title>
      <extension application=""https://example.com/other"">
        <mp:bookmarks xmlns:mp=""{PlaylistFiles.MediaPlayerXspfExtensionApp}"" fingerprint=""wrong"">
          <mp:bookmark positionMs=""1000"">Ignored Foreign</mp:bookmark>
        </mp:bookmarks>
      </extension>
      <extension application=""{PlaylistFiles.MediaPlayerXspfExtensionApp}"">
        <mp:bookmarks xmlns:mp=""{PlaylistFiles.MediaPlayerXspfExtensionApp}"" fingerprint=""v1:9:aaa"">
          <mp:bookmark positionMs=""not-a-number"">BadPos</mp:bookmark>
          <mp:bookmark>MissingPos</mp:bookmark>
          <mp:bookmark positionMs=""-500"">ClampedZero</mp:bookmark>
          <mp:bookmark positionMs=""99999999999999"">ClampedMax</mp:bookmark>
        </mp:bookmarks>
      </extension>
      <extension application=""{PlaylistFiles.MediaPlayerXspfExtensionApp}"">
        <other/>
      </extension>
    </track>
  </trackList>
</playlist>";
				var craftedEntries = PlaylistFiles.ParseXspf(Encoding.UTF8.GetBytes(handcrafted), dir);
				Assert.Single(craftedEntries);
				Assert.Equal("v1:9:aaa", craftedEntries[0].ContentFingerprint);
				Assert.Equal(2, craftedEntries[0].Bookmarks!.Count);
				Assert.Equal("ClampedZero", craftedEntries[0].Bookmarks![0].Name);
				Assert.Equal(0L, craftedEntries[0].Bookmarks![0].PositionMs);
				Assert.Equal("ClampedMax", craftedEntries[0].Bookmarks![1].Name);
				Assert.Equal(VideoFileInfo.MaxSafeDurationMs, craftedEntries[0].Bookmarks![1].PositionMs);

				// JSON null bookmark entry + clamping
				var craftedJson = $"[{{\"FilePath\":{Newtonsoft.Json.JsonConvert.SerializeObject(clip1)},\"ContentFingerprint\":\"  v1:1:abc  \",\"Bookmarks\":[null,{{\"Name\":\"Neg\",\"PositionMs\":-42}},{{\"Name\":\"\",\"PositionMs\":99999999999999}}]}}]";
				var parsedJson = PlaylistFiles.ParseJson(craftedJson, dir);
				Assert.Single(parsedJson);
				Assert.Equal("v1:1:abc", parsedJson[0].ContentFingerprint);
				Assert.Equal(2, parsedJson[0].Bookmarks!.Count);
				Assert.Equal(0L, parsedJson[0].Bookmarks![0].PositionMs);
				Assert.Equal(VideoFileInfo.MaxSafeDurationMs, parsedJson[0].Bookmarks![1].PositionMs);

				// JSON with empty bookmarks strips fingerprint
				var emptyBmJson = $"[{{\"FilePath\":{Newtonsoft.Json.JsonConvert.SerializeObject(clip1)},\"ContentFingerprint\":\"v1:1:abc\",\"Bookmarks\":[null]}}]";
				var parsedEmpty = PlaylistFiles.ParseJson(emptyBmJson, dir);
				Assert.Null(parsedEmpty[0].Bookmarks);
				Assert.Null(parsedEmpty[0].ContentFingerprint);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PlaylistDatabase_ImportBookmarks_Deduplicates_HandlesMismatch_AndReattachesByFingerprint()
		{
			var dir = CreateTempDir("bm_db_imp");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				var realFile = Path.Combine(dir, "real.mkv");
				var otherFile = Path.Combine(dir, "other.mkv");
				var movedReal = Path.Combine(dir, "real_renamed.mkv");
				File.WriteAllBytes(realFile, MakeDistinctBytes(101));
				File.WriteAllBytes(otherFile, MakeDistinctBytes(202));

				var realFp = ContentFingerprintHelper.ComputeForFile(realFile)!;
				var otherFp = ContentFingerprintHelper.ComputeForFile(otherFile)!;
				Assert.NotEqual(realFp, otherFp);

				using var db = new PlaylistDatabase(dbPath);
				Assert.Empty(await db.GetBookmarksForFilesAsync(Array.Empty<string>()));
				Assert.Equal(0, await db.ImportBookmarksAsync(Array.Empty<PlaylistDatabase.BookmarkImportItem>()));

				// Existing bookmark without fingerprint should be backfilled on duplicate import.
				Assert.NotNull(await db.AddBookmarkAsync(realFile, "Start", 4_000, contentFingerprint: null));
				var importItems = new[]
				{
					new PlaylistDatabase.BookmarkImportItem(
						realFile,
						realFp,
						new List<PlaylistBookmarkEntry>
						{
							new() { Name = "Start", PositionMs = 4_000, CreatedUtc = "2026-12-19T10:00:00Z" },
							new() { Name = "Second", PositionMs = 12_000, CreatedUtc = "2026-12-19T10:01:00Z" }
						}),
					// Mismatched content at otherFile carrying realFile's fingerprint must NOT attach to otherFile.
					new PlaylistDatabase.BookmarkImportItem(
						otherFile,
						realFp,
						new List<PlaylistBookmarkEntry>
						{
							new() { Name = "FromExport", PositionMs = 18_000, CreatedUtc = "2026-12-19T10:02:00Z" }
						})
				};

				Assert.Equal(2, await db.ImportBookmarksAsync(importItems));
				// Re-importing exact same batch inserts 0 duplicates.
				Assert.Equal(0, await db.ImportBookmarksAsync(importItems));

				var realMarks = await db.GetBookmarksAsync(realFile);
				Assert.Equal(2, realMarks.Count);
				Assert.Equal(new[] { "Start", "Second" }, realMarks.Select(b => b.Name).ToArray());
				Assert.Empty(await db.GetBookmarksAsync(otherFile));

				var exported = await db.GetBookmarksForFilesAsync(new[] { realFile, realFile, " ", otherFile });
				Assert.Single(exported);
				Assert.Equal(realFp, exported[realFile].ContentFingerprint);
				Assert.Equal(2, exported[realFile].Bookmarks.Count);

				// Move real.mkv -> real_renamed.mkv; opening/reattaching moves real.mkv's 2 bookmarks AND claims parked FromExport.
				File.Move(realFile, movedReal);
				Assert.True(await db.ReattachByFingerprintAsync(movedReal, realFp));
				var renamedMarks = await db.GetBookmarksAsync(movedReal);
				Assert.Equal(3, renamedMarks.Count);
				Assert.Equal(new[] { "Start", "Second", "FromExport" }, renamedMarks.Select(b => b.Name).ToArray());
				Assert.Empty(await db.GetBookmarksAsync($"fingerprint:{realFp}"));
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Theory]
		[InlineData(".json")]
		[InlineData(".xspf")]
		public async Task MainForm_ExportPlaylistWithBookmarks_DeleteDatabase_ImportRestoresEveryBookmarkAtExactTime(string extension)
		{
			var dir = CreateTempDir("bm_roundtrip");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			var dbPath = Path.Combine(dataDir, "playlist.db");
			var playlistPath = Path.Combine(dir, "traveling" + extension);
			var clip1 = Path.Combine(dir, "clip1.mkv");
			var clip2 = Path.Combine(dir, "clip2.mkv");
			var clip2Moved = Path.Combine(dir, "clip2_moved.mkv");
			File.WriteAllBytes(clip1, MakeDistinctBytes(303));
			File.WriteAllBytes(clip2, MakeDistinctBytes(404));

			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);

				// Session 1: add bookmarks and export playlist.
				using (var db1 = new PlaylistDatabase(dbPath))
				{
					StaTestHelper.Run(() =>
					{
						using var backend = new FakePlaybackBackend { Length = 60_000 };
						using var form = new MainForm();
						form.InitializeForTestsWithBackend(backend);
						form.AttachPlaylistDatabaseForTests(db1);
						form.SkipFileExistenceCheckForTests = false;
						form.Show();
						try
						{
							var f1 = new VideoFileInfo { FilePath = clip1, Filename = "clip1.mkv", Directory = dir, DurationMs = 60_000 };
							var f2 = new VideoFileInfo { FilePath = clip2, Filename = "clip2.mkv", Directory = dir, DurationMs = 45_000 };
							form.SetPlaylistForTests(new[] { f1, f2 });

							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
							Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Intro Hook", 5_000)));
							Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Mid Twist", 22_500)));

							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
							Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Credits Cue", 14_000)));

							StaTestHelper.WaitPumping(form.SavePlaylistToFileAsync(playlistPath, includeFaceMetadata: false, showDialogs: false));
						}
						finally
						{
							if (!form.IsDisposed) form.Close();
							Application.DoEvents();
						}
					});
				}

				Assert.True(File.Exists(playlistPath));
				SqliteConnection.ClearAllPools();
				File.Delete(dbPath);
				Assert.False(File.Exists(dbPath));

				// Move clip2 to prove imported bookmarks also reattach by content fingerprint.
				File.Move(clip2, clip2Moved);

				// Session 2: fresh empty DB, import exported playlist, verify every bookmark at exact time.
				using (var db2 = new PlaylistDatabase(dbPath))
				{
					StaTestHelper.Run(() =>
					{
						using var backend = new FakePlaybackBackend { Length = 60_000 };
						using var form = new MainForm();
						form.InitializeForTestsWithBackend(backend);
						form.AttachPlaylistDatabaseForTests(db2);
						form.SkipFileExistenceCheckForTests = false;
						form.Show();
						try
						{
							Assert.True(StaTestHelper.WaitPumping(form.LoadPlaylistFromFileAsync(playlistPath, showDialogs: false)));

							var clip1Entry = new VideoFileInfo { FilePath = clip1, Filename = "clip1.mkv", Directory = dir, DurationMs = 60_000 };
							var clip2MovedEntry = new VideoFileInfo { FilePath = clip2Moved, Filename = "clip2_moved.mkv", Directory = dir, DurationMs = 45_000 };
							form.SetPlaylistForTests(new[] { clip1Entry, clip2MovedEntry });

							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
							Assert.Equal(2, form.ActiveFileBookmarksForTests.Count);
							Assert.Equal("Intro Hook", form.ActiveFileBookmarksForTests[0].Name);
							Assert.Equal(5_000L, form.ActiveFileBookmarksForTests[0].PositionMs);
							Assert.Equal("Mid Twist", form.ActiveFileBookmarksForTests[1].Name);
							Assert.Equal(22_500L, form.ActiveFileBookmarksForTests[1].PositionMs);
							Assert.Equal(2, form.SeekBarForTests.BookmarkMarkerCountForTests);

							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
							Assert.Single(form.ActiveFileBookmarksForTests);
							Assert.Equal("Credits Cue", form.ActiveFileBookmarksForTests[0].Name);
							Assert.Equal(14_000L, form.ActiveFileBookmarksForTests[0].PositionMs);
							Assert.Equal(1, form.SeekBarForTests.BookmarkMarkerCountForTests);
						}
						finally
						{
							if (!form.IsDisposed) form.Close();
							Application.DoEvents();
						}
					});
				}

				using var verifyDb = new PlaylistDatabase(dbPath);
				var c1 = await verifyDb.GetBookmarksAsync(clip1);
				var c2 = await verifyDb.GetBookmarksAsync(clip2Moved);
				Assert.Equal(new[] { 5_000L, 22_500L }, c1.Select(b => b.PositionMs).ToArray());
				Assert.Equal(new[] { 14_000L }, c2.Select(b => b.PositionMs).ToArray());
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void ExportXspfWithBookmarks_ForV190CompatTest()
		{
			var envXspf = Environment.GetEnvironmentVariable("MEDIAPLAYER_EXPORT_XSPF_PATH");
			var envClip1 = Environment.GetEnvironmentVariable("MEDIAPLAYER_EXPORT_CLIP1");
			var envClip2 = Environment.GetEnvironmentVariable("MEDIAPLAYER_EXPORT_CLIP2");

			string? tempDir = null;
			try
			{
				string xspfPath;
				string clip1;
				string clip2;
				if (!string.IsNullOrWhiteSpace(envXspf) && !string.IsNullOrWhiteSpace(envClip1) && !string.IsNullOrWhiteSpace(envClip2))
				{
					xspfPath = envXspf;
					clip1 = envClip1;
					clip2 = envClip2;
				}
				else
				{
					tempDir = CreateTempDir("v190_xspf");
					xspfPath = Path.Combine(tempDir, "compat.xspf");
					clip1 = Path.Combine(tempDir, "clip1.mp4");
					clip2 = Path.Combine(tempDir, "clip2.mp4");
					File.WriteAllBytes(clip1, MakeDistinctBytes(505));
					File.WriteAllBytes(clip2, MakeDistinctBytes(606));
				}

				var files = new[]
				{
					new VideoFileInfo { FilePath = clip1, Filename = Path.GetFileName(clip1), Title = "Compat Clip 1", DurationMs = 10_000 },
					new VideoFileInfo { FilePath = clip2, Filename = Path.GetFileName(clip2), Title = "Compat Clip 2", DurationMs = 12_000 }
				};
				var bookmarks = new Dictionary<string, PlaylistFileBookmarks>(StringComparer.OrdinalIgnoreCase)
				{
					[clip1] = new PlaylistFileBookmarks
					{
						ContentFingerprint = ContentFingerprintHelper.ComputeForFile(clip1) ?? string.Empty,
						Bookmarks = new List<PlaylistBookmarkEntry>
						{
							new() { Name = "Opening", PositionMs = 2_000, CreatedUtc = "2026-12-19T12:00:00Z" },
							new() { Name = "Peak", PositionMs = 7_500, CreatedUtc = "2026-12-19T12:01:00Z" }
						}
					},
					[clip2] = new PlaylistFileBookmarks
					{
						ContentFingerprint = ContentFingerprintHelper.ComputeForFile(clip2) ?? string.Empty,
						Bookmarks = new List<PlaylistBookmarkEntry>
						{
							new() { Name = "Outro", PositionMs = 9_000, CreatedUtc = "2026-12-19T12:02:00Z" }
						}
					}
				};

				PlaylistFiles.Save(xspfPath, files, includeFaceMetadata: false, bookmarksByPath: bookmarks);

				// Strict v1.9.0-equivalent XSPF load: DTD prohibited, ignore unknown <extension> elements.
				var bytes = File.ReadAllBytes(xspfPath);
				var readerSettings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0, IgnoreComments = true };
				XDocument doc;
				using (var ms = new MemoryStream(bytes, writable: false))
				using (var xr = XmlReader.Create(ms, readerSettings))
				{
					doc = XDocument.Load(xr);
				}
				XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
				var tracks = doc.Descendants(ns + "track").ToList();
				Assert.Equal(2, tracks.Count);
				Assert.All(tracks, t => Assert.NotNull(t.Element(ns + "location")));
				Assert.Equal(2, doc.Descendants(ns + "extension").Count());
			}
			finally
			{
				if (tempDir != null) SafeDeleteDir(tempDir);
			}
		}
	}
}
