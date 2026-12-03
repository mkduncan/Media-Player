namespace MediaPlayer
{
	internal static class SeekGate
	{
		public static bool ShouldAllowDirectSeek(bool isClosing, bool playerIsNull, bool playbackActionInProgress)
		{
			if (isClosing || playerIsNull || playbackActionInProgress)
			{
				return false;
			}

			return true;
		}
	}
}
