using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer
{
	internal static class PlaybackNavigation
	{
		internal static void RebuildShuffledIndices(
			int count,
			int currentIndex,
			List<int> target,
			out int shuffledPosition)
		{
			target.Clear();
			shuffledPosition = -1;
			if (count == 0) return;

			target.AddRange(Enumerable.Range(0, count));
			for (int i = target.Count - 1; i > 0; i--)
			{
				int j = Random.Shared.Next(i + 1);
				(target[i], target[j]) = (target[j], target[i]);
			}
			shuffledPosition = target.IndexOf(currentIndex);
		}

		internal static int GetNextIndex(
			ShuffleMode shuffleMode,
			LoopMode loopMode,
			int currentIndex,
			int count,
			IList<int> shuffledIndices,
			ref int shuffledPosition,
			bool forward)
		{
			if (count == 0) return -1;

			if (shuffleMode == ShuffleMode.Random)
			{
				if (count == 1) return 0;
				int candidate;
				do
				{
					candidate = Random.Shared.Next(count);
				} while (candidate == currentIndex && count > 1);
				return candidate;
			}

			if (shuffleMode == ShuffleMode.All)
			{
				if (shuffledPosition < 0)
				{
					shuffledPosition = forward ? 0 : shuffledIndices.Count - 1;
					return shuffledIndices[shuffledPosition];
				}
				shuffledPosition = forward ? shuffledPosition + 1 : shuffledPosition - 1;
				if (shuffledPosition >= shuffledIndices.Count)
				{
					if (loopMode == LoopMode.All)
						shuffledPosition = 0;
					else
					{
						shuffledPosition = shuffledIndices.Count - 1;
						return -1;
					}
				}
				if (shuffledPosition < 0)
				{
					if (loopMode == LoopMode.All)
						shuffledPosition = shuffledIndices.Count - 1;
					else
					{
						shuffledPosition = 0;
						return -1;
					}
				}
				return shuffledIndices[shuffledPosition];
			}

			int next = forward ? currentIndex + 1 : currentIndex - 1;
			if (next >= count)
				return loopMode == LoopMode.All ? 0 : -1;
			if (next < 0)
				return loopMode == LoopMode.All ? count - 1 : -1;
			return next;
		}
	}
}
