using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;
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
			Text = "Manage Face Subjects";
			AccessibleName = "Manage Face Subjects";
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			Size = new Size(860, 520);
			MinimumSize = new Size(640, 380);
			StartPosition = FormStartPosition.CenterParent;
			KeyPreview = true;

			var introLabel = new Label
			{
				Dock = DockStyle.Top,
				Height = 36,
				Padding = new Padding(12, 10, 12, 4),
				Text = "Select one subject to rename it, or select two or more subjects (Ctrl+Click) to merge them into the first selected subject.",
				AccessibleName = "Face subjects instructions"
			};

			_listView = new ListView
			{
				Dock = DockStyle.Fill,
				View = View.Details,
				FullRowSelect = true,
				MultiSelect = true,
				HideSelection = false,
				BorderStyle = BorderStyle.FixedSingle,
				AccessibleName = "Face subjects list"
			};
			_listView.Columns.Add("Name", 180);
			_listView.Columns.Add("Attributes", 220);
			_listView.Columns.Add("Videos", 65);
			_listView.Columns.Add("Frames", 65);
			_listView.Columns.Add("Screen Time", 90);
			_listView.Columns.Add("Sample Video", 190);
			_listView.SelectedIndexChanged += (_, __) => UpdateActionStates();

			var bottomPanel = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = 84,
				Padding = new Padding(12, 8, 12, 8)
			};

			var nameLabel = new Label
			{
				Text = "Subject &name:",
				AutoSize = true,
				Location = new Point(12, 14),
				AccessibleName = "Subject name label"
			};

			_nameTextBox = new TextBox
			{
				Location = new Point(108, 11),
				Width = 240,
				PlaceholderText = "Enter a name...",
				AccessibleName = "Subject name"
			};

			_renameButton = new Button
			{
				Text = "&Rename",
				Location = new Point(358, 10),
				Width = 90,
				Height = 26,
				Enabled = false,
				AccessibleName = "Rename selected subject"
			};
			_renameButton.Click += async (_, __) => await RenameSelectedAsync();

			_mergeButton = new Button
			{
				Text = "&Merge Selected",
				Location = new Point(458, 10),
				Width = 130,
				Height = 26,
				Enabled = false,
				AccessibleName = "Merge selected subjects"
			};
			_mergeButton.Click += async (_, __) => await MergeSelectedAsync();

			_closeButton = new Button
			{
				Text = "Close",
				DialogResult = DialogResult.Cancel,
				Anchor = AnchorStyles.Top | AnchorStyles.Right,
				Location = new Point(bottomPanel.Width - 96, 10),
				Width = 84,
				Height = 26,
				AccessibleName = "Close manage face subjects"
			};
			_closeButton.Click += (_, __) => Close();

			_statusLabel = new Label
			{
				Location = new Point(12, 48),
				AutoSize = true,
				Text = "Loading subjects…",
				AccessibleName = "Face subjects status"
			};

			bottomPanel.Controls.AddRange(new Control[]
			{
				nameLabel,
				_nameTextBox,
				_renameButton,
				_mergeButton,
				_closeButton,
				_statusLabel
			});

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
					var item = new ListViewItem(s.EffectiveName) { Tag = s };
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
				? "No scanned face subjects stored yet. Use Tools > Scan Playlist for Faces first."
				: $"{_subjects.Count} stored {(_subjects.Count == 1 ? "subject" : "subjects")} (user names and merges survive re-scans).";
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
				? $"Cleared custom name for {subject.SubjectKey}."
				: $"Renamed subject to '{newName}' ({affected.Count} {(affected.Count == 1 ? "video" : "videos")} updated).";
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
			_statusLabel.Text = $"Merged {sources.Count} {(sources.Count == 1 ? "subject" : "subjects")} into '{target.EffectiveName}'.";
		}
	}
}
