using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer
{
	/// <summary>The order that the user gave the list, as a place for each video. A change gives a new one, so undo can keep the one before.</summary>
	internal sealed class OwnOrder
	{
		internal static readonly OwnOrder None = new(new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));

		// Numbers between two places are used up after many moves to the same spot. Then all places are counted anew.
		private const double SmallestGap = 1e-6;
		private readonly Dictionary<string, double> _places;
		// Set by a move that gave new places to these videos only. Weak, or every order of the evening would stay in memory.
		private WeakReference<OwnOrder>? _movedFrom;
		private IReadOnlyList<string> _moved = Array.Empty<string>();

		/// <param name="places">Ignores the case of the paths. Nobody may change it afterwards.</param>
		public OwnOrder(Dictionary<string, double> places) => _places = places;

		private OwnOrder Copy() => new(new Dictionary<string, double>(_places, _places.Comparer));

		public int Count => _places.Count;

		public double? PlaceOf(string? filePath) =>
			filePath != null && _places.TryGetValue(filePath, out var place) ? place : null;

		/// <summary>The videos in this order. Those without a place come last, in the order that they have now, and get one.</summary>
		public (OwnOrder Order, VideoFileInfo[] Files) Sort(IReadOnlyList<VideoFileInfo> files)
		{
			var places = new double[files.Count];
			for (int i = 0; i < places.Length; i++)
			{
				if (!_places.TryGetValue(files[i].FilePath, out places[i])) return WithAtEnd(files.Select(file => file.FilePath)).Sort(files);
			}
			var sorted = files.ToArray();
			Array.Sort(places, sorted);
			return (this, sorted);
		}

		/// <summary>Those that have no place yet go to the end.</summary>
		public OwnOrder WithAtEnd(IEnumerable<string> filePaths)
		{
			var missing = filePaths.Where(path => !_places.ContainsKey(path)).ToList();
			if (missing.Count == 0) return this;
			double next = _places.Count == 0 ? 0 : _places.Values.Max() + 1;
			var changed = Copy();
			changed._places.EnsureCapacity(_places.Count + missing.Count);
			foreach (var path in missing)
			{
				if (changed._places.TryAdd(path, next)) next++;
			}
			return changed;
		}

		public OwnOrder Without(IReadOnlyCollection<string> filePaths)
		{
			if (_places.Count == 0) return this;
			var changed = Copy();
			foreach (var path in filePaths) changed._places.Remove(path);
			return changed;
		}

		/// <summary>Only the places of these videos. Each is named once.</summary>
		public OwnOrder Only(IReadOnlyCollection<string> filePaths)
		{
			if (_places.Count == 0 || filePaths.Count(_places.ContainsKey) == _places.Count) return this;
			var kept = new HashSet<string>(filePaths, StringComparer.OrdinalIgnoreCase);
			return Without(_places.Keys.Where(path => !kept.Contains(path)).ToList());
		}

		/// <summary>A place goes with its video to the new path. Of two that become one, the first place stays.</summary>
		public OwnOrder Relinked(IReadOnlyDictionary<string, string> pathMap)
		{
			if (_places.Count == 0) return this;
			var changed = Copy();
			// All are taken out first, because a new path can be the old one of another video.
			var moved = new List<(string Path, double Place)>();
			foreach (var (oldPath, newPath) in pathMap)
			{
				if (changed._places.Remove(oldPath, out var place)) moved.Add((newPath, place));
			}
			foreach (var (path, place) in moved)
			{
				changed._places[path] = changed._places.TryGetValue(path, out var other) ? Math.Min(other, place) : place;
			}
			return changed;
		}

		/// <summary>Puts the videos, which have places, together between two others. Without one of these they go to that end.</summary>
		public OwnOrder Moved(IReadOnlyList<string> filePaths, string? after, string? before)
		{
			var changed = Copy();
			double? low = changed.PlaceOf(after);
			double? high = changed.PlaceOf(before);
			if (low == null && high == null) return this;
			if (low != null && high != null && (high - low) / (filePaths.Count + 1) < SmallestGap)
			{
				int number = 0;
				foreach (var path in _places.OrderBy(pair => pair.Value).Select(pair => pair.Key)) changed._places[path] = number++;
				low = changed.PlaceOf(after);
				high = changed.PlaceOf(before);
			}
			else
			{
				changed._movedFrom = new WeakReference<OwnOrder>(this);
				changed._moved = filePaths;
			}
			double step = low != null && high != null ? (high.Value - low.Value) / (filePaths.Count + 1) : 1;
			double first = low + step ?? high!.Value - filePaths.Count;
			for (int i = 0; i < filePaths.Count; i++) changed._places[filePaths[i]] = first + (i * step);
			return changed;
		}

		/// <summary>What the database has to change when it still holds <paramref name="saved"/>.</summary>
		public (List<PlaylistDatabase.OwnOrderRow> Changed, List<string> Removed) ChangesSince(OwnOrder saved)
		{
			var changed = new List<PlaylistDatabase.OwnOrderRow>();
			var removed = new List<string>();
			if (ReferenceEquals(this, saved)) return (changed, removed);
			if (_movedFrom != null && _movedFrom.TryGetTarget(out var from) && ReferenceEquals(from, saved))
			{
				changed.AddRange(_moved.Select(path => new PlaylistDatabase.OwnOrderRow(path, _places[path])));
				return (changed, removed);
			}
			int known = 0;
			foreach (var (path, place) in _places)
			{
				var before = saved.PlaceOf(path);
				if (before != null) known++;
				if (before != place) changed.Add(new PlaylistDatabase.OwnOrderRow(path, place));
			}
			if (known < saved.Count) removed.AddRange(saved._places.Keys.Where(path => !_places.ContainsKey(path)));
			return (changed, removed);
		}
	}
}
