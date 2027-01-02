using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>
	/// Windows' own media controls, asked from another program as the lock screen and the volume window ask them, and the
	/// media keys as the keyboard sends them.
	/// </summary>
	[Collection("DiskDatabase")]
	[Trait("Category", "Ffmpeg")]
	public sealed class WindowsMediaControls121Tests(ITestOutputHelper output) : PausedVideoTests
	{
		private void WithThreeFilms(Action<MainForm, IPlaybackBackend, MediaSessions> check)
		{
			var clips = Enumerable.Range(1, 3).Select(number => Path.Combine(_dir, $"Film {number} ä.mp4")).ToArray();
			Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=60", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", clips[0]);
			File.Copy(clips[0], clips[1]);
			Ffmpeg("-i", clips[0], "-t", "30", "-c", "copy", clips[2]);
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			using var sessions = new MediaSessions();
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					Assert.Empty(sessions.List());
					form.SetPlaylistForTests(clips.Select((clip, index) => new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = _dir, DurationMs = index == 2 ? 30_000 : 60_000, FrameRate = 30 }).ToArray());
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 100, Length: > 0 }, 15_000), "The film does not play.");
					check(form, form.PlaybackBackendForTests!, sessions);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			}, TimeSpan.FromMinutes(4));
		}

		private static bool Plays(MainForm form, int index) =>
			form.CurrentIndexForTests == index && form.PlaybackBackendForTests is { IsPlaying: true, Time: > 0 };

		[Fact]
		public void Windows_ListsOneSession_AndItsButtonsTakeEffectAtOnce()
		{
			WithThreeFilms((form, backend, sessions) =>
			{
				Pump(500);
				var session = Assert.Single(sessions.List());
				Assert.Equal("Film 1 ä.mp4", session.Title);
				Assert.Equal("Playing", session.Status);
				Assert.InRange(session.LengthMs, 59_000, 61_000);
				Assert.InRange(session.PositionMs, 0, backend.Time + 500);

				var pauses = new List<double>();
				for (int i = 0; i < 10; i++)
				{
					long asked = sessions.Press("pause");
					Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000), "The pause of Windows did nothing.");
					pauses.Add(TimeSpan.FromTicks(DateTime.UtcNow.Ticks - asked).TotalMilliseconds);
					Assert.True(WaitUntil(() => Assert.Single(sessions.List()).Status == "Paused", 3_000));
					sessions.Press("play");
					Assert.True(WaitUntil(() => backend.IsPlaying, 5_000), "The play of Windows did nothing.");
					Assert.True(WaitUntil(() => Assert.Single(sessions.List()).Status == "Playing", 3_000));
				}
				output.WriteLine($"MEDIA_CONTROLS_PAUSE_MS {string.Join(" ", pauses.Select(ms => ms.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)))}");
				Assert.All(pauses, ms => Assert.InRange(ms, 0, 500));

				// The place that Windows shows follows a jump.
				backend.Time = 40_000;
				Assert.True(WaitUntil(() => Assert.Single(sessions.List()).PositionMs > 38_000, 7_000));

				// A press is one step, and the session is still one after a new engine.
				foreach (var (button, index) in new[] { ("next", 1), ("next", 2), ("previous", 1) })
				{
					sessions.Press(button);
					Assert.True(WaitUntil(() => Plays(form, index), 10_000), $"{button} did not come to film {index + 1}.");
					Pump(1_000);
					Assert.Equal(index, form.CurrentIndexForTests);
				}
				StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(VideoRotation.Rotate180), TimeSpan.FromSeconds(30));
				Assert.True(WaitUntil(() => Plays(form, 1), 15_000));
				Assert.True(WaitUntil(() => sessions.List() is [{ Title: "Film 2 ä.mp4", Status: "Playing" }], 3_000), string.Join("; ", sessions.List()));

				sessions.Press("stop");
				Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { HasMedia: false }, 5_000), "The stop of Windows did nothing.");
				Assert.True(WaitUntil(() => sessions.List() is [{ Title: "Film 2 ä.mp4", Status: "Stopped" }], 3_000), string.Join("; ", sessions.List()));
				form.SetShowInWindowsMediaControlsForTests(false);
				Assert.True(WaitUntil(() => sessions.List().Count == 0, 3_000), string.Join("; ", sessions.List()));
				form.SetShowInWindowsMediaControlsForTests(true);
				Assert.True(WaitUntil(() => sessions.List() is [{ Title: "Film 2 ä.mp4", Status: "Stopped" }], 3_000), string.Join("; ", sessions.List()));
				sessions.Press("play");
				Assert.True(WaitUntil(() => Plays(form, 1), 10_000), "Play after Stop did nothing.");

				// Another film plays and stops while Windows shows nothing. Windows gets the name of that one, not of the one before.
				form.SetShowInWindowsMediaControlsForTests(false);
				StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(2, allowResume: false));
				Assert.True(WaitUntil(() => Plays(form, 2), 10_000));
				StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
				Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { HasMedia: false }, 5_000));
				Assert.Empty(sessions.List());
				form.SetShowInWindowsMediaControlsForTests(true);
				Assert.True(WaitUntil(() => sessions.List() is [{ Title: "Film 3 ä.mp4", Status: "Stopped", LengthMs: > 29_000 and < 31_000 }], 3_000), string.Join("; ", sessions.List()));
			});
		}

		[Fact]
		public void MediaKeys_AreOneStepEach_BehindAnotherProgram_AndEndWithTheSetting()
		{
			WithThreeFilms((form, backend, sessions) =>
			{
				using var other = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = false })!;
				try
				{
					other.WaitForInputIdle(10_000);
					Assert.True(WaitUntil(() => !ScreenInput.IsForeground(form), 10_000), "The other program did not come to the front.");
					// Windows gives the key to the program that it lists as playing. On a busy computer that takes it a moment.
					int looks = 0;
					var clock = Stopwatch.StartNew();
					Assert.True(WaitUntil(() => { looks++; return sessions.List() is [{ Status: "Playing" }]; }, 10_000), string.Join("; ", sessions.List()));
					output.WriteLine($"MEDIA_KEYS_LISTED looks={looks} ms={clock.ElapsedMilliseconds}");
					foreach (var (key, index) in new[] { (Keys.MediaNextTrack, 1), (Keys.MediaNextTrack, 2), (Keys.MediaPreviousTrack, 1) })
					{
						ScreenInput.Press(key);
						Assert.True(WaitUntil(() => Plays(form, index), 10_000), $"{key} did not come to film {index + 1}, it is {form.CurrentIndexForTests + 1}.");
						Pump(1_500);
						Assert.Equal(index, form.CurrentIndexForTests);
						Assert.False(ScreenInput.IsForeground(form));
					}
					ScreenInput.Press(Keys.MediaPlayPause);
					Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: false }, 5_000), "The key did not pause.");
					Pump(1_500);
					Assert.False(form.PlaybackBackendForTests!.IsPlaying);

					// Also one step when the program itself is in front and sees the key too.
					ScreenInput.BringToFront(form);
					Assert.True(WaitUntil(() => ScreenInput.IsForeground(form), 5_000));
					ScreenInput.Press(Keys.MediaNextTrack);
					Assert.True(WaitUntil(() => Plays(form, 2), 10_000));
					Pump(1_500);
					Assert.Equal(2, form.CurrentIndexForTests);

					form.SetShowInWindowsMediaControlsForTests(false);
					Assert.True(WaitUntil(() => sessions.List().Count == 0, 3_000), string.Join("; ", sessions.List()));
					ScreenInput.Press(Keys.MediaPreviousTrack);
					Assert.True(WaitUntil(() => Plays(form, 1), 10_000), "The key does not work in the program.");
					Pump(1_500);
					Assert.Equal(1, form.CurrentIndexForTests);
					Assert.Empty(sessions.List());
				}
				finally
				{
					other.Kill();
				}

				form.SetShowInWindowsMediaControlsForTests(true);
				Assert.True(WaitUntil(() => sessions.List() is [{ Title: "Film 2 ä.mp4" }], 3_000), string.Join("; ", sessions.List()));
			});
		}

		[System.Runtime.InteropServices.DllImport("user32.dll")]
		private static extern IntPtr GetForegroundWindow();

		[System.Runtime.InteropServices.DllImport("user32.dll")]
		private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

		[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
		private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);

		private static string Front()
		{
			var window = GetForegroundWindow();
			if (window == IntPtr.Zero) return "none";
			var name = new System.Text.StringBuilder(128);
			_ = GetClassName(window, name, 128);
			_ = GetWindowThreadProcessId(window, out uint id);
			try { return $"{name}({Process.GetProcessById((int)id).ProcessName})"; }
			catch (ArgumentException) { return $"{name}(gone)"; }
		}

		[Fact]
		public void Probe_TheFirstKey()
		{
			WithThreeFilms((form, backend, sessions) =>
			{
				using var other = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = false })!;
				try
				{
					other.WaitForInputIdle(10_000);
					Assert.True(WaitUntil(() => !ScreenInput.IsForeground(form), 10_000));
					var atOnce = Front();
					Assert.True(WaitUntil(() => sessions.List() is [{ Status: "Playing" }], 10_000));
					var before = Front();
					long pressedAt = Environment.TickCount64;
					ScreenInput.Press(Keys.MediaNextTrack);
					var after = Front();
					bool came = WaitUntil(() => Plays(form, 1), 6_000);
					var line = $"PROBE_KEY came={came} ms={Environment.TickCount64 - pressedAt} front_at_once={atOnce} before={before} after={after} now={Front()} pressed_at={pressedAt} events={string.Join(",", MainForm.PressedForProbe)} index={form.CurrentIndexForTests} sessions={string.Join(";", sessions.List())}";
					if (!came)
					{
						ScreenInput.Press(Keys.MediaNextTrack);
						bool second = WaitUntil(() => form.CurrentIndexForTests != 0, 6_000);
						line += $" SECOND came={second} events={string.Join(",", MainForm.PressedForProbe)} index={form.CurrentIndexForTests}";
					}
					output.WriteLine(line);
				}
				finally
				{
					other.Kill();
				}
			});
		}

		[Fact]
		public void WithoutTheControlsOfWindows_TheProgramPlaysAndTakesTheKeys()
		{
			StaTestHelper.Run(() =>
			{
				using var window = new Form();
				Assert.Null(WindowsMediaControls.TryCreate(window.Handle, _ => { }, "Windows.Media.NotOnThisComputer"));
			});
			using var missing = WindowsMediaControls.UseMissingClassForTests();
			WithThreeFilms((form, backend, sessions) =>
			{
				Pump(500);
				Assert.False(form.HasWindowsMediaControlsForTests);
				Assert.Empty(sessions.List());
				ScreenInput.BringToFront(form);
				Assert.True(WaitUntil(() => ScreenInput.IsForeground(form), 5_000));
				ScreenInput.Press(Keys.MediaPlayPause);
				Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000), "The key did not pause.");
				form.FilterSearchTextBoxForTests.Focus();
				Assert.True(form.FilterSearchTextBoxForTests.Focused);
				ScreenInput.Press(Keys.MediaPlayPause);
				Assert.True(WaitUntil(() => backend.IsPlaying, 5_000), "The key does not work from the search box.");
				Assert.Empty(form.FilterSearchTextBoxForTests.Text);
			});
		}

		internal sealed record Session(string App, string Title, string Status, long PositionMs, long LengthMs);

		/// <summary>Windows PowerShell can use the interfaces of Windows directly, and is another program.</summary>
		internal sealed class MediaSessions : IDisposable
		{
			private const string Script = @"
				$ErrorActionPreference = 'Stop'
				[Console]::OutputEncoding = [Text.Encoding]::UTF8
				Add-Type -AssemblyName System.Runtime.WindowsRuntime
				$ns = 'Windows.Media.Control.GlobalSystemMediaTransportControlsSession'
				$managerType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
				$propertiesType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties, Windows.Media.Control, ContentType = WindowsRuntime]
				$asTask = @([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
				function Wait-Result($operation, $type) { $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation)); [void]$task.Wait(10000); $task.Result }
				$manager = Wait-Result ($managerType::RequestAsync()) $managerType
				[Console]::WriteLine('READY')
				while ($null -ne ($line = [Console]::In.ReadLine())) {
					$sessions = @($manager.GetSessions())
					if ($line -eq 'list') {
						foreach ($s in $sessions) {
							$p = Wait-Result ($s.TryGetMediaPropertiesAsync()) $propertiesType
							$t = $s.GetTimelineProperties()
							[Console]::WriteLine((@('SESSION', $s.SourceAppUserModelId, $p.Title, $s.GetPlaybackInfo().PlaybackStatus, [long]$t.Position.TotalMilliseconds, [long]$t.EndTime.TotalMilliseconds) -join ""`t""))
						}
						[Console]::WriteLine('END')
						continue
					}
					$ticks = [DateTime]::UtcNow.Ticks
					$operation = switch ($line) {
						'pause' { $sessions[0].TryPauseAsync() }
						'play' { $sessions[0].TryPlayAsync() }
						'next' { $sessions[0].TrySkipNextAsync() }
						'previous' { $sessions[0].TrySkipPreviousAsync() }
						'stop' { $sessions[0].TryStopAsync() }
					}
					[void](Wait-Result $operation ([bool]))
					[Console]::WriteLine(""DONE`t$ticks"")
				}";

			private readonly Process _process;

			internal MediaSessions()
			{
				var start = new ProcessStartInfo("powershell.exe")
				{
					UseShellExecute = false,
					CreateNoWindow = true,
					RedirectStandardInput = true,
					RedirectStandardOutput = true,
					StandardOutputEncoding = Encoding.UTF8
				};
				foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)) }) start.ArgumentList.Add(argument);
				_process = Process.Start(start)!;
				Assert.Equal("READY", Read());
			}

			internal List<Session> List()
			{
				_process.StandardInput.WriteLine("list");
				var sessions = new List<Session>();
				while (Read() is { } line && line != "END")
				{
					var parts = line.Split('\t');
					sessions.Add(new Session(parts[1], parts[2], parts[3], long.Parse(parts[4]), long.Parse(parts[5])));
				}
				return sessions;
			}

			/// <summary>Presses a button of the only session. Gives the time just before, in ticks of UTC.</summary>
			internal long Press(string button)
			{
				_process.StandardInput.WriteLine(button);
				return long.Parse(Read()!.Split('\t')[1]);
			}

			// The window has to go on working meanwhile, because it answers what the other program asks.
			private string? Read()
			{
				var line = _process.StandardOutput.ReadLineAsync();
				Assert.True(WaitUntil(() => line.IsCompleted, 60_000), "The other program does not answer.");
				return line.Result;
			}

			public void Dispose()
			{
				_process.Kill();
				_process.Dispose();
			}
		}
	}
}
