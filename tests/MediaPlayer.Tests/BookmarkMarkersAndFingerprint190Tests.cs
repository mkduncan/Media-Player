using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class BookmarkMarkersAndFingerprint190Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_190_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
		}

		private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
		{
			var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
			while (DateTime.UtcNow < deadline)
			{
				if (predicate()) return true;
				Application.DoEvents();
				Thread.Sleep(25);
			}
			return predicate();
		}

		private static void RunFfmpeg(string ffmpegExe, params string[] args)
		{
			var psi = new ProcessStartInfo(ffmpegExe)
			{
				UseShellExecute = false,
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				CreateNoWindow = true
			};
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var proc = Process.Start(psi)!;
			string stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(60_000), "ffmpeg timed out.");
			Assert.True(proc.ExitCode == 0, $"ffmpeg exited with {proc.ExitCode}: {stderr}");
		}

		[Fact]
		public async Task ContentFingerprintHelper_HandlesSmallLargeEqualSizeMovedEmptyMissingAndNonLocal()
		{
			Assert.Null(ContentFingerprintHelper.ComputeForFile(null));
			Assert.Null(ContentFingerprintHelper.ComputeForFile("   "));
			Assert.Null(ContentFingerprintHelper.ComputeForFile(@"\\server\share\video.mkv"));
			Assert.Null(ContentFingerprintHelper.ComputeForFile("https://example.com/video.mkv"));
			Assert.Null(ContentFingerprintHelper.ComputeForFile(Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.mkv")));

			var dir = CreateTempDir("fp");
			try
			{
				var emptyPath = Path.Combine(dir, "empty.bin");
				File.WriteAllBytes(emptyPath, Array.Empty<byte>());
				Assert.Null(ContentFingerprintHelper.ComputeForFile(emptyPath));

				// File smaller than 64 KiB
				var smallPath = Path.Combine(dir, "small.bin");
				var smallBytes = new byte[1024];
				new Random(1).NextBytes(smallBytes);
				File.WriteAllBytes(smallPath, smallBytes);
				string? smallFp = ContentFingerprintHelper.ComputeForFile(smallPath);
				Assert.NotNull(smallFp);
				Assert.StartsWith("v2:1024:", smallFp, StringComparison.Ordinal);

				// Large file (> 128 KiB) moved & renamed retains identical fingerprint
				int largeLen = (ContentFingerprintHelper.ChunkSizeBytes * 3) + 123;
				var dataA = new byte[largeLen];
				new Random(42).NextBytes(dataA);
				var fileA = Path.Combine(dir, "a.bin");
				File.WriteAllBytes(fileA, dataA);
				string? fpA = await ContentFingerprintHelper.ComputeForFileAsync(fileA);
				Assert.NotNull(fpA);
				Assert.StartsWith($"v2:{largeLen}:", fpA, StringComparison.Ordinal);

				var subDir = Path.Combine(dir, "nested");
				Directory.CreateDirectory(subDir);
				var movedA = Path.Combine(subDir, "a_renamed.bin");
				File.Move(fileA, movedA);
				Assert.Equal(fpA, ContentFingerprintHelper.ComputeForFile(movedA));

				// Equal-sized file differing in first 64 KiB -> different fingerprint
				var dataDiffHead = (byte[])dataA.Clone();
				dataDiffHead[ContentFingerprintHelper.ChunkSizeBytes - 1] ^= 0xFF;
				var fileDiffHead = Path.Combine(dir, "diff_head.bin");
				File.WriteAllBytes(fileDiffHead, dataDiffHead);
				Assert.NotEqual(fpA, ContentFingerprintHelper.ComputeForFile(fileDiffHead));

				// Equal-sized file differing in last 64 KiB -> different fingerprint
				var dataDiffTail = (byte[])dataA.Clone();
				dataDiffTail[largeLen - ContentFingerprintHelper.ChunkSizeBytes] ^= 0xFF;
				var fileDiffTail = Path.Combine(dir, "diff_tail.bin");
				File.WriteAllBytes(fileDiffTail, dataDiffTail);
				Assert.NotEqual(fpA, ContentFingerprintHelper.ComputeForFile(fileDiffTail));

				// Different size -> different fingerprint
				var dataLonger = new byte[largeLen + 1];
				Array.Copy(dataA, dataLonger, largeLen);
				var fileLonger = Path.Combine(dir, "longer.bin");
				File.WriteAllBytes(fileLonger, dataLonger);
				Assert.NotEqual(fpA, ContentFingerprintHelper.ComputeForFile(fileLonger));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task SchemaV6ToV7Migration_PreservesRows_BackfillsAndReattachesByFingerprint()
		{
			var dir = CreateTempDir("mig7");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				// Create exact schema v6 database (no ContentFingerprint column).
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = conn.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, LastPlayed TEXT, FaceScanHash TEXT, FaceSubjectsSummary TEXT, Metadata TEXT, InPlaylist INTEGER NOT NULL DEFAULT 1);
						CREATE TABLE FaceSubjects (SubjectKey TEXT PRIMARY KEY, DisplayName TEXT NOT NULL DEFAULT '', MergedIntoKey TEXT, EmbeddingBlob BLOB, EmbeddingDim INTEGER NOT NULL DEFAULT 0, SampleCount INTEGER NOT NULL DEFAULT 0, IsUserEdited INTEGER NOT NULL DEFAULT 0, AttributesSummary TEXT NOT NULL DEFAULT '', CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
						CREATE TABLE VideoFaceSubjects (FilePath TEXT NOT NULL, LocalSubjectId INTEGER NOT NULL, SubjectKey TEXT NOT NULL, DisplayName TEXT NOT NULL DEFAULT '', EmbeddingBlob BLOB, AppearanceCount INTEGER NOT NULL DEFAULT 0, ScreenTimeMs INTEGER NOT NULL DEFAULT 0, FirstSeenMs INTEGER NOT NULL DEFAULT 0, LastSeenMs INTEGER NOT NULL DEFAULT 0, EstimatedAge INTEGER, AgeMin INTEGER, AgeMax INTEGER, AgeBucket TEXT NOT NULL DEFAULT '', AgeConfidence REAL NOT NULL DEFAULT 0, AgeUncertain INTEGER NOT NULL DEFAULT 0, Gender TEXT NOT NULL DEFAULT '', GenderConfidence REAL NOT NULL DEFAULT 0, GenderUncertain INTEGER NOT NULL DEFAULT 0, Race TEXT NOT NULL DEFAULT '', RaceConfidence REAL NOT NULL DEFAULT 0, RaceUncertain INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (FilePath, LocalSubjectId));
						CREATE TABLE PlaybackPositions (FilePath TEXT PRIMARY KEY, PositionMs INTEGER NOT NULL DEFAULT 0, DurationMs INTEGER NOT NULL DEFAULT 0, UpdatedUtc TEXT NOT NULL);
						CREATE TABLE Bookmarks (Id INTEGER PRIMARY KEY AUTOINCREMENT, FilePath TEXT NOT NULL, Name TEXT NOT NULL, PositionMs INTEGER NOT NULL DEFAULT 0, CreatedUtc TEXT NOT NULL);
						INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc) VALUES ('C:\v\legacy.mkv', 45000, 120000, '2026-12-18T00:00:00Z');
						INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc) VALUES ('C:\v\legacy.mkv', 'LegacyMark', 15000, '2026-12-18T00:00:00Z');
						PRAGMA user_version = 6;";
					cmd.ExecuteNonQuery();
				}

				using var db = new PlaylistDatabase(dbPath);
				Assert.Equal(10, PlaylistDatabase.CurrentSchemaVersion);
				Assert.Equal(10, db.GetSchemaVersion());
				Assert.Equal(45_000L, await db.GetPlaybackPositionAsync(@"C:\v\legacy.mkv"));
				var legacyMarks = await db.GetBookmarksAsync(@"C:\v\legacy.mkv");
				Assert.Single(legacyMarks);
				Assert.Equal("LegacyMark", legacyMarks[0].Name);

				// Guards for blank/null inputs and non-matching fingerprint
				Assert.False(await db.ReattachByFingerprintAsync("", "v1:1:aa"));
				Assert.False(await db.ReattachByFingerprintAsync(@"C:\v\x.mkv", null));
				Assert.False(await db.ReattachByFingerprintAsync(@"C:\v\x.mkv", "   "));
				Assert.False(await db.ReattachByFingerprintAsync(@"C:\v\x.mkv", "v1:1:unknown"));

				// Backfill legacy empty ContentFingerprint on existing path (returns false since no path moved)
				Assert.False(await db.ReattachByFingerprintAsync(@"C:\v\legacy.mkv", "  v1:999:legacyfp  "));

				// Reattach legacy rows when file moves to new path (trimmed fingerprint)
				Assert.True(await db.ReattachByFingerprintAsync(@"D:\moved\legacy2.mkv", "v1:999:legacyfp"));
				Assert.Equal(45_000L, await db.GetPlaybackPositionAsync(@"D:\moved\legacy2.mkv"));
				var movedMarks = await db.GetBookmarksAsync(@"D:\moved\legacy2.mkv");
				Assert.Single(movedMarks);
				Assert.Equal("LegacyMark", movedMarks[0].Name);
				Assert.Equal(0L, await db.GetPlaybackPositionAsync(@"C:\v\legacy.mkv"));
				Assert.Empty(await db.GetBookmarksAsync(@"C:\v\legacy.mkv"));

				// Second call on already-present path does not move anything
				Assert.False(await db.ReattachByFingerprintAsync(@"D:\moved\legacy2.mkv", "v1:999:legacyfp"));

				// Saving position with empty fingerprint preserves existing fingerprint; saving with new replaces it
				await db.SavePlaybackPositionAsync(@"D:\moved\legacy2.mkv", 50_000, 120_000, null);
				Assert.True(await db.ReattachByFingerprintAsync(@"D:\moved\legacy3.mkv", "v1:999:legacyfp"));
				Assert.Equal(50_000L, await db.GetPlaybackPositionAsync(@"D:\moved\legacy3.mkv"));

				db.SavePlaybackPositionSync(@"D:\moved\legacy3.mkv", 55_000, 120_000, "v1:999:updatedfp");
				Assert.True(await db.ReattachByFingerprintAsync(@"D:\moved\legacy4.mkv", "v1:999:updatedfp"));
				Assert.Equal(55_000L, await db.GetPlaybackPositionAsync(@"D:\moved\legacy4.mkv"));

				// Bookmark-only reattachment (no playback position) + unrelated fingerprint isolation
				await db.AddBookmarkAsync(@"C:\v\onlybm.mkv", "Only", 12_000, "v1:500:bmfp");
				await db.AddBookmarkAsync(@"C:\v\other.mkv", "Other", 22_000, "v1:500:otherfp");
				Assert.True(await db.ReattachByFingerprintAsync(@"C:\v\onlybm_moved.mkv", "v1:500:bmfp"));
				Assert.Single(await db.GetBookmarksAsync(@"C:\v\onlybm_moved.mkv"));
				Assert.Equal("Other", (await db.GetBookmarksAsync(@"C:\v\other.mkv"))[0].Name);

				// Position-only reattachment (no bookmarks) and error-log path on closed DB
				await db.SavePlaybackPositionAsync(@"C:\v\onlypos.mkv", 33_000, 120_000, "v1:600:posfp");
				Assert.True(await db.ReattachByFingerprintAsync(@"C:\v\onlypos_moved.mkv", "v1:600:posfp"));
				Assert.Equal(33_000L, await db.GetPlaybackPositionAsync(@"C:\v\onlypos_moved.mkv"));
				Assert.Empty(await db.GetBookmarksAsync(@"C:\v\onlypos_moved.mkv"));

				// Path with its own existing bookmark is NOT overwritten by another path with same fingerprint
				await db.AddBookmarkAsync(@"C:\v\own.mkv", "OwnMark", 8_000, "v1:500:bmfp");
				Assert.False(await db.ReattachByFingerprintAsync(@"C:\v\own.mkv", "v1:500:bmfp"));
				Assert.Single(await db.GetBookmarksAsync(@"C:\v\own.mkv"));
				Assert.Equal("OwnMark", (await db.GetBookmarksAsync(@"C:\v\own.mkv"))[0].Name);

				// Indexes exist
				using (var checkConn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					checkConn.Open();
					using var idxCmd = checkConn.CreateCommand();
					idxCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_playbackpos_fp','idx_bookmarks_fp');";
					Assert.Equal(2L, (long)idxCmd.ExecuteScalar()!);
				}
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		private static double ComputeIndependentWcagContrast(Color a, Color b)
		{
			static double Channel(int value)
			{
				double v = value / 255.0;
				return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
			}
			static double Luminance(Color c) =>
				0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

			double la = Luminance(a);
			double lb = Luminance(b);
			return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
		}

		[Fact]
		public void SeekTrackBar_DrawsBookmarkTicksInEveryThemeAndHighContrast_AndShowsTooltip()
		{
			var marks = new[]
			{
				new VideoBookmark(1, @"C:\v\a.mkv", "Intro", 20_000, "2026-12-18T00:00:00Z"),
				new VideoBookmark(2, @"C:\v\a.mkv", "Climax", 80_000, "2026-12-18T00:00:00Z")
			};

			StaTestHelper.Run(() =>
			{
				var hcBlack = ThemeManager.ResolveThemeColors(Enum.GetValues<UITheme>()[0], highContrast: true, new SystemColorPalette(
					Window: Color.Black,
					WindowText: Color.White,
					Control: Color.Black,
					ControlText: Color.White,
					Highlight: Color.FromArgb(26, 235, 255),
					HighlightText: Color.Black,
					GrayText: Color.FromArgb(63, 242, 63),
					HotTrack: Color.Yellow,
					Menu: Color.Black,
					MenuText: Color.White,
					ButtonFace: Color.Black,
					ButtonHighlight: Color.White));
				var hcWhite = ThemeManager.ResolveThemeColors(Enum.GetValues<UITheme>()[0], highContrast: true, new SystemColorPalette(
					Window: Color.White,
					WindowText: Color.Black,
					Control: Color.White,
					ControlText: Color.Black,
					Highlight: Color.FromArgb(55, 0, 110),
					HighlightText: Color.White,
					GrayText: Color.FromArgb(96, 0, 0),
					HotTrack: Color.FromArgb(0, 0, 159),
					Menu: Color.White,
					MenuText: Color.Black,
					ButtonFace: Color.White,
					ButtonHighlight: Color.Black));
				var hcLowContrastHighlight = ThemeManager.ResolveThemeColors(Enum.GetValues<UITheme>()[0], highContrast: true, new SystemColorPalette(
					Window: Color.Black,
					WindowText: Color.White,
					Control: Color.Black,
					ControlText: Color.White,
					Highlight: Color.FromArgb(0, 51, 128),
					HighlightText: Color.White,
					GrayText: Color.FromArgb(63, 242, 63),
					HotTrack: Color.Yellow,
					Menu: Color.Black,
					MenuText: Color.White,
					ButtonFace: Color.Black,
					ButtonHighlight: Color.White));

				var themes = Enum.GetValues<UITheme>()
					.Select(t => (Name: t.ToString(), Colors: ThemeManager.GetThemeColors(t), ExpectHcHighlight: false, ExpectHcFallback: false))
					.Append((Name: "HC Black", Colors: hcBlack, ExpectHcHighlight: true, ExpectHcFallback: false))
					.Append((Name: "HC White", Colors: hcWhite, ExpectHcHighlight: true, ExpectHcFallback: false))
					.Append((Name: "HC Low-Contrast Highlight", Colors: hcLowContrastHighlight, ExpectHcHighlight: false, ExpectHcFallback: true))
					.ToList();
				Assert.Equal(8, themes.Count);

				foreach (var entry in themes)
				{
					var theme = entry.Colors;
					using var host = new Form { Size = new Size(460, 120), StartPosition = FormStartPosition.Manual, Location = new Point(-2000, -2000) };
					using var bar = new SeekTrackBar
					{
						Minimum = 0,
						Maximum = Constants.SeekBarMaxValue,
						TickStyle = TickStyle.None,
						Value = 0,
						Location = new Point(10, 10),
						Size = new Size(400, 36)
					};
					bar.ApplyTheme(theme);
					host.Controls.Add(bar);
					host.Show();
					Application.DoEvents();

					// No markers -> empty tooltip, null hit-test
					Assert.Equal(0, bar.BookmarkMarkerCountForTests);
					Assert.Null(bar.GetMarkerClientX(20_000));
					Assert.Null(bar.HitTestBookmarkMarker(100));

					using var withoutBmp = new Bitmap(bar.Width, bar.Height);
					bar.DrawToBitmap(withoutBmp, new Rectangle(Point.Empty, bar.Size));

					bar.SetBookmarkMarkers(marks, 100_000);
					Application.DoEvents();
					Assert.Equal(2, bar.BookmarkMarkerCountForTests);

					int? x1 = bar.GetMarkerClientX(20_000);
					int? x2 = bar.GetMarkerClientX(80_000);
					Assert.True(x1.HasValue && x2.HasValue && x2.Value > x1.Value + 100);

					// Marker contrast check for EVERY theme (all 5 standard + 3 high-contrast palettes)
					var markerColor = bar.ResolveMarkerColor();
					double ratio = ComputeIndependentWcagContrast(markerColor, theme.ControlBackground);
					double helperRatio = ThemeManager.ContrastRatio(markerColor, theme.ControlBackground);
					Assert.True(Math.Abs(ratio - helperRatio) < 1e-9,
						$"Independent WCAG 2.2 formula mismatch for {entry.Name}: {ratio:F6} vs {helperRatio:F6}.");
					Assert.True(ratio >= 3.0,
						$"Marker color contrast below 3.0:1 for {entry.Name}: got {ratio:F2}:1 (marker={markerColor}, bg={theme.ControlBackground}).");

					if (entry.ExpectHcHighlight)
					{
						Assert.Equal(theme.Highlight.ToArgb(), markerColor.ToArgb());
					}
					else if (entry.ExpectHcFallback)
					{
						Assert.Equal(theme.Foreground.ToArgb(), markerColor.ToArgb());
					}

					using var withBmp = new Bitmap(bar.Width, bar.Height);
					bar.DrawToBitmap(withBmp, new Rectangle(Point.Empty, bar.Size));

					// Verify pixels changed at both marker X columns, match markerColor, and meet 3.0:1 against rendered background
					static bool CloseRgb(Color a, Color b, int tol = 2) =>
						Math.Abs(a.R - b.R) <= tol && Math.Abs(a.G - b.G) <= tol && Math.Abs(a.B - b.B) <= tol;

					foreach (int mx in new[] { x1.Value, x2.Value })
					{
						int changedPixels = 0;
						int matchingMarkerPixels = 0;
						Color? renderedMarker = null;
						Color? renderedBg = null;
						for (int dx = -2; dx <= 2; dx++)
						{
							int px = Math.Clamp(mx + dx, 0, bar.Width - 1);
							for (int py = 0; py < bar.Height; py++)
							{
								var beforePx = withoutBmp.GetPixel(px, py);
								var afterPx = withBmp.GetPixel(px, py);
								if (beforePx.ToArgb() != afterPx.ToArgb())
								{
									changedPixels++;
									if (CloseRgb(afterPx, markerColor))
									{
										matchingMarkerPixels++;
										renderedMarker ??= afterPx;
										if (renderedBg == null && CloseRgb(beforePx, theme.ControlBackground, tol: 8))
										{
											renderedBg = beforePx;
										}
									}
								}
							}
						}
						Assert.True(changedPixels >= 4, $"Expected rendered bookmark tick pixels near x={mx} ({entry.Name}), found {changedPixels}.");
						Assert.True(matchingMarkerPixels >= 4, $"Expected rendered marker pixels matching {markerColor} near x={mx} ({entry.Name}), found {matchingMarkerPixels}.");
						var bgForContrast = renderedBg ?? theme.ControlBackground;
						double renderedRatio = ComputeIndependentWcagContrast(renderedMarker!.Value, bgForContrast);
						Assert.True(renderedRatio >= 3.0,
							$"Rendered marker pixel contrast below 3.0:1 for {entry.Name} at x={mx}: {renderedRatio:F2}:1 (pixel={renderedMarker.Value}, bg={bgForContrast}).");
					}

					// Bookmark hit-test (unified preview window displays bookmark name/time instead of a separate tooltip)
					var hit1 = bar.HitTestBookmarkMarker(x1.Value);
					Assert.NotNull(hit1);
					Assert.Equal("Intro", hit1!.Value.Name);
					Assert.Equal(20_000, hit1.Value.PositionMs);
					var hit2 = bar.HitTestBookmarkMarker(x2.Value);
					Assert.NotNull(hit2);
					Assert.Equal("Climax", hit2!.Value.Name);
					Assert.Equal(80_000, hit2.Value.PositionMs);
					Assert.Null(bar.HitTestBookmarkMarker((x1.Value + x2.Value) / 2));

					// Clearing markers works
					bar.SetBookmarkMarkers(Array.Empty<VideoBookmark>(), 0);
					Assert.Equal(0, bar.BookmarkMarkerCountForTests);
					host.Close();
				}

				// Verify EnsureContrast fallback when both Highlight and Foreground are < 3.0:1 on ControlBackground
				var hcBothLow = ThemeManager.ResolveThemeColors(Enum.GetValues<UITheme>()[0], highContrast: true, new SystemColorPalette(
					Window: Color.Black,
					WindowText: Color.FromArgb(34, 34, 34),
					Control: Color.Black,
					ControlText: Color.FromArgb(34, 34, 34),
					Highlight: Color.FromArgb(0, 51, 128),
					HighlightText: Color.White,
					GrayText: Color.Gray,
					HotTrack: Color.Yellow,
					Menu: Color.Black,
					MenuText: Color.White,
					ButtonFace: Color.Black,
					ButtonHighlight: Color.White));
				using (var bar = new SeekTrackBar())
				{
					bar.ApplyTheme(hcBothLow);
					var fallbackColor = bar.ResolveMarkerColor();
					double fallbackRatio = ComputeIndependentWcagContrast(fallbackColor, hcBothLow.ControlBackground);
					Assert.True(fallbackRatio >= 3.0,
						$"Expected HC EnsureContrast fallback >= 3.0:1 when both Highlight and Foreground are low contrast, got {fallbackRatio:F2}:1.");
				}
			});
		}

		[Fact]
		public void BookmarkNavigation_FindAdjacent_MenuItems_AndF2Keys_Work()
		{
			var marks = new[]
			{
				new VideoBookmark(1, @"C:\v\a.mkv", "One", 5_000, "2026-12-18T00:00:00Z"),
				new VideoBookmark(2, @"C:\v\a.mkv", "Two", 15_000, "2026-12-18T00:00:00Z"),
				new VideoBookmark(3, @"C:\v\a.mkv", "Three", 30_000, "2026-12-18T00:00:00Z")
			};
			Assert.Null(BookmarkHelper.FindAdjacent(null, 0, true));
			Assert.Null(BookmarkHelper.FindAdjacent(Array.Empty<VideoBookmark>(), 0, false));
			Assert.Equal("One", BookmarkHelper.FindAdjacent(marks, 0, true)?.Name);
			Assert.Equal("Two", BookmarkHelper.FindAdjacent(marks, 5_000, true)?.Name);
			Assert.Equal("Three", BookmarkHelper.FindAdjacent(marks, 15_200, true)?.Name);
			Assert.Null(BookmarkHelper.FindAdjacent(marks, 30_000, true));
			Assert.Equal("Two", BookmarkHelper.FindAdjacent(marks, 30_000, false)?.Name);
			Assert.Equal("Two", BookmarkHelper.FindAdjacent(marks, 20_000, false)?.Name);
			Assert.Equal("One", BookmarkHelper.FindAdjacent(marks, 15_200, false)?.Name);
			Assert.Null(BookmarkHelper.FindAdjacent(marks, 5_000, false));
			Assert.Null(BookmarkHelper.FindAdjacent(marks, 5_400, false));

			Assert.Contains(MainForm.KeyboardShortcuts, s => s.Keys == "F2" && s.Action.Contains("Next bookmark", StringComparison.OrdinalIgnoreCase));
			Assert.Contains(MainForm.KeyboardShortcuts, s => s.Keys == "Shift+F2" && s.Action.Contains("Previous bookmark", StringComparison.OrdinalIgnoreCase));

			var dir = CreateTempDir("nav");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				using var db = new PlaylistDatabase(Path.Combine(dir, "playlist.db"));
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend { Length = 60_000 };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SkipFileExistenceCheckForTests = true;
					form.Show();
					try
					{
						var clip = new VideoFileInfo { FilePath = @"C:\v\a.mkv", Filename = "a.mkv", Directory = @"C:\v", DurationMs = 60_000 };
						form.SetPlaylistForTests(new[] { clip });
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						backend.Time = 0;

						// Ensure menu items exist with accessible names
						form.BookmarksMenuForTests.ShowDropDown();
						var items = form.BookmarksMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().ToList();
						var nextItem = Assert.Single(items, i => i.AccessibleName == "Next Bookmark");
						var prevItem = Assert.Single(items, i => i.AccessibleName == "Previous Bookmark");
						Assert.False(nextItem.Enabled);
						Assert.False(prevItem.Enabled);
						form.BookmarksMenuForTests.HideDropDown();

						// No bookmarks status
						StaTestHelper.WaitPumping(form.NextBookmarkForTestsAsync());
						Assert.Contains("No bookmarks", form.StatusLabelForTests.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase);

						// Add bookmarks -> markers appear, menu enabled, F2/Shift+F2 navigate
						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("One", 5_000)));
						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Two", 20_000)));
						Assert.Equal(2, form.SeekBarForTests.BookmarkMarkerCountForTests);

						form.BookmarksMenuForTests.ShowDropDown();
						items = form.BookmarksMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().ToList();
						Assert.True(items.Single(i => i.AccessibleName == "Next Bookmark").Enabled);
						Assert.True(items.Single(i => i.AccessibleName == "Previous Bookmark").Enabled);
						form.BookmarksMenuForTests.HideDropDown();

						var f2 = new KeyEventArgs(Keys.F2);
						form.InvokeKeyDownForTests(f2);
						Assert.True(f2.Handled);
						Assert.True(WaitUntil(() => backend.Time == 5_000, 3_000));

						StaTestHelper.WaitPumping(form.NextBookmarkForTestsAsync());
						Assert.Equal(20_000, backend.Time);

						StaTestHelper.WaitPumping(form.NextBookmarkForTestsAsync());
						Assert.Contains("No next bookmark", form.StatusLabelForTests.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase);

						var shiftF2 = new KeyEventArgs(Keys.Shift | Keys.F2);
						form.InvokeKeyDownForTests(shiftF2);
						Assert.True(shiftF2.Handled);
						Assert.True(WaitUntil(() => backend.Time == 5_000, 3_000));

						StaTestHelper.WaitPumping(form.PreviousBookmarkForTestsAsync());
						Assert.Contains("No previous bookmark", form.StatusLabelForTests.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase);

						// Stop clears markers
						StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
						Assert.Equal(0, form.SeekBarForTests.BookmarkMarkerCountForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task LibVlcPlayback_RenamedAndMovedClip_KeepsBookmarksAndResume_AndEqualSizeDifferentFileDoesNotShare()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var dir = CreateTempDir("rename_live");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			var origClip = Path.Combine(dir, "original.mkv");
			var otherClip = Path.Combine(dir, "other_same_size.mkv");
			try
			{
				RunFfmpeg(ffmpegExe!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "testsrc=size=320x240:rate=5:duration=20",
					"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
					"-c:v", "libx264", "-preset", "ultrafast", "-g", "1", "-b:v", "120k", "-pix_fmt", "yuv420p",
					"-c:a", "aac", "-shortest",
					origClip);
				RunFfmpeg(ffmpegExe!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "smptebars=size=320x240:rate=5:duration=20",
					"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
					"-c:v", "libx264", "-preset", "ultrafast", "-g", "1", "-b:v", "120k", "-pix_fmt", "yuv420p",
					"-c:a", "aac", "-shortest",
					otherClip);

				// Pad both with trailing zero bytes to an identical length > 128 KiB so both clips
				// have exact equal byte size while differing in their first and last 64 KiB.
				long targetLen = Math.Max(Math.Max(new FileInfo(origClip).Length, new FileInfo(otherClip).Length), 200_000L) + 16;
				static void PadTo(string path, long len, byte fill)
				{
					long cur = new FileInfo(path).Length;
					if (cur >= len) return;
					using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
					var pad = new byte[len - cur];
					if (fill != 0) Array.Fill(pad, fill);
					fs.Write(pad, 0, pad.Length);
				}
				PadTo(origClip, targetLen, 0x00);
				PadTo(otherClip, targetLen, 0x00);

				Assert.Equal(targetLen, new FileInfo(origClip).Length);
				Assert.Equal(targetLen, new FileInfo(otherClip).Length);

				string? origFp = ContentFingerprintHelper.ComputeForFile(origClip);
				string? otherFp = ContentFingerprintHelper.ComputeForFile(otherClip);
				Assert.NotNull(origFp);
				Assert.NotNull(otherFp);
				Assert.NotEqual(origFp, otherFp);

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);

				// Session 1: play original clip, add 2 bookmarks, seek to 10 s, close so resume position persists.
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = origClip, Filename = "original.mkv", Directory = dir, DurationMs = 20_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.Time > 100, 15_000));

						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Opening", 3_000)));
						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Finale", 15_000)));

						backend.Pause();
						Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000));
						backend.Time = 10_000;
						Assert.True(WaitUntil(() => Math.Abs(backend.Time - 10_000) <= 400, 5_000),
							$"Failed to seek to 10 s before saving resume position (time={backend.Time}).");
						Thread.Sleep(200);
						Application.DoEvents();
						Assert.True(Math.Abs(backend.Time - 10_000) <= 400, $"VLC left the place after the jump (time={backend.Time}, length={backend.Length}).");
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				long savedResumeMs;
				using (var checkDb = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db")))
				{
					savedResumeMs = await checkDb.GetPlaybackPositionAsync(origClip);
				}
				Assert.True(Math.Abs(savedResumeMs - 10_000) <= 400,
					$"Expected saved resume position within +-400 ms of 10000 ms, got {savedResumeMs} ms.");

				// Move and rename original clip into a new subfolder.
				var movedDir = Path.Combine(dir, "relocated");
				Directory.CreateDirectory(movedDir);
				var movedClip = Path.Combine(movedDir, "renamed_video.mkv");
				File.Move(origClip, movedClip);
				Assert.Equal(origFp, ContentFingerprintHelper.ComputeForFile(movedClip));

				// Session 2: open moved & renamed clip -> reattaches both bookmarks and resume position within +-1 s.
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = movedClip, Filename = "renamed_video.mkv", Directory = movedDir, DurationMs = 20_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;

						long firstObservedResumeMs = -1;
						long observedResumeMs = -1;
						bool resumedWithinOneSecond = WaitUntil(() =>
						{
							observedResumeMs = backend.Time;
							if (backend.IsPlaying && observedResumeMs > 0 && firstObservedResumeMs < 0)
							{
								firstObservedResumeMs = observedResumeMs;
							}
							return backend.IsPlaying
								&& Math.Abs(observedResumeMs - 10_000) <= 1_000
								&& Math.Abs(observedResumeMs - savedResumeMs) <= 1_000;
						}, 3_500);
						Assert.True(resumedWithinOneSecond,
							$"Expected resumed playback within +-1000 ms of 10000 ms (saved={savedResumeMs} ms) after move/rename, got first={firstObservedResumeMs} ms, last={observedResumeMs} ms.");
						Assert.True(
							firstObservedResumeMs > 0
								&& Math.Abs(firstObservedResumeMs - 10_000) <= 1_000
								&& Math.Abs(firstObservedResumeMs - savedResumeMs) <= 1_000,
							$"Expected first observed resumed position within +-1000 ms of 10000 ms (saved={savedResumeMs} ms) after move/rename, got first={firstObservedResumeMs} ms, last={observedResumeMs} ms.");

						Assert.True(WaitUntil(() => form.ActiveFileBookmarksForTests.Count == 2, 10_000),
							$"Expected 2 reattached bookmarks after move/rename, got {form.ActiveFileBookmarksForTests.Count}.");

						var marks = form.ActiveFileBookmarksForTests.ToList();
						Assert.Equal("Opening", marks[0].Name);
						Assert.Equal(3_000L, marks[0].PositionMs);
						Assert.Equal("Finale", marks[1].Name);
						Assert.Equal(15_000L, marks[1].PositionMs);
						Assert.True(WaitUntil(() => form.SeekBarForTests.BookmarkMarkerCountForTests == 2, 5_000));
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				// Session 3: equal-sized different clip shares neither bookmarks nor resume position.
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = otherClip, Filename = "other_same_size.mkv", Directory = dir, DurationMs = 20_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying, 15_000));
						Thread.Sleep(500);
						Application.DoEvents();

						Assert.Empty(form.ActiveFileBookmarksForTests);
						Assert.Equal(0, form.SeekBarForTests.BookmarkMarkerCountForTests);
						Assert.True(backend.Time < 5_000, $"Equal-sized different clip unexpectedly resumed at {backend.Time} ms.");
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				// Confirm movedClip still has its rows in playlist.db and otherClip has none.
				using (var db = new PlaylistDatabase(Path.Combine(dataDir, "playlist.db")))
				{
					var movedMarks = await db.GetBookmarksAsync(movedClip);
					Assert.Equal(2, movedMarks.Count);
					Assert.Empty(await db.GetBookmarksAsync(otherClip));
					Assert.Equal(0L, await db.GetPlaybackPositionAsync(otherClip));
				}
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task ReattachByFingerprint_CopiesRowsWhenSourceStillExists_AndMovesWhenMissing()
		{
			var dir = CreateTempDir("copy_db");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				int len = (ContentFingerprintHelper.ChunkSizeBytes * 2) + 4096;
				var payload = new byte[len];
				new Random(190).NextBytes(payload);

				var fileA = Path.Combine(dir, "fileA.mkv");
				var fileB = Path.Combine(dir, "fileB.mkv");
				var fileC = Path.Combine(dir, "fileC.mkv");
				File.WriteAllBytes(fileA, payload);
				File.Copy(fileA, fileB);
				File.Copy(fileA, fileC);

				string fp = ContentFingerprintHelper.ComputeForFile(fileA)!;
				Assert.False(string.IsNullOrEmpty(fp));
				Assert.Equal(fp, ContentFingerprintHelper.ComputeForFile(fileB));
				Assert.Equal(fp, ContentFingerprintHelper.ComputeForFile(fileC));

				using var db = new PlaylistDatabase(dbPath);
				await db.AddBookmarkAsync(fileA, "Intro", 3_000, fp);
				await db.AddBookmarkAsync(fileA, "Middle", 10_000, fp);
				await db.SavePlaybackPositionAsync(fileA, 25_000, 120_000, fp);

				// While A still exists, B gets independent copies (A keeps its rows).
				Assert.True(await db.ReattachByFingerprintAsync(fileB, fp));
				var marksAAfterCopy = await db.GetBookmarksAsync(fileA);
				var marksB = await db.GetBookmarksAsync(fileB);
				Assert.Equal(2, marksAAfterCopy.Count);
				Assert.Equal(2, marksB.Count);
				Assert.Equal(new[] { "Intro", "Middle" }, marksAAfterCopy.Select(m => m.Name).ToArray());
				Assert.Equal(new[] { "Intro", "Middle" }, marksB.Select(m => m.Name).ToArray());
				Assert.Empty(marksAAfterCopy.Select(m => m.Id).Intersect(marksB.Select(m => m.Id)));
				Assert.Equal(25_000L, await db.GetPlaybackPositionAsync(fileA));
				Assert.Equal(25_000L, await db.GetPlaybackPositionAsync(fileB));

				// Mutate B's bookmarks and resume position -> A must remain untouched.
				await db.AddBookmarkAsync(fileB, "CopyOnly", 15_000, fp);
				Assert.True(await db.RenameBookmarkAsync(marksB[0].Id, "CopyIntro"));
				await db.SavePlaybackPositionAsync(fileB, 40_000, 120_000, fp);

				Assert.False(await db.ReattachByFingerprintAsync(fileA, fp));
				var marksAStill = await db.GetBookmarksAsync(fileA);
				Assert.Equal(new[] { "Intro", "Middle" }, marksAStill.Select(m => m.Name).ToArray());
				Assert.Equal(25_000L, await db.GetPlaybackPositionAsync(fileA));

				// C copies from the most recent existing path (B).
				Assert.True(await db.ReattachByFingerprintAsync(fileC, fp));
				var marksC = await db.GetBookmarksAsync(fileC);
				Assert.Equal(new[] { "CopyIntro", "Middle", "CopyOnly" }, marksC.Select(m => m.Name).ToArray());
				Assert.Equal(40_000L, await db.GetPlaybackPositionAsync(fileC));

				// Moving A -> A_moved (A no longer exists while B & C still exist) moves A's unique rows.
				var fileAMoved = Path.Combine(dir, "fileA_moved.mkv");
				File.Move(fileA, fileAMoved);
				Assert.True(await db.ReattachByFingerprintAsync(fileAMoved, fp));

				var marksAMoved = await db.GetBookmarksAsync(fileAMoved);
				Assert.Equal(new[] { "Intro", "Middle" }, marksAMoved.Select(m => m.Name).ToArray());
				Assert.Equal(25_000L, await db.GetPlaybackPositionAsync(fileAMoved));
				Assert.Empty(await db.GetBookmarksAsync(fileA));
				Assert.Equal(0L, await db.GetPlaybackPositionAsync(fileA));
				Assert.Equal(new[] { "CopyIntro", "Middle", "CopyOnly" }, (await db.GetBookmarksAsync(fileB)).Select(m => m.Name).ToArray());
				Assert.Equal(new[] { "CopyIntro", "Middle", "CopyOnly" }, (await db.GetBookmarksAsync(fileC)).Select(m => m.Name).ToArray());

				// Non-local path moves cleanly without probing SMB/network share.
				const string remotePath = @"\\server\share\remote_only.mkv";
				const string fpRemote = "v1:777:remotefp";
				await db.AddBookmarkAsync(remotePath, "RemoteMark", 5_000, fpRemote);
				await db.SavePlaybackPositionAsync(remotePath, 12_000, 90_000, fpRemote);
				var localDest = Path.Combine(dir, "local_dest.mkv");
				Assert.True(await db.ReattachByFingerprintAsync(localDest, fpRemote));
				Assert.Empty(await db.GetBookmarksAsync(remotePath));
				Assert.Single(await db.GetBookmarksAsync(localDest));
				Assert.Equal("RemoteMark", (await db.GetBookmarksAsync(localDest))[0].Name);
				Assert.Equal(12_000L, await db.GetPlaybackPositionAsync(localDest));
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task CopiedFile_DoesNotStealOriginalsBookmarks_BothKeepTheirOwn()
		{
			var dir = CreateTempDir("copy_form");
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				int len = (ContentFingerprintHelper.ChunkSizeBytes * 2) + 2048;
				var payload = new byte[len];
				new Random(191).NextBytes(payload);

				var fileA = Path.Combine(dir, "original.mkv");
				var fileB = Path.Combine(dir, "copy.mkv");
				File.WriteAllBytes(fileA, payload);

				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				using var db = new PlaylistDatabase(dbPath);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend { Length = 60_000 };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SkipFileExistenceCheckForTests = false;
					form.Show();
					try
					{
						var clipA = new VideoFileInfo { FilePath = fileA, Filename = "original.mkv", Directory = dir, DurationMs = 60_000 };
						form.SetPlaylistForTests(new[] { clipA });
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Opening", 3_000)));
						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Finale", 15_000)));
						Assert.Equal(2, form.ActiveFileBookmarksForTests.Count);
						Assert.Equal(2, form.SeekBarForTests.BookmarkMarkerCountForTests);

						// Copy A -> B while A still exists, add B, play B -> B gets independent copies.
						File.Copy(fileA, fileB);
						var clipB = new VideoFileInfo { FilePath = fileB, Filename = "copy.mkv", Directory = dir, DurationMs = 60_000 };
						form.SetPlaylistForTests(new[] { clipA, clipB });
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
						Assert.True(WaitUntil(() => form.ActiveFileBookmarksForTests.Count == 2 && form.SeekBarForTests.BookmarkMarkerCountForTests == 2, 5_000),
							$"Expected copy B to inherit 2 bookmarks, got {form.ActiveFileBookmarksForTests.Count}.");
						Assert.Equal(new[] { "Opening", "Finale" }, form.ActiveFileBookmarksForTests.Select(m => m.Name).ToArray());

						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("CopyMark", 22_000)));
						Assert.Equal(3, form.ActiveFileBookmarksForTests.Count);

						// Switch back to A -> A MUST still have its exact original 2 bookmarks.
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						Assert.True(WaitUntil(() => form.ActiveFileBookmarksForTests.Count == 2 && form.SeekBarForTests.BookmarkMarkerCountForTests == 2, 5_000),
							$"Expected original A to retain its 2 bookmarks after opening copy B, got {form.ActiveFileBookmarksForTests.Count}.");
						var aMarks = form.ActiveFileBookmarksForTests.ToList();
						Assert.Equal("Opening", aMarks[0].Name);
						Assert.Equal(3_000L, aMarks[0].PositionMs);
						Assert.Equal("Finale", aMarks[1].Name);
						Assert.Equal(15_000L, aMarks[1].PositionMs);

						// Switch back to B -> B retains all 3 bookmarks.
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
						Assert.True(WaitUntil(() => form.ActiveFileBookmarksForTests.Count == 3 && form.SeekBarForTests.BookmarkMarkerCountForTests == 3, 5_000),
							$"Expected copy B to retain its 3 bookmarks, got {form.ActiveFileBookmarksForTests.Count}.");
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				using var verifyDb = new PlaylistDatabase(dbPath);
				var dbA = await verifyDb.GetBookmarksAsync(fileA);
				var dbB = await verifyDb.GetBookmarksAsync(fileB);
				Assert.Equal(2, dbA.Count);
				Assert.Equal(3, dbB.Count);
				Assert.Empty(dbA.Select(m => m.Id).Intersect(dbB.Select(m => m.Id)));
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void BookmarkHelper_FindNearest_ReturnsClosestAndBreaksTiesEarlier()
		{
			Assert.Null(BookmarkHelper.FindNearest(null, 5_000));
			Assert.Null(BookmarkHelper.FindNearest(Array.Empty<VideoBookmark>(), 5_000));

			var marks = new[]
			{
				new VideoBookmark(1, @"C:\v.mkv", "Second", 20_000, ""),
				new VideoBookmark(2, @"C:\v.mkv", "First", 10_000, ""),
				new VideoBookmark(3, @"C:\v.mkv", "Third", 40_000, "")
			};

			Assert.Equal("First", BookmarkHelper.FindNearest(marks, 0)?.Name);
			Assert.Equal("First", BookmarkHelper.FindNearest(marks, 10_000)?.Name);
			// Exact midpoint between 10s and 20s breaks tie to earlier bookmark.
			Assert.Equal("First", BookmarkHelper.FindNearest(marks, 15_000)?.Name);
			Assert.Equal("Second", BookmarkHelper.FindNearest(marks, 15_001)?.Name);
			Assert.Equal("Third", BookmarkHelper.FindNearest(marks, 90_000)?.Name);
		}

		[Fact]
		public void SeekTrackBar_AccessibleDescriptionAndHelp_ExposeNearestBookmarkAndClearCleanly()
		{
			StaTestHelper.Run(() =>
			{
				using var host = new Form { Width = 360, Height = 90, StartPosition = FormStartPosition.Manual, Left = -2000, Top = -2000 };
				using var bar = new SeekTrackBar { Left = 8, Top = 8, Width = 320, Height = 40, AccessibleName = "Seek" };
				host.Controls.Add(bar);
				host.Show();
				Application.DoEvents();

				bar.SetAccessiblePlaybackPosition(12_000, 60_000);
				Assert.Equal("00:12 / 01:00", bar.AccessibleDescription);
				Assert.Equal("00:12 / 01:00", bar.AccessibilityObject.Description);
				Assert.Equal("00:12 / 01:00", bar.AccessibilityObject.Help);

				var marks = new[]
				{
					new VideoBookmark(1, @"C:\v.mkv", "Intro Scene", 10_000, ""),
					new VideoBookmark(2, @"C:\v.mkv", "Big Finale", 50_000, "")
				};
				bar.SetBookmarkMarkers(marks, 60_000);
				Assert.Equal("00:12 / 01:00; Nearest bookmark: Intro Scene (00:10)", bar.AccessibleDescription);
				Assert.Equal(bar.AccessibleDescription, bar.AccessibilityObject.Description);
				Assert.Equal(bar.AccessibleDescription, bar.AccessibilityObject.Help);

				bar.SetAccessiblePlaybackPosition(42_000, 60_000);
				Assert.Equal("00:42 / 01:00; Nearest bookmark: Big Finale (00:50)", bar.AccessibleDescription);
				Assert.Equal(bar.AccessibleDescription, bar.AccessibilityObject.Help);

				// Exact midpoint between 10s ("Intro Scene") and 50s ("Big Finale") breaks ties earlier
				// via BookmarkHelper.FindNearest directly inside SeekTrackBar.
				bar.SetAccessiblePlaybackPosition(30_000, 60_000);
				Assert.Equal("00:30 / 01:00; Nearest bookmark: Intro Scene (00:10)", bar.AccessibleDescription);
				Assert.Equal(bar.AccessibleDescription, bar.AccessibilityObject.Help);

				bar.SetAccessiblePlaybackPosition(30_001, 60_000);
				Assert.Equal("00:30 / 01:00; Nearest bookmark: Big Finale (00:50)", bar.AccessibleDescription);
				Assert.Equal(bar.AccessibleDescription, bar.AccessibilityObject.Help);

				Assert.Null(typeof(SeekTrackBar).GetMethod(
					"FindNearestBookmarkMarker",
					System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));

				bar.SetBookmarkMarkers(Array.Empty<VideoBookmark>(), 0);
				Assert.Equal("00:30 / 01:00", bar.AccessibleDescription);
				Assert.Equal("00:30 / 01:00", bar.AccessibilityObject.Description);
				Assert.Equal("00:30 / 01:00", bar.AccessibilityObject.Help);

				host.Close();
			});
		}

		[Fact]
		public void MainForm_BookmarkNavigation_UpdatesSeekAccessibleDescriptionAndAnnouncesBookmarkName()
		{
			var dir = CreateTempDir("bm_a11y");
			var dbPath = Path.Combine(dir, "playlist.db");
			var mediaPath = Path.Combine(dir, "clip.mkv");
			File.WriteAllBytes(mediaPath, new byte[256]);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				using var db = new PlaylistDatabase(dbPath);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend { Length = 60_000, Time = 0 };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SkipFileExistenceCheckForTests = true;
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = mediaPath, Filename = "clip.mkv", Directory = dir, DurationMs = 60_000 } });
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));

						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Opening Scene", 5_000)));
						Assert.NotNull(StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Big Reveal", 30_000)));

						int beforeCount = form.SeekBarForTests.AccessibilityAnnouncementCountForTests;
						StaTestHelper.WaitPumping(form.NextBookmarkForTestsAsync());
						Assert.Contains("Opening Scene", form.SeekBarForTests.AccessibleDescription ?? string.Empty, StringComparison.Ordinal);
						Assert.Contains("Opening Scene", form.SeekBarForTests.AccessibilityObject.Help ?? string.Empty, StringComparison.Ordinal);
						Assert.Equal("Bookmark: Opening Scene (00:05)", form.SeekBarForTests.LastAccessibilityAnnouncementForTests);
						Assert.Equal(beforeCount + 1, form.SeekBarForTests.AccessibilityAnnouncementCountForTests);

						StaTestHelper.WaitPumping(form.NextBookmarkForTestsAsync());
						Assert.Contains("Big Reveal", form.SeekBarForTests.AccessibleDescription ?? string.Empty, StringComparison.Ordinal);
						Assert.Contains("Big Reveal", form.SeekBarForTests.AccessibilityObject.Help ?? string.Empty, StringComparison.Ordinal);
						Assert.Equal("Bookmark: Big Reveal (00:30)", form.SeekBarForTests.LastAccessibilityAnnouncementForTests);

						StaTestHelper.WaitPumping(form.NextBookmarkForTestsAsync());
						Assert.Equal("No next bookmark", form.SeekBarForTests.LastAccessibilityAnnouncementForTests);

						StaTestHelper.WaitPumping(form.PreviousBookmarkForTestsAsync());
						Assert.Contains("Opening Scene", form.SeekBarForTests.AccessibleDescription ?? string.Empty, StringComparison.Ordinal);
						Assert.Equal("Bookmark: Opening Scene (00:05)", form.SeekBarForTests.LastAccessibilityAnnouncementForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}
	}
}
