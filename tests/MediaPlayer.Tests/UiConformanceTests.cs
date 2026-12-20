using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class UiConformanceTests
	{
		private static byte[] CreateValidPngBytes()
		{
			using var bmp = new Bitmap(8, 8);
			using var g = Graphics.FromImage(bmp);
			g.Clear(Color.CornflowerBlue);
			using var ms = new MemoryStream();
			bmp.Save(ms, ImageFormat.Png);
			return ms.ToArray();
		}

		[Fact]
		public void MainMenu_SortByDuration_UpdatesSortStack_AndExposesKeyboardMenuItemsAndEllipses()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_menu_a11y_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					// App1-A1: View > Sort By > Duration sets primary sort column to "duration".
					form.PopulateSortByMenuForTests();
					var durationItem = form.SortByMenuForTests.DropDownItems
						.OfType<ToolStripMenuItem>()
						.FirstOrDefault(i => string.Equals(i.Text, "Duration", StringComparison.Ordinal));
					Assert.NotNull(durationItem);
					durationItem!.PerformClick();
					Assert.Equal("duration", form.PrimarySortColumnKeyForTests);

					// View > Columns populates checkable columns and Reset Columns.
					form.PopulateColumnsMenuForTests();
					var colItems = form.ColumnsMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().ToList();
					Assert.Contains(colItems, i => i.Text == "Filename" && i.Checked);
					Assert.Contains(colItems, i => i.Text == "Reset Columns to Default");

					// Verify File, Tools, and Help main menu items & dialog ellipses (App1-A1, App1-B11, App2-D2).
					var allMenuTexts = form.MainMenuStrip!.Items
						.OfType<ToolStripMenuItem>()
						.SelectMany(m => m.DropDownItems.OfType<ToolStripMenuItem>())
						.Select(i => i.Text)
						.ToList();

					Assert.Contains("Clear Playlist...", allMenuTexts);
					Assert.Contains("Open File Location", allMenuTexts);
					Assert.Contains("Rescan Playlist for Faces", allMenuTexts);
					Assert.Contains("Keyboard Shortcuts...", allMenuTexts);
					Assert.Contains($"About {Constants.AppName}...", allMenuTexts);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void PlaylistListView_KeyboardContextMenuLParamMinusOne_IsNotSuppressed_AndDropDownComboBoxKeepsKeys()
		{
			StaTestHelper.Run(() =>
			{
				using var list = new PlaylistListView { View = View.Details, Size = new Size(300, 200) };
				list.Columns.Add("Filename", 150);
				list.Items.Add(new ListViewItem("clip.mp4"));
				_ = list.Handle;

				// App1-B9: Keyboard context menu (Shift+F10 / Apps -> lParam == -1) must NEVER be suppressed even when cursor is off-item.
				Assert.False(list.ShouldSuppressContextMenu(new IntPtr(-1), new Point(9999, 9999)));
				Assert.False(list.ShouldSuppressContextMenu(unchecked((IntPtr)0xFFFFFFFFL), new Point(9999, 9999)));

				// Mouse context menu on empty client space in Details view IS suppressed.
				Assert.True(list.ShouldSuppressContextMenu(IntPtr.Zero, new Point(9999, 9999)));

				// DropDownList ComboBox focus defers main-form shortcuts (e.g., Down key does not steal volume).
				using var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
				Assert.True(UiInputFocus.ShouldDeferToFocusedEditor(combo));
			});
		}

		[Fact]
		public void Thumbnails_ReloadEvictedVisibleRowsBeyond200Cap_FromDiskCache()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_thumb_500_{Guid.NewGuid():N}");
				var cacheDir = Path.Combine(tempDir, "thumbs");
				var mediaDir = Path.Combine(tempDir, "media");
				Directory.CreateDirectory(cacheDir);
				Directory.CreateDirectory(mediaDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var pngBytes = CreateValidPngBytes();
					using var thumbCache = new ThumbnailCache(cacheDir, (args, _) =>
					{
						var target = args.Last();
						File.WriteAllBytes(target, pngBytes);
						return Task.CompletedTask;
					});

					// Create 260 tiny dummy video files (> MaxThumbnailCacheEntries == 200).
					const int totalCount = 260;
					var files = new List<VideoFileInfo>(totalCount);
					var mtime = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
					for (int i = 0; i < totalCount; i++)
					{
						var path = Path.Combine(mediaDir, $"clip_{i:D4}.mp4");
						File.WriteAllBytes(path, Array.Empty<byte>());
						files.Add(new VideoFileInfo
						{
							FilePath = path,
							Filename = Path.GetFileName(path),
							Extension = ".mp4",
							Directory = mediaDir,
							DurationMs = 10_000,
							LastModified = mtime
						});
					}

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SetThumbnailCacheForTests(thumbCache);
					form.SetPlaylistViewItemsForThumbnailTests(files);

					// Step 1: Load rows 0..19 as visible.
					var topSlice = files.Take(20).Select(f => f.FilePath).ToList();
					form.VisibleThumbnailPathsOverrideForTests = () => topSlice;
					StaTestHelper.WaitPumping(form.ReloadVisibleThumbnailsForTestsAsync());
					foreach (var p in topSlice)
					{
						Assert.Equal(p, form.GetThumbnailImageKeyForTests(p));
					}

					// Step 2: Scroll down and load 220 later rows -> exceeds 200-entry LRU cap and evicts topSlice to "default".
					var lowerSlice = files.Skip(40).Take(220).Select(f => f.FilePath).ToList();
					form.VisibleThumbnailPathsOverrideForTests = () => lowerSlice;
					StaTestHelper.WaitPumping(form.ReloadVisibleThumbnailsForTestsAsync());
					Assert.Contains(topSlice, p => form.GetThumbnailImageKeyForTests(p) == "default");

					// Step 3: Scroll back up to rows 0..19 -> evicted rows reload from disk cache and are no longer "default"!
					form.VisibleThumbnailPathsOverrideForTests = () => topSlice;
					StaTestHelper.WaitPumping(form.ReloadVisibleThumbnailsForTestsAsync());
					foreach (var p in topSlice)
					{
						Assert.Equal(p, form.GetThumbnailImageKeyForTests(p));
					}
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void BuildUserSettingsSnapshot_RoundTripsAllNonDefaultPersistedSettings()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_settings_rt_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					var custom = new UserSettings
					{
						Theme = UITheme.LightMinimal,
						VolumePercent = 63,
						IsMuted = true,
						PlaylistViewMode = PlaylistViewMode.Thumbnails,
						DisplayMode = VideoDisplayMode.Native,
						ShuffleMode = ShuffleMode.All,
						LoopMode = LoopMode.One,
						FaceAnalysisEnabled = true,
						FaceAnalysisShowBoxes = false,
						FaceAnalysisEstimateAgeGender = true,
						FaceAnalysisEstimateRace = true,
						FaceAnalysisAutoScanPlaylist = true,
						FaceAnalysisLinkAcrossVideos = true,
						FaceAnalysisConsentAccepted = true,
						LastScannedDirectory = @"C:\Media\Archive",
						PlaybackRate = 1.5f,
						PlayOnAdd = false,
						AudioNormalization = AudioNormalizationMode.Loudness,
						VideoRotation = VideoRotation.Rotate90,
						ShowExtendedPlaylistColumns = true,
						PlaylistFilterFieldIndex = 3,
						PlaylistFilterSearch = "codec:hevc",
						ExtraSubtitleFolders = new List<string> { @"C:\Subs\Shared", @"C:\Subs\Archive" },
						HiddenPlaylistColumnKeys = new List<string> { "artist" },
						PlaylistColumnWidths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
						{
							["displayName"] = 310,
							["duration"] = 105
						},
						PlaylistSortStack = new List<PlaylistSortEntryDto>
						{
							new() { ColumnKey = "duration", Order = "Descending" }
						}
					};

					form.ApplyUserSettingsForTests(custom);
					var snap = form.BuildUserSettingsSnapshotForTests();

					Assert.Equal(custom.Theme, snap.Theme);
					Assert.Equal(custom.VolumePercent, snap.VolumePercent);
					Assert.Equal(custom.IsMuted, snap.IsMuted);
					Assert.Equal(custom.PlaylistViewMode, snap.PlaylistViewMode);
					Assert.Equal(custom.DisplayMode, snap.DisplayMode);
					Assert.Equal(custom.ShuffleMode, snap.ShuffleMode);
					Assert.Equal(custom.LoopMode, snap.LoopMode);
					Assert.Equal(custom.FaceAnalysisEnabled, snap.FaceAnalysisEnabled);
					Assert.Equal(custom.FaceAnalysisShowBoxes, snap.FaceAnalysisShowBoxes);
					Assert.Equal(custom.FaceAnalysisEstimateAgeGender, snap.FaceAnalysisEstimateAgeGender);
					Assert.Equal(custom.FaceAnalysisEstimateRace, snap.FaceAnalysisEstimateRace);
					Assert.Equal(custom.FaceAnalysisAutoScanPlaylist, snap.FaceAnalysisAutoScanPlaylist);
					Assert.Equal(custom.FaceAnalysisLinkAcrossVideos, snap.FaceAnalysisLinkAcrossVideos);
					Assert.Equal(custom.FaceAnalysisConsentAccepted, snap.FaceAnalysisConsentAccepted);
					Assert.Equal(custom.LastScannedDirectory, snap.LastScannedDirectory);
					Assert.Equal(custom.PlaybackRate, snap.PlaybackRate, precision: 4);
					Assert.Equal(custom.PlayOnAdd, snap.PlayOnAdd);
					Assert.Equal(custom.AudioNormalization, snap.AudioNormalization);
					Assert.Equal(custom.VideoRotation, snap.VideoRotation);
					Assert.Equal(custom.ShowExtendedPlaylistColumns, snap.ShowExtendedPlaylistColumns);
					Assert.Equal(custom.PlaylistFilterFieldIndex, snap.PlaylistFilterFieldIndex);
					Assert.Equal(custom.PlaylistFilterSearch, snap.PlaylistFilterSearch);
					Assert.Equal(custom.ExtraSubtitleFolders, snap.ExtraSubtitleFolders);
					Assert.Contains("artist", snap.HiddenPlaylistColumnKeys);
					Assert.Equal(310, snap.PlaylistColumnWidths["displayName"]);
					Assert.Equal(105, snap.PlaylistColumnWidths["duration"]);
					Assert.Single(snap.PlaylistSortStack);
					Assert.Equal("duration", snap.PlaylistSortStack[0].ColumnKey);
					Assert.Equal("Descending", snap.PlaylistSortStack[0].Order);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void AssemblyAndManifest_TargetWindows10And11Only()
		{
			var asm = typeof(MainForm).Assembly;
			var targetPlatform = asm.GetCustomAttributes(typeof(TargetPlatformAttribute), false)
				.Cast<TargetPlatformAttribute>()
				.FirstOrDefault();
			var supportedOs = asm.GetCustomAttributes(typeof(SupportedOSPlatformAttribute), false)
				.Cast<SupportedOSPlatformAttribute>()
				.FirstOrDefault();

			Assert.NotNull(targetPlatform);
			Assert.StartsWith("Windows10.", targetPlatform!.PlatformName, StringComparison.OrdinalIgnoreCase);
			Assert.NotNull(supportedOs);
			Assert.StartsWith("Windows10.", supportedOs!.PlatformName, StringComparison.OrdinalIgnoreCase);

			var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
			var manifestPath = Path.Combine(repoRoot, "src", "MediaPlayer", "app.manifest");
			Assert.True(File.Exists(manifestPath), $"Missing {manifestPath}");
			var manifest = File.ReadAllText(manifestPath);
			Assert.Contains("{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}", manifest);
			Assert.DoesNotContain("{35138b9a-5d96-4fbd-8e2d-a2440225f93a}", manifest); // Windows 7
			Assert.DoesNotContain("{4a2f28e3-53b9-4441-ba9c-d69d4a4a6e38}", manifest); // Windows 8
			Assert.DoesNotContain("{1f676c76-80e1-4239-95bb-83d0f6d0da78}", manifest); // Windows 8.1
		}
	}
}
