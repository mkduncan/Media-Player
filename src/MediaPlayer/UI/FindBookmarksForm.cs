using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	/// <summary>
	/// Accessible, themed dialog for searching bookmark names across the entire library and opening
	/// the selected bookmark's file at its saved timestamp.
	/// </summary>
	internal sealed class FindBookmarksForm : Form, IThemeAwareForm
	{
		private const int MaxMeasureSamples = 12;

		private readonly PlaylistDatabase _database;
		private readonly Func<VideoBookmark, Task<bool>> _onOpen;
		private ThemeColors _theme;
		private ThemeColors _baseCustomTheme;
		private bool _userPreferenceSubscribed;

		private Label _searchLabel = null!;
		private TextBox _searchTextBox = null!;
		private ManageBookmarksForm.BookmarkListBox _resultsList = null!;
		private Label _statusLabel = null!;
		private Button _openButton = null!;
		private Button _closeButton = null!;
		private List<VideoBookmark> _allBookmarks = new();
		private List<VideoBookmark> _filteredBookmarks = new();
		private bool _isOpening;

		private sealed class BookmarkSearchEntry(VideoBookmark bookmark, string displayText)
		{
			public VideoBookmark Bookmark { get; } = bookmark;
			public string DisplayText { get; } = displayText;
			public override string ToString() => DisplayText;
		}

		internal static string FormatBookmarkResultItem(VideoBookmark bookmark) =>
			$"{bookmark.Name} - {VideoFileInfo.FormatTime(Math.Max(0L, bookmark.PositionMs))} - {Path.GetFileName(bookmark.FilePath)}";

		public FindBookmarksForm(
			PlaylistDatabase database,
			ThemeColors theme,
			Func<VideoBookmark, Task<bool>> onOpen)
		{
			_database = database ?? throw new ArgumentNullException(nameof(database));
			_onOpen = onOpen ?? throw new ArgumentNullException(nameof(onOpen));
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
			Shown += async (_, __) =>
			{
				_searchTextBox.Focus();
				await LoadBookmarksAsync();
			};
		}

		internal TextBox SearchTextBoxForTests => _searchTextBox;
		internal ListBox ResultsListBoxForTests => _resultsList;
		internal Button OpenButtonForTests => _openButton;
		internal Button CloseButtonForTests => _closeButton;
		internal Label StatusLabelForTests => _statusLabel;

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
			}, "FindBookmarksPreferenceChanged");
		}

		private void InitializeComponent()
		{
			var title = UiStrings.Get("FindBookmarks_Title");
			Text = title;
			AccessibleName = title;
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			UiTextScale.ApplyToDialog(this);
			Size = UiTextScale.DialogSize(760, 480);
			MinimumSize = new Size(560, 340);
			StartPosition = FormStartPosition.CenterParent;
			KeyPreview = true;

			var topPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 2,
				RowCount = 1,
				Padding = new Padding(12, 10, 12, 8)
			};
			topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
			topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			topPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			_searchLabel = new Label
			{
				Text = UiStrings.Get("FindBookmarks_SearchLabel"),
				AutoSize = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 4, 8, 4),
				AccessibleName = UiStrings.Get("FindBookmarks_SearchAcc")
			};

			_searchTextBox = new TextBox
			{
				Dock = DockStyle.Fill,
				Anchor = AnchorStyles.Left | AnchorStyles.Right,
				PlaceholderText = UiStrings.Get("FindBookmarks_SearchPlaceholder"),
				AccessibleName = UiStrings.Get("FindBookmarks_SearchAcc"),
				Margin = new Padding(0, 2, 0, 2),
				TabStop = true
			};
			_searchTextBox.TextChanged += (_, __) => ApplyFilter();
			_searchTextBox.KeyDown += async (_, e) =>
			{
				if (e.KeyCode == Keys.Enter)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					await OpenSelectedAsync();
					return;
				}
				if (_resultsList.Items.Count == 0) return;
				if (e.KeyCode == Keys.Down)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					int next = Math.Min(_resultsList.Items.Count - 1, _resultsList.SelectedIndex + 1);
					_resultsList.SelectedIndex = Math.Max(0, next);
				}
				else if (e.KeyCode == Keys.Up)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					int prev = Math.Max(0, _resultsList.SelectedIndex - 1);
					_resultsList.SelectedIndex = prev;
				}
				else if (e.KeyCode == Keys.PageDown)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					int page = Math.Max(1, _resultsList.ClientSize.Height / Math.Max(1, _resultsList.ItemHeight));
					_resultsList.SelectedIndex = Math.Min(_resultsList.Items.Count - 1, Math.Max(0, _resultsList.SelectedIndex) + page);
				}
				else if (e.KeyCode == Keys.PageUp)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					int page = Math.Max(1, _resultsList.ClientSize.Height / Math.Max(1, _resultsList.ItemHeight));
					_resultsList.SelectedIndex = Math.Max(0, Math.Max(0, _resultsList.SelectedIndex) - page);
				}
			};

			topPanel.Controls.Add(_searchLabel, 0, 0);
			topPanel.Controls.Add(_searchTextBox, 1, 0);

			_resultsList = new ManageBookmarksForm.BookmarkListBox
			{
				Dock = DockStyle.Fill,
				DrawMode = DrawMode.OwnerDrawFixed,
				ItemHeight = Math.Max(22, Font.Height + 6),
				BorderStyle = BorderStyle.FixedSingle,
				IntegralHeight = false,
				HorizontalScrollbar = true,
				SelectionMode = SelectionMode.One,
				AccessibleName = UiStrings.Get("FindBookmarks_ListAcc"),
				TabStop = true
			};
			_resultsList.DrawItem += ResultsList_DrawItem;
			_resultsList.HandleCreated += (_, __) => UpdateHorizontalExtent();
			_resultsList.SelectedIndexChanged += (_, __) => UpdateActionStates();
			_resultsList.DoubleClick += async (_, __) => await OpenSelectedAsync();
			_resultsList.KeyDown += async (_, e) =>
			{
				if (e.KeyCode == Keys.Enter)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					await OpenSelectedAsync();
				}
			};
			FontChanged += (_, __) =>
			{
				if (_resultsList != null)
				{
					_resultsList.ItemHeight = Math.Max(22, Font.Height + 6);
					UpdateHorizontalExtent();
				}
			};

			var bottomPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Bottom,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 2,
				RowCount = 1,
				Padding = new Padding(12, 8, 12, 10)
			};
			bottomPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			bottomPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
			bottomPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			_statusLabel = new Label
			{
				AutoSize = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 4, 12, 4),
				Text = UiStrings.Get("FindBookmarks_Loading"),
				AccessibleName = UiStrings.Get("FindBookmarks_Loading")
			};

			var buttonRow = new FlowLayoutPanel
			{
				FlowDirection = FlowDirection.LeftToRight,
				WrapContents = false,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Anchor = AnchorStyles.Right,
				Margin = Padding.Empty
			};

			_openButton = new Button
			{
				Text = UiStrings.Get("FindBookmarks_OpenMnemonic"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(76, 26),
				Padding = new Padding(8, 0, 8, 0),
				Enabled = false,
				AccessibleName = UiStrings.Get("FindBookmarks_OpenAcc"),
				Margin = new Padding(0, 1, 8, 1),
				TabStop = true
			};
			_openButton.Click += async (_, __) => await OpenSelectedAsync();

			_closeButton = new Button
			{
				Text = UiStrings.Get("Common_CloseMnemonic"),
				DialogResult = DialogResult.Cancel,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(76, 26),
				Padding = new Padding(8, 0, 8, 0),
				AccessibleName = UiStrings.Get("Common_Close"),
				Margin = new Padding(0, 1, 0, 1),
				TabStop = true
			};
			_closeButton.Click += (_, __) => Close();

			buttonRow.Controls.Add(_openButton);
			buttonRow.Controls.Add(_closeButton);
			bottomPanel.Controls.Add(_statusLabel, 0, 0);
			bottomPanel.Controls.Add(buttonRow, 1, 0);

			Controls.Add(_resultsList);
			Controls.Add(topPanel);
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
			_searchLabel.ForeColor = _theme.Foreground;
			_searchTextBox.BackColor = _theme.InputBackground;
			_searchTextBox.ForeColor = _theme.Foreground;
			_resultsList.BackColor = _theme.ListBackground;
			_resultsList.ForeColor = _theme.Foreground;
			_resultsList.Invalidate();
			_statusLabel.ForeColor = _theme.Foreground;

			var border = _theme.IsHighContrast
				? _theme.Border
				: ThemeManager.Blend(_theme.ControlBackground, _theme.Foreground, 0.25f);
			foreach (var btn in new[] { _openButton, _closeButton })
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

		internal async Task LoadBookmarksAsync()
		{
			_allBookmarks = await _database.GetAllBookmarksAsync();
			ApplyFilter();
		}

		internal void ApplyFilter()
		{
			var query = _searchTextBox.Text;
			_filteredBookmarks = BookmarkHelper.FilterByName(_allBookmarks, query);
			var entries = new object[_filteredBookmarks.Count];
			for (int i = 0; i < _filteredBookmarks.Count; i++)
			{
				var bm = _filteredBookmarks[i];
				entries[i] = new BookmarkSearchEntry(bm, FormatBookmarkResultItem(bm));
			}

			_resultsList.BeginUpdate();
			try
			{
				_resultsList.Items.Clear();
				if (entries.Length > 0)
				{
					_resultsList.Items.AddRange(entries);
					_resultsList.SelectedIndex = 0;
				}
			}
			finally
			{
				_resultsList.EndUpdate();
			}

			UpdateHorizontalExtent();
			UpdateStatusText(query);
			UpdateActionStates();
		}

		private void SetStatusText(string text)
		{
			_statusLabel.Text = text;
			_statusLabel.AccessibleName = text;
		}

		private void UpdateStatusText(string? query)
		{
			if (_allBookmarks.Count == 0)
			{
				SetStatusText(UiStrings.Get("FindBookmarks_NoneSaved"));
				return;
			}

			if (string.IsNullOrWhiteSpace(query))
			{
				int fileCount = _allBookmarks
					.Select(b => b.FilePath)
					.Distinct(StringComparer.OrdinalIgnoreCase)
					.Count();
				string bmWord = UiStrings.Get(_allBookmarks.Count == 1 ? "Bookmarks_Singular" : "Bookmarks_Plural");
				string fileWord = UiStrings.Get(fileCount == 1 ? "FindBookmarks_FileSingular" : "FindBookmarks_FilePlural");
				SetStatusText(UiStrings.Format("FindBookmarks_CountAll", _allBookmarks.Count, bmWord, fileCount, fileWord));
				return;
			}

			if (_filteredBookmarks.Count == 0)
			{
				SetStatusText(UiStrings.Get("FindBookmarks_NoMatches"));
				return;
			}

			string totalWord = UiStrings.Get(_allBookmarks.Count == 1 ? "Bookmarks_Singular" : "Bookmarks_Plural");
			SetStatusText(UiStrings.Format("FindBookmarks_CountFiltered", _filteredBookmarks.Count, _allBookmarks.Count, totalWord));
		}

		private void UpdateHorizontalExtent()
		{
			if (_resultsList == null || _resultsList.Items.Count == 0)
			{
				if (_resultsList != null) _resultsList.HorizontalExtent = 0;
				return;
			}

			var candidates = _resultsList.Items
				.OfType<BookmarkSearchEntry>()
				.OrderByDescending(e => e.DisplayText.Length)
				.Take(MaxMeasureSamples);

			int maxWidth = 0;
			var font = _resultsList.Font;
			foreach (var item in candidates)
			{
				int w = TextRenderer.MeasureText(
					item.DisplayText,
					font,
					new Size(int.MaxValue, int.MaxValue),
					TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + 16;
				if (w > maxWidth)
				{
					maxWidth = w;
				}
			}
			_resultsList.HorizontalExtent = maxWidth;
		}

		private void ResultsList_DrawItem(object? sender, DrawItemEventArgs e)
		{
			if (e.Index < 0 || e.Index >= _resultsList.Items.Count) return;
			bool selected = (e.State & DrawItemState.Selected) != 0;
			var bg = selected ? _theme.Highlight : _theme.ListBackground;
			var fg = selected ? _theme.HighlightText : _theme.Foreground;
			using (var brush = new SolidBrush(bg))
			{
				e.Graphics.FillRectangle(brush, e.Bounds);
			}
			var text = _resultsList.GetItemText(_resultsList.Items[e.Index]);
			int drawWidth = Math.Max(e.Bounds.Width, _resultsList.HorizontalExtent);
			var textBounds = new Rectangle(e.Bounds.Left + 6, e.Bounds.Top, Math.Max(0, drawWidth - 12), e.Bounds.Height);
			TextRenderer.DrawText(
				e.Graphics,
				text,
				e.Font ?? _resultsList.Font,
				textBounds,
				fg,
				TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.NoPadding);
			e.DrawFocusRectangle();
		}

		private VideoBookmark? GetSelectedBookmark() =>
			(_resultsList.SelectedItem as BookmarkSearchEntry)?.Bookmark;

		private void UpdateActionStates()
		{
			_openButton.Enabled = !_isOpening && GetSelectedBookmark() != null;
		}

		internal async Task<bool> OpenSelectedAsync()
		{
			var selected = GetSelectedBookmark();
			if (_isOpening || selected == null) return false;
			_isOpening = true;
			_openButton.Enabled = false;
			try
			{
				bool opened = await _onOpen(selected);
				if (opened && !IsDisposed)
				{
					DialogResult = DialogResult.OK;
					Close();
				}
				return opened;
			}
			finally
			{
				_isOpening = false;
				if (!IsDisposed)
				{
					UpdateActionStates();
				}
			}
		}
	}
}
