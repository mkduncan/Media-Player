using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	internal static class PlaylistPathIndex
	{
		public static void Rebuild(IReadOnlyList<VideoFileInfo> playlist, IDictionary<string, int> index)
		{
			index.Clear();
			for (int i = 0; i < playlist.Count; i++)
			{
				index[playlist[i].FilePath] = i;
			}
		}

		public static bool TryGetIndex(IDictionary<string, int> index, string path, out int playlistIndex)
		{
			return index.TryGetValue(path, out playlistIndex);
		}

		public static void SetIndex(IDictionary<string, int> index, string path, int playlistIndex)
		{
			index[path] = playlistIndex;
		}

		public static void RemovePath(IDictionary<string, int> index, string path)
		{
			index.Remove(path);
		}
	}
}
