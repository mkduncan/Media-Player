using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class FrameStepWithoutFixProofTests
	{
		private readonly ITestOutputHelper _output;

		public FrameStepWithoutFixProofTests(ITestOutputHelper output)
		{
			_output = output;
		}

		[Fact]
		public void LibVlcPlayback_FrameStepWithoutFix_50ConsecutiveRuns_ReportsFailureCount()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrEmpty(ffmpeg), "ffmpeg.exe must be available on PATH.");

			var dir = Path.Combine(Path.GetTempPath(), $"mp_fs50_proof_{Guid.NewGuid():N}");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			var metaPath = Path.Combine(dir, "meta.txt");
			var clipPath = Path.Combine(dir, "uia_three_chapters.mkv");
			File.WriteAllText(
				metaPath,
				";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=8000\ntitle=Intro\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=8000\nEND=16000\ntitle=Middle\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=16000\nEND=24000\ntitle=Finale\n",
				new UTF8Encoding(false));

			try
			{
				var psi = new System.Diagnostics.ProcessStartInfo(ffmpeg!)
				{
					UseShellExecute = false,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				foreach (var a in new[]
				{
					"-y", "-hide_banner", "-loglevel", "error",
					"-f", "lavfi", "-i", "testsrc=size=160x120:rate=5:duration=24",
					"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
					"-f", "ffmetadata", "-i", metaPath,
					"-map", "0:v", "-map", "1:a", "-map_metadata", "2",
					"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-g", "5", "-keyint_min", "5",
					"-c:a", "aac", "-shortest", clipPath
				})
				{
					psi.ArgumentList.Add(a);
				}
				using (var p = System.Diagnostics.Process.Start(psi)!)
				{
					p.WaitForExit();
					Assert.Equal(0, p.ExitCode);
				}

				int failures = 0;
				var sampleFailures = new List<string>();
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
							new VideoFileInfo { FilePath = clipPath, Filename = Path.GetFileName(clipPath), Directory = dir, DurationMs = 24_000, FrameRate = 5.0 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.Length > 0, 15_000));

						for (int iter = 1; iter <= 50; iter++)
						{
							if (!backend.IsPlaying)
							{
								StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
							}
							if (!WaitUntil(() => backend.IsPlaying, 5_000))
							{
								failures++;
								if (sampleFailures.Count < 8) sampleFailures.Add($"iter={iter}: failed to resume");
								continue;
							}
							backend.Time = 10_000;
							if (!WaitUntil(() => backend.Time >= 9_800 && backend.Time <= 10_800, 5_000))
							{
								failures++;
								if (sampleFailures.Count < 8) sampleFailures.Add($"iter={iter}: seek unsettled ({backend.Time}ms)");
								continue;
							}
							Thread.Sleep(50);
							Application.DoEvents();

							// First step pauses while playing, matching Session 4.
							StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
							Thread.Sleep(250);
							Application.DoEvents();
							long beforeMs = form.ReportedPlaybackTimeMsForTests;
							long beforeSec = beforeMs / 1000;
							long prevMs = beforeMs;
							bool iterFailed = false;

							for (int s = 1; s <= 6; s++)
							{
								StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
								Thread.Sleep(120);
								Application.DoEvents();
								long curMs = form.ReportedPlaybackTimeMsForTests;
								if (curMs < prevMs)
								{
									iterFailed = true;
									if (sampleFailures.Count < 8) sampleFailures.Add($"iter={iter} step={s}: jumped backwards {prevMs}->{curMs}ms");
									break;
								}
								prevMs = curMs;
							}

							long afterMs = form.ReportedPlaybackTimeMsForTests;
							long afterSec = afterMs / 1000;
							if (!iterFailed && afterSec < beforeSec + 1)
							{
								iterFailed = true;
								if (sampleFailures.Count < 8) sampleFailures.Add($"iter={iter}: before={beforeMs}ms after={afterMs}ms");
							}
							if (iterFailed) failures++;
						}
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});

				_output.WriteLine($"FRAMESTEP_WITHOUT_FIX_FAILURES={failures}/50");
				Assert.True(
					failures == 0,
					$"FRAMESTEP_WITHOUT_FIX_FAILURES={failures}/50 without fix (samples: {string.Join("; ", sampleFailures)})");
			}
			finally
			{
				try { Directory.Delete(dir, true); } catch { }
			}
		}

		private static bool WaitUntil(Func<bool> pred, int timeoutMs)
		{
			var dl = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < dl)
			{
				Application.DoEvents();
				if (pred()) return true;
				Thread.Sleep(25);
			}
			return pred();
		}
	}
}
