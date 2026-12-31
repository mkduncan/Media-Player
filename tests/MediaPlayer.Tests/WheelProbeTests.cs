using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>Temporary: where a step of the wheel goes that comes during the first announcement.</summary>
	[Collection("DiskDatabase")]
	public sealed class WheelProbeTests(ITestOutputHelper output) : PausedVideoTests
	{
		private readonly List<string> _heard = new();

		/// <summary>Another program that listens to the announcements, as a screen reader does. It prints what it hears.</summary>
		private Process StartListener(MainForm form)
		{
			var script = Path.Combine(_dir, "listen.ps1");
			var root = new DirectoryInfo(AppContext.BaseDirectory);
			while (root != null && !File.Exists(Path.Combine(root.FullName, "MediaPlayer.sln"))) root = root.Parent;
			var source = Path.Combine(root!.FullName, "tools", "Test-CleanProfileUia.ps1");
			File.WriteAllText(script, $@"
				$text = [IO.File]::ReadAllText('{source}')
				$from = $text.IndexOf('using System;', $text.IndexOf('Add-Type -ReferencedAssemblies'))
				$types = $text.Substring($from, $text.IndexOf(""`n`""@"", $from) - $from)
				Add-Type -ReferencedAssemblies @('UIAutomationClient', 'UIAutomationTypes') -TypeDefinition $types
				$listener = New-Object UiaNotificationListener ([IntPtr]{form.Handle})
				[Console]::Out.WriteLine('READY')
				while ($true) {{ foreach ($heard in $listener.DrainMessages()) {{ [Console]::Out.WriteLine($heard) }}; Start-Sleep -Milliseconds 20 }}");
			var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
			foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script }) start.ArgumentList.Add(argument);
			var listener = Process.Start(start)!;
			listener.OutputDataReceived += (_, e) => { if (e.Data != null) lock (_heard) _heard.Add(e.Data); };
			listener.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_heard) _heard.Add("error: " + e.Data); };
			listener.BeginOutputReadLine();
			listener.BeginErrorReadLine();
			Assert.True(WaitUntil(() => { lock (_heard) return _heard.Contains("READY"); }, 60_000), "The listener did not start: " + string.Join(" | ", _heard));
			return listener;
		}

		private sealed class WheelCounter : IMessageFilter
		{
			internal int Sum;
			internal int Count;

			public bool PreFilterMessage(ref Message m)
			{
				if (m.Msg != 0x020A) return false;
				Sum += unchecked((short)((long)m.WParam >> 16));
				Count++;
				return false;
			}
		}

		private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

		[DllImport("user32.dll", SetLastError = true)]
		private static extern IntPtr SetWindowsHookExW(int kind, HookProc proc, IntPtr module, uint thread);

		[DllImport("user32.dll")]
		private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

		[DllImport("kernel32.dll")]
		private static extern uint GetCurrentThreadId();

		[Fact]
		public void AStepDuringTheFirstAnnouncement()
		{
			var clip = Path.Combine(_dir, "film.mp4");
			Ffmpeg("-f", "lavfi", "-i", "color=c=0x30B060:s=640x360:r=30:d=120", "-f", "lavfi", "-i", "sine=frequency=440:duration=120",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", clip);
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			var counter = new WheelCounter();
			int takenSum = 0, takenCount = 0, takenElsewhere = 0;
			var elsewhere = new Dictionary<string, int>();
			HookProc onTaken = (code, wParam, lParam) =>
			{
				if (code >= 0 && wParam == 1 && Marshal.ReadInt32(lParam, IntPtr.Size) == 0x020A)
				{
					int delta = unchecked((short)(Marshal.ReadInt64(lParam, IntPtr.Size * 2) >> 16));
					takenSum += delta;
					takenCount++;
					string stack = Environment.StackTrace;
					if (stack.Contains("RaiseAutomationNotification", StringComparison.Ordinal) || stack.Contains("ShowPictureMessage", StringComparison.Ordinal) || stack.Contains("ChangeVolume", StringComparison.Ordinal))
					{
						takenElsewhere += delta;
						elsewhere[stack] = elsewhere.GetValueOrDefault(stack) + 1;
					}
				}
				return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
			};
			StaTestHelper.Run(() =>
			{
				Application.AddMessageFilter(counter);
				using var form = new MainForm();
				form.Show();
				Process? listener = null;
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = clip, Filename = "film.mp4", Directory = _dir, DurationMs = 120_000, FrameRate = 30 } });
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.True(WaitUntil(() => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 100 }, 15_000), "The film does not play.");
					listener = StartListener(form);
					ScreenInput.BringToFront(form);
					Assert.True(WaitUntil(() => ScreenInput.IsForeground(form), 5_000), "The window did not come to the front.");
					ScreenInput.Press(Keys.F11);
					Assert.True(WaitUntil(() => form.IsFullscreenForTests, 3_000));
					ScreenInput.MoveTo(new Point(400, 300));
					int dispatched = 0;
					form.VideoViewForTests.MouseWheel += (_, _) => dispatched++;
					Assert.NotEqual(IntPtr.Zero, SetWindowsHookExW(3, onTaken, IntPtr.Zero, GetCurrentThreadId()));
					Pump(4_000);
					// Ten steps in pieces, one every millisecond, so that some come while the first announcement is made.
					form.VolumeBarForTests.Value = 20;
					Pump(300);
					int before = form.VolumeForTests;
					ScreenInput.Wheel(120);
					long sent = 120;
					var hand = new Thread(() =>
					{
						for (int i = 0; i < 135; i++) { ScreenInput.Wheel(8); sent += 8; Thread.Sleep(1); }
					});
					hand.Start();
					WaitUntil(() => !hand.IsAlive, 5_000);
					Pump(800);
					output.WriteLine($"WHEEL_PROBE sent={sent} taken={takenSum} in {takenCount} elsewhere={takenElsewhere} filter={counter.Sum} in {counter.Count} dispatched={dispatched} volume={before}->{form.VolumeForTests}");
					foreach (var (stack, count) in elsewhere.Take(2)) output.WriteLine($"WHEEL_STACK {count} times " + stack);
					lock (_heard) output.WriteLine("WHEEL_HEARD " + string.Join(" | ", _heard));
				}
				finally
				{
					listener?.Kill();
					form.Close();
					Application.DoEvents();
				}
			}, TimeSpan.FromMinutes(3));
			GC.KeepAlive(onTaken);
			Assert.Equal(1_200, counter.Sum);
		}
	}
}
