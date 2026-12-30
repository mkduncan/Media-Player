using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	/// <summary>
	/// Accessible, themed dialog with a search field, the list of entries that fit it, a status line, and a button that opens
	/// the selected entry. The arrow keys and <c>Enter</c> work on the list while the search field has the focus.
	/// </summary>
	internal abstract class SearchListForm : Form, IThemeAwareForm
	{
		private const int MaxMeasureSamples = 12;

		/// <summary>The keys of the texts in Strings.resx.</summary>
		protected sealed record TextKeys(
			string Title,
			string SearchLabel,
			string SearchPlaceholder,
			string SearchAcc,
			string ListAcc,
			string Loading,
			string Open,
			string OpenAcc);

		private ThemeColors _baseCustomTheme;
		private bool _userPreferenceSubscribed;
		private readonly Label _searchLabel;
		private readonly TextBox _searchTextBox;
		private readonly ManageBookmarksForm.BookmarkListBox _resultsList;
		private readonly Label _statusLabel;
		private readonly Button _openButton;
		private readonly Button _closeButton;
		private bool _isOpening;

		protected SearchListForm(ThemeColors theme, TextKeys texts)
		{
			_baseCustomTheme = !theme.IsHighContrast ? theme : ThemeManager.GetThemeColors(UITheme.ModernDark);
			Theme = theme;

			var title = UiStrings.Get(texts.Title);
			Text = title;
			AccessibleName = title;
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, Theme);
			UiTextScale.ApplyToDialog(this);
			Size = UiTextScale.DialogSize(760, 480);
			MinimumSize = new Size(560, 340);
			StartPosition = FormStartPosition.CenterParent;
			KeyPreview = true;

			TopPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 2,
				RowCount = 1,
				Padding = new Padding(12, 10, 12, 8)
			};
			TopPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
			TopPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			TopPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			_searchLabel = new Label
			{
				Text = UiStrings.Get(texts.SearchLabel),
				AutoSize = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 4, 8, 4),
				AccessibleName = UiStrings.Get(texts.SearchAcc)
			};
			_searchTextBox = new TextBox
			{
				Dock = DockStyle.Fill,
				Anchor = AnchorStyles.Left | AnchorStyles.Right,
				PlaceholderText = UiStrings.Get(texts.SearchPlaceholder),
				AccessibleName = UiStrings.Get(texts.SearchAcc),
				Margin = new Padding(0, 2, 0, 2),
				TabStop = true
			};
			_searchTextBox.TextChanged += (_, __) => OnSearchTextChanged();
			_searchTextBox.KeyDown += async (_, e) => await OnSearchKeyDownAsync(e);
			TopPanel.Controls.Add(_searchLabel, 0, 0);
			TopPanel.Controls.Add(_searchTextBox, 1, 0);

			_resultsList = new ManageBookmarksForm.BookmarkListBox
			{
				Dock = DockStyle.Fill,
				DrawMode = DrawMode.OwnerDrawFixed,
				ItemHeight = Math.Max(22, Font.Height + 6),
				BorderStyle = BorderStyle.FixedSingle,
				IntegralHeight = false,
				HorizontalScrollbar = true,
				SelectionMode = SelectionMode.One,
				AccessibleName = UiStrings.Get(texts.ListAcc),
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
				_resultsList.ItemHeight = Math.Max(22, Font.Height + 6);
				UpdateHorizontalExtent();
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
				Anchor = AnchorStyles.Left | AnchorStyles.Right,
				Margin = new Padding(0, 4, 12, 4),
				Text = UiStrings.Get(texts.Loading),
				AccessibleName = UiStrings.Get(texts.Loading)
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
				Text = UiStrings.Get(texts.Open),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(76, 26),
				Padding = new Padding(8, 0, 8, 0),
				Enabled = false,
				AccessibleName = UiStrings.Get(texts.OpenAcc),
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
			Controls.Add(TopPanel);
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

			ApplyThemeToControls();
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
				await LoadAsync();
			};
		}

		internal TextBox SearchTextBoxForTests => _searchTextBox;
		internal ListBox ResultsListBoxForTests => _resultsList;
		internal Button OpenButtonForTests => _openButton;
		internal Button CloseButtonForTests => _closeButton;
		internal Label StatusLabelForTests => _statusLabel;

		protected ThemeColors Theme { get; private set; }

		/// <summary>Has the label and the search field in its first row. Another row can be added.</summary>
		protected TableLayoutPanel TopPanel { get; }

		protected string SearchText => _searchTextBox.Text;

		protected object? SelectedEntry => _resultsList.SelectedItem;

		/// <summary>Reads what can be searched, once the dialog is there.</summary>
		protected abstract Task LoadAsync();

		/// <summary>Puts what fits the search field into the list, with <see cref="ShowEntries"/>.</summary>
		internal abstract void ApplyFilter();

		protected abstract Task<bool> OpenAsync(object entry);

		protected virtual void OnSearchTextChanged() => ApplyFilter();

		/// <summary>Called before an entry is opened or the selection moves: the list has to fit the search field by then.</summary>
		protected virtual void FinishSearch()
		{
		}

		/// <summary>The selection moved in the list, but the focus stayed in the search field.</summary>
		protected virtual void OnSelectionMovedFromSearch()
		{
		}

		public void ApplyTheme(ThemeColors theme)
		{
			Theme = theme;
			if (!theme.IsHighContrast) _baseCustomTheme = theme;
			ApplyThemeToControls();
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
			}, "SearchListPreferenceChanged");
		}

		private async Task OnSearchKeyDownAsync(KeyEventArgs e)
		{
			if (e.KeyCode == Keys.Enter)
			{
				e.Handled = true;
				e.SuppressKeyPress = true;
				await OpenSelectedAsync();
				return;
			}
			if (e.KeyCode is not (Keys.Down or Keys.Up or Keys.PageDown or Keys.PageUp)) return;
			FinishSearch();
			int last = _resultsList.Items.Count - 1;
			if (last < 0) return;
			int page = Math.Max(1, _resultsList.ClientSize.Height / Math.Max(1, _resultsList.ItemHeight));
			int selected = _resultsList.SelectedIndex;
			int target = e.KeyCode switch
			{
				Keys.Down => Math.Min(last, selected + 1),
				Keys.Up => Math.Max(0, selected - 1),
				Keys.PageDown => Math.Min(last, Math.Max(0, selected) + page),
				_ => Math.Max(0, Math.Max(0, selected) - page)
			};
			e.Handled = true;
			e.SuppressKeyPress = true;
			_resultsList.SelectedIndex = target;
			OnSelectionMovedFromSearch();
		}

		protected virtual void ApplyThemeToControls()
		{
			BackColor = Theme.Background;
			ForeColor = Theme.Foreground;
			_searchLabel.ForeColor = Theme.Foreground;
			_searchTextBox.BackColor = Theme.InputBackground;
			_searchTextBox.ForeColor = Theme.Foreground;
			_resultsList.BackColor = Theme.ListBackground;
			_resultsList.ForeColor = Theme.Foreground;
			_resultsList.Invalidate();
			_statusLabel.ForeColor = Theme.Foreground;

			var border = Theme.IsHighContrast
				? Theme.Border
				: ThemeManager.Blend(Theme.ControlBackground, Theme.Foreground, 0.25f);
			foreach (var btn in new[] { _openButton, _closeButton })
			{
				btn.FlatStyle = FlatStyle.Flat;
				btn.BackColor = Theme.ControlBackground;
				btn.ForeColor = Theme.ButtonForeground;
				btn.FlatAppearance.BorderColor = border;
			}
			if (IsHandleCreated)
			{
				WindowTheming.ApplyTitleBar(this, Theme);
			}
		}

		/// <param name="entries">The entries. Their <c>ToString()</c> is what the list shows.</param>
		protected void ShowEntries(object[] entries, int selectedIndex)
		{
			_resultsList.BeginUpdate();
			try
			{
				_resultsList.Items.Clear();
				if (entries.Length > 0)
				{
					_resultsList.Items.AddRange(entries);
					_resultsList.SelectedIndex = selectedIndex;
				}
			}
			finally
			{
				_resultsList.EndUpdate();
			}
			UpdateHorizontalExtent();
			UpdateActionStates();
		}

		/// <summary>Scrolls so that the selected entry is in the middle, with what comes before it and after it.</summary>
		protected void ScrollToSelected()
		{
			int visible = Math.Max(1, _resultsList.ClientSize.Height / Math.Max(1, _resultsList.ItemHeight));
			if (_resultsList.SelectedIndex >= 0) _resultsList.TopIndex = Math.Max(0, _resultsList.SelectedIndex - visible / 2);
		}

		protected void SetStatusText(string text)
		{
			_statusLabel.Text = text;
			_statusLabel.AccessibleName = text;
		}

		private void UpdateHorizontalExtent()
		{
			var longest = _resultsList.Items
				.Cast<object>()
				.Select(entry => entry.ToString() ?? string.Empty)
				.OrderByDescending(text => text.Length)
				.Take(MaxMeasureSamples);
			int maxWidth = 0;
			foreach (var text in longest)
			{
				int w = TextRenderer.MeasureText(
					text,
					_resultsList.Font,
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
			var bg = selected ? Theme.Highlight : Theme.ListBackground;
			var fg = selected ? Theme.HighlightText : Theme.Foreground;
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

		private void UpdateActionStates()
		{
			_openButton.Enabled = !_isOpening && SelectedEntry != null;
		}

		internal async Task<bool> OpenSelectedAsync()
		{
			FinishSearch();
			var selected = SelectedEntry;
			if (_isOpening || selected == null) return false;

			_isOpening = true;
			_openButton.Enabled = false;
			try
			{
				return await OpenAsync(selected);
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
