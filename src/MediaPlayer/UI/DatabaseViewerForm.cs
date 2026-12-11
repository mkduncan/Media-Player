using System;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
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
			Text = "Database Viewer";
			Icon = AppIcon.Get();
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _theme);
			Size = new Size(1200, 700);
			StartPosition = FormStartPosition.CenterParent;
			MinimumSize = new Size(800, 500);
			KeyPreview = true;
			KeyDown += (_, e) =>
			{
				if (e.KeyCode == Keys.Escape) Close();
			};
			var topPanel = new Panel { Dock = DockStyle.Top, Height = 80, Padding = new Padding(10) };
			var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(10) };
			_driveSelector = new ComboBox { Location = new Point(10, 10), Width = 200, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Drive" };
			_driveSelector.SelectedIndexChanged += async (_, __) => await LoadDataAsync();
			_tableSelector = new ComboBox { Location = new Point(220, 10), Width = 200, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Table" };
			_tableSelector.Items.AddRange(new[] { "MediaCache", "DirectoryCache" });
			_tableSelector.SelectedIndex = 0;
			_tableSelector.SelectedIndexChanged += async (_, __) => await LoadDataAsync();
			_searchBox = new TextBox { Location = new Point(10, 45), Width = 300, PlaceholderText = "Search...", AccessibleName = "Search cache" };
			_searchBox.KeyDown += async (_, e) =>
			{
				if (e.KeyCode == Keys.Enter)
				{
					e.Handled = true;
					e.SuppressKeyPress = true;
					await LoadDataAsync();
				}
			};
			_searchButton = new Button { Location = new Point(320, 43), Width = 100, Text = "Search", AccessibleName = "Search" };
			_searchButton.Click += async (_, __) => await LoadDataAsync();
			_refreshButton = new Button { Location = new Point(430, 10), Width = 100, Text = "Refresh", AccessibleName = "Refresh" };
			_refreshButton.Click += async (_, __) => await LoadDataAsync();
			_exportButton = new Button { Location = new Point(540, 10), Width = 100, Text = "Export CSV", AccessibleName = "Export CSV" };
			_exportButton.Click += async (_, __) => await ExportToCsvAsync();
			_statsLabel = new Label { Location = new Point(650, 12), Width = 500, Text = "Select a drive to view", AccessibleName = "Cache summary" };
			topPanel.Controls.AddRange(new Control[] { _driveSelector, _tableSelector, _searchBox, _searchButton, _refreshButton, _exportButton, _statsLabel });

			_gridView = new DataGridView
			{
				Dock = DockStyle.Fill,
				ReadOnly = true,
				AllowUserToAddRows = false,
				AllowUserToDeleteRows = false,
				AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells,
				SelectionMode = DataGridViewSelectionMode.FullRowSelect,
				MultiSelect = false,
				AccessibleName = "Cache records"
			};
			_statusLabel = new Label { Dock = DockStyle.Fill, Text = "Ready", TextAlign = ContentAlignment.MiddleLeft, AccessibleName = "Status" };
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

			SetStatus("Loading...");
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
					_statsLabel.Text = $"Files: {stats.validFiles:N0} | Dirs: {stats.directories:N0} | Size: {VideoFileInfo.FormatFileSize(stats.totalSize)}";
				}
				else
				{
					var stats = await diskDb.GetTableStatsAsync(table).ConfigureAwait(true);
					if (IsStale()) return;
					_statsLabel.Text = $"{stats.label} rows: {stats.rows:N0}";
				}
				SetStatus($"{data.Rows.Count:N0} rows");
			}
			catch (Exception ex) when (!IsDisposed)
			{
				Logger.Log(Logger.Level.Warning, $"Database viewer load failed: {ex.Message}");
				SetStatus("Couldn't load data");
				MessageBox.Show(this, $"Couldn't load the table.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
					"Database Viewer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}

		private async Task ExportToCsvAsync()
		{
			if (_driveSelector.SelectedItem is not DriveItem driveItem) return;
			try
			{
				using var dialog = new SaveFileDialog
				{
					Filter = "CSV File (*.csv)|*.csv",
					FileName = $"database_export_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
				};
				if (dialog.ShowDialog(this) != DialogResult.OK) return;
				SetStatus("Exporting...");
				var diskDb = PersistentDiskDatabase.GetForDisk(driveItem.Drive.RootDirectory.FullName);
				var table = _tableSelector.SelectedItem?.ToString() ?? "MediaCache";
				var search = _searchBox.Text?.Trim() ?? "";
				await diskDb.ExportTableAsync(table, search, dialog.FileName, CancellationToken.None).ConfigureAwait(true);
				SetStatus($"Exported to {Path.GetFileName(dialog.FileName)}");
			}
			catch (Exception ex) when (!IsDisposed)
			{
				Logger.Log(Logger.Level.Warning, $"Database export failed: {ex.Message}");
				SetStatus("Export failed");
				MessageBox.Show(this, $"Couldn't export the table.{Environment.NewLine}{Environment.NewLine}{ex.Message}",
					"Export", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
