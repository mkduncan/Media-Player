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
		public void UpgradeCompatibilityScript_CoversAllThreeBaselineTagsAndIsWiredInCi()
		{
			var root = FindRepoRoot();
			var script = File.ReadAllText(Path.Combine(root, "tools", "Test-UpgradeCompatibility.ps1"));
			var ciYaml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));

			Assert.Contains("v1.10.0", script, StringComparison.Ordinal);
			Assert.Contains("v1.11.0", script, StringComparison.Ordinal);
			Assert.Contains("v1.12.0", script, StringComparison.Ordinal);
			Assert.Contains("Test-ReleaseZipChecksum.ps1", script, StringComparison.Ordinal);
			Assert.Contains("tools/Test-UpgradeCompatibility.ps1", ciYaml, StringComparison.Ordinal);
		}
	}
}
