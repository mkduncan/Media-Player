using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer
{
	internal enum PlaylistUndoKind
	{
		RemoveEntries,
		ClearPlaylist,
		MarkWatched,
		Move
	}

	/// <summary>Videos that were marked as seen or as new, and what the database held about them before.</summary>
	internal sealed record WatchMark(
		IReadOnlyList<string> FilePaths,
		bool IsSeen,
		string MarkedUtc,
		IReadOnlyList<PlaylistDatabase.WatchRowsBeforeMark> Before);

	/// <summary>Videos that were moved in the list, and the order and the sorting to go back to.</summary>
	internal sealed record OrderMove(IReadOnlyList<string> FilePaths, OwnOrder Order, IReadOnlyList<PlaylistSortEntry> Sorting);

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

		public PlaylistUndoEntry(WatchMark mark)
			: this(PlaylistUndoKind.MarkWatched, Array.Empty<VideoFileInfo>(), mark.FilePaths, null, null, mark.FilePaths.Count)
		{
			Mark = mark;
		}

		public PlaylistUndoEntry(OrderMove move)
			: this(PlaylistUndoKind.Move, Array.Empty<VideoFileInfo>(), move.FilePaths, null, null, move.FilePaths.Count)
		{
			Move = move;
		}

		public PlaylistUndoKind Kind { get; }
		public IReadOnlyList<VideoFileInfo> PlaylistSnapshot { get; }
		public IReadOnlyList<string> SelectedFilePaths { get; }
		public string? FocusedFilePath { get; }
		public string? CurrentPlayingFilePath { get; }
		public int AffectedCount { get; }
		/// <summary>Only for <see cref="PlaylistUndoKind.MarkWatched"/>, which does not change the playlist.</summary>
		public WatchMark? Mark { get; }
		/// <summary>Only for <see cref="PlaylistUndoKind.Move"/>.</summary>
		public OrderMove? Move { get; }
		/// <summary>The user's own order at that time, for the videos that come back.</summary>
		public OwnOrder OwnOrder { get; init; } = OwnOrder.None;
		/// <summary>What else was saved when the playlist was cleared, so that taking it back restores that too.</summary>
		public IReadOnlyList<HiddenPlaylistRow> HiddenRows { get; set; } = Array.Empty<HiddenPlaylistRow>();
	}

	/// <summary>
	/// Bounded LIFO undo/redo stacks of reversible playlist edits (removal, clear, moves, and marks as seen or new).
	/// </summary>
	internal sealed class PlaylistUndoHistory
	{
		public const int DefaultMaxEntries = 20;

		private readonly int _maxEntries;
		private readonly LinkedList<PlaylistUndoEntry> _entries = new();
		private readonly LinkedList<PlaylistUndoEntry> _redoEntries = new();

		public PlaylistUndoHistory(int maxEntries = DefaultMaxEntries)
		{
			_maxEntries = Math.Max(1, maxEntries);
		}

		public bool CanUndo => _entries.Count > 0;
		public bool CanRedo => _redoEntries.Count > 0;
		public int Count => _entries.Count;
		public int RedoCount => _redoEntries.Count;

		public void Push(PlaylistUndoEntry? entry)
		{
			if (entry == null) return;
			_redoEntries.Clear();
			PushBounded(_entries, entry);
		}

		public void PushUndoFromRedo(PlaylistUndoEntry? entry)
		{
			if (entry == null) return;
			PushBounded(_entries, entry);
		}

		public void PushRedo(PlaylistUndoEntry? entry)
		{
			if (entry == null) return;
			PushBounded(_redoEntries, entry);
		}

		public PlaylistUndoEntry? Peek() => _entries.Last?.Value;

		public PlaylistUndoEntry? PeekRedo() => _redoEntries.Last?.Value;

		public bool TryPop(out PlaylistUndoEntry? entry) => TryPopLast(_entries, out entry);

		public bool TryPopRedo(out PlaylistUndoEntry? entry) => TryPopLast(_redoEntries, out entry);

		public void ClearRedo() => _redoEntries.Clear();

		public void Clear()
		{
			_entries.Clear();
			_redoEntries.Clear();
		}

		private void PushBounded(LinkedList<PlaylistUndoEntry> stack, PlaylistUndoEntry entry)
		{
			stack.AddLast(entry);
			while (stack.Count > _maxEntries)
			{
				stack.RemoveFirst();
			}
		}

		private static bool TryPopLast(LinkedList<PlaylistUndoEntry> stack, out PlaylistUndoEntry? entry)
		{
			if (stack.Count == 0)
			{
				entry = null;
				return false;
			}
			entry = stack.Last!.Value;
			stack.RemoveLast();
			return true;
		}
	}
}
