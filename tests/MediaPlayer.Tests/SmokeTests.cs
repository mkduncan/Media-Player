using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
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
		public void BuiltExecutable_StartsWithoutImmediateCrash()
		{
			var exePath = ResolveBuiltExecutablePath();
			Assert.True(File.Exists(exePath), $"Expected built executable at {exePath}");

			using var process = Process.Start(new ProcessStartInfo
			{
				FileName = exePath,
				UseShellExecute = true,
				WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
			});
			Assert.NotNull(process);

			try
			{
				Thread.Sleep(4_000);
				if (process.HasExited)
				{
					Assert.True(process.ExitCode == 0,
						$"Application exited immediately with code {process.ExitCode}.");
				}
				else
				{
					Assert.True(process.Responding, "Application process is not responding.");
				}
			}
			finally
			{
				if (!process.HasExited)
				{
					try { process.Kill(entireProcessTree: true); } catch { }
					process.WaitForExit(10_000);
				}
			}
		}

		// The referenced WinExe project's apphost is copied beside the test assembly.
		private static string ResolveBuiltExecutablePath() =>
			Path.Combine(AppContext.BaseDirectory, "MediaPlayer.exe");
	}
}
