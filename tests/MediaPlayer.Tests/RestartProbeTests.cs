using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Tests
{
	public class RestartProbeTests : PausedVideoTests
	{
		private readonly Xunit.Abstractions.ITestOutputHelper _out;
		public RestartProbeTests(Xunit.Abstractions.ITestOutputHelper output) => _out = output;

		private static string Srt(string prefix, int firstMs) =>
			string.Join("\n", Enumerable.Range(0, 5).Select(i => $"{i + 1}\n{Time(firstMs + i * 2_500)} --> {Time(firstMs + i * 2_500 + 1_500)}\n{prefix} {i}\n"));

		private static string Time(int ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\,fff");

		[Fact]
		public void Restarts()
		{
			double minutes = double.Parse(Environment.GetEnvironmentVariable("PROBE_MINUTES") ?? "0.5", System.Globalization.CultureInfo.InvariantCulture);
			var english = Path.Combine(_dir, "eng.srt");
			var german = Path.Combine(_dir, "deu.srt");
			File.WriteAllText(english, Srt("EN", 1_200));
			File.WriteAllText(german, Srt("DE", 1_700));
			var video = MakeNumberedClip("numbers.mkv", "-c:v", "libx264", "-bf", "2", "-g", "60");
			var clip = Path.Combine(_dir, "film.mkv");
			Ffmpeg("-i", video, "-i", english, "-i", german, "-map", "0:v", "-map", "1:s", "-map", "2:s", "-c:v", "copy", "-c:s:0", "subrip", "-c:s:1", "subrip",
				"-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=deu", clip);
			File.WriteAllText(Path.Combine(_dir, "film.fr.srt"), Srt("FR", 2_150));
			var log = Path.Combine(Path.GetTempPath(), $"probe_{Guid.NewGuid():N}.log");
			Logger.Initialize(log, 1_000_000_000, 1_000_000);
			var clock = Stopwatch.StartNew();
			int rounds = 0, failed = 0, late = 0;
			var slow = new List<long>();
			WithPausedVideo(clip, (form, backend) =>
			{
				WindowsFormsSynchronizationContext.AutoInstall = false;
				using var context = new WindowsFormsSynchronizationContext();
				SynchronizationContext.SetSynchronizationContext(context);
				Assert.True(WaitUntil(() => backend.GetSubtitleTracks().Count(t => t.Id >= 0) == 3, 20_000));
				while (clock.Elapsed.TotalMinutes < minutes && failed < 4)
				{
					rounds++;
					backend = form.PlaybackBackendForTests!;
					Logger.Log(Logger.Level.Info, $"ROUND {rounds}");
					long from = new FileInfo(log).Length;
					var tracks = backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList();
					backend.SubtitleTrackId = tracks[rounds % tracks.Count].Id;
					typeof(MainForm).GetMethod("SeekToTime", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, new object[] { backend, 4_650L });
					Pump(rounds % 3 * 150);
					var restart = Stopwatch.StartNew();
					StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(rounds % 2 == 1 ? VideoRotation.Rotate90 : VideoRotation.Rotate0));
					var wait = Stopwatch.StartNew();
					bool aligned = WaitUntil(() => form.IsPausedPictureAlignedForTests, 6_000);
					slow.Add(wait.ElapsedMilliseconds);
					if (restart.ElapsedMilliseconds > 3_500)
					{
						late++;
						Write($"LATE round {rounds}: {restart.ElapsedMilliseconds} ms, aligned {aligned} after {wait.ElapsedMilliseconds} ms more, clock {form.ReportedPlaybackTimeMsForTests}");
					}
					if (aligned) continue;
					failed++;
					backend = form.PlaybackBackendForTests!;
					object? Field(string name) => typeof(MainForm).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form);
					Write($"NOT_ALIGNED round {rounds}: playing {backend.IsPlaying}, paused {backend.IsPaused}, time {backend.Time}, state {Field("_playerState")}, isSeek {Field("_pausedTargetIsSeek")}, hasTarget {Field("_hasPausedFrameStepTarget")}, search {((System.Threading.Tasks.Task)Field("_exactFrameSearch")!).Status}, later {WaitUntil(() => form.IsPausedPictureAlignedForTests, 10_000)}, playing {backend.IsPlaying}, time {backend.Time}");
					using (var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
					{
						stream.Position = from;
						using var reader = new StreamReader(stream);
						Write(reader.ReadToEnd());
					}
					if (backend.IsPlaying) StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
				}
			});
			slow.Sort();
			Write($"RESTARTS rounds={rounds} late={late} failed={failed} median={slow[slow.Count / 2]} max={slow[^1]}");
			Assert.Equal(0, failed);

			void Write(string text)
			{
				_out.WriteLine(text);
				File.AppendAllText(Environment.GetEnvironmentVariable("PROBE_OUT") ?? Path.Combine(Path.GetTempPath(), "probe_out.txt"), text + Environment.NewLine);
			}
		}
	}
}
