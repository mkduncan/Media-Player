using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>Playback stops by itself after the video, or after a time that ends softly.</summary>
	[Collection("DiskDatabase")]
	public sealed class StopAfter122Tests(ITestOutputHelper output) : PausedVideoTests
	{
		private sealed class MadeUpClock : TimeProvider
		{
			private long _ticks = 5_000;
			public override long TimestampFrequency => TimeSpan.TicksPerSecond;
			public override long GetTimestamp() => _ticks;
			public void GoOn(double seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
		}

		private const long FilmMs = 7_200_000;

		private void WithFakePlayer(Action<MainForm, FakePlaybackBackend, MadeUpClock, PlaylistDatabase> check) => StaTestHelper.Run(() =>
		{
			using var data = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
			using var backend = new FakePlaybackBackend { Length = FilmMs };
			var clock = new MadeUpClock();
			using var form = new MainForm { SkipFileExistenceCheckForTests = true, StopAfterClock = clock };
			form.InitializeForTestsWithBackend(backend);
			form.Show();
			form.AttachPlaylistDatabaseForTests(db);
			form.StopAfterTimerForTests.Interval = 20;
			form.VolumeTrackBarForTests.Value = 80;
			form.SetPlaylistForTests(Enumerable.Range(1, 3).Select(n => new VideoFileInfo { FilePath = $@"C:\media\{n}.mp4", Filename = $"{n}.mp4", Directory = @"C:\media", DurationMs = FilmMs }).ToArray());
			check(form, backend, clock, db);
		});

		private static List<(string Text, bool Checked)> Menu(MainForm form)
		{
			form.PopulateStopAfterMenuForTests();
			return form.StopAfterMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().Select(item => (item.Text!, item.Checked)).ToList();
		}

		private static void Pick(MainForm form, string text)
		{
			form.PopulateStopAfterMenuForTests();
			form.StopAfterMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == text).PerformClick();
		}

		private static void Says(MainForm form, string text) =>
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == text, 5_000), form.StatusLabelForTests.Text);

		private static void Shows(MainForm form, string text) =>
			Assert.True(WaitUntil(() => form.PlaybackToolsStatusLabelForTests.Text == text, 5_000), $"shown: {form.PlaybackToolsStatusLabelForTests.Text}, set: {form.StopAfterForTests}, status: {form.StatusLabelForTests.Text}");

		[Theory]
		[InlineData(30)]
		[InlineData(60)]
		[InlineData(90)]
		public void AfterATime_TheSoundGetsQuieter_PlaybackStops_AndThePlaceAndTheVolumeAreKept(int minutes) => WithFakePlayer((form, backend, clock, db) =>
		{
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
			backend.Time = 1_800_000;
			Pick(form, $"{minutes} Minutes");
			Says(form, $"Playback stops after {minutes} minutes");
			Shows(form, $"Stops in {minutes} min");
			Assert.Equal(new[] { ("Off", false), ("This Video", false), ("30 Minutes", minutes == 30), ("60 Minutes", minutes == 60), ("90 Minutes", minutes == 90) }, Menu(form));

			clock.GoOn((minutes - 1) * 60);
			Shows(form, "Stops in 1 min");
			clock.GoOn(49);
			Pump(100);
			Assert.Equal((80, true), (backend.Volume, backend.IsPlaying));
			// The list goes on meanwhile.
			StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
			Assert.Equal(80, backend.Volume);
			backend.Time = 2_400_000;

			clock.GoOn(3.5);
			Assert.True(WaitUntil(() => backend.Volume == 60, 5_000), $"{backend.Volume}");
			Says(form, "Playback stops in ten seconds");
			clock.GoOn(5);
			Assert.True(WaitUntil(() => backend.Volume == 20, 5_000), $"{backend.Volume}");
			// The bar and what is saved stay as the user has them, and a change counts at once.
			Assert.Equal((80, 80), (form.VolumeForTests, form.BuildUserSettingsSnapshotForTests().VolumePercent));
			form.VolumeTrackBarForTests.Value = 40;
			Assert.Equal(10, backend.Volume);
			Assert.True(backend.IsPlaying);

			clock.GoOn(2.5);
			Says(form, $"Stopped after {minutes} minutes. The place is kept.");
			Assert.False(backend.HasMedia);
			Assert.Equal(40, backend.Volume);
			Assert.Equal(2_400_000, StaTestHelper.WaitPumping(db.GetWatchEntriesAsync())[@"C:\media\3.mp4"].PositionMs);
			Shows(form, "");
			Assert.Equal(("Off", true), Menu(form)[0]);

			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			clock.GoOn(100 * 60);
			Pump(100);
			Assert.Equal((40, true), (backend.Volume, backend.IsPlaying));
		});

		[Fact]
		public void TheChoice_IsTakenBackByOffAndByStop_AlsoWhileTheSoundGetsQuieter() => WithFakePlayer((form, backend, clock, _) =>
		{
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			Pick(form, "30 Minutes");
			clock.GoOn((30 * 60) - 5);
			Assert.True(WaitUntil(() => backend.Volume == 40, 5_000), $"{backend.Volume}");
			Pick(form, "Off");
			Assert.Equal(80, backend.Volume);
			Says(form, "Playback goes on until you stop it");
			Shows(form, "");
			clock.GoOn(3600);
			Pump(100);
			Assert.True(backend.IsPlaying);

			// Muted stays muted.
			form.ToggleMuteForTests();
			Pick(form, "60 Minutes");
			clock.GoOn((60 * 60) - 5);
			Says(form, "Playback stops in ten seconds");
			Pump(100);
			Assert.Equal(0, backend.Volume);
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
			Says(form, "Stopped");
			Assert.Equal((null, 0), (form.StopAfterForTests, backend.Volume));
			form.ToggleMuteForTests();
			Assert.Equal(80, backend.Volume);

			// The sound comes back as loud as it is at that moment, not in full.
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			form.ToggleMuteForTests();
			Pick(form, "30 Minutes");
			clock.GoOn((30 * 60) - 5);
			Says(form, "Playback stops in ten seconds");
			form.ToggleMuteForTests();
			Assert.Equal(40, backend.Volume);
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
			Says(form, "Stopped");
			Assert.Equal(80, backend.Volume);

			// Nothing plays when the time is up: nothing to stop, and nothing to say.
			Pick(form, "90 Minutes");
			Shows(form, "Stops in 90 min");
			clock.GoOn(91 * 60);
			Shows(form, "");
			Says(form, "Playback stops after 90 minutes");
		});

		[Fact]
		public void WhileAVideoIsTakenDown_VlcIsNotToldTheVolume_AndTheNextVideoStartsWithIt() => WithFakePlayer((form, backend, clock, _) =>
		{
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			Pick(form, "30 Minutes");
			clock.GoOn((30 * 60) - 8);
			Assert.True(WaitUntil(() => backend.Volume == 64, 5_000), $"{backend.Volume}");

			// VLC takes the video down on a worker, while the sound gets quieter.
			var during = new List<(int Before, int After)>();
			Action meanwhile = () => clock.GoOn(4);
			backend.OnStop = () =>
			{
				int before = backend.Volume;
				meanwhile();
				Thread.Sleep(400);
				during.Add((before, backend.Volume));
			};
			StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
			Assert.Equal((32, true), (backend.Volume, backend.IsPlaying));

			// The bar, the mute button and "Off" meanwhile.
			meanwhile = () => form.BeginInvoke(() =>
			{
				form.VolumeTrackBarForTests.Value = 60;
				form.ToggleMuteForTests();
				form.ToggleMuteForTests();
				Pick(form, "Off");
			});
			StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
			Assert.Equal((60, true), (backend.Volume, backend.IsPlaying));
			Assert.Equal(new[] { (64, 64), (32, 32) }, during);

			// The same while the next video opens: what is set last counts.
			backend.OnStop = null;
			backend.OpenShouldSucceed = _ =>
			{
				int given = backend.Volume;
				form.Invoke(() => form.VolumeTrackBarForTests.Value = 25);
				backend.Volume = given;
				return true;
			};
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			Assert.Equal((25, true), (backend.Volume, backend.IsPlaying));
		});

		[Theory]
		[InlineData(null, false, null)]
		[InlineData("Off", true, null)]
		[InlineData("60 Minutes", true, 60)]
		public void WhenTheTimeIsUpBetweenTwoVideos_TheNextOneStops_UnlessTheUserChoosesAnew(string? choice, bool goesOn, int? set) => WithFakePlayer((form, backend, clock, _) =>
		{
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			Pick(form, "30 Minutes");
			clock.GoOn(29 * 60);
			Shows(form, "Stops in 1 min");
			// One video is taken down, and the next one is not open yet.
			backend.OpenShouldSucceed = _ =>
			{
				Assert.False(backend.HasMedia);
				clock.GoOn(120);
				Thread.Sleep(300);
				if (choice != null) form.Invoke(() => Pick(form, choice));
				return true;
			};
			StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
			if (!goesOn) Says(form, "Stopped after 30 minutes. The place is kept.");
			Pump(200);
			Assert.Equal((goesOn, goesOn, 2), (backend.HasMedia, backend.IsPlaying, backend.PlayedFiles.Count));
			Assert.Equal((set, 80), (form.StopAfterForTests, backend.Volume));
		});

		[Theory]
		[InlineData(LoopMode.None)]
		[InlineData(LoopMode.One)]
		[InlineData(LoopMode.All)]
		public void AfterThisVideo_NothingFollows_WhateverIsRepeated(LoopMode loop) => WithFakePlayer((form, backend, _, _) =>
		{
			form.SetLoopModeForTests(loop);
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			Pick(form, "This Video");
			Says(form, "Playback stops after this video");
			Shows(form, "Stops after this video");
			StaTestHelper.WaitPumping(form.TriggerEndReachedForTestsAsync());
			Says(form, "Stopped after 1.mp4");
			Shows(form, "");
			Assert.Equal((false, 1), (backend.HasMedia, backend.PlayedFiles.Count));

			// It counts once.
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			StaTestHelper.WaitPumping(form.TriggerEndReachedForTestsAsync());
			Assert.Equal(3, backend.PlayedFiles.Count);
		});

		[Fact]
		public void AVideoThatCannotBePlayed_IsNotFollowedByAnother() => WithFakePlayer((form, backend, _, _) =>
		{
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			Pick(form, "This Video");
			StaTestHelper.WaitPumping(form.TriggerEncounteredErrorForTestsAsync());
			Assert.Equal((false, 1), (backend.HasMedia, backend.PlayedFiles.Count));
			Says(form, "Couldn't play 1.mp4");
			Assert.Null(form.StopAfterForTests);
		});

		/// <summary>The end of a real video, and a time that is up while one plays. Afterwards nothing keeps Windows awake.</summary>
		[Theory]
		[Trait("Category", "Ffmpeg")]
		[InlineData(true)]
		[InlineData(false)]
		public void InTheRealPlayer_PlaybackStops_AndWindowsMaySleep(bool atTheEnd)
		{
			var clip = Path.Combine(_dir, "first.mp4");
			Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=6", "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", clip);
			var second = Path.Combine(_dir, "second.mp4");
			File.Copy(clip, second);
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			uint awakeBefore = WhatKeepsWindowsAwake();
			for (int start = 0; start < 2; start++)
			{
				StaTestHelper.Run(() =>
				{
					var clock = new MadeUpClock();
					using var form = new MainForm { StopAfterClock = clock };
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => form.IsReady, 60_000));
						if (start == 1)
						{
							// The next start has the volume of the one before.
							Assert.Equal(70, form.VolumeForTests);
							return;
						}
						form.VolumeTrackBarForTests.Value = 70;
						form.SetPlaylistForTests(new[] { clip, second }.Select(path => new VideoFileInfo { FilePath = path, Filename = Path.GetFileName(path), Directory = _dir, DurationMs = 6_000 }).ToArray());
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						var backend = (LibVlcPlaybackBackend)form.PlaybackBackendForTests!;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.Time > 100, 15_000));
						Pick(form, atTheEnd ? "This Video" : "30 Minutes");
						uint awakeWhilePlaying = WhatKeepsWindowsAwake();
						if (!atTheEnd)
						{
							clock.GoOn((30 * 60) - 5);
							Assert.True(WaitUntil(() => backend.SentVolume == 35, 5_000), $"{backend.SentVolume}");
							clock.GoOn(6);
						}
						Assert.True(WaitUntil(() => !backend.HasMedia, 20_000), form.StatusLabelForTests.Text);
						Pump(1_500);
						Assert.False(backend.HasMedia);
						Assert.Equal(0, form.CurrentIndexForTests);
						Says(form, atTheEnd ? "Stopped after first.mp4" : "Stopped after 30 minutes. The place is kept.");
						uint awakeAfter = WhatKeepsWindowsAwake();
						output.WriteLine($"STOP_AFTER end={atTheEnd} awake_before={awakeBefore} while_playing={awakeWhilePlaying} after={awakeAfter}");
						Assert.Equal(awakeBefore, awakeAfter);

						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1, allowResume: false));
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.Time > 100, 15_000));
						Assert.Equal(70, backend.SentVolume);
					}
					finally
					{
						form.Close();
						Application.DoEvents();
					}
				});
			}
		}

		[DllImport("powrprof.dll")]
		private static extern int CallNtPowerInformation(int level, IntPtr input, int inputSize, out uint output, int outputSize);

		/// <summary>The requests of all programs together: 1 for the computer, 2 for the display.</summary>
		private static uint WhatKeepsWindowsAwake()
		{
			const int systemExecutionState = 16;
			Assert.Equal(0, CallNtPowerInformation(systemExecutionState, IntPtr.Zero, 0, out uint state, sizeof(uint)));
			return state;
		}
	}
}
