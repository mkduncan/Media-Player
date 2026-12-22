using System;
using System.IO;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class UpgradeCompatibility113Tests
	{
		private static string FindRepoRoot()
		{
			var dir = new DirectoryInfo(AppContext.BaseDirectory);
			while (dir != null)
			{
				if (File.Exists(Path.Combine(dir.FullName, "MediaPlayer.sln")))
				{
					return dir.FullName;
				}
				dir = dir.Parent;
			}
			throw new DirectoryNotFoundException("Could not locate MediaPlayer.sln above test output directory.");
		}

		[Fact]
		public void UserSettings_UpgradeFromV1100_V1110_V1120_PreservesSettingsAndTickPreference()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_upg_cfg_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			try
			{
				var cases = new[]
				{
					(Name: "v1.10.0.json", Json: "{\"SettingsVersion\":\"9\",\"VolumePercent\":45,\"IsMuted\":true,\"ShuffleMode\":1,\"LoopMode\":2}", ExpectedTicks: true),
					(Name: "v1.11.0.json", Json: "{\"SettingsVersion\":\"10\",\"VolumePercent\":45,\"IsMuted\":true,\"ShuffleMode\":1,\"LoopMode\":2}", ExpectedTicks: true),
					(Name: "v1.12.0.json", Json: "{\"SettingsVersion\":\"11\",\"VolumePercent\":45,\"IsMuted\":true,\"ShuffleMode\":1,\"LoopMode\":2,\"ShowSeekBarBookmarkTicks\":false}", ExpectedTicks: false),
					(Name: "v1.12.1.json", Json: "{\"SettingsVersion\":\"11\",\"VolumePercent\":45,\"IsMuted\":true,\"ShuffleMode\":1,\"LoopMode\":2,\"ShowSeekBarBookmarkTicks\":false}", ExpectedTicks: false),
				};

				foreach (var (name, json, expectedTicks) in cases)
				{
					var path = Path.Combine(dir, name);
					File.WriteAllText(path, json);
					var loaded = UserSettings.LoadFromPath(path);
					Assert.Equal("11", loaded.SettingsVersion);
					Assert.Equal(45, loaded.VolumePercent);
					Assert.True(loaded.IsMuted);
					Assert.Equal(ShuffleMode.All, loaded.ShuffleMode);
					Assert.Equal(LoopMode.All, loaded.LoopMode);
					Assert.Equal(expectedTicks, loaded.ShowSeekBarBookmarkTicks);
				}
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void UpgradeCompatibilityScript_CoversAllFourBaselineTags_ChecksFirstShownPositionWithin1s_AndParsesCleanly()
		{
			var root = FindRepoRoot();
			var scriptPath = Path.Combine(root, "tools", "Test-UpgradeCompatibility.ps1");
			var script = File.ReadAllText(scriptPath);
			var ciYaml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));

			Assert.Contains("v1.10.0", script, StringComparison.Ordinal);
			Assert.Contains("v1.11.0", script, StringComparison.Ordinal);
			Assert.Contains("v1.12.0", script, StringComparison.Ordinal);
			Assert.Contains("v1.12.1", script, StringComparison.Ordinal);
			Assert.Contains("Test-ReleaseZipChecksum.ps1", script, StringComparison.Ordinal);
			Assert.Contains("tools/Test-UpgradeCompatibility.ps1", ciYaml, StringComparison.Ordinal);
			Assert.Contains("First shown position after upgrade", script, StringComparison.Ordinal);
			Assert.Contains("$resumeDelta -gt 1.0", script, StringComparison.Ordinal);
			Assert.Contains("Get-SeekBarValue", script, StringComparison.Ordinal);
			Assert.Contains("-Name 'Play'", script, StringComparison.Ordinal);

			// Parse script via PowerShell AST parser to ensure zero syntax errors.
			var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			psi.ArgumentList.Add("-NoProfile");
			psi.ArgumentList.Add("-Command");
			psi.ArgumentList.Add(
				"$ErrorActionPreference = 'Stop'; $t = $null; $e = $null; " +
				"[void][System.Management.Automation.Language.Parser]::ParseFile('" + scriptPath.Replace("'", "''") + "', [ref]$t, [ref]$e); " +
				"if ($e -and $e.Count -gt 0) { throw $e[0].Message }; Write-Host 'AST_OK'");
			using var proc = System.Diagnostics.Process.Start(psi)!;
			var stdout = proc.StandardOutput.ReadToEnd();
			var stderr = proc.StandardError.ReadToEnd();
			proc.WaitForExit();
			Assert.True(proc.ExitCode == 0 && stdout.Contains("AST_OK", StringComparison.Ordinal),
				$"PowerShell AST check failed (exit={proc.ExitCode}): {stdout} {stderr}");
		}
	}
}
