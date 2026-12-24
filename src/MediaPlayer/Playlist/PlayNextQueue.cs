using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	internal sealed class PlayNextQueue
	{
		private readonly List<string> _entries = new();

		public int Count => _entries.Count;

		public IReadOnlyList<string> Snapshot() => _entries.ToArray();

		public bool Contains(string? filePath) => IndexOf(filePath) >= 0;

		private int IndexOf(string? filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return -1;
			string trimmed = filePath.Trim();
			return _entries.FindIndex(entry => string.Equals(entry, trimmed, StringComparison.OrdinalIgnoreCase));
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
			int index = IndexOf(filePath);
			if (index < 0) return false;
			_entries.RemoveAt(index);
			return true;
		}

		public int PruneMissing(IReadOnlyDictionary<string, int> pathIndex) =>
			_entries.RemoveAll(entry => !pathIndex.ContainsKey(entry));

		public int RemoveAll(ISet<string> filePaths) => _entries.RemoveAll(filePaths.Contains);

		public int RemoveAllExcept(ISet<string> filePaths) => _entries.RemoveAll(entry => !filePaths.Contains(entry));

		public int RelinkPaths(IReadOnlyDictionary<string, string>? pathMap)
		{
			if (pathMap == null || pathMap.Count == 0 || _entries.Count == 0) return 0;
			int updated = 0;
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var rebuilt = new List<string>(_entries.Count);
			for (int i = 0; i < _entries.Count; i++)
			{
				var current = _entries[i];
				if (pathMap.TryGetValue(current, out var replacement) && !string.IsNullOrWhiteSpace(replacement))
				{
					current = replacement.Trim();
					updated++;
				}
				if (seen.Add(current))
				{
					rebuilt.Add(current);
				}
			}
			_entries.Clear();
			_entries.AddRange(rebuilt);
			return updated;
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

		/// <summary>Moves an entry by <paramref name="delta"/> places; false when it is gone or already at that end.</summary>
		public bool TryMove(string? filePath, int delta)
		{
			int from = IndexOf(filePath);
			int to = from + delta;
			if (from < 0 || delta == 0 || to < 0 || to >= _entries.Count) return false;
			var item = _entries[from];
			_entries.RemoveAt(from);
			_entries.Insert(to, item);
			return true;
		}
	}
}
