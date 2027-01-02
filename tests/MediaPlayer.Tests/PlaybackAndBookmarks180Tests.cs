using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PlaybackAndBookmarks180Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try
			{
				if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
			}
			catch { }
		}

		private static bool WaitUntil(Func<bool> predicate, int timeoutMs, int pollMs = 30)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				if (predicate()) return true;
				Application.DoEvents();
				Thread.Sleep(pollMs);
			}
			return predicate();
		}

		private static void RunFfmpeg(string ffmpegExe, params string[] args)
		{
			var psi = new ProcessStartInfo
			{
				FileName = ffmpegExe,
				UseShellExecute = false,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var proc = Process.Start(psi)!;
			var stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), "ffmpeg timed out.");
			Assert.True(proc.ExitCode == 0, $"ffmpeg exited {proc.ExitCode}: {stderr}");
		}

		/// <summary>
		/// Computes mean vertical interlacing/combing energy (|p(y-1) + p(y+1) - 2*p(y)| across interior rows)
		/// on a PNG snapshot. Strong field combing yields high alternating-row differences; deinterlacing lowers it.
		/// </summary>
		private static double ComputeCombingMetric(string pngPath)
		{
			using var bmp = new Bitmap(pngPath);
			int w = bmp.Width;
			int h = bmp.Height;
			var luma = new double[w * h];
			for (int y = 0; y < h; y++)
			{
				for (int x = 0; x < w; x++)
				{
					var c = bmp.GetPixel(x, y);
					luma[y * w + x] = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
				}
			}
			double sum = 0;
			long count = 0;
			for (int y = 1; y < h - 1; y++)
			{
				for (int x = 0; x < w; x++)
				{
					double above = luma[(y - 1) * w + x];
					double mid = luma[y * w + x];
					double below = luma[(y + 1) * w + x];
					// Classic interlaced-comb response: mid strictly above or below both vertical neighbors.
					double prod = (mid - above) * (mid - below);
					if (prod > 0)
					{
						sum += Math.Sqrt(prod);
					}
					count++;
				}
			}
			return count > 0 ? sum / count : 0.0;
		}

		[Fact]
		public async Task SchemaV5ToV6Migration_BookmarksCrud_AndCleanCache_WorkCleanly()
		{
			var dir = CreateTempDir("bm_v6");
			try
			{
				var dbPath = Path.Combine(dir, "playlist.db");
				using (var seed = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					seed.Open();
					using var cmd = seed.CreateCommand();
					cmd.CommandText = @"
						CREATE TABLE MediaFiles (FilePath TEXT PRIMARY KEY, Filename TEXT, Directory TEXT, DurationMs INTEGER, LastPlayed TEXT, FaceScanHash TEXT, FaceSubjectsSummary TEXT, Metadata TEXT, InPlaylist INTEGER NOT NULL DEFAULT 1);
						CREATE TABLE FaceSubjects (SubjectKey TEXT PRIMARY KEY, DisplayName TEXT NOT NULL DEFAULT '', MergedIntoKey TEXT, EmbeddingBlob BLOB, EmbeddingDim INTEGER NOT NULL DEFAULT 0, SampleCount INTEGER NOT NULL DEFAULT 0, IsUserEdited INTEGER NOT NULL DEFAULT 0, AttributesSummary TEXT NOT NULL DEFAULT '', CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
						CREATE TABLE VideoFaceSubjects (FilePath TEXT NOT NULL, LocalSubjectId INTEGER NOT NULL, SubjectKey TEXT NOT NULL, DisplayName TEXT NOT NULL DEFAULT '', EmbeddingBlob BLOB, AppearanceCount INTEGER NOT NULL DEFAULT 0, ScreenTimeMs INTEGER NOT NULL DEFAULT 0, FirstSeenMs INTEGER NOT NULL DEFAULT 0, LastSeenMs INTEGER NOT NULL DEFAULT 0, EstimatedAge INTEGER, AgeMin INTEGER, AgeMax INTEGER, AgeBucket TEXT NOT NULL DEFAULT '', AgeConfidence REAL NOT NULL DEFAULT 0, AgeUncertain INTEGER NOT NULL DEFAULT 0, Gender TEXT NOT NULL DEFAULT '', GenderConfidence REAL NOT NULL DEFAULT 0, GenderUncertain INTEGER NOT NULL DEFAULT 0, Race TEXT NOT NULL DEFAULT '', RaceConfidence REAL NOT NULL DEFAULT 0, RaceUncertain INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (FilePath, LocalSubjectId));
						CREATE TABLE PlaybackPositions (FilePath TEXT PRIMARY KEY, PositionMs INTEGER NOT NULL DEFAULT 0, DurationMs INTEGER NOT NULL DEFAULT 0, UpdatedUtc TEXT NOT NULL);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist)
						VALUES ('C:\v\movie.mkv', 'movie.mkv', 'C:\v', 120000, '', '', '', '', 1);
						INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc)
						VALUES ('C:\v\movie.mkv', 30000, 120000, '2026-12-18T00:00:00Z');
						PRAGMA user_version = 5;";
					cmd.ExecuteNonQuery();
				}

				using var db = new PlaylistDatabase(dbPath);
				Assert.Equal(11, PlaylistDatabase.CurrentSchemaVersion);
				Assert.Equal(11, db.GetSchemaVersion());
				Assert.Single(await db.GetAllFilesAsync());
				Assert.Equal(30_000L, await db.GetPlaybackPositionAsync(@"C:\v\movie.mkv"));

				// Whitespace & invalid ID guards.
				Assert.Empty(await db.GetBookmarksAsync("   "));
				Assert.Null(await db.AddBookmarkAsync("   ", "Nope", 1000));
				Assert.False(await db.RenameBookmarkAsync(0, "X"));
				Assert.False(await db.RenameBookmarkAsync(999, "X"));
				Assert.False(await db.DeleteBookmarkAsync(0));
				Assert.False(await db.DeleteBookmarkAsync(999));

				// Add out of order; negative position clamps to 0; blank name falls back to default; control chars stripped.
				var bLate = await db.AddBookmarkAsync(@"C:\v\movie.mkv", "  Late\r\nScene  ", 60_000);
				var bEarly = await db.AddBookmarkAsync(@"C:\v\movie.mkv", "   ", -500);
				var bOther = await db.AddBookmarkAsync(@"C:\v\other.mkv", "Other", 12_000);
				Assert.NotNull(bLate);
				Assert.NotNull(bEarly);
				Assert.NotNull(bOther);
				Assert.Equal("LateScene", bLate!.Name);
				Assert.Equal(0L, bEarly!.PositionMs);
				Assert.Equal("Bookmark at 00:00", bEarly.Name);
				Assert.True(DateTime.TryParseExact(bLate.CreatedUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));

				// Sorted ascending by PositionMs, scoped per file.
				var list = await db.GetBookmarksAsync(@"C:\v\movie.mkv");
				Assert.Equal(2, list.Count);
				Assert.Equal(bEarly.Id, list[0].Id);
				Assert.Equal(bLate.Id, list[1].Id);

				// Rename & blank-rename rejection.
				Assert.False(await db.RenameBookmarkAsync(bEarly.Id, "   "));
				Assert.True(await db.RenameBookmarkAsync(bEarly.Id, "  Opening  "));
				Assert.Equal("Opening", (await db.GetBookmarksAsync(@"C:\v\movie.mkv"))[0].Name);

				// Delete single bookmark.
				Assert.True(await db.DeleteBookmarkAsync(bEarly.Id));
				Assert.Single(await db.GetBookmarksAsync(@"C:\v\movie.mkv"));
				Assert.Single(await db.GetBookmarksAsync(@"C:\v\other.mkv"));

				// ClearAllBookmarks removes all bookmarks without touching MediaFiles or PlaybackPositions.
				Assert.Equal(2, await db.ClearAllBookmarksAsync());
				Assert.Empty(await db.GetBookmarksAsync(@"C:\v\movie.mkv"));
				Assert.Empty(await db.GetBookmarksAsync(@"C:\v\other.mkv"));
				Assert.Single(await db.GetAllFilesAsync());
				Assert.Equal(30_000L, await db.GetPlaybackPositionAsync(@"C:\v\movie.mkv"));
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void DeinterlaceAndBookmarks_Settings_Dialogs_Shortcuts_AndCleanCache_WorkCleanly()
		{
			var dir = CreateTempDir("bm_ui");
			try
			{
				// v8 -> v9 JSON migration defaults DeinterlaceMode to Off.
				var settingsPath = Path.Combine(dir, "v8.json");
				File.WriteAllText(settingsPath, """{"SettingsVersion":"8","Picture":{"CropPreset":1}}""");
				var loaded = UserSettings.LoadFromPath(settingsPath);
				Assert.Equal("11", loaded.SettingsVersion);
				Assert.Equal(VideoCropPreset.Ratio16x9, loaded.Picture.CropPreset);
				Assert.Equal(VideoDeinterlaceMode.Off, loaded.Picture.DeinterlaceMode);

				var pic = new PictureAdjustments { DeinterlaceMode = VideoDeinterlaceMode.Yadif };
				Assert.False(pic.IsDefault);
				pic.Reset();
				Assert.True(pic.IsDefault);
				Assert.Equal(VideoDeinterlaceMode.Off, pic.DeinterlaceMode);

				// Media options cover Off, Auto (-1), and explicit forced modes (1).
				Assert.Contains(":deinterlace=0", VlcMediaOptions.GetDeinterlaceOptions(VideoDeinterlaceMode.Off));
				Assert.Contains(":deinterlace=-1", VlcMediaOptions.GetDeinterlaceOptions(VideoDeinterlaceMode.Auto));
				Assert.Contains(":deinterlace=1", VlcMediaOptions.GetDeinterlaceOptions(VideoDeinterlaceMode.Yadif2x));
				Assert.Contains(":deinterlace-mode=yadif2x", VlcMediaOptions.GetDeinterlaceOptions(VideoDeinterlaceMode.Yadif2x));

				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);

					// D cycles through all 6 deinterlace modes and wraps back to Off.
					Assert.Equal(VideoDeinterlaceMode.Off, form.DeinterlaceModeForTests);
					for (int i = 1; i <= VideoDeinterlaceModes.All.Count; i++)
					{
						var args = new KeyEventArgs(Keys.D);
						form.InvokeKeyDownForTests(args);
						Assert.True(args.Handled);
						Assert.Equal(VideoDeinterlaceModes.All[i % VideoDeinterlaceModes.All.Count], form.DeinterlaceModeForTests);
					}

					// PictureAndSoundForm exposes all 6 deinterlace modes with AccessibleName and TabStop.
					PictureAdjustments? latest = null;
					using (var psDlg = new PictureAndSoundForm(
						new PictureAdjustments(),
						new EqualizerSettings(),
						Array.Empty<EqualizerPresetInfo>(),
						ThemeManager.GetThemeColors(UITheme.ModernDark),
						p => latest = p,
						_ => { }))
					{
						Assert.Equal(6, psDlg.DeinterlaceComboForTests.Items.Count);
						Assert.Equal("Deinterlace mode", psDlg.DeinterlaceComboForTests.AccessibleName);
						Assert.True(psDlg.DeinterlaceComboForTests.TabStop);
						psDlg.DeinterlaceComboForTests.SelectedIndex = 4; // Yadif
						Assert.Equal(VideoDeinterlaceMode.Yadif, latest!.DeinterlaceMode);
					}

					// ManageBookmarksForm applies all 5 themes, names every interactive control, and supports jump/rename/delete.
					var dbPath = AppPaths.PlaylistDatabasePath;
					using var db = new PlaylistDatabase(dbPath);
					form.AttachPlaylistDatabaseForTests(db);
					const string vid = @"C:\v\clip.mkv";
					var bm = StaTestHelper.WaitPumping(db.AddBookmarkAsync(vid, "First", 5_000))!;
					VideoBookmark? jumped = null;
					using (var bmDlg = new ManageBookmarksForm(db, vid, ThemeManager.GetThemeColors(UITheme.ModernDark), b => { jumped = b; return Task.CompletedTask; }))
					{
						bmDlg.Show();
						try
						{
							foreach (UITheme t in Enum.GetValues<UITheme>())
							{
								bmDlg.ApplyTheme(ThemeManager.GetThemeColors(t));
							}
							Assert.True(WaitUntil(() => bmDlg.BookmarksListBoxForTests.Items.Count == 1, 5_000));
							foreach (Control c in new Control[] { bmDlg.BookmarksListBoxForTests, bmDlg.RenameTextBoxForTests, bmDlg.JumpButtonForTests, bmDlg.RenameButtonForTests, bmDlg.DeleteButtonForTests, bmDlg.CloseButtonForTests })
							{
								Assert.False(string.IsNullOrWhiteSpace(c.AccessibleName), $"Missing AccessibleName on {c.GetType().Name}");
								Assert.True(c.TabStop, $"TabStop must be true on {c.AccessibleName}");
							}
							StaTestHelper.WaitPumping(bmDlg.JumpSelectedAsync());
							Assert.Equal(bm.Id, jumped?.Id);
							bmDlg.RenameTextBoxForTests.Text = "Renamed";
							StaTestHelper.WaitPumping(bmDlg.RenameSelectedAsync());
							Assert.Equal("Renamed", StaTestHelper.WaitPumping(db.GetBookmarksAsync(vid))[0].Name);
							StaTestHelper.WaitPumping(bmDlg.DeleteSelectedAsync());
							Assert.Empty(StaTestHelper.WaitPumping(db.GetBookmarksAsync(vid)));
						}
						finally
						{
							if (!bmDlg.IsDisposed) bmDlg.Close();
						}
					}

					// Clean Cache clears bookmarks as well as playback positions.
					StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(vid, 20_000, 100_000));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(vid, "ToClear", 10_000));
					StaTestHelper.WaitPumping(form.ClearStoredPlaybackPositionsForTestsAsync());
					Assert.Empty(StaTestHelper.WaitPumping(db.GetBookmarksAsync(vid)));
					Assert.Equal(0L, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(vid)));
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_Deinterlace_ReducesCombingForEveryMode()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var dir = CreateTempDir("deint_live");
			var clipPath = Path.Combine(dir, "interlaced.mpg");
			var dataDir = Path.Combine(dir, "data");
			var snapDir = Path.Combine(dir, "snaps");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(snapDir);
			try
			{
				// Generate a 50 fps clip with a sharp bright vertical bar stepping by 24 px every field,
				// then interlace top-field-first (25 fps) so even/odd scanlines strongly comb when not deinterlaced.
				RunFfmpeg(ffmpegExe!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "color=c=black:s=160x120:r=50:d=8,geq=lum='if(between(X,mod(N*24,120),mod(N*24,120)+24),235,16)':cb=128:cr=128,interlace=scan=tff:lowpass=0,setfield=tff",
					"-c:v", "mpeg2video", "-flags", "+ilme+ildct", "-q:v", "2", "-pix_fmt", "yuv420p",
					clipPath);

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					double MeasureMode(VideoDeinterlaceMode mode)
					{
						using var form = new MainForm();
						form.Show();
						try
						{
							Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
							form.SnapshotDirectoryForTests = snapDir;
							form.SetDeinterlaceModeForTests(mode);
							form.SetPlaylistForTests(new[]
							{
								new VideoFileInfo { FilePath = clipPath, Filename = "interlaced.mpg", Directory = dir, DurationMs = 8_000 }
							});
							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
							var backend = form.PlaybackBackendForTests!;
							backend.Volume = 0;
							Assert.True(WaitUntil(() => backend.IsPlaying && backend.Time >= 500, 15_000));
							var samples = new List<double>();
							var dl = Environment.TickCount64 + 4_000;
							while (samples.Count < 3 && Environment.TickCount64 < dl)
							{
								var p = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
								if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
								{
									samples.Add(ComputeCombingMetric(p));
								}
								Thread.Sleep(120);
							}
							Assert.NotEmpty(samples);
							return samples.Average();
						}
						finally
						{
							if (!form.IsDisposed) form.Close();
							Application.DoEvents();
						}
					}

					double combingOff = MeasureMode(VideoDeinterlaceMode.Off);
					Assert.True(combingOff > 10.0, $"Expected visible combing when deinterlace is Off, got {combingOff:F2}.");

					var report = new List<string> { $"Off={combingOff:F2}" };
					var failures = new List<string>();
					foreach (var mode in VideoDeinterlaceModes.All)
					{
						if (mode == VideoDeinterlaceMode.Off) continue;
						double combingMode = MeasureMode(mode);
						report.Add($"{mode}={combingMode:F2}");
						if (!(combingMode <= combingOff * 0.5))
						{
							failures.Add($"{mode}={combingMode:F2} > 50% of Off={combingOff:F2}");
						}
					}
					Assert.True(failures.Count == 0, $"Deinterlace failures: {string.Join("; ", failures)}. All modes: {string.Join(", ", report)}");
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_Deinterlace_CycleWithDKeyDuringPlayback_ReducesCombingAfterEverySwitch()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var dir = CreateTempDir("deint_cycle");
			var clipPath = Path.Combine(dir, "interlaced_40s.mpg");
			var dataDir = Path.Combine(dir, "data");
			var snapDir = Path.Combine(dir, "snaps");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(snapDir);
			try
			{
				RunFfmpeg(ffmpegExe!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "color=c=black:s=160x120:r=50:d=40,geq=lum='if(between(X,mod(N*24,120),mod(N*24,120)+24),235,16)':cb=128:cr=128,interlace=scan=tff:lowpass=0,setfield=tff",
					"-c:v", "mpeg2video", "-flags", "+ilme+ildct", "-q:v", "2", "-pix_fmt", "yuv420p",
					clipPath);

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SnapshotDirectoryForTests = snapDir;
						form.SetDeinterlaceModeForTests(VideoDeinterlaceMode.Off);
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clipPath, Filename = "interlaced_40s.mpg", Directory = dir, DurationMs = 40_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.Time >= 500, 15_000));

						double MeasureCurrentCombing(int settleMs)
						{
							var settleEnd = Environment.TickCount64 + settleMs;
							while (Environment.TickCount64 < settleEnd)
							{
								Application.DoEvents();
								Thread.Sleep(25);
							}
							var samples = new List<double>();
							var dl = Environment.TickCount64 + 4_000;
							while (samples.Count < 3 && Environment.TickCount64 < dl)
							{
								var p = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
								if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
								{
									samples.Add(ComputeCombingMetric(p));
								}
								Thread.Sleep(120);
							}
							Assert.Equal(3, samples.Count);
							return samples.Average();
						}

						void PressD(VideoDeinterlaceMode expectedMode)
						{
							var args = new KeyEventArgs(Keys.D);
							form.InvokeKeyDownForTests(args);
							Assert.True(args.Handled, $"Expected Keys.D to be handled switching to {expectedMode}.");
							Assert.Equal(expectedMode, form.DeinterlaceModeForTests);
						}

						var report = new List<string>();
						var failures = new List<string>();

						double combingOff = MeasureCurrentCombing(300);
						report.Add($"Off1={combingOff:F2}");
						Assert.True(combingOff > 10.0, $"Expected visible combing when deinterlace is Off, got {combingOff:F2}.");

						// 1. Off -> Auto (must restart LibVLC engine)
						var beforeAuto1 = form.PlaybackBackendForTests;
						PressD(VideoDeinterlaceMode.Auto);
						bool restartedAuto1 = WaitUntil(() =>
							form.PlaybackBackendForTests != beforeAuto1
							&& form.PlaybackBackendForTests != null
							&& form.PlaybackBackendForTests.IsPlaying
							&& form.PlaybackBackendForTests.Time >= 500, 8_000);
						if (!restartedAuto1) failures.Add("Auto1 did not restart LibVLC engine");
						if (form.PlaybackBackendForTests != null) form.PlaybackBackendForTests.Volume = 0;
						double combingAuto1 = MeasureCurrentCombing(400);
						report.Add($"Auto1={combingAuto1:F2}");
						if (!(combingAuto1 <= combingOff * 0.5)) failures.Add($"Auto1={combingAuto1:F2} > 50% of Off1={combingOff:F2}");

						// 2. Auto -> Blend
						PressD(VideoDeinterlaceMode.Blend);
						double combingBlend = MeasureCurrentCombing(500);
						report.Add($"Blend={combingBlend:F2}");
						if (!(combingBlend <= combingOff * 0.5))
							failures.Add($"Blend={combingBlend:F2} > 50% of Off1={combingOff:F2}");

						// 3. Blend -> Bob
						PressD(VideoDeinterlaceMode.Bob);
						double combingBob = MeasureCurrentCombing(500);
						report.Add($"Bob={combingBob:F2}");
						if (!(combingBob <= combingOff * 0.5)) failures.Add($"Bob={combingBob:F2} > 50% of Off1={combingOff:F2}");

						// 4. Bob -> Yadif
						PressD(VideoDeinterlaceMode.Yadif);
						double combingYadif = MeasureCurrentCombing(500);
						report.Add($"Yadif={combingYadif:F2}");
						if (!(combingYadif <= combingOff * 0.5)) failures.Add($"Yadif={combingYadif:F2} > 50% of Off1={combingOff:F2}");

						// 5. Yadif -> Yadif 2x
						PressD(VideoDeinterlaceMode.Yadif2x);
						double combingYadif2x = MeasureCurrentCombing(500);
						report.Add($"Yadif2x={combingYadif2x:F2}");
						if (!(combingYadif2x <= combingOff * 0.5)) failures.Add($"Yadif2x={combingYadif2x:F2} > 50% of Off1={combingOff:F2}");

						// 6. Yadif 2x -> Off (must restore combing)
						PressD(VideoDeinterlaceMode.Off);
						double combingOff2 = MeasureCurrentCombing(500);
						report.Add($"Off2={combingOff2:F2}");
						if (!(combingOff2 > 10.0)) failures.Add($"Off2={combingOff2:F2} <= 10.0 (did not restore combing)");

						// 7. Off -> Auto (restart #2)
						var beforeAuto2 = form.PlaybackBackendForTests;
						PressD(VideoDeinterlaceMode.Auto);
						bool restartedAuto2 = WaitUntil(() =>
							form.PlaybackBackendForTests != beforeAuto2
							&& form.PlaybackBackendForTests != null
							&& form.PlaybackBackendForTests.IsPlaying
							&& form.PlaybackBackendForTests.Time >= 500, 8_000);
						if (!restartedAuto2) failures.Add("Auto2 did not restart LibVLC engine");
						if (form.PlaybackBackendForTests != null) form.PlaybackBackendForTests.Volume = 0;
						double combingAuto2 = MeasureCurrentCombing(400);
						report.Add($"Auto2={combingAuto2:F2}");
						if (!(combingAuto2 <= combingOff * 0.5 && combingAuto2 <= combingOff2 * 0.5))
							failures.Add($"Auto2={combingAuto2:F2} > 50% of Off1={combingOff:F2} or Off2={combingOff2:F2}");

						Assert.True(failures.Count == 0,
							$"Live D-key deinterlace cycling failures: {string.Join("; ", failures)}. Sequence: {string.Join(", ", report)}");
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
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_Bookmarks_PersistAcrossRestart_AndMatchFfmpegFrames()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			const int width = 160;
			const int height = 120;
			const int fps = 5;
			const int frameCount = 50; // 10 seconds
			const long frameMs = 1000 / fps; // 200 ms
			const long mark1Ms = 2_000; // frame 10
			const long mark2Ms = 6_000; // frame 30

			var dir = CreateTempDir("bm_live");
			var clipPath = Path.Combine(dir, "bm_clip.mkv");
			var dataDir = Path.Combine(dir, "data");
			var refDir = Path.Combine(dir, "refs");
			var snapDir = Path.Combine(dir, "snaps");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(snapDir);
			try
			{
				// All-intra (-g 1) parity-coded 5 fps clip so every frame is uniquely identifiable and a keyframe.
				PlaybackTools170Tests.GenerateFrameIndexedClip(ffmpegExe!, clipPath, width, height, fps, frameCount, gop: 1);
				var refFrames = PlaybackTools170Tests.ExtractReferenceFrameLuma(ffmpegExe!, clipPath, refDir, width, height);
				Assert.Equal(frameCount, refFrames.Count);

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);

				// Session 1: open clip, add two bookmarks, close player.
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clipPath, Filename = "bm_clip.mkv", Directory = dir, DurationMs = 10_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying, 15_000));

						var b1 = StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Intro", mark1Ms));
						var b2 = StaTestHelper.WaitPumping(form.AddBookmarkForTestsAsync("Climax", mark2Ms));
						Assert.NotNull(b1);
						Assert.NotNull(b2);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				// Session 2: restart player on same dataDir, reopen clip, pause, and jump to each bookmark;
				// assert that the program shows the time of the bookmark.
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SnapshotDirectoryForTests = snapDir;
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clipPath, Filename = "bm_clip.mkv", Directory = dir, DurationMs = 10_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying && form.ActiveFileBookmarksForTests.Count == 2, 15_000));

						var bookmarks = form.ActiveFileBookmarksForTests.ToList();
						Assert.Equal("Intro", bookmarks[0].Name);
						Assert.Equal("Climax", bookmarks[1].Name);

						backend.Pause();
						Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000));
						Thread.Sleep(200);

						// Jump to bookmark 2 (6000 ms -> frame 30), then bookmark 1 (2000 ms -> frame 10).
						// Verify both the time that the program shows AND that the rendered snapshot matches FFmpeg's extracted frame.
						// LibVLC's own clock does not do: after a slow seek while paused it tells how far it has read ahead.
						foreach (var target in new[] { bookmarks[1], bookmarks[0] })
						{
							int expectedFrame = (int)(target.PositionMs / frameMs);
							StaTestHelper.WaitPumping(form.JumpToBookmarkForTestsAsync(target));
							Assert.Equal(target.PositionMs, form.ReportedPlaybackTimeMsForTests);

							(int Index, double BestMad, double SecondBestMad) match = (-1, double.MaxValue, double.MaxValue);
							bool matchedFrame = WaitUntil(() =>
							{
								var snap = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
								if (string.IsNullOrWhiteSpace(snap) || !File.Exists(snap)) return false;
								match = PlaybackTools170Tests.FindBestMatchingFrame(
									PlaybackTools170Tests.ReadPngLuma(snap, width, height), refFrames);
								return Math.Abs(match.Index - expectedFrame) <= 1
									&& match.BestMad < 15.0
									&& match.SecondBestMad - match.BestMad > 15.0;
							}, 6_000, pollMs: 120);
							Assert.True(matchedFrame,
								$"After jumping to bookmark '{target.Name}' ({target.PositionMs} ms), expected snapshot matching FFmpeg frame {expectedFrame} (within 1 frame), got idx={match.Index} (bestMAD={match.BestMad:F2}, secondMAD={match.SecondBestMad:F2}, backend.Time={backend.Time} ms).");

							// After Play the shown time goes on from the bookmark and does not leap to what LibVLC's clock said meanwhile.
							// LibVLC begins some milliseconds before it, where a block of the sound begins.
							var sincePlay = Stopwatch.StartNew();
							StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
							long earliest = long.MaxValue, ahead = long.MinValue, shown = 0;
							Assert.True(WaitUntil(() =>
							{
								shown = form.ReportedPlaybackTimeMsForTests;
								earliest = Math.Min(earliest, shown);
								ahead = Math.Max(ahead, shown - target.PositionMs - sincePlay.ElapsedMilliseconds);
								return shown >= target.PositionMs + 1_000;
							}, 10_000, pollMs: 10), $"Playback did not go on from {target.PositionMs} ms: it shows {shown} ms.");
							Assert.True(earliest >= target.PositionMs - frameMs && ahead <= frameMs,
								$"After Play at '{target.Name}' ({target.PositionMs} ms) the program showed {earliest} ms at the earliest and was up to {ahead} ms ahead of the time since then.");
							StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
							Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000));
							Thread.Sleep(200);
						}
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
