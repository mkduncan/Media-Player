using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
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

		private ListView _listView = null!;
		private TextBox _nameTextBox = null!;
		private Button _jumpButton = null!;
		private Button _renameButton = null!;
		private Button _deleteButton = null!;
		private Button _closeButton = null!;
		private Label _statusLabel = null!;
		private List<VideoBookmark> _bookmarks = new();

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

		internal ListView BookmarksListViewForTests => _listView;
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
			Text = "Manage Bookmarks";
			AccessibleName = "Manage Bookmarks";
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			Size = new Size(640, 400);
			MinimumSize = new Size(520, 320);
			StartPosition = FormStartPosition.CenterParent;
			KeyPreview = true;

			_listView = new ListView
			{
				Dock = DockStyle.Fill,
				View = View.Details,
				FullRowSelect = true,
				MultiSelect = false,
				HideSelection = false,
				BorderStyle = BorderStyle.FixedSingle,
				AccessibleName = "Bookmarks list",
				TabStop = true
			};
			_listView.Columns.Add("Time", 100);
			_listView.Columns.Add("Name", 480);
			_listView.SelectedIndexChanged += (_, __) => UpdateActionStates();
			_listView.ItemActivate += async (_, __) => await JumpSelectedAsync();

			var bottomPanel = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = 86,
				Padding = new Padding(12, 8, 12, 8)
			};

			var nameLabel = new Label
			{
				Text = "Bookmark &name:",
				AutoSize = true,
				Location = new Point(12, 14),
				AccessibleName = "Bookmark name label"
			};

			_nameTextBox = new TextBox
			{
				Location = new Point(118, 11),
				Width = 210,
				MaxLength = BookmarkHelper.MaxNameLength,
				PlaceholderText = "Enter a bookmark name...",
				AccessibleName = "Bookmark name",
				TabStop = true
			};

			_jumpButton = new Button
			{
				Text = "&Jump",
				Location = new Point(336, 10),
				Width = 66,
				Height = 26,
				Enabled = false,
				AccessibleName = "Jump to selected bookmark",
				TabStop = true
			};
			_jumpButton.Click += async (_, __) => await JumpSelectedAsync();

			_renameButton = new Button
			{
				Text = "&Rename",
				Location = new Point(408, 10),
				Width = 72,
				Height = 26,
				Enabled = false,
				AccessibleName = "Rename selected bookmark",
				TabStop = true
			};
			_renameButton.Click += async (_, __) => await RenameSelectedAsync();

			_deleteButton = new Button
			{
				Text = "&Delete",
				Location = new Point(486, 10),
				Width = 66,
				Height = 26,
				Enabled = false,
				AccessibleName = "Delete selected bookmark",
				TabStop = true
			};
			_deleteButton.Click += async (_, __) => await DeleteSelectedAsync();

			_closeButton = new Button
			{
				Text = "&Close",
				DialogResult = DialogResult.Cancel,
				Location = new Point(558, 10),
				Width = 60,
				Height = 26,
				AccessibleName = "Close",
				TabStop = true
			};
			_closeButton.Click += (_, __) => Close();

			_statusLabel = new Label
			{
				Location = new Point(12, 50),
				AutoSize = true,
				Text = "Loading bookmarks...",
				AccessibleName = "Bookmarks status"
			};

			bottomPanel.Controls.AddRange(new Control[]
			{
				nameLabel,
				_nameTextBox,
				_jumpButton,
				_renameButton,
				_deleteButton,
				_closeButton,
				_statusLabel
			});

			Controls.Add(_listView);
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

		private void ApplyTheme()
		{
			BackColor = _theme.Background;
			ForeColor = _theme.Foreground;
			_listView.BackColor = _theme.ListBackground;
			_listView.ForeColor = _theme.Foreground;
			WindowTheming.ApplyListView(_listView, _theme);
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
			_bookmarks = await _database.GetBookmarksAsync(_filePath);
			_listView.BeginUpdate();
			try
			{
				_listView.Items.Clear();
				foreach (var b in _bookmarks)
				{
					var item = new ListViewItem(VideoFileInfo.FormatTime(b.PositionMs)) { Tag = b };
					item.SubItems.Add(b.Name);
					_listView.Items.Add(item);
				}
				if (_listView.Items.Count > 0)
				{
					_listView.Items[0].Selected = true;
				}
			}
			finally
			{
				_listView.EndUpdate();
			}
			_statusLabel.Text = _bookmarks.Count == 0
				? "No bookmarks saved for this video."
				: $"{_bookmarks.Count} {(_bookmarks.Count == 1 ? "bookmark" : "bookmarks")} saved.";
			UpdateActionStates();
		}

		private VideoBookmark? GetSelectedBookmark() =>
			_listView.SelectedItems.Count == 1 ? _listView.SelectedItems[0].Tag as VideoBookmark : null;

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
			_statusLabel.Text = $"Jumped to {selected.Name} ({VideoFileInfo.FormatTime(selected.PositionMs)}).";
		}

		internal async Task RenameSelectedAsync()
		{
			var selected = GetSelectedBookmark();
			if (selected == null) return;
			if (await _database.RenameBookmarkAsync(selected.Id, _nameTextBox.Text))
			{
				_onBookmarksChanged?.Invoke();
				await ReloadBookmarksAsync();
				_statusLabel.Text = "Bookmark renamed.";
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
				_statusLabel.Text = "Bookmark deleted.";
			}
		}

		internal static string? PromptBookmarkName(IWin32Window owner, string defaultName, ThemeColors theme)
		{
			using var dlg = new Form
			{
				Text = "Add Bookmark",
				AccessibleName = "Add Bookmark",
				FormBorderStyle = FormBorderStyle.FixedDialog,
				MaximizeBox = false,
				MinimizeBox = false,
				ShowInTaskbar = false,
				StartPosition = FormStartPosition.CenterParent,
				ClientSize = new Size(380, 112),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				KeyPreview = true
			};
			WindowTheming.ApplyTitleBar(dlg, theme);

			var label = new Label
			{
				Text = "Bookmark &name:",
				Location = new Point(14, 14),
				AutoSize = true,
				BackColor = theme.Background,
				ForeColor = theme.Foreground
			};
			var box = new TextBox
			{
				Location = new Point(14, 36),
				Width = 352,
				MaxLength = BookmarkHelper.MaxNameLength,
				Text = defaultName,
				AccessibleName = "Bookmark name",
				BackColor = theme.InputBackground,
				ForeColor = theme.Foreground,
				TabStop = true
			};
			var border = theme.IsHighContrast
				? theme.Border
				: ThemeManager.Blend(theme.ControlBackground, theme.Foreground, 0.25f);
			var ok = new Button
			{
				Text = "&OK",
				DialogResult = DialogResult.OK,
				Location = new Point(198, 72),
				Size = new Size(80, 26),
				FlatStyle = FlatStyle.Flat,
				BackColor = theme.ControlBackground,
				ForeColor = theme.ButtonForeground,
				AccessibleName = "OK",
				TabStop = true
			};
			ok.FlatAppearance.BorderColor = border;
			var cancel = new Button
			{
				Text = "&Cancel",
				DialogResult = DialogResult.Cancel,
				Location = new Point(286, 72),
				Size = new Size(80, 26),
				FlatStyle = FlatStyle.Flat,
				BackColor = theme.ControlBackground,
				ForeColor = theme.ButtonForeground,
				AccessibleName = "Cancel",
				TabStop = true
			};
			cancel.FlatAppearance.BorderColor = border;

			dlg.Controls.AddRange(new Control[] { label, box, ok, cancel });
			dlg.AcceptButton = ok;
			dlg.CancelButton = cancel;
			dlg.Shown += (_, __) => { box.Focus(); box.SelectAll(); };

			return dlg.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
		}
	}
}
