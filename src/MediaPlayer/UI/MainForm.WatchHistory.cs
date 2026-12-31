using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>What was seen: the list shows it for each video, and the user can correct it.</summary>
	public sealed partial class MainForm
	{
		// Under _stateLock. It holds every video that the database knows, so one that is added again is known at once.
		private Dictionary<string, WatchEntry> _watchEntries = new(StringComparer.OrdinalIgnoreCase);
		// Under _stateLock. What the active filter saw before a video was played or marked, so that the rows and the order of playing stay the same.
		private readonly Dictionary<string, WatchEntry> _watchInFilter = new(StringComparer.OrdinalIgnoreCase);
		// The video that plays was marked as seen, and is not half seen again because it goes on.
		private string? _markedWhilePlayingPath;

		private async Task LoadWatchEntriesAsync()
		{
			if (_playlistDatabase is not { } database) return;
			// The database answers on the thread that asks, and it can be the one of the window.
			var entries = await Task.Run(() => database.GetWatchEntriesAsync()).ConfigureAwait(true);
			lock (_stateLock)
			{
				foreach (var file in _playlist) KeepForFilterLocked(file);
				_watchEntries = entries;
				AttachWatchEntriesLocked();
			}
		}

		private async Task ReloadWatchEntriesAsync()
		{
			await LoadWatchEntriesAsync().ConfigureAwait(true);
			List<string> paths;
			lock (_stateLock) paths = _playlist.Select(file => file.FilePath).ToList();
			await UpdatePlaylistRowsForPathsAsync(paths).ConfigureAwait(true);
		}

		private void AttachWatchEntriesLocked()
		{
			foreach (var file in _playlist)
			{
				file.Watch = _watchEntries.GetValueOrDefault(file.FilePath);
				file.WatchInFilter = _watchInFilter.TryGetValue(file.FilePath, out var entry) ? entry : null;
			}
		}

		/// <summary>Called before the entry of a video changes. Without a filter there is nothing to keep.</summary>
		private void KeepForFilterLocked(VideoFileInfo file)
		{
			if (string.IsNullOrWhiteSpace(_activePlaylistSearchTerm)) return;
			_watchInFilter.TryAdd(file.FilePath, file.Watch);
			file.WatchInFilter = _watchInFilter[file.FilePath];
		}

		private void RelinkWatchEntriesLocked(IReadOnlyDictionary<string, string> pathMap)
		{
			foreach (var entries in new[] { _watchEntries, _watchInFilter })
			{
				// All are taken out first, because a new path can be the old one of another video.
				var moved = new List<(string Path, WatchEntry Entry)>();
				foreach (var (oldPath, newPath) in pathMap)
				{
					if (entries.Remove(oldPath, out var entry)) moved.Add((newPath, entry));
				}
				foreach (var (path, entry) in moved) entries.TryAdd(path, entry);
			}
		}

		private void ForgetForFilterLocked()
		{
			_watchInFilter.Clear();
			foreach (var file in _playlist) file.WatchInFilter = null;
		}

		/// <summary>The video that plays was saved. Its row changes, but the list is not sorted or filtered again meanwhile.</summary>
		private void NoteWatchEntry(string filePath, WatchEntry entry)
		{
			lock (_stateLock)
			{
				_watchEntries[filePath] = entry;
				if (!TryGetPlaylistIndexLocked(filePath, out var index)) return;
				var file = _playlist[index];
				var before = (PlaylistWatchColumns.DescribeState(file), PlaylistWatchColumns.DescribeLastPlayed(file));
				KeepForFilterLocked(file);
				file.Watch = entry;
				if (before == (PlaylistWatchColumns.DescribeState(file), PlaylistWatchColumns.DescribeLastPlayed(file))) return;
			}
			_ = UpdatePlaylistRowsForPathsAsync(new[] { filePath });
		}

		internal Task MarkSelectedForTestsAsync(bool isSeen) => MarkSelectedAsync(isSeen);

		private async Task MarkSelectedAsync(bool isSeen)
		{
			var paths = _playlistView.GetSelectedFiles().Select(file => file.FilePath).ToList();
			if (paths.Count == 0) return;
			await _playlistEditGate.WaitAsync().ConfigureAwait(true);
			try
			{
				if (await MarkAsync(paths, isSeen).ConfigureAwait(true) is not { } mark) return;
				lock (_stateLock) _playlistUndoHistory.Push(new PlaylistUndoEntry(mark));
			}
			finally
			{
				_playlistEditGate.Release();
			}
			UpdateUndoMenuState();
		}

		private async Task<WatchMark?> MarkAsync(IReadOnlyList<string> paths, bool isSeen)
		{
			if (_playlistDatabase == null) return null;
			var heldBefore = _markedWhilePlayingPath;
			// Before the database, because the video that plays is saved every few seconds.
			if (paths.Contains(_activeMediaFilePath, StringComparer.OrdinalIgnoreCase)) _markedWhilePlayingPath = isSeen ? _activeMediaFilePath : null;
			var (markedUtc, before) = await _playlistDatabase.MarkWatchedAsync(paths, isSeen).ConfigureAwait(true);
			if (before.Count == 0)
			{
				_markedWhilePlayingPath = heldBefore;
				SetStatusAndAnnounce(UiStrings.Get("Status_MarkFailed"));
				return null;
			}
			await ShowMarkedAsync(paths, (isSeen, paths.Count == 1) switch
			{
				(true, true) => UiStrings.Get("Status_MarkedSeenOne"),
				(true, false) => UiStrings.Format("Status_MarkedSeen", paths.Count),
				(false, true) => UiStrings.Get("Status_MarkedNewOne"),
				_ => UiStrings.Format("Status_MarkedNew", paths.Count)
			}).ConfigureAwait(true);
			return new WatchMark(paths, isSeen, markedUtc, before, heldBefore);
		}

		private async Task ShowMarkedAsync(IReadOnlyList<string> paths, string message)
		{
			await LoadWatchEntriesAsync().ConfigureAwait(true);
			await UpdatePlaylistRowsForPathsAsync(paths).ConfigureAwait(true);
			SetStatus(message);
			AnnouncePlaylistAction(message);
		}

		/// <summary>Takes back the last change of the list if that was a mark. False when it was another one.</summary>
		private async Task<bool> TryTakeBackMarkAsync()
		{
			PlaylistUndoEntry? entry;
			lock (_stateLock)
			{
				if (_playlistUndoHistory.Peek()?.Mark == null || !_playlistUndoHistory.TryPop(out entry)) return false;
				_playlistUndoHistory.PushRedo(entry);
			}
			var mark = entry!.Mark!;
			// A video that was played after the mark keeps what the playing left.
			var changed = _playlistDatabase == null ? new List<string>() : await _playlistDatabase.TakeBackWatchMarkAsync(mark.MarkedUtc, mark.Before).ConfigureAwait(true);
			if (changed.Contains(_activeMediaFilePath, StringComparer.OrdinalIgnoreCase)) _markedWhilePlayingPath = mark.HeldBefore;
			await ShowMarkedAsync(mark.FilePaths, changed.Count == 1 ? UiStrings.Get("Status_UndidMarkOne") : UiStrings.Format("Status_UndidMark", changed.Count)).ConfigureAwait(true);
			UpdateUndoMenuState();
			return true;
		}

		private async Task<bool> TryMarkAgainAsync()
		{
			PlaylistUndoEntry? entry;
			lock (_stateLock)
			{
				if (_playlistUndoHistory.PeekRedo()?.Mark == null || !_playlistUndoHistory.TryPopRedo(out entry)) return false;
			}
			if (await MarkAsync(entry!.Mark!.FilePaths, entry.Mark.IsSeen).ConfigureAwait(true) is { } mark)
			{
				lock (_stateLock) _playlistUndoHistory.PushUndoFromRedo(new PlaylistUndoEntry(mark));
			}
			UpdateUndoMenuState();
			return true;
		}
	}
}
