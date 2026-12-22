using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private System.Windows.Forms.Timer? _thumbnailVisibleReloadTimer;
		private CancellationTokenSource? _thumbnailVisibleReloadCts;

		/// <summary>Optional test seam overriding which playlist paths are treated as currently visible in Thumbnails view.</summary>
		[System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
		internal Func<IReadOnlyList<string>>? VisibleThumbnailPathsOverrideForTests { get; set; }

		internal void SetThumbnailCacheForTests(ThumbnailCache cache) => _thumbnailCache = cache;

		internal Task ReloadVisibleThumbnailsForTestsAsync(CancellationToken ct = default) =>
			ReloadVisibleThumbnailsAsync(ct);

		internal string? GetThumbnailImageKeyForTests(string filePath) =>
			_filePathToListViewItem.TryGetValue(filePath, out var item) ? item.ImageKey : null;
		internal List<string> GetVisibleThumbnailPathsForTests() => GetVisibleThumbnailPaths();
		internal void ApplyPlaceholderToAllThumbnailItemsForTests() => ApplyPlaceholderToAllThumbnailItems();
		internal void AddThumbnailToLruCacheForTests(string key, Image image, HashSet<string>? protectedVisiblePaths = null) =>
			AddThumbnailToLruCache(key, image, protectedVisiblePaths);
		internal void ClearThumbnailCacheForTests() => ClearThumbnailCache();
		internal int LoadedThumbnailCountForTests { get { lock (_thumbnailLock) return _loadedThumbnails.Count; } }
		internal void SetPlaylistViewModeForTests(PlaylistViewMode mode) => SetPlaylistViewMode(mode);
		internal static Bitmap? LoadThumbnailBitmapForTests(string path) => LoadThumbnailBitmap(path);
		internal void ScheduleThumbnailUpdateForTests() => ScheduleThumbnailUpdate();
		internal Task RunThumbnailGenerationForTestsAsync(IProgress<BackgroundWorkProgress> progress, CancellationToken ct) => RunThumbnailGenerationAsync(progress, ct);
		internal void RefreshDefaultThumbnailForTests() => RefreshDefaultThumbnail();

		internal void SetPlaylistViewItemsForThumbnailTests(IReadOnlyList<VideoFileInfo> files)
		{
			lock (_stateLock)
			{
				_playlist.Clear();
				_playlist.AddRange(files);
				RebuildPlaylistPathIndexLocked();
			}
			_playlistViewMode = PlaylistViewMode.Thumbnails;
			_playlistView.View = View.LargeIcon;
			_playlistView.BeginUpdate();
			try
			{
				_playlistView.Items.Clear();
				_filePathToListViewItem.Clear();
				EnsureDefaultThumbnail();
				foreach (var file in files)
				{
					var item = new ListViewItem(file.Filename) { Tag = file, ImageKey = "default" };
					_playlistView.Items.Add(item);
					_filePathToListViewItem[file.FilePath] = item;
				}
			}
			finally
			{
				_playlistView.EndUpdate();
			}
		}

		private void ScheduleVisibleThumbnailReload()
		{
			if (_thumbnailCache == null || _playlistView.View != View.LargeIcon || _isClosing) return;
			if (_thumbnailVisibleReloadTimer == null)
			{
				_thumbnailVisibleReloadTimer = new System.Windows.Forms.Timer { Interval = 80 };
				_thumbnailVisibleReloadTimer.Tick += (_, __) =>
				{
					_thumbnailVisibleReloadTimer?.Stop();
					_ = ReloadVisibleThumbnailsAsync(_formCts.Token);
				};
			}
			_thumbnailVisibleReloadTimer.Stop();
			_thumbnailVisibleReloadTimer.Start();
		}

		private List<string> GetVisibleThumbnailPaths()
		{
			if (VisibleThumbnailPathsOverrideForTests != null)
			{
				return VisibleThumbnailPathsOverrideForTests().ToList();
			}

			var visible = new List<string>();
			if (_playlistView == null || _playlistView.IsDisposed || _playlistView.View != View.LargeIcon || _playlistView.Items.Count == 0)
			{
				return visible;
			}

			var client = _playlistView.ClientRectangle;
			if (client.Width <= 0 || client.Height <= 0)
			{
				int cap = Math.Min(_playlistView.Items.Count, Constants.MaxThumbnailCacheEntries);
				for (int i = 0; i < cap; i++)
				{
					if (_playlistView.Items[i].Tag is VideoFileInfo info) visible.Add(info.FilePath);
				}
				return visible;
			}

			// Include one viewport height above and below so fast scrolling feels seamless.
			var padded = Rectangle.Inflate(client, 0, Math.Max(120, client.Height));
			foreach (ListViewItem item in _playlistView.Items)
			{
				if (item.Tag is not VideoFileInfo info) continue;
				try
				{
					if (item.Bounds.IntersectsWith(padded))
					{
						visible.Add(info.FilePath);
					}
				}
				catch (ArgumentException)
				{
					// Bounds may not be computed yet before first layout pass.
				}
			}

			if (visible.Count == 0)
			{
				int cap = Math.Min(_playlistView.Items.Count, Constants.MaxThumbnailCacheEntries);
				for (int i = 0; i < cap; i++)
				{
					if (_playlistView.Items[i].Tag is VideoFileInfo info) visible.Add(info.FilePath);
				}
			}
			return visible;
		}

		private async Task ReloadVisibleThumbnailsAsync(CancellationToken outerCt)
		{
			var cache = _thumbnailCache;
			if (cache == null || _isClosing || _playlistView.View != View.LargeIcon) return;

			CancellationTokenSource linkedCts;
			var previousCts = _thumbnailVisibleReloadCts;
			_thumbnailVisibleReloadCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
			linkedCts = _thumbnailVisibleReloadCts;
			try { previousCts?.Cancel(); previousCts?.Dispose(); } catch { }

			var visiblePaths = GetVisibleThumbnailPaths();
			if (visiblePaths.Count == 0) return;

			var missing = new List<VideoFileInfo>();
			lock (_stateLock)
			{
				foreach (var path in visiblePaths)
				{
					if (_loadedThumbnails.ContainsKey(path))
					{
						MoveThumbnailToEnd(path);
						continue;
					}
					if (_playlistPathIndex.TryGetValue(path, out var idx) && idx >= 0 && idx < _playlist.Count)
					{
						missing.Add(_playlist[idx]);
					}
				}
			}
			if (missing.Count == 0) return;

			var visibleSet = new HashSet<string>(visiblePaths, StringComparer.OrdinalIgnoreCase);
			var pendingUi = new ConcurrentQueue<(string path, Image img)>();
			try
			{
				await Parallel.ForEachAsync(missing, new ParallelOptions
				{
					MaxDegreeOfParallelism = Constants.MaxConcurrentScans,
					CancellationToken = linkedCts.Token
				}, async (file, token) =>
				{
					try
					{
						var thumbPath = await cache.GetThumbnailPathAsync(file, token).ConfigureAwait(false);
						if (thumbPath == null || token.IsCancellationRequested) return;
						var bitmap = LoadThumbnailBitmap(thumbPath);
						if (bitmap == null) return;
						pendingUi.Enqueue((file.FilePath, bitmap));
					}
					catch (OperationCanceledException)
					{
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Visible thumbnail reload failed: {ex.Message}");
					}
				}).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
			}
			finally
			{
				await FlushThumbnailBatchAsync(pendingUi, visibleSet).ConfigureAwait(false);
			}
		}

		private void DisposeThumbnailReloadResources()
		{
			try { _thumbnailVisibleReloadTimer?.Stop(); _thumbnailVisibleReloadTimer?.Dispose(); } catch { }
			_thumbnailVisibleReloadTimer = null;
			try { _thumbnailVisibleReloadCts?.Cancel(); _thumbnailVisibleReloadCts?.Dispose(); } catch { }
			_thumbnailVisibleReloadCts = null;
		}

		/// <summary>Decodes a cached thumbnail into memory (so the cache file stays deletable) and removes
		/// files that fail to decode so they are regenerated on the next pass.</summary>
		private static Bitmap? LoadThumbnailBitmap(string path)
		{
			try
			{
				using var stream = new MemoryStream(File.ReadAllBytes(path));
				using var decoded = new Bitmap(stream);
				return new Bitmap(decoded);
			}
			catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Debug, $"Discarding unreadable thumbnail {path}: {ex.Message}");
				try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
				return null;
			}
		}

		private void ScheduleThumbnailUpdate()
		{
			if (_thumbnailCache == null) return;
			ApplyPlaceholderToAllThumbnailItems();
			// A newer pass supersedes any queued or running one; it covers the same (or a newer) playlist.
			_backgroundWork.Cancel(BackgroundWorkKind.ThumbnailGeneration);
			_backgroundWork.Enqueue(BackgroundWorkKind.ThumbnailGeneration, RunThumbnailGenerationAsync);
		}

		private void ApplyPlaceholderToAllThumbnailItems()
		{
			if (_playlistView.View != View.LargeIcon) return;
			UiHelpers.SafeInvoke(this, () =>
			{
				EnsureDefaultThumbnail();
				foreach (var pair in _filePathToListViewItem)
				{
					if (!_loadedThumbnails.ContainsKey(pair.Key))
					{
						pair.Value.ImageKey = "default";
					}
				}
			}, "ApplyPlaceholderToAllThumbnailItems");
		}

		private async Task RunThumbnailGenerationAsync(IProgress<BackgroundWorkProgress> progress, CancellationToken ct)
		{
			if (_thumbnailCache == null) return;

			List<string> visiblePaths = new();
			await UiHelpers.RunOnUiThreadAsync(this, () => visiblePaths = GetVisibleThumbnailPaths(), "GetVisibleThumbnailPaths").ConfigureAwait(false);
			var visibleSet = new HashSet<string>(visiblePaths, StringComparer.OrdinalIgnoreCase);

			List<VideoFileInfo> snapshot;
			lock (_stateLock)
			{
				// Prioritize currently visible rows first so the user sees thumbnails immediately even on large playlists.
				var visibleFirst = new List<VideoFileInfo>(_playlist.Count);
				var offScreen = new List<VideoFileInfo>(_playlist.Count);
				foreach (var item in _playlist)
				{
					if (visibleSet.Contains(item.FilePath)) visibleFirst.Add(item);
					else offScreen.Add(item);
				}
				visibleFirst.AddRange(offScreen);
				snapshot = visibleFirst;
			}

			if (snapshot.Count == 0) return;

			var pendingUi = new ConcurrentQueue<(string path, Image img)>();
			using var flushTimer = new System.Threading.Timer(_ => FlushThumbnailBatch(pendingUi, visibleSet), null, 200, 200);
			var completed = 0;

			try
			{
				await Parallel.ForEachAsync(snapshot, new ParallelOptions
				{
					MaxDegreeOfParallelism = Constants.MaxConcurrentScans,
					CancellationToken = ct
				}, async (file, token) =>
				{
					try
					{
						var thumbPath = await _thumbnailCache.GetThumbnailPathAsync(file, token).ConfigureAwait(false);
						if (thumbPath == null || token.IsCancellationRequested) return;
						var bitmap = LoadThumbnailBitmap(thumbPath);
						if (bitmap == null) return;
						pendingUi.Enqueue((file.FilePath, bitmap));
						var done = Interlocked.Increment(ref completed);
						progress.Report(new BackgroundWorkProgress(done, snapshot.Count, UiStrings.Format("Progress_LoadingThumbnails", done, snapshot.Count)));
					}
					catch (OperationCanceledException)
					{
						// ignore
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Thumbnail load failed: {ex.Message}");
					}
				}).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// ignore
			}
			finally
			{
				flushTimer.Change(Timeout.Infinite, Timeout.Infinite);
				FlushThumbnailBatch(pendingUi, visibleSet);
			}

			if (!ct.IsCancellationRequested)
			{
				UiHelpers.SafeInvoke(this, () => SetStatus(UiStrings.Get("Status_ThumbnailsReady")), "ThumbnailsReady");
			}
		}

		private async Task FlushThumbnailBatchAsync(ConcurrentQueue<(string path, Image img)> pendingUi, HashSet<string>? protectedVisiblePaths = null)
		{
			while (!pendingUi.IsEmpty)
			{
				var batch = new List<(string path, Image img)>();
				while (pendingUi.TryDequeue(out var item))
				{
					batch.Add(item);
					if (batch.Count >= 20) break;
				}
				if (batch.Count == 0) break;
				await UiHelpers.RunOnUiThreadAsync(this, () =>
				{
					var visible = protectedVisiblePaths ?? new HashSet<string>(GetVisibleThumbnailPaths(), StringComparer.OrdinalIgnoreCase);
					foreach (var (path, img) in batch)
					{
						AddThumbnailToLruCache(path, img, visible);
					}
				}, "AddThumbnailBatch").ConfigureAwait(false);
			}
		}

		private void FlushThumbnailBatch(ConcurrentQueue<(string path, Image img)> pendingUi, HashSet<string>? protectedVisiblePaths = null)
		{
			if (pendingUi.IsEmpty) return;
			var batch = new List<(string path, Image img)>();
			while (pendingUi.TryDequeue(out var item))
			{
				batch.Add(item);
				if (batch.Count >= 20) break;
			}
			if (batch.Count == 0) return;
			UiHelpers.SafeInvoke(this, () =>
			{
				var visible = protectedVisiblePaths ?? new HashSet<string>(GetVisibleThumbnailPaths(), StringComparer.OrdinalIgnoreCase);
				foreach (var (path, img) in batch)
				{
					AddThumbnailToLruCache(path, img, visible);
				}
			}, "AddThumbnailBatch");
			if (!pendingUi.IsEmpty)
			{
				FlushThumbnailBatch(pendingUi, protectedVisiblePaths);
			}
		}

		private void EnsureDefaultThumbnail()
		{
			if (_thumbnailImageList.Images.ContainsKey("default")) return;
			using var bmp = ThumbnailPlaceholder.CreateDefaultBitmap(_themeColors);
			_thumbnailImageList.Images.Add("default", (Image)bmp.Clone());
		}

		/// <summary>Redraws the placeholder in the current theme, if one has been created.</summary>
		private void RefreshDefaultThumbnail()
		{
			var index = _thumbnailImageList?.Images.IndexOfKey("default") ?? -1;
			if (index < 0) return;
			_thumbnailImageList!.Images.RemoveAt(index);
			EnsureDefaultThumbnail();
			_playlistView.Invalidate();
		}

		private void AddThumbnailToLruCache(string key, Image image, HashSet<string>? protectedVisiblePaths = null)
		{
			lock (_thumbnailLock)
			{
				if (_loadedThumbnails.TryGetValue(key, out var existing))
				{
					var existingIndex = _thumbnailImageList.Images.IndexOfKey(key);
					if (existingIndex >= 0)
					{
						_thumbnailImageList.Images.RemoveAt(existingIndex);
					}
					existing?.Dispose();
					_loadedThumbnails[key] = image;
					MoveThumbnailToEnd(key);
					_thumbnailImageList.Images.Add(key, image);
					UpdateListViewItemImage(key);
					return;
				}

				_loadedThumbnails[key] = image;
				_thumbnailLruOrder.AddLast(key);
				_thumbnailImageList.Images.Add(key, image);
				UpdateListViewItemImage(key);

				while (_loadedThumbnails.Count > Constants.MaxThumbnailCacheEntries)
				{
					var victimNode = FindEvictionCandidateLocked(protectedVisiblePaths);
					if (victimNode == null) break;
					var victimKey = victimNode.Value;
					_thumbnailLruOrder.Remove(victimNode);
					EvictThumbnail(victimKey);
				}
			}
		}

		private LinkedListNode<string>? FindEvictionCandidateLocked(HashSet<string>? protectedVisiblePaths)
		{
			if (protectedVisiblePaths != null && protectedVisiblePaths.Count > 0)
			{
				for (var node = _thumbnailLruOrder.First; node != null; node = node.Next)
				{
					if (!protectedVisiblePaths.Contains(node.Value))
					{
						return node;
					}
				}
			}
			return _thumbnailLruOrder.First;
		}

		private void MoveThumbnailToEnd(string key)
		{
			lock (_thumbnailLock)
			{
				var node = _thumbnailLruOrder.Find(key);
				if (node != null)
				{
					_thumbnailLruOrder.Remove(node);
					_thumbnailLruOrder.AddLast(node);
				}
			}
		}

		private void EvictThumbnail(string key)
		{
			if (!_loadedThumbnails.TryGetValue(key, out var image)) return;
			UpdateListViewItemImage(key, "default");
			var index = _thumbnailImageList.Images.IndexOfKey(key);
			if (index >= 0)
			{
				_thumbnailImageList.Images.RemoveAt(index);
			}
			_loadedThumbnails.TryRemove(key, out _);
			try { image.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose thumbnail image: {ex.Message}"); }
		}

		private void UpdateListViewItemImage(string key, string imageKeyOverride = "")
		{
			if (_filePathToListViewItem.TryGetValue(key, out var item))
			{
				item.ImageKey = string.IsNullOrEmpty(imageKeyOverride) ? key : imageKeyOverride;
			}
		}

		private void ClearThumbnailCache()
		{
			List<Image> imagesToDispose;
			lock (_thumbnailLock)
			{
				imagesToDispose = new List<Image>(_loadedThumbnails.Values);
				_loadedThumbnails.Clear();
				_thumbnailLruOrder.Clear();
			}
			foreach (var image in imagesToDispose)
			{
				try { image.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose thumbnail image: {ex.Message}"); }
			}
			try { _thumbnailImageList.Images.Clear(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to clear thumbnail images: {ex.Message}"); }
			EnsureDefaultThumbnail();
		}
	}
}
