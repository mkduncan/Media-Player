using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class SeekSerializationTests
	{
		[Theory]
		[InlineData(true, false, false, false)]
		[InlineData(false, true, false, false)]
		[InlineData(false, false, true, false)]
		[InlineData(false, false, false, true)]
		public void ShouldAllowDirectSeek_RespectsGuards(bool isClosing, bool playerIsNull, bool playbackBusy, bool expected)
		{
			var allowed = SeekGate.ShouldAllowDirectSeek(isClosing, playerIsNull, playbackBusy);
			Assert.Equal(expected, allowed);
		}
	}
}
