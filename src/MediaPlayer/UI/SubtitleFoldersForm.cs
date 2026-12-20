using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MediaPlayer
{
	/// <summary>
	/// Accessible, themed dialog for managing additional local folders searched for sidecar subtitles.
	/// </summary>
	internal sealed class SubtitleFoldersForm : Form, IThemeAwareForm
	{
		private ThemeColors _theme;
		private ThemeColors _baseCustomTheme;
		private bool _userPreferenceSubscribed;

		private Label _instructionLabel = null!;
		private ListBox _foldersList = null!;
		private Label _statusLabel = null!;
		private Button _addButton = null!;
		private Button _removeButton = null!;
		private Button _okButton = null!;
		private Button _cancelButton = null!;

		public SubtitleFoldersForm(IEnumerable<string>? existingFolders, ThemeColors theme)
		{
			_baseCustomTheme = !theme.IsHighContrast ? theme : ThemeManager.GetThemeColors(UITheme.ModernDark);
			_theme = theme;

			InitializeComponent();
			foreach (var folder in UserSettings.SanitizeExtraSubtitleFolders(existingFolders))
			{
				_foldersList.Items.Add(folder);
			}
			UpdateActionStates();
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
		}

		public IReadOnlyList<string> Folders =>
			UserSettings.SanitizeExtraSubtitleFolders(_foldersList.Items.Cast<string>());

		internal ListBox FoldersListForTests => _foldersList;
		internal Label StatusLabelForTests => _statusLabel;
		internal Button AddButtonForTests => _addButton;
		internal Button RemoveButtonForTests => _removeButton;
		internal Button OkButtonForTests => _okButton;
		internal Button CancelButtonForTests => _cancelButton;
		internal ThemeColors ActiveThemeForTests => _theme;

		internal bool TryAddFolderForTests(string? path) => TryAddFolder(path);
		internal bool RemoveSelectedForTests() => RemoveSelected();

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
			}, "SubtitleFoldersPreferenceChanged");
		}

		private void InitializeComponent()
		{
			Text = "Extra Subtitle Folders";
			AccessibleName = "Extra Subtitle Folders";
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			Size = new Size(580, 360);
			MinimumSize = new Size(460, 280);
			StartPosition = FormStartPosition.CenterParent;
			FormBorderStyle = FormBorderStyle.Sizable;
			MinimizeBox = false;
			MaximizeBox = false;
			ShowInTaskbar = false;
			KeyPreview = true;
			Padding = new Padding(12);

			_instructionLabel = new Label
			{
				Dock = DockStyle.Top,
				AutoSize = false,
				Height = 36,
				Text = "Additional local folders searched for matching sidecar subtitles when Auto-Load Sidecar Subtitles is enabled:"
			};

			_foldersList = new ListBox
			{
				Dock = DockStyle.Fill,
				IntegralHeight = false,
				BorderStyle = BorderStyle.FixedSingle,
				AccessibleName = "Extra subtitle folders",
				TabStop = true
			};
			_foldersList.SelectedIndexChanged += (_, __) => UpdateActionStates();

			var bottomPanel = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = 76,
				Padding = new Padding(0, 8, 0, 0)
			};

			_statusLabel = new Label
			{
				Dock = DockStyle.Top,
				Height = 22,
				TextAlign = ContentAlignment.MiddleLeft,
				Text = string.Empty
			};

			var buttonRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Bottom,
				Height = 38,
				FlowDirection = FlowDirection.LeftToRight,
				WrapContents = false
			};

			_addButton = new Button
			{
				Text = "Add Folder...",
				AutoSize = true,
				MinimumSize = new Size(108, 30),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = "Add subtitle folder",
				TabStop = true
			};
			_addButton.Click += (_, __) => PromptAddFolder();

			_removeButton = new Button
			{
				Text = "Remove",
				AutoSize = true,
				MinimumSize = new Size(92, 30),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = "Remove selected subtitle folder",
				TabStop = true
			};
			_removeButton.Click += (_, __) => RemoveSelected();

			_okButton = new Button
			{
				Text = "OK",
				DialogResult = DialogResult.OK,
				AutoSize = true,
				MinimumSize = new Size(84, 30),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = "Save extra subtitle folders",
				Margin = new Padding(90, 3, 6, 3),
				TabStop = true
			};

			_cancelButton = new Button
			{
				Text = "Cancel",
				DialogResult = DialogResult.Cancel,
				AutoSize = true,
				MinimumSize = new Size(84, 30),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = "Cancel",
				TabStop = true
			};

			buttonRow.Controls.AddRange(new Control[] { _addButton, _removeButton, _okButton, _cancelButton });
			bottomPanel.Controls.Add(_statusLabel);
			bottomPanel.Controls.Add(buttonRow);

			Controls.Add(_foldersList);
			Controls.Add(_instructionLabel);
			Controls.Add(bottomPanel);

			AcceptButton = _okButton;
			CancelButton = _cancelButton;
		}

		private void PromptAddFolder()
		{
			using var dialog = new FolderBrowserDialog
			{
				Description = "Select a local folder to search for matching subtitle files",
				UseDescriptionForTitle = true,
				ShowNewFolderButton = false
			};
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			TryAddFolder(dialog.SelectedPath);
		}

		private bool TryAddFolder(string? path)
		{
			if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path.Trim()) || !PathValidator.TryGetLocalFilePath(path, out var normalized))
			{
				_statusLabel.Text = "Only local folders are supported (network, UNC, and device paths are rejected).";
				return false;
			}
			var trimmed = Path.TrimEndingDirectorySeparator(normalized);
			if (string.IsNullOrWhiteSpace(trimmed))
			{
				_statusLabel.Text = "Invalid folder path.";
				return false;
			}
			foreach (var item in _foldersList.Items)
			{
				if (string.Equals(item?.ToString(), trimmed, StringComparison.OrdinalIgnoreCase))
				{
					_statusLabel.Text = "That folder is already in the list.";
					return false;
				}
			}
			_foldersList.Items.Add(trimmed);
			_foldersList.SelectedIndex = _foldersList.Items.Count - 1;
			_statusLabel.Text = $"Added: {trimmed}";
			UpdateActionStates();
			return true;
		}

		private bool RemoveSelected()
		{
			if (_foldersList.SelectedIndex < 0) return false;
			var removed = _foldersList.SelectedItem?.ToString();
			var idx = _foldersList.SelectedIndex;
			_foldersList.Items.RemoveAt(idx);
			if (_foldersList.Items.Count > 0)
			{
				_foldersList.SelectedIndex = Math.Min(idx, _foldersList.Items.Count - 1);
			}
			_statusLabel.Text = string.IsNullOrWhiteSpace(removed) ? string.Empty : $"Removed: {removed}";
			UpdateActionStates();
			return true;
		}

		private void UpdateActionStates()
		{
			_removeButton.Enabled = _foldersList.SelectedIndex >= 0;
		}

		private void ApplyTheme()
		{
			BackColor = _theme.Background;
			ForeColor = _theme.Foreground;

			_instructionLabel.BackColor = _theme.Background;
			_instructionLabel.ForeColor = _theme.Foreground;
			_statusLabel.BackColor = _theme.Background;
			_statusLabel.ForeColor = _theme.Foreground;

			_foldersList.BackColor = _theme.ListBackground;
			_foldersList.ForeColor = _theme.Foreground;

			foreach (var button in new[] { _addButton, _removeButton, _okButton, _cancelButton })
			{
				button.BackColor = _theme.ControlBackground;
				button.ForeColor = _theme.ButtonForeground;
				button.FlatAppearance.BorderColor = _theme.Border;
				button.FlatAppearance.MouseOverBackColor = ThemeManager.Blend(_theme.ControlBackground, _theme.Accent, 0.25f);
			}

			if (IsHandleCreated)
			{
				WindowTheming.ApplyTitleBar(this, _theme);
			}
		}
	}
}
