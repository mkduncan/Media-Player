using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class GoToTimeTests
	{
		private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				if (predicate()) return true;
				Thread.Sleep(25);
			}
			Application.DoEvents();
			return predicate();
		}

		private static void RunFfmpeg(string ffmpegExe, params string[] args)
		{
			var psi = new ProcessStartInfo
			{
				FileName = ffmpegExe,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardError = true,
				RedirectStandardOutput = true
			};
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var proc = Process.Start(psi);
			Assert.NotNull(proc);
			string stderr = proc!.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), $"ffmpeg timed out: {stderr}");
			Assert.True(proc.ExitCode == 0, $"ffmpeg exited {proc.ExitCode}: {stderr}");
		}

		private static (double R, double G, double B) AverageRgb(string pngPath)
		{
			using var bmp = new Bitmap(pngPath);
			long sumR = 0, sumG = 0, sumB = 0;
			int x0 = bmp.Width / 4;
			int x1 = (bmp.Width * 3) / 4;
			int y0 = bmp.Height / 4;
			int y1 = (bmp.Height * 3) / 4;
			int count = 0;
			for (int y = y0; y < y1; y++)
			{
				for (int x = x0; x < x1; x++)
				{
					var c = bmp.GetPixel(x, y);
					sumR += c.R;
					sumG += c.G;
					sumB += c.B;
					count++;
				}
			}
			Assert.True(count > 0);
			return ((double)sumR / count, (double)sumG / count, (double)sumB / count);
		}

		[Fact]
		public void GoToTimeHelper_ParsesValidFormats_AndRefusesPastEndOrMalformed()
		{
			Assert.True(GoToTimeHelper.TryParseTimeMs("45", out var s45));
			Assert.Equal(45_000L, s45);

			Assert.True(GoToTimeHelper.TryParseTimeMs("12.5", out var s125));
			Assert.Equal(12_500L, s125);

			Assert.True(GoToTimeHelper.TryParseTimeMs("01:30", out var mmss));
			Assert.Equal(90_000L, mmss);

			Assert.True(GoToTimeHelper.TryParseTimeMs("01:02:03.250", out var hhmmss));
			Assert.Equal(3_723_250L, hhmmss);

			Assert.False(GoToTimeHelper.TryParseTimeMs("", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("   ", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("-5", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("+5", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("01:60", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("01:60:00", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("1:2:3:4", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("abc", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("01:", out _));
			Assert.False(GoToTimeHelper.TryParseTimeMs("12.3.4", out _));

			Assert.True(GoToTimeHelper.TryValidateTargetTime("00:18", 18_000L, out var atEnd, out var errOk));
			Assert.Equal(18_000L, atEnd);
			Assert.Equal(string.Empty, errOk);

			Assert.False(GoToTimeHelper.TryValidateTargetTime("00:19", 18_000L, out var past, out var errPast));
			Assert.Equal(19_000L, past);
			Assert.Equal("GoToTime_PastEnd", errPast);

			Assert.False(GoToTimeHelper.TryValidateTargetTime("nope", 18_000L, out _, out var errFmt));
			Assert.Equal("GoToTime_InvalidFormat", errFmt);
		}

		[Fact]
		public void MainForm_KeyboardShortcuts_IncludesCtrlGGoToTime()
		{
			var match = MainForm.KeyboardShortcuts.FirstOrDefault(s => string.Equals(s.Keys, "Ctrl+G", StringComparison.Ordinal));
			Assert.NotEqual(default, match);
			Assert.Equal(UiStrings.Get("Shortcut_GoToTime"), match.Action);
			Assert.False(string.IsNullOrWhiteSpace(match.Action));
		}

		[Fact]
		public void GoToTime_RefusesStaleJumpWhenActiveMediaChangedOrReplayed()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_goto_stale_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var clipA = Path.Combine(tempDir, "clip_a.mp4");
			var clipB = Path.Combine(tempDir, "clip_b.mp4");
			File.WriteAllBytes(clipA, new byte[] { 1 });
			File.WriteAllBytes(clipB, new byte[] { 2 });

			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = clipA, Filename = "clip_a.mp4", Directory = tempDir, DurationMs = 60_000 },
						new VideoFileInfo { FilePath = clipB, Filename = "clip_b.mp4", Directory = tempDir, DurationMs = 60_000 }
					});

					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					var pathA = form.ActiveMediaFilePathForTests;
					long genA = form.ActiveMediaGenerationForTests;
					Assert.Equal(clipA, pathA);

					// Switch to clip B: both path and generation change; stale jump targeting clip A must be ignored.
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
					backend.Time = 1_000;
					form.StatusLabelForTests.Text = "Before stale jump";
					bool stalePathResult = StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(15_000, pathA, genA));
					Assert.False(stalePathResult);
					Assert.Equal(1_000L, backend.Time);
					Assert.DoesNotContain("Jumped to", form.StatusLabelForTests.Text, StringComparison.Ordinal);

					// Same-path replay: path matches clip B, but generation incremented; stale generation must be ignored.
					var pathB = form.ActiveMediaFilePathForTests;
					long genB = form.ActiveMediaGenerationForTests;
					Assert.Equal(clipB, pathB);
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
					Assert.True(form.ActiveMediaGenerationForTests > genB);
					backend.Time = 2_000;
					form.StatusLabelForTests.Text = "Before stale gen jump";
					bool staleGenResult = StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(20_000, pathB, genB));
					Assert.False(staleGenResult);
					Assert.Equal(2_000L, backend.Time);
					Assert.DoesNotContain("Jumped to", form.StatusLabelForTests.Text, StringComparison.Ordinal);

					// Matching path and current generation succeeds.
					long currentGen = form.ActiveMediaGenerationForTests;
					bool validResult = StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(25_000, pathB, currentGen));
					Assert.True(validResult);
					Assert.Equal(25_000L, backend.Time);
					Assert.Contains("00:25", form.StatusLabelForTests.Text, StringComparison.Ordinal);
				});
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_GoToTime_ThreeJumpsMatchFfmpegFrames_AndPastEndIsRefused()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_goto_{Guid.NewGuid():N}");
			var dataDir = Path.Combine(tempDir, "data");
			var snapDir = Path.Combine(tempDir, "snaps");
			var clipPath = Path.Combine(tempDir, "rgb_bands.mkv");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(snapDir);

			try
			{
				RunFfmpeg(
					ffmpegExe!,
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "color=c=#DC2828:s=160x120:r=5:d=6",
					"-f", "lavfi", "-i", "color=c=#28C828:s=160x120:r=5:d=6",
					"-f", "lavfi", "-i", "color=c=#2850DC:s=160x120:r=5:d=6",
					"-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v]",
					"-map", "[v]", "-c:v", "libx264", "-pix_fmt", "yuv420p",
					"-g", "5", "-keyint_min", "5", "-sc_threshold", "0",
					clipPath);

				var targets = new[]
				{
					(Input: "00:03", RefTs: "00:00:03", ExpectedChannel: 'R'),
					(Input: "00:09", RefTs: "00:00:09", ExpectedChannel: 'G'),
					(Input: "00:15", RefTs: "00:00:15", ExpectedChannel: 'B')
				};

				var refColors = targets.Select(t =>
				{
					var refPng = Path.Combine(tempDir, $"ref_{t.ExpectedChannel}.png");
					RunFfmpeg(ffmpegExe!, "-y", "-hide_banner", "-loglevel", "error", "-ss", t.RefTs, "-i", clipPath, "-frames:v", "1", refPng);
					return AverageRgb(refPng);
				}).ToArray();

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
								DurationMs = 18_000
							}
						});

						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.Length >= 17_000 && backend.TryGetVideoSize(out uint vw, out uint vh) && vw == 160 && vh == 120, 15_000));
						backend.Pause();
						Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000));
						Thread.Sleep(250);
						Application.DoEvents();

						long posBeforeRefusal = form.ReportedPlaybackTimeMsForTests;
						bool pastAccepted = StaTestHelper.WaitPumping(form.GoToTimeForTestsAsync("00:25"));
						Assert.False(pastAccepted);
						Assert.True(Math.Abs(form.ReportedPlaybackTimeMsForTests - posBeforeRefusal) <= 500,
							$"Refused past-end jump moved position from {posBeforeRefusal} ms to {form.ReportedPlaybackTimeMsForTests} ms.");

						for (int i = 0; i < targets.Length; i++)
						{
							var t = targets[i];
							var refRgb = refColors[i];
							Assert.True(StaTestHelper.WaitPumping(form.GoToTimeForTestsAsync(t.Input)), $"Jump to {t.Input} failed.");
							Thread.Sleep(350);
							Application.DoEvents();

							bool matched = WaitUntil(() =>
							{
								var snap = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync());
								if (string.IsNullOrWhiteSpace(snap) || !File.Exists(snap)) return false;
								var actual = AverageRgb(snap);
								bool close = Math.Abs(actual.R - refRgb.R) < 35.0 &&
									Math.Abs(actual.G - refRgb.G) < 35.0 &&
									Math.Abs(actual.B - refRgb.B) < 35.0;
								bool dominant = t.ExpectedChannel switch
								{
									'R' => actual.R > actual.G + 40 && actual.R > actual.B + 40,
									'G' => actual.G > actual.R + 40 && actual.G > actual.B + 40,
									_ => actual.B > actual.R + 40 && actual.B > actual.G + 40
								};
								return close && dominant;
							}, 6_000);
							Assert.True(matched, $"LibVLC snapshot after Ctrl+G jump to {t.Input} did not match FFmpeg frame ({t.ExpectedChannel}-dominant, ref={refRgb}).");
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
				try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
