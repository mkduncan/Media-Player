using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaybackAndMediaStateTests
	{
		private static VideoFileInfo MakeVideo(string name, long durationMs = 60_000) => new()
		{
			FilePath = $@"C:\videos\{name}",
			Filename = name,
			Directory = @"C:\videos",
			Extension = ".mp4",
			DurationMs = durationMs
		};

		[Fact]
		public void MainForm_TrackMenus_HandleNoMediaEmptyTracksDisableSynthesisAndSelection()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_track_menus_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { HasMedia = false };
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);

					// 1. No active media shows disabled placeholder items.
					form.PopulateSubtitleTrackMenuForTests();
					form.PopulateAudioTrackMenuForTests();
					Assert.Equal("(No active media)", form.SubtitleTrackMenuForTests.DropDownItems[0].Text);
					Assert.False(form.SubtitleTrackMenuForTests.DropDownItems[0].Enabled);
					Assert.Equal("(No active media)", form.AudioTrackMenuForTests.DropDownItems[0].Text);

					// 2. Empty track lists report none available.
					backend.HasMedia = true;
					backend.SubtitleTracks.Clear();
					backend.AudioTracks.Clear();
					form.PopulateSubtitleTrackMenuForTests();
					form.PopulateAudioTrackMenuForTests();
					Assert.Equal("(No subtitle tracks)", form.SubtitleTrackMenuForTests.DropDownItems[0].Text);
					Assert.Equal("(No audio tracks)", form.AudioTrackMenuForTests.DropDownItems[0].Text);

					// 3. Subtitle list without negative ID synthesizes "Disable" entry; selecting updates backend + status.
					backend.SubtitleTracks.Add(new MediaTrackInfo(7, "French"));
					backend.SubtitleTrackId = 7;
					backend.AudioTracks.Add(new MediaTrackInfo(3, "Japanese 5.1"));
					backend.AudioTrackId = 3;

					form.PopulateSubtitleTrackMenuForTests();
					form.PopulateAudioTrackMenuForTests();
					Assert.Equal(7, form.SubtitleTrackMenuForTests.DropDownItems.Count);
					Assert.Equal("Disable", form.SubtitleTrackMenuForTests.DropDownItems[0].Text);
					Assert.Equal("Extra Subtitle Folders...", form.SubtitleTrackMenuForTests.DropDownItems[5].Text);
					Assert.Equal("Preferred Subtitle Language", form.SubtitleTrackMenuForTests.DropDownItems[6].Text);
					Assert.True(((ToolStripMenuItem)form.SubtitleTrackMenuForTests.DropDownItems[1]).Checked);

					((ToolStripMenuItem)form.SubtitleTrackMenuForTests.DropDownItems[0]).PerformClick();
					Assert.Equal(-1, backend.SubtitleTrackId);
					Assert.Equal("Subtitles: Off", form.StatusLabelForTests.Text);

					((ToolStripMenuItem)form.AudioTrackMenuForTests.DropDownItems[0]).PerformClick();
					Assert.Equal(3, backend.AudioTrackId);
					Assert.Equal("Audio track selected (#3)", form.StatusLabelForTests.Text);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_ShuffleLoopDisplayModesAndFullscreen_CycleApplyScalingAndRestoreChrome()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_modes_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SetPlaylistForTests(new[] { MakeVideo("a.mp4"), MakeVideo("b.mp4"), MakeVideo("c.mp4") });

					// Cycle shuffle: None -> All -> Random -> None.
					form.CycleShuffleModeForTests();
					Assert.Equal("Shuffle: Shuffle all", form.StatusLabelForTests.Text);
					form.CycleShuffleModeForTests();
					Assert.Equal("Shuffle: Random", form.StatusLabelForTests.Text);
					form.CycleShuffleModeForTests();
					Assert.Equal("Shuffle: Off", form.StatusLabelForTests.Text);

					// Cycle loop: None -> All -> One -> None.
					form.CycleLoopModeForTests();
					Assert.Equal("Repeat: Repeat all", form.StatusLabelForTests.Text);
					form.CycleLoopModeForTests();
					Assert.Equal("Repeat: Repeat one", form.StatusLabelForTests.Text);
					form.CycleLoopModeForTests();
					Assert.Equal("Repeat: Off", form.StatusLabelForTests.Text);

					// Display modes: Stretch, Native, FitFrame, and Fullscreen toggle/exit.
					form.Size = new Size(1000, 700);
					form.SetDisplayModeForTests(VideoDisplayMode.Stretch);
					Assert.Equal("Stretch to fill", form.StatusLabelForTests.Text);
					Assert.False(string.IsNullOrEmpty(backend.AspectRatio));

					form.SetDisplayModeForTests(VideoDisplayMode.Native);
					Assert.Equal("Original size", form.StatusLabelForTests.Text);
					Assert.Equal(1f, backend.Scale);

					form.SetDisplayModeForTests(VideoDisplayMode.FitFrame);
					Assert.Equal("Fit to window", form.StatusLabelForTests.Text);
					Assert.Equal(0f, backend.Scale);

					form.Show();
					Application.DoEvents();
					Assert.True(form.MainMenuStrip!.Visible);
					Assert.True(form.StatusStripForTests.Visible);

					form.SetDisplayModeForTests(VideoDisplayMode.Fullscreen);
					Assert.True(form.IsFullscreenForTests);
					Assert.False(form.MainMenuStrip!.Visible);
					Assert.False(form.StatusStripForTests.Visible);

					// Escape exits fullscreen and restores menu bar + status strip.
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Escape));
					Assert.False(form.IsFullscreenForTests);
					Assert.True(form.MainMenuStrip!.Visible);
					Assert.True(form.StatusStripForTests.Visible);
					form.Close();
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_KeyboardShortcuts_ExercisePlaybackSeekVolumeMuteSpeedFullscreenAndDeferral()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_keys_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 120_000, Time = 20_000, IsSeekable = true };
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.SetPlaylistForTests(new[] { MakeVideo("one.mp4"), MakeVideo("two.mp4") });

					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(backend.IsPlaying);

					// Ctrl+F focuses filter and handles key.
					var ctrlF = new KeyEventArgs(Keys.Control | Keys.F);
					form.InvokeKeyDownForTests(ctrlF);
					Assert.True(ctrlF.Handled);
					Assert.True(ctrlF.SuppressKeyPress);

					// Move focus off search editor back to form, then test Mute, Speed brackets, Seek +/-5s and +/-30s, Volume.
					form.PlaylistViewForTests.Focus();

					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.M));
					Assert.True(form.IsMutedForTests);
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.M));
					Assert.False(form.IsMutedForTests);

					// Alt+M is not M, also when Alt is up again before the player gets to it. F10 comes the same way, without Alt.
					const int keyDown = 0x0100, sysKeyDown = 0x0104, altIsDown = 1 << 29;
					foreach (var (message, lParam, isPlainKey) in new[]
					{
						(sysKeyDown, altIsDown | 1, false), (keyDown, 1, true), (sysKeyDown, 1, true), (keyDown, altIsDown | 1, true),
					})
					{
						var before = form.IsMutedForTests;
						form.SimulateProcessCmdKeyForTests(Keys.M, Message.Create(IntPtr.Zero, message, (IntPtr)Keys.M, (IntPtr)lParam));
						var m = new KeyEventArgs(Keys.M);
						form.InvokeKeyDownForTests(m);
						Assert.Equal(isPlainKey, m.Handled);
						Assert.Equal(isPlainKey, form.IsMutedForTests != before);
					}
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.M));
					Assert.False(form.IsMutedForTests);

					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemCloseBrackets));
					Assert.True(form.PlaybackRateForTests > 1.0f);
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemOpenBrackets));
					Assert.Equal(1.0f, form.PlaybackRateForTests, precision: 2);

					// Right / Shift+Right / Left / Shift+Left relative seek shortcuts.
					var initialTime = backend.Time;
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Shift | Keys.Right));
					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(0)); // Wait for semaphore queue drain.
					Assert.Equal(initialTime + 30_000, backend.Time);

					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Shift | Keys.Left));
					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(0));
					Assert.Equal(initialTime, backend.Time);

					// Unknown key is not handled; Alt key defers to menu mnemonics.
					var altF = new KeyEventArgs(Keys.Alt | Keys.F);
					form.InvokeKeyDownForTests(altF);
					Assert.False(altF.Handled);

					var randomKey = new KeyEventArgs(Keys.Y);
					form.InvokeKeyDownForTests(randomKey);
					Assert.False(randomKey.Handled);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_SeekAndVolumeMouseDragAndMute_UpdateBackendStateAndPreserveVolumeBeforeMute()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_drag_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 100_000, HasMedia = true, IsSeekable = true };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					int seekWidth = Math.Max(form.SeekBarForTests.Width, 1);
					form.TriggerSeekDragForTests(downX: seekWidth / 10, moveX: seekWidth / 2, upX: (seekWidth * 3) / 4);
					Assert.NotEmpty(backend.PositionWrites);
					Assert.InRange(backend.Position, 0.70f, 0.80f);

					int volWidth = Math.Max(form.VolumeBarForTests.Width, 1);
					int click60 = (int)Math.Round(volWidth * 0.60);
					form.TriggerVolumeDragAndClickForTests(downX: volWidth / 4, moveX: volWidth / 2, upX: (volWidth * 7) / 10, clickX: click60);
					int expectedVol = form.VolumeForTests;
					Assert.InRange(expectedVol, 58, 62);
					Assert.Equal(expectedVol, backend.Volume);

					// Muting zeroes backend volume while restoring slider value on unmute.
					form.ToggleMuteForTests();
					Assert.True(form.IsMutedForTests);
					Assert.Equal(0, backend.Volume);
					Assert.Equal("Muted", form.StatusLabelForTests.Text);

					form.ToggleMuteForTests();
					Assert.False(form.IsMutedForTests);
					Assert.Equal(expectedVol, backend.Volume);
					Assert.Equal("Unmuted", form.StatusLabelForTests.Text);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_ConsecutivePlaybackErrors_SkipSingleFailureThenStopAtRetryLimit()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_pb_err_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 50_000 };
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);

					var clips = new[] { MakeVideo("bad1.mp4"), MakeVideo("bad2.mp4"), MakeVideo("bad3.mp4") };
					form.SetPlaylistForTests(clips);

					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.Equal(0, form.CurrentPlaylistIndexForTests);

					// First error skips to next clip.
					StaTestHelper.WaitPumping(form.TriggerEncounteredErrorForTestsAsync());
					Assert.Equal(1, form.CurrentPlaylistIndexForTests);

					// Hitting error cap (Min(count, MaxPlaybackRetries) == 3) stops playback instead of looping forever.
					StaTestHelper.WaitPumping(form.TriggerEncounteredErrorForTestsAsync());
					StaTestHelper.WaitPumping(form.TriggerEncounteredErrorForTestsAsync());
					Application.DoEvents();
					Assert.False(backend.IsPlaying);
					Assert.Contains("Couldn't play", form.StatusLabelForTests.Text ?? string.Empty, StringComparison.Ordinal);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_ColumnHeaderContextMenu_SortsHidesProtectsLastColumnAndClearsSortStack()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_col_ctx_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					using var menu0 = form.BuildColumnHeaderContextMenuForTests(0);
					Assert.NotNull(menu0);
					var sortAsc = menu0!.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Sort Ascending");
					var sortDesc = menu0.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Sort Descending");
					var hideCol = menu0.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Hide This Column");
					Assert.True(hideCol.Enabled);
					var sortBySub = menu0.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Sort By");

					sortAsc.PerformClick();
					Assert.Equal("displayName", form.PrimarySortColumnKeyForTests);
					sortDesc.PerformClick();
					Assert.Equal("displayName", form.PrimarySortColumnKeyForTests);

					var clearLevels = sortBySub.DropDownItems.OfType<ToolStripMenuItem>().Single(i => i.Text == "Clear All Sort Levels");
					clearLevels.PerformClick();
					Assert.Null(form.PrimarySortColumnKeyForTests);

					var setLevel2 = sortBySub.DropDownItems.OfType<ToolStripMenuItem>().Single(i => i.Text == "Set as Sort #2 (Descending)");
					setLevel2.PerformClick();

					// Hiding columns stops right before hiding the last visible column.
					while (form.PlaylistViewForTests.Columns.Count > 1)
					{
						using var m = form.BuildColumnHeaderContextMenuForTests(0);
						var hide = m!.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Hide This Column");
						Assert.True(hide.Enabled);
						hide.PerformClick();
					}
					using var lastMenu = form.BuildColumnHeaderContextMenuForTests(0);
					var disabledHide = lastMenu!.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Hide This Column");
					Assert.False(disabledHide.Enabled);
					Assert.Single(form.PlaylistViewForTests.Columns);

					// Switching away from Details view suppresses header menu cleanly.
					form.SetPlaylistViewModeForTests(PlaylistViewMode.Thumbnails);
					Assert.Null(form.BuildColumnHeaderContextMenuForTests(0));
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_Thumbnails_ViewModesLruEvictionProtectsVisibleAndDiscardsCorruptThumbnails()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_thumbs_lru_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					var visibleProtectedPath = @"C:\videos\pinned_visible.mp4";
					var offscreenFiles = Enumerable.Range(0, Constants.MaxThumbnailCacheEntries + 5)
						.Select(i => MakeVideo(i == 0 ? "pinned_visible.mp4" : $"clip_{i:D3}.mp4"))
						.ToList();

					form.SetPlaylistViewItemsForThumbnailTests(offscreenFiles);
					form.VisibleThumbnailPathsOverrideForTests = () => new[] { visibleProtectedPath };
					var visiblePaths = form.GetVisibleThumbnailPathsForTests();
					Assert.Single(visiblePaths);
					Assert.Equal(visibleProtectedPath, visiblePaths[0]);

					var protectedSet = new HashSet<string>(visiblePaths, StringComparer.OrdinalIgnoreCase);
					foreach (var file in offscreenFiles)
					{
						var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
						form.AddThumbnailToLruCacheForTests(file.FilePath, bmp, protectedSet);
					}

					// LRU cap is enforced while the visible item remains protected (never evicted to "default").
					Assert.Equal(Constants.MaxThumbnailCacheEntries, form.LoadedThumbnailCountForTests);
					Assert.Equal(visibleProtectedPath, form.GetThumbnailImageKeyForTests(visibleProtectedPath));

					// Clearing thumbnail cache disposes loaded thumbnails cleanly and resets placeholders.
					form.ClearThumbnailCacheForTests();
					Assert.Equal(0, form.LoadedThumbnailCountForTests);
					form.ApplyPlaceholderToAllThumbnailItemsForTests();
					Assert.Equal("default", form.GetThumbnailImageKeyForTests(visibleProtectedPath));

					// Unreadable corrupt PNG on disk is deleted cleanly by LoadThumbnailBitmapForTests.
					var badPng = Path.Combine(tempDir, "corrupt_thumb.png");
					File.WriteAllBytes(badPng, new byte[] { 1, 2, 3, 4 });
					Assert.Null(MainForm.LoadThumbnailBitmapForTests(badPng));
					Assert.False(File.Exists(badPng));

					// Switching across Thumbnails -> Hidden -> Details toggles UI view cleanly.
					form.SetPlaylistViewModeForTests(PlaylistViewMode.Hidden);
					form.SetPlaylistViewModeForTests(PlaylistViewMode.Details);
					Assert.Equal(View.Details, form.PlaylistViewForTests.View);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_SettingsMigrationAndClamping_HandlesNonFiniteRatesOffScreenWindowAndConsentSuspension()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_settings_mig_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					// Upgraded/corrupt settings: non-finite playback rate, Fullscreen saved, off-screen window,
					// and FaceAnalysisEnabled=true without FaceAnalysisConsentAccepted must suspend face flags (D-7).
					var settings = new UserSettings
					{
						SettingsVersion = "99",
						PlaybackRate = float.NaN,
						DisplayMode = VideoDisplayMode.Fullscreen,
						WindowX = -99_000,
						WindowY = -99_000,
						WindowWidth = 1200,
						WindowHeight = 800,
						VolumePercent = 45,
						IsMuted = true,
						FaceAnalysisConsentAccepted = false,
						FaceAnalysisEnabled = true,
						FaceAnalysisEstimateAgeGender = true,
						FaceAnalysisEstimateRace = true,
						FaceAnalysisAutoScanPlaylist = true
					};

					form.ApplyUserSettingsForTests(settings);

					Assert.Equal(1.0f, form.PlaybackRateForTests);
					Assert.False(form.FaceAnalysisEnabledForTests);
					Assert.False(form.FaceConsentAccepted);
					Assert.False(form.IsFullscreenForTests);
					Assert.True(form.IsMutedForTests);
					Assert.Equal(0, backend.Volume);

					// Higher SettingsVersion is preserved instead of downgraded back to 4 (D-20).
					var snap = form.BuildUserSettingsSnapshotForTests();
					Assert.Equal("99", snap.SettingsVersion);
					Assert.Equal(45, snap.VolumePercent);
					Assert.True(snap.IsMuted);
					Assert.False(snap.FaceAnalysisEnabled);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}
	}
}
