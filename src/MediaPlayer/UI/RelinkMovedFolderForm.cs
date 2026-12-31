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
	/// Accessible, themed dialog for detecting a missing/moved folder and relinking all
	/// matching library entries, bookmarks, resume positions, and track preferences in one step.
	/// </summary>
	internal sealed class RelinkMovedFolderForm : Form, IThemeAwareForm
	{
		private readonly PlaylistDatabase _database;
		private readonly IReadOnlyList<string> _playlistPaths;
		private readonly Func<string, string, Task<FolderRelinkResult>> _onRelink;
		private ThemeColors _theme;
		private ThemeColors _baseCustomTheme;
		private bool _userPreferenceSubscribed;

		private Label _oldFolderLabel = null!;
		private ComboBox _oldFolderComboBox = null!;
		private Label _newFolderLabel = null!;
		private TextBox _newFolderTextBox = null!;
		private Button _browseButton = null!;
		private Label _previewLabel = null!;
		private Button _relinkButton = null!;
		private Button _cancelButton = null!;
		private List<string> _trackedPaths = new();
		private readonly System.Windows.Forms.Timer _previewTimer = new() { Interval = 250 };
		private int _previewVersion;
		private bool _isRelinking;
		private int _matchedCount;

		public RelinkMovedFolderForm(
			PlaylistDatabase database,
			IReadOnlyList<string>? playlistPaths,
			ThemeColors theme,
			Func<string, string, Task<FolderRelinkResult>> onRelink)
		{
			_database = database ?? throw new ArgumentNullException(nameof(database));
			_playlistPaths = playlistPaths ?? Array.Empty<string>();
			_onRelink = onRelink ?? throw new ArgumentNullException(nameof(onRelink));
			_baseCustomTheme = !theme.IsHighContrast ? theme : ThemeManager.GetThemeColors(UITheme.ModernDark);
			_theme = theme;

			InitializeComponent();
			ApplyTheme();
			_previewTimer.Tick += async (_, __) =>
			{
				_previewTimer.Stop();
				await RefreshPreviewAsync();
			};
			SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
			_userPreferenceSubscribed = true;
			Disposed += (_, __) =>
			{
				_previewTimer.Dispose();
				if (_userPreferenceSubscribed)
				{
					SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
					_userPreferenceSubscribed = false;
				}
			};
			Shown += async (_, __) => await LoadCandidatesAsync();
		}

		internal ComboBox OldFolderComboBoxForTests => _oldFolderComboBox;
		internal TextBox NewFolderTextBoxForTests => _newFolderTextBox;
		internal Button BrowseButtonForTests => _browseButton;
		internal Button RelinkButtonForTests => _relinkButton;
		internal Button CancelButtonForTests => _cancelButton;
		internal Label PreviewLabelForTests => _previewLabel;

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
			}, "RelinkMovedFolderPreferenceChanged");
		}

		private void InitializeComponent()
		{
			var title = UiStrings.Get("RelinkFolder_Title");
			Text = title;
			AccessibleName = title;
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			FormBorderStyle = FormBorderStyle.Sizable;
			StartPosition = FormStartPosition.CenterParent;
			UiTextScale.ApplyToDialog(this);
			MinimumSize = new Size(620, UiTextScale.Scale(260));
			Size = UiTextScale.DialogSize(700, 280);
			KeyPreview = true;

			var layout = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				ColumnCount = 3,
				RowCount = 5,
				Padding = new Padding(14, 12, 14, 12)
			};
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
			layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

			_oldFolderLabel = new Label
			{
				Text = UiStrings.Get("RelinkFolder_OldLabel"),
				AutoSize = true,
				Margin = new Padding(0, 0, 0, 4),
				AccessibleName = UiStrings.Get("RelinkFolder_OldAcc")
			};
			layout.SetColumnSpan(_oldFolderLabel, 3);
			layout.Controls.Add(_oldFolderLabel, 0, 0);

			_oldFolderComboBox = new ComboBox
			{
				Dock = DockStyle.Fill,
				DropDownStyle = ComboBoxStyle.DropDown,
				AccessibleName = UiStrings.Get("RelinkFolder_OldAcc"),
				Margin = new Padding(0, 0, 0, 10),
				TabStop = true
			};
			_oldFolderComboBox.TextChanged += (_, __) => SchedulePreview();
			_oldFolderComboBox.SelectedIndexChanged += (_, __) => SchedulePreview();
			layout.SetColumnSpan(_oldFolderComboBox, 3);
			layout.Controls.Add(_oldFolderComboBox, 0, 1);

			_newFolderLabel = new Label
			{
				Text = UiStrings.Get("RelinkFolder_NewLabel"),
				AutoSize = true,
				Margin = new Padding(0, 0, 0, 4),
				AccessibleName = UiStrings.Get("RelinkFolder_NewAcc")
			};
			layout.SetColumnSpan(_newFolderLabel, 3);
			layout.Controls.Add(_newFolderLabel, 0, 2);

			_newFolderTextBox = new TextBox
			{
				Dock = DockStyle.Fill,
				Anchor = AnchorStyles.Left | AnchorStyles.Right,
				AccessibleName = UiStrings.Get("RelinkFolder_NewAcc"),
				Margin = new Padding(0, 2, 8, 10),
				TabStop = true
			};
			_newFolderTextBox.TextChanged += (_, __) => SchedulePreview();
			layout.SetColumnSpan(_newFolderTextBox, 2);
			layout.Controls.Add(_newFolderTextBox, 0, 3);

			_browseButton = new Button
			{
				Text = UiStrings.Get("RelinkFolder_BrowseMnemonic"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(88, 26),
				Padding = new Padding(8, 0, 8, 0),
				AccessibleName = UiStrings.Get("RelinkFolder_BrowseAcc"),
				Margin = new Padding(0, 0, 0, 10),
				TabStop = true
			};
			_browseButton.Click += (_, __) => BrowseForNewFolder();
			layout.Controls.Add(_browseButton, 2, 3);

			var bottomPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Bottom,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 1,
				RowCount = 2,
				Margin = Padding.Empty
			};
			bottomPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			bottomPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			bottomPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			var loadingText = UiStrings.Get("RelinkFolder_Loading");
			_previewLabel = new Label
			{
				AutoSize = true,
				MaximumSize = new Size(ClientSize.Width - 34, 0),
				Margin = new Padding(0, 4, 0, 10),
				Text = loadingText,
				AccessibleName = loadingText
			};

			var buttonRow = new FlowLayoutPanel
			{
				FlowDirection = FlowDirection.RightToLeft,
				WrapContents = false,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Dock = DockStyle.Fill,
				Margin = Padding.Empty
			};

			_cancelButton = new Button
			{
				Text = UiStrings.Get("Common_CancelMnemonic"),
				DialogResult = DialogResult.Cancel,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(80, 26),
				Padding = new Padding(8, 0, 8, 0),
				AccessibleName = UiStrings.Get("Common_Cancel"),
				Margin = new Padding(8, 0, 0, 0),
				TabStop = true
			};
			_cancelButton.Click += (_, __) => Close();

			_relinkButton = new Button
			{
				Text = UiStrings.Get("RelinkFolder_RelinkMnemonic"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(80, 26),
				Padding = new Padding(8, 0, 8, 0),
				Enabled = false,
				AccessibleName = UiStrings.Get("RelinkFolder_RelinkAcc"),
				Margin = Padding.Empty,
				TabStop = true
			};
			_relinkButton.Click += async (_, __) => await ExecuteRelinkAsync();

			buttonRow.Controls.Add(_cancelButton);
			buttonRow.Controls.Add(_relinkButton);
			bottomPanel.Controls.Add(_previewLabel, 0, 0);
			bottomPanel.Controls.Add(buttonRow, 0, 1);

			layout.SetColumnSpan(bottomPanel, 3);
			layout.Controls.Add(bottomPanel, 0, 4);

			Controls.Add(layout);
			AcceptButton = _relinkButton;
			CancelButton = _cancelButton;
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
			_oldFolderLabel.ForeColor = _theme.Foreground;
			_oldFolderComboBox.BackColor = _theme.InputBackground;
			_oldFolderComboBox.ForeColor = _theme.Foreground;
			_newFolderLabel.ForeColor = _theme.Foreground;
			_newFolderTextBox.BackColor = _theme.InputBackground;
			_newFolderTextBox.ForeColor = _theme.Foreground;
			_previewLabel.ForeColor = _theme.Foreground;

			var border = _theme.IsHighContrast
				? _theme.Border
				: ThemeManager.Blend(_theme.ControlBackground, _theme.Foreground, 0.25f);
			foreach (var btn in new[] { _browseButton, _relinkButton, _cancelButton })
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

		private void SetPreviewText(string text)
		{
			_previewLabel.Text = text;
			_previewLabel.AccessibleName = text;
		}

		internal async Task LoadCandidatesAsync()
		{
			var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				merged.UnionWith(await Task.Run(() => _database.GetAllTrackedFilePathsAsync()));
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Relinking looks only at the open playlist, because the library could not be read: {ex.Message}");
			}
			for (int i = 0; i < _playlistPaths.Count; i++)
			{
				if (!string.IsNullOrWhiteSpace(_playlistPaths[i]))
				{
					merged.Add(_playlistPaths[i]);
				}
			}
			_trackedPaths = merged.ToList();

			var candidates = await Task.Run(() => FolderRelinkPlanner.FindMissingFolderCandidates(_trackedPaths));
			if (IsDisposed) return;

			_oldFolderComboBox.BeginUpdate();
			try
			{
				_oldFolderComboBox.Items.Clear();
				foreach (var candidate in candidates)
				{
					_oldFolderComboBox.Items.Add(candidate.FolderPath);
				}
				if (candidates.Count > 0 && _oldFolderComboBox.Text.Length == 0)
				{
					_oldFolderComboBox.SelectedIndex = 0;
				}
			}
			finally
			{
				_oldFolderComboBox.EndUpdate();
			}

			if (candidates.Count == 0 && _oldFolderComboBox.Text.Length == 0)
			{
				SetPreviewText(UiStrings.Get("RelinkFolder_NoMissingFolders"));
			}
			else
			{
				SchedulePreview();
			}
		}

		private void BrowseForNewFolder()
		{
			using var dlg = new FolderBrowserDialog
			{
				Description = UiStrings.Get("RelinkFolder_BrowseDescription"),
				UseDescriptionForTitle = true,
				ShowNewFolderButton = false
			};
			if (Directory.Exists(_newFolderTextBox.Text))
			{
				dlg.SelectedPath = _newFolderTextBox.Text;
			}
			if (dlg.ShowDialog(this) == DialogResult.OK)
			{
				_newFolderTextBox.Text = dlg.SelectedPath;
			}
		}

		/// <summary>Looks for the files shortly after the last key press, so that typing a path stays smooth.</summary>
		private void SchedulePreview()
		{
			_previewVersion++;
			_matchedCount = 0;
			_relinkButton.Enabled = false;
			_previewTimer.Stop();
			_previewTimer.Start();
		}

		private async Task RefreshPreviewAsync()
		{
			if (_isRelinking) return;
			var oldRaw = _oldFolderComboBox.Text?.Trim() ?? string.Empty;
			var newRaw = _newFolderTextBox.Text?.Trim() ?? string.Empty;
			if (oldRaw.Length == 0 || newRaw.Length == 0)
			{
				SetPreviewText(UiStrings.Get("RelinkFolder_SelectNewFolder"));
				return;
			}

			var normOld = FolderRelinkPlanner.NormalizeFolderRoot(oldRaw);
			var normNew = FolderRelinkPlanner.NormalizeFolderRoot(newRaw);
			if (normOld == null || normNew == null || string.Equals(normOld, normNew, StringComparison.OrdinalIgnoreCase))
			{
				SetPreviewText(UiStrings.Get("RelinkFolder_InvalidPath"));
				return;
			}

			int version = _previewVersion;
			var tracked = _trackedPaths;
			var (folderExists, count) = await Task.Run(() => Directory.Exists(normNew)
				? (true, FolderRelinkPlanner.BuildRelinkMappings(tracked, normOld, normNew).Count)
				: (false, 0));
			if (IsDisposed || _isRelinking || version != _previewVersion) return;

			_matchedCount = count;
			_relinkButton.Enabled = count > 0;
			if (!folderExists)
			{
				SetPreviewText(UiStrings.Get("RelinkFolder_NewFolderNotFound"));
				return;
			}
			if (count == 0)
			{
				SetPreviewText(UiStrings.Get("RelinkFolder_NoMatches"));
				return;
			}
			var word = UiStrings.Get(count == 1 ? "RelinkFolder_FileSingular" : "RelinkFolder_FilePlural");
			SetPreviewText(UiStrings.Format("RelinkFolder_PreviewMatches", count, word));
		}

		internal async Task<bool> ExecuteRelinkAsync()
		{
			if (_isRelinking || _matchedCount <= 0) return false;
			var normOld = FolderRelinkPlanner.NormalizeFolderRoot(_oldFolderComboBox.Text);
			var normNew = FolderRelinkPlanner.NormalizeFolderRoot(_newFolderTextBox.Text);
			if (normOld == null || normNew == null) return false;

			_isRelinking = true;
			_relinkButton.Enabled = false;
			SetInputsEnabled(false);
			SetPreviewText(UiStrings.Get("RelinkFolder_Working"));
			try
			{
				var result = await _onRelink(normOld, normNew);
				if (result.RelinkedMediaFiles > 0 ||
					result.RelinkedBookmarks > 0 ||
					result.RelinkedPlaybackPositions > 0 ||
					result.RelinkedTrackPreferences > 0 ||
					result.RelinkedFaceLinks > 0 ||
					result.RelinkedWatchHistory > 0)
				{
					if (!IsDisposed)
					{
						DialogResult = DialogResult.OK;
						Close();
					}
					return true;
				}
				if (!IsDisposed)
				{
					SetInputsEnabled(true);
					// After a failure nothing has changed, so the same relinking can be tried again.
					SetPreviewText(UiStrings.Get(result.Failed ? "Status_RelinkFailed" : "RelinkFolder_NoMatches"));
					_relinkButton.Enabled = result.Failed;
				}
				return false;
			}
			finally
			{
				_isRelinking = false;
			}
		}

		private void SetInputsEnabled(bool enabled)
		{
			_oldFolderComboBox.Enabled = enabled;
			_newFolderTextBox.Enabled = enabled;
			_browseButton.Enabled = enabled;
		}
	}
}
