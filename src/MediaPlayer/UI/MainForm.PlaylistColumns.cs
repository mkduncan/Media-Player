using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		internal ToolStripMenuItem SortByMenuForTests => _sortByMenu;
		internal ToolStripMenuItem ColumnsMenuForTests => _columnsMenu;
		internal string? PrimarySortColumnKeyForTests
		{
			get
			{
				lock (_stateLock) return _sortStack.Entries.Count > 0 ? _sortStack.Entries[0].ColumnKey : null;
			}
		}
		internal void PopulateSortByMenuForTests() => PopulateSortBySubmenu(_sortByMenu);
		internal void PopulateColumnsMenuForTests() => PopulateColumnsSubmenu(_columnsMenu);

		private void SortPlaylistByKey(string key, SortOrder? forceOrder = null)
		{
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

		private void PopulateSortBySubmenu(ToolStripMenuItem sortByMenu)
		{
			sortByMenu.DropDownItems.Clear();
			PlaylistSortEntry? primary = null;
			lock (_stateLock)
			{
				if (_sortStack.Entries.Count > 0) primary = _sortStack.Entries[0];
			}

			foreach (var spec in PlaylistColumns.GetSpecs(_showExtendedPlaylistColumns))
			{
				var capturedKey = spec.Key;
				var colItem = new ToolStripMenuItem(spec.Header, null, (_, __) => SortPlaylistByKey(capturedKey))
				{
					Checked = primary != null && string.Equals(primary.Value.ColumnKey, capturedKey, StringComparison.OrdinalIgnoreCase)
				};
				colItem.DropDownItems.Add(new ToolStripMenuItem("Sort Ascending", null, (_, __) => SortPlaylistByKey(capturedKey, SortOrder.Ascending)));
				colItem.DropDownItems.Add(new ToolStripMenuItem("Sort Descending", null, (_, __) => SortPlaylistByKey(capturedKey, SortOrder.Descending)));
				colItem.DropDownItems.Add(new ToolStripSeparator());
				for (int level = 1; level <= PlaylistSortStack.MaxLevels; level++)
				{
					int capturedLevel = level;
					colItem.DropDownItems.Add(new ToolStripMenuItem($"Set as Sort #{level} (Ascending)", null, (_, __) => SetSortLevel(capturedLevel, capturedKey, SortOrder.Ascending)));
					colItem.DropDownItems.Add(new ToolStripMenuItem($"Set as Sort #{level} (Descending)", null, (_, __) => SetSortLevel(capturedLevel, capturedKey, SortOrder.Descending)));
				}
				sortByMenu.DropDownItems.Add(colItem);
			}
			sortByMenu.DropDownItems.Add(new ToolStripSeparator());
			sortByMenu.DropDownItems.Add(new ToolStripMenuItem("Clear All Sort Levels", null, (_, __) => ChangeSortStack(stack => stack.Clear())));
		}

		internal ContextMenuStrip? BuildColumnHeaderContextMenuForTests(int displayColumn) =>
			BuildColumnHeaderContextMenu(displayColumn);

		private void OnPlaylistColumnHeaderRightClicked(int displayColumn, Point location)
		{
			var menu = BuildColumnHeaderContextMenu(displayColumn);
			if (menu == null) return;
			menu.Closed += (_, __) => BeginInvoke(new Action(() => menu.Dispose()));
			menu.Show(_playlistView, location);
		}

		private ContextMenuStrip? BuildColumnHeaderContextMenu(int displayColumn)
		{
			if (_playlistView.View != View.Details) return null;
			var specIndex = _columnLayout.SpecIndexFromDisplay(displayColumn, _showExtendedPlaylistColumns);
			if (specIndex < 0) return null;
			var specs = PlaylistColumns.GetSpecs(_showExtendedPlaylistColumns);
			var spec = specs[specIndex];

			var menu = BuildThemedContextMenu();
			menu.Items.Add(new ToolStripMenuItem("Sort Ascending", null, (_, __) =>
			{
				SortPlaylist(displayColumn, SortOrder.Ascending);
				menu.Close();
			}));
			menu.Items.Add(new ToolStripMenuItem("Sort Descending", null, (_, __) =>
			{
				SortPlaylist(displayColumn, SortOrder.Descending);
				menu.Close();
			}));
			menu.Items.Add(new ToolStripSeparator());
			menu.Items.Add(new ToolStripMenuItem("Hide This Column", null, (_, __) =>
			{
				HidePlaylistColumn(spec.Key);
				menu.Close();
			})
			{
				Enabled = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns).Count > 1
			});
			menu.Items.Add(new ToolStripSeparator());

			var sortByMenu = new ToolStripMenuItem("Sort By");
			for (int level = 1; level <= PlaylistSortStack.MaxLevels; level++)
			{
				int capturedLevel = level;
				sortByMenu.DropDownItems.Add(new ToolStripMenuItem($"Set as Sort #{level} (Ascending)", null, (_, __) =>
				{
					SetSortLevel(capturedLevel, spec.Key, SortOrder.Ascending);
					menu.Close();
				}));
				sortByMenu.DropDownItems.Add(new ToolStripMenuItem($"Set as Sort #{level} (Descending)", null, (_, __) =>
				{
					SetSortLevel(capturedLevel, spec.Key, SortOrder.Descending);
					menu.Close();
				}));
			}
			sortByMenu.DropDownItems.Add(new ToolStripSeparator());
			sortByMenu.DropDownItems.Add(new ToolStripMenuItem("Clear All Sort Levels", null, (_, __) =>
			{
				ChangeSortStack(stack => stack.Clear());
				menu.Close();
			}));
			menu.Items.Add(sortByMenu);
			return menu;
		}

		private void HidePlaylistColumn(string key)
		{
			// Hiding the last visible column would leave an empty, unusable header.
			if (_columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns).Count <= 1) return;
			_columnLayout.HideColumn(key);
			ConfigurePlaylistColumns();
			_ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true);
			RequestSaveUserSettings();
		}

		private void ShowPlaylistColumn(string key)
		{
			_columnLayout.ShowColumn(key);
			ConfigurePlaylistColumns();
			_ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true);
			RequestSaveUserSettings();
		}

		private void BuildPlaylistColumnsContextMenu(ContextMenuStrip menu)
		{
			var columnsMenu = new ToolStripMenuItem("Columns");
			// Built on every open: the column set changes with Extended Columns and the check state changes
			// from the header menu, so a menu built once at startup would go stale.
			columnsMenu.DropDownItems.Add(new ToolStripMenuItem("(placeholder)"));
			columnsMenu.DropDownOpening += (_, __) => PopulateColumnsSubmenu(columnsMenu);
			menu.Items.Add(new ToolStripSeparator());
			menu.Items.Add(columnsMenu);
		}

		private void PopulateColumnsSubmenu(ToolStripMenuItem columnsMenu)
		{
			columnsMenu.DropDownItems.Clear();
			var visibleCount = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns).Count;
			foreach (var spec in PlaylistColumns.GetSpecs(_showExtendedPlaylistColumns))
			{
				var capturedKey = spec.Key;
				var isVisible = !_columnLayout.IsHidden(capturedKey);
				columnsMenu.DropDownItems.Add(new ToolStripMenuItem(spec.Header, null, (_, __) =>
				{
					if (isVisible) HidePlaylistColumn(capturedKey);
					else ShowPlaylistColumn(capturedKey);
				})
				{
					Checked = isVisible,
					Enabled = !isVisible || visibleCount > 1
				});
			}
			columnsMenu.DropDownItems.Add(new ToolStripSeparator());
			columnsMenu.DropDownItems.Add(new ToolStripMenuItem("Reset Columns to Default", null, (_, __) =>
			{
				_columnLayout.Reset(_showExtendedPlaylistColumns);
				ConfigurePlaylistColumns();
				_ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true);
				RequestSaveUserSettings();
			}));
		}

		private void SetSortLevel(int level, string columnKey, SortOrder order) =>
			ChangeSortStack(stack => stack.SetLevel(level, columnKey, order));

		/// <summary>Applies <paramref name="change"/> to the sort stack, reorders the playlist, and persists it.</summary>
		private void ChangeSortStack(Action<PlaylistSortStack> change)
		{
			lock (_stateLock)
			{
				change(_sortStack);
			}
			ApplyPlaylistSortStack();
			RequestSaveUserSettings();
		}

		private void ApplyPlaylistSortStack()
		{
			bool sorted;
			lock (_stateLock)
			{
				sorted = SortPlaylistLocked();
			}
			UpdateSortIndicator();
			if (sorted)
			{
				UpdatePlaylistView();
			}
		}

		/// <summary>Shows the header arrow for the primary sort level.</summary>
		private void UpdateSortIndicator()
		{
			PlaylistSortEntry? primary = null;
			lock (_stateLock)
			{
				if (_sortStack.Entries.Count > 0)
				{
					primary = _sortStack.Entries[0];
				}
			}
			if (primary == null)
			{
				_playlistView.SetSortIndicator(-1, SortOrder.None);
				return;
			}
			var specIndex = PlaylistColumns.IndexOfKey(primary.Value.ColumnKey, _showExtendedPlaylistColumns);
			var column = specIndex < 0 ? -1 : _columnLayout.DisplayIndexFromSpec(specIndex, _showExtendedPlaylistColumns);
			_playlistView.SetSortIndicator(column, primary.Value.Order);
		}
	}
}
