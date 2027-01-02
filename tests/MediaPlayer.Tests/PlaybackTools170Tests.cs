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

				var enSrt = Path.Combine(dir, "movie.en.srt");
				var forcedAss = Path.Combine(dir, "movie_en.forced.ass");
				var ssa = Path.Combine(dir, "movie.ssa");
				var unrelated = Path.Combine(dir, "other.srt");
				var prefixCollision = Path.Combine(dir, "movie2.srt");
				var subsDir = Path.Combine(dir, "Subs");
				var subtitlesDir = Path.Combine(dir, "Subtitles");
				Directory.CreateDirectory(subsDir);
				Directory.CreateDirectory(subtitlesDir);
				var subSrt = Path.Combine(subsDir, "movie.srt");
				var subFrSub = Path.Combine(subtitlesDir, "movie-fr.sub");
				var plainTxt = Path.Combine(dir, "movie.txt");
				foreach (var p in new[] { enSrt, forcedAss, ssa, unrelated, prefixCollision, subSrt, subFrSub, plainTxt })
				{
					File.WriteAllText(p, "data");
				}

				var all = SubtitleFileDiscovery.FindMatchingSidecars(video);
				Assert.Equal(new[] { srt, ssa, vtt, enSrt, forcedAss, subSrt, subFrSub }, all);
				Assert.DoesNotContain(unrelated, all, StringComparer.OrdinalIgnoreCase);
				Assert.DoesNotContain(prefixCollision, all, StringComparer.OrdinalIgnoreCase);
				Assert.DoesNotContain(plainTxt, all, StringComparer.OrdinalIgnoreCase);
				Assert.Contains("*.ssa", SubtitleFileDiscovery.BuildOpenFileDialogFilter());
				Assert.DoesNotContain("*.txt", SubtitleFileDiscovery.BuildOpenFileDialogFilter());
				Assert.True(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(Path.Combine(dir, "a.ssa"), out _));
				Assert.True(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(Path.Combine(dir, "a.sub"), out _));
				Assert.True(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(Path.Combine(dir, "a.idx"), out _));
				Assert.True(SubtitleFileDiscovery.TryValidateLocalSubtitlePath(Path.Combine(dir, "a.smi"), out _));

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
					Assert.Equal("11", snap.SettingsVersion);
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
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_GeneratedClip_VerifiesStillFrameAbRepeatSubtitlesAndDelays()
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

		internal static void GenerateFrameIndexedClip(string ffmpegExe, string clipPath, int width, int height, int fps, int frameCount, int gop = -1)
		{
			var psi = new ProcessStartInfo
			{
				FileName = ffmpegExe,
				UseShellExecute = false,
				RedirectStandardInput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			foreach (var arg in new[]
			{
				"-y", "-hide_banner", "-loglevel", "error",
				"-f", "rawvideo", "-pix_fmt", "rgb24", "-s", $"{width}x{height}", "-r", fps.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", "pipe:0",
				"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
				"-c:v", "libx264", "-preset", "ultrafast", "-crf", "10", "-pix_fmt", "yuv420p",
				"-bf", "0", "-g", (gop > 0 ? gop : fps).ToString(System.Globalization.CultureInfo.InvariantCulture), "-keyint_min", (gop > 0 ? gop : fps).ToString(System.Globalization.CultureInfo.InvariantCulture),
				"-c:a", "aac", "-shortest",
				clipPath
			})
			{
				psi.ArgumentList.Add(arg);
			}

			using var proc = Process.Start(psi)!;
			var errTask = proc.StandardError.ReadToEndAsync();
			int barWidth = width / 8;
			var frameBuf = new byte[width * height * 3];
			for (int f = 0; f < frameCount; f++)
			{
				int parity = System.Numerics.BitOperations.PopCount((uint)f) & 1;
				for (int y = 0; y < height; y++)
				{
					int row = y * width * 3;
					for (int x = 0; x < width; x++)
					{
						int bar = Math.Min(7, x / barWidth);
						bool high = bar switch
						{
							< 6 => ((f >> bar) & 1) != 0,
							6 => parity != 0,
							_ => true
						};
						byte v = high ? (byte)235 : (byte)20;
						int idx = row + x * 3;
						frameBuf[idx] = v;
						frameBuf[idx + 1] = v;
						frameBuf[idx + 2] = v;
					}
				}
				proc.StandardInput.BaseStream.Write(frameBuf, 0, frameBuf.Length);
			}
			proc.StandardInput.BaseStream.Flush();
			proc.StandardInput.Close();
			Assert.True(proc.WaitForExit(30_000), "ffmpeg frame-indexed clip generation timed out.");
			var err = errTask.GetAwaiter().GetResult();
			Assert.True(proc.ExitCode == 0 && File.Exists(clipPath), $"ffmpeg failed ({proc.ExitCode}): {err}");
		}

		internal static List<byte[]> ExtractReferenceFrameLuma(string ffmpegExe, string clipPath, string refDir, int expectedWidth, int expectedHeight)
		{
			Directory.CreateDirectory(refDir);
			var pattern = Path.Combine(refDir, "ref_%04d.png");
			var psi = new ProcessStartInfo
			{
				FileName = ffmpegExe,
				UseShellExecute = false,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			foreach (var arg in new[] { "-y", "-hide_banner", "-loglevel", "error", "-i", clipPath, "-fps_mode", "passthrough", pattern })
			{
				psi.ArgumentList.Add(arg);
			}
			using var proc = Process.Start(psi)!;
			var err = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), "ffmpeg frame extraction timed out.");
			Assert.True(proc.ExitCode == 0, $"ffmpeg extract failed ({proc.ExitCode}): {err}");

			var files = Directory.GetFiles(refDir, "ref_*.png").OrderBy(p => p, StringComparer.Ordinal).ToArray();
			var frames = new List<byte[]>(files.Length);
			foreach (var file in files)
			{
				frames.Add(ReadPngLuma(file, expectedWidth, expectedHeight));
			}
			return frames;
		}

		internal static byte[] ReadPngLuma(string pngPath, int expectedWidth, int expectedHeight)
		{
			using var fs = new FileStream(pngPath, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var raw = new Bitmap(fs);
			Assert.Equal(expectedWidth, raw.Width);
			Assert.Equal(expectedHeight, raw.Height);
			using var bmp = raw.PixelFormat == PixelFormat.Format24bppRgb
				? (Bitmap)raw.Clone()
				: raw.Clone(new Rectangle(0, 0, raw.Width, raw.Height), PixelFormat.Format24bppRgb);
			var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
			try
			{
				var bytes = new byte[Math.Abs(data.Stride) * bmp.Height];
				System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
				var luma = new byte[expectedWidth * expectedHeight];
				for (int y = 0; y < expectedHeight; y++)
				{
					int srcRow = y * Math.Abs(data.Stride);
					int dstRow = y * expectedWidth;
					for (int x = 0; x < expectedWidth; x++)
					{
						int p = srcRow + x * 3;
						luma[dstRow + x] = (byte)((bytes[p] + bytes[p + 1] + bytes[p + 2]) / 3);
					}
				}
				return luma;
			}
			finally
			{
				bmp.UnlockBits(data);
			}
		}

		internal static (int Index, double BestMad, double SecondBestMad) FindBestMatchingFrame(byte[] snapshotLuma, IReadOnlyList<byte[]> refFrames)
		{
			int bestIdx = -1;
			double bestMad = double.MaxValue;
			double secondBest = double.MaxValue;
			for (int i = 0; i < refFrames.Count; i++)
			{
				var rf = refFrames[i];
				long sum = 0;
				for (int j = 0; j < snapshotLuma.Length; j++)
				{
					sum += Math.Abs(snapshotLuma[j] - rf[j]);
				}
				double mad = (double)sum / snapshotLuma.Length;
				if (mad < bestMad)
				{
					secondBest = bestMad;
					bestMad = mad;
					bestIdx = i;
				}
				else if (mad < secondBest)
				{
					secondBest = mad;
				}
			}
			return (bestIdx, bestMad, secondBest);
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_SidecarSubtitles_MatchesV160AutoDetect_AndLoadsNoneWhenDisabled()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_sidecar_{Guid.NewGuid():N}");
			var mediaDir = Path.Combine(tempDir, "media");
			var subsDir = Path.Combine(mediaDir, "Subs");
			var dataOn = Path.Combine(tempDir, "data_on");
			var dataOff = Path.Combine(tempDir, "data_off");
			var clipPath = Path.Combine(mediaDir, "clip.mkv");
			Directory.CreateDirectory(subsDir);
			Directory.CreateDirectory(dataOn);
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
					"-f", "lavfi", "-i", "testsrc=size=160x120:rate=5:duration=8",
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

				const string srtBody = "1\n00:00:00,000 --> 00:00:05,000\nLine one\n";
				const string ssaBody =
					"[Script Info]\nScriptType: v4.00\nPlayResX: 384\nPlayResY: 288\n\n" +
					"[V4 Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, TertiaryColour, BackColour, Bold, Italic, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, AlphaLevel, Encoding\n" +
					"Style: Default,Arial,20,16777215,0,0,0,0,0,1,2,2,2,10,10,10,0,1\n\n" +
					"[Events]\nFormat: Marked, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
					"Dialogue: Marked=0,0:00:00.00,0:00:05.00,Default,,0000,0000,0000,,Line ssa\n";

				File.WriteAllText(Path.Combine(mediaDir, "clip.srt"), srtBody);
				File.WriteAllText(Path.Combine(mediaDir, "clip.en.srt"), srtBody);
				File.WriteAllText(Path.Combine(subsDir, "clip.srt"), srtBody);
				File.WriteAllText(Path.Combine(mediaDir, "clip.ssa"), ssaBody);

				static List<MediaTrackInfo> WaitAndCollectStableTracks(IPlaybackBackend backend, int expectedMin, int timeoutMs = 4_000)
				{
					var dl = Environment.TickCount64 + timeoutMs;
					List<MediaTrackInfo> last = new();
					int stableTicks = 0;
					while (Environment.TickCount64 < dl)
					{
						var cur = backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
						if (cur.Count == last.Count && cur.Count >= expectedMin)
						{
							stableTicks++;
							if (stableTicks >= 10) return cur; // stable for ~400 ms
						}
						else
						{
							stableTicks = 0;
							last = cur;
						}
						Application.DoEvents();
						Thread.Sleep(40);
					}
					return backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
				}

				static string FormatTracks(IEnumerable<MediaTrackInfo> tracks) =>
					string.Join(", ", tracks.Select(t => $"{t.Id}:'{t.Name}'"));

				// 1. 1.6.0 behaviour: LibVLC default sidecar autodetection (no :no-sub-autodetect-file, no manual AddSubtitleFile).
				List<MediaTrackInfo> v160Tracks = new();
				LibVLCSharp.Shared.Core.Initialize();
				using (var libVlc = new LibVLCSharp.Shared.LibVLC(VlcMediaOptions.BuildLibVlcStartupArguments(AudioNormalizationMode.None)))
				using (var v160Backend = new LibVlcPlaybackBackend(libVlc))
				{
					Assert.True(v160Backend.OpenAndPlay(clipPath, Array.Empty<string>(), 1.0f, 0));
					Assert.True(WaitUntil(() => v160Backend.IsPlaying, 15_000));
					v160Tracks = WaitAndCollectStableTracks(v160Backend, expectedMin: 4, timeoutMs: 3_000);
					v160Backend.Stop();
				}

				// 2. Current behaviour with AutoLoadSidecarSubtitles = true (default).
				List<MediaTrackInfo> currentOnTracks = new();
				using (var scopeOn = AppPaths.OverrideDataDirectoryForTests(dataOn))
				{
					StaTestHelper.Run(() =>
					{
						using var form = new MainForm();
						form.Show();
						try
						{
							Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
							Assert.True(form.AutoLoadSidecarSubtitlesForTests);
							form.SetPlaylistForTests(new[]
							{
								new VideoFileInfo { FilePath = clipPath, Filename = "clip.mkv", Directory = mediaDir, DurationMs = 8_000 }
							});
							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
							var backend = form.PlaybackBackendForTests!;
							backend.Volume = 0;
							Assert.True(WaitUntil(() => backend.IsPlaying, 15_000));
							currentOnTracks = WaitAndCollectStableTracks(backend, expectedMin: 4, timeoutMs: 3_000);

							// Pause and resume (which fires Playing again) must not duplicate attached sidecars.
							backend.Pause();
							Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000));
							backend.Play();
							Assert.True(WaitUntil(() => backend.IsPlaying, 5_000));
							Thread.Sleep(400);
							Application.DoEvents();
							var afterResumeTracks = backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
							Assert.Equal(currentOnTracks.Count, afterResumeTracks.Count);
						}
						finally
						{
							if (!form.IsDisposed) form.Close();
							Application.DoEvents();
						}
					});
				}

				// 3. Current behaviour with AutoLoadSidecarSubtitles = false -> must load 0 sidecars.
				List<MediaTrackInfo> currentOffTracks = new();
				using (var scopeOff = AppPaths.OverrideDataDirectoryForTests(dataOff))
				{
					new UserSettings { AutoLoadSidecarSubtitles = false }.Save();
					StaTestHelper.Run(() =>
					{
						using var form = new MainForm();
						form.Show();
						try
						{
							Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
							Assert.False(form.AutoLoadSidecarSubtitlesForTests);
							form.SetPlaylistForTests(new[]
							{
								new VideoFileInfo { FilePath = clipPath, Filename = "clip.mkv", Directory = mediaDir, DurationMs = 8_000 }
							});
							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
							var backend = form.PlaybackBackendForTests!;
							backend.Volume = 0;
							Assert.True(WaitUntil(() => backend.IsPlaying, 15_000));
							Thread.Sleep(600);
							Application.DoEvents();
							currentOffTracks = backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
						}
						finally
						{
							if (!form.IsDisposed) form.Close();
							Application.DoEvents();
						}
					});
				}

				Assert.True(currentOffTracks.Count == 0,
					$"Expected 0 subtitle tracks when AutoLoadSidecarSubtitles=false, got {currentOffTracks.Count} [{FormatTracks(currentOffTracks)}].");
				Assert.True(currentOnTracks.Count >= v160Tracks.Count,
					$"Sidecar regression vs 1.6.0: 1.6.0 loaded {v160Tracks.Count} [{FormatTracks(v160Tracks)}], current (on) loaded {currentOnTracks.Count} [{FormatTracks(currentOnTracks)}].");
				Assert.True(currentOnTracks.Count == 4,
					$"Expected exact 4 unique sidecar tracks (clip.srt, clip.en.srt, Subs/clip.srt, clip.ssa), got {currentOnTracks.Count} [{FormatTracks(currentOnTracks)}] (1.6.0 loaded {v160Tracks.Count} [{FormatTracks(v160Tracks)}]).");
			}
			finally
			{
				try { Directory.Delete(tempDir, true); } catch { }
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_FrameStep_MatchesConsecutiveFfmpegExtractedFrames()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			const int width = 160;
			const int height = 120;
			const int fps = 5;
			const int frameCount = 60;

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_fstep_{Guid.NewGuid():N}");
			var dataDir = Path.Combine(tempDir, "data");
			var snapDir = Path.Combine(tempDir, "snaps");
			var refDir = Path.Combine(tempDir, "refs");
			var clipPath = Path.Combine(tempDir, "barcode_5fps.mkv");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(snapDir);

			try
			{
				GenerateFrameIndexedClip(ffmpegExe!, clipPath, width, height, fps, frameCount);
				var refFrames = ExtractReferenceFrameLuma(ffmpegExe!, clipPath, refDir, width, height);
				Assert.Equal(frameCount, refFrames.Count);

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
								DurationMs = (frameCount * 1000L) / fps
							}
						});

						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.TryGetVideoSize(out uint vw, out uint vh) && vw == width && vh == height, 15_000));
						// Seek to 1s (frame 5) and wait briefly for playback to advance a post-seek frame before pausing.
						backend.Time = 1_000;
						Assert.True(WaitUntil(() => backend.Time >= 1_200, 5_000));
						backend.Pause();
						Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000));
						Thread.Sleep(350);
						Application.DoEvents();

						float reportedFps = backend.Fps;
						Assert.InRange(reportedFps, 4.9f, 5.1f);
						long expectedFrameMs = (long)Math.Round(1000.0 / reportedFps);

						string? snap0Path = null;
						Assert.True(WaitUntil(() =>
						{
							snap0Path = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
							return !string.IsNullOrWhiteSpace(snap0Path) && File.Exists(snap0Path);
						}, 5_000), $"SaveStillFrame returned null before first step (status='{form.StatusLabelForTests.Text}').");
						var match0 = FindBestMatchingFrame(ReadPngLuma(snap0Path!, width, height), refFrames);
						Assert.True(match0.BestMad < 15.0 && match0.SecondBestMad - match0.BestMad > 15.0,
							$"Initial paused snapshot did not unambiguously match an FFmpeg frame: idx={match0.Index}, bestMAD={match0.BestMad:F2}, secondMAD={match0.SecondBestMad:F2}.");
						Assert.InRange(match0.Index, 0, frameCount - 4);

						// Step 1: must match FFmpeg-extracted frame match0.Index + 1 (not just the app's tracked offset).
						long timeBefore1 = form.ReportedPlaybackTimeMsForTests;
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(timeBefore1 + expectedFrameMs, form.ReportedPlaybackTimeMsForTests);

						(int Index, double BestMad, double SecondBestMad) match1 = (-1, double.MaxValue, double.MaxValue);
						Assert.True(WaitUntil(() =>
						{
							var p = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
							if (string.IsNullOrWhiteSpace(p)) return false;
							match1 = FindBestMatchingFrame(ReadPngLuma(p, width, height), refFrames);
							return match1.Index == match0.Index + 1 && match1.BestMad < 15.0 && match1.SecondBestMad - match1.BestMad > 15.0;
						}, 4_000),
							$"After 1st frame step from frame {match0.Index}, expected FFmpeg frame {match0.Index + 1}, got idx={match1.Index} (bestMAD={match1.BestMad:F2}, secondMAD={match1.SecondBestMad:F2}).");

						// Step 2: must match FFmpeg-extracted frame match0.Index + 2.
						long timeBefore2 = form.ReportedPlaybackTimeMsForTests;
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(timeBefore2 + expectedFrameMs, form.ReportedPlaybackTimeMsForTests);

						(int Index, double BestMad, double SecondBestMad) match2 = (-1, double.MaxValue, double.MaxValue);
						Assert.True(WaitUntil(() =>
						{
							var p = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
							if (string.IsNullOrWhiteSpace(p)) return false;
							match2 = FindBestMatchingFrame(ReadPngLuma(p, width, height), refFrames);
							return match2.Index == match0.Index + 2 && match2.BestMad < 15.0 && match2.SecondBestMad - match2.BestMad > 15.0;
						}, 4_000),
							$"After 2nd frame step from frame {match1.Index}, expected FFmpeg frame {match0.Index + 2}, got idx={match2.Index} (bestMAD={match2.BestMad:F2}, secondMAD={match2.SecondBestMad:F2}).");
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
