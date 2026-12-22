using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer
{
	internal enum PlaylistUndoKind
	{
		RemoveEntries,
		ClearPlaylist
	}

	internal sealed class PlaylistUndoEntry
	{
		public PlaylistUndoEntry(
			PlaylistUndoKind kind,
			IReadOnlyList<VideoFileInfo> playlistSnapshot,
			IReadOnlyList<string> selectedFilePaths,
			string? focusedFilePath,
			string? currentPlayingFilePath,
			int affectedCount)
		{
			Kind = kind;
			PlaylistSnapshot = playlistSnapshot.ToList();
			SelectedFilePaths = selectedFilePaths.ToList();
			FocusedFilePath = focusedFilePath;
			CurrentPlayingFilePath = currentPlayingFilePath;
			AffectedCount = affectedCount;
		}

		public PlaylistUndoKind Kind { get; }
		public IReadOnlyList<VideoFileInfo> PlaylistSnapshot { get; }
		public IReadOnlyList<string> SelectedFilePaths { get; }
		public string? FocusedFilePath { get; }
		public string? CurrentPlayingFilePath { get; }
		public int AffectedCount { get; }
	}

	/// <summary>
	/// Bounded LIFO stack of reversible playlist edits (removal and clear).
	/// </summary>
	internal sealed class PlaylistUndoHistory
	{
		public const int DefaultMaxEntries = 20;

		private readonly int _maxEntries;
		private readonly LinkedList<PlaylistUndoEntry> _entries = new();

		public PlaylistUndoHistory(int maxEntries = DefaultMaxEntries)
		{
			_maxEntries = Math.Max(1, maxEntries);
		}

		public bool CanUndo => _entries.Count > 0;
		public int Count => _entries.Count;

		public void Push(PlaylistUndoEntry? entry)
		{
			if (entry == null) return;
			_entries.AddLast(entry);
			while (_entries.Count > _maxEntries)
			{
				_entries.RemoveFirst();
			}
		}

		public bool TryPop(out PlaylistUndoEntry? entry)
		{
			if (_entries.Count == 0)
			{
				entry = null;
				return false;
			}
			entry = _entries.Last!.Value;
			_entries.RemoveLast();
			return true;
		}

		public void Clear() => _entries.Clear();
	}
}
