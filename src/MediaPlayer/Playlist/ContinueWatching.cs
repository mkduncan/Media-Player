using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer
{
	/// <summary>Which video goes on now: the one that was played last, or the next one in the list when that was seen to its end.</summary>
	/// <param name="FilePath">The video to open, or null when there is none.</param>
	/// <param name="GoneFilePath">The video that would have been the right one, but its file is not there.</param>
	/// <param name="LastSeenFilePath">The last video of the list, when nothing comes after it.</param>
	internal sealed record ContinueWatching(string? FilePath, string? GoneFilePath, string? LastSeenFilePath)
	{
		/// <summary>For each saved video that the list does not show, the shown one that it follows when both are sorted as the list is.</summary>
		internal static Dictionary<string, string> PlaceHidden(
			IReadOnlyList<VideoFileInfo> list, IEnumerable<VideoFileInfo> hidden, Func<List<VideoFileInfo>, IEnumerable<VideoFileInfo>> sort)
		{
			var shown = new HashSet<string>(list.Select(file => file.FilePath), StringComparer.OrdinalIgnoreCase);
			var placed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			string before = string.Empty;
			foreach (var file in sort(list.Concat(hidden).ToList()))
			{
				if (shown.Contains(file.FilePath)) before = file.FilePath;
				else placed[file.FilePath] = before;
			}
			return placed;
		}

		/// <param name="list">The videos in the order of the list.</param>
		/// <param name="hidden">The saved videos that the list does not show, because their drive is not there, each with the shown one that it follows.</param>
		internal static ContinueWatching Find(
			IReadOnlyList<VideoFileInfo> list, IReadOnlyDictionary<string, WatchEntry> entries, IReadOnlyDictionary<string, string> hidden, Func<string, bool> exists)
		{
			var places = new Dictionary<string, int>(list.Count, StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < list.Count; i++) places.TryAdd(list[i].FilePath, i);

			string? gone = null;
			int beforeGone = -1;
			foreach (var (path, entry) in entries.Where(pair => pair.Value.LastPlayedUtc != null).OrderByDescending(pair => pair.Value.LastPlayedUtc))
			{
				bool isShown = places.TryGetValue(path, out int place);
				if (!isShown)
				{
					// The user has taken the others out of the list.
					if (!hidden.TryGetValue(path, out var shownBefore)) continue;
					place = places.GetValueOrDefault(shownBefore, -1);
				}

				if (entry.State == WatchState.Seen)
				{
					// What follows this one is the file that is gone. The one behind that is not meant.
					if (gone != null && place == beforeGone) continue;
					var next = list.Skip(place + 1).FirstOrDefault(file => exists(file.FilePath));
					if (next != null) return new ContinueWatching(next.FilePath, gone, null);
					if (gone == null) return new ContinueWatching(null, null, path);
					continue;
				}
				if (isShown && exists(path)) return new ContinueWatching(path, gone, null);
				if (gone == null)
				{
					gone = path;
					beforeGone = isShown ? place - 1 : place;
				}
			}
			return new ContinueWatching(null, gone, null);
		}
	}
}
