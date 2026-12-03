namespace MediaPlayer
{
	internal static class TransportButtonState
	{
		public static bool ShouldShowPauseIcon(bool playerIsPlaying, PlayerState playerState)
		{
			if (playerIsPlaying) return true;
			return playerState is PlayerState.Playing or PlayerState.Buffering;
		}

		public static IconType ResolvePlayPauseIcon(bool playerIsPlaying, PlayerState playerState)
		{
			return ShouldShowPauseIcon(playerIsPlaying, playerState) ? IconType.Pause : IconType.Play;
		}

		public static PlayerState ReconcileIncomingState(PlayerState incoming, bool playerIsPlaying)
		{
			if (incoming is PlayerState.Stopped or PlayerState.Paused && playerIsPlaying)
			{
				return PlayerState.Playing;
			}

			return incoming;
		}

		public static bool ShouldRunPlaybackUiTimer(PlayerState state, bool playerIsPlaying)
		{
			if (playerIsPlaying) return true;
			return state is PlayerState.Playing or PlayerState.Buffering or PlayerState.Seeking;
		}
	}
}
