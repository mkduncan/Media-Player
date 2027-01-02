using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace MediaPlayer
{
	public readonly record struct PlaylistSortEntry(string ColumnKey, SortOrder Order);

	public sealed class PlaylistSortStack
	{
		public const int MaxLevels = 3;
		/// <summary>Instead of a column: the order that the user gave the list.</summary>
		internal const string OwnOrderKey = "own";
		private readonly List<PlaylistSortEntry> _entries = new();

		public IReadOnlyList<PlaylistSortEntry> Entries => _entries;

		public void Clear() => _entries.Clear();

		public void SetLevel(int level, string columnKey, SortOrder order)
		{
			if (level < 1 || level > MaxLevels) return;
			for (int i = _entries.Count; i < level; i++)
			{
				_entries.Add(new PlaylistSortEntry(string.Empty, SortOrder.Ascending));
			}

			_entries[level - 1] = new PlaylistSortEntry(columnKey, order);
			for (int i = _entries.Count - 1; i >= level; i--)
			{
				if (string.IsNullOrEmpty(_entries[i].ColumnKey))
				{
					_entries.RemoveAt(i);
				}
			}
		}

		public void Load(IEnumerable<PlaylistSortEntry>? entries)
		{
			_entries.Clear();
			if (entries == null) return;
			foreach (var entry in entries.Take(MaxLevels))
			{
				if (!string.IsNullOrWhiteSpace(entry.ColumnKey))
				{
					_entries.Add(entry);
				}
			}
		}

		/// <summary>Returns <paramref name="files"/> ordered by this stack. The sort is stable, so entries that
		/// compare equal keep their input order.</summary>
		public List<VideoFileInfo> Apply(IEnumerable<VideoFileInfo> files, bool extended) =>
			files.OrderBy(f => f, Comparer<VideoFileInfo>.Create((a, b) => Compare(a, b, extended))).ToList();

		public int Compare(VideoFileInfo? a, VideoFileInfo? b, bool extended)
		{
			if (a == null && b == null) return 0;
			if (a == null) return -1;
			if (b == null) return 1;
			if (_entries.Count == 0) return 0;

			foreach (var entry in _entries)
			{
				var specIndex = PlaylistColumns.IndexOfKey(entry.ColumnKey, extended);
				var result = PlaylistColumns.Compare(a, b, specIndex, extended, entry.Order);
				if (result != 0) return result;
			}

			return 0;
		}
	}
}
