using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PlaybackTools170Tests
	{
		[Fact]
		public void AbRepeatLoop_MarksAAndB_RejectsInvalidB_LoopsAndClears()
		{
			var loop = new AbRepeatLoop();
			Assert.False(loop.IsActive);
			Assert.False(loop.MarkB(5_000)); // B requires A first
			Assert.Equal(string.Empty, loop.FormatIndicator());

			loop.MarkA(4_000);
			Assert.Equal(4_000, loop.PointAMs);
			Assert.False(loop.IsActive);
			Assert.False(loop.MarkB(4_000)); // B must be strictly after A
			Assert.False(loop.MarkB(2_000));
			Assert.Equal("A 00:04", loop.FormatIndicator());

			Assert.True(loop.MarkB(9_000));
			Assert.True(loop.IsActive);
			Assert.False(loop.ShouldLoopBack(8_999));
			Assert.True(loop.ShouldLoopBack(9_000));
			Assert.True(loop.ShouldLoopBack(9_500));
			Assert.Equal("A-B 00:04-00:09", loop.FormatIndicator());

			// Moving A at or past B clears B.
			loop.MarkA(10_000);
			Assert.False(loop.IsActive);
			Assert.Null(loop.PointBMs);

			loop.Clear();
			Assert.Null(loop.PointAMs);
			Assert.Null(loop.PointBMs);
		}

		[Fact]
		public void StillFrameNamer_SanitizesAndCommitsAtomicallyWithoutOverwriting()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_snap_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			try
			{
				Assert.Equal("my_clip", StillFrameNamer.SanitizeMediaName(@"C:\Videos\my:clip?.mp4"));
				Assert.Equal("frame", StillFrameNamer.SanitizeMediaName("   "));
				Assert.Equal("01-02-03-045", StillFrameNamer.FormatTimestamp((1 * 3600 + 2 * 60 + 3) * 1000L + 45));

				var stem = StillFrameNamer.BuildBaseStem(@"C:\Videos\sample.mkv", 12_345);
				Assert.Equal("sample_00-00-12-345", stem);

				var tmp1 = StillFrameNamer.BuildTempPath(dir, stem);
				File.WriteAllText(tmp1, "first");
				var out1 = StillFrameNamer.CommitAtomicallyWithoutOverwrite(tmp1, dir, stem);
				Assert.Equal(Path.Combine(dir, "sample_00-00-12-345.png"), out1);
				Assert.False(File.Exists(tmp1));

				var tmp2 = StillFrameNamer.BuildTempPath(dir, stem);
				File.WriteAllText(tmp2, "second");
				var out2 = StillFrameNamer.CommitAtomicallyWithoutOverwrite(tmp2, dir, stem);
				Assert.Equal(Path.Combine(dir, "sample_00-00-12-345_1.png"), out2);

				// First file must never be overwritten.
				Assert.Equal("first", File.ReadAllText(out1));
				Assert.Equal("second", File.ReadAllText(out2));
			}
			finally
			{
				try { Directory.Delete(dir, true); } catch { }
			}
		}

		[Fact]
		public void SubtitleFileDiscovery_ValidatesExtensionsAndLocalPaths_AndFindsSidecars()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_sub_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			try
			{
				var video = Path.Combine(dir, "movie.mkv");
				File.WriteAllText(video, "v");
				Assert.Null(SubtitleFileDiscovery.FindMatchingSidecar(video));

				var vtt = Path.Combine(dir, "movie.vtt");
				File.WriteAllText(vtt, "WEBVTT\n\n00:00:00.000 --> 00:00:02.000\nHi\n");
				Assert.Equal(vtt, SubtitleFileDiscovery.FindMatchingSidecar(video));

				var srt = Path.Combine(dir, "movie.srt");
				File.WriteAllText(srt, "1\n00:00:00,000 --> 00:00:02,000\nHi\n");
				Assert.Equal(srt, SubtitleFileDiscovery.FindMatchingSidecar(video)); // .srt preferred over .vtt

				Assert.True(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(srt, out _));
				Assert.True(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(Path.Combine(dir, "a.ass"), out _));
				Assert.False(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(Path.Combine(dir, "a.txt"), out _));
				Assert.False(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(@"\\server\share\a.srt", out _));
				Assert.False(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(@"\\?\C:\a.srt", out _));
				Assert.False(SubtitleFileDiscovery.TryValidateLocalSubtitlePath("file://server/share/a.srt", out _));
				Assert.False(SubtitleFileDiscovery.TryValidateLocalSubtitlePath("https://example.com/a.srt", out _));
			}
			finally
			{
				try { Directory.Delete(dir, true); } catch { }
			}
		}

		[Fact]
		public void MainForm_PlaybackTools_SidecarAutoLoad_AbSurvivesSeek_AndResetsOnFileChange()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_pt_ui_{Guid.NewGuid():N}");
			var mediaDir = Path.Combine(dir, "media");
			var snapDir = Path.Combine(dir, "snaps");
			Directory.CreateDirectory(mediaDir);
			Directory.CreateDirectory(snapDir);
			try
			{
				var v1 = Path.Combine(mediaDir, "alpha.mkv");
				var v1Srt = Path.Combine(mediaDir, "alpha.srt");
				var v2 = Path.Combine(mediaDir, "beta.mkv");
				File.WriteAllText(v1, "v1");
				File.WriteAllText(v1Srt, "1\n00:00:00,000 --> 00:00:02,000\nHello\n");
				File.WriteAllText(v2, "v2");

				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.SnapshotDirectoryForTests = snapDir;

					Assert.True(form.AutoLoadSidecarSubtitlesForTests);
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = v1, Filename = "alpha.mkv", DurationMs = 60_000 },
						new VideoFileInfo { FilePath = v2, Filename = "beta.mkv", DurationMs = 60_000 }
					});

					// Auto-load same-named .srt when enabled (on by default).
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					Assert.Contains(v1Srt, backend.AddedSubtitleFiles, StringComparer.OrdinalIgnoreCase);

					// Mark A=10s, B=20s, seek inside to 15s -> loop stays active.
					backend.Time = 10_000;
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Shift | Keys.A));
					backend.Time = 20_000;
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Shift | Keys.B));
					Assert.True(form.AbRepeatLoopForTests.IsActive);
					backend.Time = 15_000;
					Assert.True(form.AbRepeatLoopForTests.IsActive);

					// Delay steps update status indicator & backend microseconds.
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.H));
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.H));
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.J));
					Assert.Equal(100_000L, backend.SubtitleDelayUs);
					Assert.Equal(-50_000L, backend.AudioDelayUs);
					Assert.True(form.PlaybackToolsStatusLabelForTests.Available);
					Assert.Contains("Sub +100 ms", form.PlaybackToolsStatusLabelForTests.Text);
					Assert.Contains("Audio -50 ms", form.PlaybackToolsStatusLabelForTests.Text);
					Assert.Contains("A-B 00:10-00:20", form.PlaybackToolsStatusLabelForTests.Text);

					// Switching to a different file clears A-B repeat and resets delays to 0.
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
					Assert.False(form.AbRepeatLoopForTests.IsActive);
					Assert.Equal(0, form.SubtitleDelayMsForTests);
					Assert.Equal(0, form.AudioDelayMsForTests);
					Assert.Equal(0L, backend.SubtitleDelayUs);
					Assert.Equal(0L, backend.AudioDelayUs);
					Assert.True(WaitUntil(() => !form.PlaybackToolsStatusLabelForTests.Available, 2_000));

					// Settings snapshot round-trips v8 fields.
					var snap = form.BuildUserSettingsSnapshotForTests();
					Assert.Equal("8", snap.SettingsVersion);
					Assert.Equal(snapDir, snap.SnapshotDirectory);
					Assert.True(snap.AutoLoadSidecarSubtitles);

					// Rejects UNC external subtitle path.
					Assert.False(form.LoadExternalSubtitleForTests(@"\\server\share\bad.srt"));
				});
			}
			finally
			{
				try { Directory.Delete(dir, true); } catch { }
			}
		}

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
		public void LibVlcPlayback_GeneratedClip_VerifiesFrameStepStillFrameAbRepeatSubtitlesAndDelays()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_pt_live_{Guid.NewGuid():N}");
			var dataDir = Path.Combine(tempDir, "data");
			var snapDir = Path.Combine(tempDir, "snaps");
			var clipPath = Path.Combine(tempDir, "tools_clip.mkv");
			var extSrtPath = Path.Combine(tempDir, "external_sub.srt");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(snapDir);

			try
			{
				// Generate a 12s 160x120 5 fps clip (1 frame = 200 ms) with audio track.
				var psi = new ProcessStartInfo
				{
					FileName = ffmpegExe,
					UseShellExecute = false,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				foreach (var arg in new[]
				{
					"-y",
					"-f", "lavfi", "-i", "testsrc=size=160x120:rate=5:duration=12",
					"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
					"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
					"-g", "5", "-keyint_min", "5",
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

				File.WriteAllText(extSrtPath, "1\n00:00:00,000 --> 00:00:10,000\nSample external subtitle\n");

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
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
							new VideoFileInfo
							{
								FilePath = clipPath,
								Filename = Path.GetFileName(clipPath),
								Directory = tempDir,
								DurationMs = 12_000
							}
						});

						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.Length >= 10_000, 15_000));

						// 1. Subtitle & audio delay reach LibVLC (reported in microseconds).
						form.InvokeKeyDownForTests(new KeyEventArgs(Keys.H)); // +50 ms
						form.InvokeKeyDownForTests(new KeyEventArgs(Keys.H)); // +100 ms
						form.InvokeKeyDownForTests(new KeyEventArgs(Keys.J)); // -50 ms
						Assert.Equal(100_000L, backend.NativePlayer!.SpuDelay);
						Assert.Equal(-50_000L, backend.NativePlayer.AudioDelay);

						// 2. External subtitle increases LibVLC subtitle track count by 1.
						int beforeSpuCount = Math.Max(0, backend.GetSubtitleTracks().Count(t => t.Id >= 0));
						Assert.True(form.LoadExternalSubtitleForTests(extSrtPath));
						Assert.True(WaitUntil(() => backend.GetSubtitleTracks().Count(t => t.Id >= 0) == beforeSpuCount + 1, 10_000),
							$"Expected subtitle track count {beforeSpuCount + 1}, got {backend.GetSubtitleTracks().Count(t => t.Id >= 0)}.");

						// 3. A-B repeat: set A=1000ms, B=2200ms while playing; verify loop returns to near A after passing B.
						backend.Time = 1_000;
						Assert.True(WaitUntil(() => backend.Time >= 800, 5_000));
						form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Shift | Keys.A));
						long markA = form.AbRepeatLoopForTests.PointAMs!.Value;
						Assert.True(WaitUntil(() => backend.Time >= markA + 1_200, 5_000));
						form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Shift | Keys.B));
						long markB = form.AbRepeatLoopForTests.PointBMs!.Value;
						Assert.True(markB > markA);
						// Wait for playback to cross B and loop back below B - 300 ms.
						Assert.True(WaitUntil(() => backend.Time < markB - 300, 8_000),
							$"Expected A-B repeat [{markA}..{markB}] to loop back to A, still at t={backend.Time}.");
						form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Shift | Keys.C));
						Assert.False(form.AbRepeatLoopForTests.IsActive);

						// 4. Pause after a frame renders, save still frame PNG, confirm exact clip dimensions (160x120) and no overwrite on second save.
						Assert.True(WaitUntil(() => backend.TryGetVideoSize(out uint vw, out uint vh) && vw == 160 && vh == 120, 5_000),
							"Expected LibVLC video output 160x120 before taking snapshot.");
						backend.Pause();
						Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000));
						Thread.Sleep(250);
						Application.DoEvents();

						var png1 = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
						Assert.False(string.IsNullOrWhiteSpace(png1), $"SaveStillFrame returned null (status='{form.StatusLabelForTests.Text}', files='{string.Join(",", Directory.GetFiles(snapDir))}').");
						Assert.True(File.Exists(png1!));
						Assert.EndsWith(".png", png1, StringComparison.OrdinalIgnoreCase);
						Assert.StartsWith("tools_clip_", Path.GetFileName(png1), StringComparison.Ordinal);
						using (var img = Image.FromFile(png1))
						{
							Assert.Equal(ImageFormat.Png.Guid, img.RawFormat.Guid);
							Assert.Equal(160, img.Width);
							Assert.Equal(120, img.Height);
						}

						var png2 = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
						Assert.False(string.IsNullOrWhiteSpace(png2));
						Assert.NotEqual(png1, png2);
						Assert.True(File.Exists(png1));
						Assert.True(File.Exists(png2!));

						// 5. Frame step while paused advances the rendered video frame and reported time by one frame (200 ms at 5 fps).
						long beforeStep = form.ReportedPlaybackTimeMsForTests;
						float fps = backend.Fps;
						Assert.InRange(fps, 4.9f, 5.1f);
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						long afterStep = form.ReportedPlaybackTimeMsForTests;
						long expectedFrameMs = (long)Math.Round(1000.0 / fps);
						Assert.Equal(beforeStep + expectedFrameMs, afterStep);
						Assert.True(WaitUntil(() =>
						{
							var pngAfterStep = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
							return pngAfterStep != null && !File.ReadAllBytes(png1).SequenceEqual(File.ReadAllBytes(pngAfterStep));
						}, 3_000), "Expected NextFrame() to advance the rendered video frame pixels.");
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
				try { Directory.Delete(tempDir, true); } catch { }
			}
		}
	}
}
