using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private string? _activeReorderColumnKey;

		internal ToolStripMenuItem SortByMenuForTests => _sortByMenu;
		internal ToolStripMenuItem ColumnsMenuForTests => _columnsMenu;
		internal string? ActiveReorderColumnKeyForTests => _activeReorderColumnKey;
		internal IReadOnlyList<string> VisibleColumnKeysForTests => _columnLayout.GetOrderedVisibleKeys(_showExtendedPlaylistColumns);
		internal string? PrimarySortColumnKeyForTests
		{
			get
			{
				lock (_stateLock) return _sortStack.Entries.Count > 0 ? _sortStack.Entries[0].ColumnKey : null;
			}
		}
		internal void PopulateSortByMenuForTests() => PopulateSortBySubmenu(_sortByMenu);
		internal void PopulateColumnsMenuForTests() => PopulateColumnsSubmenu(_columnsMenu);
		internal void SortPlaylistByKeyForTests(string key, SortOrder? forceOrder = null) => SortPlaylistByKey(key, forceOrder);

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
				colItem.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Column_SortAscending"), null, (_, __) => SortPlaylistByKey(capturedKey, SortOrder.Ascending)));
				colItem.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Column_SortDescending"), null, (_, __) => SortPlaylistByKey(capturedKey, SortOrder.Descending)));
				colItem.DropDownItems.Add(new ToolStripSeparator());
				for (int level = 1; level <= PlaylistSortStack.MaxLevels; level++)
				{
					int capturedLevel = level;
					colItem.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Format("Column_SetSortLevelAsc", level), null, (_, __) => SetSortLevel(capturedLevel, capturedKey, SortOrder.Ascending)));
					colItem.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Format("Column_SetSortLevelDesc", level), null, (_, __) => SetSortLevel(capturedLevel, capturedKey, SortOrder.Descending)));
				}
				sortByMenu.DropDownItems.Add(colItem);
			}
			sortByMenu.DropDownItems.Add(new ToolStripSeparator());
			sortByMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_View_OwnOrder"), null, (_, __) => ShowOwnOrder())
			{
				Checked = primary?.ColumnKey == PlaylistSortStack.OwnOrderKey
			});
			sortByMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Column_ClearAllSortLevels"), null, (_, __) => ChangeSortStack(stack => stack.Clear())));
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
			menu.Items.Add(new ToolStripMenuItem(UiStrings.Get("Column_SortAscending"), null, (_, __) =>
			{
				SortPlaylist(displayColumn, SortOrder.Ascending);
				menu.Close();
			}));
			menu.Items.Add(new ToolStripMenuItem(UiStrings.Get("Column_SortDescending"), null, (_, __) =>
			{
				SortPlaylist(displayColumn, SortOrder.Descending);
				menu.Close();
			}));
			menu.Items.Add(new ToolStripSeparator());
			var visibleCount = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns).Count;
			menu.Items.Add(new ToolStripMenuItem(UiStrings.Get("Column_MoveLeft"), null, (_, __) =>
			{
				MovePlaylistColumn(spec.Key, -1);
				menu.Close();
			})
			{
				Enabled = displayColumn > 0,
				ShortcutKeyDisplayString = "Ctrl+Shift+Left"
			});
			menu.Items.Add(new ToolStripMenuItem(UiStrings.Get("Column_MoveRight"), null, (_, __) =>
			{
				MovePlaylistColumn(spec.Key, 1);
				menu.Close();
			})
			{
				Enabled = displayColumn < visibleCount - 1,
				ShortcutKeyDisplayString = "Ctrl+Shift+Right"
			});
			menu.Items.Add(new ToolStripSeparator());
			menu.Items.Add(new ToolStripMenuItem(UiStrings.Get("Column_HideThis"), null, (_, __) =>
			{
				HidePlaylistColumn(spec.Key);
				menu.Close();
			})
			{
				Enabled = visibleCount > 1
			});
			menu.Items.Add(new ToolStripSeparator());

			var sortByMenu = new ToolStripMenuItem(UiStrings.Get("Menu_View_SortBy"));
			for (int level = 1; level <= PlaylistSortStack.MaxLevels; level++)
			{
				int capturedLevel = level;
				sortByMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Format("Column_SetSortLevelAsc", level), null, (_, __) =>
				{
					SetSortLevel(capturedLevel, spec.Key, SortOrder.Ascending);
					menu.Close();
				}));
				sortByMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Format("Column_SetSortLevelDesc", level), null, (_, __) =>
				{
					SetSortLevel(capturedLevel, spec.Key, SortOrder.Descending);
					menu.Close();
				}));
			}
			sortByMenu.DropDownItems.Add(new ToolStripSeparator());
			sortByMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Column_ClearAllSortLevels"), null, (_, __) =>
			{
				ChangeSortStack(stack => stack.Clear());
				menu.Close();
			}));
			menu.Items.Add(sortByMenu);
			return menu;
		}

		private string? ResolveActiveReorderColumnKey()
		{
			if (_playlistViewMode != PlaylistViewMode.Details) return null;
			var visibleSpecs = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns);
			if (visibleSpecs.Count < 2) return null;
			if (!string.IsNullOrWhiteSpace(_activeReorderColumnKey) &&
				visibleSpecs.Any(s => string.Equals(s.Key, _activeReorderColumnKey, StringComparison.OrdinalIgnoreCase)))
			{
				return _activeReorderColumnKey;
			}
			string? primaryKey;
			lock (_stateLock)
			{
				primaryKey = _sortStack.Entries.Count > 0 ? _sortStack.Entries[0].ColumnKey : null;
			}
			if (!string.IsNullOrWhiteSpace(primaryKey) &&
				visibleSpecs.Any(s => string.Equals(s.Key, primaryKey, StringComparison.OrdinalIgnoreCase)))
			{
				return primaryKey;
			}
			return visibleSpecs[0].Key;
		}

		private bool MovePlaylistColumn(string key, int delta)
		{
			if (_playlistViewMode != PlaylistViewMode.Details)
			{
				SetStatus(UiStrings.Get("Column_SwitchToDetails"));
				return false;
			}
			var specIndex = PlaylistColumns.IndexOfKey(key, _showExtendedPlaylistColumns);
			if (specIndex < 0) return false;
			var spec = PlaylistColumns.GetSpecs(_showExtendedPlaylistColumns)[specIndex];
			if (!_columnLayout.MoveColumnByKey(key, delta, _showExtendedPlaylistColumns))
			{
				if (_columnLayout.DisplayIndexFromSpec(specIndex, _showExtendedPlaylistColumns) >= 0)
				{
					_activeReorderColumnKey = spec.Key;
					var edgeMessage = UiStrings.Format("Column_AlreadyAtEdge", spec.Header, UiStrings.Get(delta < 0 ? "Column_DirectionLeft" : "Column_DirectionRight"));
					SetStatus(edgeMessage);
					if (_playlistView.IsHandleCreated)
					{
						_playlistView.AccessibilityObject.RaiseAutomationNotification(
							AutomationNotificationKind.ActionCompleted,
							AutomationNotificationProcessing.ImportantMostRecent,
							edgeMessage);
					}
				}
				return false;
			}

			_activeReorderColumnKey = spec.Key;
			ConfigurePlaylistColumns();
			_ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true);
			RequestSaveUserSettings();

			var newPos = _columnLayout.DisplayIndexFromSpec(specIndex, _showExtendedPlaylistColumns) + 1;
			var total = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns).Count;
			var direction = UiStrings.Get(delta < 0 ? "Column_DirectionLeft" : "Column_DirectionRight");
			var message = UiStrings.Format("Column_Moved", spec.Header, direction, newPos, total);
			SetStatus(message);
			if (_playlistView.IsHandleCreated)
			{
				_playlistView.AccessibilityObject.RaiseAutomationNotification(
					AutomationNotificationKind.ActionCompleted,
					AutomationNotificationProcessing.ImportantMostRecent,
					message);
			}
			return true;
		}

		private void MoveActivePlaylistColumn(int delta)
		{
			if (_playlistViewMode != PlaylistViewMode.Details)
			{
				SetStatus(UiStrings.Get("Column_SwitchToDetails"));
				return;
			}
			var key = ResolveActiveReorderColumnKey();
			if (key != null) MovePlaylistColumn(key, delta);
		}

		private void HidePlaylistColumn(string key)
		{
			// Hiding the last visible column would leave an empty, unusable header.
			if (_columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns).Count <= 1) return;
			if (string.Equals(_activeReorderColumnKey, key, StringComparison.OrdinalIgnoreCase))
			{
				_activeReorderColumnKey = null;
			}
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
			var columnsMenu = new ToolStripMenuItem(UiStrings.Get("Menu_View_Columns"));
			// Built on every open: the column set changes with Extended Columns and the check state changes
			// from the header menu, so a menu built once at startup would go stale.
			columnsMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_View_Placeholder")));
			columnsMenu.DropDownOpening += (_, __) => PopulateColumnsSubmenu(columnsMenu);
			menu.Items.Add(new ToolStripSeparator());
			menu.Items.Add(columnsMenu);
		}

		private void PopulateColumnsSubmenu(ToolStripMenuItem columnsMenu)
		{
			columnsMenu.DropDownItems.Clear();
			var visibleSpecs = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns);
			var visibleCount = visibleSpecs.Count;
			var canReorder = _playlistViewMode == PlaylistViewMode.Details && visibleCount > 1;

			var moveLeftMenu = new ToolStripMenuItem(UiStrings.Get("Column_MoveLeft"))
			{
				Enabled = canReorder,
				ShortcutKeyDisplayString = "Ctrl+Shift+Left"
			};
			var moveRightMenu = new ToolStripMenuItem(UiStrings.Get("Column_MoveRight"))
			{
				Enabled = canReorder,
				ShortcutKeyDisplayString = "Ctrl+Shift+Right"
			};
			for (int i = 0; i < visibleSpecs.Count; i++)
			{
				var capturedKey = visibleSpecs[i].Key;
				var header = visibleSpecs[i].Header;
				moveLeftMenu.DropDownItems.Add(new ToolStripMenuItem(header, null, (_, __) => MovePlaylistColumn(capturedKey, -1))
				{
					Enabled = canReorder && i > 0
				});
				moveRightMenu.DropDownItems.Add(new ToolStripMenuItem(header, null, (_, __) => MovePlaylistColumn(capturedKey, 1))
				{
					Enabled = canReorder && i < visibleCount - 1
				});
			}
			columnsMenu.DropDownItems.Add(moveLeftMenu);
			columnsMenu.DropDownItems.Add(moveRightMenu);
			columnsMenu.DropDownItems.Add(new ToolStripSeparator());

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
			columnsMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Column_ResetToDefault"), null, (_, __) =>
			{
				_activeReorderColumnKey = null;
				_columnLayout.Reset(_showExtendedPlaylistColumns);
				ConfigurePlaylistColumns();
				_ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true);
				RequestSaveUserSettings();
			}));
		}

		private void SetSortLevel(int level, string columnKey, SortOrder order) =>
			ChangeSortStack(stack => stack.SetLevel(level, columnKey, order));

		/// <summary>Applies <paramref name="change"/> to the sort stack, reorders the playlist, and persists it.</summary>
		/// <param name="isReordered">The change puts the playlist in order itself, and the caller shows it.</param>
		private void ChangeSortStack(Action<PlaylistSortStack> change, bool isReordered = false)
		{
			lock (_stateLock)
			{
				change(_sortStack);
			}
			if (isReordered) UpdateSortIndicator();
			else ApplyPlaylistSortStack();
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
