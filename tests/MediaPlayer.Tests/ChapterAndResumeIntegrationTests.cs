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

							// Equalizer preset enumeration & picture adjustments reach live LibVLC and Reset restores defaults
							var presets = backend.GetEqualizerPresets();
							Assert.True(presets.Count >= 10, $"Expected >=10 LibVLC EQ presets, got {presets.Count}.");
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

									// Apply equalizer changes via the dialog and read back directly from the native LibVLC Equalizer
									dlg.EqualizerEnableCheckBoxForTests.Checked = true;
									dlg.PreampBarForTests.Value = 35;             // +3.5 dB
									dlg.EqualizerBandBarsForTests[0].Value = 60;  // +6.0 dB
									dlg.EqualizerBandBarsForTests[9].Value = -40; // -4.0 dB
									Application.DoEvents();

									Assert.True(libVlcBackend.LastEqualizerApplySucceededForTests, "LibVLC SetEqualizer returned false.");
									Assert.NotNull(libVlcBackend.ActiveEqualizerForTests);
									Assert.True(libVlcBackend.TryReadEqualizerState(out bool eqEnabled, out float eqPreamp, out float[] eqBands));
									Assert.True(eqEnabled);
									Assert.InRange(eqPreamp, 3.4f, 3.6f);
									Assert.InRange(eqBands[0], 5.9f, 6.1f);
									Assert.InRange(eqBands[9], -4.1f, -3.9f);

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

									// Enable zoom-to-fill with CropPreset=None and confirm LibVLC receives a W:H crop geometry
									dlg.CropPresetComboForTests.SelectedIndex = 0;
									dlg.ZoomToFillCheckBoxForTests.Checked = true;
									Application.DoEvents();
									Assert.True(WaitUntil(() => !string.IsNullOrEmpty(nativePlayer!.CropGeometry) && nativePlayer.CropGeometry.Contains(':'), 5_000),
										$"Expected LibVLC CropGeometry 'W:H' for zoom-to-fill, got '{nativePlayer!.CropGeometry ?? "<null>"}'.");

									// Reset restores default picture adjust values (disabled, 1.0, crop cleared, zoom off) and unsets the LibVLC equalizer
									dlg.ResetButtonForTests.PerformClick();
									Application.DoEvents();

									Assert.True(WaitUntil(() => nativePlayer!.CropGeometry == null, 5_000),
										$"Expected Reset to clear LibVLC CropGeometry, got '{nativePlayer!.CropGeometry ?? "<null>"}'.");

									Assert.False(libVlcBackend.IsPictureAdjustEnabledForTests);
									Assert.True(WaitUntil(() =>
										libVlcBackend.TryReadPictureAdjustments(out float br, out float co, out float sa, out float ga) &&
										MathF.Abs(br - PictureAdjustments.DefaultBrightness) <= 0.02f &&
										MathF.Abs(co - PictureAdjustments.DefaultContrast) <= 0.02f &&
										MathF.Abs(sa - PictureAdjustments.DefaultSaturation) <= 0.02f &&
										MathF.Abs(ga - PictureAdjustments.DefaultGamma) <= 0.02f, 5_000),
										$"Expected LibVLC adjust reset to defaults (1.0), got B={nativePlayer!.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Brightness):F2}, C={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Contrast):F2}, S={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Saturation):F2}, G={nativePlayer.AdjustFloat(LibVLCSharp.Shared.VideoAdjustOption.Gamma):F2}.");

									Assert.True(libVlcBackend.LastEqualizerApplySucceededForTests, "LibVLC UnsetEqualizer returned false.");
									Assert.Null(libVlcBackend.ActiveEqualizerForTests);
									Assert.True(libVlcBackend.TryReadEqualizerState(out bool resetEqEnabled, out float resetPreamp, out float[] resetBands));
									Assert.False(resetEqEnabled);
									Assert.Equal(0f, resetPreamp);
									Assert.All(resetBands, b => Assert.Equal(0f, b));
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
	}
}
