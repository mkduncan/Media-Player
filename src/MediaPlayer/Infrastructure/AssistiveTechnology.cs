using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MediaPlayer
{
	/// <summary>What Windows says about the person at the screen: whether a screen reader runs, and how long messages should stay.</summary>
	internal static class AssistiveTechnology
	{
		private const uint SpiGetScreenReader = 0x0046;
		private const uint SpiGetMessageDuration = 0x2016;
		private const int DefaultMessageSeconds = 5;

		private static (bool ScreenReader, int MessageSeconds)? s_testValues;

		/// <summary>
		/// NVDA and JAWS set the flag of Windows, Narrator writes its state into the registry. Whether anyone listens to
		/// UI Automation says nothing: the touch keyboard and the search of Windows do so on every computer.
		/// </summary>
		internal static bool IsScreenReaderRunning
		{
			get
			{
				if (s_testValues is { } values) return values.ScreenReader;
				return ReadSetting(SpiGetScreenReader) is > 0 || IsNarratorRunning();
			}
		}

		/// <summary>Settings > Accessibility > "Dismiss notifications after this amount of time" is longer than it is without a change.</summary>
		internal static bool MessagesStayLonger => MessageSeconds > DefaultMessageSeconds;

		/// <summary><paramref name="normalMs"/>, or the longer time that was chosen in Windows.</summary>
		internal static int MessageDurationMs(int normalMs) =>
			MessagesStayLonger ? Math.Max(normalMs, (int)Math.Min(MessageSeconds * 1000L, 3_600_000L)) : normalMs;

		private static int MessageSeconds =>
			s_testValues is { } values ? values.MessageSeconds : ReadSetting(SpiGetMessageDuration) ?? DefaultMessageSeconds;

		private static bool IsNarratorRunning()
		{
			try
			{
				using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Narrator\NoRoam");
				if (key?.GetValue("RunningState") is not int state || state == 0) return false;
				// The state stays when Narrator is ended from outside.
				var processes = Process.GetProcessesByName("Narrator");
				foreach (var process in processes) process.Dispose();
				return processes.Length > 0;
			}
			catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
			{
				return false;
			}
		}

		private static int? ReadSetting(uint action) => SystemParametersInfo(action, 0, out int value, 0) ? value : null;

		internal static IDisposable OverrideForTests(bool screenReader, int messageSeconds = DefaultMessageSeconds)
		{
			s_testValues = (screenReader, messageSeconds);
			return new TestScope();
		}

		private sealed class TestScope : IDisposable
		{
			public void Dispose() => s_testValues = null;
		}

		[DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = false)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
	}
}
