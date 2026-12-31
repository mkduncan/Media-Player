using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private void MainForm_DragEnter(object? sender, DragEventArgs e)
		{
			if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
				e.Effect = DragDropEffects.Copy;
			else
				e.Effect = DragDropEffects.None;
		}

		private async Task MainForm_DragDropAsync(DragEventArgs e)
		{
			if (e.Data?.GetData(DataFormats.FileDrop) is not string[] items || items.Length == 0) return;
			await AddPathsAsync(items);
		}

		/// <summary>Adds dropped or forwarded paths: folders are scanned recursively through
		/// <see cref="BackgroundWorkCoordinator"/>, playlist files are expanded (reporting <see cref="PlaylistFiles.MaxEntries"/>
		/// truncation), and media files are added directly.</summary>
		internal async Task AddPathsAsync(IReadOnlyList<string> items)
		{
			try
			{
				var entries = new List<PlaylistEntry>();
				var folderPaths = new List<string>();
				var missingPaths = 0;
				var truncatedPlaylists = 0;
				foreach (var item in items)
				{
					if (Directory.Exists(item))
					{
						// App1-A5 / D-18: Route drag-drop and Explorer folder walks through ScanDirectoryAsync
						// so enumeration runs through BackgroundWorkCoordinator, is cancellable, and queues behind active scans.
						folderPaths.Add(item);
					}
					else if (File.Exists(item) && PlaylistFiles.IsSupportedExtension(item))
					{
						var loaded = await Task.Run(() => PlaylistFiles.LoadWithReport(item));
						if (loaded.Truncated) truncatedPlaylists++;
						entries.AddRange(loaded.Entries);
					}
					else if (File.Exists(item))
					{
						entries.Add(new PlaylistEntry { FilePath = item });
					}
					else
					{
						missingPaths++;
					}
				}

				if (entries.Count > 0)
				{
					await ImportPlaylistBookmarksAsync(entries);
					await ProcessPlaylistEntriesAsync(entries, replace: false);
					if (truncatedPlaylists > 0)
					{
						SetStatus(UiStrings.Format("Status_LoadedPlaylistTruncated", PlaylistFiles.MaxEntries));
					}
				}

				foreach (var dir in folderPaths)
				{
					await ScanDirectoryAsync(dir);
				}

				if (entries.Count == 0 && folderPaths.Count == 0 && missingPaths > 0)
				{
					SetStatus(UiStrings.Get("Status_FolderOrFileNotFound"));
				}
			}
			catch (OperationCanceledException)
			{
				// Closing.
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
				or InvalidDataException or System.Xml.XmlException or Newtonsoft.Json.JsonException)
			{
				Logger.Log(Logger.Level.Warning, $"Adding files failed: {ex.Message}");
				var detail = PlaylistFiles.TryGetLocalizedUserMessage(ex, out var localizedDetail)
					? localizedDetail
					: UiStrings.Get("Common_DetailsWrittenToLog");
				MessageBox.Show(this, UiStrings.Format("Dialog_AddFilesFailed", Environment.NewLine, detail),
					UiStrings.Get("Dialog_AddFilesTitle"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		private readonly List<string> _pendingExternalPaths = new();

		/// <summary>Called on a worker thread when a second launch forwards its command line here.</summary>
		internal void OpenFromAnotherInstance(IReadOnlyList<string> paths)
		{
			UiHelpers.SafeInvoke(this, () =>
			{
				if (WindowState == FormWindowState.Minimized)
				{
					ShowWindow(Handle, SwRestore);
				}
				Activate();
				_pendingExternalPaths.AddRange(paths);
				if (IsReady)
				{
					OpenPendingExternalPaths();
				}
			}, "OpenFromAnotherInstance");
		}

		private void OpenPendingExternalPaths()
		{
			if (_pendingExternalPaths.Count == 0) return;
			var paths = _pendingExternalPaths.ToArray();
			_pendingExternalPaths.Clear();
			_ = AddPathsAsync(paths);
		}

		private const int SwRestore = 9;

		[System.Runtime.InteropServices.DllImport("user32.dll")]
		[return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
		private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

		private readonly record struct CacheUsage(long ScanBytes, int Thumbnails, long ThumbnailBytes)
		{
			public long TotalBytes => ScanBytes + ThumbnailBytes;
		}

		private async Task<CacheUsage> GetCacheUsageAsync(CancellationToken cancellationToken)
		{
			var scanBytes = await Task.Run(PersistentDiskDatabase.GetStorageBytes, cancellationToken).ConfigureAwait(false);
			var (thumbnails, thumbnailBytes) = _thumbnailCache != null
				? await _thumbnailCache.GetDiskUsageAsync(cancellationToken).ConfigureAwait(false)
				: (0, 0L);
			return new CacheUsage(scanBytes, thumbnails, thumbnailBytes);
		}

		internal async Task<(long ScanBytes, int Thumbnails, long ThumbnailBytes, long TotalBytes)> GetCacheUsageForTestsAsync(CancellationToken ct = default)
		{
			var usage = await GetCacheUsageAsync(ct).ConfigureAwait(false);
			return (usage.ScanBytes, usage.Thumbnails, usage.ThumbnailBytes, usage.TotalBytes);
		}

		internal Task RescanLastDirectoryForTestsAsync() => RescanLastDirectoryAsync();
		internal void SetLastScannedDirectoryForTests(string? dir) => _lastScannedDirectory = dir;
		internal void SetScanningEnabledForTests(bool enabled) => SetScanningEnabled(enabled);

		internal Task<int> ClearStoredPlaybackPositionsForTestsAsync(bool clearTrackPreferences = true) =>
			ClearStoredPlaybackPositionsCoreAsync(clearTrackPreferences);

		private async Task<int> ClearStoredPlaybackPositionsCoreAsync(bool clearTrackPreferences = true)
		{
			_lastKnownPositionMs = 0;
			_activeFileBookmarks.Clear();
			_seekBar?.SetBookmarkMarkers(null, 0);
			if (clearTrackPreferences)
			{
				_activeTrackPreference = null;
				_hasActiveTrackPreferenceChanges = false;
				ClearPendingTrackPreferences();
			}
			if (_playlistDatabase == null) return 0;
			int cleared = await _playlistDatabase.ClearAllPlaybackPositionsAsync().ConfigureAwait(true);
			_markedWhilePlayingPath = null;
			await ReloadWatchEntriesAsync().ConfigureAwait(true);
			await _playlistDatabase.ClearAllBookmarksAsync().ConfigureAwait(true);
			if (clearTrackPreferences)
			{
				await _playlistDatabase.ClearAllTrackPreferencesAsync().ConfigureAwait(true);
			}
			return cleared;
		}

		internal TaskDialogPage BuildCleanCacheDialogPageForTests(long scanBytes, int thumbnails, long thumbnailBytes) =>
			BuildCleanCacheDialogPage(new CacheUsage(scanBytes, thumbnails, thumbnailBytes)).Page;

		internal TaskDialogPage BuildConfirmDeleteAllDialogPageForTests(long totalBytes, bool keepRememberedTracks) =>
			BuildConfirmDeleteAllDialogPage(new CacheUsage(totalBytes, 0, 0), keepRememberedTracks).Page;

		private static (
			TaskDialogPage Page,
			TaskDialogCommandLinkButton RemoveInvalid,
			TaskDialogCommandLinkButton ClearPositions,
			TaskDialogCommandLinkButton DeleteAll,
			TaskDialogVerificationCheckBox KeepTracks) BuildCleanCacheDialogPage(CacheUsage usage)
		{
			var removeInvalid = new TaskDialogCommandLinkButton(
				UiStrings.Get("Cache_RemoveInvalidTitle"),
				UiStrings.Get("Cache_RemoveInvalidDesc"));
			var clearPositions = new TaskDialogCommandLinkButton(
				UiStrings.Get("Cache_ClearPositionsTitle"),
				UiStrings.Get("Cache_ClearPositionsDesc"));
			var deleteAll = new TaskDialogCommandLinkButton(
				UiStrings.Get("Cache_DeleteAllTitle"),
				UiStrings.Get("Cache_DeleteAllDesc"));
			var keepTracks = new TaskDialogVerificationCheckBox(
				UiStrings.Get("Cache_KeepRememberedTracks"),
				isChecked: false);
			var page = new TaskDialogPage
			{
				Caption = UiStrings.Get("Cache_Title"),
				Heading = UiStrings.Get("Cache_Heading"),
				Text = UiStrings.Format("Cache_UsageText", VideoFileInfo.FormatFileSize(usage.ScanBytes), Environment.NewLine, usage.Thumbnails, VideoFileInfo.FormatFileSize(usage.ThumbnailBytes)),
				Buttons = { removeInvalid, clearPositions, deleteAll, TaskDialogButton.Cancel },
				DefaultButton = removeInvalid,
				Verification = keepTracks,
				AllowCancel = true
			};
			return (page, removeInvalid, clearPositions, deleteAll, keepTracks);
		}

		private static (
			TaskDialogPage Page,
			TaskDialogButton DeleteButton,
			TaskDialogVerificationCheckBox KeepTracks) BuildConfirmDeleteAllDialogPage(CacheUsage usage, bool keepRememberedTracks)
		{
			var delete = new TaskDialogButton(UiStrings.Get("Cache_DeleteAllButton"));
			var cancel = TaskDialogButton.Cancel;
			var keepTracks = new TaskDialogVerificationCheckBox(
				UiStrings.Get("Cache_KeepRememberedTracks"),
				isChecked: keepRememberedTracks);
			var page = new TaskDialogPage
			{
				Caption = UiStrings.Get("Cache_Title"),
				Heading = UiStrings.Get("Cache_ConfirmDeleteHeading"),
				Text = UiStrings.Format("Cache_ConfirmDeleteText", VideoFileInfo.FormatFileSize(usage.TotalBytes), Environment.NewLine),
				Icon = TaskDialogIcon.Warning,
				Buttons = { delete, cancel },
				DefaultButton = cancel,
				Verification = keepTracks,
				AllowCancel = true
			};
			return (page, delete, keepTracks);
		}

		/// <summary>Tools > Clean Cache: remove missing entries, clear saved playback positions, or wipe all
		/// cached scan data and thumbnails.</summary>
		private async Task CleanupCacheAsync()
		{
			try
			{
				var usage = await GetCacheUsageAsync(_formCts.Token);
				var (page, removeInvalid, clearPositions, deleteAll, keepTracks) = BuildCleanCacheDialogPage(usage);
				var choice = TaskDialog.ShowDialog(this, page);

				if (choice == removeInvalid)
				{
					StartInvalidCacheCleanup();
				}
				else if (choice == clearPositions)
				{
					bool clearTrackPreferences = !keepTracks.Checked;
					int cleared = await ClearStoredPlaybackPositionsCoreAsync(clearTrackPreferences);
					var summary = clearTrackPreferences
						? (cleared == 1 ? UiStrings.Get("Cache_ClearedOne") : UiStrings.Format("Cache_ClearedMany", cleared))
						: (cleared == 1 ? UiStrings.Get("Cache_ClearedOneKeepingTracks") : UiStrings.Format("Cache_ClearedManyKeepingTracks", cleared));
					SetStatus(summary);
					MessageBox.Show(this, summary, UiStrings.Get("Cache_Title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
				}
				else if (choice == deleteAll && ConfirmDeleteAllCacheData(usage, keepTracks.Checked, out bool clearTrackPreferences))
				{
					StartCacheWipe(usage, clearTrackPreferences);
				}
			}
			catch (OperationCanceledException)
			{
				// Closing.
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Clean cache failed: {ex.Message}");
				MessageBox.Show(this, UiStrings.Format("Cache_CleanError", Environment.NewLine),
					UiStrings.Get("Cache_Title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
		}

		private bool ConfirmDeleteAllCacheData(CacheUsage usage, bool initialKeepRememberedTracks, out bool clearTrackPreferences)
		{
			var (page, delete, keepTracks) = BuildConfirmDeleteAllDialogPage(usage, initialKeepRememberedTracks);
			var result = TaskDialog.ShowDialog(this, page);
			clearTrackPreferences = !keepTracks.Checked;
			return result == delete;
		}

		private void StartInvalidCacheCleanup()
		{
			var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).ToList();
			_backgroundWork.Enqueue(BackgroundWorkKind.CacheCleanup, async (progress, ct) =>
			{
				var removed = 0;
				for (int i = 0; i < drives.Count; i++)
				{
					ct.ThrowIfCancellationRequested();
					var drive = drives[i];
					progress.Report(new BackgroundWorkProgress(i, drives.Count, UiStrings.Format("Progress_CleaningCacheOnDrive", drive.Name)));
					try
					{
						var diskDb = PersistentDiskDatabase.GetForDisk(drive.RootDirectory.FullName);
						removed += await diskDb.CleanupInvalidEntriesAsync().ConfigureAwait(false);
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Warning, $"Cache cleanup error: {ex.Message}");
					}
				}

				var pruned = _thumbnailCache != null ? await _thumbnailCache.PruneDiskCacheAsync(ct).ConfigureAwait(false) : 0;
				var summary = pruned > 0
					? UiStrings.Format("Cache_RemovedWithPruned", removed, pruned)
					: UiStrings.Format("Cache_RemovedOnly", removed);
				UiHelpers.SafeInvoke(this, () =>
				{
					SetStatus(summary);
					MessageBox.Show(this, summary, UiStrings.Get("Cache_Title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
				}, "CleanupCacheComplete");
			});
		}

		internal async Task<int> WipeCacheDataForTestsAsync(bool clearTrackPreferences = true)
		{
			var failed = await WipeCacheDataCoreAsync(clearTrackPreferences, progress: null, CancellationToken.None).ConfigureAwait(true);
			if (clearTrackPreferences)
			{
				_activeTrackPreference = null;
				_hasActiveTrackPreferenceChanges = false;
				ClearPendingTrackPreferences();
			}
			return failed;
		}

		private async Task<int> WipeCacheDataCoreAsync(bool clearTrackPreferences, IProgress<BackgroundWorkProgress>? progress, CancellationToken ct)
		{
			progress?.Report(new BackgroundWorkProgress(0, 2, UiStrings.Get("Progress_DeletingScanCache")));
			var failed = await PersistentDiskDatabase.DeleteAllCachesAsync(ct).ConfigureAwait(false);
			progress?.Report(new BackgroundWorkProgress(1, 2, UiStrings.Get("Progress_DeletingThumbnails")));
			if (_thumbnailCache != null)
			{
				failed += await _thumbnailCache.DeleteAllAsync(ct).ConfigureAwait(false);
			}
			if (_playlistDatabase != null)
			{
				await _playlistDatabase.ClearAllPlaybackPositionsAsync().ConfigureAwait(false);
				_markedWhilePlayingPath = null;
				await ReloadWatchEntriesAsync().ConfigureAwait(false);
				await _playlistDatabase.ClearAllBookmarksAsync().ConfigureAwait(false);
				if (clearTrackPreferences)
				{
					await _playlistDatabase.ClearAllTrackPreferencesAsync().ConfigureAwait(false);
				}
			}
			return failed;
		}

		private void StartCacheWipe(CacheUsage before, bool clearTrackPreferences)
		{
			_backgroundWork.Enqueue(BackgroundWorkKind.CacheCleanup, async (progress, ct) =>
			{
				var failed = await WipeCacheDataCoreAsync(clearTrackPreferences, progress, ct).ConfigureAwait(false);

				var after = await GetCacheUsageAsync(ct).ConfigureAwait(false);
				var freedBytes = Math.Max(0L, before.TotalBytes - after.TotalBytes);
				var summary = UiStrings.Format("Cache_DeletedAll", VideoFileInfo.FormatFileSize(freedBytes));
				UiHelpers.SafeInvoke(this, () =>
				{
					if (clearTrackPreferences)
					{
						_activeTrackPreference = null;
						_hasActiveTrackPreferenceChanges = false;
						ClearPendingTrackPreferences();
					}
					SetStatus(summary);
					if (failed == 0)
					{
						MessageBox.Show(this, summary, UiStrings.Get("Cache_Title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
					}
					else
					{
						var files = failed == 1 ? UiStrings.Get("Cache_OneFileWas") : UiStrings.Format("Cache_ManyFilesWere", failed);
						MessageBox.Show(this,
							UiStrings.Format("Cache_FilesInUse", summary, Environment.NewLine, files),
							UiStrings.Get("Cache_Title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
					}
				}, "CacheWipeComplete");
			});
		}

		private async Task RescanLastDirectoryAsync()
		{
			if (string.IsNullOrWhiteSpace(_lastScannedDirectory) || !Directory.Exists(_lastScannedDirectory))
			{
				SetStatus(UiStrings.Get("Status_NoPrevDirRescan"));
				return;
			}
			SetStatus(UiStrings.Format("Status_Rescanning", _lastScannedDirectory));
			await ScanDirectoryAsync(_lastScannedDirectory);
		}

		private async Task ShowCacheStatisticsAsync()
		{
			try
			{
				var message = new StringBuilder();
				message.AppendLine(UiStrings.Get("Cache_StatsHeader"));
				message.AppendLine(new string('=', 60));
				message.AppendLine();
				var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady);
				int totalFiles = 0;
				int totalValidFiles = 0;
				int totalDirectories = 0;
				long totalSize = 0;
				foreach (var drive in drives)
				{
					try
					{
						var diskDb = PersistentDiskDatabase.GetForDisk(drive.RootDirectory.FullName);
						var stats = await diskDb.GetCacheStatsAsync();
						message.AppendLine(UiStrings.Format("Cache_StatsDrive", drive.Name));
						message.AppendLine(UiStrings.Format("Cache_StatsTotalFiles", stats.totalFiles));
						message.AppendLine(UiStrings.Format("Cache_StatsValidFiles", stats.validFiles));
						message.AppendLine(UiStrings.Format("Cache_StatsCachedDirs", stats.directories));
						message.AppendLine(UiStrings.Format("Cache_StatsTotalSize", VideoFileInfo.FormatFileSize(stats.totalSize)));
						message.AppendLine();
						totalFiles += stats.totalFiles;
						totalValidFiles += stats.validFiles;
						totalDirectories += stats.directories;
						totalSize += stats.totalSize;
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Warning, $"Error reading cache stats: {ex.Message}");
					}
				}
				message.AppendLine(UiStrings.Get("Cache_StatsTotalHeader"));
				message.AppendLine(UiStrings.Format("Cache_StatsFilesSummary", totalFiles, totalValidFiles));
				message.AppendLine(UiStrings.Format("Cache_StatsDirs", totalDirectories));
				message.AppendLine(UiStrings.Format("Cache_StatsSize", VideoFileInfo.FormatFileSize(totalSize)));
				if (_thumbnailCache != null)
				{
					var (thumbCount, thumbBytes) = await _thumbnailCache.GetDiskUsageAsync();
					message.AppendLine();
					message.AppendLine(UiStrings.Get("Cache_StatsThumbHeader"));
					message.AppendLine(UiStrings.Format("Cache_StatsThumbFolder", _thumbnailCache.CacheDirectory));
					message.AppendLine(UiStrings.Format("Cache_StatsThumbCount", thumbCount));
					message.AppendLine(UiStrings.Format("Cache_StatsThumbSize", VideoFileInfo.FormatFileSize(thumbBytes), Constants.MaxThumbnailDiskCacheMegabytes));
				}
				MessageBox.Show(message.ToString(), UiStrings.Get("Cache_StatsTitle"), MessageBoxButtons.OK, MessageBoxIcon.Information);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Cache stats failed: {ex.Message}");
				MessageBox.Show(UiStrings.Get("Cache_StatsError"), UiStrings.Get("Common_Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
		}

		private void ShowDatabaseViewer()
		{
			try
			{
				var viewer = new DatabaseViewerForm(_themeColors);
				viewer.Show(this);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Database viewer failed: {ex.Message}");
				MessageBox.Show(UiStrings.Get("Cache_DbViewerError"), UiStrings.Get("Common_Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
		}

		private void SetScanningEnabled(bool enabled)
		{
			UiHelpers.SafeInvoke(this, () =>
			{
				_openFileMenuItem.Enabled = enabled;
				_openDirMenuItem.Enabled = enabled;
				_loadPlaylistMenuItem.Enabled = enabled;
				_savePlaylistMenuItem.Enabled = enabled;
				_rescanMenuItem.Enabled = enabled;
				_scanPlaylistFacesMenuItem.Enabled = enabled;
				_rescanPlaylistFacesMenuItem.Enabled = enabled;
			}, "SetScanningEnabled");
		}

		private string? FindVlcPath() =>
			FindVlcPathForTests(Environment.GetEnvironmentVariable("VLC_LIB_PATH"), null, includeSystemProgramFiles: true);

		internal static string? FindVlcPathForTests(string? vlcLibPathOverride, string? baseDirOverride = null, bool includeSystemProgramFiles = false)
		{
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var candidate in EnumerateVlcCandidatePaths(vlcLibPathOverride, baseDirOverride, includeSystemProgramFiles))
			{
				var normalized = NormalizeCandidatePath(candidate);
				if (string.IsNullOrWhiteSpace(normalized) || !seen.Add(normalized))
				{
					continue;
				}

				if (Directory.Exists(normalized) && ContainsLibVlcBinary(normalized))
				{
					return normalized;
				}
			}

			return null;
		}

		internal static string? NormalizeCandidatePathForTests(string raw) => NormalizeCandidatePath(raw);
		internal static bool ContainsLibVlcBinaryForTests(string path) => ContainsLibVlcBinary(path);

		private static IEnumerable<string> EnumerateVlcCandidatePaths(
			string? vlcLibPathOverride = null,
			string? baseDirOverride = null,
			bool includeSystemProgramFiles = true)
		{
			if (!string.IsNullOrWhiteSpace(vlcLibPathOverride))
			{
				foreach (var entry in vlcLibPathOverride.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
				{
					yield return entry.Trim();
				}
			}

			var baseDir = string.IsNullOrWhiteSpace(baseDirOverride) ? AppContext.BaseDirectory : baseDirOverride;
			yield return baseDir;
			yield return Path.Combine(baseDir, "libvlc");
			yield return Path.Combine(baseDir, "x64");
			yield return Path.Combine(baseDir, "win-x64");
			yield return Path.Combine(baseDir, "runtimes", "win-x64", "native");
			yield return Path.Combine(baseDir, "runtimes", "win-x64", "native", "libvlc");
			yield return Path.Combine(baseDir, "libvlc", "win-x64");

			if (includeSystemProgramFiles)
			{
				var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
				var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
				if (!string.IsNullOrWhiteSpace(programFiles))
				{
					yield return Path.Combine(programFiles, "VideoLAN", "VLC");
				}
				if (!string.IsNullOrWhiteSpace(programFilesX86))
				{
					yield return Path.Combine(programFilesX86, "VideoLAN", "VLC");
				}
			}

			var runtimesDir = Path.Combine(baseDir, "runtimes");
			if (Directory.Exists(runtimesDir))
			{
				foreach (var dir in SafeEnumerateDirectories(runtimesDir))
				{
					yield return Path.Combine(dir, "native");
					yield return Path.Combine(dir, "native", "libvlc");
				}
			}
		}

		private static IEnumerable<string> SafeEnumerateDirectories(string root)
		{
			try
			{
				return Directory.EnumerateDirectories(root);
			}
			catch
			{
				return Array.Empty<string>();
			}
		}

		private static string? NormalizeCandidatePath(string raw)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				return null;
			}

			var expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
			if (File.Exists(expanded))
			{
				return Path.GetDirectoryName(expanded);
			}

			return expanded;
		}

		private static bool ContainsLibVlcBinary(string path)
		{
			var binaryPath = Path.Combine(path, "libvlc.dll");
			return File.Exists(binaryPath);
		}
	}
}
