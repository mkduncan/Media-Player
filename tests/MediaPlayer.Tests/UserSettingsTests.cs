using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer;
using Xunit;
namespace MediaPlayer.Tests
{
	public sealed class UserSettingsTests
	{
		[Fact]
		public void RoundTrip_PreservesThemeAndVolume()
		{
			var original = new UserSettings { Theme = UITheme.Cyberpunk, VolumePercent = 42 };
			var json = JsonSerializer.Serialize(original);
			var restored = JsonSerializer.Deserialize<UserSettings>(json);
			Assert.NotNull(restored);
			Assert.Equal(UITheme.Cyberpunk, restored.Theme);
			Assert.Equal(42, restored.VolumePercent);
		}

		[Fact]
		public void RoundTrip_PreservesPlayOnAdd()
		{
			var original = new UserSettings { PlayOnAdd = false };
			var json = JsonSerializer.Serialize(original);
			var restored = JsonSerializer.Deserialize<UserSettings>(json);
			Assert.NotNull(restored);
			Assert.False(restored.PlayOnAdd);
		}

		[Fact]
		public void RoundTrip_PreservesAudioNormalizationAndRotation()
		{
			var original = new UserSettings
			{
				AudioNormalization = AudioNormalizationMode.Peak,
				VideoRotation = VideoRotation.Rotate90,
				ShowExtendedPlaylistColumns = true
			};
			var json = JsonSerializer.Serialize(original);
			var restored = JsonSerializer.Deserialize<UserSettings>(json);
			Assert.NotNull(restored);
			Assert.Equal(AudioNormalizationMode.Peak, restored.AudioNormalization);
			Assert.Equal(VideoRotation.Rotate90, restored.VideoRotation);
			Assert.True(restored.ShowExtendedPlaylistColumns);
		}

		[Fact]
		public void RoundTrip_PreservesFilterAndColumnLayout()
		{
			var original = new UserSettings
			{
				PlaylistFilterFieldIndex = 2,
				PlaylistFilterSearch = "codec:h264",
				PlaylistColumnOrderKeys = new() { "displayName", "title" },
				HiddenPlaylistColumnKeys = new() { "comment" },
				PlaylistSortStack = new()
				{
					new PlaylistSortEntryDto { ColumnKey = "artist", Order = "Ascending" }
				}
			};
			var json = JsonSerializer.Serialize(original);
			var restored = JsonSerializer.Deserialize<UserSettings>(json);
			Assert.NotNull(restored);
			Assert.Equal(2, restored.PlaylistFilterFieldIndex);
			Assert.Equal("codec:h264", restored.PlaylistFilterSearch);
			Assert.Equal("displayName", restored.PlaylistColumnOrderKeys[0]);
			Assert.Equal("comment", restored.HiddenPlaylistColumnKeys[0]);
			Assert.Equal("artist", restored.PlaylistSortStack[0].ColumnKey);
		}

		[Fact]
		public async Task SaveToPathAsync_OlderSnapshotNeverOverwritesNewer()
		{
			var path = Path.Combine(Path.GetTempPath(), $"mediaplayer-settings-{Guid.NewGuid():N}.json");
			try
			{
				var older = new UserSettings { VolumePercent = 10 };
				var newer = new UserSettings { VolumePercent = 20 };
				await newer.SaveToPathAsync(path, CancellationToken.None);
				await older.SaveToPathAsync(path, CancellationToken.None);

				Assert.Equal(20, UserSettings.LoadFromPath(path).VolumePercent);
				Assert.False(File.Exists(path + ".tmp"));
			}
			finally
			{
				if (File.Exists(path)) File.Delete(path);
			}
		}

		[Fact]
		public void LoadFromPath_CorruptFile_ReturnsDefaults()
		{
			var path = Path.Combine(Path.GetTempPath(), $"mediaplayer-settings-{Guid.NewGuid():N}.json");
			try
			{
				File.WriteAllText(path, "{ not json");
				Assert.Equal(Constants.DefaultVolumePercent, UserSettings.LoadFromPath(path).VolumePercent);
			}
			finally
			{
				File.Delete(path);
			}
		}

		[Fact]
		public async Task SaveToPathAsync_WritesReadableSettingsFile()
		{
			var path = Path.Combine(Path.GetTempPath(), $"mediaplayer-settings-{Guid.NewGuid():N}.json");
			try
			{
				var settings = new UserSettings { Theme = UITheme.ModernDark, VolumePercent = 77 };
				await settings.SaveToPathAsync(path, CancellationToken.None);
				var loaded = UserSettings.LoadFromPath(path);
				Assert.Equal(UITheme.ModernDark, loaded.Theme);
				Assert.Equal(77, loaded.VolumePercent);
			}
			finally
			{
				if (File.Exists(path)) File.Delete(path);
			}
		}

		[Fact]
		public void FaceAnalysisEstimateAttributes_DefaultsToFalseAndRoundTrips()
		{
			var defaults = new UserSettings();
			Assert.False(defaults.FaceAnalysisEnabled);
			Assert.False(defaults.FaceAnalysisEstimateAttributes);

			var enabled = new UserSettings { FaceAnalysisEstimateAttributes = true };
			var restored = JsonSerializer.Deserialize<UserSettings>(JsonSerializer.Serialize(enabled));
			Assert.NotNull(restored);
			Assert.True(restored.FaceAnalysisEstimateAttributes);
		}
	}
}
