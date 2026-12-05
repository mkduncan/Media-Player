using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("Smoke")]
	public sealed class SmokeTests
	{
		[Fact]
		[Trait("Category", "Smoke")]
		public void MainForm_Constructor_SetsDefaultsOnStaThread()
		{
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				Assert.Equal(Constants.AppName, form.Text);
				Assert.True(form.MinimumSize.Width >= 900);
				Assert.True(form.MinimumSize.Height >= 600);
			});
		}

		[Fact]
		[Trait("Category", "Smoke")]
		public void MainForm_Show_InitializesWithoutClosing()
		{
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					var deadline = Environment.TickCount64 + 60_000;
					while (Environment.TickCount64 < deadline && !form.IsDisposed && !form.IsReady)
					{
						Application.DoEvents();
						Thread.Sleep(50);
					}

					Assert.False(form.IsDisposed, "MainForm closed during initialization (VLC or database failure).");
					Assert.True(form.IsReady, "MainForm did not finish initializing within 60 seconds.");
				}
				finally
				{
					if (!form.IsDisposed)
					{
						form.Close();
					}
				}
			}, TimeSpan.FromSeconds(90));
		}

		[Fact]
		[Trait("Category", "Smoke")]
		public async Task BuiltExecutable_StartsWithoutImmediateCrash()
		{
			var exePath = ResolveBuiltExecutablePath();
			Assert.True(File.Exists(exePath), $"Expected built executable at {exePath}");

			var isolatedProfile = Path.Combine(Path.GetTempPath(), $"MediaPlayerSmoke_{Guid.NewGuid():N}");
			Directory.CreateDirectory(isolatedProfile);

			var startInfo = new ProcessStartInfo
			{
				FileName = exePath,
				UseShellExecute = false,
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
			};
			startInfo.Environment[AppPaths.DataDirectoryEnvVar] = isolatedProfile;

			using var process = Process.Start(startInfo);
			Assert.NotNull(process);

			// Drain redirected streams asynchronously so the child can never block on a full pipe buffer.
			var stderrTask = process.StandardError.ReadToEndAsync();
			_ = process.StandardOutput.ReadToEndAsync();

			try
			{
				var deadline = Environment.TickCount64 + 20_000;
				var windowSeen = false;
				while (Environment.TickCount64 < deadline)
				{
					process.Refresh();
					if (process.HasExited)
					{
						var completed = await Task.WhenAny(stderrTask, Task.Delay(1_000));
						var stderr = completed == stderrTask ? (await stderrTask).Trim() : string.Empty;
						Assert.True(process.ExitCode == 0,
							$"Application exited immediately with code {process.ExitCode}. Stderr: {stderr}");
						return;
					}

					if (process.MainWindowHandle != IntPtr.Zero)
					{
						windowSeen = true;
						if (process.Responding)
						{
							break;
						}
					}

					await Task.Delay(250);
				}

				process.Refresh();
				Assert.False(process.HasExited, $"Application exited unexpectedly with code {(process.HasExited ? process.ExitCode : -1)}.");
				Assert.True(windowSeen || process.Responding, "Application process did not become responsive within 20 seconds.");
			}
			finally
			{
				EnsureProcessTerminated(process);
				try { Directory.Delete(isolatedProfile, recursive: true); } catch { }
			}
		}

		private static void EnsureProcessTerminated(Process process)
		{
			try
			{
				process.Refresh();
				if (process.HasExited) return;

				if (process.CloseMainWindow() && process.WaitForExit(3_000))
				{
					return;
				}
			}
			catch (InvalidOperationException)
			{
				return;
			}

			try
			{
				process.Refresh();
				if (!process.HasExited)
				{
					process.Kill(entireProcessTree: true);
					process.WaitForExit(10_000);
				}
			}
			catch (InvalidOperationException)
			{
				// Process exited before Kill.
			}
		}

		// The referenced WinExe project's apphost is copied beside the test assembly.
		private static string ResolveBuiltExecutablePath() =>
			Path.Combine(AppContext.BaseDirectory, "MediaPlayer.exe");
	}
}
