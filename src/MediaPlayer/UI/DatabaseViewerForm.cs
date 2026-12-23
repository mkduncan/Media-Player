using System;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	public sealed class DatabaseViewerForm : Form, IThemeAwareForm
	{
		private DataGridView _gridView = null!;
		private ComboBox _driveSelector = null!;
		private ComboBox _tableSelector = null!;
		private Button _refreshButton = null!;
		private Button _exportButton = null!;
		private Label _statsLabel = null!;
		private Label _statusLabel = null!;
		private TextBox _searchBox = null!;
		private Button _searchButton = null!;
		private int _loadVersion;
		private CancellationTokenSource? _loadCts;
		private ThemeColors _theme;
		private ThemeColors _baseCustomTheme;
		private bool _userPreferenceSubscribed;

		public DatabaseViewerForm(ThemeColors? theme = null)
		{
			_baseCustomTheme = theme is { IsHighContrast: false } custom
				? custom
				: ThemeManager.GetThemeColors(UITheme.ModernDark);
			_theme = theme ?? ThemeManager.GetEffectiveThemeColors(UITheme.ModernDark);
			InitializeComponent();
			LoadDrives();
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
			}, "DbViewerPreferenceChanged");
		}

		private void InitializeComponent()
		{
			var title = UiStrings.Get("DbViewer_Title");
			Text = title;
			AccessibleName = title;
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			UiTextScale.ApplyToDialog(this);
			float sf = UiTextScale.ScaleFactor;
			int maxW = Math.Max(800, (Screen.PrimaryScreen?.WorkingArea.Width ?? 1280) - 48);
			int maxH = Math.Max(500, (Screen.PrimaryScreen?.WorkingArea.Height ?? 768) - 48);
			Size = new Size(Math.Min((int)(1200 * sf), maxW), Math.Min((int)(700 * sf), maxH));
			StartPosition = FormStartPosition.CenterParent;
			MinimumSize = new Size(800, 500);
			KeyPreview = true;
			KeyDown += (_, e) =>
			{
				if (e.KeyCode == Keys.Escape) Close();
			};
			var topPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 1,
				RowCount = 2,
				Padding = new Padding(10)
			};
			topPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			topPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			topPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			var row1 = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
			var row2 = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 4, 0, 0) };

			var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = Math.Max(36, Font.Height + 14), Padding = new Padding(10, 4, 10, 4) };
			_driveSelector = new ComboBox { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = UiStrings.Get("DbViewer_DriveAcc"), Margin = new Padding(0, 2, 8, 2) };
			_driveSelector.SelectedIndexChanged += async (_, __) => await LoadDataAsync();
			_tableSelector = new ComboBox { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = UiStrings.Get("DbViewer_TableAcc"), Margin = new Padding(0, 2, 8, 2) };
			_tableSelector.Items.AddRange(new[] { "MediaCache", "DirectoryCache" });
			_tableSelector.SelectedIndex = 0;
			_tableSelector.SelectedIndexChanged += async (_, __) => await LoadDataAsync();
			_searchBox = new TextBox { Width = 300, PlaceholderText = UiStrings.Get("DbViewer_SearchPlaceholder"), AccessibleName = UiStrings.Get("DbViewer_SearchAcc"), Margin = new Padding(0, 2, 8, 2) };
			_searchBox.KeyDown += async (_, e) =>
			{
				if (e.KeyCode == Keys.Enter)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					await LoadDataAsync();
				}
			};
			_searchButton = new Button { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(100, 26), Padding = new Padding(8, 0, 8, 0), Text = UiStrings.Get("Common_Search"), AccessibleName = UiStrings.Get("Common_Search"), Margin = new Padding(0, 1, 8, 1) };
			_searchButton.Click += async (_, __) => await LoadDataAsync();
			_refreshButton = new Button { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(100, 26), Padding = new Padding(8, 0, 8, 0), Text = UiStrings.Get("Common_Refresh"), AccessibleName = UiStrings.Get("Common_Refresh"), Margin = new Padding(0, 1, 8, 1) };
			_refreshButton.Click += async (_, __) => await LoadDataAsync();
			_exportButton = new Button { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(100, 26), Padding = new Padding(8, 0, 8, 0), Text = UiStrings.Get("DbViewer_ExportCsv"), AccessibleName = UiStrings.Get("DbViewer_ExportCsv"), Margin = new Padding(0, 1, 8, 1) };
			_exportButton.Click += async (_, __) => await ExportToCsvAsync();
			_statsLabel = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(8, 5, 0, 2), Text = UiStrings.Get("DbViewer_SelectDrive"), AccessibleName = UiStrings.Get("DbViewer_CacheSummaryAcc") };
			row1.Controls.AddRange(new Control[] { _driveSelector, _tableSelector, _refreshButton, _exportButton, _statsLabel });
			row2.Controls.AddRange(new Control[] { _searchBox, _searchButton });
			topPanel.Controls.Add(row1, 0, 0);
			topPanel.Controls.Add(row2, 0, 1);

			_gridView = new DataGridView
			{
				Dock = DockStyle.Fill,
				ReadOnly = true,
				AllowUserToAddRows = false,
				AllowUserToDeleteRows = false,
				AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells,
				ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
				AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
				SelectionMode = DataGridViewSelectionMode.FullRowSelect,
				MultiSelect = false,
				AccessibleName = UiStrings.Get("DbViewer_RecordsAcc")
			};
			_statusLabel = new Label { Dock = DockStyle.Fill, Text = UiStrings.Get("Common_Ready"), TextAlign = ContentAlignment.MiddleLeft, AccessibleName = UiStrings.Get("Common_Status") };
			bottomPanel.Controls.Add(_statusLabel);
			Controls.Add(_gridView);
			Controls.Add(topPanel);
			Controls.Add(bottomPanel);

			FormClosing += (_, __) =>
			{
				_loadCts?.Cancel();
				_loadCts?.Dispose();
			};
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

			ApplyTheme();
		}

		private void ApplyTheme()
		{
			BackColor = _theme.Background;
			ForeColor = _theme.Foreground;
			ApplyThemeToControl(this, _theme);
			_gridView.BackgroundColor = _theme.ListBackground;
			_gridView.ForeColor = _theme.Foreground;
			_gridView.GridColor = _theme.IsHighContrast
				? _theme.Border
				: ThemeManager.Blend(_theme.ListBackground, _theme.Foreground, 0.12f);
			if (IsHandleCreated)
			{
				WindowTheming.ApplyTitleBar(this, _theme);
			}
		}

		private static void ApplyThemeToControl(Control root, ThemeColors theme)
		{
			foreach (Control ctrl in root.Controls)
			{
				ctrl.BackColor = theme.ControlBackground;
				ctrl.ForeColor = theme.Foreground;
				if (ctrl is Button btn)
				{
					btn.FlatStyle = theme.IsHighContrast ? FlatStyle.Flat : FlatStyle.Standard;
					btn.BackColor = theme.ControlBackground;
					btn.ForeColor = theme.ButtonForeground;
					if (theme.IsHighContrast)
					{
						btn.FlatAppearance.BorderColor = theme.Border;
					}
				}
				else if (ctrl is TextBox or ComboBox)
				{
					ctrl.BackColor = theme.InputBackground;
					ctrl.ForeColor = theme.Foreground;
				}
				else if (ctrl is DataGridView grid)
				{
					// Visual-styles headers ignore the colors below, so turn them off.
					grid.EnableHeadersVisualStyles = false;
					if (theme.IsHighContrast)
					{
						grid.DefaultCellStyle.BackColor = theme.ListBackground;
						grid.DefaultCellStyle.ForeColor = theme.Foreground;
						grid.DefaultCellStyle.SelectionBackColor = theme.Highlight;
						grid.DefaultCellStyle.SelectionForeColor = theme.HighlightText;
						grid.AlternatingRowsDefaultCellStyle.BackColor = theme.ListBackground;
						grid.ColumnHeadersDefaultCellStyle.BackColor = theme.MenuBackground;
						grid.ColumnHeadersDefaultCellStyle.ForeColor = theme.Foreground;
						grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = theme.Highlight;
						grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = theme.HighlightText;
						grid.RowHeadersDefaultCellStyle.BackColor = theme.MenuBackground;
						grid.RowHeadersDefaultCellStyle.ForeColor = theme.Foreground;
					}
					else
					{
						grid.DefaultCellStyle.BackColor = theme.ControlBackground;
						grid.DefaultCellStyle.ForeColor = theme.Foreground;
						grid.ColumnHeadersDefaultCellStyle.BackColor = theme.MenuBackground;
						grid.ColumnHeadersDefaultCellStyle.ForeColor = theme.Foreground;
						grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = theme.MenuBackground;
						grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = theme.Foreground;
						grid.RowHeadersDefaultCellStyle.BackColor = theme.MenuBackground;
						grid.RowHeadersDefaultCellStyle.ForeColor = theme.Foreground;
						grid.DefaultCellStyle.SelectionBackColor = ThemeManager.Blend(theme.ControlBackground, theme.Accent, 0.32f);
						grid.DefaultCellStyle.SelectionForeColor = theme.Foreground;
						grid.AlternatingRowsDefaultCellStyle.BackColor = ThemeManager.Blend(theme.ControlBackground, theme.Foreground, 0.04f);
					}
				}
				ApplyThemeToControl(ctrl, theme);
			}
		}

		private void LoadDrives()
		{
			_driveSelector.Items.Clear();
			var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady);
			foreach (var drive in drives)
			{
				if (PersistentDiskDatabase.DatabaseExistsForDisk(drive.RootDirectory.FullName))
				{
					_driveSelector.Items.Add(new DriveItem { Drive = drive, DisplayName = $"{drive.Name} ({drive.VolumeLabel})" });
				}
			}
			if (_driveSelector.Items.Count > 0)
				_driveSelector.SelectedIndex = 0;
		}

		private async Task LoadDataAsync()
		{
			if (_driveSelector.SelectedItem is not DriveItem driveItem) return;
			_loadCts?.Cancel();
			_loadCts?.Dispose();
			_loadCts = new CancellationTokenSource();
			var currentVersion = Interlocked.Increment(ref _loadVersion);
			var token = _loadCts.Token;

			SetStatus(UiStrings.Get("DbViewer_Loading"));
			// Every await resumes on the UI thread (ConfigureAwait(true)); the queries themselves run on the
			// database's own worker, so the grid and labels are only ever touched from the UI thread.
			bool IsStale() => currentVersion != Volatile.Read(ref _loadVersion) || token.IsCancellationRequested || IsDisposed;
			try
			{
				_gridView.DataSource = null;
				var diskDb = PersistentDiskDatabase.GetForDisk(driveItem.Drive.RootDirectory.FullName);
				var table = _tableSelector.SelectedItem?.ToString() ?? "MediaCache";
				var search = _searchBox.Text?.Trim() ?? "";
				DataTable data = await diskDb.QueryTableAsync(table, search).ConfigureAwait(true);
				if (IsStale()) return;
				_gridView.DataSource = data;
				if (table == "MediaCache")
				{
					var stats = await diskDb.GetCacheStatsAsync().ConfigureAwait(true);
					if (IsStale()) return;
					_statsLabel.Text = UiStrings.Format("DbViewer_MediaStats", stats.validFiles, stats.directories, VideoFileInfo.FormatFileSize(stats.totalSize));
				}
				else
				{
					var stats = await diskDb.GetTableStatsAsync(table).ConfigureAwait(true);
					if (IsStale()) return;
					_statsLabel.Text = UiStrings.Format("DbViewer_TableStats", stats.label, stats.rows);
				}
				SetStatus(UiStrings.Format("DbViewer_RowCount", data.Rows.Count));
			}
			catch (Exception ex) when (!IsDisposed)
			{
				Logger.Log(Logger.Level.Warning, $"Database viewer load failed: {ex.Message}");
				SetStatus(UiStrings.Get("DbViewer_LoadFailed"));
				MessageBox.Show(this, UiStrings.Format("DbViewer_LoadFailedBody", Environment.NewLine),
					UiStrings.Get("DbViewer_Title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		private async Task ExportToCsvAsync()
		{
			if (_driveSelector.SelectedItem is not DriveItem driveItem) return;
			try
			{
				using var dialog = new SaveFileDialog
				{
					Filter = $"{UiStrings.Get("Filter_CsvFile")} (*.csv)|*.csv",
					FileName = $"database_export_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
				};
				if (dialog.ShowDialog(this) != DialogResult.OK) return;
				SetStatus(UiStrings.Get("DbViewer_Exporting"));
				var diskDb = PersistentDiskDatabase.GetForDisk(driveItem.Drive.RootDirectory.FullName);
				var table = _tableSelector.SelectedItem?.ToString() ?? "MediaCache";
				var search = _searchBox.Text?.Trim() ?? "";
				await diskDb.ExportTableAsync(table, search, dialog.FileName, CancellationToken.None).ConfigureAwait(true);
				SetStatus(UiStrings.Format("DbViewer_Exported", Path.GetFileName(dialog.FileName)));
			}
			catch (Exception ex) when (!IsDisposed)
			{
				Logger.Log(Logger.Level.Warning, $"Database export failed: {ex.Message}");
				SetStatus(UiStrings.Get("DbViewer_ExportFailed"));
				MessageBox.Show(this, UiStrings.Format("DbViewer_ExportFailedBody", Environment.NewLine),
					UiStrings.Get("DbViewer_ExportTitle"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		internal DataGridView GridViewForTests => _gridView;
		internal ComboBox TableSelectorForTests => _tableSelector;
		internal TextBox SearchBoxForTests => _searchBox;
		internal Label StatusLabelForTests => _statusLabel;
		internal Label StatsLabelForTests => _statsLabel;
		internal ComboBox DriveSelectorForTests => _driveSelector;
		internal Task LoadDataForTestsAsync() => LoadDataAsync();

		private void SetStatus(string text)
		{
			_statusLabel.Text = text;
		}

		private sealed class DriveItem
		{
			public DriveInfo Drive { get; set; } = null!;
			public string DisplayName { get; set; } = "";
			public override string ToString() => DisplayName;
		}
	}
}
