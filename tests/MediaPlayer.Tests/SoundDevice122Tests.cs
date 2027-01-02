using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>The sound comes from the device that the user picked. The devices are made up, because the test machines have none.</summary>
	[Collection("DiskDatabase")]
	public sealed class SoundDevice122Tests(ITestOutputHelper output) : PausedVideoTests
	{
		private static readonly SoundDevice Tv = new("{0.0.0.00000000}.{11111111-1111-1111-1111-111111111111}", "Living Room & TV (HDMI)");
		private static readonly SoundDevice Headset = new("{0.0.0.00000000}.{22222222-2222-2222-2222-222222222222}", "Headset");

		/// <summary>A window with a made-up player, and the list of devices that it finds.</summary>
		private static void WithFakePlayer(UserSettings? settings, List<SoundDevice> devices, Action<MainForm, FakePlaybackBackend> check)
		{
			StaTestHelper.Run(() =>
			{
				using var backend = new FakePlaybackBackend { Length = 100_000 };
				using var form = new MainForm { SkipFileExistenceCheckForTests = true, ListSoundDevices = () => { lock (devices) return devices.ToList(); } };
				form.InitializeForTestsWithBackend(backend);
				form.Show();
				if (settings != null) form.ApplyUserSettingsForTests(settings);
				form.SoundDeviceTimerForTests.Interval = 40;
				form.SetPlaylistForTests(Enumerable.Range(1, 3).Select(n => new VideoFileInfo { FilePath = $@"C:\media\{n}.mp4", Filename = $"{n}.mp4", Directory = @"C:\media", DurationMs = 100_000 }).ToArray());
				check(form, backend);
			});
		}

		private static List<(string Text, bool Checked, bool Enabled)> Menu(MainForm form)
		{
			form.PopulateSoundDeviceMenuForTests();
			return form.SoundDeviceMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().Select(item => (item.Text!, item.Checked, item.Enabled)).ToList();
		}

		private static void Pick(MainForm form, string text)
		{
			form.PopulateSoundDeviceMenuForTests();
			form.SoundDeviceMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == text).PerformClick();
		}

		[Fact]
		public void ThePickedDevice_IsSentToVlc_AndHoldsForTheNextVideoAndAfterARestart()
		{
			var devices = new List<SoundDevice> { Headset, Tv };
			UserSettings saved = null!;
			WithFakePlayer(null, devices, (form, backend) =>
			{
				StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
				Assert.Equal(new[] { ("Windows' Default Device", true, true), ("Headset", false, true), ("Living Room && TV (HDMI)", false, true) }, Menu(form));
				Assert.Equal("", backend.SoundDeviceId);

				Pick(form, "Living Room && TV (HDMI)");
				Assert.True(WaitUntil(() => backend.SoundDeviceId == Tv.Id, 5_000));
				Assert.Equal("Sound device: Living Room & TV (HDMI)", form.StatusLabelForTests.Text);
				Assert.Equal(new[] { ("Windows' Default Device", false, true), ("Headset", false, true), ("Living Room && TV (HDMI)", true, true) }, Menu(form));

				var atOpening = "";
				backend.OpenShouldSucceed = _ =>
				{
					atOpening = backend.SoundDeviceId;
					return true;
				};
				StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
				Assert.Equal(Tv.Id, atOpening);
				saved = form.BuildUserSettingsSnapshotForTests();
			});

			Assert.Equal((Tv.Id, Tv.Name), (saved.SoundDeviceId, saved.SoundDeviceName));
			WithFakePlayer(saved, devices, (form, backend) =>
			{
				var atOpening = "";
				backend.OpenShouldSucceed = _ =>
				{
					atOpening = backend.SoundDeviceId;
					return true;
				};
				StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
				Assert.Equal(Tv.Id, atOpening);
				Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Playing: 1.mp4", 5_000), form.StatusLabelForTests.Text);

				Pick(form, "Windows' Default Device");
				Assert.True(WaitUntil(() => backend.SoundDeviceId == "", 5_000));
				Assert.Equal("", form.BuildUserSettingsSnapshotForTests().SoundDeviceId);
				Assert.False(form.SoundDeviceTimerForTests.Enabled);
			});
		}

		[Fact]
		public void ADeviceThatGoesAway_LeavesTheFilmPlaying_AndTheSoundReturnsWithIt()
		{
			var devices = new List<SoundDevice> { Headset, Tv };
			WithFakePlayer(new UserSettings { SoundDeviceId = Tv.Id, SoundDeviceName = Tv.Name }, devices, (form, backend) =>
			{
				StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
				backend.Time = 30_000;
				backend.TimeWrites.Clear();
				backend.SoundDeviceWrites.Clear();

				for (int round = 0; round < 3; round++)
				{
					lock (devices) devices.Remove(Tv);
					Assert.True(WaitUntil(() => backend.SoundDeviceId == "", 5_000));
					Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Living Room & TV (HDMI) is not connected. The sound comes from Windows' default device until it is back.", 5_000), form.StatusLabelForTests.Text);
					Assert.Equal(new[] { ("Windows' Default Device", false, true), ("Headset", false, true), ("Living Room && TV (HDMI) (not connected)", true, false) }, Menu(form));
					// The choice is kept meanwhile, also for the next start.
					Assert.Equal(Tv.Id, form.BuildUserSettingsSnapshotForTests().SoundDeviceId);

					lock (devices) devices.Add(Tv);
					Assert.True(WaitUntil(() => backend.SoundDeviceId == Tv.Id, 5_000));
					Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Living Room & TV (HDMI) is connected again and plays the sound.", 5_000), form.StatusLabelForTests.Text);
				}

				Pump(200);
				Assert.Equal(new[] { "", Tv.Id, "", Tv.Id, "", Tv.Id }, backend.SoundDeviceWrites);
				Assert.True(backend.IsPlaying);
				Assert.Empty(backend.TimeWrites);
				Assert.Equal(0, backend.PauseCalls);
				Assert.Single(backend.PlayedFiles);
			});
		}

		[Fact]
		public void ADeviceThatIsNotThereAtTheStart_IsSaid_AndOneAtAnotherPortIsFoundByItsName()
		{
			var devices = new List<SoundDevice> { Headset };
			WithFakePlayer(new UserSettings { SoundDeviceId = Tv.Id, SoundDeviceName = Tv.Name }, devices, (form, backend) =>
			{
				StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
				Assert.Equal("", backend.SoundDeviceId);
				Assert.True(WaitUntil(() => form.StatusLabelForTests.Text!.StartsWith("Living Room & TV (HDMI) is not connected.", StringComparison.Ordinal), 5_000), form.StatusLabelForTests.Text);
				// It is said once, not with every video.
				StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
				Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Playing: 2.mp4", 5_000), form.StatusLabelForTests.Text);
				Assert.False(WaitUntil(() => form.StatusLabelForTests.Text != "Playing: 2.mp4", 300), form.StatusLabelForTests.Text);

				var elsewhere = Tv with { Id = Tv.Id.Replace('1', '3') };
				lock (devices) devices.Add(elsewhere);
				Assert.True(WaitUntil(() => backend.SoundDeviceId == elsewhere.Id, 5_000));
				Assert.Equal(elsewhere.Id, form.BuildUserSettingsSnapshotForTests().SoundDeviceId);

				// And again, before the program looked.
				var third = Tv with { Id = Tv.Id.Replace('1', '5') };
				lock (devices) devices[devices.IndexOf(elsewhere)] = third;
				Assert.True(WaitUntil(() => backend.SoundDeviceId == third.Id, 5_000));

				// Two with the same name: nobody can say which one was meant.
				lock (devices)
				{
					devices.Clear();
					devices.Add(Tv);
					devices.Add(Tv with { Id = Tv.Id.Replace('1', '4') });
				}
				Assert.True(WaitUntil(() => backend.SoundDeviceId == "", 5_000));
			});
		}

		[Fact]
		public void TheDevicesOfThisComputer_HaveAnIdAndAName()
		{
			var devices = SoundDevices.List();
			output.WriteLine($"{devices.Count} sound devices: {string.Join("; ", devices.Select(device => device.Name))}");
			Assert.All(devices, device => Assert.False(device.IsDefault || string.IsNullOrWhiteSpace(device.Name)));
			Assert.Equal(devices.Count, devices.Select(device => device.Id).Distinct().Count());
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void InTheRealPlayer_TheChoiceSurvivesAnEngineRestartTheNextVideoAndARestart()
		{
			var clip = MakeFilm(20);
			var second = Path.Combine(_dir, "second.mp4");
			File.Copy(clip, second);
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			for (int start = 0; start < 2; start++)
			{
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm { ListSoundDevices = () => new[] { Headset, Tv } };
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => form.IsReady, 60_000));
						form.SetPlaylistForTests(new[] { clip, second }.Select(path => new VideoFileInfo { FilePath = path, Filename = Path.GetFileName(path), Directory = _dir, DurationMs = 20_000 }).ToArray());
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						Assert.True(WaitUntil(() => Plays(form), 15_000));
						if (start == 0)
						{
							Assert.Equal("", Sent(form));
							Pick(form, "Living Room && TV (HDMI)");
							Assert.True(WaitUntil(() => Sent(form) == Tv.Id, 5_000));
						}
						Assert.Equal(Tv.Id, Sent(form));

						StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(start == 0 ? VideoRotation.Rotate180 : VideoRotation.Rotate0), TimeSpan.FromSeconds(30));
						Assert.Equal(1, form.EngineReinitCountForTests);
						Assert.True(WaitUntil(() => Plays(form), 15_000));
						Assert.Equal(Tv.Id, Sent(form));

						StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
						Assert.True(WaitUntil(() => form.CurrentIndexForTests == 1 && Plays(form), 15_000));
						Assert.Equal(Tv.Id, Sent(form));
					}
					finally
					{
						form.Close();
						Application.DoEvents();
					}
				});
			}
		}

		/// <summary>On a computer with sound devices the changes go through them, so that the time holds for real ones too.</summary>
		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void TwentyChangesWhileAFilmPlays_KeepThePlaceWithin200Ms()
		{
			var clip = MakeFilm(40);
			var real = SoundDevices.List();
			var devices = real.Count > 0 ? real : new[] { Headset, Tv };
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm { ListSoundDevices = () => devices };
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = 40_000 } });
					form.ToggleMuteForTests();
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.True(WaitUntil(() => Plays(form), 15_000));
					var backend = (LibVlcPlaybackBackend)form.PlaybackBackendForTests!;

					// How far the film is ahead of the clock. VLC tells the time a few times a second, and a busy computer hears it
					// late, so the best one of each part counts.
					var clock = Stopwatch.StartNew();
					var ahead = new List<long>();
					backend.TimeChanged += (_, timeMs) =>
					{
						lock (ahead) ahead.Add(timeMs - clock.ElapsedMilliseconds);
					};
					long Best()
					{
						lock (ahead) ahead.Clear();
						Pump(1_000);
						lock (ahead) return ahead.Count > 0 ? ahead.Max() : long.MinValue;
					}
					long before = Best();
					var moved = new List<long>();
					for (int change = 0; change < 20; change++)
					{
						var wanted = change % (devices.Count + 1) == devices.Count ? SoundDevice.Default : devices[change % (devices.Count + 1)];
						form.SelectSoundDevice(wanted);
						Assert.True(WaitUntil(() => Sent(form) == wanted.Id, 5_000));
						moved.Add(Best() - before);
					}
					output.WriteLine($"SOUND_DEVICE_CHANGES devices={real.Count} moved_ms={string.Join(",", moved)}");
					Assert.All(moved, ms => Assert.InRange(ms, -200, 200));
					Assert.True(backend.IsPlaying);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		private static string Sent(MainForm form) => ((LibVlcPlaybackBackend)form.PlaybackBackendForTests!).SentSoundDeviceId;

		private static bool Plays(MainForm form) => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 100 };

		private string MakeFilm(int seconds)
		{
			var clip = Path.Combine(_dir, "first.mp4");
			Ffmpeg("-f", "lavfi", "-i", $"testsrc2=s=320x180:r=30:d={seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", clip);
			return clip;
		}
	}
}
