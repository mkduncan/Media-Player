using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer
{
	internal sealed class PlaylistColumnLayout
	{
		public const int MinColumnWidth = 24;
		public const int MaxColumnWidth = 2000;

		private readonly List<int> _displayOrder = new();
		private readonly HashSet<string> _hiddenKeys = new(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, int> _columnWidths = new(StringComparer.OrdinalIgnoreCase);

		public static bool IsValidColumnWidth(int width) =>
			width >= MinColumnWidth && width <= MaxColumnWidth;

		public static Dictionary<string, int> SanitizeColumnWidths(IReadOnlyDictionary<string, int>? widths)
		{
			var clean = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			if (widths == null) return clean;
			foreach (var kvp in widths)
			{
				var canonical = PlaylistColumns.TryCanonicalizeColumnKey(kvp.Key);
				if (canonical != null && IsValidColumnWidth(kvp.Value))
				{
					clean[canonical] = kvp.Value;
				}
			}
			return clean;
		}

		public void Reset(bool extended, bool preserveWidths = false)
		{
			_displayOrder.Clear();
			_hiddenKeys.Clear();
			if (!preserveWidths)
			{
				_columnWidths.Clear();
			}
			var specs = PlaylistColumns.GetSpecs(extended);
			for (int i = 0; i < specs.Count; i++)
			{
				_displayOrder.Add(i);
			}
		}

		public void Load(
			bool extended,
			IReadOnlyList<string>? orderKeys,
			IReadOnlyList<string>? hiddenKeys,
			IReadOnlyDictionary<string, int>? columnWidths = null)
		{
			Reset(extended);
			foreach (var kvp in SanitizeColumnWidths(columnWidths))
			{
				_columnWidths[kvp.Key] = kvp.Value;
			}
			if (hiddenKeys != null)
			{
				foreach (var key in hiddenKeys)
				{
					if (!string.IsNullOrWhiteSpace(key))
					{
						_hiddenKeys.Add(key);
					}
				}
			}

			if (orderKeys == null || orderKeys.Count == 0) return;

			var specs = PlaylistColumns.GetSpecs(extended);
			var keyToIndex = specs.Select((s, i) => (s.Key, i)).ToDictionary(x => x.Key, x => x.i, StringComparer.OrdinalIgnoreCase);
			var newOrder = new List<int>();
			foreach (var key in orderKeys)
			{
				if (keyToIndex.TryGetValue(key, out var idx) && !newOrder.Contains(idx))
				{
					newOrder.Add(idx);
				}
			}

			foreach (var idx in _displayOrder)
			{
				if (!newOrder.Contains(idx))
				{
					// An order that an older version saved does not name these two. They go where they are without a saved order.
					int before = specs[idx].Key is "watched" or "lastPlayed" ? newOrder.IndexOf(idx - 1) : -1;
					newOrder.Insert(before < 0 ? newOrder.Count : before + 1, idx);
				}
			}

			_displayOrder.Clear();
			_displayOrder.AddRange(newOrder);
		}

		public IReadOnlyList<string> GetOrderedVisibleKeys(bool extended)
		{
			var specs = PlaylistColumns.GetSpecs(extended);
			return _displayOrder
				.Where(i => i >= 0 && i < specs.Count && !_hiddenKeys.Contains(specs[i].Key))
				.Select(i => specs[i].Key)
				.ToList();
		}

		public IReadOnlyList<string> GetColumnOrderKeysForSave(bool extended)
		{
			var specs = PlaylistColumns.GetSpecs(extended);
			return _displayOrder
				.Where(i => i >= 0 && i < specs.Count)
				.Select(i => specs[i].Key)
				.ToList();
		}

		public IReadOnlyList<string> HiddenKeys => _hiddenKeys.ToList();

		public int GetColumnWidth(PlaylistColumnSpec spec) =>
			_columnWidths.TryGetValue(spec.Key, out var width)
				? width
				: spec.Width;

		public bool SetColumnWidth(string key, int logicalWidth)
		{
			var canonical = PlaylistColumns.TryCanonicalizeColumnKey(key);
			if (canonical == null || !IsValidColumnWidth(logicalWidth)) return false;
			if (_columnWidths.TryGetValue(canonical, out var existing) && existing == logicalWidth) return false;
			_columnWidths[canonical] = logicalWidth;
			return true;
		}

		public Dictionary<string, int> GetColumnWidthsForSave() =>
			new(_columnWidths, StringComparer.OrdinalIgnoreCase);

		public int SpecIndexFromDisplay(int displayIndex, bool extended)
		{
			var visible = GetVisibleSpecIndices(extended);
			if (displayIndex < 0 || displayIndex >= visible.Count) return -1;
			return visible[displayIndex];
		}

		public int DisplayIndexFromSpec(int specIndex, bool extended)
		{
			var visible = GetVisibleSpecIndices(extended);
			return visible.IndexOf(specIndex);
		}

		public void MoveDisplayIndex(int oldDisplayIndex, int newDisplayIndex, bool extended)
		{
			var visible = GetVisibleSpecIndices(extended);
			if (oldDisplayIndex < 0 || oldDisplayIndex >= visible.Count) return;
			if (newDisplayIndex < 0 || newDisplayIndex >= visible.Count) return;
			if (oldDisplayIndex == newDisplayIndex) return;
			var specIndex = visible[oldDisplayIndex];
			_displayOrder.Remove(specIndex);
			var targetSpec = visible[newDisplayIndex];
			var insertAt = _displayOrder.IndexOf(targetSpec);
			if (insertAt < 0) insertAt = _displayOrder.Count;
			if (newDisplayIndex > oldDisplayIndex) insertAt++;
			_displayOrder.Insert(Math.Min(insertAt, _displayOrder.Count), specIndex);
		}

		public bool MoveColumnByKey(string key, int delta, bool extended)
		{
			if (string.IsNullOrWhiteSpace(key) || delta == 0) return false;
			var specIndex = PlaylistColumns.IndexOfKey(key, extended);
			if (specIndex < 0) return false;
			var oldDisplayIndex = DisplayIndexFromSpec(specIndex, extended);
			if (oldDisplayIndex < 0) return false;
			var visibleCount = GetVisibleSpecIndices(extended).Count;
			var newDisplayIndex = oldDisplayIndex + delta;
			if (newDisplayIndex < 0 || newDisplayIndex >= visibleCount) return false;
			MoveDisplayIndex(oldDisplayIndex, newDisplayIndex, extended);
			return true;
		}

		public void HideColumn(string key) => _hiddenKeys.Add(key);

		public void ShowColumn(string key) => _hiddenKeys.Remove(key);

		public bool IsHidden(string key) => _hiddenKeys.Contains(key);

		public IReadOnlyList<PlaylistColumnSpec> GetVisibleSpecs(bool extended)
		{
			var specs = PlaylistColumns.GetSpecs(extended);
			return GetVisibleSpecIndices(extended).Select(i => specs[i]).ToList();
		}

		private List<int> GetVisibleSpecIndices(bool extended)
		{
			var specs = PlaylistColumns.GetSpecs(extended);
			return _displayOrder
				.Where(i => i >= 0 && i < specs.Count && !_hiddenKeys.Contains(specs[i].Key))
				.ToList();
		}
	}
}
