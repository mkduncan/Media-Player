using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	internal sealed class PlaylistVirtualRow
	{
		private string[]? _columns;

		public required VideoFileInfo File { get; set; }
		/// <summary>Makes the texts when the row is first shown. Most rows of a long list never are.</summary>
		public Func<VideoFileInfo, string[]>? ColumnsFactory { get; init; }
		public string[] Columns { get => _columns ??= ColumnsFactory?.Invoke(File) ?? Array.Empty<string>(); set => _columns = value; }
		public string ImageKey { get; set; } = "default";
	}

	internal sealed class PlaylistListView : ListView
	{
		private const int WM_DESTROY = 0x0002;
		private const int WM_PAINT = 0x000F;
		private const int WM_NOTIFY = 0x004E;
		private const int WM_CONTEXTMENU = 0x007B;
		private const int WM_KEYDOWN = 0x0100;
		private const int WM_HSCROLL = 0x0114;
		private const int WM_VSCROLL = 0x0115;
		private const int WM_MOUSEWHEEL = 0x020A;
		private const int WM_REFLECT = 0x2000;
		private const int WM_REFLECT_NOTIFY = WM_REFLECT + WM_NOTIFY;
		private const int NM_RCLICK = -5;
		private const int LVN_ITEMCHANGING = -100;
		private const int LVN_ITEMCHANGED = -101;
		private const int LVN_ODSTATECHANGED = -115;
		private const int LVM_GETNEXTITEM = 0x100C;
		private const int LVM_GETITEMRECT = 0x100E;
		private const int LVM_GETHEADER = 0x101F;
		private const int LVM_GETTOPINDEX = 0x1027;
		private const int LVM_GETCOUNTPERPAGE = 0x1028;
		private const int LVM_SETITEMSTATE = 0x102B;
		private const int LVM_SETITEMCOUNT = 0x102F;
		private const int HDM_HITTEST = 0x1206;
		private const uint LVIF_STATE = 0x0008;
		private const uint LVIS_FOCUSED = 0x0001;
		private const uint LVIS_SELECTED = 0x0002;
		private const int LVNI_FOCUSED = 0x0001;
		private const int LVNI_SELECTED = 0x0002;
		private const int LVIR_BOUNDS = 0;
		private const int LVIR_ICON = 1;
		private const uint EVENT_OBJECT_REORDER = 0x8004;
		private const int OBJID_CLIENT = unchecked((int)0xFFFFFFFC);
		private const int CHILDID_SELF = 0;

		private const int BulkHandleRecreateThreshold = 50;
		private const int MaxVirtualItemCacheEntries = 4096;

		private ThemeColors? _theme;
		private bool _paintedEmptyText;
		private int _sortColumn = -1;
		private SortOrder _sortOrder = SortOrder.None;
		private int _bulkUpdateDepth;
		private bool _bulkPendingReorder;
		private bool _bulkSawSelectionChange;
		private ListViewItem[]? _pendingBulkItems;

		private readonly List<PlaylistVirtualRow> _virtualRows = new();
		private readonly Dictionary<string, int> _virtualPathToIndex = new(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<int, ListViewItem> _virtualItemCache = new();
		private Func<string, int>? _thumbnailImageIndexResolver;
		private string? _nowPlayingPath;
		private Font? _nowPlayingFont;
		private Color _nowPlayingBackColor;
		private Color _nowPlayingForeColor;
		private Color _missingForeColor = SystemColors.GrayText;
		private int[]? _pendingSelectionIndices;
		private int _pendingFocusIndex = -1;
		private int _insertMark = -1;

		internal int BulkReorderEventCountForTests { get; private set; }
		internal int SuppressedRowSelectionNotifyCountForTests { get; private set; }
		internal int VirtualRowCount => _virtualRows.Count;

		/// <summary>Compatibility view over items that supports enumeration safely in both standard and virtual modes.</summary>
		public new VirtualItemCollection Items { get; }

		/// <summary>Compatibility view over selected items that works safely in both standard and virtual modes.</summary>
		public new SelectedVirtualItemCollection SelectedItems { get; }

		/// <summary>Raised with the column index under the cursor (columns are kept in display order) and the
		/// cursor position in client coordinates.</summary>
		public event Action<int, Point>? ColumnHeaderRightClicked;

		/// <summary>Raised when scrolling, keyboard navigation, or resizing may change which items are visible.</summary>
		public event EventHandler? VisibleItemsChanged;

		/// <summary>Hint drawn in the middle of the list while it has no items.</summary>
		[System.ComponentModel.DefaultValue("")]
		public string EmptyText { get; set; } = string.Empty;

		public PlaylistListView() : this(virtualMode: false)
		{
		}

		public PlaylistListView(bool virtualMode)
		{
			DoubleBuffered = true;
			Items = new VirtualItemCollection(this);
			SelectedItems = new SelectedVirtualItemCollection(this);
			if (virtualMode)
			{
				VirtualMode = true;
			}
		}

		public sealed class VirtualItemCollection : IReadOnlyList<ListViewItem>
		{
			private readonly PlaylistListView _owner;

			internal VirtualItemCollection(PlaylistListView owner)
			{
				_owner = owner;
			}

			public int Count => _owner.VirtualMode ? _owner.VirtualListSize : _owner.GetBaseItems().Count;

			public ListViewItem this[int index] => _owner.GetBaseItems()[index];

			public ListViewItem Add(ListViewItem item) => _owner.GetBaseItems().Add(item);

			public ListViewItem Add(string text) => _owner.GetBaseItems().Add(text);

			public void AddRange(ListViewItem[] items) => _owner.GetBaseItems().AddRange(items);

			public void Clear() => _owner.GetBaseItems().Clear();

			public void Remove(ListViewItem item) => _owner.GetBaseItems().Remove(item);

			public IEnumerator<ListViewItem> GetEnumerator()
			{
				if (_owner.VirtualMode)
				{
					int count = _owner.VirtualListSize;
					var baseItems = _owner.GetBaseItems();
					for (int i = 0; i < count; i++)
					{
						yield return baseItems[i];
					}
					yield break;
				}
				foreach (ListViewItem item in _owner.GetBaseItems())
				{
					yield return item;
				}
			}

			IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
		}

		private ListViewItemCollection GetBaseItems() => base.Items;

		public sealed class SelectedVirtualItemCollection : IReadOnlyList<ListViewItem>
		{
			private readonly PlaylistListView _owner;

			internal SelectedVirtualItemCollection(PlaylistListView owner)
			{
				_owner = owner;
			}

			public int Count => _owner.VirtualMode ? _owner.SelectedIndices.Count : _owner.GetBaseSelectedItems().Count;

			public ListViewItem this[int index]
			{
				get
				{
					if (_owner.VirtualMode)
					{
						var itemIndex = _owner.SelectedIndices[index];
						return _owner.Items[itemIndex];
					}
					return _owner.GetBaseSelectedItems()[index];
				}
			}

			public IEnumerator<ListViewItem> GetEnumerator()
			{
				if (_owner.VirtualMode)
				{
					var indices = _owner.SelectedIndices;
					for (int i = 0; i < indices.Count; i++)
					{
						yield return _owner.Items[indices[i]];
					}
					yield break;
				}
				foreach (ListViewItem item in _owner.GetBaseSelectedItems())
				{
					yield return item;
				}
			}

			IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
		}

		private SelectedListViewItemCollection GetBaseSelectedItems() => base.SelectedItems;

		/// <summary>Returns the currently selected <see cref="VideoFileInfo"/> entries without materializing
		/// <see cref="ListViewItem"/> or UIA providers in virtual mode.</summary>
		public List<VideoFileInfo> GetSelectedFiles()
		{
			var result = new List<VideoFileInfo>();
			if (VirtualMode)
			{
				if (!IsHandleCreated) return result;
				var indices = SelectedIndices;
				result.Capacity = indices.Count;
				for (int i = 0; i < indices.Count; i++)
				{
					int idx = indices[i];
					if (idx >= 0 && idx < _virtualRows.Count)
					{
						result.Add(_virtualRows[idx].File);
					}
				}
				return result;
			}

			foreach (ListViewItem lvi in base.SelectedItems)
			{
				if (lvi.Tag is VideoFileInfo info) result.Add(info);
			}
			return result;
		}

		/// <summary>Returns the currently focused <see cref="VideoFileInfo"/> entry without materializing
		/// <see cref="ListViewItem"/> or UIA providers in virtual mode.</summary>
		public VideoFileInfo? GetFocusedFile()
		{
			if (VirtualMode)
			{
				if (!IsHandleCreated) return null;
				int idx = GetFocusedVirtualIndex();
				return idx >= 0 && idx < _virtualRows.Count ? _virtualRows[idx].File : null;
			}
			return FocusedItem?.Tag as VideoFileInfo;
		}

		private int GetFocusedVirtualIndex() =>
			SendMessage(Handle, LVM_GETNEXTITEM, new IntPtr(-1), new IntPtr(LVNI_FOCUSED)).ToInt32();

		public void SetThumbnailImageIndexResolver(Func<string, int>? resolver)
		{
			_thumbnailImageIndexResolver = resolver;
		}

		public string? GetVirtualThumbnailKey(string filePath)
		{
			if (!VirtualMode) return null;
			return _virtualPathToIndex.TryGetValue(filePath, out var idx) && idx >= 0 && idx < _virtualRows.Count
				? _virtualRows[idx].ImageKey
				: null;
		}

		public void SetVirtualThumbnailKey(string filePath, string imageKey)
		{
			if (!VirtualMode) return;
			if (!_virtualPathToIndex.TryGetValue(filePath, out var idx) || idx < 0 || idx >= _virtualRows.Count) return;
			_virtualRows[idx].ImageKey = imageKey;
			_virtualItemCache.Remove(idx);
			InvalidateVirtualIndex(idx);
		}

		public void ResetMissingThumbnailKeys(Func<string, bool> isLoaded)
		{
			if (!VirtualMode) return;
			for (int i = 0; i < _virtualRows.Count; i++)
			{
				if (!isLoaded(_virtualRows[i].File.FilePath))
				{
					_virtualRows[i].ImageKey = "default";
				}
			}
			_virtualItemCache.Clear();
			Invalidate();
		}

		public void SetNowPlayingStyle(string? filePath, Font? boldFont, Color backColor, Color foreColor, bool reveal)
		{
			if (!VirtualMode) return;
			int oldIdx = -1;
			if (!string.IsNullOrEmpty(_nowPlayingPath))
			{
				_virtualPathToIndex.TryGetValue(_nowPlayingPath, out oldIdx);
			}
			_nowPlayingPath = filePath;
			_nowPlayingFont = boldFont;
			_nowPlayingBackColor = backColor;
			_nowPlayingForeColor = foreColor;

			if (oldIdx >= 0)
			{
				_virtualItemCache.Remove(oldIdx);
				InvalidateVirtualIndex(oldIdx);
			}

			int newIdx = -1;
			if (!string.IsNullOrEmpty(filePath) && _virtualPathToIndex.TryGetValue(filePath, out newIdx))
			{
				_virtualItemCache.Remove(newIdx);
				InvalidateVirtualIndex(newIdx);
				if (reveal && IsHandleCreated && newIdx < VirtualListSize)
				{
					EnsureVisible(newIdx);
				}
			}
		}

		public void InvalidateVirtualCache()
		{
			if (!VirtualMode) return;
			_virtualItemCache.Clear();
			if (IsHandleCreated)
			{
				Invalidate();
			}
		}

		private void InvalidateVirtualIndex(int idx)
		{
			if (!IsHandleCreated || idx < 0 || idx >= VirtualListSize) return;
			try
			{
				RedrawItems(idx, idx, true);
			}
			catch (ArgumentOutOfRangeException)
			{
			}
		}

		private void RebuildVirtualPathIndex()
		{
			_virtualPathToIndex.Clear();
			_virtualPathToIndex.EnsureCapacity(_virtualRows.Count);
			for (int i = 0; i < _virtualRows.Count; i++)
			{
				_virtualPathToIndex.TryAdd(_virtualRows[i].File.FilePath, i);
			}
		}

		private void SetNativeItemState(int index, uint state, uint stateMask)
		{
			if (!IsHandleCreated) return;
			var lvi = new LVITEM_STATE
			{
				mask = LVIF_STATE,
				iItem = index,
				iSubItem = 0,
				state = state,
				stateMask = stateMask
			};
			_ = SendMessage(Handle, LVM_SETITEMSTATE, new IntPtr(index), ref lvi);
		}

		/// <summary>Replaces all rows in virtual mode with a single <c>LVM_SETITEMCOUNT</c> update,
		/// avoiding per-item UIA provider teardown/creation.</summary>
		public void SetVirtualRows(
			IReadOnlyList<PlaylistVirtualRow> rows,
			IReadOnlyList<int>? selectedIndices = null,
			int focusIndex = -1,
			bool announceReorderOnEnd = true)
		{
			if (!VirtualMode) throw new InvalidOperationException("SetVirtualRows requires VirtualMode.");

			using (BeginBulkUpdate(announceReorderOnEnd: announceReorderOnEnd))
			{
				_virtualItemCache.Clear();
				_virtualRows.Clear();
				_virtualRows.EnsureCapacity(rows.Count);
				for (int i = 0; i < rows.Count; i++)
				{
					_virtualRows.Add(rows[i]);
				}
				RebuildVirtualPathIndex();

				if (IsHandleCreated)
				{
					_pendingSelectionIndices = null;
					_pendingFocusIndex = -1;
					SetNativeItemState(-1, 0, LVIS_SELECTED | LVIS_FOCUSED);
					VirtualListSize = _virtualRows.Count;
					if (selectedIndices != null)
					{
						for (int i = 0; i < selectedIndices.Count; i++)
						{
							int idx = selectedIndices[i];
							if (idx >= 0 && idx < _virtualRows.Count)
							{
								SetNativeItemState(idx, LVIS_SELECTED, LVIS_SELECTED);
							}
						}
					}
					if (focusIndex >= 0 && focusIndex < _virtualRows.Count)
					{
						SetNativeItemState(focusIndex, LVIS_FOCUSED, LVIS_FOCUSED);
						EnsureVisible(focusIndex);
					}
					Invalidate();
				}
				else
				{
					VirtualListSize = _virtualRows.Count;
					_pendingSelectionIndices = selectedIndices is { Count: > 0 } ? new List<int>(selectedIndices).ToArray() : null;
					_pendingFocusIndex = focusIndex;
				}
			}
		}

		public void AppendVirtualRows(IReadOnlyList<PlaylistVirtualRow> rows, bool announceReorderOnEnd = true)
		{
			if (!VirtualMode) throw new InvalidOperationException("AppendVirtualRows requires VirtualMode.");
			if (rows.Count == 0) return;

			using (BeginBulkUpdate(announceReorderOnEnd: announceReorderOnEnd))
			{
				bool anyAdded = false;
				for (int i = 0; i < rows.Count; i++)
				{
					var row = rows[i];
					if (_virtualPathToIndex.ContainsKey(row.File.FilePath)) continue;
					_virtualPathToIndex[row.File.FilePath] = _virtualRows.Count;
					_virtualRows.Add(row);
					anyAdded = true;
				}
				if (!anyAdded) return;
				VirtualListSize = _virtualRows.Count;
				if (IsHandleCreated)
				{
					Invalidate();
				}
			}
		}

		public bool UpdateVirtualRow(string filePath, VideoFileInfo updatedFile, string[] columns)
		{
			if (!VirtualMode) return false;
			if (!_virtualPathToIndex.TryGetValue(filePath, out var idx) || idx < 0 || idx >= _virtualRows.Count) return false;
			_virtualRows[idx].File = updatedFile;
			_virtualRows[idx].Columns = columns;
			_virtualItemCache.Remove(idx);
			InvalidateVirtualIndex(idx);
			return true;
		}

		public bool RemoveVirtualRow(string filePath, bool announceReorderOnEnd = false)
		{
			if (!VirtualMode) return false;
			if (!_virtualPathToIndex.TryGetValue(filePath, out var idx) || idx < 0 || idx >= _virtualRows.Count) return false;

			using (BeginBulkUpdate(announceReorderOnEnd: announceReorderOnEnd))
			{
				int focused = IsHandleCreated ? GetFocusedVirtualIndex() : -1;
				_virtualRows.RemoveAt(idx);
				_virtualItemCache.Clear();
				RebuildVirtualPathIndex();
				if (IsHandleCreated)
				{
					SetNativeItemState(-1, 0, LVIS_SELECTED | LVIS_FOCUSED);
				}
				VirtualListSize = _virtualRows.Count;
				if (IsHandleCreated)
				{
					// The keyboard focus stays on its row, or goes to the row that takes the place of the removed one.
					if (focused > idx) focused--;
					focused = Math.Min(focused, _virtualRows.Count - 1);
					if (focused >= 0)
					{
						SetNativeItemState(focused, LVIS_FOCUSED, LVIS_FOCUSED);
						EnsureVisible(focused);
					}
					Invalidate();
				}
			}
			return true;
		}

		/// <summary>The selected rows from top to bottom.</summary>
		public List<int> GetSelectedIndices()
		{
			var selected = new List<int>();
			if (!IsHandleCreated) return selected;
			// The list of Windows Forms asks for each row from the top again, which is slow when many are selected.
			for (int index = NextSelected(-1); index >= 0; index = NextSelected(index)) selected.Add(index);
			return selected;

			int NextSelected(int after) => SendMessage(Handle, LVM_GETNEXTITEM, new IntPtr(after), new IntPtr(LVNI_SELECTED)).ToInt32();
		}

		public List<VideoFileInfo> GetFiles(IEnumerable<int> rows)
		{
			var files = new List<VideoFileInfo>();
			foreach (int row in rows) files.Add(_virtualRows[row].File);
			return files;
		}

		/// <summary>
		/// Puts rows together before the row <paramref name="before"/>, or behind the last one. They are selected then, and the
		/// focus stays on its row. Gives the new number of the first one. The other rows are not made again.
		/// </summary>
		public int MoveVirtualRows(IReadOnlyList<int> moved, int before)
		{
			using (BeginBulkUpdate(announceReorderOnEnd: true))
			{
				int focused = GetFocusedVirtualIndex();
				var focusedRow = focused >= 0 && focused < _virtualRows.Count ? _virtualRows[focused] : null;
				var movedSet = new HashSet<int>(moved);
				var rows = new List<PlaylistVirtualRow>(_virtualRows.Count);
				int first = -1;
				for (int i = 0; i <= _virtualRows.Count; i++)
				{
					if (i == before)
					{
						first = rows.Count;
						foreach (int index in moved) rows.Add(_virtualRows[index]);
					}
					if (i < _virtualRows.Count && !movedSet.Contains(i)) rows.Add(_virtualRows[i]);
				}
				_virtualRows.Clear();
				_virtualRows.AddRange(rows);
				_virtualItemCache.Clear();
				int lastChanged = Math.Max(moved[^1], first + moved.Count - 1);
				for (int i = Math.Min(moved[0], first); i <= lastChanged; i++) _virtualPathToIndex[rows[i].File.FilePath] = i;

				SetNativeItemState(-1, 0, LVIS_SELECTED | LVIS_FOCUSED);
				for (int i = 0; i < moved.Count; i++) SetNativeItemState(first + i, LVIS_SELECTED, LVIS_SELECTED);
				if (focusedRow != null) SetNativeItemState(_virtualRows.IndexOf(focusedRow), LVIS_FOCUSED, LVIS_FOCUSED);
				EnsureVisible(first + moved.Count - 1);
				EnsureVisible(first);
				Invalidate();
				return first;
			}
		}

		/// <summary>While rows are dragged: the row before which they would go, or the number of rows for the end. -1 for none.</summary>
		[System.ComponentModel.DefaultValue(-1)]
		public int InsertMark
		{
			get => _insertMark;
			set
			{
				if (_insertMark == value) return;
				InvalidateMark();
				_insertMark = value;
				InvalidateMark();

				void InvalidateMark()
				{
					if (GetInsertMarkBounds() is { IsEmpty: false } bounds) Invalidate(Rectangle.Inflate(bounds, 0, 1));
				}
			}
		}

		internal Rectangle GetInsertMarkBounds()
		{
			if (_insertMark < 0 || _virtualRows.Count == 0) return Rectangle.Empty;
			bool isEnd = _insertMark >= _virtualRows.Count;
			var row = GetRowBounds(isEnd ? _virtualRows.Count - 1 : _insertMark);
			int height = LogicalToDeviceUnits(2);
			return new Rectangle(0, (isEnd ? row.Bottom : row.Top) - (height / 2), ClientSize.Width, height);
		}

		private Rectangle GetRowBounds(int row)
		{
			var rc = new RECT { left = LVIR_BOUNDS };
			_ = SendMessage(Handle, LVM_GETITEMRECT, new IntPtr(row), ref rc);
			return Rectangle.FromLTRB(rc.left, rc.top, rc.right, rc.bottom);
		}

		private void PaintInsertMark()
		{
			if (GetInsertMarkBounds() is not { IsEmpty: false } bounds) return;
			var color = _theme is { IsHighContrast: false } theme ? ThemeManager.EnsureContrast(theme.Accent, BackColor, 3.0) : ForeColor;
			using var g = CreateGraphics();
			using var brush = new SolidBrush(color);
			g.FillRectangle(brush, bounds);
		}

		/// <summary>The row before which something goes that is dropped at this height.</summary>
		internal int GetInsertIndex(int y)
		{
			if (_virtualRows.Count == 0) return 0;
			int top = GetTopRow();
			var first = GetRowBounds(top);
			return Math.Clamp(top + (int)Math.Round((y - first.Top) / (double)Math.Max(1, first.Height)), top, _virtualRows.Count);
		}

		/// <summary>Near the upper or the lower edge, the list goes on by one row.</summary>
		internal void ScrollNearEdge(int y)
		{
			if (_virtualRows.Count == 0) return;
			int top = GetTopRow();
			var first = GetRowBounds(top);
			int below = top + SendMessage(Handle, LVM_GETCOUNTPERPAGE, IntPtr.Zero, IntPtr.Zero).ToInt32();
			if (y < first.Top + (first.Height / 2) && top > 0) EnsureVisible(top - 1);
			else if (y > ClientSize.Height - first.Height && below < _virtualRows.Count) EnsureVisible(below);
		}

		private int GetTopRow() => SendMessage(Handle, LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero).ToInt32();

		public List<string> GetVisibleVirtualFilePaths(Rectangle paddedClient)
		{
			var visible = new List<string>();
			if (!VirtualMode || _virtualRows.Count == 0) return visible;

			if (!IsHandleCreated || paddedClient.Width <= 0 || paddedClient.Height <= 0)
			{
				int cap = Math.Min(_virtualRows.Count, Constants.MaxThumbnailCacheEntries);
				for (int i = 0; i < cap; i++)
				{
					visible.Add(_virtualRows[i].File.FilePath);
				}
				return visible;
			}

			if (View == View.Details)
			{
				int top = SendMessage(Handle, LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero).ToInt32();
				int perPage = SendMessage(Handle, LVM_GETCOUNTPERPAGE, IntPtr.Zero, IntPtr.Zero).ToInt32();
				int start = Math.Max(0, top - Math.Max(1, perPage));
				int end = Math.Min(_virtualRows.Count, top + Math.Max(1, perPage) * 2);
				for (int i = start; i < end; i++)
				{
					visible.Add(_virtualRows[i].File.FilePath);
				}
			}
			else
			{
				for (int i = 0; i < _virtualRows.Count; i++)
				{
					var rc = new RECT { left = LVIR_BOUNDS };
					if (SendMessage(Handle, LVM_GETITEMRECT, new IntPtr(i), ref rc) != IntPtr.Zero)
					{
						var bounds = Rectangle.FromLTRB(rc.left, rc.top, rc.right, rc.bottom);
						if (bounds.IntersectsWith(paddedClient))
						{
							visible.Add(_virtualRows[i].File.FilePath);
						}
					}
				}
			}

			if (visible.Count == 0)
			{
				int cap = Math.Min(_virtualRows.Count, Constants.MaxThumbnailCacheEntries);
				for (int i = 0; i < cap; i++)
				{
					visible.Add(_virtualRows[i].File.FilePath);
				}
			}
			return visible;
		}

		/// <summary>
		/// Finds the next row whose name starts with the typed letters; Windows leaves this to a virtual list, and
		/// does not set <see cref="SearchForVirtualItemEventArgs.IsPrefixSearch"/> for typed letters.
		/// </summary>
		protected override void OnSearchForVirtualItem(SearchForVirtualItemEventArgs e)
		{
			base.OnSearchForVirtualItem(e);
			if (!e.IsTextSearch || string.IsNullOrEmpty(e.Text)) return;
			int count = _virtualRows.Count;
			int start = e.StartIndex >= 0 && e.StartIndex < count ? e.StartIndex : 0;
			for (int n = 0; n < count; n++)
			{
				int idx = (start + n) % count;
				string text = _virtualRows[idx].Columns is { Length: > 0 } columns ? columns[0] : string.Empty;
				if (text.StartsWith(e.Text, StringComparison.CurrentCultureIgnoreCase))
				{
					e.Index = idx;
					return;
				}
			}
		}

		protected override void OnRetrieveVirtualItem(RetrieveVirtualItemEventArgs e)
		{
			if (e.ItemIndex < 0 || e.ItemIndex >= _virtualRows.Count)
			{
				int colCount = Math.Max(1, Columns.Count);
				var blank = new string[colCount];
				for (int i = 0; i < colCount; i++) blank[i] = string.Empty;
				e.Item = new ListViewItem(blank);
				return;
			}

			if (_virtualItemCache.TryGetValue(e.ItemIndex, out var cached))
			{
				e.Item = cached;
				return;
			}

			var row = _virtualRows[e.ItemIndex];
			var cols = row.Columns;
			int minCols = Math.Max(1, Columns.Count);
			if (cols.Length < minCols)
			{
				var padded = new string[minCols];
				Array.Copy(cols, padded, cols.Length);
				for (int i = cols.Length; i < minCols; i++) padded[i] = string.Empty;
				cols = padded;
			}

			var item = new ListViewItem(cols)
			{
				Tag = row.File,
				BackColor = BackColor,
				ForeColor = row.File is { IsMissing: true } ? _missingForeColor : ForeColor,
				Font = Font
			};

			if (!string.IsNullOrEmpty(_nowPlayingPath) &&
				string.Equals(row.File.FilePath, _nowPlayingPath, StringComparison.OrdinalIgnoreCase))
			{
				item.Font = _nowPlayingFont ?? Font;
				item.BackColor = _nowPlayingBackColor;
				item.ForeColor = _nowPlayingForeColor;
			}

			if (View == View.LargeIcon)
			{
				// There are no columns beside a thumbnail, so its name says what was seen, for a screen reader too.
				if (row.File.Watch.State != WatchState.New) item.Text = UiStrings.Format("Watch_NameAndState", item.Text, PlaylistWatchColumns.DescribeState(row.File));
				item.ImageKey = row.ImageKey;
				if (_thumbnailImageIndexResolver != null)
				{
					int imgIdx = _thumbnailImageIndexResolver(row.ImageKey);
					if (imgIdx >= 0) item.ImageIndex = imgIdx;
				}
			}

			if (_virtualItemCache.Count >= MaxVirtualItemCacheEntries)
			{
				_virtualItemCache.Clear();
			}
			_virtualItemCache[e.ItemIndex] = item;
			e.Item = item;
		}

		/// <summary>Applies theme colors plus native dark/light scroll bars and header.</summary>
		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			BackColor = theme.ListBackground;
			ForeColor = theme.Foreground;
			_missingForeColor = theme.IsHighContrast
				? theme.Foreground
				: ThemeManager.EnsureContrast(ThemeManager.Blend(theme.Foreground, theme.ListBackground, 0.35f), theme.ListBackground, 4.5);
			if (VirtualMode)
			{
				_virtualItemCache.Clear();
			}
			WindowTheming.ApplyListView(this, theme);
			Invalidate();
		}

		protected override void OnHandleCreated(EventArgs e)
		{
			base.OnHandleCreated(e);
			if (_theme is { } theme)
			{
				WindowTheming.ApplyListView(this, theme);
			}
			if (VirtualMode)
			{
				if (_virtualRows.Count > 0)
				{
					VirtualListSize = _virtualRows.Count;
				}
				if (_pendingSelectionIndices is { Length: > 0 } sel)
				{
					_pendingSelectionIndices = null;
					for (int i = 0; i < sel.Length; i++)
					{
						if (sel[i] >= 0 && sel[i] < _virtualRows.Count)
						{
							SetNativeItemState(sel[i], LVIS_SELECTED, LVIS_SELECTED);
						}
					}
				}
				if (_pendingFocusIndex >= 0 && _pendingFocusIndex < _virtualRows.Count)
				{
					int focusIdx = _pendingFocusIndex;
					_pendingFocusIndex = -1;
					SetNativeItemState(focusIdx, LVIS_FOCUSED, LVIS_FOCUSED);
					EnsureVisible(focusIdx);
				}
			}
			else if (_pendingBulkItems is { Length: > 0 } pending)
			{
				_pendingBulkItems = null;
				SetItemCountHint(pending.Length);
				Items.AddRange(pending);
			}
			if (_sortColumn >= 0 && _sortOrder != SortOrder.None)
			{
				SetSortIndicator(_sortColumn, _sortOrder);
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing && VirtualMode)
			{
				_virtualItemCache.Clear();
				_virtualRows.Clear();
				_virtualPathToIndex.Clear();
			}
			base.Dispose(disposing);
		}

		protected override void OnResize(EventArgs e)
		{
			base.OnResize(e);
			if (Items.Count == 0) Invalidate();
			else if (View == View.LargeIcon) VisibleItemsChanged?.Invoke(this, EventArgs.Empty);
		}

		/// <summary>Windows sends <c>lParam == -1</c> when the context menu is triggered from the keyboard (Shift+F10 / Apps).</summary>
		internal static bool IsKeyboardContextMenu(IntPtr lParam) =>
			lParam == new IntPtr(-1) || lParam.ToInt64() == 0xFFFFFFFFL;

		/// <summary>Returns true when a mouse-initiated <c>WM_CONTEXTMENU</c> lands on empty space in Details view and should be suppressed.
		/// Keyboard-initiated context menus (<c>lParam == -1</c>) are never suppressed.</summary>
		internal bool ShouldSuppressContextMenu(IntPtr lParam, Point clientPoint)
		{
			if (View != View.Details || IsKeyboardContextMenu(lParam))
			{
				return false;
			}
			var hit = HitTest(clientPoint);
			return hit.Location == ListViewHitTestLocations.None && hit.Item == null;
		}

		/// <summary>Pre-allocates native storage for an upcoming bulk insert.</summary>
		public void SetItemCountHint(int count)
		{
			if (!IsHandleCreated || count <= 0) return;
			_ = SendMessage(Handle, LVM_SETITEMCOUNT, (IntPtr)count, IntPtr.Zero);
		}

		/// <summary>Groups a bulk mutation so per-row selection notifications are suppressed and a single
		/// <c>EVENT_OBJECT_REORDER</c> accessibility event is raised when the outermost scope exits.</summary>
		public IDisposable BeginBulkUpdate(bool announceReorderOnEnd = true)
		{
			_bulkUpdateDepth++;
			_bulkPendingReorder |= announceReorderOnEnd;
			BeginUpdate();
			return new BulkUpdateScope(this);
		}

		private void EndBulkUpdate()
		{
			bool announceReorder = false;
			bool sawSelectionChange = false;
			try
			{
				EndUpdate();
			}
			finally
			{
				if (_bulkUpdateDepth > 0) _bulkUpdateDepth--;
				if (_bulkUpdateDepth == 0)
				{
					announceReorder = _bulkPendingReorder;
					sawSelectionChange = _bulkSawSelectionChange;
					_bulkPendingReorder = false;
					_bulkSawSelectionChange = false;
				}
			}

			if (sawSelectionChange)
			{
				OnSelectedIndexChanged(EventArgs.Empty);
			}
			if (announceReorder)
			{
				BulkReorderEventCountForTests++;
				if (IsHandleCreated)
				{
					NotifyWinEvent(EVENT_OBJECT_REORDER, Handle, OBJID_CLIENT, CHILDID_SELF);
				}
			}
		}

		private sealed class BulkUpdateScope : IDisposable
		{
			private PlaylistListView? _owner;

			public BulkUpdateScope(PlaylistListView owner)
			{
				_owner = owner;
			}

			public void Dispose()
			{
				var owner = System.Threading.Interlocked.Exchange(ref _owner, null);
				owner?.EndBulkUpdate();
			}
		}

		protected override void WndProc(ref Message m)
		{
			if (m.Msg == WM_DESTROY && VirtualMode)
			{
				// Guard against dotnet/winforms #13922: ListView.ReleaseUiaProvider iterates Items.Count
				// on WM_DESTROY, triggering OnRetrieveVirtualItem + UiaDisconnectProvider for every row.
				_virtualItemCache.Clear();
				if (VirtualListSize > 0)
				{
					try
					{
						VirtualListSize = 0;
					}
					catch (ObjectDisposedException) { }
					catch (InvalidOperationException) { }
				}
			}

			if (_bulkUpdateDepth > 0 && m.Msg == WM_REFLECT_NOTIFY && m.LParam != IntPtr.Zero)
			{
				var nmhdr = Marshal.PtrToStructure<NMHDR>(m.LParam);
				if (nmhdr.code == LVN_ITEMCHANGING)
				{
					m.Result = IntPtr.Zero;
					return;
				}
				if (nmhdr.code is LVN_ITEMCHANGED or LVN_ODSTATECHANGED)
				{
					_bulkSawSelectionChange = true;
					SuppressedRowSelectionNotifyCountForTests++;
					m.Result = IntPtr.Zero;
					return;
				}
			}

			if (m.Msg == WM_REFLECT_NOTIFY && m.LParam != IntPtr.Zero && TryDrawWatchBar(ref m))
			{
				return;
			}

			if (m.Msg == WM_PAINT)
			{
				base.WndProc(ref m);
				PaintEmptyText();
				PaintInsertMark();
				return;
			}

			if (m.Msg == WM_NOTIFY && m.LParam != IntPtr.Zero && TryHandleHeaderNotify(ref m))
			{
				return;
			}

			if (m.Msg == WM_CONTEXTMENU && ShouldSuppressContextMenu(m.LParam, PointToClient(Cursor.Position)))
			{
				return;
			}

			base.WndProc(ref m);

			if (View == View.LargeIcon && (m.Msg is WM_VSCROLL or WM_HSCROLL or WM_MOUSEWHEEL or WM_KEYDOWN))
			{
				VisibleItemsChanged?.Invoke(this, EventArgs.Empty);
			}
		}

		/// <summary>
		/// A bar below the name, or below the thumbnail, shows how far a video was seen. It is drawn after the row, so
		/// that no selection covers it.
		/// </summary>
		private bool TryDrawWatchBar(ref Message m)
		{
			if (!VirtualMode || Marshal.PtrToStructure<NMHDR>(m.LParam).code != NM_CUSTOMDRAW) return false;
			var draw = Marshal.PtrToStructure<NMCUSTOMDRAW>(m.LParam);
			if (draw.dwDrawStage == CDDS_ITEMPOSTPAINT)
			{
				DrawWatchBar(draw.hdc, draw.dwItemSpec.ToInt32());
				m.Result = (IntPtr)CDRF_DODEFAULT;
				return true;
			}
			base.WndProc(ref m);
			if (draw.dwDrawStage == CDDS_ITEMPREPAINT) m.Result |= CDRF_NOTIFYPOSTPAINT;
			return true;
		}

		private void DrawWatchBar(IntPtr hdc, int index)
		{
			if (index < 0 || index >= _virtualRows.Count) return;
			double fraction = _virtualRows[index].File.Watch.Fraction;
			if (fraction <= 0) return;
			var bar = GetWatchBarBounds(index);
			if (bar.Width <= 0) return;

			var theme = _theme ?? ThemeManager.GetThemeColors(UITheme.ModernDark);
			var track = theme.IsHighContrast ? theme.Foreground : ThemeManager.Blend(theme.ListBackground, theme.Foreground, 0.3f);
			var seen = theme.IsHighContrast ? theme.Foreground : ThemeManager.EnsureContrast(theme.Accent, track, 3.0);
			using var g = Graphics.FromHdc(hdc);
			// With high contrast there is only one color, so what was not seen is a thinner line.
			using (var brush = new SolidBrush(track)) g.FillRectangle(brush, theme.IsHighContrast ? bar with { Y = bar.Bottom - 1, Height = 1 } : bar);
			using (var brush = new SolidBrush(seen)) g.FillRectangle(brush, bar with { Width = Math.Max(1, (int)Math.Round(bar.Width * fraction)) });
		}

		internal Rectangle GetWatchBarBounds(int index)
		{
			bool isDetails = View == View.Details;
			var rc = new RECT { left = isDetails ? LVIR_BOUNDS : LVIR_ICON };
			if (SendMessage(Handle, LVM_GETITEMRECT, new IntPtr(index), ref rc) == IntPtr.Zero) return Rectangle.Empty;
			// A row leaves two pixels below the letters that reach down.
			int height = LogicalToDeviceUnits(isDetails ? 2 : 4);
			int margin = LogicalToDeviceUnits(4);
			int width = isDetails ? (Columns.Count > 0 ? Columns[0].Width : 0) : rc.right - rc.left;
			return new Rectangle(rc.left + margin, rc.bottom - height, width - (margin * 2), height);
		}

		private void PaintEmptyText()
		{
			if (Items.Count > 0 || EmptyText.Length == 0)
			{
				// Rows added after the hint was drawn only invalidate themselves; clear the rest once.
				if (_paintedEmptyText)
				{
					_paintedEmptyText = false;
					Invalidate();
				}
				return;
			}

			using var g = CreateGraphics();
			var bounds = Rectangle.Inflate(ClientRectangle, -LogicalToDeviceUnits(16), 0);
			var hintColor = _theme is { IsHighContrast: true } hc
				? hc.Foreground
				: ThemeManager.EnsureContrast(ThemeManager.Blend(ForeColor, BackColor, 0.35f), BackColor, 4.5);
			TextRenderer.DrawText(g, EmptyText, Font, bounds, hintColor,
				TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
			_paintedEmptyText = true;
		}

		/// <summary>Replaces all items in one bulk operation. For large updates on an existing handle,
		/// the native handle is recreated so attached accessibility/UIA proxies do not receive thousands
		/// of per-row insert/update notifications.</summary>
		public void ReplaceItemsBulk(ListViewItem[] items, ListViewItem? focusItem = null, bool announceReorderOnEnd = true)
		{
			bool wasFocused = Focused;
			bool recreateHandle = IsHandleCreated && !Disposing && !IsDisposed &&
				(Items.Count >= BulkHandleRecreateThreshold || items.Length >= BulkHandleRecreateThreshold);

			using (BeginBulkUpdate(announceReorderOnEnd: announceReorderOnEnd))
			{
				if (recreateHandle)
				{
					Items.Clear();
					_pendingBulkItems = items;
					try
					{
						RecreateHandle();
					}
					finally
					{
						_pendingBulkItems = null;
					}
					if (wasFocused)
					{
						Focus();
					}
				}
				else
				{
					Items.Clear();
					if (items.Length > 0)
					{
						SetItemCountHint(items.Length);
						Items.AddRange(items);
					}
				}

				if (focusItem != null && focusItem.ListView == this)
				{
					focusItem.Focused = true;
					focusItem.EnsureVisible();
				}
			}
		}

		/// <summary>Shows the native sort arrow on <paramref name="column"/> (or on no column when it is -1).</summary>
		public void SetSortIndicator(int column, SortOrder order)
		{
			_sortColumn = column;
			_sortOrder = order;
			if (!IsHandleCreated) return;
			var header = SendMessage(Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
			if (header == IntPtr.Zero) return;
			for (int i = 0; i < Columns.Count; i++)
			{
				var item = new HDITEM { mask = HDI_FORMAT };
				if (SendMessage(header, HDM_GETITEMW, (IntPtr)i, ref item) == IntPtr.Zero) continue;
				item.fmt &= ~(HDF_SORTUP | HDF_SORTDOWN);
				if (i == column && order != SortOrder.None)
				{
					item.fmt |= order == SortOrder.Ascending ? HDF_SORTUP : HDF_SORTDOWN;
				}
				_ = SendMessage(header, HDM_SETITEMW, (IntPtr)i, ref item);
			}
		}

		private bool TryHandleHeaderNotify(ref Message m)
		{
			var header = SendMessage(Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
			var nmhdr = Marshal.PtrToStructure<NMHDR>(m.LParam);
			if (header == IntPtr.Zero || nmhdr.hwndFrom != header) return false;

			switch (nmhdr.code)
			{
				case NM_CUSTOMDRAW when _theme is { } theme:
					// Themed headers ignore the list's ForeColor; set the text color per item instead.
					var draw = Marshal.PtrToStructure<NMCUSTOMDRAW>(m.LParam);
					if (draw.dwDrawStage == CDDS_PREPAINT)
					{
						m.Result = (IntPtr)CDRF_NOTIFYITEMDRAW;
						return true;
					}
					if (draw.dwDrawStage == CDDS_ITEMPREPAINT)
					{
						var headerTextColor = theme.IsHighContrast
							? theme.ButtonForeground
							: ThemeManager.Blend(theme.Foreground, theme.ListBackground, 0.15f);
						_ = SetTextColor(draw.hdc, ColorTranslator.ToWin32(headerTextColor));
						m.Result = (IntPtr)CDRF_DODEFAULT;
						return true;
					}
					return false;
				case NM_RCLICK:
					return RaiseHeaderRightClick(header);
				default:
					return false;
			}
		}

		private bool RaiseHeaderRightClick(IntPtr header)
		{
			var screen = Cursor.Position;
			var info = new HDHITTESTINFO { pt = screen };
			ScreenToClient(header, ref info.pt);
			var column = SendMessage(header, HDM_HITTEST, IntPtr.Zero, ref info).ToInt32();
			if (column < 0) return false;

			ColumnHeaderRightClicked?.Invoke(column, PointToClient(screen));
			return true;
		}

		private const int NM_CUSTOMDRAW = -12;
		private const int CDDS_PREPAINT = 0x00000001;
		private const int CDDS_ITEMPREPAINT = 0x00010001;
		private const int CDDS_ITEMPOSTPAINT = 0x00010002;
		private const int CDRF_DODEFAULT = 0x00000000;
		private const int CDRF_NOTIFYPOSTPAINT = 0x00000010;
		private const int CDRF_NOTIFYITEMDRAW = 0x00000020;

		[StructLayout(LayoutKind.Sequential)]
		private struct NMHDR
		{
			public IntPtr hwndFrom;
			public IntPtr idFrom;
			public int code;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct NMCUSTOMDRAW
		{
			public NMHDR hdr;
			public int dwDrawStage;
			public IntPtr hdc;
			public Rectangle rc;
			public IntPtr dwItemSpec;
			public uint uItemState;
			public IntPtr lItemlParam;
		}

		[DllImport("gdi32.dll")]
		private static extern int SetTextColor(IntPtr hdc, int color);

		private const int HDM_GETITEMW = 0x120B;
		private const int HDM_SETITEMW = 0x120C;
		private const uint HDI_FORMAT = 0x0004;
		private const int HDF_SORTDOWN = 0x0200;
		private const int HDF_SORTUP = 0x0400;

		[StructLayout(LayoutKind.Sequential)]
		private struct HDITEM
		{
			public uint mask;
			public int cxy;
			public IntPtr pszText;
			public IntPtr hbm;
			public int cchTextMax;
			public int fmt;
			public IntPtr lParam;
			public int iImage;
			public int iOrder;
			public uint type;
			public IntPtr pvFilter;
			public uint state;
		}

		[DllImport("user32.dll", EntryPoint = "SendMessageW")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref HDITEM lParam);

		[StructLayout(LayoutKind.Sequential)]
		private struct HDHITTESTINFO
		{
			public Point pt;
			public uint flags;
			public int iItem;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct LVITEM_STATE
		{
			public uint mask;
			public int iItem;
			public int iSubItem;
			public uint state;
			public uint stateMask;
			public IntPtr pszText;
			public int cchTextMax;
			public int iImage;
			public IntPtr lParam;
			public int iIndent;
			public int iGroupId;
			public uint cColumns;
			public IntPtr puColumns;
			public IntPtr piColFmt;
			public int iGroup;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct RECT
		{
			public int left;
			public int top;
			public int right;
			public int bottom;
		}

		[DllImport("user32.dll", EntryPoint = "SendMessageW")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref LVITEM_STATE lParam);

		[DllImport("user32.dll", EntryPoint = "SendMessageW")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref RECT lParam);

		[DllImport("user32.dll")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

		[DllImport("user32.dll")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref HDHITTESTINFO lParam);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool ScreenToClient(IntPtr hWnd, ref Point point);

		[DllImport("user32.dll")]
		private static extern void NotifyWinEvent(uint eventId, IntPtr hwnd, int idObject, int idChild);
	}
}
