using System;
using Xunit;
using MediaPlayer;

namespace MediaPlayer.Tests
{
	public class AudioNormalizationTests
	{
		[Fact]
		public void LibVlcInstanceArguments_NoneDisablesReplayGainAndFilters()
		{
			var args = VlcMediaOptions.GetLibVlcInstanceArguments(AudioNormalizationMode.None);
			Assert.Equal(new[] { "--audio-replay-gain-mode=none" }, args);
			Assert.Equal("None", VlcMediaOptions.DescribeAudioNormalization(AudioNormalizationMode.None));
		}

		[Fact]
		public void LibVlcInstanceArguments_PeakIncludesNormvolFilterAndDisablesReplayGain()
		{
			var args = VlcMediaOptions.GetLibVlcInstanceArguments(AudioNormalizationMode.Peak);
			Assert.Equal(2, args.Length);
			Assert.Contains("--audio-filter=normvol", args);
			Assert.Contains("--audio-replay-gain-mode=none", args);
			Assert.Equal("Volume normalizer", VlcMediaOptions.DescribeAudioNormalization(AudioNormalizationMode.Peak));
		}

		[Fact]
		public void LibVlcInstanceArguments_LoudnessIncludesReplayGainWithPeakProtection()
		{
			var args = VlcMediaOptions.GetLibVlcInstanceArguments(AudioNormalizationMode.Loudness);
			Assert.Equal(2, args.Length);
			Assert.Contains("--audio-replay-gain-mode=track", args);
			Assert.Contains("--audio-replay-gain-peak-protection", args);
			Assert.Equal("ReplayGain", VlcMediaOptions.DescribeAudioNormalization(AudioNormalizationMode.Loudness));
		}

		[Fact]
		public void LibVlcInstanceArguments_AllModesAreDistinctAndHandled()
		{
			var noneArgs = VlcMediaOptions.GetLibVlcInstanceArguments(AudioNormalizationMode.None);
			var peakArgs = VlcMediaOptions.GetLibVlcInstanceArguments(AudioNormalizationMode.Peak);
			var loudnessArgs = VlcMediaOptions.GetLibVlcInstanceArguments(AudioNormalizationMode.Loudness);

			Assert.NotEqual(noneArgs, peakArgs);
			Assert.NotEqual(peakArgs, loudnessArgs);
			Assert.NotEqual(noneArgs, loudnessArgs);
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
