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

							// Equalizer preset enumeration & picture adjustments succeed against live LibVLC
							var presets = backend.GetEqualizerPresets();
							Assert.True(presets.Count >= 10, $"Expected >=10 LibVLC EQ presets, got {presets.Count}.");
							form.ApplyPictureAdjustmentsForTests(new PictureAdjustments { Brightness = 1.2f, Contrast = 1.1f });
							form.ApplyEqualizerForTests(new EqualizerSettings { Enabled = true, PresetName = presets[0].Name, PreampDb = presets[0].PreampDb, BandGainsDb = presets[0].BandGainsDb });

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
