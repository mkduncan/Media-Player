using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using System.Globalization;
using LibVLCSharp.Shared;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private string? _lastScanAnnouncementForTests;
		private int _scanAnnouncementCountForTests;

		internal string? LastScanAnnouncementForTests => _lastScanAnnouncementForTests;
		internal int ScanAnnouncementCountForTests => _scanAnnouncementCountForTests;

		private void AnnounceScanCompleted(string message)
		{
			if (string.IsNullOrWhiteSpace(message)) return;
			_lastScanAnnouncementForTests = message;
			_scanAnnouncementCountForTests++;
			if (_playlistView != null && _playlistView.IsHandleCreated)
			{
				_playlistView.AccessibilityObject.RaiseAutomationNotification(
					AutomationNotificationKind.ActionCompleted,
					AutomationNotificationProcessing.ImportantMostRecent,
					message);
			}
		}

		private void ReleaseScanGateIfOpen()
		{
			if (_isClosing) return;
			try { _scanGate.Release(); }
			catch (ObjectDisposedException) { }
			catch (SemaphoreFullException) { }
		}

		private void RebuildPlaylistPathIndexLocked()
		{
			_playlistPathIndex.EnsureCapacity(_playlist.Count);
			PlaylistPathIndex.Rebuild(_playlist, _playlistPathIndex);
			AttachWatchEntriesLocked();
		}

		private bool TryGetPlaylistIndexLocked(string path, out int index)
		{
			return PlaylistPathIndex.TryGetIndex(_playlistPathIndex, path, out index);
		}

		private void ScheduleScanRowUpdate()
		{
			if (_scanRowUpdateTask is { IsCompleted: false }) return;
			_scanRowUpdateTask = RunScanRowUpdateLoopAsync();
		}

		private async Task RunScanRowUpdateLoopAsync()
		{
			while (!_formCts.IsCancellationRequested)
			{
				string[] batch;
				lock (_scanPendingRowLock)
				{
					if (_scanPendingRowPaths.Count == 0) return;
					batch = _scanPendingRowPaths.ToArray();
					_scanPendingRowPaths.Clear();
				}

				await UpdatePlaylistRowsForPathsAsync(batch).ConfigureAwait(false);

				lock (_scanPendingRowLock)
				{
					if (_scanPendingRowPaths.Count == 0) return;
				}
			}
		}

		private async Task FlushScanRowUpdatesAsync()
		{
			while (true)
			{
				string[] batch;
				lock (_scanPendingRowLock)
				{
					if (_scanPendingRowPaths.Count == 0) break;
					batch = _scanPendingRowPaths.ToArray();
					_scanPendingRowPaths.Clear();
				}

				await UpdatePlaylistRowsForPathsAsync(batch).ConfigureAwait(false);
			}

			var inFlight = _scanRowUpdateTask;
			if (inFlight is { IsCompleted: false })
			{
				await inFlight.ConfigureAwait(false);
			}
		}


		private async Task OpenFileAsync()
		{
			using var dialog = new OpenFileDialog
			{
				Title = UiStrings.Get("Dialog_AddFilesTitle"),
				Filter = PathValidator.VideoOpenDialogFilter,
				Multiselect = true
			};
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			await ProcessFilesAsync(dialog.FileNames);
		}

		private async Task OpenDirectoryAsync()
		{
			using var dialog = new FolderBrowserDialog
			{
				Description = UiStrings.Get("Dialog_AddFolderDesc"),
				UseDescriptionForTitle = true,
				InitialDirectory = !string.IsNullOrWhiteSpace(_lastScannedDirectory) && Directory.Exists(_lastScannedDirectory)
					? _lastScannedDirectory
					: string.Empty
			};
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			await ScanDirectoryAsync(dialog.SelectedPath);
		}

		private async Task ProcessFilesAsync(IEnumerable<string> filePaths)
		{
			var entries = filePaths.Select(path => new PlaylistEntry { FilePath = path }).ToList();
			await ProcessPlaylistEntriesAsync(entries, replace: false);
		}

		private readonly object _pendingPlaylistAddsLock = new();
		private readonly Queue<(List<PlaylistEntry> Entries, bool Replace, bool AllowAutoPlay)> _pendingPlaylistAdds = new();
		private long _playlistGeneration;

		internal void AttachScannerForTests(MediaScanner scanner) => _scanner = scanner;
		internal void AttachPlaylistDatabaseForTests(PlaylistDatabase db) => _playlistDatabase = db;
		internal PlaylistDatabase? PlaylistDatabaseForTests => _playlistDatabase;
		internal Task ClearPlaylistForTestsAsync() => ClearPlaylistAsync();
		internal bool CanUndoPlaylistEditForTests { get { lock (_stateLock) return _playlistUndoHistory.CanUndo; } }
		internal bool CanRedoPlaylistEditForTests { get { lock (_stateLock) return _playlistUndoHistory.CanRedo; } }
		internal ToolStripMenuItem UndoPlaylistEditMenuItemForTests => _undoPlaylistEditMenuItem;
		internal ToolStripMenuItem UndoPlaylistContextMenuItemForTests => _undoPlaylistContextMenuItem;
		internal ToolStripMenuItem RedoPlaylistEditMenuItemForTests => _redoPlaylistEditMenuItem;
		internal ToolStripMenuItem RedoPlaylistContextMenuItemForTests => _redoPlaylistContextMenuItem;
		internal Task RemoveSelectedFromPlaylistForTestsAsync() => RemoveSelectedFromPlaylistAsync();
		internal Task UndoPlaylistEditForTestsAsync() => UndoPlaylistEditAsync();
		internal Task RedoPlaylistEditForTestsAsync() => RedoPlaylistEditAsync();

		private void ClearPlaylistUndoHistory()
		{
			lock (_stateLock)
			{
				_playlistUndoHistory.Clear();
			}
			UpdateUndoMenuState();
		}

		private void UpdateUndoMenuState()
		{
			bool canUndo;
			bool canRedo;
			lock (_stateLock)
			{
				canUndo = _playlistUndoHistory.CanUndo;
				canRedo = _playlistUndoHistory.CanRedo;
			}
			UiHelpers.SafeInvoke(this, () =>
			{
				if (_undoPlaylistEditMenuItem != null && !_undoPlaylistEditMenuItem.IsDisposed)
					_undoPlaylistEditMenuItem.Enabled = canUndo;
				if (_undoPlaylistContextMenuItem != null && !_undoPlaylistContextMenuItem.IsDisposed)
					_undoPlaylistContextMenuItem.Enabled = canUndo;
				if (_redoPlaylistEditMenuItem != null && !_redoPlaylistEditMenuItem.IsDisposed)
					_redoPlaylistEditMenuItem.Enabled = canRedo;
				if (_redoPlaylistContextMenuItem != null && !_redoPlaylistContextMenuItem.IsDisposed)
					_redoPlaylistContextMenuItem.Enabled = canRedo;
			}, "UpdateUndoMenuState");
		}
		internal List<VideoFileInfo> GetPlaylistSnapshotForTests() => GetPlaylistSnapshot();
		internal void SetSortForTests(string columnKey, SortOrder order) =>
			ChangeSortStack(stack => stack.SetLevel(1, columnKey, order));
		internal Task ProcessPlaylistEntriesForTestsAsync(IEnumerable<PlaylistEntry> entries, bool replace) =>
			ProcessPlaylistEntriesAsync(entries, replace);

		internal async Task DrainPendingPlaylistAddsAsync()
		{
			if (_isClosing || _formCts.IsCancellationRequested) return;
			List<PlaylistEntry>? nextEntries = null;
			bool nextReplace = false;
			bool nextAutoPlay = false;
			lock (_pendingPlaylistAddsLock)
			{
				if (_pendingPlaylistAdds.Count == 0) return;
				var next = _pendingPlaylistAdds.Dequeue();
				nextEntries = next.Entries;
				nextReplace = next.Replace;
				nextAutoPlay = next.AllowAutoPlay;
				// Coalesce consecutive append batches into one scan pass.
				while (!nextReplace && _pendingPlaylistAdds.Count > 0 && !_pendingPlaylistAdds.Peek().Replace)
				{
					var following = _pendingPlaylistAdds.Dequeue();
					nextEntries.AddRange(following.Entries);
					nextAutoPlay |= following.AllowAutoPlay;
				}
			}
			await ProcessPlaylistEntriesAsync(nextEntries, nextReplace, nextAutoPlay).ConfigureAwait(true);
		}

		private async Task ProcessPlaylistEntriesAsync(IEnumerable<PlaylistEntry> entries, bool replace, bool allowAutoPlay = true)
		{
			if (_scanner == null)
			{
				SetStatus(UiStrings.Get("MainForm_ScannerUnavailable"));
				return;
			}

			var entryList = entries as List<PlaylistEntry> ?? entries.ToList();
			if (entryList.Count == 0) return;

			if (_backgroundWork.IsBusy(BackgroundWorkKind.MediaScan) || !await _scanGate.WaitAsync(0, _formCts.Token).ConfigureAwait(true))
			{
				lock (_pendingPlaylistAddsLock)
				{
					if (replace) _pendingPlaylistAdds.Clear();
					_pendingPlaylistAdds.Enqueue((entryList, replace, allowAutoPlay));
				}
				SetStatus(UiStrings.Format("Status_QueuedFiles", entryList.Count, UiStrings.Get(entryList.Count == 1 ? "Status_FileSingular" : "Status_FilePlural")));
				return;
			}

			List<VideoFileInfo> results = new();
			int upsertFailures = 0;
			int skipped = 0;
			int addedCount = 0;
			var rowFlush = new ThrottledProgress<int>(_ =>
			{
				ScheduleScanRowUpdate();
			}, TimeSpan.FromMilliseconds(200));

			try
			{
				var normalizeResult = await Task.Run(() =>
				{
					var n = NormalizeEntries(entryList, out var s, out var stats);
					return (Files: n, Skipped: s, Stats: stats);
				}, _formCts.Token).ConfigureAwait(true);
				var normalized = normalizeResult.Files;
				var collectedStats = normalizeResult.Stats;
				skipped = normalizeResult.Skipped;

				if (normalized.Count == 0)
				{
					SetStatus(UiStrings.Get("Status_NoValidMediaSelected"));
					ReleaseScanGateIfOpen();
					_ = DrainPendingPlaylistAddsAsync();
					return;
				}

				if (replace)
				{
					await ClearPlaylistAsync().ConfigureAwait(true);
				}

				var newlyAdded = new List<VideoFileInfo>();
				var newlyAddedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				var preScanSnapshots = new Dictionary<string, PersistedPlaylistSnapshot>(StringComparer.OrdinalIgnoreCase);
				lock (_stateLock)
				{
					foreach (var entry in normalized)
					{
						if (!replace && TryGetPlaylistIndexLocked(entry.FilePath, out var existingIdx))
						{
							var existing = _playlist[existingIdx];
							preScanSnapshots[entry.FilePath] = CapturePersistedSnapshot(existing);
						}
						else
						{
							newlyAdded.Add(entry);
							newlyAddedPaths.Add(entry.FilePath);
						}
					}
				}

				AddOrUpdatePlaylistEntries(normalized, replace, refreshView: false);

				// D-3: Persist newly added playlist entries immediately so closing or cancelling mid-scan does not lose them.
				// Unchanged files already in playlist.db do not need a redundant pre-scan rewrite.
				var preScanDbEntries = replace ? normalized : newlyAdded;
				if (_playlistDatabase != null && preScanDbEntries.Count > 0)
				{
					await _playlistDatabase.UpsertFilesAsync(preScanDbEntries).ConfigureAwait(true);
				}

				if (replace)
				{
					var filtered = FilterForActiveSearch(normalized);
					await RefreshPlaylistViewAsync(filtered, clearFirst: true).ConfigureAwait(true);
				}
				else if (newlyAdded.Count > 0)
				{
					var filteredNew = FilterForActiveSearch(newlyAdded);
					if (filteredNew.Count > Constants.PlaylistUiBatchSize)
					{
						// Stream large folder additions in UI batches so tens of thousands of files never freeze the UI thread.
						await RefreshPlaylistViewAsync(filteredNew, clearFirst: false).ConfigureAwait(true);
					}
					else
					{
						UpdatePlaylistViewAppend(filteredNew);
					}
				}

				var replaceLocal = replace;
				var scanGeneration = Interlocked.Read(ref _playlistGeneration);
				var mergedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				_backgroundWork.Enqueue(BackgroundWorkKind.MediaScan, async (progress, ct) =>
				{
					try
					{
						progress.Report(new BackgroundWorkProgress(0, normalized.Count, UiStrings.Get("Progress_ScanningFiles")));

						var scanProgress = new ThrottledProgress<ScanProgress>(p =>
						{
							progress.Report(new BackgroundWorkProgress(
								p.Current,
								Math.Max(1, p.Total),
								UiStrings.Format("Progress_ScanCount", p.Message, p.DiscoveredCount, p.Total)));
						}, TimeSpan.FromMilliseconds(80));

						void OnFileScanned(VideoFileInfo info)
						{
							if (ct.IsCancellationRequested || Interlocked.Read(ref _playlistGeneration) != scanGeneration) return;
							bool changed = MergeSingleScanResult(info);
							lock (_scanPendingRowLock)
							{
								mergedPaths.Add(info.FilePath);
								if (changed)
								{
									_scanPendingRowPaths.Add(info.FilePath);
								}
							}
							if (changed)
							{
								rowFlush.Report(0);
							}
						}

						void OnBatchScanned(IReadOnlyList<VideoFileInfo> batch)
						{
							if (batch.Count == 0 || ct.IsCancellationRequested || Interlocked.Read(ref _playlistGeneration) != scanGeneration) return;
							var changedPaths = new List<string>();
							lock (_stateLock)
							{
								for (int i = 0; i < batch.Count; i++)
								{
									var scanned = batch[i];
									if (TryGetPlaylistIndexLocked(scanned.FilePath, out var idx))
									{
										var before = _playlist[idx];
										var after = MergeScanIntoEntry(before, scanned);
										_playlist[idx] = after;
										if (HasVisibleMetadataChange(before, after))
										{
											changedPaths.Add(scanned.FilePath);
										}
									}
								}
							}
							lock (_scanPendingRowLock)
							{
								for (int i = 0; i < batch.Count; i++)
								{
									mergedPaths.Add(batch[i].FilePath);
								}
								for (int i = 0; i < changedPaths.Count; i++)
								{
									_scanPendingRowPaths.Add(changedPaths[i]);
								}
							}
							if (changedPaths.Count > 0)
							{
								rowFlush.Report(0);
							}
						}

						results = await _scanner.ScanFilesAsync(
							normalized.Select(n => n.FilePath),
							scanProgress,
							ct,
							OnFileScanned,
							collectedStats,
							OnBatchScanned).ConfigureAwait(false);

						// D-2: Never re-upsert probed entries into playlist.db if Clear/Remove occurred during the scan.
						if (ct.IsCancellationRequested || Interlocked.Read(ref _playlistGeneration) != scanGeneration)
						{
							return;
						}

						Logger.Log(Logger.Level.Debug, $"Scan completed: {results.Count} files with metadata");
						List<VideoFileInfo> unmergedResults;
						lock (_scanPendingRowLock)
						{
							unmergedResults = results.Where(r => !mergedPaths.Contains(r.FilePath)).ToList();
						}
						if (unmergedResults.Count > 0)
						{
							MergeScanResults(unmergedResults);
						}
						if (_playlistDatabase != null)
						{
							List<VideoFileInfo> changedForDb;
							lock (_stateLock)
							{
								changedForDb = new List<VideoFileInfo>();
								foreach (var r in results)
								{
									if (!TryGetPlaylistIndexLocked(r.FilePath, out var idx)) continue;
									var merged = _playlist[idx];
									if (newlyAddedPaths.Contains(merged.FilePath) ||
										!preScanSnapshots.TryGetValue(merged.FilePath, out var snap) ||
										HasPersistedFieldChange(snap, merged))
									{
										changedForDb.Add(merged);
									}
								}
							}
							if (changedForDb.Count > 0 && !ct.IsCancellationRequested && Interlocked.Read(ref _playlistGeneration) == scanGeneration)
							{
								var (ok, fail) = await _playlistDatabase.UpsertFilesAsync(changedForDb).ConfigureAwait(false);
								upsertFailures = fail;
							}
						}

						addedCount = results.Count > 0 ? results.Count : normalized.Count;

						// Every changed scanned row was queued during scan; draining the queue is the single
						// authoritative end-of-scan refresh (rows were appended before the scan started).
						await FlushScanRowUpdatesAsync().ConfigureAwait(false);

						bool resorted;
						lock (_stateLock)
						{
							resorted = SortPlaylistLocked();
						}
						// Re-evaluate the view when an active filter is set, since newly probed metadata
						// (such as codec, resolution, or tags) may change which items match.
						if (replaceLocal || resorted || !string.IsNullOrWhiteSpace(_activePlaylistSearchTerm))
						{
							await RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true).ConfigureAwait(false);
						}
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Warning, $"Scan failed: {ex.Message}");
						results = new List<VideoFileInfo>();
					}
					finally
					{
						var skippedText = skipped > 0 ? UiStrings.Format("Status_SkippedSuffix", skipped) : string.Empty;
						if (addedCount == 0)
						{
							addedCount = results.Count;
						}

						UiHelpers.SafeInvoke(this, () =>
						{
							if (_playlistView.View == View.LargeIcon)
							{
								ScheduleThumbnailUpdate();
							}

							var fileWord = UiStrings.Get(addedCount == 1 ? "Announcement_FileSingular" : "Announcement_FilePlural");
							if (upsertFailures > 0)
							{
								SetStatus(UiStrings.Format("Status_AddedFilesFailedDb", addedCount, skippedText, upsertFailures));
								AnnounceScanCompleted(UiStrings.Format("Announcement_ScanFilesAddedFailedDb", addedCount, fileWord, upsertFailures));
							}
							else if (addedCount > 0 || skipped > 0)
							{
								SetStatus(UiStrings.Format("Status_AddedFiles", addedCount, skippedText));
								var announceMsg = skipped > 0
									? UiStrings.Format("Announcement_ScanFilesAddedWithSkipped", addedCount, fileWord, skipped)
									: UiStrings.Format("Announcement_ScanFilesAdded", addedCount, fileWord);
								AnnounceScanCompleted(announceMsg);
							}
						}, "ScanCompleteUi");

						if (_playOnAdd && allowAutoPlay)
						{
							// Playback must start on the UI thread, not on this scan worker.
							var addedPaths = normalized.Select(n => n.FilePath).ToList();
							UiHelpers.SafeInvoke(this, () => _ = StartPlaybackIfIdleAsync(addedPaths), "PlayOnAdd");
						}

						if (_faceAnalysisAutoScanPlaylist && !ct.IsCancellationRequested && !_isClosing)
						{
							UiHelpers.SafeInvoke(this, () => StartPlaylistFaceScan(triggeredAutomatically: true), "AutoFaceScan");
						}
						// The scan gate is released by OnBackgroundWorkCompleted, which also fires when the
						// job is cancelled before it starts.
					}
				});
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Import failed: {ex.Message}");
				ReleaseScanGateIfOpen();
			}
		}

		internal readonly record struct DirectoryScanCollection(List<string> Files, int UnreadableDirectories, bool RootUnreadable);

		private async Task ScanDirectoryAsync(string directory)
		{
			var validDir = await Task.Run(() =>
				!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory), _formCts.Token).ConfigureAwait(true);
			if (!validDir)
			{
				SetStatus(UiStrings.Get("Status_FolderNotFound"));
				return;
			}
			var safeDir = await Task.Run(() => PathValidator.IsDirectorySafeToScan(directory), _formCts.Token).ConfigureAwait(true);
			if (!safeDir)
			{
				SetStatus(UiStrings.Get("Status_DirNotSafe"));
				return;
			}
			_lastScannedDirectory = directory;
			RequestSaveUserSettings();
			if (_scanner == null)
			{
				SetStatus(UiStrings.Get("MainForm_ScannerUnavailable"));
				return;
			}

			SetStatus(UiStrings.Get("Status_ScanningDirectory"));
			// D-18: Queue folder scans (cancelSameKindQueued: false) so adding a second folder never cancels an in-flight scan.
			_backgroundWork.Enqueue(BackgroundWorkKind.MediaScan, async (progress, ct) =>
			{
				progress.Report(new BackgroundWorkProgress(0, 1, UiStrings.Get("Progress_ScanningFolderZero")));
				var scan = await CollectVideoFilesRecursiveAsync(
					directory,
					ct,
					onDiscoveredCount: count => progress.Report(new BackgroundWorkProgress(0, 1, UiStrings.Format("Progress_ScanningFolderCount", count)))).ConfigureAwait(false);

				if (scan.RootUnreadable)
				{
					UiHelpers.SafeInvoke(this, () =>
					{
						var msg = UiStrings.Get("Status_FolderAccessDenied");
						SetStatus(msg);
						AnnounceScanCompleted(msg);
					}, "ScanRootUnreadable");
					return;
				}

				if (scan.Files.Count == 0 && scan.UnreadableDirectories > 0)
				{
					UiHelpers.SafeInvoke(this, () =>
					{
						var msg = UiStrings.Format("Status_NoReadableMedia", scan.UnreadableDirectories, UiStrings.Get(scan.UnreadableDirectories == 1 ? "Status_SubfolderSingular" : "Status_SubfolderPlural"));
						SetStatus(msg);
						AnnounceScanCompleted(msg);
					}, "ScanEmptyUnreadable");
					return;
				}

				if (scan.Files.Count == 0)
				{
					UiHelpers.SafeInvoke(this, () =>
					{
						var msg = UiStrings.Get("Status_NoSupportedMedia");
						SetStatus(msg);
						AnnounceScanCompleted(msg);
						WatchAddedFolder(directory);
					}, "ScanEmpty");
					return;
				}

				lock (_pendingPlaylistAddsLock)
				{
					_pendingPlaylistAdds.Enqueue((scan.Files.Select(f => new PlaylistEntry { FilePath = f }).ToList(), Replace: false, AllowAutoPlay: true));
				}
				UiHelpers.SafeInvoke(this, () => WatchAddedFolder(directory), "WatchAddedFolder");
			}, cancelSameKindQueued: false);
		}

		internal Task ScanDirectoryForTestsAsync(string directory) => ScanDirectoryAsync(directory);
		internal void SetScannerForTests(MediaScanner scanner) => _scanner = scanner;

		internal static async Task<DirectoryScanCollection> CollectVideoFilesRecursiveAsync(
			string rootDirectory,
			CancellationToken cancellationToken,
			Action<int>? onDiscoveredCount = null)
		{
			var results = new List<string>();
			var unreadableDirectories = 0;
			var rootUnreadable = false;
			var pending = new Stack<(string path, int depth)>();
			pending.Push((rootDirectory, 0));
			while (pending.Count > 0)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var (current, depth) = pending.Pop();
				if (depth > Constants.MaxRecursionDepth) continue;
				try
				{
					if (!PathValidator.IsDirectorySafeToScan(current)) continue;
					var subdirs = Directory.EnumerateDirectories(current)
						.Where(PathValidator.IsDirectorySafeToScan)
						.ToList();
					foreach (var dir in subdirs)
						pending.Push((dir, depth + 1));

					var diskDb = PersistentDiskDatabase.GetForDisk(current);
					var cached = await diskDb.GetCachedDirectoryScanAsync(current, cancellationToken).ConfigureAwait(false);
					if (cached.HasValue && cached.Value.isComplete)
					{
						results.AddRange(cached.Value.files.Where(f => PathValidator.IsVideoFile(Path.GetExtension(f))));
						onDiscoveredCount?.Invoke(results.Count);
					}
					else
					{
						var files = new List<string>();
						long totalBytes = 0;
						var dirForEnum = current;
						var fileEntries = new FileSystemEnumerable<(string FullPath, long Length)>(
							dirForEnum,
							(ref FileSystemEntry e) =>
							{
								var name = e.FileName.ToString();
								return (Path.Combine(dirForEnum, name), e.Length);
							},
							new EnumerationOptions
							{
								RecurseSubdirectories = false,
								IgnoreInaccessible = true
							})
						{
							ShouldIncludePredicate = static (ref FileSystemEntry e) =>
								!e.IsDirectory && PathValidator.IsVideoFile(Path.GetExtension(e.FileName).ToString())
						};
						foreach (var entry in fileEntries)
						{
							files.Add(entry.FullPath);
							totalBytes += entry.Length;
						}
						results.AddRange(files);
						onDiscoveredCount?.Invoke(results.Count);
						await diskDb.CacheDirectoryScanAsync(current, files, subdirs.Count, totalBytes, isComplete: true).ConfigureAwait(false);
					}
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (UnauthorizedAccessException ex)
				{
					unreadableDirectories++;
					if (depth == 0) rootUnreadable = true;
					Logger.Log(Logger.Level.Warning, $"Directory access denied ({current}): {ex.Message}");
				}
				catch (Exception ex)
				{
					if (depth == 0 && ex is IOException) rootUnreadable = true;
					Logger.Log(Logger.Level.Warning, $"Directory scan error: {ex.Message}");
				}
			}
			return new DirectoryScanCollection(results, unreadableDirectories, rootUnreadable);
		}

		internal static List<VideoFileInfo> NormalizeEntries(IEnumerable<PlaylistEntry> entries, out int skipped) =>
			NormalizeEntries(entries, out skipped, out _);

		internal static List<VideoFileInfo> NormalizeEntries(
			IEnumerable<PlaylistEntry> entries,
			out int skipped,
			out Dictionary<string, MediaScanner.FastFileStat> collectedStats)
		{
			skipped = 0;
			var results = new List<VideoFileInfo>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var candidates = new List<(string FullPath, PlaylistEntry Entry, string Dir)>();
			var countPerDir = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

			foreach (var entry in entries)
			{
				try
				{
					if (!PathValidator.TryGetLocalFilePath(entry.FilePath, out var fullPath))
					{
						skipped++;
						continue;
					}
					// Check extension allowlist BEFORE touching the filesystem so non-media paths are never probed.
					if (!PathValidator.IsVideoFile(Path.GetExtension(fullPath)))
					{
						skipped++;
						continue;
					}
					if (!seen.Add(fullPath)) continue;
					var dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
					if (!string.IsNullOrEmpty(dir))
					{
						countPerDir.TryGetValue(dir, out int n);
						countPerDir[dir] = n + 1;
					}
					candidates.Add((fullPath, entry, dir));
				}
				catch (Exception ex)
				{
					skipped++;
					Logger.Log(Logger.Level.Debug, $"Normalize entry failed: {ex.Message}");
				}
			}

			var batchedDirs = new HashSet<string>(
				countPerDir.Where(kv => kv.Value >= 4).Select(kv => kv.Key),
				StringComparer.OrdinalIgnoreCase);
			collectedStats = batchedDirs.Count > 0
				? MediaScanner.EnumerateDirectoryFileStats(batchedDirs)
				: new Dictionary<string, MediaScanner.FastFileStat>(StringComparer.OrdinalIgnoreCase);

			foreach (var (fullPath, entry, dir) in candidates)
			{
				try
				{
					if (collectedStats.TryGetValue(fullPath, out var stat))
					{
						results.Add(CreateVideoInfoFromStatAndEntry(stat, entry));
						continue;
					}
					if (!string.IsNullOrEmpty(dir) && batchedDirs.Contains(dir))
					{
						// Directory was enumerated and file was absent.
						skipped++;
						continue;
					}
					if (!File.Exists(fullPath))
					{
						skipped++;
						continue;
					}
					results.Add(CreateVideoInfoFromEntry(fullPath, entry));
				}
				catch (Exception ex)
				{
					skipped++;
					Logger.Log(Logger.Level.Debug, $"Normalize entry failed: {ex.Message}");
				}
			}
			return results;
		}

		private static VideoFileInfo CreateVideoInfoFromStatAndEntry(MediaScanner.FastFileStat stat, PlaylistEntry entry) => new()
		{
			FilePath = stat.FullPath,
			Filename = stat.Name,
			Extension = stat.Extension,
			Directory = stat.Directory,
			FileSize = stat.Length,
			LastModified = stat.LastWriteTimeUtc,
			LastAccessed = stat.LastAccessTimeUtc,
			CreationDate = stat.CreationTimeUtc,
			DurationMs = Math.Clamp(entry.DurationMs, 0, VideoFileInfo.MaxSafeDurationMs),
			Title = entry.Title ?? string.Empty,
			Artist = entry.Artist ?? string.Empty,
			Album = entry.Album ?? string.Empty,
			Genre = entry.Genre ?? string.Empty,
			Comment = entry.Comment ?? string.Empty,
			Metadata = entry.Metadata is { Count: > 0 } ? new Dictionary<string, string>(entry.Metadata) : new Dictionary<string, string>()
		};

		private static VideoFileInfo CreateVideoInfoFromEntry(string fullPath, PlaylistEntry entry)
		{
			var info = new FileInfo(fullPath);
			return new VideoFileInfo
			{
				FilePath = fullPath,
				Filename = info.Name,
				Extension = info.Extension,
				Directory = info.DirectoryName ?? string.Empty,
				FileSize = info.Exists ? info.Length : 0,
				LastModified = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue,
				LastAccessed = info.Exists ? info.LastAccessTimeUtc : DateTime.MinValue,
				CreationDate = info.Exists ? info.CreationTimeUtc : DateTime.MinValue,
				DurationMs = Math.Clamp(entry.DurationMs, 0, VideoFileInfo.MaxSafeDurationMs),
				Title = entry.Title ?? string.Empty,
				Artist = entry.Artist ?? string.Empty,
				Album = entry.Album ?? string.Empty,
				Genre = entry.Genre ?? string.Empty,
				Comment = entry.Comment ?? string.Empty,
				Metadata = entry.Metadata is { Count: > 0 } ? new Dictionary<string, string>(entry.Metadata) : new Dictionary<string, string>()
			};
		}

		/// <summary>The saved entries that the list shows: those whose file is there, and in a watched folder also the others, marked.</summary>
		private List<VideoFileInfo> FindShownEntries(IReadOnlyList<VideoFileInfo> saved)
		{
			var candidates = new List<(string FullPath, VideoFileInfo Entry, string Dir)>(saved.Count);
			var countPerDir = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var entry in saved)
			{
				if (!PathValidator.TryGetLocalFilePath(entry.FilePath, out var fullPath)) continue;
				if (!PathValidator.IsVideoFile(Path.GetExtension(fullPath))) continue;
				var dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
				if (!string.IsNullOrEmpty(dir))
				{
					countPerDir.TryGetValue(dir, out int n);
					countPerDir[dir] = n + 1;
				}
				candidates.Add((fullPath, entry, dir));
			}

			var batchedDirs = new HashSet<string>(
				countPerDir.Where(kv => kv.Value >= 4).Select(kv => kv.Key),
				StringComparer.OrdinalIgnoreCase);
			var stats = batchedDirs.Count > 0
				? MediaScanner.EnumerateDirectoryFileStats(batchedDirs)
				: new Dictionary<string, MediaScanner.FastFileStat>(StringComparer.OrdinalIgnoreCase);

			var list = new List<VideoFileInfo>(candidates.Count);
			foreach (var (fullPath, entry, dir) in candidates)
			{
				if (stats.TryGetValue(fullPath, out var stat))
				{
					list.Add(new VideoFileInfo
					{
						FilePath = stat.FullPath,
						Filename = stat.Name,
						Extension = stat.Extension,
						Directory = stat.Directory,
						FileSize = stat.Length,
						LastModified = stat.LastWriteTimeUtc,
						LastAccessed = stat.LastAccessTimeUtc,
						CreationDate = stat.CreationTimeUtc,
						DurationMs = Math.Clamp(entry.DurationMs, 0, VideoFileInfo.MaxSafeDurationMs),
						Metadata = entry.Metadata.Count > 0 ? new Dictionary<string, string>(entry.Metadata) : new Dictionary<string, string>()
					});
					continue;
				}
				if ((!string.IsNullOrEmpty(dir) && batchedDirs.Contains(dir)) || !File.Exists(fullPath))
				{
					// Files that are gone stay hidden, except in a watched folder, which marks them.
					if (!IsInWatchedFolder(fullPath)) continue;
					list.Add(new VideoFileInfo
					{
						FilePath = fullPath,
						Filename = Path.GetFileName(fullPath),
						Extension = Path.GetExtension(fullPath),
						Directory = dir,
						DurationMs = Math.Clamp(entry.DurationMs, 0, VideoFileInfo.MaxSafeDurationMs),
						Metadata = new Dictionary<string, string>(entry.Metadata),
						IsMissing = true
					});
					continue;
				}
				var info = new FileInfo(fullPath);
				list.Add(new VideoFileInfo
				{
					FilePath = fullPath,
					Filename = info.Name,
					Extension = info.Extension,
					Directory = info.DirectoryName ?? string.Empty,
					FileSize = info.Length,
					LastModified = info.LastWriteTimeUtc,
					LastAccessed = info.LastAccessTimeUtc,
					CreationDate = info.CreationTimeUtc,
					DurationMs = Math.Clamp(entry.DurationMs, 0, VideoFileInfo.MaxSafeDurationMs),
					Metadata = entry.Metadata.Count > 0 ? new Dictionary<string, string>(entry.Metadata) : new Dictionary<string, string>()
				});
			}
			return list;
		}

		private async Task RestoreSavedPlaylistAsync()
		{
			if (_playlistDatabase == null) return;
			try
			{
				var saved = await _playlistDatabase.GetAllFilesAsync().ConfigureAwait(true);
				// It is read while the files are looked for, so that a long list does not open later.
				var watchEntries = LoadWatchEntriesAsync();
				var ownOrder = ReadOwnOrderAsync(saved);
				if (saved.Count == 0)
				{
					await watchEntries.ConfigureAwait(true);
					var placesLeft = await ownOrder.ConfigureAwait(true);
					bool clearedQueue = false;
					lock (_stateLock)
					{
						(_savedOwnOrder, _ownOrder) = placesLeft;
						if (_playlist.Count == 0) clearedQueue = _playNextQueue.Clear() > 0;
					}
					SaveOwnOrder();
					if (clearedQueue) RequestSaveUserSettings();
					return;
				}

				var valid = await Task.Run(() => FindShownEntries(saved), _formCts.Token).ConfigureAwait(true);
				await watchEntries.ConfigureAwait(true);
				var places = await ownOrder.ConfigureAwait(true);

				bool prunedQueue = false;
				lock (_stateLock)
				{
					(_savedOwnOrder, _ownOrder) = places;
					if (_playNextQueue.Count > 0)
					{
						// A queued file that is saved but not there now, such as one on an unplugged drive, stays in the queue.
						var queueable = new HashSet<string>(saved.Select(f => f.FilePath), StringComparer.OrdinalIgnoreCase);
						queueable.UnionWith(valid.Select(f => f.FilePath));
						prunedQueue = _playNextQueue.RemoveAllExcept(queueable) > 0;
					}
				}
				SaveOwnOrder();
				if (prunedQueue) RequestSaveUserSettings();
				if (valid.Count == 0) return;
				lock (_stateLock)
				{
					_playlist.Clear();
					_playlist.AddRange(valid);
					// A sorting by a column can need what was seen, which comes with the index. The own order does not, and makes the index itself.
					if (_playlist.Count < 2 || !IsInOwnOrderLocked) RebuildPlaylistPathIndexLocked();
					SortPlaylistLocked();
				}
				await RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true).ConfigureAwait(true);
				Logger.Log(Logger.Level.Info, $"Restored {valid.Count} saved playlist entries from playlist.db");
			}
			catch (OperationCanceledException) { }
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Failed to restore saved playlist: {ex.Message}");
			}
		}

		private async Task ClearPlaylistAsync(bool recordUndo = true)
		{
			await _playlistEditGate.WaitAsync().ConfigureAwait(true);
			try
			{
				var selectedPaths = new List<string>();
				string? focusedPath = null;
				if (!IsDisposed && _playlistView != null && !_playlistView.IsDisposed)
				{
					await UiHelpers.RunOnUiThreadAsync(this, () =>
					{
						if (_playlistView == null || _playlistView.IsDisposed) return;
						foreach (var v in _playlistView.GetSelectedFiles()) selectedPaths.Add(v.FilePath);
						focusedPath = _playlistView.GetFocusedFile()?.FilePath;
					}, "CaptureSelectionBeforeClear").ConfigureAwait(true);
				}

				PlaylistUndoEntry? undo = null;
				lock (_stateLock)
				{
					if (recordUndo)
					{
						var snapshot = _playlist.ToList();
						var currentPlayingPath = _currentIndex >= 0 && _currentIndex < _playlist.Count
							? _playlist[_currentIndex].FilePath
							: null;
						undo = new PlaylistUndoEntry(
							PlaylistUndoKind.ClearPlaylist,
							snapshot,
							selectedPaths,
							focusedPath,
							currentPlayingPath,
							snapshot.Count) { OwnOrder = _ownOrder };
						if (snapshot.Count > 0) _playlistUndoHistory.Push(undo);
					}
				}

				// D-2: Bump generation, clear pending adds, and cancel+drain MediaScan before wiping playlist.db
				// so an in-flight probe scan cannot resurrect cleared files.
				Interlocked.Increment(ref _playlistGeneration);
				lock (_pendingPlaylistAddsLock)
				{
					_pendingPlaylistAdds.Clear();
				}
				_backgroundWork.Cancel(BackgroundWorkKind.MediaScan);
				_backgroundWork.Cancel(BackgroundWorkKind.ThumbnailGeneration);
				_backgroundWork.Cancel(BackgroundWorkKind.FaceScan);
				await _backgroundWork.WaitForKindIdleAsync(BackgroundWorkKind.MediaScan, TimeSpan.FromSeconds(10)).ConfigureAwait(true);
				await _backgroundWork.WaitForKindIdleAsync(BackgroundWorkKind.FaceScan, TimeSpan.FromSeconds(10)).ConfigureAwait(true);
				await RunPlaybackActionAsync(async () => await StopAndDisposeCurrentMediaAsync());
				if (_playlistDatabase != null)
				{
					if (undo != null)
					{
						undo.HiddenRows = await _playlistDatabase.GetHiddenRowsAsync(undo.PlaylistSnapshot.Select(f => f.FilePath)).ConfigureAwait(true);
						// The list can be empty because every file is on a drive that is not there.
						if (undo.PlaylistSnapshot.Count == 0 && undo.HiddenRows.Count > 0)
						{
							lock (_stateLock) _playlistUndoHistory.Push(undo);
						}
					}
					await _playlistDatabase.ClearAllMediaFilesAsync().ConfigureAwait(true);
				}
				bool clearedQueue;
				List<string> clearedPaths;
				lock (_stateLock)
				{
					clearedPaths = _playlist.Select(f => f.FilePath).ToList();
					_playlist.Clear();
					_playlistPathIndex.Clear();
					_ownOrder = OwnOrder.None;
					clearedQueue = _playNextQueue.Clear() > 0;
					_currentIndex = -1;
					_shuffledIndices.Clear();
					_shuffledPosition = -1;
				}
				SaveOwnOrder();
				if (clearedQueue) RequestSaveUserSettings();
				RememberRemovedFromPlaylist(clearedPaths);
				UiHelpers.SafeInvoke(this, () =>
				{
					ClearThumbnailCache();
					UpdatePlaylistView();
					HighlightCurrentPlayingItem();
				}, "ClearPlaylist");
				UpdateUndoMenuState();
			}
			finally
			{
				_playlistEditGate.Release();
			}
		}

		private void AddOrUpdatePlaylistEntries(List<VideoFileInfo> files, bool replace, bool refreshView)
		{
			bool addedNewFile = false;
			bool clearedQueue = false;
			lock (_stateLock)
			{
				if (replace)
				{
					_playlist.Clear();
					_playlist.AddRange(files);
					_currentIndex = -1;
					_shuffledIndices.Clear();
					_shuffledPosition = -1;
					clearedQueue = _playNextQueue.Clear() > 0;
					RebuildPlaylistPathIndexLocked();
				}
				else
				{
					foreach (var file in files)
					{
						if (TryGetPlaylistIndexLocked(file.FilePath, out var index))
						{
							_playlist[index] = MergeMetadata(_playlist[index], file);
						}
						else
						{
							PlaylistPathIndex.SetIndex(_playlistPathIndex, file.FilePath, _playlist.Count);
							_playlist.Add(file);
							addedNewFile = true;
						}
					}
					if (addedNewFile)
					{
						_playlistUndoHistory.ClearRedo();
					}
				}

				RebuildPlaylistPathIndexLocked();
				if (!SortPlaylistLocked() && _shuffleMode == ShuffleMode.All)
					BuildShuffledPlaylistLocked();
			}
			if (clearedQueue)
			{
				RequestSaveUserSettings();
			}
			if (addedNewFile)
			{
				UpdateUndoMenuState();
			}
			if (refreshView)
			{
				UpdatePlaylistView();
				if (_playlistView.View == View.LargeIcon)
				{
					ScheduleThumbnailUpdate();
				}
			}
		}

		internal static VideoFileInfo MergeMetadataForTests(VideoFileInfo existing, VideoFileInfo incoming) => MergeMetadata(existing, incoming);
		internal static VideoFileInfo MergeScanIntoEntryForTests(VideoFileInfo existing, VideoFileInfo scanned) => MergeScanIntoEntry(existing, scanned);
		internal Task RestoreSavedPlaylistForTestsAsync(PlaylistDatabase db) { _playlistDatabase = db; return RestoreSavedPlaylistAsync(); }

		private static VideoFileInfo MergeMetadata(VideoFileInfo existing, VideoFileInfo incoming)
		{
			return new VideoFileInfo
			{
				Watch = existing.Watch,
				WatchInFilter = existing.WatchInFilter,
				FilePath = existing.FilePath,
				Filename = existing.Filename,
				Extension = existing.Extension,
				Directory = existing.Directory,
				FileSize = existing.FileSize,
				LastModified = existing.LastModified,
				LastAccessed = existing.LastAccessed,
				CreationDate = existing.CreationDate,
				DurationMs = incoming.DurationMs > 0 ? incoming.DurationMs : existing.DurationMs,
				Width = existing.Width,
				Height = existing.Height,
				FrameRate = existing.FrameRate,
				VideoBitrate = existing.VideoBitrate,
				VideoCodec = existing.VideoCodec,
				FormatName = existing.FormatName,
				PixelFormat = existing.PixelFormat,
				AspectRatio = existing.AspectRatio,
				HasAudio = existing.HasAudio,
				AudioChannels = existing.AudioChannels,
				AudioSampleRate = existing.AudioSampleRate,
				AudioBitrate = existing.AudioBitrate,
				AudioCodec = existing.AudioCodec,
				Title = string.IsNullOrWhiteSpace(incoming.Title) ? existing.Title : incoming.Title,
				Artist = string.IsNullOrWhiteSpace(incoming.Artist) ? existing.Artist : incoming.Artist,
				Album = string.IsNullOrWhiteSpace(incoming.Album) ? existing.Album : incoming.Album,
				Genre = string.IsNullOrWhiteSpace(incoming.Genre) ? existing.Genre : incoming.Genre,
				Comment = string.IsNullOrWhiteSpace(incoming.Comment) ? existing.Comment : incoming.Comment,
				Metadata = FaceScanMetadata.MergeMetadataPreservingFaceTags(existing.Metadata, incoming.Metadata),
				ThumbnailPath = string.IsNullOrWhiteSpace(existing.ThumbnailPath) ? incoming.ThumbnailPath : existing.ThumbnailPath,
				ProbingError = existing.ProbingError,
				ProbeErrorMessage = existing.ProbeErrorMessage,
				FileHash = string.IsNullOrWhiteSpace(existing.FileHash) ? incoming.FileHash : existing.FileHash,
				LastScanned = existing.LastScanned,
				ScanCount = existing.ScanCount
			};
		}

		private void MergeScanResults(List<VideoFileInfo> results)
		{
			var map = results.ToDictionary(r => r.FilePath, StringComparer.OrdinalIgnoreCase);
			lock (_stateLock)
			{
				for (int i = 0; i < _playlist.Count; i++)
				{
					var existing = _playlist[i];
					if (!map.TryGetValue(existing.FilePath, out var scanned)) continue;
					_playlist[i] = MergeScanIntoEntry(existing, scanned);
				}
			}
		}

		private static VideoFileInfo MergeScanIntoEntry(VideoFileInfo existing, VideoFileInfo scanned)
		{
			return new VideoFileInfo
			{
				Watch = existing.Watch,
				WatchInFilter = existing.WatchInFilter,
				FilePath = scanned.FilePath,
				Filename = scanned.Filename,
				Extension = scanned.Extension,
				Directory = scanned.Directory,
				IsMissing = existing.IsMissing,
				FileSize = scanned.FileSize,
				LastModified = scanned.LastModified,
				LastAccessed = scanned.LastAccessed,
				CreationDate = scanned.CreationDate,
				DurationMs = scanned.DurationMs > 0 ? scanned.DurationMs : existing.DurationMs,
				Width = scanned.Width,
				Height = scanned.Height,
				FrameRate = scanned.FrameRate,
				VideoBitrate = scanned.VideoBitrate,
				VideoCodec = scanned.VideoCodec,
				FormatName = scanned.FormatName,
				PixelFormat = scanned.PixelFormat,
				AspectRatio = scanned.AspectRatio,
				HasAudio = scanned.HasAudio,
				AudioChannels = scanned.AudioChannels,
				AudioSampleRate = scanned.AudioSampleRate,
				AudioBitrate = scanned.AudioBitrate,
				AudioCodec = scanned.AudioCodec,
				Title = string.IsNullOrWhiteSpace(existing.Title) ? scanned.Title : existing.Title,
				Artist = string.IsNullOrWhiteSpace(existing.Artist) ? scanned.Artist : existing.Artist,
				Album = string.IsNullOrWhiteSpace(existing.Album) ? scanned.Album : existing.Album,
				Genre = string.IsNullOrWhiteSpace(existing.Genre) ? scanned.Genre : existing.Genre,
				Comment = string.IsNullOrWhiteSpace(existing.Comment) ? scanned.Comment : existing.Comment,
				Metadata = FaceScanMetadata.MergeMetadataPreservingFaceTags(existing.Metadata, scanned.Metadata),
				ThumbnailPath = string.IsNullOrWhiteSpace(existing.ThumbnailPath) ? scanned.ThumbnailPath : existing.ThumbnailPath,
				ProbingError = scanned.ProbingError,
				ProbeErrorMessage = scanned.ProbeErrorMessage,
				FileHash = string.IsNullOrWhiteSpace(scanned.FileHash) ? existing.FileHash : scanned.FileHash,
				LastScanned = scanned.LastScanned == DateTime.MinValue ? existing.LastScanned : scanned.LastScanned,
				ScanCount = scanned.ScanCount > 0 ? scanned.ScanCount : existing.ScanCount
			};
		}

		private string? _lastPlaylistSearchKey;
		private bool _playlistSearchFilterActive;
		private volatile string? _activePlaylistSearchTerm;

		private readonly record struct PersistedPlaylistSnapshot(
			long DurationMs,
			string Filename,
			string Directory,
			string FaceScanHash,
			string FaceSubjectsSummary,
			Dictionary<string, string> Metadata);

		private static PersistedPlaylistSnapshot CapturePersistedSnapshot(VideoFileInfo info) => new(
			info.DurationMs,
			info.Filename,
			info.Directory,
			FaceScanMetadata.GetScanHash(info),
			FaceScanMetadata.GetSubjectsDisplay(info),
			info.Metadata.Count > 0 ? new Dictionary<string, string>(info.Metadata) : new Dictionary<string, string>());

		private static bool HasPersistedFieldChange(PersistedPlaylistSnapshot snap, VideoFileInfo current) =>
			snap.DurationMs != current.DurationMs ||
			!string.Equals(snap.Filename, current.Filename, StringComparison.Ordinal) ||
			!string.Equals(snap.Directory, current.Directory, StringComparison.Ordinal) ||
			!string.Equals(snap.FaceScanHash, FaceScanMetadata.GetScanHash(current), StringComparison.Ordinal) ||
			!string.Equals(snap.FaceSubjectsSummary, FaceScanMetadata.GetSubjectsDisplay(current), StringComparison.Ordinal) ||
			!MetadataEquals(snap.Metadata, current.Metadata);

		private static bool MetadataEquals(Dictionary<string, string> a, Dictionary<string, string> b)
		{
			if (a.Count != b.Count) return false;
			if (a.Count == 0) return true;
			foreach (var kv in a)
			{
				if (!b.TryGetValue(kv.Key, out var val) || !string.Equals(kv.Value, val, StringComparison.Ordinal))
				{
					return false;
				}
			}
			return true;
		}

		private static bool HasVisibleMetadataChange(VideoFileInfo before, VideoFileInfo after) =>
			before.DurationMs != after.DurationMs ||
			before.Width != after.Width ||
			before.Height != after.Height ||
			Math.Abs(before.FrameRate - after.FrameRate) > 0.0001 ||
			before.VideoBitrate != after.VideoBitrate ||
			before.AudioChannels != after.AudioChannels ||
			before.AudioSampleRate != after.AudioSampleRate ||
			before.AudioBitrate != after.AudioBitrate ||
			before.HasAudio != after.HasAudio ||
			before.ProbingError != after.ProbingError ||
			before.FileSize != after.FileSize ||
			before.LastModified != after.LastModified ||
			!string.Equals(before.VideoCodec, after.VideoCodec, StringComparison.Ordinal) ||
			!string.Equals(before.FormatName, after.FormatName, StringComparison.Ordinal) ||
			!string.Equals(before.PixelFormat, after.PixelFormat, StringComparison.Ordinal) ||
			!string.Equals(before.AspectRatio, after.AspectRatio, StringComparison.Ordinal) ||
			!string.Equals(before.AudioCodec, after.AudioCodec, StringComparison.Ordinal) ||
			!string.Equals(before.Title, after.Title, StringComparison.Ordinal) ||
			!string.Equals(before.Artist, after.Artist, StringComparison.Ordinal) ||
			!string.Equals(before.Album, after.Album, StringComparison.Ordinal) ||
			!string.Equals(before.Genre, after.Genre, StringComparison.Ordinal) ||
			!string.Equals(before.Comment, after.Comment, StringComparison.Ordinal) ||
			!string.Equals(before.ThumbnailPath, after.ThumbnailPath, StringComparison.Ordinal) ||
			!string.Equals(before.ProbeErrorMessage, after.ProbeErrorMessage, StringComparison.Ordinal) ||
			!MetadataEquals(before.Metadata, after.Metadata);

		private bool MergeSingleScanResult(VideoFileInfo scanned)
		{
			lock (_stateLock)
			{
				if (TryGetPlaylistIndexLocked(scanned.FilePath, out var index))
				{
					var before = _playlist[index];
					var after = MergeScanIntoEntry(before, scanned);
					_playlist[index] = after;
					return HasVisibleMetadataChange(before, after);
				}
			}
			return false;
		}

		private async Task RefreshPlaylistViewAsync(
			IReadOnlyList<VideoFileInfo> snapshot,
			bool clearFirst,
			IReadOnlySet<string>? selectedPathsToRestore = null,
			string? focusedPathToRestore = null)
		{
			if (snapshot.Count == 0)
			{
				if (clearFirst)
				{
					await UiHelpers.RunOnUiThreadAsync(this, () =>
					{
						_playlistView.SetVirtualRows(Array.Empty<PlaylistVirtualRow>(), announceReorderOnEnd: true);
						HighlightCurrentPlayingItem();
					}, "RefreshPlaylistViewEmpty").ConfigureAwait(true);
				}
				return;
			}

			var generation = Interlocked.Increment(ref _playlistViewGeneration);
			var visibleSpecs = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns);
			bool isLargeIcon = false;
			// Scans call this from worker threads; the view may only be read on the UI thread.
			await UiHelpers.RunOnUiThreadAsync(this, () => isLargeIcon = _playlistView.View == View.LargeIcon, "RefreshPlaylistViewMode").ConfigureAwait(true);
			const int backgroundBuildThreshold = 2_000;
			Func<VideoFileInfo, string[]> columnsFactory = file => BuildPlaylistRowArray(file, visibleSpecs);

			(List<PlaylistVirtualRow> rows, List<int>? selectedIndices, int focusIndex) BuildVirtualRows()
			{
				var seen = clearFirst ? new HashSet<string>(snapshot.Count, StringComparer.OrdinalIgnoreCase) : null;
				var rows = new List<PlaylistVirtualRow>(snapshot.Count);
				List<int>? selectedIndices = selectedPathsToRestore is { Count: > 0 } ? new List<int>(selectedPathsToRestore.Count) : null;
				int firstSelected = -1;
				int focusIdx = -1;
				for (int i = 0; i < snapshot.Count; i++)
				{
					var f = snapshot[i];
					if (seen != null && !seen.Add(f.FilePath)) continue;
					var rowIdx = rows.Count;
					var imgKey = isLargeIcon
						? (_loadedThumbnails.ContainsKey(f.FilePath) ? f.FilePath : "default")
						: "default";
					rows.Add(new PlaylistVirtualRow
					{
						File = f,
						ColumnsFactory = columnsFactory,
						ImageKey = imgKey
					});
					if (selectedPathsToRestore != null && selectedPathsToRestore.Contains(f.FilePath))
					{
						selectedIndices!.Add(rowIdx);
						if (firstSelected < 0) firstSelected = rowIdx;
					}
					if (focusIdx < 0 && !string.IsNullOrEmpty(focusedPathToRestore) &&
						string.Equals(f.FilePath, focusedPathToRestore, StringComparison.OrdinalIgnoreCase))
					{
						focusIdx = rowIdx;
					}
				}
				if (focusIdx < 0) focusIdx = firstSelected;
				return (rows, selectedIndices, focusIdx);
			}

			var (virtualRows, selectedRowIndices, effectiveFocusIndex) = snapshot.Count <= backgroundBuildThreshold
				? BuildVirtualRows()
				: await Task.Run(BuildVirtualRows).ConfigureAwait(true);

			if (generation != Volatile.Read(ref _playlistViewGeneration)) return;

			await UiHelpers.RunOnUiThreadAsync(this, () =>
			{
				// A newer refresh started while rows were being built; it owns the view now.
				if (generation != Volatile.Read(ref _playlistViewGeneration)) return;
				if (_playlistView.View == View.LargeIcon)
				{
					EnsureDefaultThumbnail();
				}
				if (clearFirst)
				{
					_playlistView.SetVirtualRows(virtualRows, selectedRowIndices, effectiveFocusIndex, announceReorderOnEnd: true);
				}
				else
				{
					_playlistView.AppendVirtualRows(virtualRows, announceReorderOnEnd: true);
				}
				_shownPlaylistViewGeneration = generation;
				HighlightCurrentPlayingItem();
			}, "RefreshPlaylistViewBatch").ConfigureAwait(true);
		}

		private int _playlistViewGeneration;
		// Smaller than the other while rows are being made that are not in the view yet.
		private int _shownPlaylistViewGeneration;

		internal Task RefreshPlaylistViewForTestsAsync(List<VideoFileInfo> snapshot, bool clearFirst = true) =>
			RefreshPlaylistViewAsync(snapshot, clearFirst);

		private void UpdatePlaylistView(IEnumerable<VideoFileInfo>? files = null)
		{
			var snapshot = files?.ToList() ?? GetVisiblePlaylistSnapshot();
			_ = RefreshPlaylistViewAsync(snapshot, clearFirst: true);
		}

		private void UpdatePlaylistViewAppend(IReadOnlyList<VideoFileInfo> added)
		{
			if (added.Count == 0) return;
			bool hasSort;
			lock (_stateLock) { hasSort = _sortStack.Entries.Count > 0; }
			if (hasSort)
			{
				// Sorted: new entries land throughout the list, not at the end.
				UpdatePlaylistView();
				return;
			}
			UiHelpers.SafeInvoke(this, () =>
			{
				bool isLargeIcon = _playlistView.View == View.LargeIcon;
				if (isLargeIcon)
				{
					EnsureDefaultThumbnail();
				}
				var visibleSpecs = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns);
				var rows = new List<PlaylistVirtualRow>(added.Count);
				foreach (var file in added)
				{
					rows.Add(new PlaylistVirtualRow
					{
						File = file,
						Columns = BuildPlaylistRowArray(file, visibleSpecs),
						ImageKey = isLargeIcon && _loadedThumbnails.ContainsKey(file.FilePath) ? file.FilePath : "default"
					});
				}
				_playlistView.AppendVirtualRows(rows, announceReorderOnEnd: true);
				HighlightCurrentPlayingItem();
			}, "UpdatePlaylistViewAppend");
		}

		private async Task UpdatePlaylistRowsForPathsAsync(IEnumerable<string> filePaths)
		{
			var snapshot = new List<VideoFileInfo>();
			lock (_stateLock)
			{
				foreach (var path in filePaths)
				{
					if (TryGetPlaylistIndexLocked(path, out var idx))
					{
						snapshot.Add(_playlist[idx]);
					}
				}
			}
			if (snapshot.Count == 0) return;

			var visibleSpecs = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns);
			var rowData = await Task.Run(() =>
				snapshot.Select(f => (file: f, columns: BuildPlaylistRowArray(f, visibleSpecs))).ToList()).ConfigureAwait(true);

			await UiHelpers.RunOnUiThreadAsync(this, () =>
			{
				_playlistView.BeginUpdate();
				try
				{
					foreach (var (file, columns) in rowData)
					{
						_playlistView.UpdateVirtualRow(file.FilePath, file, columns);
					}
				}
				finally
				{
					_playlistView.EndUpdate();
				}
			}, "UpdatePlaylistRowsForPaths").ConfigureAwait(true);
		}

		private List<VideoFileInfo> GetPlaylistSnapshot()
		{
			lock (_stateLock)
			{
				return _playlist.ToList();
			}
		}

		private async Task PlaySelectedAsync()
		{
			var file = _playlistView.GetSelectedFiles().FirstOrDefault();
			if (file == null)
			{
				Logger.Log(Logger.Level.Debug, "PlaySelected: No items selected");
				return;
			}
			int foundIndex = -1;
			lock (_stateLock)
			{
				if (!TryGetPlaylistIndexLocked(file.FilePath, out foundIndex))
				{
					Logger.Log(Logger.Level.Warning, $"PlaySelected: File not found in playlist: {file.FilePath}");
					return;
				}

				_currentIndex = foundIndex;
			}
			await RunPlaybackActionAsync(async () => await PlayCurrentInternalAsync(foundIndex));
		}

		private void SortPlaylist(int column, SortOrder? forceOrder = null)
		{
			var specIndex = _columnLayout.SpecIndexFromDisplay(column, _showExtendedPlaylistColumns);
			if (specIndex < 0) return;
			var key = PlaylistColumns.GetSpecs(_showExtendedPlaylistColumns)[specIndex].Key;

			// Clicking the primary sort column again flips its direction; any other column sorts ascending.
			PlaylistSortEntry primary;
			lock (_stateLock)
			{
				primary = _sortStack.Entries.Count > 0 ? _sortStack.Entries[0] : default;
			}
			var order = forceOrder ?? (string.Equals(primary.ColumnKey, key, StringComparison.OrdinalIgnoreCase) && primary.Order == SortOrder.Ascending
				? SortOrder.Descending
				: SortOrder.Ascending);
			ChangeSortStack(stack => stack.SetLevel(1, key, order));
		}

		/// <summary>Orders the playlist itself by the sort stack, so the visible order is also the play order
		/// for Next/Previous. The sort is stable, so ties keep their previous relative order.</summary>
		/// <returns>False when no sort is active.</returns>
		private bool SortPlaylistLocked()
		{
			if (_sortStack.Entries.Count == 0) return false;
			if (_playlist.Count < 2) return true;

			var current = _currentIndex >= 0 && _currentIndex < _playlist.Count ? _playlist[_currentIndex] : null;
			IEnumerable<VideoFileInfo> sorted;
			if (IsInOwnOrderLocked)
			{
				(_ownOrder, sorted) = _ownOrder.Sort(_playlist);
				SaveOwnOrder();
			}
			else
			{
				sorted = _sortStack.Apply(_playlist, _showExtendedPlaylistColumns);
			}
			_playlist.Clear();
			_playlist.AddRange(sorted);
			RebuildPlaylistPathIndexLocked();
			if (current != null && TryGetPlaylistIndexLocked(current.FilePath, out var newIndex))
			{
				_currentIndex = newIndex;
			}
			if (_shuffleMode == ShuffleMode.All)
			{
				BuildShuffledPlaylistLocked();
			}
			return true;
		}

		private static string[] BuildPlaylistRowArray(VideoFileInfo file, IReadOnlyList<PlaylistColumnSpec> visibleSpecs)
		{
			var values = new string[visibleSpecs.Count];
			for (int i = 0; i < visibleSpecs.Count; i++)
			{
				values[i] = visibleSpecs[i].GetValue(file);
			}
			return values;
		}

		private List<string> BuildPlaylistRow(VideoFileInfo file) =>
			PlaylistColumns.BuildRowForSpecs(file, _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns)).ToList();

		private IReadOnlyList<VideoFileInfo> GetVisiblePlaylistSnapshot() => FilterForActiveSearch(GetPlaylistSnapshot());

		/// <summary>Returns the entries that the playlist view should show under the active search filter.</summary>
		private IReadOnlyList<VideoFileInfo> FilterForActiveSearch(IReadOnlyList<VideoFileInfo> files)
		{
			var term = _activePlaylistSearchTerm;
			if (string.IsNullOrEmpty(term)) return files;
			var field = _playlistFilterField;
			return files.Where(f => PlaylistColumns.MatchesFilter(f, term, field)).ToList();
		}

		internal Task SearchPlaylistForTestsAsync(string? searchTerm) => SearchPlaylistAsync(searchTerm);

		private async Task SearchPlaylistAsync(string? searchTerm)
		{
			_searchDebounceCts?.Cancel();
			_searchDebounceCts?.Dispose();
			_searchDebounceCts = new CancellationTokenSource();
			var token = _searchDebounceCts.Token;
			try
			{
				await Task.Delay(300, token);
				if (token.IsCancellationRequested) return;
				var term = searchTerm?.Trim() ?? string.Empty;
				var filterKey = $"{(int)_playlistFilterField}:{term}";
				if (string.Equals(filterKey, _lastPlaylistSearchKey, StringComparison.Ordinal))
				{
					return;
				}
				_lastPlaylistSearchKey = filterKey;
				lock (_stateLock) ForgetForFilterLocked();
				if (string.IsNullOrWhiteSpace(term))
				{
					_activePlaylistSearchTerm = null;
					if (_playlistSearchFilterActive)
					{
						_playlistSearchFilterActive = false;
						await RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true).ConfigureAwait(true);
					}
					return;
				}
				_playlistSearchFilterActive = true;
				_activePlaylistSearchTerm = term;
				var termCopy = term;
				var field = _playlistFilterField;
				var snapshot = await Task.Run(() => GetPlaylistSnapshot()
					.Where(f => PlaylistColumns.MatchesFilter(f, termCopy, field))
					.ToList()).ConfigureAwait(true);
				await RefreshPlaylistViewAsync(snapshot, clearFirst: true).ConfigureAwait(true);
			}
			catch (OperationCanceledException)
			{
				// ignore
			}
		}

		/// <summary>Starts the topmost of the newly added files (in playlist order, so an active sort is
		/// respected), unless something is already playing or paused; pausing is a deliberate choice that
		/// adding files should not override.</summary>
		private async Task StartPlaybackIfIdleAsync(IReadOnlyList<string> addedPaths)
		{
			if (_playbackBackend?.IsActive == true) return;

			var index = int.MaxValue;
			lock (_stateLock)
			{
				foreach (var path in addedPaths)
				{
					if (TryGetPlaylistIndexLocked(path, out var i) && i < index) index = i;
				}
			}
			if (index == int.MaxValue) index = 0;
			await RunPlaybackActionAsync(async () => await PlayCurrentInternalAsync(index));
		}

		private async Task LoadPlaylistAsync()
		{
			using var dialog = new OpenFileDialog
			{
				Title = UiStrings.Get("Dialog_OpenPlaylistTitle"),
				Filter = PlaylistFiles.OpenDialogFilter
			};
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			await LoadPlaylistFromFileAsync(dialog.FileName, showDialogs: true);
		}

		internal async Task<bool> LoadPlaylistFromFileAsync(string filePath, bool showDialogs = true)
		{
			try
			{
				var loadResult = await Task.Run(() => PlaylistFiles.LoadWithReport(filePath)).ConfigureAwait(true);
				var entries = loadResult.Entries;
				if (entries.Count == 0)
				{
					if (showDialogs)
					{
						MessageBox.Show(this, UiStrings.Format("Dialog_OpenPlaylistEmpty", Path.GetFileName(filePath)),
							UiStrings.Get("Dialog_OpenPlaylistTitle"), MessageBoxButtons.OK, MessageBoxIcon.Information);
					}
					return false;
				}
				if (loadResult.Truncated)
				{
					var warn = UiStrings.Format("Dialog_OpenPlaylistTruncated", Path.GetFileName(filePath), PlaylistFiles.MaxEntries);
					SetStatus(warn);
					if (showDialogs)
					{
						MessageBox.Show(this, warn, UiStrings.Get("Dialog_OpenPlaylistTruncatedTitle"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
					}
				}
				await ImportPlaylistBookmarksAsync(entries).ConfigureAwait(true);
				await ProcessPlaylistEntriesAsync(entries, replace: true).ConfigureAwait(true);
				return true;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
				or InvalidDataException or System.Xml.XmlException or Newtonsoft.Json.JsonException)
			{
				Logger.Log(Logger.Level.Warning, $"Load playlist failed: {ex.Message}");
				if (showDialogs)
				{
					var detail = PlaylistFiles.TryGetLocalizedUserMessage(ex, out var localizedDetail)
						? localizedDetail
						: UiStrings.Get("Common_DetailsWrittenToLog");
					MessageBox.Show(this, UiStrings.Format("Dialog_OpenPlaylistError", Path.GetFileName(filePath), Environment.NewLine, detail),
						UiStrings.Get("Dialog_OpenPlaylistTitle"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
				}
				return false;
			}
		}

		private async Task ImportPlaylistBookmarksAsync(IReadOnlyList<PlaylistEntry> entries)
		{
			if (_playlistDatabase == null || entries.Count == 0) return;
			var items = new List<PlaylistDatabase.BookmarkImportItem>();
			for (int i = 0; i < entries.Count; i++)
			{
				var entry = entries[i];
				if (entry.Bookmarks is { Count: > 0 })
				{
					items.Add(new PlaylistDatabase.BookmarkImportItem(entry.FilePath, entry.ContentFingerprint, entry.Bookmarks));
				}
			}
			if (items.Count == 0) return;

			int imported = await _playlistDatabase.ImportBookmarksAsync(items).ConfigureAwait(true);
			if (imported > 0)
			{
				Logger.Log(Logger.Level.Info, $"Imported {imported} bookmark(s) from playlist across {items.Count} file(s)");
			}
			var activePath = _activeMediaFilePath;
			if (!string.IsNullOrWhiteSpace(activePath))
			{
				if (!string.IsNullOrWhiteSpace(_activeMediaFingerprint))
				{
					await _playlistDatabase.ReattachByFingerprintAsync(activePath, _activeMediaFingerprint, _activeMediaLegacyFingerprint).ConfigureAwait(true);
				}
				await RefreshActiveBookmarksAsync(activePath).ConfigureAwait(true);
			}
		}

		private async Task SavePlaylistAsync()
		{
			var snapshot = GetPlaylistSnapshot();
			if (snapshot.Count == 0)
			{
				SetStatus(UiStrings.Get("Status_PlaylistEmptyNothingToSave"));
				return;
			}
			using var dialog = new SaveFileDialog
			{
				Title = UiStrings.Get("Dialog_SavePlaylistTitle"),
				Filter = PlaylistFiles.SaveDialogFilter,
				FileName = "Playlist",
				AddExtension = true
			};
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			var filePath = dialog.FileName;
			bool includeFaceMetadata = false;
			if (Path.GetExtension(filePath).Equals(".json", StringComparison.OrdinalIgnoreCase) &&
				snapshot.Any(f => f.Metadata.Keys.Any(FaceScanMetadata.IsFaceMetadataKey)))
			{
				var answer = MessageBox.Show(
					this,
					UiStrings.Get("Dialog_ExportFaceMetaPrompt"),
					UiStrings.Get("Dialog_ExportFaceMetaTitle"),
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Question,
					MessageBoxDefaultButton.Button2);
				includeFaceMetadata = answer == DialogResult.Yes;
			}
			await SavePlaylistToFileAsync(filePath, includeFaceMetadata, showDialogs: true);
		}

		internal async Task SavePlaylistToFileAsync(string filePath, bool includeFaceMetadata = false, bool showDialogs = false)
		{
			var snapshot = GetPlaylistSnapshot();
			if (snapshot.Count == 0)
			{
				SetStatus(UiStrings.Get("Status_PlaylistEmptyNothingToSave"));
				return;
			}
			try
			{
				Dictionary<string, PlaylistFileBookmarks>? bookmarksByPath = null;
				var ext = Path.GetExtension(filePath).ToLowerInvariant();
				if (_playlistDatabase != null && ext is ".json" or ".xspf")
				{
					bookmarksByPath = await _playlistDatabase
						.GetBookmarksForFilesAsync(snapshot.Select(f => f.FilePath))
						.ConfigureAwait(true);
				}
				await Task.Run(() =>
				{
					if (bookmarksByPath != null)
					{
						foreach (var kv in bookmarksByPath)
						{
							if (string.IsNullOrWhiteSpace(kv.Value.ContentFingerprint) ||
								kv.Value.ContentFingerprint.StartsWith("v1:", StringComparison.Ordinal))
							{
								var fp = ContentFingerprintHelper.ComputeForFile(kv.Key);
								if (!string.IsNullOrWhiteSpace(fp))
								{
									kv.Value.ContentFingerprint = fp;
								}
							}
						}
					}
					PlaylistFiles.Save(filePath, snapshot, includeFaceMetadata, bookmarksByPath);
				}).ConfigureAwait(true);
				Logger.Log(Logger.Level.Info, $"Playlist saved: {filePath} ({snapshot.Count} items, includeFaceMetadata={includeFaceMetadata})");
				SetStatus(UiStrings.Format("Status_SavedPlaylist", snapshot.Count, Path.GetFileName(filePath)));
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
			{
				Logger.Log(Logger.Level.Warning, $"Save playlist failed: {ex.Message}");
				if (showDialogs)
				{
					var detail = PlaylistFiles.TryGetLocalizedUserMessage(ex, out var localizedDetail)
						? localizedDetail
						: UiStrings.Get("Common_DetailsWrittenToLog");
					MessageBox.Show(this, UiStrings.Format("Dialog_SavePlaylistError", Environment.NewLine, detail),
						UiStrings.Get("Dialog_SavePlaylistTitle"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
				}
				else
				{
					throw;
				}
			}
		}

		private void SetPlaylistViewMode(PlaylistViewMode mode)
		{
			_playlistViewMode = mode;
			switch (mode)
			{
				case PlaylistViewMode.Hidden:
					_splitContainer.Panel1Collapsed = true;
					break;
				case PlaylistViewMode.Thumbnails:
					_splitContainer.Panel1Collapsed = false;
					_playlistView.View = View.LargeIcon;
					EnsureDefaultThumbnail();
					_playlistView.InvalidateVirtualCache();
					ScheduleThumbnailUpdate();
					break;
				default:
					_splitContainer.Panel1Collapsed = false;
					_playlistView.View = View.Details;
					_playlistView.InvalidateVirtualCache();
					_ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true);
					break;
			}
			SyncMenuCheckedStates();
			RequestSaveUserSettings();
		}

		private async Task RemoveSelectedFromPlaylistAsync()
		{
			await _playlistEditGate.WaitAsync().ConfigureAwait(true);
			try
			{
				var selectedPaths = new List<string>();
				string? focusedPath = null;
				if (!IsDisposed && _playlistView != null && !_playlistView.IsDisposed)
				{
					await UiHelpers.RunOnUiThreadAsync(this, () =>
					{
						if (_playlistView == null || _playlistView.IsDisposed) return;
						foreach (var v in _playlistView.GetSelectedFiles()) selectedPaths.Add(v.FilePath);
						focusedPath = _playlistView.GetFocusedFile()?.FilePath;
					}, "CaptureSelectedForRemove").ConfigureAwait(true);
				}
				if (selectedPaths.Count == 0) return;

				var removeSet = new HashSet<string>(selectedPaths, StringComparer.OrdinalIgnoreCase);
				int removedCount;
				bool queueChanged = false;
				Interlocked.Increment(ref _playlistGeneration);
				lock (_stateLock)
				{
					var snapshot = _playlist.ToList();
					var currentPlayingPath = _currentIndex >= 0 && _currentIndex < _playlist.Count
						? _playlist[_currentIndex].FilePath
						: null;

					_playlist.RemoveAll(f => removeSet.Contains(f.FilePath));
					removedCount = snapshot.Count - _playlist.Count;
					if (removedCount == 0) return;

					RebuildPlaylistPathIndexLocked();
					if (_playNextQueue.RemoveAll(removeSet) > 0) queueChanged = true;
					if (currentPlayingPath != null && TryGetPlaylistIndexLocked(currentPlayingPath, out var newCurIdx))
						_currentIndex = newCurIdx;
					else
						_currentIndex = -1;

					if (_shuffleMode == ShuffleMode.All)
						BuildShuffledPlaylistLocked();

					_playlistUndoHistory.Push(new PlaylistUndoEntry(
						PlaylistUndoKind.RemoveEntries,
						snapshot,
						selectedPaths,
						focusedPath,
						currentPlayingPath,
						removedCount) { OwnOrder = _ownOrder });
					_ownOrder = _ownOrder.Without(selectedPaths);
				}
				SaveOwnOrder();
				if (queueChanged) RequestSaveUserSettings();

				RememberRemovedFromPlaylist(selectedPaths);
				if (_playlistDatabase != null)
				{
					await _playlistDatabase.DeleteMediaFilesAsync(selectedPaths).ConfigureAwait(true);
				}

				if (removedCount == 1)
				{
					await UiHelpers.RunOnUiThreadAsync(this, () =>
					{
						if (_playlistView == null || _playlistView.IsDisposed) return;
						_playlistView.RemoveVirtualRow(selectedPaths[0], announceReorderOnEnd: true);
						HighlightCurrentPlayingItem();
					}, "RemoveSelectedFromPlaylist").ConfigureAwait(true);
				}
				else
				{
					await RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true).ConfigureAwait(true);
				}

				UpdateUndoMenuState();
				var statusMessage = removedCount == 1
					? UiStrings.Get("Status_RemovedFromPlaylist")
					: UiStrings.Format("Status_RemovedMultipleFromPlaylist", removedCount);
				SetStatus(statusMessage);
				UiHelpers.SafeInvoke(this, () =>
				{
					if (_playlistView != null && !_playlistView.IsDisposed && _playlistView.IsHandleCreated)
					{
						_playlistView.AccessibilityObject.RaiseAutomationNotification(
							AutomationNotificationKind.ActionCompleted,
							AutomationNotificationProcessing.MostRecent,
							statusMessage);
					}
				}, "AnnouncePlaylistRemove");
			}
			finally
			{
				_playlistEditGate.Release();
			}
		}

		private async Task UndoPlaylistEditAsync()
		{
			await _playlistEditGate.WaitAsync().ConfigureAwait(true);
			try
			{
				if (await TryTakeBackMarkAsync().ConfigureAwait(true) || await TrySwapOrderAsync(isRedo: false).ConfigureAwait(true)) return;
				var preUndoSelectedPaths = new List<string>();
				string? preUndoFocusedPath = null;
				if (_playlistView != null && !_playlistView.IsDisposed)
				{
					await UiHelpers.RunOnUiThreadAsync(this, () =>
					{
						if (_playlistView == null || _playlistView.IsDisposed) return;
						foreach (var v in _playlistView.GetSelectedFiles()) preUndoSelectedPaths.Add(v.FilePath);
						preUndoFocusedPath = _playlistView.GetFocusedFile()?.FilePath;
					}, "CaptureSelectionBeforeUndo").ConfigureAwait(true);
				}

				PlaylistUndoEntry? entry;
				lock (_stateLock) entry = _playlistUndoHistory.Peek();
				// Entries that were hidden at the clearing are shown now if their drive is back.
				var hiddenRows = entry?.HiddenRows ?? Array.Empty<HiddenPlaylistRow>();
				var shownAgain = hiddenRows.Count == 0
					? new Dictionary<string, VideoFileInfo>()
					: (await Task.Run(() => FindShownEntries(hiddenRows.Where(row => row.InPlaylist).Select(row => row.File).ToList())).ConfigureAwait(true))
						.DistinctBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
						.ToDictionary(f => f.FilePath, StringComparer.OrdinalIgnoreCase);
				List<VideoFileInfo>? restoredPlaylist = null;
				var loadedPaths = new List<string>();
				lock (_stateLock)
				{
					if (!_playlistUndoHistory.TryPop(out entry) || entry == null)
					{
						entry = null;
					}
					else
					{
						var preUndoSnapshot = _playlist.ToList();
						var preUndoPlayingPath = _currentIndex >= 0 && _currentIndex < _playlist.Count
							? _playlist[_currentIndex].FilePath
							: null;
						_playlistUndoHistory.PushRedo(new PlaylistUndoEntry(
							entry.Kind,
							preUndoSnapshot,
							preUndoSelectedPaths,
							preUndoFocusedPath,
							preUndoPlayingPath,
							entry.AffectedCount) { OwnOrder = _ownOrder });
						_ownOrder = entry.OwnOrder;

						Interlocked.Increment(ref _playlistGeneration);
						var currentByPath = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
						foreach (var existing in _playlist)
						{
							currentByPath[existing.FilePath] = existing;
						}
						var snapshotPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
						restoredPlaylist = new List<VideoFileInfo>(entry.PlaylistSnapshot.Count + shownAgain.Count + _playlist.Count);
						var hiddenAfter = hiddenRows.ToLookup(row => row.After, row => row.File.FilePath, StringComparer.OrdinalIgnoreCase);
						void Restore(VideoFileInfo file)
						{
							if (snapshotPaths.Add(file.FilePath)) restoredPlaylist.Add(currentByPath.TryGetValue(file.FilePath, out var currentFile) ? currentFile : file);
						}
						void RestoreHidden(string after)
						{
							foreach (var path in hiddenAfter[after])
							{
								if (shownAgain.TryGetValue(path, out var file)) Restore(file);
							}
						}
						RestoreHidden(string.Empty);
						foreach (var snapFile in entry.PlaylistSnapshot)
						{
							Restore(snapFile);
							RestoreHidden(snapFile.FilePath);
						}
						foreach (var existing in _playlist)
						{
							if (!snapshotPaths.Contains(existing.FilePath))
							{
								restoredPlaylist.Add(existing);
							}
						}

						loadedPaths.AddRange(_playlist.Select(f => f.FilePath));
						_playlist.Clear();
						_playlist.AddRange(restoredPlaylist);
						RebuildPlaylistPathIndexLocked();
						if (FollowRestoredOwnOrderLocked()) restoredPlaylist = _playlist.ToList();
						if (!string.IsNullOrWhiteSpace(_activeMediaFilePath) &&
							TryGetPlaylistIndexLocked(_activeMediaFilePath, out var activeIdx))
						{
							_currentIndex = activeIdx;
						}
						else if (!string.IsNullOrWhiteSpace(entry.CurrentPlayingFilePath) &&
							_playbackBackend?.IsActive == true &&
							TryGetPlaylistIndexLocked(entry.CurrentPlayingFilePath, out var curIdx))
						{
							_currentIndex = curIdx;
						}
						else
						{
							_currentIndex = -1;
						}

						if (_shuffleMode == ShuffleMode.All)
							BuildShuffledPlaylistLocked();
					}
				}

				if (entry == null || restoredPlaylist == null)
				{
					UpdateUndoMenuState();
					SetStatus(UiStrings.Get("Status_NothingToUndo"));
					return;
				}
				SaveOwnOrder();

				if (_playlistDatabase != null)
				{
					await _playlistDatabase.ReplaceAllMediaFilesAsync(restoredPlaylist, loadedPaths, hiddenRows).ConfigureAwait(true);
				}

				var visible = GetVisiblePlaylistSnapshot();
				var selectedSet = entry.SelectedFilePaths.Count > 0
					? new HashSet<string>(entry.SelectedFilePaths, StringComparer.OrdinalIgnoreCase)
					: null;
				await RefreshPlaylistViewAsync(
					visible,
					clearFirst: true,
					selectedPathsToRestore: selectedSet,
					focusedPathToRestore: entry.FocusedFilePath).ConfigureAwait(true);

				if (_playlistDatabase != null && !string.IsNullOrWhiteSpace(_activeMediaFilePath))
				{
					await RefreshActiveBookmarksAsync(_activeMediaFilePath).ConfigureAwait(true);
				}

				if (_playlistView != null && !_playlistView.IsDisposed && _playlistView.View == View.LargeIcon)
				{
					ScheduleThumbnailUpdate();
				}

				UpdateUndoMenuState();
				var statusMessage = entry.Kind == PlaylistUndoKind.ClearPlaylist
					? (entry.AffectedCount == 1
						? UiStrings.Get("Status_UndidPlaylistClearOne")
						: UiStrings.Format("Status_UndidPlaylistClear", entry.AffectedCount))
					: (entry.AffectedCount == 1
						? UiStrings.Get("Status_UndidPlaylistRemoveOne")
						: UiStrings.Format("Status_UndidPlaylistRemove", entry.AffectedCount));
				SetStatus(statusMessage);
				UiHelpers.SafeInvoke(this, () =>
				{
					if (_playlistView != null && !_playlistView.IsDisposed && _playlistView.IsHandleCreated)
					{
						_playlistView.AccessibilityObject.RaiseAutomationNotification(
							AutomationNotificationKind.ActionCompleted,
							AutomationNotificationProcessing.MostRecent,
							statusMessage);
					}
				}, "AnnouncePlaylistUndo");
			}
			finally
			{
				_playlistEditGate.Release();
				CheckWatchedFolders();
			}
		}

		private async Task RedoPlaylistEditAsync()
		{
			await _playlistEditGate.WaitAsync().ConfigureAwait(true);
			try
			{
				if (await TryMarkAgainAsync().ConfigureAwait(true) || await TrySwapOrderAsync(isRedo: true).ConfigureAwait(true)) return;
				var preRedoSelectedPaths = new List<string>();
				string? preRedoFocusedPath = null;
				if (_playlistView != null && !_playlistView.IsDisposed)
				{
					await UiHelpers.RunOnUiThreadAsync(this, () =>
					{
						if (_playlistView == null || _playlistView.IsDisposed) return;
						foreach (var v in _playlistView.GetSelectedFiles()) preRedoSelectedPaths.Add(v.FilePath);
						preRedoFocusedPath = _playlistView.GetFocusedFile()?.FilePath;
					}, "CaptureSelectionBeforeRedo").ConfigureAwait(true);
				}

				PlaylistUndoEntry? entry;
				PlaylistUndoEntry? undo = null;
				List<VideoFileInfo>? restoredPlaylist = null;
				bool queueChanged = false;
				List<string>? loadedPaths = null;
				lock (_stateLock)
				{
					if (!_playlistUndoHistory.TryPopRedo(out entry) || entry == null)
					{
						entry = null;
					}
					else
					{
						var preRedoSnapshot = _playlist.ToList();
						var preRedoPlayingPath = _currentIndex >= 0 && _currentIndex < _playlist.Count
							? _playlist[_currentIndex].FilePath
							: null;
						undo = new PlaylistUndoEntry(
							entry.Kind,
							preRedoSnapshot,
							preRedoSelectedPaths,
							preRedoFocusedPath,
							preRedoPlayingPath,
							entry.AffectedCount) { OwnOrder = _ownOrder };
						_ownOrder = entry.OwnOrder;
						_playlistUndoHistory.PushUndoFromRedo(undo);

						Interlocked.Increment(ref _playlistGeneration);
						var currentByPath = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
						foreach (var existing in _playlist)
						{
							currentByPath[existing.FilePath] = existing;
						}
						restoredPlaylist = new List<VideoFileInfo>(entry.PlaylistSnapshot.Count);
						foreach (var snapFile in entry.PlaylistSnapshot)
						{
							restoredPlaylist.Add(currentByPath.TryGetValue(snapFile.FilePath, out var currentFile) ? currentFile : snapFile);
						}

						_playlist.Clear();
						_playlist.AddRange(restoredPlaylist);
						RebuildPlaylistPathIndexLocked();
						if (FollowRestoredOwnOrderLocked()) restoredPlaylist = _playlist.ToList();
						if (entry.Kind == PlaylistUndoKind.ClearPlaylist)
						{
							queueChanged = _playNextQueue.Clear() > 0;
						}
						else
						{
							var removed = new HashSet<string>(preRedoSnapshot.Select(f => f.FilePath), StringComparer.OrdinalIgnoreCase);
							removed.ExceptWith(_playlistPathIndex.Keys);
							queueChanged = _playNextQueue.RemoveAll(removed) > 0;
						}
						// A clearing takes every saved entry away, a removal only entries that were in the list.
						loadedPaths = entry.Kind == PlaylistUndoKind.ClearPlaylist ? null : preRedoSnapshot.Select(f => f.FilePath).ToList();
						if (!string.IsNullOrWhiteSpace(_activeMediaFilePath) &&
							TryGetPlaylistIndexLocked(_activeMediaFilePath, out var activeIdx))
						{
							_currentIndex = activeIdx;
						}
						else if (!string.IsNullOrWhiteSpace(entry.CurrentPlayingFilePath) &&
							_playbackBackend?.IsActive == true &&
							TryGetPlaylistIndexLocked(entry.CurrentPlayingFilePath, out var curIdx))
						{
							_currentIndex = curIdx;
						}
						else
						{
							_currentIndex = -1;
						}

						if (_shuffleMode == ShuffleMode.All)
							BuildShuffledPlaylistLocked();
					}
				}
				if (queueChanged) RequestSaveUserSettings();

				if (entry == null || restoredPlaylist == null)
				{
					UpdateUndoMenuState();
					SetStatus(UiStrings.Get("Status_NothingToRedo"));
					return;
				}
				SaveOwnOrder();

				if (entry.Kind == PlaylistUndoKind.ClearPlaylist && restoredPlaylist.Count == 0)
				{
					lock (_pendingPlaylistAddsLock)
					{
						_pendingPlaylistAdds.Clear();
					}
					_backgroundWork.Cancel(BackgroundWorkKind.MediaScan);
					_backgroundWork.Cancel(BackgroundWorkKind.ThumbnailGeneration);
					_backgroundWork.Cancel(BackgroundWorkKind.FaceScan);
					await _backgroundWork.WaitForKindIdleAsync(BackgroundWorkKind.MediaScan, TimeSpan.FromSeconds(10)).ConfigureAwait(true);
					await _backgroundWork.WaitForKindIdleAsync(BackgroundWorkKind.FaceScan, TimeSpan.FromSeconds(10)).ConfigureAwait(true);
					await RunPlaybackActionAsync(async () => await StopAndDisposeCurrentMediaAsync()).ConfigureAwait(true);
				}
				else
				{
					_backgroundWork.Cancel(BackgroundWorkKind.FaceScan);
					await _backgroundWork.WaitForKindIdleAsync(BackgroundWorkKind.FaceScan, TimeSpan.FromSeconds(10)).ConfigureAwait(true);
				}

				if (_playlistDatabase != null)
				{
					if (undo != null && loadedPaths == null)
					{
						undo.HiddenRows = await _playlistDatabase.GetHiddenRowsAsync(undo.PlaylistSnapshot.Select(f => f.FilePath)).ConfigureAwait(true);
					}
					await _playlistDatabase.ReplaceAllMediaFilesAsync(restoredPlaylist, loadedPaths).ConfigureAwait(true);
				}

				var visible = GetVisiblePlaylistSnapshot();
				var selectedSet = entry.SelectedFilePaths.Count > 0
					? new HashSet<string>(entry.SelectedFilePaths, StringComparer.OrdinalIgnoreCase)
					: null;
				await RefreshPlaylistViewAsync(
					visible,
					clearFirst: true,
					selectedPathsToRestore: selectedSet,
					focusedPathToRestore: entry.FocusedFilePath).ConfigureAwait(true);

				if (_playlistDatabase != null && !string.IsNullOrWhiteSpace(_activeMediaFilePath))
				{
					await RefreshActiveBookmarksAsync(_activeMediaFilePath).ConfigureAwait(true);
				}

				if (_playlistView != null && !_playlistView.IsDisposed && _playlistView.View == View.LargeIcon)
				{
					ScheduleThumbnailUpdate();
				}

				UpdateUndoMenuState();
				var statusMessage = entry.Kind == PlaylistUndoKind.ClearPlaylist
					? (entry.AffectedCount == 1
						? UiStrings.Get("Status_RedidPlaylistClearOne")
						: UiStrings.Format("Status_RedidPlaylistClear", entry.AffectedCount))
					: (entry.AffectedCount == 1
						? UiStrings.Get("Status_RedidPlaylistRemoveOne")
						: UiStrings.Format("Status_RedidPlaylistRemove", entry.AffectedCount));
				SetStatus(statusMessage);
				UiHelpers.SafeInvoke(this, () =>
				{
					if (_playlistView != null && !_playlistView.IsDisposed && _playlistView.IsHandleCreated)
					{
						_playlistView.AccessibilityObject.RaiseAutomationNotification(
							AutomationNotificationKind.ActionCompleted,
							AutomationNotificationProcessing.MostRecent,
							statusMessage);
					}
				}, "AnnouncePlaylistRedo");
			}
			finally
			{
				_playlistEditGate.Release();
				CheckWatchedFolders();
			}
		}

		private void ShowRelinkMovedFolderDialog()
		{
			if (_playlistDatabase == null) return;
			List<string> playlistPaths;
			lock (_stateLock)
			{
				playlistPaths = _playlist.Select(v => v.FilePath).ToList();
			}
			using var dialog = new RelinkMovedFolderForm(
				_playlistDatabase,
				playlistPaths,
				_themeColors,
				(oldRoot, newRoot) => RelinkMovedFolderAsync(oldRoot, newRoot));
			dialog.Owner = this;
			dialog.ShowDialog(this);
		}

		// While it is set, a playback position is not saved: the row would get the old path back.
		private bool _isRelinkingPaths;

		internal async Task<FolderRelinkResult> RelinkMovedFolderAsync(string oldFolderRoot, string newFolderRoot)
		{
			var normOld = FolderRelinkPlanner.NormalizeFolderRoot(oldFolderRoot);
			var normNew = FolderRelinkPlanner.NormalizeFolderRoot(newFolderRoot);
			if (normOld == null || normNew == null || string.Equals(normOld, normNew, StringComparison.OrdinalIgnoreCase))
			{
				SetStatus(UiStrings.Get("Status_RelinkNoChanges"));
				return default;
			}

			await _playlistEditGate.WaitAsync().ConfigureAwait(true);
			try
			{
				Interlocked.Increment(ref _playlistGeneration);
				lock (_pendingPlaylistAddsLock)
				{
					_pendingPlaylistAdds.Clear();
				}
				_backgroundWork.Cancel(BackgroundWorkKind.MediaScan);
				_backgroundWork.Cancel(BackgroundWorkKind.ThumbnailGeneration);
				_backgroundWork.Cancel(BackgroundWorkKind.FaceScan);
				await _backgroundWork.WaitForKindIdleAsync(BackgroundWorkKind.MediaScan, TimeSpan.FromSeconds(10)).ConfigureAwait(true);
				await _backgroundWork.WaitForKindIdleAsync(BackgroundWorkKind.FaceScan, TimeSpan.FromSeconds(10)).ConfigureAwait(true);

				// The playlist comes first, so that its spelling of a path is the one that is kept.
				List<string> trackedPaths;
				lock (_stateLock)
				{
					trackedPaths = _playlist.Select(f => f.FilePath).ToList();
				}

				List<(string OldPath, string NewPath)> mappings;
				var result = default(FolderRelinkResult);
				var database = _playlistDatabase;
				_isRelinkingPaths = true;
				try
				{
					if (database != null)
					{
						trackedPaths.AddRange(await Task.Run(() => database.GetAllTrackedFilePathsAsync()).ConfigureAwait(true));
					}
					mappings = await Task.Run(() =>
						FolderRelinkPlanner.BuildRelinkMappings(trackedPaths, normOld, normNew)).ConfigureAwait(true);
					if (mappings.Count == 0)
					{
						SetStatus(UiStrings.Get("Status_RelinkNoChanges"));
						return default;
					}
					if (database != null)
					{
						result = await Task.Run(() => database.RelinkPathsAsync(mappings, normOld, normNew)).ConfigureAwait(true);
					}
				}
				catch (Exception ex)
				{
					// The transaction was rolled back, so the playlist in memory keeps the old paths too.
					Logger.Log(Logger.Level.Error, $"Relinking a moved folder failed: {ex.Message}");
					var failure = UiStrings.Get("Status_RelinkFailed");
					SetStatus(failure);
					AnnouncePlaylistAction(failure);
					return new FolderRelinkResult { Failed = true };
				}

				var pathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
				for (int i = 0; i < mappings.Count; i++)
				{
					pathMap[mappings[i].OldPath] = mappings[i].NewPath;
				}

				int inMemoryUpdated = 0;
				lock (_stateLock)
				{
					var currentPath = _currentIndex >= 0 && _currentIndex < _playlist.Count
						? _playlist[_currentIndex].FilePath
						: null;
					for (int i = 0; i < _playlist.Count; i++)
					{
						if (pathMap.TryGetValue(_playlist[i].FilePath, out var newPath))
						{
							_playlist[i] = _playlist[i].WithRelinkedPath(newPath);
							inMemoryUpdated++;
						}
					}
					// The file may already have been in the playlist at its new place: keep the first of the two.
					var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					_playlist.RemoveAll(f => !string.IsNullOrWhiteSpace(f.FilePath) && !kept.Add(f.FilePath));
					RelinkWatchEntriesLocked(pathMap);
					_ownOrder = _ownOrder.Relinked(pathMap);
					RebuildPlaylistPathIndexLocked();
					if (currentPath != null)
					{
						if (pathMap.TryGetValue(currentPath, out var newCurrentPath)) currentPath = newCurrentPath;
						_currentIndex = TryGetPlaylistIndexLocked(currentPath, out var newCurrentIndex) ? newCurrentIndex : -1;
					}
					if (_shuffleMode == ShuffleMode.All)
						BuildShuffledPlaylistLocked();
					_playNextQueue.RelinkPaths(pathMap);
					_playlistUndoHistory.Clear();
				}

				if (_lastScannedDirectory != null)
				{
					_lastScannedDirectory = FolderRelinkPlanner.RelinkFolder(_lastScannedDirectory, normOld, normNew);
				}
				if (!string.IsNullOrWhiteSpace(_snapshotDirectory))
				{
					_snapshotDirectory = FolderRelinkPlanner.RelinkFolder(_snapshotDirectory, normOld, normNew);
				}
				_extraSubtitleFolders = UserSettings.SanitizeExtraSubtitleFolders(
					_extraSubtitleFolders.Select(folder => FolderRelinkPlanner.RelinkFolder(folder, normOld, normNew)));
				RelinkWatchedFolders(normOld, normNew);
				RequestSaveUserSettings();

				string? activeRefreshPath = null;
				if (!string.IsNullOrWhiteSpace(_activeMediaFilePath) && pathMap.TryGetValue(_activeMediaFilePath, out var newActivePath))
				{
					_activeMediaFilePath = newActivePath;
					activeRefreshPath = newActivePath;
					MediaTrackPreference? Relink(MediaTrackPreference? pref) => pref == null ? null : pref with
					{
						FilePath = newActivePath,
						ExternalSubtitlePath = FolderRelinkPlanner.RelinkExternalSubtitle(pref.ExternalSubtitlePath, normOld, normNew)
					};
					_activeTrackPreference = Relink(_activeTrackPreference);
					_pendingTrackPref = Relink(_pendingTrackPref);
					for (int i = 0; i < _clipsToSave.Count; i++)
					{
						_clipsToSave[i] = _clipsToSave[i] with { Plan = _clipsToSave[i].Plan with { SourceFilePath = newActivePath } };
					}
				}

				await LoadWatchEntriesAsync().ConfigureAwait(true);
				await SaveOwnOrderAfterRelinkAsync().ConfigureAwait(true);
				await RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true).ConfigureAwait(true);
				if (activeRefreshPath != null && _playlistDatabase != null)
				{
					await RefreshActiveBookmarksAsync(activeRefreshPath).ConfigureAwait(true);
				}

				UpdateUndoMenuState();
				int entryCount = Math.Max(result.RelinkedMediaFiles, inMemoryUpdated);
				var message = UiStrings.Format(
					"Status_RelinkedFolder",
					entryCount,
					result.RelinkedBookmarks,
					result.RelinkedPlaybackPositions);
				SetStatus(message);
				AnnouncePlaylistAction(message);
				return result with { RelinkedMediaFiles = entryCount };
			}
			finally
			{
				_isRelinkingPaths = false;
				_playlistEditGate.Release();
			}
		}
	}
}
