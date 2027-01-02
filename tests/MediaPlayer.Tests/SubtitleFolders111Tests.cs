using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class SubtitleFolders111Tests
	{
		private static bool WaitUntil(Func<bool> condition, int timeoutMs = 15_000)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				if (condition()) return true;
				Application.DoEvents();
				Thread.Sleep(40);
			}
			return condition();
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_ExtraSubtitleFolder_LoadsClipEnSrtFromConfiguredFolder()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_extra_sub_{Guid.NewGuid():N}");
			var videosDir = Path.Combine(tempDir, "videos");
			var extraSubsDir = Path.Combine(tempDir, "extra_subs");
			var dataNone = Path.Combine(tempDir, "data_none");
			var dataExtra = Path.Combine(tempDir, "data_extra");
			var dataOff = Path.Combine(tempDir, "data_off");
			var clipPath = Path.Combine(videosDir, "clip.mkv");
			Directory.CreateDirectory(videosDir);
			Directory.CreateDirectory(extraSubsDir);
			Directory.CreateDirectory(dataNone);
			Directory.CreateDirectory(dataExtra);
			Directory.CreateDirectory(dataOff);

			try
			{
				var psi = new ProcessStartInfo
				{
					FileName = ffmpegExe,
					UseShellExecute = false,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				foreach (var arg in new[]
				{
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "testsrc=size=160x120:rate=5:duration=6",
					"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
					"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
					"-c:a", "aac", "-shortest",
					clipPath
				})
				{
					psi.ArgumentList.Add(arg);
				}
				using (var proc = Process.Start(psi)!)
				{
					var err = proc.StandardError.ReadToEnd();
					Assert.True(proc.WaitForExit(30_000), "ffmpeg timed out.");
					Assert.True(proc.ExitCode == 0 && File.Exists(clipPath), $"ffmpeg failed: {err}");
				}

				const string srtBody = "1\n00:00:00,000 --> 00:00:05,000\nExtra folder subtitle\n";
				File.WriteAllText(Path.Combine(extraSubsDir, "clip.en.srt"), srtBody);
				File.WriteAllText(Path.Combine(extraSubsDir, "other.en.srt"), srtBody);
				File.WriteAllText(Path.Combine(extraSubsDir, "clip.txt"), "not a subtitle");

				static List<MediaTrackInfo> WaitForTracks(IPlaybackBackend backend, int expectedMin, int timeoutMs = 4_000)
				{
					var dl = Environment.TickCount64 + timeoutMs;
					List<MediaTrackInfo> last = new();
					int stable = 0;
					while (Environment.TickCount64 < dl)
					{
						var cur = backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
						if (cur.Count == last.Count && cur.Count >= expectedMin)
						{
							stable++;
							if (stable >= 10) return cur;
						}
						else
						{
							stable = 0;
							last = cur;
						}
						Application.DoEvents();
						Thread.Sleep(40);
					}
					return backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
				}

				static List<MediaTrackInfo> PlayAndCollectTracks(string dataDir, string clip, string dir, bool expectTracks)
				{
					List<MediaTrackInfo> tracks = new();
					using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
					StaTestHelper.Run(() =>
					{
						using var form = new MainForm();
						form.Show();
						try
						{
							Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
							form.SetPlaylistForTests(new[]
							{
								new VideoFileInfo { FilePath = clip, Filename = "clip.mkv", Directory = dir, DurationMs = 6_000 }
							});
							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
							var backend = form.PlaybackBackendForTests!;
							backend.Volume = 0;
							Assert.True(WaitUntil(() => backend.IsPlaying, 15_000));
							if (expectTracks)
							{
								tracks = WaitForTracks(backend, expectedMin: 1, timeoutMs: 3_500);
								if (tracks.Count > 0)
								{
									Assert.True(backend.SubtitleTrackId >= 0, "Expected LibVLC to select the attached extra-folder subtitle.");
								}
							}
							else
							{
								Thread.Sleep(600);
								Application.DoEvents();
								tracks = backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
							}
						}
						finally
						{
							if (!form.IsDisposed) form.Close();
							Application.DoEvents();
						}
					});
					return tracks;
				}

				// Phase 1: No extra subtitle folder configured -> 0 tracks loaded.
				var noneTracks = PlayAndCollectTracks(dataNone, clipPath, videosDir, expectTracks: false);
				Assert.Empty(noneTracks);

				// Phase 2: Extra subtitle folder configured in settings.json -> clip.en.srt loads.
				using (AppPaths.OverrideDataDirectoryForTests(dataExtra))
				{
					new UserSettings
					{
						AutoLoadSidecarSubtitles = true,
						ExtraSubtitleFolders = new List<string> { extraSubsDir }
					}.Save();
				}
				var extraTracks = PlayAndCollectTracks(dataExtra, clipPath, videosDir, expectTracks: true);
				Assert.Single(extraTracks);

				// Phase 3: AutoLoadSidecarSubtitles disabled -> 0 tracks loaded even with ExtraSubtitleFolders set.
				using (AppPaths.OverrideDataDirectoryForTests(dataOff))
				{
					new UserSettings
					{
						AutoLoadSidecarSubtitles = false,
						ExtraSubtitleFolders = new List<string> { extraSubsDir }
					}.Save();
				}
				var offTracks = PlayAndCollectTracks(dataOff, clipPath, videosDir, expectTracks: false);
				Assert.Empty(offTracks);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task UserSettings_MigratesV1100SettingsFileToV10WithoutLoss_AndSanitizesExtraSubtitleFolders()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_set_v10_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var path = Path.Combine(tempDir, "settings.json");
			try
			{
				// Full v1.10.0 (SettingsVersion = 9) settings file without ExtraSubtitleFolders.
				const string v1100Json = """
				{
				  "SettingsVersion": "9",
				  "Theme": 3,
				  "VolumePercent": 42,
				  "IsMuted": true,
				  "WindowX": 120,
				  "WindowY": 80,
				  "WindowWidth": 1366,
				  "WindowHeight": 768,
				  "WindowState": 0,
				  "SplitterDistance": 420,
				  "PlaylistViewMode": 2,
				  "DisplayMode": 0,
				  "ShuffleMode": 1,
				  "LoopMode": 2,
				  "FaceAnalysisEnabled": true,
				  "FaceAnalysisShowBoxes": false,
				  "FaceAnalysisEstimateAgeGender": true,
				  "FaceAnalysisEstimateRace": true,
				  "FaceAnalysisAutoScanPlaylist": true,
				  "FaceAnalysisLinkAcrossVideos": true,
				  "FaceAnalysisConsentAccepted": true,
				  "LastScannedDirectory": "C:\\Media\\Library",
				  "PlaybackRate": 1.25,
				  "PlayOnAdd": false,
				  "ResumePlayback": false,
				  "AutoLoadSidecarSubtitles": true,
				  "SnapshotDirectory": "C:\\Media\\Snaps",
				  "Picture": {
				    "Brightness": 1.15,
				    "Contrast": 1.05,
				    "Saturation": 0.9,
				    "Gamma": 1.1,
				    "CropPreset": 2,
				    "ZoomToFill": true,
				    "DeinterlaceMode": 4
				  },
				  "Equalizer": {
				    "Enabled": true,
				    "PresetName": "Rock",
				    "PreampDb": 1.5,
				    "BandGainsDb": [1, 2, 3, 0, -1, -2, 0, 1, 2, 3]
				  },
				  "AudioNormalization": 2,
				  "VideoRotation": 2,
				  "ShowExtendedPlaylistColumns": true,
				  "PlaylistFilterFieldIndex": 4,
				  "PlaylistFilterSearch": "codec:h264",
				  "PlaylistColumnOrderKeys": ["duration", "displayName"],
				  "HiddenPlaylistColumnKeys": ["comment"],
				  "PlaylistColumnWidths": { "displayName": 280, "duration": 95 },
				  "PlaylistSortStack": [{ "ColumnKey": "duration", "Order": "Descending" }]
				}
				""";
				File.WriteAllText(path, v1100Json);

				var loaded = UserSettings.LoadFromPath(path);
				Assert.Equal("11", loaded.SettingsVersion);
				Assert.Equal(UITheme.Retro, loaded.Theme);
				Assert.Equal(42, loaded.VolumePercent);
				Assert.True(loaded.IsMuted);
				Assert.Equal(120, loaded.WindowX);
				Assert.Equal(80, loaded.WindowY);
				Assert.Equal(1366, loaded.WindowWidth);
				Assert.Equal(768, loaded.WindowHeight);
				Assert.Equal(420, loaded.SplitterDistance);
				Assert.Equal(PlaylistViewMode.Thumbnails, loaded.PlaylistViewMode);
				Assert.Equal(VideoDisplayMode.Native, loaded.DisplayMode);
				Assert.Equal(ShuffleMode.All, loaded.ShuffleMode);
				Assert.Equal(LoopMode.All, loaded.LoopMode);
				Assert.True(loaded.FaceAnalysisEnabled);
				Assert.False(loaded.FaceAnalysisShowBoxes);
				Assert.True(loaded.FaceAnalysisEstimateAgeGender);
				Assert.True(loaded.FaceAnalysisEstimateRace);
				Assert.True(loaded.FaceAnalysisAutoScanPlaylist);
				Assert.True(loaded.FaceAnalysisLinkAcrossVideos);
				Assert.True(loaded.FaceAnalysisConsentAccepted);
				Assert.Equal(@"C:\Media\Library", loaded.LastScannedDirectory);
				Assert.Equal(1.25f, loaded.PlaybackRate, precision: 3);
				Assert.False(loaded.PlayOnAdd);
				Assert.False(loaded.ResumePlayback);
				Assert.True(loaded.AutoLoadSidecarSubtitles);
				Assert.Equal(@"C:\Media\Snaps", loaded.SnapshotDirectory);
				Assert.Equal(VideoCropPreset.Ratio4x3, loaded.Picture.CropPreset);
				Assert.True(loaded.Picture.ZoomToFill);
				Assert.Equal(VideoDeinterlaceMode.Yadif, loaded.Picture.DeinterlaceMode);
				Assert.True(loaded.Equalizer.Enabled);
				Assert.Equal("Rock", loaded.Equalizer.PresetName);
				Assert.Equal(AudioNormalizationMode.Loudness, loaded.AudioNormalization);
				Assert.Equal(VideoRotation.Rotate180, loaded.VideoRotation);
				Assert.True(loaded.ShowExtendedPlaylistColumns);
				Assert.Equal(4, loaded.PlaylistFilterFieldIndex);
				Assert.Equal("codec:h264", loaded.PlaylistFilterSearch);
				Assert.Equal(new[] { "duration", "displayName" }, loaded.PlaylistColumnOrderKeys);
				Assert.Equal(new[] { "comment" }, loaded.HiddenPlaylistColumnKeys);
				Assert.Equal(280, loaded.PlaylistColumnWidths["displayName"]);
				Assert.Equal(95, loaded.PlaylistColumnWidths["duration"]);
				Assert.Single(loaded.PlaylistSortStack);
				Assert.Equal("duration", loaded.PlaylistSortStack[0].ColumnKey);
				Assert.Equal("Descending", loaded.PlaylistSortStack[0].Order);
				Assert.Empty(loaded.ExtraSubtitleFolders);

				// Sanitization edge cases
				Assert.Empty(UserSettings.SanitizeExtraSubtitleFolders(null));
				var sanitized = UserSettings.SanitizeExtraSubtitleFolders(new[]
				{
					"",
					"   ",
					@"\\server\share\subs",
					@"\\?\C:\subs",
					@"\\.\C:\subs",
					@"subs\relative",
					@"C:\Subs\One\",
					@"c:\subs\one",
					@"C:\",
					@"C:\Subs\Two"
				});
				Assert.Equal(new[] { @"C:\Subs\One", @"C:\", @"C:\Subs\Two" }, sanitized);

				// Save/reload round-trip preserves sanitized ExtraSubtitleFolders
				loaded.ExtraSubtitleFolders = sanitized;
				var rtPath = Path.Combine(tempDir, "settings_rt.json");
				await loaded.SaveToPathAsync(rtPath);
				var reloaded = UserSettings.LoadFromPath(rtPath);
				Assert.Equal("11", reloaded.SettingsVersion);
				Assert.Equal(new[] { @"C:\Subs\One", @"C:\", @"C:\Subs\Two" }, reloaded.ExtraSubtitleFolders);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void SubtitleFileDiscovery_ExtraFolders_RespectsPriorityDeduplicatesRejectsUncAndSkipsMissing()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_sub_disc_{Guid.NewGuid():N}");
			var videoDir = Path.Combine(tempDir, "videos");
			var subsDir = Path.Combine(videoDir, "Subs");
			var extra1 = Path.Combine(tempDir, "extra1");
			var extra2 = Path.Combine(tempDir, "extra2");
			var missingDir = Path.Combine(tempDir, "does_not_exist");
			var videoPath = Path.Combine(videoDir, "movie.mkv");
			Directory.CreateDirectory(subsDir);
			Directory.CreateDirectory(extra1);
			Directory.CreateDirectory(extra2);

			try
			{
				File.WriteAllBytes(videoPath, Array.Empty<byte>());
				var directSrt = Path.Combine(videoDir, "movie.srt");
				var subsSrt = Path.Combine(subsDir, "movie.en.srt");
				var extra1Srt = Path.Combine(extra1, "movie.fr.srt");
				var extra2Srt = Path.Combine(extra2, "movie.de.srt");
				File.WriteAllText(directSrt, "1\n00:00:00,000 --> 00:00:01,000\nDirect\n");
				File.WriteAllText(subsSrt, "1\n00:00:00,000 --> 00:00:01,000\nSubs\n");
				File.WriteAllText(extra1Srt, "1\n00:00:00,000 --> 00:00:01,000\nExtra1\n");
				File.WriteAllText(extra2Srt, "1\n00:00:00,000 --> 00:00:01,000\nExtra2\n");
				File.WriteAllText(Path.Combine(extra1, "movie.txt"), "ignore");
				File.WriteAllText(Path.Combine(extra1, "unrelated.srt"), "ignore");

				var results = SubtitleFileDiscovery.FindMatchingSidecars(
					videoPath,
					new[] { videoDir, subsDir, @"\\server\share\subs", missingDir, extra1, extra1 + "\\", extra2 });

				Assert.Equal(new[] { directSrt, subsSrt, extra1Srt, extra2Srt }, results);
				Assert.Equal(directSrt, SubtitleFileDiscovery.FindMatchingSidecar(videoPath, new[] { extra1 }));

				// When video dir and Subs have nothing, extra1 matches first
				File.Delete(directSrt);
				File.Delete(subsSrt);
				Assert.Equal(extra1Srt, SubtitleFileDiscovery.FindMatchingSidecar(videoPath, new[] { extra1, extra2 }));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void SubtitleFoldersForm_ControlsAccessibilityContrastAndMainFormMenu_WorkCleanly()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_sub_form_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					foreach (UITheme theme in Enum.GetValues(typeof(UITheme)))
					{
						var colors = ThemeManager.GetThemeColors(theme);
						using var form = new SubtitleFoldersForm(new[] { tempDir }, colors);
						_ = form.Handle;
						Assert.False(string.IsNullOrWhiteSpace(form.AccessibleName));
						Assert.Equal(new[] { tempDir }, form.Folders);
						foreach (Control ctrl in new Control[]
						{
							form.FoldersListForTests,
							form.AddButtonForTests,
							form.RemoveButtonForTests,
							form.OkButtonForTests,
							form.CancelButtonForTests
						})
						{
							Assert.False(string.IsNullOrWhiteSpace(ctrl.AccessibleName));
							Assert.True(ctrl.TabStop);
							double ratio = ThemeManager.ContrastRatio(ctrl.ForeColor, ctrl.BackColor);
							Assert.True(ratio >= 4.5, $"Theme {theme} control '{ctrl.AccessibleName}' contrast {ratio:F2}:1 < 4.5:1");
						}
					}

					var hc = ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, ThemeManager.GetCurrentSystemColors());
					using (var dialog = new SubtitleFoldersForm(Array.Empty<string>(), hc))
					{
						Assert.True(dialog.ActiveThemeForTests.IsHighContrast);
						Assert.False(dialog.RemoveButtonForTests.Enabled);
						Assert.False(dialog.TryAddFolderForTests(@"\\server\share\subs"));
						Assert.Contains("local folders", dialog.StatusLabelForTests.Text, StringComparison.OrdinalIgnoreCase);
						Assert.True(dialog.TryAddFolderForTests(tempDir));
						Assert.True(dialog.RemoveButtonForTests.Enabled);
						Assert.False(dialog.TryAddFolderForTests(tempDir + "\\"));
						Assert.Contains("already", dialog.StatusLabelForTests.Text, StringComparison.OrdinalIgnoreCase);
						Assert.True(dialog.RemoveSelectedForTests());
						Assert.Empty(dialog.Folders);
					}

					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var main = new MainForm();
					main.InitializeForTestsWithBackend(backend);
					main.SetExtraSubtitleFoldersForTests(new[] { tempDir });
					Assert.Equal(new[] { tempDir }, main.ExtraSubtitleFoldersForTests);
					var snap = main.BuildUserSettingsSnapshotForTests();
					Assert.Equal("11", snap.SettingsVersion);
					Assert.Equal(new[] { tempDir }, snap.ExtraSubtitleFolders);

					main.PopulateSubtitleTrackMenuForTests();
					var playbackMenu = main.MainMenuStrip!.Items.OfType<ToolStripMenuItem>().Single(m => m.Text == "&Playback");
					var subtitlesMenu = playbackMenu.DropDownItems.OfType<ToolStripMenuItem>().Single(m => m.Text == "Subtitles");
					Assert.Contains(subtitlesMenu.DropDownItems.OfType<ToolStripMenuItem>(), i => i.Text == "Extra Subtitle Folders...");
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}
	}
}
