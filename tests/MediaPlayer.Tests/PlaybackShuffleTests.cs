using System.Collections.Generic;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaybackShuffleTests
	{
		[Fact]
		public void Sequential_ForwardAtEnd_NoLoop_ReturnsMinusOne()
		{
			var shuffled = new List<int>();
			int pos = -1;
			int next = PlaybackNavigation.GetNextIndex(
				ShuffleMode.None, LoopMode.None, currentIndex: 2, count: 3,
				shuffled, ref pos, forward: true);
			Assert.Equal(-1, next);
		}

		[Fact]
		public void Sequential_ForwardAtEnd_LoopAll_WrapsToZero()
		{
			var shuffled = new List<int>();
			int pos = -1;
			int next = PlaybackNavigation.GetNextIndex(
				ShuffleMode.None, LoopMode.All, currentIndex: 2, count: 3,
				shuffled, ref pos, forward: true);
			Assert.Equal(0, next);
		}

		[Fact]
		public void ShuffleAll_Rebuild_SetsPositionToCurrentIndex()
		{
			var list = new List<int>();
			PlaybackNavigation.RebuildShuffledIndices(5, currentIndex: 3, list, out int pos);
			Assert.Equal(5, list.Count);
			Assert.Equal(3, list[pos]);
		}

		[Fact]
		public void Random_SingleItem_AlwaysReturnsZero()
		{
			var shuffled = new List<int>();
			int pos = -1;
			int next = PlaybackNavigation.GetNextIndex(
				ShuffleMode.Random, LoopMode.None, currentIndex: 0, count: 1,
				shuffled, ref pos, forward: true);
			Assert.Equal(0, next);
		}
	}
}
