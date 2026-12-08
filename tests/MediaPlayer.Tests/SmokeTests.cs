using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
			var isolatedProfile = CreateIsolatedProfileDir();
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(isolatedProfile);
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					Assert.Equal(Constants.AppName, form.Text);
					Assert.True(form.MinimumSize.Width >= 900);
					Assert.True(form.MinimumSize.Height >= 600);
				});
			}
			finally
			{
				CleanupIsolatedProfileDir(isolatedProfile);
			}
		}

		[Fact]
		[Trait("Category", "Smoke")]
		public void MainForm_Show_InitializesWithoutClosing()
		{
			var isolatedProfile = CreateIsolatedProfileDir();
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(isolatedProfile);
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
						Assert.True(File.Exists(Path.Combine(isolatedProfile, "playlist.db")),
							"Expected MainForm to initialize playlist.db inside the isolated data directory.");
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
			finally
			{
				CleanupIsolatedProfileDir(isolatedProfile);
			}
		}

		[Fact]
		[Trait("Category", "Smoke")]
		public async Task BuiltExecutable_StartsReachesReadyAndShutsDownCleanly()
		{
			var exePath = ResolveBuiltExecutablePath();
			Assert.True(File.Exists(exePath), $"Expected built executable at {exePath}");

			var isolatedProfile = CreateIsolatedProfileDir();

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
				var deadline = Environment.TickCount64 + 60_000;
				var mainWindowHwnd = IntPtr.Zero;
				var readyLogged = false;
				var playlistDbCreated = false;
				var logPath = Path.Combine(isolatedProfile, "Logs", "app.log");
				var playlistDbPath = Path.Combine(isolatedProfile, "playlist.db");

				while (Environment.TickCount64 < deadline)
				{
					process.Refresh();
					if (process.HasExited)
					{
						var completed = await Task.WhenAny(stderrTask, Task.Delay(1_000));
						var stderr = completed == stderrTask ? (await stderrTask).Trim() : string.Empty;
						Assert.Fail(
							$"Built executable exited early (code {process.ExitCode}) before reaching ready state. Stderr: {stderr}");
					}

					if (mainWindowHwnd == IntPtr.Zero)
					{
						mainWindowHwnd = FindVisibleMainWindow(process.Id);
					}

					if (!playlistDbCreated && File.Exists(playlistDbPath))
					{
						playlistDbCreated = true;
					}

					if (!readyLogged && File.Exists(logPath) && ReadLogTextShared(logPath).Contains("MainForm ready", StringComparison.Ordinal))
					{
						readyLogged = true;
					}

					if (mainWindowHwnd != IntPtr.Zero && process.Responding && playlistDbCreated && readyLogged)
					{
						break;
					}

					await Task.Delay(250);
				}

				process.Refresh();
				var logSnapshot = File.Exists(logPath) ? ReadLogTextShared(logPath) : "(no app.log)";
				Assert.False(process.HasExited, $"Application exited unexpectedly with code {(process.HasExited ? process.ExitCode : -1)}.");
				Assert.True(mainWindowHwnd != IntPtr.Zero && process.Responding, $"Built executable did not show a responsive main window within 60 seconds. Log: {logSnapshot}");
				Assert.True(playlistDbCreated, $"Built executable did not create playlist.db inside the isolated data directory. Log: {logSnapshot}");
				Assert.True(readyLogged, $"Built executable did not reach MainForm.IsReady ('MainForm ready') within 60 seconds. Log: {logSnapshot}");

				// Verify graceful shutdown writes settings.json inside the isolated directory and exits with code 0.
				Assert.True(PostMessage(mainWindowHwnd, WmClose, IntPtr.Zero, IntPtr.Zero), "Failed to send WM_CLOSE to the built executable.");
				Assert.True(process.WaitForExit(15_000), "Built executable did not shut down cleanly within 15 seconds.");
				Assert.Equal(0, process.ExitCode);
				Assert.True(File.Exists(Path.Combine(isolatedProfile, "settings.json")),
					"Expected clean shutdown to persist settings.json inside the isolated data directory.");
			}
			finally
			{
				EnsureProcessTerminated(process);
				CleanupIsolatedProfileDir(isolatedProfile);
			}
		}

		private static string CreateIsolatedProfileDir()
		{
			var path = Path.Combine(Path.GetTempPath(), $"MediaPlayerSmoke_{Guid.NewGuid():N}");
			Directory.CreateDirectory(path);
			return path;
		}

		private static void CleanupIsolatedProfileDir(string path)
		{
			PersistentDiskDatabase.CloseAllForCacheDirectory(Path.Combine(path, "DiskCache"));
			Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
			try { Directory.Delete(path, recursive: true); } catch { }
		}

		private static string ReadLogTextShared(string path)
		{
			try
			{
				using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				using var reader = new StreamReader(stream);
				return reader.ReadToEnd();
			}
			catch (IOException)
			{
				return string.Empty;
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

		// Allows CI to point the smoke test at the published single-file executable via MEDIAPLAYER_SMOKE_EXE_PATH.
		internal static string ResolveBuiltExecutablePath(string? overridePath = null)
		{
			var raw = overridePath ?? Environment.GetEnvironmentVariable("MEDIAPLAYER_SMOKE_EXE_PATH");
			if (!string.IsNullOrWhiteSpace(raw))
			{
				var trimmed = raw.Trim();
				if (Path.IsPathRooted(trimmed))
				{
					return Path.GetFullPath(trimmed);
				}

				var fromCwd = Path.GetFullPath(trimmed);
				if (File.Exists(fromCwd))
				{
					return fromCwd;
				}

				var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
				var fromRepoRoot = Path.GetFullPath(Path.Combine(repoRoot, trimmed));
				return File.Exists(fromRepoRoot) ? fromRepoRoot : fromCwd;
			}
			return Path.Combine(AppContext.BaseDirectory, "MediaPlayer.exe");
		}

		[Fact]
		public void ResolveBuiltExecutablePath_ResolvesAbsoluteAndRepoRelativeOverrides()
		{
			var repoRelative = Path.Combine("src", "MediaPlayer", "MediaPlayer.csproj");
			var resolvedRelative = ResolveBuiltExecutablePath(repoRelative);
			Assert.True(Path.IsPathRooted(resolvedRelative));
			Assert.True(File.Exists(resolvedRelative), $"Expected repo-relative path to resolve: {resolvedRelative}");

			var resolvedAbsolute = ResolveBuiltExecutablePath(resolvedRelative);
			Assert.Equal(resolvedRelative, resolvedAbsolute, StringComparer.OrdinalIgnoreCase);
		}

		private const uint WmClose = 0x0010;

		private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

		[DllImport("user32.dll")]
		private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

		[DllImport("user32.dll")]
		private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

		[DllImport("user32.dll")]
		private static extern bool IsWindowVisible(IntPtr hWnd);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

		[DllImport("user32.dll")]
		private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

		private static IntPtr FindVisibleMainWindow(int processId)
		{
			var found = IntPtr.Zero;
			EnumWindows((hWnd, _) =>
			{
				GetWindowThreadProcessId(hWnd, out var windowPid);
				if (windowPid == (uint)processId && IsWindowVisible(hWnd))
				{
					var buffer = new StringBuilder(256);
					if (GetWindowText(hWnd, buffer, buffer.Capacity) > 0 &&
						buffer.ToString().Contains(Constants.AppName, StringComparison.Ordinal))
					{
						found = hWnd;
						return false;
					}
				}
				return true;
			}, IntPtr.Zero);
			return found;
		}
	}
}
