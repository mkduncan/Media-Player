using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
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

			List<VideoFileInfo> snapshot;
			lock (_stateLock)
			{
				snapshot = _playlist.ToList();
			}

			if (snapshot.Count == 0) return;

			var pendingUi = new ConcurrentQueue<(string path, Image img)>();
			using var flushTimer = new System.Threading.Timer(_ => FlushThumbnailBatch(pendingUi), null, 200, 200);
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
						progress.Report(new BackgroundWorkProgress(done, snapshot.Count, $"Loading thumbnails ({done}/{snapshot.Count})"));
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
				FlushThumbnailBatch(pendingUi);
			}

			if (!ct.IsCancellationRequested)
			{
				UiHelpers.SafeInvoke(this, () => SetStatus("Thumbnails ready"), "ThumbnailsReady");
			}
		}

		private void FlushThumbnailBatch(ConcurrentQueue<(string path, Image img)> pendingUi)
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
				foreach (var (path, img) in batch)
				{
					AddThumbnailToLruCache(path, img);
				}
			}, "AddThumbnailBatch");
			if (!pendingUi.IsEmpty)
			{
				FlushThumbnailBatch(pendingUi);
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

		private void AddThumbnailToLruCache(string key, Image image)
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
					var oldest = _thumbnailLruOrder.First?.Value;
					if (oldest == null) break;
					_thumbnailLruOrder.RemoveFirst();
					EvictThumbnail(oldest);
				}
			}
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
