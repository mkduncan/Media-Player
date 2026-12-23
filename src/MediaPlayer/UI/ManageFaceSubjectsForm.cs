using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	/// <summary>
	/// Accessible dialog for inspecting, renaming, and merging stored face subjects.
	/// User names and merges are stored in <see cref="PlaylistDatabase"/> and preserved across re-scans.
	/// </summary>
	public sealed class ManageFaceSubjectsForm : Form, IThemeAwareForm
	{
		private readonly PlaylistDatabase _database;
		private readonly Func<IReadOnlyList<string>, Task>? _onVideosUpdated;
		private ThemeColors _theme;
		private ThemeColors _baseCustomTheme;
		private bool _userPreferenceSubscribed;

		private ListView _listView = null!;
		private TextBox _nameTextBox = null!;
		private Button _renameButton = null!;
		private Button _mergeButton = null!;
		private Button _closeButton = null!;
		private Label _statusLabel = null!;
		private List<StoredFaceSubject> _subjects = new();

		public ManageFaceSubjectsForm(
			PlaylistDatabase database,
			ThemeColors? theme = null,
			Func<IReadOnlyList<string>, Task>? onVideosUpdated = null)
		{
			_database = database ?? throw new ArgumentNullException(nameof(database));
			_baseCustomTheme = theme is { IsHighContrast: false } custom
				? custom
				: ThemeManager.GetThemeColors(UITheme.ModernDark);
			_theme = theme ?? ThemeManager.GetEffectiveThemeColors(UITheme.ModernDark);
			_onVideosUpdated = onVideosUpdated;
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
			Shown += async (_, __) => await ReloadSubjectsAsync();
		}

		internal ThemeColors ActiveThemeForTests => _theme;

		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			if (!theme.IsHighContrast)
			{
				_baseCustomTheme = theme;
			}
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
			}, "ManageSubjectsPreferenceChanged");
		}

		internal ListView SubjectsListView => _listView;
		internal TextBox RenameTextBox => _nameTextBox;
		internal Button RenameButton => _renameButton;
		internal Button MergeButton => _mergeButton;
		internal Button CloseButton => _closeButton;

		private void InitializeComponent()
		{
			var title = UiStrings.Get("Subjects_Title");
			Text = title;
			AccessibleName = title;
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			UiTextScale.ApplyToDialog(this);
			float sf = UiTextScale.ScaleFactor;
			int maxW = Math.Max(680, (Screen.PrimaryScreen?.WorkingArea.Width ?? 1280) - 48);
			int maxH = Math.Max(380, (Screen.PrimaryScreen?.WorkingArea.Height ?? 768) - 48);
			Size = new Size(Math.Min((int)(920 * sf), maxW), Math.Min((int)(520 * sf), maxH));
			MinimumSize = new Size(680, 380);
			StartPosition = FormStartPosition.CenterParent;
			KeyPreview = true;

			var introLabel = new Label
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				MaximumSize = new Size(Math.Max(200, ClientSize.Width - 24), 0),
				Padding = new Padding(12, 10, 12, 6),
				Text = UiStrings.Get("Subjects_Instructions"),
				AccessibleName = UiStrings.Get("Subjects_InstructionsAcc")
			};
			SizeChanged += (_, __) => introLabel.MaximumSize = new Size(Math.Max(200, ClientSize.Width - 24), 0);

			_listView = new ListView
			{
				Dock = DockStyle.Fill,
				View = View.Details,
				FullRowSelect = true,
				MultiSelect = true,
				HideSelection = false,
				BorderStyle = BorderStyle.FixedSingle,
				AccessibleName = UiStrings.Get("Subjects_ListAcc")
			};
			_listView.Columns.Add(UiStrings.Get("Subjects_ColName"), (int)(180 * sf));
			_listView.Columns.Add(UiStrings.Get("Subjects_ColAttributes"), (int)(220 * sf));
			_listView.Columns.Add(UiStrings.Get("Subjects_ColVideos"), (int)(75 * sf));
			_listView.Columns.Add(UiStrings.Get("Subjects_ColFrames"), (int)(75 * sf));
			_listView.Columns.Add(UiStrings.Get("Subjects_ColScreenTime"), (int)(105 * sf));
			_listView.Columns.Add(UiStrings.Get("Subjects_ColSampleVideo"), (int)(200 * sf));
			_listView.SelectedIndexChanged += (_, __) => UpdateActionStates();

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
				Text = UiStrings.Get("Subjects_NameLabel"),
				AutoSize = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 5, 6, 3),
				AccessibleName = UiStrings.Get("Subjects_NameLabelAcc")
			};

			_nameTextBox = new TextBox
			{
				Width = 240,
				PlaceholderText = UiStrings.Get("Subjects_NamePlaceholder"),
				AccessibleName = UiStrings.Get("Subjects_NameAcc"),
				Margin = new Padding(0, 2, 8, 2)
			};

			_renameButton = new Button
			{
				Text = UiStrings.Get("Common_RenameMnemonic"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(90, 26),
				Padding = new Padding(8, 0, 8, 0),
				Enabled = false,
				AccessibleName = UiStrings.Get("Subjects_RenameAcc"),
				Margin = new Padding(0, 1, 6, 1)
			};
			_renameButton.Click += async (_, __) => await RenameSelectedAsync();

			_mergeButton = new Button
			{
				Text = UiStrings.Get("Subjects_MergeText"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(130, 26),
				Padding = new Padding(8, 0, 8, 0),
				Enabled = false,
				AccessibleName = UiStrings.Get("Subjects_MergeAcc"),
				Margin = new Padding(0, 1, 6, 1)
			};
			_mergeButton.Click += async (_, __) => await MergeSelectedAsync();

			_closeButton = new Button
			{
				Text = UiStrings.Get("Common_Close"),
				DialogResult = DialogResult.Cancel,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(84, 26),
				Padding = new Padding(8, 0, 8, 0),
				AccessibleName = UiStrings.Get("Subjects_CloseAcc"),
				Margin = new Padding(0, 1, 0, 1)
			};
			_closeButton.Click += (_, __) => Close();

			_statusLabel = new Label
			{
				AutoSize = true,
				Margin = new Padding(0, 6, 0, 2),
				Text = UiStrings.Get("Subjects_Loading"),
				AccessibleName = UiStrings.Get("Subjects_StatusAcc")
			};

			actionRow.Controls.AddRange(new Control[]
			{
				nameLabel,
				_nameTextBox,
				_renameButton,
				_mergeButton,
				_closeButton
			});
			bottomPanel.Controls.Add(actionRow, 0, 0);
			bottomPanel.Controls.Add(_statusLabel, 0, 1);

			Controls.Add(_listView);
			Controls.Add(introLabel);
			Controls.Add(bottomPanel);

			AcceptButton = _renameButton;
			CancelButton = _closeButton;
		}

		private void ApplyTheme()
		{
			BackColor = _theme.Background;
			ForeColor = _theme.Foreground;
			_listView.BackColor = _theme.ListBackground;
			_listView.ForeColor = _theme.Foreground;
			WindowTheming.ApplyListView(_listView, _theme);
			var border = _theme.IsHighContrast
				? _theme.Border
				: ThemeManager.Blend(_theme.ControlBackground, _theme.Foreground, 0.25f);
			_nameTextBox.BackColor = _theme.InputBackground;
			_nameTextBox.ForeColor = _theme.Foreground;
			foreach (var btn in new[] { _renameButton, _mergeButton, _closeButton })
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

		internal async Task ReloadSubjectsAsync()
		{
			_subjects = await _database.GetAllFaceSubjectsAsync();
			_listView.BeginUpdate();
			try
			{
				_listView.Items.Clear();
				foreach (var s in _subjects)
				{
					var item = new ListViewItem(FaceScanMetadata.LocalizeSubjectName(s.EffectiveName)) { Tag = s };
					item.SubItems.Add(string.IsNullOrWhiteSpace(s.AttributesSummary) ? "—" : s.AttributesSummary);
					item.SubItems.Add(s.VideoCount.ToString());
					item.SubItems.Add(s.TotalAppearances.ToString());
					item.SubItems.Add(VideoFileInfo.FormatTime(s.TotalScreenTimeMs));
					item.SubItems.Add(s.SampleVideoName);
					_listView.Items.Add(item);
				}
			}
			finally
			{
				_listView.EndUpdate();
			}

			_statusLabel.Text = _subjects.Count == 0
				? UiStrings.Get("Subjects_NoneStored")
				: UiStrings.Format("Subjects_CountStored", _subjects.Count, UiStrings.Get(_subjects.Count == 1 ? "Subjects_Singular" : "Subjects_Plural"));
			UpdateActionStates();
		}

		private void UpdateActionStates()
		{
			int sel = _listView.SelectedItems.Count;
			_renameButton.Enabled = sel == 1;
			_mergeButton.Enabled = sel >= 2;
			if (sel == 1 && _listView.SelectedItems[0].Tag is StoredFaceSubject subject)
			{
				_nameTextBox.Text = subject.DisplayName;
			}
		}

		private async Task RenameSelectedAsync()
		{
			if (_listView.SelectedItems.Count != 1 || _listView.SelectedItems[0].Tag is not StoredFaceSubject subject)
			{
				return;
			}

			var newName = _nameTextBox.Text.Trim();
			var affected = await _database.RenameFaceSubjectAsync(subject.SubjectKey, newName);
			if (_onVideosUpdated != null && affected.Count > 0)
			{
				await _onVideosUpdated(affected);
			}

			await ReloadSubjectsAsync();
			_statusLabel.Text = string.IsNullOrWhiteSpace(newName)
				? UiStrings.Format("Subjects_ClearedName", subject.SubjectKey)
				: UiStrings.Format("Subjects_Renamed", newName, affected.Count, UiStrings.Get(affected.Count == 1 ? "Face_VideoSingular" : "Face_VideoPlural"));
		}

		private async Task MergeSelectedAsync()
		{
			if (_listView.SelectedItems.Count < 2) return;

			var selected = _listView.SelectedItems
				.Cast<ListViewItem>()
				.Select(i => i.Tag as StoredFaceSubject)
				.Where(s => s != null)
				.Cast<StoredFaceSubject>()
				.ToList();
			if (selected.Count < 2) return;

			var target = selected[0];
			var sources = selected.Skip(1).Select(s => s.SubjectKey).ToList();
			var affected = await _database.MergeFaceSubjectsAsync(target.SubjectKey, sources);
			if (_onVideosUpdated != null && affected.Count > 0)
			{
				await _onVideosUpdated(affected);
			}

			await ReloadSubjectsAsync();
			_statusLabel.Text = UiStrings.Format("Subjects_Merged", sources.Count, UiStrings.Get(sources.Count == 1 ? "Subjects_Singular" : "Subjects_Plural"), FaceScanMetadata.LocalizeSubjectName(target.EffectiveName));
		}
	}
}
