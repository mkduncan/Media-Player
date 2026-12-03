using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class FfmpegProcessRunnerTests
	{
		[Fact]
		public async Task RunAsync_ArgumentList_PreservesSpacesAndQuotes()
		{
			var scriptPath = Path.Combine(Path.GetTempPath(), $"arg-echo-{Guid.NewGuid():N}.ps1");
			await File.WriteAllTextAsync(scriptPath, "param([string]$arg)\nWrite-Output $arg\n");
			try
			{
				var payload = "clip \"with quotes\" & spaces.mp4";
				var result = await FfmpegProcessRunner.RunAsync(
					"powershell.exe",
					new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, payload },
					TimeSpan.FromSeconds(15),
					CancellationToken.None);

				Assert.Equal(0, result.ExitCode);
				Assert.Equal(payload, result.StandardOutput.Trim());
			}
			finally
			{
				if (File.Exists(scriptPath)) File.Delete(scriptPath);
			}
		}

		[Fact]
		public async Task RunAsync_TimesOutAndKillsProcess()
		{
			await Assert.ThrowsAsync<TimeoutException>(() => FfmpegProcessRunner.RunAsync(
				"powershell.exe",
				new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 30" },
				TimeSpan.FromMilliseconds(300),
				CancellationToken.None));
		}

		[Fact]
		public void AppPaths_AllLiveUnderLocalAppDataMediaPlayer()
		{
			var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			var expectedRoot = Path.Combine(localAppData, AppPaths.DataFolderName);

			Assert.Equal(expectedRoot, AppPaths.DataDirectory);
			Assert.StartsWith(expectedRoot, AppPaths.SettingsFilePath, StringComparison.OrdinalIgnoreCase);
			Assert.StartsWith(expectedRoot, AppPaths.PlaylistDatabasePath, StringComparison.OrdinalIgnoreCase);
			Assert.StartsWith(expectedRoot, AppPaths.DiskCacheDirectory, StringComparison.OrdinalIgnoreCase);
			Assert.StartsWith(expectedRoot, AppPaths.ThumbnailsDirectory, StringComparison.OrdinalIgnoreCase);
			Assert.StartsWith(expectedRoot, AppPaths.ModelsDirectory, StringComparison.OrdinalIgnoreCase);
			Assert.StartsWith(expectedRoot, AppPaths.LogsDirectory, StringComparison.OrdinalIgnoreCase);
			Assert.StartsWith(expectedRoot, AppPaths.FaceSnapshotsDirectory, StringComparison.OrdinalIgnoreCase);
		}
	}
}
