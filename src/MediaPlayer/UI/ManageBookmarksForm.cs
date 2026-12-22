using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	/// <summary>
	/// Accessible, themed dialog for listing, jumping to, renaming, and deleting per-file video bookmarks.
	/// </summary>
	internal sealed class ManageBookmarksForm : Form, IThemeAwareForm
	{
		private readonly PlaylistDatabase _database;
		private readonly string _filePath;
		private readonly Func<VideoBookmark, Task> _onJump;
		private readonly Action? _onBookmarksChanged;
		private ThemeColors _theme;
		private ThemeColors _baseCustomTheme;
		private bool _userPreferenceSubscribed;

		private ListBox _bookmarkList = null!;
		private TextBox _nameTextBox = null!;
		private Button _jumpButton = null!;
		private Button _renameButton = null!;
		private Button _deleteButton = null!;
		private Button _closeButton = null!;
		private Label _statusLabel = null!;
		private List<VideoBookmark> _bookmarks = new();

		private sealed class BookmarkListEntry(VideoBookmark bookmark)
		{
			public VideoBookmark Bookmark { get; } = bookmark;
			public override string ToString() => FormatBookmarkListItem(Bookmark);
		}

		internal static string FormatBookmarkListItem(VideoBookmark bookmark) =>
			$"{VideoFileInfo.FormatTime(bookmark.PositionMs)} - {bookmark.Name}";

		public ManageBookmarksForm(
			PlaylistDatabase database,
			string filePath,
			ThemeColors theme,
			Func<VideoBookmark, Task> onJump,
			Action? onBookmarksChanged = null)
		{
			_database = database ?? throw new ArgumentNullException(nameof(database));
			_filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
			_onJump = onJump ?? throw new ArgumentNullException(nameof(onJump));
			_onBookmarksChanged = onBookmarksChanged;
			_baseCustomTheme = !theme.IsHighContrast ? theme : ThemeManager.GetThemeColors(UITheme.ModernDark);
			_theme = theme;

			InitializeComponent();
			ApplyTheme();
			SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
			_userPreferenceSubscribed = true;
			Disposed += (_, __) =>
			{
				if (_userPreferenceSubscribed)
				{
					SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
					_userPreferenceSubscribed = false;
				}
			};
			Shown += async (_, __) => await ReloadBookmarksAsync();
		}

		internal ListBox BookmarksListBoxForTests => _bookmarkList;
		internal TextBox RenameTextBoxForTests => _nameTextBox;
		internal Button JumpButtonForTests => _jumpButton;
		internal Button RenameButtonForTests => _renameButton;
		internal Button DeleteButtonForTests => _deleteButton;
		internal Button CloseButtonForTests => _closeButton;

		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			if (!theme.IsHighContrast) _baseCustomTheme = theme;
			ApplyTheme();
		}

		private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
		{
			if (!ThemeManager.ShouldRefreshThemeOnPreferenceChange(e.Category)) return;
			UiHelpers.SafeInvoke(this, () =>
			{
				var effective = ThemeManager.IsHighContrastActive()
					? ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, ThemeManager.GetCurrentSystemColors())
					: _baseCustomTheme;
				ApplyTheme(effective);
			}, "ManageBookmarksPreferenceChanged");
		}

		private void InitializeComponent()
		{
			var title = UiStrings.Get("Bookmarks_Title");
			Text = title;
			AccessibleName = title;
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			Size = new Size(720, 420);
			MinimumSize = new Size(560, 320);
			StartPosition = FormStartPosition.CenterParent;
			KeyPreview = true;

			_bookmarkList = new ListBox
			{
				Dock = DockStyle.Fill,
				DrawMode = DrawMode.OwnerDrawFixed,
				ItemHeight = Math.Max(22, Font.Height + 6),
				BorderStyle = BorderStyle.FixedSingle,
				IntegralHeight = false,
				HorizontalScrollbar = true,
				SelectionMode = SelectionMode.One,
				AccessibleName = UiStrings.Get("Bookmarks_ListAcc"),
				TabStop = true
			};
			_bookmarkList.DrawItem += BookmarkList_DrawItem;
			_bookmarkList.SelectedIndexChanged += (_, __) => UpdateActionStates();
			_bookmarkList.DoubleClick += async (_, __) => await JumpSelectedAsync();
			_bookmarkList.KeyDown += async (_, e) =>
			{
				if (e.KeyCode == Keys.Enter)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					await JumpSelectedAsync();
				}
			};
			FontChanged += (_, __) =>
			{
				if (_bookmarkList != null)
				{
					_bookmarkList.ItemHeight = Math.Max(22, Font.Height + 6);
				}
			};

			var bottomPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Bottom,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 1,
				RowCount = 2,
				Padding = new Padding(12, 8, 12, 8)
			};
			bottomPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			bottomPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			bottomPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			var actionRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				FlowDirection = FlowDirection.LeftToRight,
				WrapContents = true,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Margin = Padding.Empty
			};

			var nameLabel = new Label
			{
				Text = UiStrings.Get("Bookmarks_NameLabel"),
				AutoSize = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 5, 6, 3),
				AccessibleName = UiStrings.Get("Bookmarks_NameLabelAcc")
			};

			_nameTextBox = new TextBox
			{
				Width = 210,
				MaxLength = BookmarkHelper.MaxNameLength,
				PlaceholderText = UiStrings.Get("Bookmarks_NamePlaceholder"),
				AccessibleName = UiStrings.Get("Bookmarks_NameAcc"),
				Margin = new Padding(0, 2, 8, 2),
				TabStop = true
			};

			_jumpButton = new Button
			{
				Text = UiStrings.Get("Common_JumpMnemonic"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(68, 26),
				Padding = new Padding(8, 0, 8, 0),
				Enabled = false,
				AccessibleName = UiStrings.Get("Bookmarks_JumpAcc"),
				Margin = new Padding(0, 1, 6, 1),
				TabStop = true
			};
			_jumpButton.Click += async (_, __) => await JumpSelectedAsync();

			_renameButton = new Button
			{
				Text = UiStrings.Get("Common_RenameMnemonic"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(74, 26),
				Padding = new Padding(8, 0, 8, 0),
				Enabled = false,
				AccessibleName = UiStrings.Get("Bookmarks_RenameAcc"),
				Margin = new Padding(0, 1, 6, 1),
				TabStop = true
			};
			_renameButton.Click += async (_, __) => await RenameSelectedAsync();

			_deleteButton = new Button
			{
				Text = UiStrings.Get("Common_DeleteMnemonic"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(68, 26),
				Padding = new Padding(8, 0, 8, 0),
				Enabled = false,
				AccessibleName = UiStrings.Get("Bookmarks_DeleteAcc"),
				Margin = new Padding(0, 1, 6, 1),
				TabStop = true
			};
			_deleteButton.Click += async (_, __) => await DeleteSelectedAsync();

			_closeButton = new Button
			{
				Text = UiStrings.Get("Common_CloseMnemonic"),
				DialogResult = DialogResult.Cancel,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(64, 26),
				Padding = new Padding(8, 0, 8, 0),
				AccessibleName = UiStrings.Get("Common_Close"),
				Margin = new Padding(0, 1, 0, 1),
				TabStop = true
			};
			_closeButton.Click += (_, __) => Close();

			_statusLabel = new Label
			{
				AutoSize = true,
				Margin = new Padding(0, 6, 0, 2),
				Text = UiStrings.Get("Bookmarks_Loading"),
				AccessibleName = UiStrings.Get("Bookmarks_StatusAcc")
			};

			actionRow.Controls.AddRange(new Control[]
			{
				nameLabel,
				_nameTextBox,
				_jumpButton,
				_renameButton,
				_deleteButton,
				_closeButton
			});
			bottomPanel.Controls.Add(actionRow, 0, 0);
			bottomPanel.Controls.Add(_statusLabel, 0, 1);

			Controls.Add(_bookmarkList);
			Controls.Add(bottomPanel);
			CancelButton = _closeButton;
			KeyDown += (_, e) =>
			{
				if (e.KeyCode == Keys.Escape)
				{
					e.Handled = true;
					Close();
				}
			};
		}

		private void BookmarkList_DrawItem(object? sender, DrawItemEventArgs e)
		{
			if (e.Index < 0 || e.Index >= _bookmarkList.Items.Count) return;
			bool selected = (e.State & DrawItemState.Selected) != 0;
			var bg = selected ? _theme.Highlight : _theme.ListBackground;
			var fg = selected ? _theme.HighlightText : _theme.Foreground;
			using (var brush = new SolidBrush(bg))
			{
				e.Graphics.FillRectangle(brush, e.Bounds);
			}
			var text = _bookmarkList.GetItemText(_bookmarkList.Items[e.Index]);
			var textBounds = Rectangle.Inflate(e.Bounds, -6, 0);
			TextRenderer.DrawText(
				e.Graphics,
				text,
				e.Font ?? _bookmarkList.Font,
				textBounds,
				fg,
				TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
			e.DrawFocusRectangle();
		}

		private void ApplyTheme()
		{
			BackColor = _theme.Background;
			ForeColor = _theme.Foreground;
			_bookmarkList.BackColor = _theme.ListBackground;
			_bookmarkList.ForeColor = _theme.Foreground;
			_bookmarkList.Invalidate();
			_nameTextBox.BackColor = _theme.InputBackground;
			_nameTextBox.ForeColor = _theme.Foreground;
			var border = _theme.IsHighContrast
				? _theme.Border
				: ThemeManager.Blend(_theme.ControlBackground, _theme.Foreground, 0.25f);
			foreach (var btn in new[] { _jumpButton, _renameButton, _deleteButton, _closeButton })
			{
				btn.FlatStyle = FlatStyle.Flat;
				btn.BackColor = _theme.ControlBackground;
				btn.ForeColor = _theme.ButtonForeground;
				btn.FlatAppearance.BorderColor = border;
			}
			if (IsHandleCreated)
			{
				WindowTheming.ApplyTitleBar(this, _theme);
			}
		}

		internal async Task ReloadBookmarksAsync()
		{
			_bookmarks = (await _database.GetBookmarksAsync(_filePath))
				.OrderBy(b => b.PositionMs)
				.ThenBy(b => b.Id)
				.ToList();
			_bookmarkList.BeginUpdate();
			try
			{
				_bookmarkList.Items.Clear();
				foreach (var b in _bookmarks)
				{
					_bookmarkList.Items.Add(new BookmarkListEntry(b));
				}
				if (_bookmarkList.Items.Count > 0)
				{
					_bookmarkList.SelectedIndex = 0;
				}
			}
			finally
			{
				_bookmarkList.EndUpdate();
			}
			_statusLabel.Text = _bookmarks.Count == 0
				? UiStrings.Get("Bookmarks_NoneSaved")
				: UiStrings.Format("Bookmarks_CountSaved", _bookmarks.Count, UiStrings.Get(_bookmarks.Count == 1 ? "Bookmarks_Singular" : "Bookmarks_Plural"));
			UpdateActionStates();
		}

		private VideoBookmark? GetSelectedBookmark() =>
			(_bookmarkList.SelectedItem as BookmarkListEntry)?.Bookmark;

		private void UpdateActionStates()
		{
			var selected = GetSelectedBookmark();
			bool hasSelection = selected != null;
			_jumpButton.Enabled = hasSelection;
			_renameButton.Enabled = hasSelection;
			_deleteButton.Enabled = hasSelection;
			if (selected != null)
			{
				_nameTextBox.Text = selected.Name;
			}
		}

		internal async Task JumpSelectedAsync()
		{
			var selected = GetSelectedBookmark();
			if (selected == null) return;
			await _onJump(selected);
			_statusLabel.Text = UiStrings.Format("Bookmarks_JumpedTo", selected.Name, VideoFileInfo.FormatTime(selected.PositionMs));
		}

		internal async Task RenameSelectedAsync()
		{
			var selected = GetSelectedBookmark();
			if (selected == null) return;
			if (await _database.RenameBookmarkAsync(selected.Id, _nameTextBox.Text))
			{
				_onBookmarksChanged?.Invoke();
				await ReloadBookmarksAsync();
				_statusLabel.Text = UiStrings.Get("Bookmarks_Renamed");
			}
		}

		internal async Task DeleteSelectedAsync()
		{
			var selected = GetSelectedBookmark();
			if (selected == null) return;
			if (await _database.DeleteBookmarkAsync(selected.Id))
			{
				_onBookmarksChanged?.Invoke();
				await ReloadBookmarksAsync();
				_statusLabel.Text = UiStrings.Get("Bookmarks_Deleted");
			}
		}

		internal static string? PromptBookmarkName(IWin32Window owner, string defaultName, ThemeColors theme)
		{
			var addTitle = UiStrings.Get("Bookmarks_AddTitle");
			using var dlg = new Form
			{
				Text = addTitle,
				AccessibleName = addTitle,
				FormBorderStyle = FormBorderStyle.FixedDialog,
				MaximizeBox = false,
				MinimizeBox = false,
				ShowInTaskbar = false,
				StartPosition = FormStartPosition.CenterParent,
				ClientSize = new Size(400, 120),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				KeyPreview = true,
				Padding = new Padding(12)
			};
			WindowTheming.ApplyTitleBar(dlg, theme);

			var label = new Label
			{
				Text = UiStrings.Get("Bookmarks_NameLabel"),
				Dock = DockStyle.Top,
				AutoSize = true,
				BackColor = theme.Background,
				ForeColor = theme.Foreground
			};
			var box = new TextBox
			{
				Dock = DockStyle.Top,
				MaxLength = BookmarkHelper.MaxNameLength,
				Text = defaultName,
				AccessibleName = UiStrings.Get("Bookmarks_NameAcc"),
				BackColor = theme.InputBackground,
				ForeColor = theme.Foreground,
				TabStop = true
			};
			var border = theme.IsHighContrast
				? theme.Border
				: ThemeManager.Blend(theme.ControlBackground, theme.Foreground, 0.25f);
			var btnRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Bottom,
				FlowDirection = FlowDirection.RightToLeft,
				WrapContents = false,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink
			};
			var ok = new Button
			{
				Text = UiStrings.Get("Common_OKMnemonic"),
				DialogResult = DialogResult.OK,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(80, 26),
				Padding = new Padding(8, 0, 8, 0),
				FlatStyle = FlatStyle.Flat,
				BackColor = theme.ControlBackground,
				ForeColor = theme.ButtonForeground,
				AccessibleName = UiStrings.Get("Common_OK"),
				Margin = new Padding(8, 0, 0, 0),
				TabStop = true
			};
			ok.FlatAppearance.BorderColor = border;
			var cancel = new Button
			{
				Text = UiStrings.Get("Common_CancelMnemonic"),
				DialogResult = DialogResult.Cancel,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(80, 26),
				Padding = new Padding(8, 0, 8, 0),
				FlatStyle = FlatStyle.Flat,
				BackColor = theme.ControlBackground,
				ForeColor = theme.ButtonForeground,
				AccessibleName = UiStrings.Get("Common_Cancel"),
				TabStop = true
			};
			cancel.FlatAppearance.BorderColor = border;
			btnRow.Controls.Add(cancel);
			btnRow.Controls.Add(ok);

			dlg.Controls.Add(btnRow);
			dlg.Controls.Add(box);
			dlg.Controls.Add(label);
			dlg.AcceptButton = ok;
			dlg.CancelButton = cancel;
			dlg.Shown += (_, __) => { box.Focus(); box.SelectAll(); };

			return dlg.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
		}
	}
}
