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

		/// <summary>
		/// Computes the next playlist index strictly within <paramref name="visibleIndices"/> so
		/// play order always matches the visible (possibly filtered) list.
		/// </summary>
		internal static int GetNextVisibleIndex(
			IReadOnlyList<int> visibleIndices,
			ShuffleMode shuffleMode,
			LoopMode loopMode,
			int currentPlaylistIndex,
			IList<int> shuffledIndices,
			ref int shuffledPosition,
			bool forward)
		{
			if (visibleIndices == null || visibleIndices.Count == 0) return -1;

			int visibleCount = visibleIndices.Count;
			int currentPos = -1;
			for (int i = 0; i < visibleCount; i++)
			{
				if (visibleIndices[i] == currentPlaylistIndex)
				{
					currentPos = i;
					break;
				}
			}

			if (shuffleMode == ShuffleMode.Random)
			{
				if (visibleCount == 1) return visibleIndices[0];
				int candidatePos;
				do
				{
					candidatePos = Random.Shared.Next(visibleCount);
				} while (candidatePos == currentPos && visibleCount > 1);
				return visibleIndices[candidatePos];
			}

			if (shuffleMode == ShuffleMode.All)
			{
				var visibleSet = new HashSet<int>(visibleIndices);
				if (shuffledIndices.Count > 0)
				{
					int start = shuffledPosition;
					int total = shuffledIndices.Count;
					int step = forward ? 1 : -1;
					if (start < 0 || start >= total)
					{
						start = forward ? -1 : total;
					}
					for (int offset = 1; offset <= total; offset++)
					{
						int rawPos = start + (step * offset);
						if (rawPos >= total || rawPos < 0)
						{
							if (loopMode != LoopMode.All) return -1;
							rawPos = ((rawPos % total) + total) % total;
						}
						int idx = shuffledIndices[rawPos];
						if (visibleSet.Contains(idx))
						{
							shuffledPosition = rawPos;
							return idx;
						}
					}
				}
				return visibleIndices[0];
			}

			if (currentPos < 0)
			{
				if (currentPlaylistIndex < 0)
				{
					return forward ? visibleIndices[0] : visibleIndices[visibleCount - 1];
				}
				// Current playing row was filtered out: move to the next/previous visible row relative to its playlist index.
				if (forward)
				{
					for (int i = 0; i < visibleCount; i++)
					{
						if (visibleIndices[i] > currentPlaylistIndex) return visibleIndices[i];
					}
					return loopMode == LoopMode.All ? visibleIndices[0] : -1;
				}
				else
				{
					for (int i = visibleCount - 1; i >= 0; i--)
					{
						if (visibleIndices[i] < currentPlaylistIndex) return visibleIndices[i];
					}
					return loopMode == LoopMode.All ? visibleIndices[visibleCount - 1] : -1;
				}
			}

			int nextPos = forward ? currentPos + 1 : currentPos - 1;
			if (nextPos >= visibleCount)
				return loopMode == LoopMode.All ? visibleIndices[0] : -1;
			if (nextPos < 0)
				return loopMode == LoopMode.All ? visibleIndices[visibleCount - 1] : -1;
			return visibleIndices[nextPos];
		}
	}
}
