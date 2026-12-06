using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MediaPlayer
{
	public static class Program
	{
		private static Mutex? _singleInstanceMutex;
		private static int _errorDialogOpen;

		[STAThread]
		public static void Main(string[] args)
		{
			InitializeLogging();

			var launchPaths = args.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();
			var instanceName = BuildSingleInstanceName(
				GetUserSuffix(),
				Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar));

			bool createdNew;
			try
			{
				createdNew = AcquireSingleInstanceMutex(instanceName, out _singleInstanceMutex);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
			{
				Logger.Log(Logger.Level.Warning, $"Single-instance enforcement failed: {ex.Message}");
				createdNew = true;
			}

			if (!createdNew)
			{
				// Let the running instance come to the foreground, then hand it our files.
				AllowSetForegroundWindow(AsfwAny);
				if (!SingleInstanceChannel.TrySend(instanceName, launchPaths, TimeSpan.FromSeconds(3)))
				{
					MessageBox.Show($"{Constants.AppName} is already running.",
						Constants.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
				}
				Logger.Shutdown();
				return;
			}

			Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
			Application.ThreadException += (_, e) => ReportUnhandledException(e.Exception);
			AppDomain.CurrentDomain.UnhandledException += (_, e) =>
				Logger.Log(Logger.Level.Critical, $"Unhandled exception (terminating: {e.IsTerminating}): {e.ExceptionObject}");
			TaskScheduler.UnobservedTaskException += (_, e) =>
			{
				Logger.Log(Logger.Level.Error, $"Unobserved task exception: {e.Exception}");
				e.SetObserved();
			};

			Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
			Application.EnableVisualStyles();
			Application.SetCompatibleTextRenderingDefault(false);
			try
			{
				using var form = new MainForm(launchPaths);
				using var channel = SingleInstanceChannel.Listen(instanceName, form.OpenFromAnotherInstance);
				Application.Run(form);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Critical, $"Application crashed: {ex}");
				MessageBox.Show($"{Constants.AppName} has to close because of an unexpected error.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
					Constants.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
			finally
			{
				try
				{
					_singleInstanceMutex?.ReleaseMutex();
				}
				catch (ApplicationException)
				{
					// Not owned (creation fell back to unowned); nothing to release.
				}
				_singleInstanceMutex?.Dispose();
				Logger.Shutdown();
			}
		}

		/// <summary>Logs an exception that escaped a UI event handler and tells the user once, without
		/// stacking dialogs if the same failure repeats.</summary>
		private static void ReportUnhandledException(Exception ex)
		{
			Logger.Log(Logger.Level.Error, $"Unhandled UI exception: {ex}");
			if (Interlocked.Exchange(ref _errorDialogOpen, 1) == 1) return;
			try
			{
				MessageBox.Show(
					$"Something went wrong, but you can keep using {Constants.AppName}.{Environment.NewLine}{Environment.NewLine}" +
					$"{ex.Message}{Environment.NewLine}{Environment.NewLine}Details were written to the log (Help > Open Log Folder).",
					Constants.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
			finally
			{
				Volatile.Write(ref _errorDialogOpen, 0);
			}
		}

		internal static string BuildSingleInstanceName(string userSuffix, string? customDataDirectory)
		{
			if (string.IsNullOrWhiteSpace(customDataDirectory))
			{
				return $"MediaPlayer_{userSuffix}";
			}

			string normalized;
			try
			{
				normalized = Path.GetFullPath(customDataDirectory.Trim())
					.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
					.ToUpperInvariant();
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
			{
				return $"MediaPlayer_{userSuffix}";
			}

			var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
			return $"MediaPlayer_{userSuffix}_{hash}";
		}

		private static bool AcquireSingleInstanceMutex(string name, out Mutex mutex)
		{
			mutex = new Mutex(true, $"Local\\{name}", out var createdNew);
			return createdNew;
		}

		private static string GetUserSuffix()
		{
			try
			{
				using var identity = WindowsIdentity.GetCurrent();
				return identity.User?.Value.Replace('-', '_') ?? Environment.UserName;
			}
			catch (System.Security.SecurityException)
			{
				return Environment.UserName;
			}
		}

		internal static string LogDirectory => AppPaths.LogsDirectory;

		private static void InitializeLogging()
		{
			try
			{
				Directory.CreateDirectory(LogDirectory);
				Logger.Initialize(Path.Combine(LogDirectory, "app.log"), Constants.DefaultMaxLogFileSize, Constants.MaxLogEntriesPerSecond);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Logger.Initialize();
			}
		}

		private const int AsfwAny = -1;

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool AllowSetForegroundWindow(int processId);
	}
}
