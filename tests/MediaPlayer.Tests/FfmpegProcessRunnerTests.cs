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
			int startedPid = 0;
			await Assert.ThrowsAsync<TimeoutException>(() => FfmpegProcessRunner.RunAsync(
				"powershell.exe",
				new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 30" },
				TimeSpan.FromMilliseconds(300),
				CancellationToken.None,
				workingDirectory: null,
				onProcessStarted: pid => startedPid = pid));

			Assert.True(startedPid > 0, "Expected started process PID to be recorded.");
			bool stillAlive = false;
			try
			{
				using var proc = System.Diagnostics.Process.GetProcessById(startedPid);
				stillAlive = !proc.HasExited;
			}
			catch (ArgumentException)
			{
				stillAlive = false;
			}
			Assert.False(stillAlive, $"Timed-out process {startedPid} should have been terminated.");
		}

		[Fact]
		public void FfmpegBinaryResolver_IgnoresCurrentWorkingDirectoryAndConfigFile()
		{
			var originalCwd = Environment.CurrentDirectory;
			var fakeCwd = Path.Combine(Path.GetTempPath(), $"mp_cwd_hijack_{Guid.NewGuid():N}");
			var fakePathDir = Path.Combine(Path.GetTempPath(), $"mp_path_bin_{Guid.NewGuid():N}");
			Directory.CreateDirectory(fakeCwd);
			Directory.CreateDirectory(fakePathDir);
			try
			{
				var plantedProbe = Path.Combine(fakeCwd, "ffprobe.exe");
				var plantedConfig = Path.Combine(fakeCwd, "ffmpeg.config.json");
				File.WriteAllBytes(plantedProbe, new byte[] { 0x4D, 0x5A });
				File.WriteAllText(plantedConfig, "{\"BinaryFolder\":\"" + fakeCwd.Replace("\\", "\\\\") + "\"}");

				Environment.CurrentDirectory = fakeCwd;

				// Even with "." in PATH, CWD must never be trusted.
				var resolvedEmpty = FfmpegBinaryResolver.ResolveFromPath("ffprobe.exe", ".;" + @"\\server\share\bin");
				Assert.Null(resolvedEmpty);

				// Real absolute PATH entry works and does NOT point inside fakeCwd.
				var expectedProbe = Path.Combine(fakePathDir, "ffprobe.exe");
				File.WriteAllBytes(expectedProbe, new byte[] { 0x4D, 0x5A });
				var resolved = FfmpegBinaryResolver.ResolveFromPath("ffprobe.exe", $".;{fakePathDir}");
				Assert.Equal(Path.GetFullPath(expectedProbe), resolved);
				Assert.False(PathValidator.IsSameOrUnder(resolved!, fakeCwd));
			}
			finally
			{
				Environment.CurrentDirectory = originalCwd;
				try { Directory.Delete(fakeCwd, recursive: true); } catch { }
				try { Directory.Delete(fakePathDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void FfmpegBinaryResolver_ReturnsNullWhenPathHasNoMatch()
		{
			var emptyDir = Path.Combine(Path.GetTempPath(), $"mp_empty_path_{Guid.NewGuid():N}");
			Directory.CreateDirectory(emptyDir);
			try
			{
				Assert.Null(FfmpegBinaryResolver.ResolveFromPath("ffprobe.exe", emptyDir));
				Assert.Null(FfmpegBinaryResolver.ResolveFromPath("ffmpeg.exe", string.Empty));
			}
			finally
			{
				try { Directory.Delete(emptyDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task ThumbnailCache_KeyTracksMtime_CleansPartialOnFailure_AndEvictsLru()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_thumb_test_{Guid.NewGuid():N}");
			var cacheDir = Path.Combine(tempDir, "thumbs");
			Directory.CreateDirectory(tempDir);
			try
			{
				var videoPath = Path.Combine(tempDir, "clip.mp4");
				await File.WriteAllBytesAsync(videoPath, new byte[16]);

				bool failNext = false;
				var generatedOutputs = new System.Collections.Generic.List<string>();
				using var cache = new ThumbnailCache(
					cacheDir,
					async (args, ct) =>
					{
						string outPath = string.Empty;
						foreach (var a in args) outPath = a;
						await File.WriteAllBytesAsync(outPath, new byte[1024], ct);
						if (failNext)
						{
							throw new InvalidOperationException("Simulated ffmpeg failure");
						}
						generatedOutputs.Add(outPath);
					},
					maxDiskBytes: 2500);

				var t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
				var v1 = new VideoFileInfo { FilePath = videoPath, Filename = "clip.mp4", LastModified = t1, DurationMs = 5000 };
				var thumb1 = await cache.GetThumbnailPathAsync(v1, CancellationToken.None);
				Assert.NotNull(thumb1);
				Assert.True(File.Exists(thumb1!));

				// Modified mtime yields a distinct cache key.
				var t2 = t1.AddMinutes(5);
				var v2 = new VideoFileInfo { FilePath = videoPath, Filename = "clip.mp4", LastModified = t2, DurationMs = 5000 };
				var thumb2 = await cache.GetThumbnailPathAsync(v2, CancellationToken.None);
				Assert.NotNull(thumb2);
				Assert.NotEqual(thumb1, thumb2);

				// Failure leaves zero .partial.png files behind.
				failNext = true;
				var vFail = new VideoFileInfo { FilePath = videoPath, Filename = "clip.mp4", LastModified = t2.AddMinutes(5), DurationMs = 5000 };
				var failedThumb = await cache.GetThumbnailPathAsync(vFail, CancellationToken.None);
				Assert.Null(failedThumb);
				Assert.Empty(Directory.GetFiles(cacheDir, "*.partial.png"));

				// LRU cap (2500 bytes, each thumb 1024 bytes): adding a 3rd thumbnail evicts thumb1 (oldest LastAccessTimeUtc).
				failNext = false;
				File.SetLastAccessTimeUtc(thumb1!, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
				File.SetLastAccessTimeUtc(thumb2!, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
				var v3 = new VideoFileInfo { FilePath = videoPath, Filename = "clip.mp4", LastModified = t2.AddMinutes(10), DurationMs = 5000 };
				var thumb3 = await cache.GetThumbnailPathAsync(v3, CancellationToken.None);
				Assert.NotNull(thumb3);
				Assert.False(File.Exists(thumb1!), "Oldest-accessed thumbnail should be evicted first.");
				Assert.True(File.Exists(thumb2!));
				Assert.True(File.Exists(thumb3!));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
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
