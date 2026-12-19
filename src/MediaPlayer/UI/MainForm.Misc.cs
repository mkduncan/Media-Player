using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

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
						SetStatus($"Loaded playlist (stopped at {PlaylistFiles.MaxEntries:N0}-entry limit)");
					}
				}

				foreach (var dir in folderPaths)
				{
					await ScanDirectoryAsync(dir);
				}

				if (entries.Count == 0 && folderPaths.Count == 0 && missingPaths > 0)
				{
					SetStatus("Folder or file not found");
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
				MessageBox.Show(this, $"Couldn't add the files.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
					"Add Files", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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

		internal Task<int> ClearStoredPlaybackPositionsForTestsAsync() =>
			ClearStoredPlaybackPositionsCoreAsync();

		private async Task<int> ClearStoredPlaybackPositionsCoreAsync()
		{
			_lastKnownPositionMs = 0;
			_activeFileBookmarks.Clear();
			_seekBar?.SetBookmarkMarkers(null, 0);
			if (_playlistDatabase == null) return 0;
			int cleared = await _playlistDatabase.ClearAllPlaybackPositionsAsync().ConfigureAwait(true);
			await _playlistDatabase.ClearAllBookmarksAsync().ConfigureAwait(true);
			return cleared;
		}

		/// <summary>Tools > Clean Cache: remove missing entries, clear saved playback positions, or wipe all
		/// cached scan data and thumbnails.</summary>
		private async Task CleanupCacheAsync()
		{
			try
			{
				var usage = await GetCacheUsageAsync(_formCts.Token);
				var removeInvalid = new TaskDialogCommandLinkButton(
					"Remove invalid entries",
					"Forget files that no longer exist and trim thumbnails to the size cap. Everything still valid is kept.");
				var clearPositions = new TaskDialogCommandLinkButton(
					"Clear saved playback positions and bookmarks",
					"Forget saved resume positions and bookmarks for all videos.");
				var deleteAll = new TaskDialogCommandLinkButton(
					"Delete all cache data",
					"Erase every cached scan result, thumbnail, saved resume position, and bookmark. Your playlist and settings are kept.");
				var choice = TaskDialog.ShowDialog(this, new TaskDialogPage
				{
					Caption = "Clean Cache",
					Heading = "How do you want to clean the cache?",
					Text = $"Scan cache: {VideoFileInfo.FormatFileSize(usage.ScanBytes)}{Environment.NewLine}" +
						$"Thumbnails: {usage.Thumbnails:N0} ({VideoFileInfo.FormatFileSize(usage.ThumbnailBytes)})",
					Buttons = { removeInvalid, clearPositions, deleteAll, TaskDialogButton.Cancel },
					DefaultButton = removeInvalid,
					AllowCancel = true
				});

				if (choice == removeInvalid)
				{
					StartInvalidCacheCleanup();
				}
				else if (choice == clearPositions)
				{
					int cleared = await ClearStoredPlaybackPositionsCoreAsync();
					var summary = cleared == 1
						? "Cleared 1 saved playback position and all bookmarks."
						: $"Cleared {cleared:N0} saved playback positions and all bookmarks.";
					SetStatus(summary);
					MessageBox.Show(this, summary, "Clean Cache", MessageBoxButtons.OK, MessageBoxIcon.Information);
				}
				else if (choice == deleteAll && ConfirmDeleteAllCacheData(usage))
				{
					StartCacheWipe(usage);
				}
			}
			catch (OperationCanceledException)
			{
				// Closing.
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Clean cache failed: {ex.Message}");
				MessageBox.Show(this, $"Couldn't clean the cache.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
					"Clean Cache", MessageBoxButtons.OK, MessageBoxIcon.Error);
			}
		}

		private bool ConfirmDeleteAllCacheData(CacheUsage usage)
		{
			var delete = new TaskDialogButton("Delete all");
			var cancel = TaskDialogButton.Cancel;
			var result = TaskDialog.ShowDialog(this, new TaskDialogPage
			{
				Caption = "Clean Cache",
				Heading = "Delete all cache data?",
				Text = $"This permanently deletes {VideoFileInfo.FormatFileSize(usage.TotalBytes)} of cached scan results and " +
					"thumbnails for every drive. Folders will be fully rescanned and thumbnails rebuilt the next time " +
					$"they are needed.{Environment.NewLine}{Environment.NewLine}" +
					"Saved playback resume positions and bookmarks are also cleared; your playlist, settings and face-analysis models are kept.",
				Icon = TaskDialogIcon.Warning,
				Buttons = { delete, cancel },
				DefaultButton = cancel,
				AllowCancel = true
			});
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
					progress.Report(new BackgroundWorkProgress(i, drives.Count, $"Cleaning cache on {drive.Name}..."));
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
					? $"Removed {removed:N0} entries for missing files and {pruned:N0} thumbnails over the size cap."
					: $"Removed {removed:N0} entries for missing files.";
				UiHelpers.SafeInvoke(this, () =>
				{
					SetStatus(summary);
					MessageBox.Show(this, summary, "Clean Cache", MessageBoxButtons.OK, MessageBoxIcon.Information);
				}, "CleanupCacheComplete");
			});
		}

		private void StartCacheWipe(CacheUsage before)
		{
			_backgroundWork.Enqueue(BackgroundWorkKind.CacheCleanup, async (progress, ct) =>
			{
				progress.Report(new BackgroundWorkProgress(0, 2, "Deleting the scan cache..."));
				var failed = await PersistentDiskDatabase.DeleteAllCachesAsync(ct).ConfigureAwait(false);
				progress.Report(new BackgroundWorkProgress(1, 2, "Deleting thumbnails..."));
				if (_thumbnailCache != null)
				{
					failed += await _thumbnailCache.DeleteAllAsync(ct).ConfigureAwait(false);
				}
				if (_playlistDatabase != null)
				{
					await _playlistDatabase.ClearAllPlaybackPositionsAsync().ConfigureAwait(false);
					await _playlistDatabase.ClearAllBookmarksAsync().ConfigureAwait(false);
				}

				var after = await GetCacheUsageAsync(ct).ConfigureAwait(false);
				var freedBytes = Math.Max(0L, before.TotalBytes - after.TotalBytes);
				var summary = $"Deleted all cache data and freed {VideoFileInfo.FormatFileSize(freedBytes)}.";
				UiHelpers.SafeInvoke(this, () =>
				{
					SetStatus(summary);
					if (failed == 0)
					{
						MessageBox.Show(this, summary, "Clean Cache", MessageBoxButtons.OK, MessageBoxIcon.Information);
					}
					else
					{
						var files = failed == 1 ? "1 file was" : $"{failed:N0} files were";
						MessageBox.Show(this,
							$"{summary}{Environment.NewLine}{Environment.NewLine}{files} in use and could not be deleted. Run Clean Cache again to remove them.",
							"Clean Cache", MessageBoxButtons.OK, MessageBoxIcon.Warning);
					}
				}, "CacheWipeComplete");
			});
		}

		private async Task RescanLastDirectoryAsync()
		{
			if (string.IsNullOrWhiteSpace(_lastScannedDirectory) || !Directory.Exists(_lastScannedDirectory))
			{
				SetStatus("No previous directory to rescan");
				return;
			}
			SetStatus($"Rescanning {_lastScannedDirectory}...");
			await ScanDirectoryAsync(_lastScannedDirectory);
		}

		private async Task ShowCacheStatisticsAsync()
		{
			try
			{
				var message = new StringBuilder();
				message.AppendLine("Persistent Disk Cache Statistics");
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
						message.AppendLine($"Drive {drive.Name}");
						message.AppendLine($"  Total Files: {stats.totalFiles:N0}");
						message.AppendLine($"  Valid Files: {stats.validFiles:N0}");
						message.AppendLine($"  Cached Directories: {stats.directories:N0}");
						message.AppendLine($"  Total Size: {VideoFileInfo.FormatFileSize(stats.totalSize)}");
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
				message.AppendLine("Total Across All Drives");
				message.AppendLine($"  Files: {totalFiles:N0} ({totalValidFiles:N0} valid)");
				message.AppendLine($"  Directories: {totalDirectories:N0}");
				message.AppendLine($"  Size: {VideoFileInfo.FormatFileSize(totalSize)}");
				if (_thumbnailCache != null)
				{
					var (thumbCount, thumbBytes) = await _thumbnailCache.GetDiskUsageAsync();
					message.AppendLine();
					message.AppendLine("Thumbnail Disk Cache");
					message.AppendLine($"  Folder: {_thumbnailCache.CacheDirectory}");
					message.AppendLine($"  Thumbnails: {thumbCount:N0}");
					message.AppendLine($"  Size: {VideoFileInfo.FormatFileSize(thumbBytes)} (cap {Constants.MaxThumbnailDiskCacheMegabytes} MB)");
				}
				MessageBox.Show(message.ToString(), "Cache Statistics", MessageBoxButtons.OK, MessageBoxIcon.Information);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Cache stats failed: {ex.Message}");
				MessageBox.Show($"Error retrieving cache statistics: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
				MessageBox.Show($"Error opening database viewer: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
