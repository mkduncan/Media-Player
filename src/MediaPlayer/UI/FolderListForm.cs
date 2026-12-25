using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	/// <summary>What a <see cref="FolderListForm"/> says. Added and Removed take the folder.</summary>
	internal sealed record FolderListTexts(
		string Title,
		string Instruction,
		string ListAcc,
		string AddFolder,
		string AddAcc,
		string RemoveAcc,
		string SaveAcc,
		string BrowseDesc,
		string LocalOnly,
		string InvalidPath,
		string Duplicate,
		string Added,
		string Removed);

	/// <summary>Accessible, themed dialog for a list of local folders.</summary>
	internal abstract class FolderListForm : Form, IThemeAwareForm
	{
		private readonly FolderListTexts _texts;
		private readonly CheckBox? _option;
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

		protected FolderListForm(FolderListTexts texts, IEnumerable<string>? existingFolders, ThemeColors theme, CheckBox? option = null)
		{
			_texts = texts;
			_option = option;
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

		/// <summary>The reason why this list cannot take the folder, or null.</summary>
		protected virtual string? GetRefusal(string folder) => null;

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
			}, "FolderListPreferenceChanged");
		}

		private void InitializeComponent()
		{
			var title = _texts.Title;
			Text = title;
			AccessibleName = title;
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			UiTextScale.ApplyToDialog(this);
			Size = UiTextScale.DialogSize(640, 380);
			MinimumSize = new Size(480, 280);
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
				AutoSize = true,
				MaximumSize = new Size(Math.Max(200, ClientSize.Width - Padding.Horizontal), 0),
				Padding = new Padding(0, 0, 0, 8),
				Text = _texts.Instruction
			};
			SizeChanged += (_, __) => _instructionLabel.MaximumSize = new Size(Math.Max(200, ClientSize.Width - Padding.Horizontal), 0);

			_foldersList = new ListBox
			{
				Dock = DockStyle.Fill,
				IntegralHeight = false,
				BorderStyle = BorderStyle.FixedSingle,
				AccessibleName = _texts.ListAcc,
				TabStop = true
			};
			_foldersList.SelectedIndexChanged += (_, __) => UpdateActionStates();

			var bottomPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Bottom,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 1,
				RowCount = 3,
				Padding = new Padding(0, 8, 0, 0)
			};
			bottomPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			for (int row = 0; row < bottomPanel.RowCount; row++) bottomPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			_statusLabel = new Label
			{
				Dock = DockStyle.Fill,
				AutoSize = true,
				Margin = new Padding(0, 0, 0, 6),
				TextAlign = ContentAlignment.MiddleLeft,
				Text = string.Empty
			};

			var buttonRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				FlowDirection = FlowDirection.LeftToRight,
				WrapContents = true,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Margin = Padding.Empty
			};

			_addButton = new Button
			{
				Text = _texts.AddFolder,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(108, 30),
				Padding = new Padding(8, 0, 8, 0),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = _texts.AddAcc,
				TabStop = true
			};
			_addButton.Click += (_, __) => PromptAddFolder();

			_removeButton = new Button
			{
				Text = UiStrings.Get("Common_Remove"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(92, 30),
				Padding = new Padding(8, 0, 8, 0),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = _texts.RemoveAcc,
				TabStop = true
			};
			_removeButton.Click += (_, __) => RemoveSelected();

			_okButton = new Button
			{
				Text = UiStrings.Get("Common_OK"),
				DialogResult = DialogResult.OK,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(84, 30),
				Padding = new Padding(8, 0, 8, 0),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = _texts.SaveAcc,
				Margin = new Padding(24, 3, 6, 3),
				TabStop = true
			};

			_cancelButton = new Button
			{
				Text = UiStrings.Get("Common_Cancel"),
				DialogResult = DialogResult.Cancel,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(84, 30),
				Padding = new Padding(8, 0, 8, 0),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = UiStrings.Get("Common_Cancel"),
				TabStop = true
			};

			buttonRow.Controls.AddRange(new Control[] { _addButton, _removeButton, _okButton, _cancelButton });
			if (_option != null) bottomPanel.Controls.Add(_option, 0, 0);
			bottomPanel.Controls.Add(_statusLabel, 0, 1);
			bottomPanel.Controls.Add(buttonRow, 0, 2);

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
				Description = _texts.BrowseDesc,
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
				_statusLabel.Text = _texts.LocalOnly;
				return false;
			}
			var trimmed = Path.TrimEndingDirectorySeparator(normalized);
			if (string.IsNullOrWhiteSpace(trimmed))
			{
				_statusLabel.Text = _texts.InvalidPath;
				return false;
			}
			foreach (var item in _foldersList.Items)
			{
				if (string.Equals(item?.ToString(), trimmed, StringComparison.OrdinalIgnoreCase))
				{
					_statusLabel.Text = _texts.Duplicate;
					return false;
				}
			}
			if (GetRefusal(trimmed) is { } refusal)
			{
				_statusLabel.Text = refusal;
				return false;
			}
			_foldersList.Items.Add(trimmed);
			_foldersList.SelectedIndex = _foldersList.Items.Count - 1;
			_statusLabel.Text = string.Format(CultureInfo.CurrentCulture, _texts.Added, trimmed);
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
			_statusLabel.Text = string.IsNullOrWhiteSpace(removed) ? string.Empty : string.Format(CultureInfo.CurrentCulture, _texts.Removed, removed);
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

			if (_option != null)
			{
				_option.BackColor = _theme.Background;
				_option.ForeColor = _theme.Foreground;
			}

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
