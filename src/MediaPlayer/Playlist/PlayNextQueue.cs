using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	internal sealed class PlayNextQueue
	{
		private readonly List<string> _entries = new();

		public int Count => _entries.Count;

		public IReadOnlyList<string> Snapshot() => _entries.ToArray();

		public bool Contains(string? filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return false;
			string trimmed = filePath.Trim();
			for (int i = 0; i < _entries.Count; i++)
			{
				if (string.Equals(_entries[i], trimmed, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
			return false;
		}

		public bool Enqueue(string? filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return false;
			string trimmed = filePath.Trim();
			if (Contains(trimmed)) return false;
			_entries.Add(trimmed);
			return true;
		}

		public int EnqueueRange(IEnumerable<string>? filePaths)
		{
			if (filePaths == null) return 0;
			int added = 0;
			foreach (var path in filePaths)
			{
				if (Enqueue(path)) added++;
			}
			return added;
		}

		public bool TryDequeueNextIndex(IReadOnlyDictionary<string, int> pathIndex, out int playlistIndex)
		{
			while (_entries.Count > 0)
			{
				var candidate = _entries[0];
				_entries.RemoveAt(0);
				if (pathIndex.TryGetValue(candidate, out var idx))
				{
					playlistIndex = idx;
					return true;
				}
			}
			playlistIndex = -1;
			return false;
		}

		public bool TryRemoveAt(int index, out string? removedPath)
		{
			if (index < 0 || index >= _entries.Count)
			{
				removedPath = null;
				return false;
			}
			removedPath = _entries[index];
			_entries.RemoveAt(index);
			return true;
		}

		public bool Remove(string? filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return false;
			string trimmed = filePath.Trim();
			for (int i = 0; i < _entries.Count; i++)
			{
				if (string.Equals(_entries[i], trimmed, StringComparison.OrdinalIgnoreCase))
				{
					_entries.RemoveAt(i);
					return true;
				}
			}
			return false;
		}

		public int PruneMissing(IReadOnlyDictionary<string, int> pathIndex)
		{
			int removed = 0;
			for (int i = _entries.Count - 1; i >= 0; i--)
			{
				if (!pathIndex.ContainsKey(_entries[i]))
				{
					_entries.RemoveAt(i);
					removed++;
				}
			}
			return removed;
		}

		public int Clear()
		{
			int previous = _entries.Count;
			_entries.Clear();
			return previous;
		}

		public static List<string> SanitizeEntries(IEnumerable<string>? entries)
		{
			var result = new List<string>();
			if (entries == null) return result;
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var raw in entries)
			{
				if (string.IsNullOrWhiteSpace(raw)) continue;
				string trimmed = raw.Trim();
				if (seen.Add(trimmed))
				{
					result.Add(trimmed);
				}
			}
			return result;
		}

		public void Load(IEnumerable<string>? filePaths)
		{
			_entries.Clear();
			EnqueueRange(filePaths);
		}

		public bool TryMove(int fromIndex, int toIndex)
		{
			if (fromIndex < 0 || fromIndex >= _entries.Count ||
				toIndex < 0 || toIndex >= _entries.Count ||
				fromIndex == toIndex)
			{
				return false;
			}
			var item = _entries[fromIndex];
			_entries.RemoveAt(fromIndex);
			_entries.Insert(toIndex, item);
			return true;
		}

		public bool MoveUp(int index) => TryMove(index, index - 1);

		public bool MoveDown(int index) => TryMove(index, index + 1);
	}
}
