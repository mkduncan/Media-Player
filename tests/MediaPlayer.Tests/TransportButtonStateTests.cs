using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class TransportButtonStateTests
	{
		[Theory]
		[InlineData(true, PlayerState.Stopped, true)]
		[InlineData(false, PlayerState.Playing, true)]
		[InlineData(false, PlayerState.Buffering, true)]
		[InlineData(false, PlayerState.Paused, false)]
		[InlineData(false, PlayerState.Stopped, false)]
		public void ShouldShowPauseIcon_UsesPlayerAndState(bool playerIsPlaying, PlayerState state, bool expected)
		{
			Assert.Equal(expected, TransportButtonState.ShouldShowPauseIcon(playerIsPlaying, state));
		}

		[Theory]
		[InlineData(true, PlayerState.Stopped, IconType.Pause)]
		[InlineData(false, PlayerState.Paused, IconType.Play)]
		public void ResolvePlayPauseIcon_MapsToIconType(bool playerIsPlaying, PlayerState state, IconType expected)
		{
			Assert.Equal(expected, TransportButtonState.ResolvePlayPauseIcon(playerIsPlaying, state));
		}

		[Theory]
		[InlineData(PlayerState.Stopped, true, PlayerState.Playing)]
		[InlineData(PlayerState.Paused, true, PlayerState.Playing)]
		[InlineData(PlayerState.Stopped, false, PlayerState.Stopped)]
		public void ReconcileIncomingState_IgnoresStaleStopWhilePlaying(
			PlayerState incoming,
			bool playerIsPlaying,
			PlayerState expected)
		{
			Assert.Equal(expected, TransportButtonState.ReconcileIncomingState(incoming, playerIsPlaying));
		}

		[Theory]
		[InlineData(PlayerState.Playing, false, true)]
		[InlineData(PlayerState.Buffering, false, true)]
		[InlineData(PlayerState.Seeking, false, true)]
		[InlineData(PlayerState.Paused, true, true)]
		[InlineData(PlayerState.Paused, false, false)]
		public void ShouldRunPlaybackUiTimer_StartsDuringActivePlayback(
			PlayerState state,
			bool playerIsPlaying,
			bool expected)
		{
			Assert.Equal(expected, TransportButtonState.ShouldRunPlaybackUiTimer(state, playerIsPlaying));
		}
	}
}
