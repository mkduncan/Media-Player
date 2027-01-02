using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>The order that the user gives the list: rows are dragged, or moved with Alt and the arrow keys.</summary>
	public sealed partial class MainForm
	{
		private const int DragScrollMs = 60;

		// Under _stateLock. It is replaced and never changed, so undo keeps the one before.
		private OwnOrder _ownOrder = OwnOrder.None;
		// Under _stateLock. What the database holds. Null until it was read.
		private OwnOrder? _savedOwnOrder;
		private Task _ownOrderSaving = Task.CompletedTask;
		// Begun when the database was opened, and used once.
		private Task<Dictionary<string, double>>? _ownOrderReading;
		private bool _isDraggingRows;
		private long _lastDragScrollTick;

		internal OwnOrder OwnOrderForTests { get { lock (_stateLock) return _ownOrder; } }
		internal Task OwnOrderSavingForTests { get { lock (_stateLock) return _ownOrderSaving; } }
		internal Task MoveSelectedForTestsAsync(int direction) => MoveSelectedAsync(direction);
		internal Task MoveSelectedBeforeForTestsAsync(int row) => MoveSelectedBeforeAsync(row);

		private bool IsInOwnOrderLocked =>
			_sortStack.Entries.Count > 0 && _sortStack.Entries[0].ColumnKey == PlaylistSortStack.OwnOrderKey;

		/// <summary>
		/// The order from before a change of the list has no place for videos that came since then, and the list can have
		/// been sorted by something else at that time.
		/// </summary>
		private bool FollowRestoredOwnOrderLocked() => IsInOwnOrderLocked && SortPlaylistLocked();

		private static void SortByOwnOrder(PlaylistSortStack stack)
		{
			stack.Clear();
			stack.SetLevel(1, PlaylistSortStack.OwnOrderKey, SortOrder.Ascending);
		}

		private async Task<OwnOrder> ReadOwnOrderAsync()
		{
			var begun = Interlocked.Exchange(ref _ownOrderReading, null);
			if (begun == null && _playlistDatabase is not null) begun = Task.Run(_playlistDatabase.GetOwnOrderAsync);
			return begun == null ? OwnOrder.None : new OwnOrder(await begun.ConfigureAwait(true));
		}

		/// <summary>Reads what is saved, and leaves out the videos that an older version took out of the list.</summary>
		private Task<(OwnOrder Saved, OwnOrder Kept)> ReadOwnOrderAsync(IReadOnlyCollection<VideoFileInfo> savedFiles) => Task.Run(async () =>
		{
			var saved = await ReadOwnOrderAsync().ConfigureAwait(false);
			return (saved, saved.Only(savedFiles.Select(file => file.FilePath).ToList()));
		});

		/// <summary>Writes what changed since the last time that it worked. The savings run one after the other, and nobody has to wait for them.</summary>
		private void SaveOwnOrder()
		{
			lock (_stateLock)
			{
				if (_playlistDatabase is not { } database || _savedOwnOrder == null) return;
				// A saving that still runs can change what the database holds, so this order then has its turn after it.
				if (_ownOrderSaving.IsCompleted && ReferenceEquals(_savedOwnOrder, _ownOrder)) return;
				var order = _ownOrder;
				_ownOrderSaving = _ownOrderSaving.ContinueWith(_ => SaveOwnOrderAsync(database, order), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
			}
		}

		private async Task SaveOwnOrderAsync(PlaylistDatabase database, OwnOrder order)
		{
			OwnOrder saved;
			lock (_stateLock) saved = _savedOwnOrder!;
			// The first move gives every video a place, and a long list then takes a moment.
			var (changed, removed) = order.ChangesSince(saved);
			if (changed.Count + removed.Count > 0 && !await database.SaveOwnOrderAsync(changed, removed).ConfigureAwait(false)) return;
			lock (_stateLock) _savedOwnOrder = order;
		}

		/// <summary>The database gave the places to the new paths itself, and decided which one stays when two videos became one.</summary>
		private async Task SaveOwnOrderAfterRelinkAsync()
		{
			await _ownOrderSaving.ConfigureAwait(true);
			var saved = await ReadOwnOrderAsync().ConfigureAwait(true);
			lock (_stateLock)
			{
				if (_savedOwnOrder != null) _savedOwnOrder = saved;
			}
			SaveOwnOrder();
		}

		private void ShowOwnOrder()
		{
			ChangeSortStack(SortByOwnOrder);
			SetStatusAndAnnounce(UiStrings.Get("Status_OwnOrder"));
		}

		/// <summary>Moves the selected rows one row up or down. Rows that are apart come together.</summary>
		private Task MoveSelectedAsync(int direction)
		{
			var selected = _playlistView.GetSelectedIndices();
			if (selected.Count == 0) return Task.CompletedTask;
			return MoveSelectedBeforeAsync(direction < 0 ? Math.Max(0, selected[0] - 1) : Math.Min(_playlistView.VirtualRowCount, selected[^1] + 2));
		}

		private bool MoveRowsWithKey(Keys keyData)
		{
			if (!IsReady || !_playlistView.Focused || (keyData & ~Keys.Alt) is not (Keys.Up or Keys.Down)) return false;
			if ((keyData & Keys.Alt) == 0 && !_keyCameWithAlt) return false;
			_ = MoveSelectedAsync((keyData & Keys.KeyCode) == Keys.Up ? -1 : 1);
			return true;
		}

		private async Task MoveSelectedBeforeAsync(int row)
		{
			await _playlistEditGate.WaitAsync().ConfigureAwait(true);
			try
			{
				MoveSelectedBefore(row);
			}
			finally
			{
				_playlistEditGate.Release();
			}
		}

		private void MoveSelectedBefore(int row)
		{
			var selected = _playlistView.GetSelectedIndices();
			if (selected.Count == 0 || !CanMoveRows()) return;
			int total = _playlistView.VirtualRowCount;
			bool isTogether = selected[^1] - selected[0] == selected.Count - 1;
			if (isTogether && row >= selected[0] && row <= selected[^1] + 1)
			{
				if (row == 0 || row == total) SetStatusAndAnnounce(UiStrings.Get(row == 0 ? "Status_MoveAtTop" : "Status_MoveAtEnd"));
				return;
			}

			var moved = _playlistView.GetFiles(selected).Select(file => file.FilePath).ToList();
			var movedSet = new HashSet<string>(moved, StringComparer.OrdinalIgnoreCase);
			var selectedSet = new HashSet<int>(selected);
			int next = row;
			while (selectedSet.Contains(next)) next++;
			int previous = row - 1;
			while (selectedSet.Contains(previous)) previous--;
			bool isAtEnd = next >= total;
			string beside = _playlistView.GetFiles(new[] { isAtEnd ? previous : next })[0].FilePath;
			bool isCurrentView = _playlistViewGeneration == _shownPlaylistViewGeneration;
			ChangeSortStack(stack =>
			{
				var orderBefore = _ownOrder;
				var sortBefore = stack.Entries.ToList();
				if (!IsInOwnOrderLocked)
				{
					// The order that the list has now is the start. Without a sorting there is nothing else to go back to.
					_ownOrder = OwnOrder.None.WithAtEnd(_playlist.Select(file => file.FilePath));
					SortByOwnOrder(stack);
					if (sortBefore.Count == 0) (orderBefore, sortBefore) = (_ownOrder, stack.Entries.ToList());
				}
				// The list can hold videos that the search does not show. The moved ones come right before the row below the mark.
				string? before = isAtEnd ? FindNeighborLocked(beside, 1, movedSet) : beside;
				string? after = isAtEnd ? beside : FindNeighborLocked(beside, -1, movedSet);
				_ownOrder = _ownOrder.Moved(moved, after, before);
				MoveInPlaylistLocked(moved, movedSet, before);
				_playlistUndoHistory.Push(new PlaylistUndoEntry(new OrderMove(moved, orderBefore, sortBefore)));
			}, isReordered: true);
			SaveOwnOrder();
			UpdateUndoMenuState();
			int first = _playlistView.MoveVirtualRows(selected, row);
			// Rows that are made at this moment would bring the old order back.
			if (!isCurrentView) _ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true, movedSet);
			if (_playlistView.View == View.LargeIcon) ScheduleThumbnailUpdate();
			SetStatusAndAnnounce(moved.Count == 1
				? UiStrings.Format("Status_MovedOne", _playlistView.GetFiles(new[] { first })[0].Filename, first + 1, total)
				: UiStrings.Format("Status_Moved", moved.Count, first + 1, first + moved.Count, total));
		}

		/// <summary>The list was in its own order before the move, so only the rows between the old and the new place change.</summary>
		private void MoveInPlaylistLocked(IReadOnlyList<string> moved, HashSet<string> movedSet, string? before)
		{
			// What the view shows can be behind the list for a moment.
			if (before != null && !_playlistPathIndex.ContainsKey(before) || !moved.All(_playlistPathIndex.ContainsKey))
			{
				SortPlaylistLocked();
				return;
			}
			string? current = _currentIndex >= 0 && _currentIndex < _playlist.Count ? _playlist[_currentIndex].FilePath : null;
			var from = moved.Select(path => _playlistPathIndex[path]).ToList();
			var files = from.Select(index => _playlist[index]).ToList();
			int target = before == null ? _playlist.Count : _playlistPathIndex[before];
			int first = Math.Min(from.Min(), target);
			int end = Math.Max(from.Max() + 1, target);
			var rows = new List<VideoFileInfo>(end - first);
			for (int i = first; i <= end; i++)
			{
				if (i == target) rows.AddRange(files);
				if (i < end && !movedSet.Contains(_playlist[i].FilePath)) rows.Add(_playlist[i]);
			}
			for (int i = 0; i < rows.Count; i++)
			{
				_playlist[first + i] = rows[i];
				_playlistPathIndex[rows[i].FilePath] = first + i;
			}
			if (current != null) _currentIndex = _playlistPathIndex[current];
			if (_shuffleMode == ShuffleMode.All) BuildShuffledPlaylistLocked();
		}

		private string? FindNeighborLocked(string filePath, int step, HashSet<string> moved)
		{
			if (!TryGetPlaylistIndexLocked(filePath, out int index)) return null;
			for (index += step; index >= 0 && index < _playlist.Count; index += step)
			{
				if (!moved.Contains(_playlist[index].FilePath)) return _playlist[index].FilePath;
			}
			return null;
		}

		/// <summary>While the list is sorted by a column, a move would throw away an order that was made before.</summary>
		private bool CanMoveRows()
		{
			lock (_stateLock)
			{
				if (IsInOwnOrderLocked || _ownOrder.Count == 0) return true;
			}
			SetStatusAndAnnounce(UiStrings.Get("Status_OwnOrderFirst"));
			return false;
		}

		/// <summary>Takes back or repeats the last change of the list if that was a move. False when it was another one.</summary>
		private async Task<bool> TrySwapOrderAsync(bool isRedo)
		{
			OrderMove move;
			lock (_stateLock)
			{
				if ((isRedo ? _playlistUndoHistory.PeekRedo() : _playlistUndoHistory.Peek())?.Move is not { } last) return false;
				move = last;
			}
			ChangeSortStack(stack =>
			{
				var now = new PlaylistUndoEntry(move with { Order = _ownOrder, Sorting = stack.Entries.ToList() });
				if (isRedo)
				{
					_playlistUndoHistory.TryPopRedo(out _);
					_playlistUndoHistory.PushUndoFromRedo(now);
				}
				else
				{
					_playlistUndoHistory.TryPop(out _);
					_playlistUndoHistory.PushRedo(now);
				}
				_ownOrder = move.Order;
				stack.Load(move.Sorting);
				SortPlaylistLocked();
			}, isReordered: true);
			SaveOwnOrder();
			UpdateUndoMenuState();
			await RefreshPlaylistViewAsync(
				GetVisiblePlaylistSnapshot(),
				clearFirst: true,
				new HashSet<string>(move.FilePaths, StringComparer.OrdinalIgnoreCase),
				move.FilePaths[0]).ConfigureAwait(true);
			int count = move.FilePaths.Count;
			SetStatusAndAnnounce(count == 1
				? UiStrings.Get(isRedo ? "Status_RedidMoveOne" : "Status_UndidMoveOne")
				: UiStrings.Format(isRedo ? "Status_RedidMove" : "Status_UndidMove", count));
			return true;
		}

		private void SetupRowDragging()
		{
			_playlistView.AllowDrop = true;
			_playlistView.ItemDrag += (_, e) =>
			{
				if (e.Button != MouseButtons.Left || _playlistView.View != View.Details || !CanMoveRows()) return;
				_isDraggingRows = true;
				try { _playlistView.DoDragDrop(new DataObject("MediaPlayer.Rows", string.Empty), DragDropEffects.Move); }
				finally
				{
					_isDraggingRows = false;
					_playlistView.InsertMark = -1;
				}
			};
			_playlistView.DragEnter += (sender, e) =>
			{
				if (_isDraggingRows) e.Effect = DragDropEffects.Move;
				else MainForm_DragEnter(sender, e);
			};
			_playlistView.DragOver += (_, e) =>
			{
				if (!_isDraggingRows) return;
				var point = _playlistView.PointToClient(new Point(e.X, e.Y));
				_playlistView.InsertMark = _playlistView.GetInsertIndex(point.Y);
				if (Environment.TickCount64 - _lastDragScrollTick < DragScrollMs) return;
				_lastDragScrollTick = Environment.TickCount64;
				_playlistView.ScrollNearEdge(point.Y);
			};
			_playlistView.DragLeave += (_, __) => _playlistView.InsertMark = -1;
			_playlistView.DragDrop += async (_, e) =>
			{
				if (!_isDraggingRows)
				{
					await MainForm_DragDropAsync(e).ConfigureAwait(true);
					return;
				}
				int row = _playlistView.InsertMark;
				if (row >= 0) await MoveSelectedBeforeAsync(row).ConfigureAwait(true);
			};
		}
	}
}
