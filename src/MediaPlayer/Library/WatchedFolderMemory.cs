using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MediaPlayer
{
	/// <summary>
	/// Remembers which files of the watched folders have been in the playlist. A file that is in the folder but not in
	/// the playlist is new when it is not remembered here; otherwise the user took it out, and it stays out.
	/// </summary>
	internal sealed class WatchedFolderMemory
	{
		private readonly object _lock = new();
		private readonly string _path;
		private readonly Dictionary<string, HashSet<string>> _folders = new(StringComparer.OrdinalIgnoreCase);
		private bool _changed;

		public WatchedFolderMemory(string path, bool startEmpty = false)
		{
			_path = path;
			try
			{
				if (startEmpty || !File.Exists(path)) return;
				var saved = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path));
				foreach (var (folder, files) in saved ?? new())
				{
					_folders[folder] = new HashSet<string>(files ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
			{
				Logger.Log(Logger.Level.Warning, $"The list of files in watched folders could not be read: {ex.Message}");
			}
		}

		public bool Knows(string folder, string file)
		{
			lock (_lock) return _folders.TryGetValue(folder, out var files) && files.Contains(Path.GetRelativePath(folder, file));
		}

		public void Remember(string folder, IEnumerable<string> files)
		{
			lock (_lock)
			{
				if (!_folders.TryGetValue(folder, out var known)) _folders[folder] = known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var file in files) _changed |= known.Add(Path.GetRelativePath(folder, file));
			}
		}

		/// <summary>Forgets files that are gone, so that a later file with the same name is new.</summary>
		public void ForgetAllBut(string folder, IEnumerable<string> files)
		{
			lock (_lock)
			{
				if (!_folders.TryGetValue(folder, out var known)) return;
				int before = known.Count;
				known.IntersectWith(files.Select(f => Path.GetRelativePath(folder, f)).ToHashSet(StringComparer.OrdinalIgnoreCase));
				_changed |= known.Count != before;
			}
		}

		/// <summary>Forgets folders that are not watched any more.</summary>
		public void KeepFolders(IReadOnlyCollection<string> folders)
		{
			lock (_lock)
			{
				foreach (var folder in _folders.Keys.Except(folders, StringComparer.OrdinalIgnoreCase).ToList())
				{
					_folders.Remove(folder);
					_changed = true;
				}
			}
		}

		public void MoveFolder(string oldFolder, string newFolder)
		{
			lock (_lock)
			{
				if (!_folders.Remove(oldFolder, out var files)) return;
				_folders[newFolder] = files;
				_changed = true;
			}
		}

		public void Save()
		{
			lock (_lock)
			{
				if (!_changed) return;
				try
				{
					// Written next to the file and then moved, so that a crash leaves the old list or the new one.
					var temporary = _path + ".tmp";
					File.WriteAllText(temporary, JsonSerializer.Serialize(_folders));
					File.Move(temporary, _path, overwrite: true);
					_changed = false;
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Warning, $"The list of files in watched folders could not be saved: {ex.Message}");
				}
			}
		}
	}
}
