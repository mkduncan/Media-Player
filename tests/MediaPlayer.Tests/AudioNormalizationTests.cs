using System;
using Xunit;
using MediaPlayer;

namespace MediaPlayer.Tests
{
	public class AudioNormalizationTests
	{
		/// <summary>
		/// Tests that audio normalization mode is correctly set to None.
		/// When None is selected, no audio filters should be applied.
		/// </summary>
		[Fact]
		public void AudioNormalizationModeNoneReturnsEmptyOptions()
		{
			// Arrange
			var mode = AudioNormalizationMode.None;

			// Act
			var options = VlcMediaOptions.GetAudioNormalizationOptions(mode);

			// Assert
			Assert.Empty(options);
		}

		/// <summary>
		/// Tests that audio normalization mode Peak is correctly set up.
		/// Peak normalization should use VLC's normvol filter for real-time peak normalization.
		/// </summary>
		[Fact]
		public void AudioNormalizationModePeakAppliesNormvolFilter()
		{
			// Arrange
			var mode = AudioNormalizationMode.Peak;

			// Act
			var options = VlcMediaOptions.GetAudioNormalizationOptions(mode);

			// Assert
			Assert.NotEmpty(options);
			Assert.Equal(2, options.Length);
			Assert.Contains(":audio-filter=normvol", options);
			Assert.Contains(":audio-replay-gain-mode=none", options);
		}

		/// <summary>
		/// Tests that audio normalization mode Loudness is correctly set up.
		/// Loudness normalization should use ReplayGain metadata with peak protection.
		/// </summary>
		[Fact]
		public void AudioNormalizationModeLoudnessAppliesReplayGainMode()
		{
			// Arrange
			var mode = AudioNormalizationMode.Loudness;

			// Act
			var options = VlcMediaOptions.GetAudioNormalizationOptions(mode);

			// Assert
			Assert.NotEmpty(options);
			Assert.Equal(2, options.Length);
			Assert.Contains(":audio-replay-gain-mode=track", options);
			Assert.Contains(":audio-replay-gain-peak-protection", options);
		}

		/// <summary>
		/// Tests that Peak and Loudness modes produce different options.
		/// This verifies that the modes are mutually exclusive.
		/// </summary>
		[Fact]
		public void AudioNormalizationModesAreDistinct()
		{
			// Arrange
			var peakMode = AudioNormalizationMode.Peak;
			var loudnessMode = AudioNormalizationMode.Loudness;

			// Act
			var peakOptions = VlcMediaOptions.GetAudioNormalizationOptions(peakMode);
			var loudnessOptions = VlcMediaOptions.GetAudioNormalizationOptions(loudnessMode);

			// Assert
			Assert.NotEqual(peakOptions, loudnessOptions);
		}

		/// <summary>
		/// Tests that Peak mode disables ReplayGain explicitly.
		/// This prevents interference between normvol and ReplayGain.
		/// </summary>
		[Fact]
		public void AudioNormalizationModePeakDisablesReplayGain()
		{
			// Arrange
			var mode = AudioNormalizationMode.Peak;

			// Act
			var options = VlcMediaOptions.GetAudioNormalizationOptions(mode);

			// Assert
			Assert.Contains(":audio-replay-gain-mode=none", options);
		}

		/// <summary>
		/// Tests that Loudness mode enables peak protection.
		/// This prevents clipping when applying ReplayGain.
		/// </summary>
		[Fact]
		public void AudioNormalizationModeLoudnessEnablesPeakProtection()
		{
			// Arrange
			var mode = AudioNormalizationMode.Loudness;

			// Act
			var options = VlcMediaOptions.GetAudioNormalizationOptions(mode);

			// Assert
			Assert.Contains(":audio-replay-gain-peak-protection", options);
		}

		/// <summary>
		/// Tests that all enum values are handled by GetAudioNormalizationOptions.
		/// Ensures no enum value causes an exception.
		/// </summary>
		[Fact]
		public void AllAudioNormalizationModesAreHandled()
		{
			// Arrange
			var modes = new[]
			{
				AudioNormalizationMode.None,
				AudioNormalizationMode.Peak,
				AudioNormalizationMode.Loudness
			};

			// Act & Assert
			foreach (var mode in modes)
			{
				var options = VlcMediaOptions.GetAudioNormalizationOptions(mode);
				Assert.NotNull(options);
				Assert.IsType<string[]>(options);
			}
		}

		[Fact]
		public void LibVlcInstanceArguments_PeakIncludesNormvolFilter()
		{
			var args = VlcMediaOptions.GetLibVlcInstanceArguments(AudioNormalizationMode.Peak);
			Assert.Contains("--audio-filter=normvol", args);
			Assert.Contains("--audio-replay-gain-mode=none", args);
		}

		[Fact]
		public void LibVlcInstanceArguments_LoudnessIncludesReplayGain()
		{
			var args = VlcMediaOptions.GetLibVlcInstanceArguments(AudioNormalizationMode.Loudness);
			Assert.Contains("--audio-replay-gain-mode=track", args);
			Assert.Contains("--audio-replay-gain-peak-protection", args);
		}

		[Fact]
		public void LibVlcStartupArguments_IncludeBaseFlags()
		{
			var args = VlcMediaOptions.BuildLibVlcStartupArguments(AudioNormalizationMode.None);
			Assert.Contains("--quiet", args);
			Assert.Contains("--audio-replay-gain-mode=none", args);
		}
	}
}
