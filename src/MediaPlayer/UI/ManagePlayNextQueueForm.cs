using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	/// <summary>
	/// Accessible, themed dialog for inspecting, keyboard-reordering, removing, clearing,
	/// and immediately playing entries in the persisted Play Next queue.
	/// </summary>
	internal sealed class ManagePlayNextQueueForm : Form, IThemeAwareForm
	{
		private readonly Func<IReadOnlyList<(string FilePath, string DisplayName)>> _getEntries;
		private readonly Func<string, int, bool> _onMove;
		private readonly Func<string, bool> _onRemove;
		private readonly Action _onClear;
		private readonly Func<string, Task> _onPlayNow;
		private ThemeColors _theme;
		private ThemeColors _baseCustomTheme;
		private bool _userPreferenceSubscribed;

		private Label _hintLabel = null!;
		private ListBox _queueList = null!;
		private Button _moveUpButton = null!;
		private Button _moveDownButton = null!;
		private Button _playButton = null!;
		private Button _removeButton = null!;
		private Button _clearButton = null!;
		private Button _closeButton = null!;
		private Label _statusLabel = null!;
		private List<(string FilePath, string DisplayName)> _entries = new();

		internal ListBox QueueListForTests => _queueList;
		internal Button MoveUpButtonForTests => _moveUpButton;
		internal Button MoveDownButtonForTests => _moveDownButton;
		internal Button PlayButtonForTests => _playButton;
		internal Button RemoveButtonForTests => _removeButton;
		internal Button ClearButtonForTests => _clearButton;
		internal Button CloseButtonForTests => _closeButton;
		internal Label StatusLabelForTests => _statusLabel;
		internal ThemeColors ActiveThemeForTests => _theme;

		internal bool SimulateProcessCmdKeyForTests(Keys keyData)
		{
			var msg = new Message();
			return ProcessCmdKey(ref msg, keyData);
		}

		public ManagePlayNextQueueForm(
			Func<IReadOnlyList<(string FilePath, string DisplayName)>> getEntries,
			Func<string, int, bool> onMove,
			Func<string, bool> onRemove,
			Action onClear,
			Func<string, Task> onPlayNow,
			ThemeColors theme)
		{
			_getEntries = getEntries ?? throw new ArgumentNullException(nameof(getEntries));
			_onMove = onMove ?? throw new ArgumentNullException(nameof(onMove));
			_onRemove = onRemove ?? throw new ArgumentNullException(nameof(onRemove));
			_onClear = onClear ?? throw new ArgumentNullException(nameof(onClear));
			_onPlayNow = onPlayNow ?? throw new ArgumentNullException(nameof(onPlayNow));
			_baseCustomTheme = theme.IsHighContrast ? ThemeManager.GetThemeColors(UITheme.ModernDark) : theme;
			_theme = ThemeManager.IsHighContrastActive()
				? ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, ThemeManager.GetCurrentSystemColors())
				: _baseCustomTheme;

			BuildUi();
			ApplyTheme(_theme);
			ReloadEntries(selectedIndex: 0, announceCount: true);

			SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
			_userPreferenceSubscribed = true;
		}

		private void BuildUi()
		{
			Text = UiStrings.Get("PlayNextDialog_Title");
			AccessibleName = UiStrings.Get("PlayNextDialog_Title");
			FormBorderStyle = FormBorderStyle.Sizable;
			StartPosition = FormStartPosition.CenterParent;
			MinimumSize = new Size(560, 380);
			UiTextScale.ApplyToDialog(this);
			Size = UiTextScale.DialogSize(640, 420);
			MaximizeBox = false;
			MinimizeBox = false;
			ShowInTaskbar = false;
			AutoScaleMode = AutoScaleMode.Dpi;
			Padding = new Padding(12);

			var layout = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				ColumnCount = 1,
				RowCount = 4,
				AutoSize = false
			};
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
			layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			_hintLabel = new Label
			{
				Text = UiStrings.Get("PlayNextDialog_Hint"),
				AccessibleName = UiStrings.Get("PlayNextDialog_Hint"),
				AutoSize = true,
				Dock = DockStyle.Top,
				Margin = new Padding(0, 0, 0, 8)
			};

			_queueList = new ListBox
			{
				Dock = DockStyle.Fill,
				IntegralHeight = false,
				HorizontalScrollbar = true,
				AccessibleName = UiStrings.Get("PlayNextDialog_ListAcc"),
				TabIndex = 0,
				Margin = new Padding(0, 0, 0, 8)
			};
			_queueList.SelectedIndexChanged += (_, __) => UpdateButtonStates();
			_queueList.DoubleClick += async (_, __) => await PlaySelectedAsync();

			var buttonsPanel = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				WrapContents = true,
				FlowDirection = FlowDirection.LeftToRight,
				Margin = new Padding(0, 0, 0, 8)
			};

			_moveUpButton = CreateActionButton(
				UiStrings.Get("PlayNextDialog_MoveUp"),
				UiStrings.Get("PlayNextDialog_MoveUpAcc"),
				tabIndex: 1,
				(_, __) => MoveSelected(-1));
			_moveDownButton = CreateActionButton(
				UiStrings.Get("PlayNextDialog_MoveDown"),
				UiStrings.Get("PlayNextDialog_MoveDownAcc"),
				tabIndex: 2,
				(_, __) => MoveSelected(1));
			_playButton = CreateActionButton(
				UiStrings.Get("PlayNextDialog_PlayNow"),
				UiStrings.Get("PlayNextDialog_PlayNowAcc"),
				tabIndex: 3,
				async (_, __) => await PlaySelectedAsync());
			_removeButton = CreateActionButton(
				UiStrings.Get("PlayNextDialog_Remove"),
				UiStrings.Get("PlayNextDialog_RemoveAcc"),
				tabIndex: 4,
				(_, __) => RemoveSelected());
			_clearButton = CreateActionButton(
				UiStrings.Get("PlayNextDialog_ClearAll"),
				UiStrings.Get("PlayNextDialog_ClearAllAcc"),
				tabIndex: 5,
				(_, __) => ClearAll());
			_closeButton = CreateActionButton(
				UiStrings.Get("PlayNextDialog_Close"),
				UiStrings.Get("PlayNextDialog_Close").Replace("&", string.Empty),
				tabIndex: 6,
				(_, __) => Close());
			_closeButton.DialogResult = DialogResult.Cancel;

			buttonsPanel.Controls.AddRange(new Control[]
			{
				_moveUpButton,
				_moveDownButton,
				_playButton,
				_removeButton,
				_clearButton,
				_closeButton
			});

			_statusLabel = new Label
			{
				AutoSize = true,
				Dock = DockStyle.Fill,
				Margin = new Padding(0, 2, 0, 0)
			};

			layout.Controls.Add(_hintLabel, 0, 0);
			layout.Controls.Add(_queueList, 0, 1);
			layout.Controls.Add(buttonsPanel, 0, 2);
			layout.Controls.Add(_statusLabel, 0, 3);
			Controls.Add(layout);

			CancelButton = _closeButton;
			Shown += (_, __) =>
			{
				if (_queueList.Items.Count > 0 && _queueList.SelectedIndex < 0)
				{
					_queueList.SelectedIndex = 0;
				}
				_queueList.Focus();
			};
		}

		private static Button CreateActionButton(string text, string accessibleName, int tabIndex, EventHandler onClick)
		{
			var button = new Button
			{
				Text = text,
				AccessibleName = accessibleName,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(88, 30),
				Padding = new Padding(8, 3, 8, 3),
				Margin = new Padding(0, 0, 6, 4),
				FlatStyle = FlatStyle.Flat,
				TabIndex = tabIndex,
				UseMnemonic = true
			};
			button.Click += onClick;
			return button;
		}

		private void SetStatusText(string text, bool announce = false)
		{
			_statusLabel.Text = text;
			_statusLabel.AccessibleName = text;
			if (announce && IsHandleCreated && !string.IsNullOrWhiteSpace(text))
			{
				_statusLabel.AccessibilityObject.RaiseAutomationNotification(
					AutomationNotificationKind.ActionCompleted,
					AutomationNotificationProcessing.ImportantMostRecent,
					text);
			}
		}

		private void ReloadEntries(int selectedIndex, bool announceCount = false)
		{
			_entries = new List<(string FilePath, string DisplayName)>(_getEntries());
			_queueList.BeginUpdate();
			try
			{
				_queueList.Items.Clear();
				int maxWidth = 0;
				var displayItems = new object[_entries.Count];
				for (int i = 0; i < _entries.Count; i++)
				{
					string row = $"{i + 1}. {_entries[i].DisplayName}";
					displayItems[i] = row;
					int w = TextRenderer.MeasureText(row, _queueList.Font).Width + 24;
					if (w > maxWidth) maxWidth = w;
				}
				if (displayItems.Length > 0)
				{
					_queueList.Items.AddRange(displayItems);
				}
				_queueList.HorizontalExtent = Math.Min(maxWidth, 4096);
				if (_entries.Count > 0)
				{
					_queueList.SelectedIndex = Math.Clamp(selectedIndex, 0, _entries.Count - 1);
				}
			}
			finally
			{
				_queueList.EndUpdate();
			}

			UpdateButtonStates();
			if (announceCount)
			{
				SetStatusText(FormatCountStatus(_entries.Count));
			}
		}

		private static string FormatCountStatus(int count) =>
			count <= 0
				? UiStrings.Get("PlayNextDialog_Empty")
				: UiStrings.Format(count == 1 ? "PlayNextDialog_CountSingular" : "PlayNextDialog_CountPlural", count);

		private void UpdateButtonStates()
		{
			int idx = _queueList.SelectedIndex;
			bool hasSelection = idx >= 0 && idx < _entries.Count;
			_moveUpButton.Enabled = hasSelection && idx > 0;
			_moveDownButton.Enabled = hasSelection && idx < _entries.Count - 1;
			_playButton.Enabled = hasSelection;
			_removeButton.Enabled = hasSelection;
			_clearButton.Enabled = _entries.Count > 0;
		}

		private void MoveSelected(int delta)
		{
			int idx = _queueList.SelectedIndex;
			if (idx < 0 || idx >= _entries.Count) return;
			var (filePath, name) = _entries[idx];
			// Playback goes on behind this dialog and may have taken entries from the queue since the list was filled.
			bool moved = _onMove(filePath, delta);
			ReloadEntries(selectedIndex: idx, announceCount: !moved);
			if (!moved) return;

			int position = _entries.FindIndex(entry => string.Equals(entry.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
			if (position < 0) return;
			_queueList.SelectedIndex = position;
			SetStatusText(UiStrings.Format("PlayNextDialog_Moved", name, position + 1), announce: true);
		}

		private void RemoveSelected()
		{
			int idx = _queueList.SelectedIndex;
			if (idx < 0 || idx >= _entries.Count) return;
			var (filePath, name) = _entries[idx];
			bool removed = _onRemove(filePath);
			ReloadEntries(selectedIndex: idx, announceCount: !removed);
			if (removed) SetStatusText(UiStrings.Format("PlayNextDialog_Removed", name), announce: true);
		}

		private void ClearAll()
		{
			if (_entries.Count == 0) return;
			_onClear();
			ReloadEntries(selectedIndex: -1);
			SetStatusText(UiStrings.Get("Status_PlayNextQueueCleared"), announce: true);
		}

		private async Task PlaySelectedAsync()
		{
			int idx = _queueList.SelectedIndex;
			if (idx < 0 || idx >= _entries.Count) return;
			string filePath = _entries[idx].FilePath;
			DialogResult = DialogResult.OK;
			Close();
			await _onPlayNow(filePath).ConfigureAwait(true);
		}

		protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
		{
			var key = keyData & Keys.KeyCode;
			var mods = keyData & Keys.Modifiers;
			if (mods == Keys.Alt || mods == Keys.Control)
			{
				if (key == Keys.Up)
				{
					MoveSelected(-1);
					return true;
				}
				if (key == Keys.Down)
				{
					MoveSelected(1);
					return true;
				}
			}

			if (_queueList.Focused && mods == Keys.None)
			{
				if (key == Keys.Delete)
				{
					RemoveSelected();
					return true;
				}
				if (key == Keys.Enter)
				{
					_ = PlaySelectedAsync();
					return true;
				}
			}

			return base.ProcessCmdKey(ref msg, keyData);
		}

		public void ApplyTheme(ThemeColors theme)
		{
			if (!theme.IsHighContrast)
			{
				_baseCustomTheme = theme;
			}
			_theme = ThemeManager.IsHighContrastActive()
				? ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, ThemeManager.GetCurrentSystemColors())
				: theme;

			BackColor = _theme.Background;
			ForeColor = _theme.Foreground;
			_hintLabel.ForeColor = _theme.Foreground;
			_statusLabel.ForeColor = _theme.Foreground;

			_queueList.BackColor = _theme.ListBackground;
			_queueList.ForeColor = _theme.Foreground;

			var border = _theme.IsHighContrast
				? _theme.Border
				: ThemeManager.Blend(_theme.ControlBackground, _theme.Foreground, 0.25f);
			foreach (var button in new[] { _moveUpButton, _moveDownButton, _playButton, _removeButton, _clearButton, _closeButton })
			{
				button.BackColor = _theme.ControlBackground;
				button.ForeColor = _theme.ButtonForeground;
				button.FlatAppearance.BorderColor = border;
			}

			if (IsHandleCreated)
			{
				WindowTheming.ApplyTitleBar(this, _theme);
			}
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
			}, "PlayNextQueueThemeChanged");
		}

		protected override void OnHandleCreated(EventArgs e)
		{
			base.OnHandleCreated(e);
			WindowTheming.ApplyTitleBar(this, _theme);
		}

		protected override void OnFormClosed(FormClosedEventArgs e)
		{
			if (_userPreferenceSubscribed)
			{
				SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
				_userPreferenceSubscribed = false;
			}
			base.OnFormClosed(e);
		}
	}
}
