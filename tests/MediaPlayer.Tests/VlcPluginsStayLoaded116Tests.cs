using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class VlcPluginsStayLoaded116Tests
	{
		// VLC aborts the process when it has to load its plugins for the 67th time. This starts the engine too few
		// times to see that, so it checks the cause: closing the last engine must not unload the plugins.
		[Fact]
		public void ClosingTheLastEngine_KeepsTheVlcPluginsLoaded()
		{
			var dir = Path.Combine(Path.GetTempPath(), "mp_vlc_plugins_" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(dir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				int whileOpen = 0;
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					var deadline = Environment.TickCount64 + 60_000;
					while (!form.IsReady && Environment.TickCount64 < deadline)
					{
						Application.DoEvents();
						Thread.Sleep(20);
					}
					Assert.True(form.IsReady);
					whileOpen = LoadedVlcPlugins();
					form.Close();
				});

				Assert.True(whileOpen > 100, $"Only {whileOpen} VLC plugins were loaded.");
				Assert.True(LoadedVlcPlugins() >= whileOpen, $"{whileOpen} VLC plugins were loaded, and {LoadedVlcPlugins()} after closing.");
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
			}
		}

		private static int LoadedVlcPlugins()
		{
			using var process = Process.GetCurrentProcess();
			return process.Modules.Cast<ProcessModule>()
				.Count(m => m.FileName.Contains(@"\plugins\", StringComparison.OrdinalIgnoreCase)
					&& m.ModuleName.EndsWith("_plugin.dll", StringComparison.OrdinalIgnoreCase));
		}
	}
}
