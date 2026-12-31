using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class MutationKillHardening112Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_m112_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try { Directory.Delete(dir, recursive: true); } catch { }
		}

		private static VideoFileInfo MakeVideo(
			string path = @"C:\Media\clip.mp4",
			string title = "",
			double frameRate = 0,
			Dictionary<string, string>? metadata = null) => new()
			{
				FilePath = path,
				Filename = Path.GetFileName(path),
				Directory = Path.GetDirectoryName(path) ?? string.Empty,
				Extension = Path.GetExtension(path),
				Title = title,
				FrameRate = frameRate,
				Metadata = metadata ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			};

		private static string QuerySingleString(string dbPath, string sql, params (string Name, object Value)[] parameters)
		{
			using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
			conn.Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
			return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
		}

		[Fact]
		public void PlaylistFilterParser_UnknownTag_LeadingColon_MultiWhitespace_IncludeUncertain_AndFormatMetadata()
		{
			var titled = MakeVideo(
				title: "bar",
				metadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
				{
					["zKey"] = "2",
					["aKey"] = "1",
					[FaceScanMetadata.AgesKey] = "30",
					[FaceScanMetadata.GendersKey] = "female",
					[FaceScanMetadata.RacesKey] = "east asian"
				});

			// Unknown tag must NOT be mapped to PlaylistFilterField.All / matched as bare value "bar".
			Assert.False(PlaylistFilterParser.MatchesFilter(titled, "bogus:bar", PlaylistFilterField.All));

			// Leading colon produces empty tag (colon == tokenStart), so compound tagged parsing must not strip ":foo".
			Assert.False(PlaylistFilterParser.MatchesFilter(titled, ":foo title:bar", PlaylistFilterField.All));

			// Compound space/tab separated tagged query with multi-word value.
			Assert.True(PlaylistFilterParser.MatchesFilter(titled, "gender:female   race:east asian\tage:25-40", PlaylistFilterField.All));
			Assert.False(PlaylistFilterParser.MatchesFilter(titled, "gender:female   race:east asian\tage:45-60", PlaylistFilterField.All));

			// include:uncertain at start, middle, end, and standalone.
			var uncertain = MakeVideo(
				title: "uncertain_clip",
				metadata: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
				{
					[FaceScanMetadata.UncertainKey] = "age",
					[FaceScanMetadata.GendersKey] = "female"
				});
			Assert.True(PlaylistFilterParser.MatchesFilter(uncertain, "include:uncertain", PlaylistFilterField.All));
			Assert.False(PlaylistFilterParser.MatchesFilter(titled, "include:uncertain", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(uncertain, "include:uncertain; age:25; gender:female", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(uncertain, "age:25; include:uncertain; gender:female", PlaylistFilterField.All));
			Assert.True(PlaylistFilterParser.MatchesFilter(uncertain, "age:25 include:uncertain", PlaylistFilterField.All));

			// FormatMetadata empty vs sorted.
			Assert.Equal(string.Empty, PlaylistFilterParser.FormatMetadata(MakeVideo()));
			Assert.Equal(
				"aKey=1; zKey=2",
				PlaylistFilterParser.FormatMetadata(MakeVideo(metadata: new Dictionary<string, string>
				{
					["zKey"] = "2",
					["aKey"] = "1"
				})));
		}

		[Fact]
		public void PlaylistFiles_Filters_ErrorMessages_ExtInf_XspfEmptyBookmarks_XmlSafe_AndCompactJsonNoBom()
		{
			var prevCulture = CultureInfo.CurrentUICulture;
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
			try
			{
				Assert.Equal(
					"Playlists (*.m3u8;*.m3u;*.xspf;*.json)|*.m3u8;*.m3u;*.xspf;*.json|M3U playlist (*.m3u8;*.m3u)|*.m3u8;*.m3u|XSPF playlist (*.xspf)|*.xspf|JSON playlist (*.json)|*.json",
					PlaylistFiles.OpenDialogFilter);
				Assert.Equal(
					"M3U8 playlist, UTF-8 (*.m3u8)|*.m3u8|M3U playlist (*.m3u)|*.m3u|XSPF playlist (*.xspf)|*.xspf|JSON playlist (*.json)|*.json",
					PlaylistFiles.SaveDialogFilter);
			}
			finally
			{
				CultureInfo.CurrentUICulture = prevCulture;
			}

			Assert.Equal(string.Empty, new PlaylistBookmarkEntry().Name);

			var dir = CreateTempDir("pf");
			try
			{
				// Missing file reports FileNotFoundException with exact FileName and message.
				var missing = Path.Combine(dir, "missing.m3u8");
				var fnf = Assert.Throws<FileNotFoundException>(() => PlaylistFiles.LoadWithReport(missing));
				Assert.Equal(missing, fnf.FileName);
				Assert.Contains("Playlist file not found.", fnf.Message, StringComparison.Ordinal);

				// > 16 MB file throws InvalidDataException naming "16 MB".
				var hugePath = Path.Combine(dir, "huge.m3u");
				using (var fs = new FileStream(hugePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
					fs.SetLength(PlaylistFiles.MaxFileBytes + 1);
				}
				var ide = Assert.Throws<InvalidDataException>(() => PlaylistFiles.LoadWithReport(hugePath));
				Assert.Contains("16 MB", ide.Message, StringComparison.Ordinal);

				// .m3u8 without #EXTM3U header still parses via .m3u8 extension branch.
				var m3u8Path = Path.Combine(dir, "noheader.m3u8");
				File.WriteAllText(m3u8Path, "#EXTINF:10,First\n#EXTINF:0,Zero\nC:\\Media\\clip.mp4\n");
				var loadedM3u = PlaylistFiles.LoadWithReport(m3u8Path);
				Assert.Single(loadedM3u.Entries);
				Assert.Equal(10_000, loadedM3u.Entries[0].DurationMs);
				Assert.Equal("Zero", loadedM3u.Entries[0].Title);

				// XSPF <mp:bookmarks fingerprint="v2:1:abc"> with zero valid <mp:bookmark> children returns null fp & bookmarks.
				var xspfBytes = Encoding.UTF8.GetBytes(
					"<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
					"<playlist version=\"1\" xmlns=\"http://xspf.org/ns/0/\"><trackList><track>" +
					"<location>file:///C:/Media/clip.mp4</location>" +
					"<extension application=\"https://github.com/mkduncan/Media-Player/ns/xspf/1\">" +
					"<mp:bookmarks xmlns:mp=\"https://github.com/mkduncan/Media-Player/ns/xspf/1\" fingerprint=\"v2:1:abc\">" +
					"<mp:bookmark positionMs=\"notanumber\">Bad</mp:bookmark>" +
					"</mp:bookmarks></extension></track></trackList></playlist>");
				var parsedXspf = PlaylistFiles.ParseXspf(xspfBytes, dir);
				Assert.Single(parsedXspf);
				Assert.Null(parsedXspf[0].ContentFingerprint);
				Assert.Null(parsedXspf[0].Bookmarks);

				// XmlSafe preserves valid surrogate pair while stripping XML-illegal control char.
				Assert.Equal("Hi \U0001F600!", PlaylistFiles.XmlSafe("Hi \U0001F600\x01!"));

				// Save compact JSON retry (indented > 16 MB, compact <= 16 MB) has no UTF-8 BOM and parses back.
				var metaTemplate = Enumerable.Range(0, 460).ToDictionary(i => $"k{i:D3}", _ => "v");
				var targetVideos = Enumerable.Range(0, 2_000)
					.Select(i => MakeVideo(path: $@"C:\v\{i:D4}.mp4", metadata: metaTemplate))
					.ToList();
				var jsonPath = Path.Combine(dir, "compact.json");
				Assert.True(PlaylistFiles.BuildJson(targetVideos, indented: true).Length > PlaylistFiles.MaxFileBytes);
				Assert.True(PlaylistFiles.BuildJson(targetVideos, indented: false).Length <= PlaylistFiles.MaxFileBytes);
				PlaylistFiles.Save(jsonPath, targetVideos);
				var savedBytes = File.ReadAllBytes(jsonPath);
				Assert.NotEqual(0xEF, savedBytes[0]);
				var reloaded = PlaylistFiles.LoadWithReport(jsonPath);
				Assert.Equal(2_000, reloaded.Entries.Count);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void UserSettings_Sanitize_VersionNormalization_AndSaveFailurePreservesExistingFile()
		{
			var sanitized = UserSettings.SanitizeExtraSubtitleFolders(new string?[]
			{
				null!,
				"   ",
				@"\\server\share\subs",
				@"C:\Subs\"
			}!);
			Assert.Equal(new[] { @"C:\Subs" }, sanitized);

			var versionTest = new UserSettings { SettingsVersion = "011" };
			versionTest.MigrateLegacySettings();
			Assert.Equal("11", versionTest.SettingsVersion);

			var dataDir = CreateTempDir("settings_fail");
			try
			{
				using (AppPaths.OverrideDataDirectoryForTests(dataDir))
				{
					var settingsPath = AppPaths.SettingsFilePath;
					const string sentinel = "{\"SettingsVersion\":\"11\",\"VolumePercent\":73}";
					File.WriteAllText(settingsPath, sentinel);
					Directory.CreateDirectory(settingsPath + ".tmp");

					var s = new UserSettings { VolumePercent = 12 };
					s.Save();

					// Existing settings.json must be untouched and Save() must swallow the IOException cleanly.
					Assert.Equal(sentinel, File.ReadAllText(settingsPath));
				}
			}
			finally
			{
				SafeDeleteDir(dataDir);
			}
		}

		[Fact]
		public void PlaylistColumns_AndExtendedColumns_CachePerCulture_BypassUnderTestOverride_FormatFrameRate_AndCompareFaceCount()
		{
			var prevCulture = CultureInfo.CurrentUICulture;
			try
			{
				CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
				var def1 = PlaylistColumns.GetSpecs(false);
				var def2 = PlaylistColumns.GetSpecs(false);
				Assert.Same(def1, def2);

				var ext1 = PlaylistExtendedColumns.Specs;
				var ext2 = PlaylistExtendedColumns.Specs;
				Assert.Same(ext1, ext2);

				CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
				Assert.NotSame(def1, PlaylistColumns.GetSpecs(false));
				Assert.NotSame(ext1, PlaylistExtendedColumns.Specs);

				using (UiStrings.OverrideResolverForTests(k => $"OVR:{k}"))
				{
					var ovrDef = PlaylistColumns.GetSpecs(false);
					var ovrExt = PlaylistExtendedColumns.Specs;
					Assert.NotSame(def1, ovrDef);
					Assert.NotSame(ext1, ovrExt);
					Assert.Equal("OVR:Col_displayName", ovrDef[0].Header);
					Assert.Equal("OVR:Col_displayName", ovrExt[0].Header);
					Assert.Equal(
						new[]
						{
							"displayName", "duration", "resolution", "hasAudio", "watched", "lastPlayed", "videoCodec", "audioCodec",
							"fileSize", "title", "artist", "album", "genre", "comment", "frameRate", "format",
							"filename", "extension", "directory", "faceSubjects", "probeError"
						},
						ovrDef.Select(s => s.Key).ToArray());
				}

				var fpsVideo = MakeVideo(frameRate: 29.97002997);
				var defFps = def1.Single(s => s.Key == "frameRate");
				var extFps = ext1.Single(s => s.Key == "frameRate");
				Assert.Equal(29.97002997.ToString("0.###"), defFps.GetValue(fpsVideo));
				Assert.Equal(29.97002997.ToString("0.###"), extFps.GetValue(fpsVideo));

				var tenSubjects = MakeVideo(metadata: new Dictionary<string, string>
				{
					[FaceScanMetadata.SubjectsCountKey] = "10",
					[FaceScanMetadata.SubjectsSummaryKey] = "Alice"
				});
				var twoSubjects = MakeVideo(metadata: new Dictionary<string, string>
				{
					[FaceScanMetadata.SubjectsCountKey] = "2",
					[FaceScanMetadata.SubjectsSummaryKey] = "Zoe"
				});
				Assert.True(PlaylistColumns.CompareFaceSubjects(tenSubjects, twoSubjects) > 0);
			}
			finally
			{
				CultureInfo.CurrentUICulture = prevCulture;
			}
		}

		[Fact]
		public void PlaylistColumnLayout_AndSortStack_EdgeCases()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(false);
			var before = layout.GetOrderedVisibleKeys(false).ToArray();
			layout.MoveDisplayIndex(0, 0, false);
			Assert.Equal(before, layout.GetOrderedVisibleKeys(false).ToArray());

			// Move index 1 ("duration") left by 1 into display index 0.
			Assert.True(layout.MoveColumnByKey("duration", -1, false));
			Assert.Equal("duration", layout.GetOrderedVisibleKeys(false)[0]);

			var stack = new PlaylistSortStack();
			stack.SetLevel(2, "title", SortOrder.Ascending);
			Assert.Equal(2, stack.Entries.Count);
			Assert.Equal(string.Empty, stack.Entries[0].ColumnKey);
			Assert.Equal("title", stack.Entries[1].ColumnKey);

			stack.SetLevel(1, "unknown_col", SortOrder.Ascending);
			var a = MakeVideo(title: "Alpha");
			var b = MakeVideo(title: "Beta");
			Assert.True(stack.Compare(a, b, false) < 0);
		}

		[Fact]
		public void PathValidator_Null_InvalidChar_DeviceFileUri_AndJunctionRejected()
		{
			Assert.False(PathValidator.TryNormalizePath(null, out var norm));
			Assert.Equal(string.Empty, norm);
			Assert.False(PathValidator.TryNormalizePath("C:\\bad\0path", out _));
			Assert.False(PathValidator.TryGetLocalFilePath("file:///%5C%5C.%5CPhysicalDrive0", out _));

			var dir = CreateTempDir("pv_junc");
			var target = Path.Combine(dir, "target");
			var junction = Path.Combine(dir, "junction");
			Directory.CreateDirectory(target);
			try
			{
				var psi = new ProcessStartInfo
				{
					FileName = "cmd.exe",
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				};
				psi.ArgumentList.Add("/c");
				psi.ArgumentList.Add("mklink");
				psi.ArgumentList.Add("/J");
				psi.ArgumentList.Add(junction);
				psi.ArgumentList.Add(target);
				using var proc = Process.Start(psi)!;
				Assert.True(proc.WaitForExit(10_000));
				Assert.True(proc.ExitCode == 0, $"mklink /J failed: {proc.StandardError.ReadToEnd()}");

				Assert.False(PathValidator.IsDirectorySafeToScan(junction));
			}
			finally
			{
				try { if (Directory.Exists(junction)) Directory.Delete(junction); } catch { }
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task PlaylistDatabase_LegacyV1ReattachReturnValues_GetBookmarksEmpty_AndImportUpgradePaths()
		{
			var dir = CreateTempDir("db_v2");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				var db = new PlaylistDatabase(dbPath);
				try
				{
					// Empty GetBookmarksForFilesAsync
					Assert.Empty(await db.GetBookmarksForFilesAsync(Array.Empty<string>()));

					var clipPath = Path.Combine(dir, "sample.mkv");
					var data = new byte[128 * 1024];
					new Random(123).NextBytes(data);
					File.WriteAllBytes(clipPath, data);
					var (v2Fp, v1Fp) = ContentFingerprintHelper.ComputeFingerprintsForFile(clipPath);
					Assert.NotNull(v2Fp);
					Assert.NotNull(v1Fp);
					Assert.NotEqual(v2Fp, v1Fp);

					// 1) GetBookmarksForFilesAsync skips empty fp on first row and picks v2 fp on second row.
					var bmFile = Path.Combine(dir, "mixed_fp.mkv");
					await db.AddBookmarkAsync(bmFile, "First", 1_000, "");
					await db.AddBookmarkAsync(bmFile, "Second", 2_000, v2Fp);
					var fetched = await db.GetBookmarksForFilesAsync(new[] { bmFile });
					Assert.Equal(v2Fp, fetched[bmFile].ContentFingerprint);

					// 2a) ReattachByFingerprintAsync returns true for legacy v1 PlaybackPositions ONLY.
					var oldPosPath = Path.Combine(dir, "old_pos.mkv");
					var newPosPath = Path.Combine(dir, "new_pos.mkv");
					await db.SavePlaybackPositionAsync(oldPosPath, 5_000, 30_000, v1Fp);
					Assert.True(await db.ReattachByFingerprintAsync(newPosPath, v2Fp, v1Fp));
					Assert.Equal(5_000, await db.GetPlaybackPositionAsync(newPosPath));

					// 2b) ReattachByFingerprintAsync returns true for legacy v1 Bookmarks ONLY.
					var oldBmPath = Path.Combine(dir, "old_bm.mkv");
					var newBmPath = Path.Combine(dir, "new_bm.mkv");
					var v1Other = "v1:777:aaaaaa";
					var v2Other = "v2:777:bbbbbb";
					await db.AddBookmarkAsync(oldBmPath, "Mark", 3_000, v1Other);
					Assert.True(await db.ReattachByFingerprintAsync(newBmPath, v2Other, v1Other));
					var movedBms = await db.GetBookmarksAsync(newBmPath);
					Assert.Single(movedBms);

					// 2c) ReattachByFingerprintAsync returns true for parked fingerprint:v1:... bookmark ONLY.
					var v1Parked = "v1:888:cccccc";
					var v2Parked = "v2:888:dddddd";
					await db.AddBookmarkAsync($"fingerprint:{v1Parked}", "ParkedMark", 4_000, v1Parked);
					var claimedPath = Path.Combine(dir, "claimed.mkv");
					Assert.True(await db.ReattachByFingerprintAsync(claimedPath, v2Parked, v1Parked));
					Assert.Single(await db.GetBookmarksAsync(claimedPath));

					// 2d) Unmatched legacy v1 fingerprint returns false.
					Assert.False(await db.ReattachByFingerprintAsync(Path.Combine(dir, "unmatched.mkv"), "v2:1:none", "v1:1:none"));

					// 3) ImportBookmarksAsync: matching v1 exported fp attaches directly to local file and upgrades to v2.
					var importedCount = await db.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(
							clipPath,
							v1Fp,
							new[] { new PlaylistBookmarkEntry { Name = "ImpV1", PositionMs = 7_000 } })
					});
					Assert.Equal(1, importedCount);
					Assert.Equal(
						v2Fp,
						QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P AND Name = 'ImpV1';", ("@P", clipPath)));

					// 4) Mismatched non-v1 fp parks under fingerprint:v2:999:deadbeef.
					var parkedCount = await db.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(
							clipPath,
							"v2:999:deadbeef",
							new[] { new PlaylistBookmarkEntry { Name = "Mismatch", PositionMs = 9_000 } })
					});
					Assert.Equal(1, parkedCount);
					Assert.Equal(
						"fingerprint:v2:999:deadbeef",
						QuerySingleString(dbPath, "SELECT FilePath FROM Bookmarks WHERE Name = 'Mismatch';"));

					// 5) Duplicate with existing v1 fp upgrades to v2 when local file matches.
					await db.AddBookmarkAsync(clipPath, "DupUpgrade", 11_000, v1Fp);
					var dupCount = await db.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(
							clipPath,
							v1Fp,
							new[] { new PlaylistBookmarkEntry { Name = "DupUpgrade", PositionMs = 11_000 } })
					});
					Assert.Equal(0, dupCount);
					Assert.Equal(
						v2Fp,
						QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P AND Name = 'DupUpgrade';", ("@P", clipPath)));

					// 6) Non-existent file with empty exported fp stores empty fp.
					var ghostPath = Path.Combine(dir, "ghost.mkv");
					Assert.Equal(1, await db.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(
							ghostPath,
							"",
							new[] { new PlaylistBookmarkEntry { Name = "GhostMark", PositionMs = 1_500 } })
					}));
					Assert.Equal(
						string.Empty,
						QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P AND Name = 'GhostMark';", ("@P", ghostPath)));

					// 7) Duplicate import must NOT overwrite existing v2 fp OR existing v1 fp on non-existent file.
					await db.AddBookmarkAsync(ghostPath, "KeepV2", 2_000, "v2:old:111");
					Assert.Equal(0, await db.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(
							ghostPath,
							"v2:new:222",
							new[] { new PlaylistBookmarkEntry { Name = "KeepV2", PositionMs = 2_000 } })
					}));
					Assert.Equal(
						"v2:old:111",
						QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P AND Name = 'KeepV2';", ("@P", ghostPath)));

					await db.AddBookmarkAsync(ghostPath, "KeepV1Ghost", 3_000, "v1:old:111");
					Assert.Equal(0, await db.ImportBookmarksAsync(new[]
					{
						new PlaylistDatabase.BookmarkImportItem(
							ghostPath,
							"v2:new:222",
							new[] { new PlaylistBookmarkEntry { Name = "KeepV1Ghost", PositionMs = 3_000 } })
					}));
					Assert.Equal(
						"v1:old:111",
						QuerySingleString(dbPath, "SELECT ContentFingerprint FROM Bookmarks WHERE FilePath = @P AND Name = 'KeepV1Ghost';", ("@P", ghostPath)));
				}
				finally
				{
					db.Dispose();
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
