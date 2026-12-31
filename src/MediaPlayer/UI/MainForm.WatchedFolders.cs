using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private static readonly TimeSpan UnfinishedFileDelay = TimeSpan.FromSeconds(5);
		private static readonly TimeSpan FailedComparisonDelay = TimeSpan.FromMinutes(1);

		private readonly WatchedFolderService _watchedFolderService = new();
		private readonly SemaphoreSlim _watchedFolderGate = new(1, 1);
		/// <summary>Files that are not in the playlist and are not to be added: the user removed them, or they were not accepted.</summary>
		private readonly HashSet<string> _settledWatchedFiles = new(StringComparer.OrdinalIgnoreCase);
		private WatchedFolderMemory? _watchedFolderMemory;
		private List<string> _watchedFolders = new();
		private bool _watchAddedFolders;
		private bool _watchingFolders;

		internal WatchedFolderService WatchedFolderServiceForTests => _watchedFolderService;
		internal IReadOnlyList<string> WatchedFoldersForTests => _watchedFolders;
		internal void SetWatchAddedFoldersForTests(bool value) => _watchAddedFolders = value;
		internal bool IsAddingToPlaylistForTests => IsAddingToPlaylist();
		internal void SetWatchedFoldersForTests(params string[] folders) => SetWatchedFolders(folders);
		internal void StartWatchingFoldersForTests() => StartWatchingFolders();
		internal Task CompareWatchedFolderForTestsAsync(string folder) => CompareWatchedFoldersAsync(new[] { folder });
		internal SemaphoreSlim PlaylistEditGateForTests => _playlistEditGate;

		/// <summary>Not before the saved playlist is back, because every file that is not in the playlist looks new.</summary>
		private void StartWatchingFolders(bool playlistWasLost = false)
		{
			if (playlistWasLost) _watchedFolderMemory = null;
			_watchedFolderMemory ??= new WatchedFolderMemory(AppPaths.WatchedFoldersFilePath, startEmpty: playlistWasLost);
			_watchedFolderService.FoldersChanged += folders =>
				UiHelpers.SafeInvoke(this, () => _ = CompareWatchedFoldersAsync(folders), "WatchedFoldersChanged");
			_watchingFolders = true;
			_watchedFolderService.SetFolders(_watchedFolders);
		}

		private void SetWatchedFolders(IEnumerable<string> folders)
		{
			_watchedFolders = UserSettings.SanitizeWatchedFolders(folders);
			RequestSaveUserSettings();
			if (!_watchingFolders) return;
			// A folder that is watched again later starts afresh, so its files are new then.
			_watchedFolderMemory!.KeepFolders(_watchedFolders);
			_settledWatchedFiles.RemoveWhere(path => !IsInWatchedFolder(path));
			_watchedFolderService.SetFolders(_watchedFolders);
		}

		private void ShowWatchedFoldersDialog()
		{
			using var dialog = new WatchedFoldersForm(_watchedFolders, _watchAddedFolders, _themeColors);
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			_watchAddedFolders = dialog.WatchAddedFolders;
			SetWatchedFolders(dialog.Folders);
			SetStatus(UiStrings.Format("Status_WatchedFoldersSaved", _watchedFolders.Count));
		}

		private void WatchAddedFolder(string folder)
		{
			if (_watchAddedFolders) SetWatchedFolders(_watchedFolders.Append(folder));
		}

		private bool IsWatched(string folder) => _watchedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase);

		private bool IsInWatchedFolder(string path) => _watchedFolders.Any(folder => PathValidator.IsSameOrUnder(path, folder));

		/// <summary>The user took these files out of the playlist, so they are not new when their folder is compared.</summary>
		private void RememberRemovedFromPlaylist(IReadOnlyCollection<string> paths)
		{
			if (!_watchingFolders) return;
			foreach (var folder in _watchedFolders)
			{
				_watchedFolderMemory!.Remember(folder, paths.Where(path => PathValidator.IsSameOrUnder(path, folder)));
			}
			_ = Task.Run(_watchedFolderMemory!.Save);
		}

		private void RelinkWatchedFolders(string oldFolder, string newFolder)
		{
			var moved = new List<string>();
			foreach (var folder in _watchedFolders)
			{
				var now = FolderRelinkPlanner.RelinkFolder(folder, oldFolder, newFolder) ?? folder;
				if (!string.Equals(now, folder, StringComparison.OrdinalIgnoreCase)) _watchedFolderMemory?.MoveFolder(folder, now);
				moved.Add(now);
			}
			SetWatchedFolders(moved);
		}

		/// <summary>Entries that came back with an undo may be files that went away in the meantime.</summary>
		private void CheckWatchedFolders()
		{
			foreach (var folder in _watchedFolders) _watchedFolderService.Hint(folder);
		}

		private async Task CompareWatchedFoldersAsync(IReadOnlyList<string> folders)
		{
			try
			{
				await _watchedFolderGate.WaitAsync(_formCts.Token).ConfigureAwait(true);
				try
				{
					foreach (var folder in folders)
					{
						try
						{
							await CompareWatchedFolderAsync(folder, _formCts.Token).ConfigureAwait(true);
						}
						catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
						{
							// The other folders are compared all the same, and this one again later.
							Logger.Log(Logger.Level.Warning, $"Comparing the watched folder '{folder}' failed: {ex.Message}");
							_watchedFolderService.Hint(folder, FailedComparisonDelay);
						}
					}
				}
				finally
				{
					_watchedFolderGate.Release();
				}
			}
			catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
			{
				// The program is closing.
			}
		}

		/// <summary>
		/// Adds the files that are new, and marks the ones that are gone or are back. Nothing is ever taken out of the
		/// playlist here: a file that is gone may be on a drive that comes back.
		/// </summary>
		private async Task CompareWatchedFolderAsync(string folder, CancellationToken cancellationToken)
		{
			if (_isClosing || !IsWatched(folder)) return;
			if (IsAddingToPlaylist())
			{
				_watchedFolderService.Hint(folder);
				return;
			}

			var contents = await Task.Run(() => WatchedFolderContents.Read(folder, cancellationToken), cancellationToken).ConfigureAwait(true);
			var gone = new List<string>();
			var back = new List<string>();
			var add = new List<PlaylistEntry>();
			var unfinished = new List<string>();
			var newFiles = new List<string>();
			// Not while the user removes entries or takes that back, so that no file counts as new halfway.
			await _playlistEditGate.WaitAsync(cancellationToken).ConfigureAwait(true);
			try
			{
				List<string> listed;
				lock (_stateLock) listed = _playlist.Select(f => f.FilePath).Where(path => PathValidator.IsSameOrUnder(path, folder)).ToList();
				// A listed file can be there although the folder was not read that far.
				var there = await Task.Run(() => listed
					.Where(path => contents.Available && (contents.Files.ContainsKey(path) || File.Exists(path)))
					.ToHashSet(StringComparer.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(true);
				lock (_stateLock)
				{
					foreach (var path in listed)
					{
						if (!TryGetPlaylistIndexLocked(path, out var index)) continue;
						var entry = _playlist[index];
						bool missing = !there.Contains(path);
						if (entry.IsMissing == missing) continue;
						entry.IsMissing = missing;
						(missing ? gone : back).Add(path);
						// Its size and date are not known when it was already missing at the start.
						if (!missing && entry.FileSize == 0) add.Add(new PlaylistEntry { FilePath = path, DurationMs = entry.DurationMs });
					}
				}

				if (contents.Available)
				{
					if (contents.Complete)
					{
						_settledWatchedFiles.RemoveWhere(path => PathValidator.IsSameOrUnder(path, folder) && !contents.Files.ContainsKey(path));
						_watchedFolderMemory!.ForgetAllBut(folder, contents.Files.Keys.Concat(there));
					}
					var listedSet = listed.ToHashSet(StringComparer.OrdinalIgnoreCase);
					var unlisted = contents.Files.Keys.Where(path => !listedSet.Contains(path) && !_settledWatchedFiles.Contains(path)).ToList();
					var known = unlisted.Where(path => _watchedFolderMemory!.Knows(folder, path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
					var saved = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
					if (known.Count > 0 && _playlistDatabase != null)
					{
						// The user removed it, or it was missing at the start and is only hidden; then it is still saved.
						foreach (var file in await _playlistDatabase.GetAllFilesAsync().ConfigureAwait(true)) saved[file.FilePath] = file;
					}
					var wanted = unlisted.Where(path => !known.Contains(path) || saved.ContainsKey(path)).ToList();
					unfinished = await Task.Run(() => wanted.Where(WatchedFolderContents.IsBeingWritten).ToList(), cancellationToken).ConfigureAwait(true);
					// The user can take the folder off the list while it is compared.
					if (IsWatched(folder))
					{
						_settledWatchedFiles.UnionWith(unlisted.Except(wanted, StringComparer.OrdinalIgnoreCase));
						newFiles.AddRange(wanted.Except(unfinished, StringComparer.OrdinalIgnoreCase));
						add.AddRange(newFiles.Select(path => new PlaylistEntry { FilePath = path, DurationMs = saved.TryGetValue(path, out var file) ? file.DurationMs : 0 }));
						_watchedFolderMemory!.Remember(folder, there);
						await Task.Run(_watchedFolderMemory.Save, cancellationToken).ConfigureAwait(true);
					}
				}
				else
				{
					_settledWatchedFiles.RemoveWhere(path => PathValidator.IsSameOrUnder(path, folder));
				}
			}
			finally
			{
				_playlistEditGate.Release();
			}

			if (gone.Count + back.Count > 0) await UpdatePlaylistRowsForPathsAsync(gone.Concat(back)).ConfigureAwait(true);
			if (add.Count > 0) await ProcessPlaylistEntriesAsync(add, replace: false, allowAutoPlay: false).ConfigureAwait(true);
			if (newFiles.Count > 0)
			{
				// A file that is not accepted is not offered again and again. One whose drive has just gone away is.
				var offered = await Task.Run(() => newFiles.Where(File.Exists).ToList(), cancellationToken).ConfigureAwait(true);
				if (IsWatched(folder)) _settledWatchedFiles.UnionWith(offered);
			}
			ReportWatchedFiles("Status_WatchedMissing", gone.Count, gone.FirstOrDefault());
			ReportWatchedFiles("Status_WatchedBack", back.Count, back.FirstOrDefault());
			ReportWatchedFiles("Status_WatchedAdded", newFiles.Count, newFiles.LastOrDefault());
			// Files are remembered once they are in the playlist, which the next comparison sees.
			if (newFiles.Count > 0) _watchedFolderService.Hint(folder);
			if (unfinished.Count > 0) _watchedFolderService.Hint(folder, UnfinishedFileDelay);
		}

		/// <summary>Playing a file shows whether it is there, also when its folder is not watched.</summary>
		private async Task MarkMissingAsync(VideoFileInfo file, bool missing)
		{
			if (file.IsMissing == missing) return;
			if (!missing && IsInWatchedFolder(file.FilePath))
			{
				// The comparison also reads its size and date, when it was missing at the start.
				CheckWatchedFolders();
				return;
			}
			file.IsMissing = missing;
			await UpdatePlaylistRowsForPathsAsync(new[] { file.FilePath }).ConfigureAwait(true);
		}

		/// <summary>In other folders nothing says when a file is back, so there it is worth a try.</summary>
		private bool IsKnownMissing(VideoFileInfo file) => file.IsMissing && IsInWatchedFolder(file.FilePath);

		private bool IsAddingToPlaylist()
		{
			if (_backgroundWork.IsBusy(BackgroundWorkKind.MediaScan) || _scanGate.CurrentCount == 0) return true;
			lock (_pendingPlaylistAddsLock) return _pendingPlaylistAdds.Count > 0;
		}

		private void ReportWatchedFiles(string message, int count, string? path)
		{
			if (count == 0) return;
			var text = count == 1 ? UiStrings.Format(message + "One", Path.GetFileName(path)) : UiStrings.Format(message + "Many", count);
			SetBackgroundStatus(text);
			AnnouncePlaylistAction(text);
		}
	}
}
