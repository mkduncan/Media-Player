using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MediaPlayer
{
	/// <summary>
	/// Says when a watched folder may have changed. File events are only a hint: Windows drops them when too many come
	/// at once, and there are none while the program is closed or a drive is away. So nothing is concluded from a
	/// single event; the listener compares the whole folder (<see cref="WatchedFolderContents"/>).
	/// </summary>
	internal sealed class WatchedFolderService : IDisposable
	{
		private sealed class Watched
		{
			public FileSystemWatcher? Watcher;
			public DriveEjectNotice? EjectNotice;
			public bool Available;
			public bool Warned;
			/// <summary>Until this tick count the folder is left alone, so that its drive can be ejected.</summary>
			public long LetGoUntil;
			public long? HintedAt;
			public long DueAt;
		}

		private const long LetGoMs = 60_000;

		private readonly object _lock = new();
		private readonly Dictionary<string, Watched> _folders = new(StringComparer.OrdinalIgnoreCase);
		private readonly System.Threading.Timer _timer;
		private readonly long _quietMs;
		private readonly long _longestMs;
		private readonly long _pollMs;
		private long _nextPollAt;
		private bool _polling;
		private bool _disposed;

		/// <summary>Raised on a pool thread, about a second after the last change, or sooner while changes keep coming.</summary>
		public event Action<IReadOnlyList<string>>? FoldersChanged;

		public WatchedFolderService(TimeSpan? quiet = null, TimeSpan? longest = null, TimeSpan? poll = null)
		{
			_quietMs = (long)(quiet ?? TimeSpan.FromSeconds(1)).TotalMilliseconds;
			_longestMs = (long)(longest ?? TimeSpan.FromSeconds(10)).TotalMilliseconds;
			_pollMs = (long)(poll ?? TimeSpan.FromSeconds(30)).TotalMilliseconds;
			_timer = new System.Threading.Timer(_ => OnTimer(), null, Timeout.Infinite, Timeout.Infinite);
		}

		/// <summary>The folders to watch from now on. Each new one is reported once, also when it is not there now.</summary>
		public void SetFolders(IEnumerable<string> folders)
		{
			var wanted = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);
			var dropped = new List<Watched>();
			lock (_lock)
			{
				if (_disposed) return;
				foreach (var folder in _folders.Keys.Where(f => !wanted.Contains(f)).ToList())
				{
					dropped.Add(_folders[folder]);
					_folders.Remove(folder);
				}
				foreach (var folder in wanted.Where(f => !_folders.ContainsKey(f)))
				{
					_folders[folder] = new Watched();
					HintLocked(folder, _quietMs);
				}
				_nextPollAt = Environment.TickCount64;
				ScheduleLocked();
			}
			dropped.ForEach(LetGo);
		}

		/// <summary>Asks for another comparison of the folder after the delay, or after the usual one.</summary>
		public void Hint(string folder, TimeSpan? delay = null)
		{
			lock (_lock)
			{
				HintLocked(folder, (long?)delay?.TotalMilliseconds ?? _quietMs);
				ScheduleLocked();
			}
		}

		internal bool IsWatchingForTests(string folder)
		{
			lock (_lock) return _folders.TryGetValue(folder, out var watched) && watched.Watcher != null;
		}

		internal void PollForTests()
		{
			lock (_lock)
			{
				_nextPollAt = Environment.TickCount64;
				ScheduleLocked();
			}
		}

		internal void LoseEventsForTests(string folder) => OnWatcherError(folder, new InternalBufferOverflowException());

		internal void EjectForTests(string folder, DriveEjectStep step) => OnEject(folder, step);

		private void HintLocked(string folder, long delayMs)
		{
			if (_disposed || !_folders.TryGetValue(folder, out var watched)) return;
			long now = Environment.TickCount64;
			watched.HintedAt ??= now;
			watched.DueAt = Math.Min(now + delayMs, watched.HintedAt.Value + Math.Max(delayMs, _longestMs));
		}

		private void ScheduleLocked()
		{
			if (_disposed || _folders.Count == 0) return;
			// While a poll runs, which can take long on a failing drive, its end sets the timer for the next one.
			long next = _folders.Values.Where(w => w.HintedAt != null).Select(w => w.DueAt).Append(_polling ? long.MaxValue : _nextPollAt).Min();
			if (next == long.MaxValue) return;
			_timer.Change(Math.Max(10, next - Environment.TickCount64), Timeout.Infinite);
		}

		private void OnTimer()
		{
			bool poll;
			lock (_lock)
			{
				if (_disposed) return;
				poll = !_polling && Environment.TickCount64 >= _nextPollAt;
				if (poll)
				{
					_polling = true;
					_nextPollAt = Environment.TickCount64 + _pollMs;
				}
			}
			if (poll) Poll();

			List<string> due;
			lock (_lock)
			{
				if (_disposed) return;
				if (poll) _polling = false;
				long now = Environment.TickCount64;
				due = _folders.Where(f => f.Value.HintedAt != null && f.Value.DueAt <= now).Select(f => f.Key).ToList();
				foreach (var folder in due) _folders[folder].HintedAt = null;
				ScheduleLocked();
			}
			if (due.Count > 0) FoldersChanged?.Invoke(due);
		}

		/// <summary>Finds folders that came back or went away, such as those on a drive that was plugged in or out.</summary>
		private void Poll()
		{
			List<string> folders;
			lock (_lock)
			{
				long now = Environment.TickCount64;
				folders = _folders.Where(f => f.Value.LetGoUntil <= now).Select(f => f.Key).ToList();
			}
			foreach (var folder in folders)
			{
				bool available = Directory.Exists(folder);
				Watched? old = null;
				lock (_lock)
				{
					if (_disposed || !_folders.TryGetValue(folder, out var watched)) continue;
					if (watched.Available != available)
					{
						watched.Available = available;
						HintLocked(folder, _quietMs);
					}
					if (available && watched.Watcher != null) continue;
					if (!available)
					{
						old = new Watched { Watcher = watched.Watcher, EjectNotice = watched.EjectNotice };
						watched.Watcher = null;
						watched.EjectNotice = null;
					}
				}
				if (old != null) LetGo(old);
				if (available) Watch(folder);
			}
		}

		private void Watch(string folder)
		{
			var started = new Watched();
			try
			{
				started.EjectNotice = DriveEjectNotice.Create(folder, step => OnEject(folder, step));
				// The default filter also reports every write; names are enough, because the listener looks for itself.
				started.Watcher = new FileSystemWatcher(folder)
				{
					IncludeSubdirectories = true,
					InternalBufferSize = 65_536,
					NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
				};
				started.Watcher.Created += (_, e) => OnNamed(folder, e.FullPath);
				started.Watcher.Deleted += (_, _) => Hint(folder);
				started.Watcher.Renamed += (_, _) => Hint(folder);
				started.Watcher.Error += (_, e) => OnWatcherError(folder, e.GetException());
				started.Watcher.EnableRaisingEvents = true;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
			{
				LetGo(started);
				lock (_lock)
				{
					if (!_folders.TryGetValue(folder, out var watched) || watched.Warned) return;
					watched.Warned = true;
				}
				Logger.Log(Logger.Level.Warning, $"Could not watch '{folder}': {ex.Message}");
				return;
			}

			lock (_lock)
			{
				if (!_disposed && _folders.TryGetValue(folder, out var watched) && watched.Watcher == null)
				{
					(watched.Watcher, started.Watcher) = (started.Watcher, null);
					(watched.EjectNotice, started.EjectNotice) = (started.EjectNotice, watched.EjectNotice);
					// Something may have changed before the events began.
					HintLocked(folder, _quietMs);
				}
			}
			LetGo(started);
		}

		private void OnNamed(string folder, string path)
		{
			// A new file that is not a video changes nothing, but a new folder may hold videos already.
			if (PathValidator.IsVideoFile(Path.GetExtension(path)) || Directory.Exists(path)) Hint(folder);
		}

		private void OnWatcherError(string folder, Exception error)
		{
			Logger.Log(Logger.Level.Info, $"The events of '{folder}' were interrupted: {error.Message}");
			StartAgain(folder);
		}

		private void OnEject(string folder, DriveEjectStep step)
		{
			Logger.Log(Logger.Level.Info, $"Eject of the drive of '{folder}': {step}");
			if (step != DriveEjectStep.Asked)
			{
				StartAgain(folder);
				return;
			}
			FileSystemWatcher? watcher;
			lock (_lock)
			{
				if (_disposed || !_folders.TryGetValue(folder, out var watched)) return;
				watcher = watched.Watcher;
				watched.Watcher = null;
				watched.LetGoUntil = Environment.TickCount64 + LetGoMs;
			}
			// Before this returns, so that nothing in the folder is open when Windows goes on.
			watcher?.Dispose();
		}

		private void StartAgain(string folder)
		{
			Watched old;
			lock (_lock)
			{
				if (_disposed || !_folders.TryGetValue(folder, out var watched)) return;
				old = new Watched { Watcher = watched.Watcher, EjectNotice = watched.EjectNotice };
				watched.Watcher = null;
				watched.EjectNotice = null;
				watched.LetGoUntil = 0;
				HintLocked(folder, _quietMs);
				_nextPollAt = Environment.TickCount64;
				ScheduleLocked();
			}
			LetGo(old);
		}

		private static void LetGo(Watched watched)
		{
			watched.Watcher?.Dispose();
			watched.EjectNotice?.Dispose();
		}

		public void Dispose()
		{
			List<Watched> all;
			lock (_lock)
			{
				if (_disposed) return;
				_disposed = true;
				all = _folders.Values.ToList();
				_folders.Clear();
			}
			_timer.Dispose();
			all.ForEach(LetGo);
		}
	}
}
