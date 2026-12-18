using System;
using System.Collections.Generic;
using System.Diagnostics;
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
	public sealed class ChapterAndResumeIntegrationTests
	{
		private static void GenerateThreeChapterClip(string ffmpegExe, string outputPath, string metadataPath)
		{
			File.WriteAllText(metadataPath,
				";FFMETADATA1\n" +
				"[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=8000\ntitle=Intro\n" +
				"[CHAPTER]\nTIMEBASE=1/1000\nSTART=8000\nEND=16000\ntitle=Middle\n" +
				"[CHAPTER]\nTIMEBASE=1/1000\nSTART=16000\nEND=24000\ntitle=Finale\n");

			var psi = new ProcessStartInfo
			{
				FileName = ffmpegExe,
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			foreach (var arg in new[]
			{
				"-y",
				"-f", "lavfi", "-i", "testsrc=size=160x120:rate=5:duration=24",
				"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
				"-f", "ffmetadata", "-i", metadataPath,
				"-map", "0:v", "-map", "1:a", "-map_metadata", "2",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
				"-g", "5", "-keyint_min", "5",
				"-c:a", "aac", "-shortest",
				outputPath
			})
			{
				psi.ArgumentList.Add(arg);
			}

			using var proc = Process.Start(psi)!;
			string stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), "ffmpeg sample clip generation timed out.");
			Assert.True(proc.ExitCode == 0 && File.Exists(outputPath), $"ffmpeg failed ({proc.ExitCode}): {stderr}");
		}

		private static double MeanLuma(string pngPath)
		{
			using var fs = new FileStream(pngPath, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var bmp = new System.Drawing.Bitmap(fs);
			long sum = 0;
			int count = 0;
			for (int y = 0; y < bmp.Height; y += 2)
			{
				for (int x = 0; x < bmp.Width; x += 2)
				{
					var c = bmp.GetPixel(x, y);
					sum += (c.R + c.G + c.B) / 3;
					count++;
				}
			}
			return count > 0 ? (double)sum / count : 0.0;
		}

		private static bool WaitUntil(Func<bool> condition, int timeoutMs = 15_000)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				if (condition()) return true;
				Application.DoEvents();
				Thread.Sleep(50);
			}
			return condition();
		}

		[Fact]
		public void LibVlcPlayback_ThreeChapterFfmpegClip_EnumeratesChaptersJumpsResumesAndAppliesEffects()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH for 3-chapter playback verification.");

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_chap_int_{Guid.NewGuid():N}");
			var clipPath = Path.Combine(tempDir, "three_chapters.mkv");
			var metaPath = Path.Combine(tempDir, "chapters.meta");
			Directory.CreateDirectory(tempDir);

			try
			{
				GenerateThreeChapterClip(ffmpegExe!, clipPath, metaPath);

				using var dataScope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					// Session 1: verify 3 chapters discovered, menu visible, chapter jumps work, and picture/EQ apply cleanly
					using (var form = new MainForm())
					{
						form.Show();
						try
						{
							Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000), "MainForm did not become ready.");
							form.SetPlaylistForTests(new[]
							{
								new VideoFileInfo
								{
									FilePath = clipPath,
									Filename = Path.GetFileName(clipPath),
									Directory = tempDir,
									DurationMs = 24_000
								}
							});

							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
							var backend = form.PlaybackBackendForTests;
							Assert.NotNull(backend);
							backend!.Volume = 0;

							Assert.True(WaitUntil(() => backend.HasMedia && backend.IsPlaying && backend.ChapterCount == 3, 15_000),
								$"Expected 3 chapters on playing clip, found {backend.ChapterCount}.");

							var chapters = backend.GetChapters();
							Assert.Equal(3, chapters.Count);
							Assert.Equal("Intro", chapters[0].Name);
							Assert.Equal("Middle", chapters[1].Name);
							Assert.Equal("Finale", chapters[2].Name);

							form.RefreshChaptersMenuForTests();
							Assert.True(form.ChaptersMenuForTests.Available);
							Assert.Contains(form.ChaptersMenuForTests.DropDownItems.Cast<ToolStripItem>(), i => i.Text?.Contains("Middle", StringComparison.Ordinal) == true);

							// Jump Next: 0 -> 1 ("Middle", >= 7.5s)
							StaTestHelper.WaitPumping(form.NextChapterForTestsAsync());
							Assert.True(WaitUntil(() => backend.Chapter == 1 && backend.Time >= 7_000, 10_000),
								$"Expected jump to Chapter 1 (>=7000ms), got ch={backend.Chapter} t={backend.Time}.");

							// Jump Next: 1 -> 2 ("Finale", >= 15s)
							StaTestHelper.WaitPumping(form.NextChapterForTestsAsync());
							Assert.True(WaitUntil(() => backend.Chapter == 2 && backend.Time >= 15_000, 10_000),
								$"Expected jump to Chapter 2 (>=15000ms), got ch={backend.Chapter} t={backend.Time}.");

							// Jump Previous: 2 -> 1
							StaTestHelper.WaitPumping(form.PreviousChapterForTestsAsync());
							Assert.True(WaitUntil(() => backend.Chapter == 1 && backend.Time < 15_500, 10_000),
								$"Expected return to Chapter 1 (<15500ms), got ch={backend.Chapter} t={backend.Time}.");

							// Wait for LibVLC video output dimensions before reading/writing adjust filter options.
							Assert.True(WaitUntil(() => backend.TryGetVideoSize(out uint vw, out uint vh) && vw > 0 && vh > 0, 10_000),
								"Expected LibVLC video output size to become available during playback.");

							// Picture adjustments and crop presets reach live LibVLC and Reset restores defaults
							var libVlcBackend = Assert.IsType<LibVlcPlaybackBackend>(backend);
							var nativePlayer = backend.NativePlayer;
							Assert.NotNull(nativePlayer);

							using (var dlg = form.CreatePictureAndSoundDialogForTests())
							{
								dlg.Show();
								try
								{
									dlg.BrightnessBarForTests.Value = 125; // 1.25
									dlg.ContrastBarForTests.Value = 115;   // 1.15
									dlg.SaturationBarForTests.Value = 140; // 1.40
									dlg.GammaBarForTests.Value = 120;      // 1.20
									Application.DoEvents();

									Assert.True(libVlcBackend.IsPictureAdjustEnabledForTests);
									// Note: LibVLC 3.0.x libvlc_video_get_adjust_int(Enable) checks "sub-source" instead of "video-filter" (upstream bug),
									// so verify all four float options directly via libvlc_video_get_adjust_float on the live media player.
									Assert.True(WaitUntil(() =>
										libVlcBackend.TryReadPictureAdjustments(out float br, out float co, out float sa, out float ga) &&
										MathF.Abs(br - 1.25f) <= 0.02f &&
										MathF.Abs(co - 1.15f) <= 0.02f &&
										MathF.Abs(sa - 1.40f) <= 0.02f &&
										MathF.Abs(ga - 1.20f) <= 0.02f, 5_000),
										$"Expected LibVLC adjust floats (1.25, 1.15, 1.40, 1.20), got B={nativePlayer!.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Brightness):F2}, C={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Contrast):F2}, S={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Saturation):F2}, G={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Gamma):F2}.");

									// Exercise every crop preset and confirm live LibVLC reports the set CropGeometry
									for (int ci = 0; ci < VideoCropPresets.All.Count; ci++)
									{
										var preset = VideoCropPresets.All[ci];
										var expectedGeom = VideoCropPresets.ToVlcGeometry(preset);
										dlg.CropPresetComboForTests.SelectedIndex = ci;
										Application.DoEvents();
										Assert.True(WaitUntil(() => string.Equals(nativePlayer!.CropGeometry, expectedGeom, StringComparison.Ordinal), 5_000),
											$"Expected LibVLC CropGeometry '{expectedGeom ?? "<null>"}' for preset {preset}, got '{nativePlayer!.CropGeometry ?? "<null>"}'.");
									}

									// Verify Reset disables the LibVLC adjust filter visually on a fixed Crop=None frame
									// (without writing dummy 1.0f floats before SetAdjustInt(Enable, 0)).
									var snapDir = Path.Combine(tempDir, "snaps");
									Directory.CreateDirectory(snapDir);
									form.SnapshotDirectoryForTests = snapDir;
									dlg.CropPresetComboForTests.SelectedIndex = 0; // None so snapshot framing is unchanged across Reset
									Application.DoEvents();
									Assert.True(WaitUntil(() => nativePlayer!.CropGeometry == null, 5_000));

									double darkLuma = 255.0;
									dlg.BrightnessBarForTests.Value = 20; // 0.20 (very dark)
									Application.DoEvents();
									Assert.True(WaitUntil(() =>
									{
										var p = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
										if (string.IsNullOrWhiteSpace(p)) return false;
										darkLuma = MeanLuma(p);
										return darkLuma < 60.0;
									}, 5_000), $"Expected Brightness=0.20 snapshot luma < 60, got {darkLuma:F1}.");

									// Restore crop preset before clicking Reset so Reset clears both crop and adjust filter together.
									dlg.CropPresetComboForTests.SelectedIndex = 1; // 16:9
									Application.DoEvents();
									Assert.True(WaitUntil(() => nativePlayer!.CropGeometry == "16:9", 5_000));

									dlg.ResetButtonForTests.PerformClick();
									Application.DoEvents();

									Assert.True(WaitUntil(() => nativePlayer!.CropGeometry == null, 5_000),
										$"Expected Reset to clear LibVLC CropGeometry, got '{nativePlayer!.CropGeometry ?? "<null>"}'.");

									double resetLuma = 0.0;
									Assert.True(WaitUntil(() =>
									{
										var p = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
										if (string.IsNullOrWhiteSpace(p)) return false;
										resetLuma = MeanLuma(p);
										return resetLuma > darkLuma + 40.0;
									}, 5_000), $"Expected post-Reset snapshot luma to recover above dark ({darkLuma:F1} + 40), got {resetLuma:F1}.");
									Assert.False(libVlcBackend.IsPictureAdjustEnabledForTests);
									Assert.True(dlg.CurrentPicture.IsDefault);
									Assert.True(form.PictureAdjustmentsForTests.IsDefault);
									Assert.Equal(100, dlg.BrightnessBarForTests.Value);
									Assert.Equal(100, dlg.ContrastBarForTests.Value);
									Assert.Equal(100, dlg.SaturationBarForTests.Value);
									Assert.Equal(100, dlg.GammaBarForTests.Value);
									Assert.Equal(0, dlg.CropPresetComboForTests.SelectedIndex);
									Assert.False(dlg.ZoomToFillCheckBoxForTests.Checked);

									// Re-enabling adjust with Brightness=1.10 must write 1.00 for contrast/saturation/gamma (no stale 1.15/1.40/1.20).
									dlg.BrightnessBarForTests.Value = 110;
									Application.DoEvents();
									Assert.True(WaitUntil(() =>
										libVlcBackend.TryReadPictureAdjustments(out float br, out float co, out float sa, out float ga) &&
										MathF.Abs(br - 1.10f) <= 0.02f &&
										MathF.Abs(co - 1.00f) <= 0.02f &&
										MathF.Abs(sa - 1.00f) <= 0.02f &&
										MathF.Abs(ga - 1.00f) <= 0.02f, 5_000),
										$"Expected re-enabled adjust floats (1.10, 1.00, 1.00, 1.00), got B={nativePlayer!.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Brightness):F2}, C={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Contrast):F2}, S={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Saturation):F2}, G={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Gamma):F2}.");
									dlg.ResetButtonForTests.PerformClick();
									Application.DoEvents();
								}
								finally
								{
									if (!dlg.IsDisposed) dlg.Close();
								}
							}

							// Seek to 11,500ms while playing; OnFormClosing -> PersistActivePlaybackPositionSync must persist it naturally
							backend.Time = 11_500;
							Assert.True(WaitUntil(() => backend.Time >= 10_000, 10_000),
								$"Expected seek to ~11,500ms before close, got t={backend.Time}.");
						}
						finally
						{
							if (!form.IsDisposed) form.Close();
							Application.DoEvents();
						}
					}

					// Verify OnFormClosing actually wrote the resumed position without manual test seeding
					using (var checkDb = new PlaylistDatabase(AppPaths.PlaylistDatabasePath))
					{
						long savedPos = StaTestHelper.WaitPumping(checkDb.GetPlaybackPositionAsync(clipPath));
						Assert.InRange(savedPos, 9_000, 17_000);
					}

					// Session 2: open clip again in a new MainForm -> resumes near 11,500ms
					using (var form2 = new MainForm())
					{
						form2.Show();
						try
						{
							Assert.True(WaitUntil(() => !form2.IsDisposed && form2.IsReady, 60_000));
							form2.SetPlaylistForTests(new[]
							{
								new VideoFileInfo
								{
									FilePath = clipPath,
									Filename = Path.GetFileName(clipPath),
									Directory = tempDir,
									DurationMs = 24_000
								}
							});

							StaTestHelper.WaitPumping(form2.PlayIndexForTestsAsync(0));
							var backend2 = form2.PlaybackBackendForTests!;
							backend2.Volume = 0;

							Assert.True(WaitUntil(() => backend2.IsPlaying && backend2.Time >= 8_500 && backend2.Time <= 17_500, 15_000),
								$"Expected resumed playback between 8500ms and 17500ms, actual t={backend2.Time}.");
						}
						finally
						{
							if (!form2.IsDisposed) form2.Close();
							Application.DoEvents();
						}
					}
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		private static void GenerateShortClip(string ffmpegExe, string outputPath, int durationSeconds = 4)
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
				"-f", "lavfi", "-i", $"testsrc=size=160x120:rate=5:duration={durationSeconds}",
				"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
				"-c:a", "aac", "-shortest",
				outputPath
			})
			{
				psi.ArgumentList.Add(arg);
			}
			using var proc = Process.Start(psi)!;
			var stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), "ffmpeg short clip generation timed out.");
			Assert.True(proc.ExitCode == 0 && File.Exists(outputPath), $"ffmpeg failed ({proc.ExitCode}): {stderr}");
		}

		private static bool TryParseAspectRatio(string? geometry, out int width, out int height)
		{
			width = 0;
			height = 0;
			if (string.IsNullOrWhiteSpace(geometry)) return false;
			var parts = geometry.Split(':');
			return parts.Length == 2 &&
				int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out width) &&
				int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out height) &&
				width > 0 && height > 0;
		}

		[Fact]
		public void LibVlcPlayback_ZoomToFill_ReportsVideoPanelAspectRatio()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_zoom_int_{Guid.NewGuid():N}");
			var clipPath = Path.Combine(tempDir, "zoom_clip.mkv");
			Directory.CreateDirectory(tempDir);
			try
			{
				GenerateShortClip(ffmpegExe!, clipPath, 6);
				using var dataScope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clipPath, Filename = Path.GetFileName(clipPath), Directory = tempDir, DurationMs = 6_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						var nativePlayer = backend.NativePlayer!;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.TryGetVideoSize(out uint vw, out uint vh) && vw > 0 && vh > 0, 15_000));

						using var dlg = form.CreatePictureAndSoundDialogForTests();
						dlg.Show();
						try
						{
							dlg.CropPresetComboForTests.SelectedIndex = 0; // None
							dlg.ZoomToFillCheckBoxForTests.Checked = false;
							Application.DoEvents();
							Assert.True(WaitUntil(() => nativePlayer.CropGeometry == null, 5_000),
								$"Expected null CropGeometry with Crop=None and ZoomToFill=false, got '{nativePlayer.CropGeometry ?? "<null>"}'.");

							var panelSize = form.VideoViewSizeForTests;
							Assert.True(panelSize.Width > 0 && panelSize.Height > 0, $"Invalid video panel size: {panelSize}");
							double expectedRatio = (double)panelSize.Width / panelSize.Height;

							dlg.ZoomToFillCheckBoxForTests.Checked = true;
							Application.DoEvents();
							Assert.True(WaitUntil(() =>
								TryParseAspectRatio(nativePlayer.CropGeometry, out int gw, out int gh) &&
								Math.Abs((double)gw / gh - expectedRatio) <= 0.001, 5_000),
								$"Expected LibVLC CropGeometry ratio matching video panel {panelSize.Width}x{panelSize.Height} ({expectedRatio:F4}), got '{nativePlayer.CropGeometry ?? "<null>"}'.");

							dlg.ResetButtonForTests.PerformClick();
							Application.DoEvents();
							Assert.True(WaitUntil(() => nativePlayer.CropGeometry == null, 5_000),
								$"Expected Reset to clear CropGeometry, got '{nativePlayer.CropGeometry ?? "<null>"}'.");
						}
						finally
						{
							if (!dlg.IsDisposed) dlg.Close();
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
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		/// <summary>
		/// LibVLC 3.0.x provides no getter for the equalizer attached to a media player. This test verifies
		/// that <c>SetEqualizer</c> and <c>UnsetEqualizer</c> report success and inspects the values on the
		/// backend's own active <c>Equalizer</c> handle via <see cref="LibVlcPlaybackBackend.TryInspectActiveEqualizerHandle"/>
		/// (it is not a player-side equalizer readback).
		/// </summary>
		[Fact]
		public void LibVlcPlayback_Equalizer_ChecksSetEqualizerReturnAndManagedHandleValues()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_eq_int_{Guid.NewGuid():N}");
			var clipPath = Path.Combine(tempDir, "eq_clip.mkv");
			Directory.CreateDirectory(tempDir);
			try
			{
				GenerateShortClip(ffmpegExe!, clipPath, 6);
				using var dataScope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clipPath, Filename = Path.GetFileName(clipPath), Directory = tempDir, DurationMs = 6_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = Assert.IsType<LibVlcPlaybackBackend>(form.PlaybackBackendForTests!);
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying, 15_000));

						var presets = backend.GetEqualizerPresets();
						Assert.True(presets.Count >= 10, $"Expected >=10 LibVLC EQ presets, got {presets.Count}.");

						using var dlg = form.CreatePictureAndSoundDialogForTests();
						dlg.Show();
						try
						{
							dlg.EqualizerEnableCheckBoxForTests.Checked = true;
							dlg.PreampBarForTests.Value = 35;             // +3.5 dB
							dlg.EqualizerBandBarsForTests[0].Value = 60;  // +6.0 dB
							dlg.EqualizerBandBarsForTests[9].Value = -40; // -4.0 dB
							Application.DoEvents();

							Assert.True(backend.LastEqualizerApplySucceededForTests, "LibVLC SetEqualizer returned false.");
							Assert.NotNull(backend.ActiveEqualizerForTests);
							Assert.True(backend.TryInspectActiveEqualizerHandle(out bool eqEnabled, out float eqPreamp, out float[] eqBands));
							Assert.True(eqEnabled);
							Assert.InRange(eqPreamp, 3.4f, 3.6f);
							Assert.InRange(eqBands[0], 5.9f, 6.1f);
							Assert.InRange(eqBands[9], -4.1f, -3.9f);

							dlg.ResetButtonForTests.PerformClick();
							Application.DoEvents();

							Assert.True(backend.LastEqualizerApplySucceededForTests, "LibVLC UnsetEqualizer returned false.");
							Assert.Null(backend.ActiveEqualizerForTests);
							Assert.True(backend.TryInspectActiveEqualizerHandle(out bool resetEqEnabled, out float resetPreamp, out float[] resetBands));
							Assert.False(resetEqEnabled);
							Assert.Equal(0f, resetPreamp);
							Assert.All(resetBands, b => Assert.Equal(0f, b));
						}
						finally
						{
							if (!dlg.IsDisposed) dlg.Close();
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
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
