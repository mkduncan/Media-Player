using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using LibVLCSharp.Shared;
using LibVLCSharp.WinForms;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;
using Microsoft.Win32;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace MediaPlayer
{
	public sealed partial class MainForm : Form
	{
		private readonly object _stateLock = new();
		private readonly object _thumbnailLock = new();
		private readonly SemaphoreSlim _playbackSemaphore = new(1, 1);
		private readonly List<VideoFileInfo> _playlist = new();
		private readonly ConcurrentDictionary<string, Image> _loadedThumbnails = new(StringComparer.OrdinalIgnoreCase);
		private readonly LinkedList<string> _thumbnailLruOrder = new();
		private readonly Dictionary<string, int> _playlistPathIndex = new(StringComparer.OrdinalIgnoreCase);
		private readonly HashSet<string> _scanPendingRowPaths = new(StringComparer.OrdinalIgnoreCase);
		private readonly object _scanPendingRowLock = new();
		private Task? _scanRowUpdateTask;
		private readonly Dictionary<Control, Rectangle> _originalBounds = new();
		private readonly Dictionary<Control, float> _originalFontSizes = new();
		private readonly Dictionary<Control, Font> _scaledFonts = new();
		private bool _hasCustomSplitterDistance;
		private readonly CancellationTokenSource _formCts = new();
		private readonly SemaphoreSlim _scanGate = new(1, 1);
		private readonly SemaphoreSlim _playlistEditGate = new(1, 1);
		private readonly PlaylistUndoHistory _playlistUndoHistory = new();

		private LibVLC? _libVLC;
		private VlcMediaPlayer? _mediaPlayer;
		private IPlaybackBackend? _playbackBackend;
		private MediaScanner? _scanner;
		private ThumbnailCache? _thumbnailCache;
		private PlaylistDatabase? _playlistDatabase;

		private int _currentIndex = -1;
		private ShuffleMode _shuffleMode = ShuffleMode.None;
		private LoopMode _loopMode = LoopMode.None;
		private List<int> _shuffledIndices = new();
		private int _shuffledPosition = -1;
		private bool _isFullscreen;
		private bool _panel1CollapsedBeforeFullscreen;
		private PlaylistViewMode _playlistViewModeBeforeFullscreen;
		private bool _showExtendedPlaylistColumns;
		private bool _faceAnalysisEnabled;
		private bool _faceAnalysisShowBoxes = true;
		private bool _faceAnalysisEstimateAgeGender;
		private bool _faceAnalysisEstimateRace;
		private bool _faceAnalysisAutoScanPlaylist;
		private bool _faceAnalysisLinkAcrossVideos;
		private bool _faceAnalysisConsentAccepted;
		private Rectangle _previousBounds;
		private FormWindowState _windowStateBeforeFullscreen = FormWindowState.Normal;
		private PlaylistViewMode _playlistViewMode = PlaylistViewMode.Details;
		private VideoDisplayMode _displayMode = VideoDisplayMode.FitFrame;
		private AudioNormalizationMode _audioNormalization = AudioNormalizationMode.None;
		private VideoRotation _videoRotation = VideoRotation.Rotate0;
		private float _playbackRate = 1.0f;
		private bool _isMuted;
		private bool _playOnAdd = true;
		private bool _resumePlayback = true;
		private bool _rememberTrackPreferences = true;
		private bool _showSeekBarBookmarkTicks = true;
		private bool _autoLoadSidecarSubtitles = true;
		private List<string> _extraSubtitleFolders = new();
		private string? _snapshotDirectory;
		private readonly AbRepeatLoop _abRepeatLoop = new();
		private int _subtitleDelayMs;
		private int _audioDelayMs;
		private MediaTrackPreference? _activeTrackPreference;
		private bool _hasActiveTrackPreferenceChanges;
		private long _pendingTrackPrefGeneration;
		private MediaTrackPreference? _pendingTrackPref;
		private bool _pendingAudioTrackRestore;
		private bool _pendingSubtitleTrackRestore;
		private bool _pendingExternalSubtitleRestore;
		private string _preferredAudioLanguage = string.Empty;
		private string _preferredSubtitleLanguage = string.Empty;
		private string? _pendingPreferredAudioLanguage;
		private string? _pendingPreferredSubtitleLanguage;
		private long _preferredSubtitleAppliedGeneration = -1;
		private int _pendingAudioApplyAttempts;
		private int _pendingSubtitleApplyAttempts;
		private long _lastAbLoopSeekTick;
		private List<string>? _pendingSidecarSubtitlePaths;
		// In the order in which LibVLC got them.
		private readonly List<string> _attachedSidecarSubtitlePaths = new();
		private string? _lastPlayedToolsFilePath;
		private bool _hasPausedFrameStepTarget;
		private bool _awaitingFrameStepPause;
		private long _pausedFrameStepTargetMs;
		private float _cachedActiveFps;
		private PictureAdjustments _pictureAdjustments = new();
		private EqualizerSettings _equalizerSettings = new();
		private string? _activeMediaFilePath;
		private long _activeMediaGeneration;
		private long _lastKnownPositionMs;
		private long _lastKnownDurationMs;
		private long _pendingResumePositionMs;
		private long _lastPositionSavedTick;
		private bool _isClosing;
		private int _volumeBeforeMute = Constants.DefaultVolumePercent;
		private float _scaleFactor = 1.0f;
		private PlayerState _playerState = PlayerState.Stopped;
		private UITheme _currentTheme = UITheme.ModernDark;
		private ThemeColors _themeColors;
		private bool _userPreferenceSubscribed;
		private bool? _lastAppliedHighContrast;
		private IconType _currentPlayIcon = IconType.Play;
		private IconType _currentMuteIcon = IconType.VolumeHigh;
		private string? _lastScannedDirectory;
		private string? _currentlyPlayingVideoName;

		private MenuStrip _menuStrip = null!;
		private StatusStrip _statusStrip = null!;
		private ToolStripStatusLabel _statusLabel = null!;
		private ToolStripStatusLabel _playbackToolsStatusLabel = null!;
		private ToolStripMenuItem _frameStepMenuItem = null!;
		private ToolStripMenuItem _frameStepBackMenuItem = null!;
		private ToolStripMenuItem _saveStillFrameMenuItem = null!;
		private ToolStripMenuItem _setSnapshotFolderMenuItem = null!;
		private ToolStripMenuItem _saveClipMenuItem = null!;
		private ToolStripMenuItem _findSubtitlesMenuItem = null!;
		private FindSubtitlesForm? _findSubtitlesForm;
		private ToolStripMenuItem _abRepeatMenu = null!;
		private ToolStripMenuItem _delayMenu = null!;
		private ToolStripMenuItem _openFileMenuItem = null!;
		private ToolStripMenuItem _openDirMenuItem = null!;
		private ToolStripMenuItem _loadPlaylistMenuItem = null!;
		private ToolStripMenuItem _savePlaylistMenuItem = null!;
		private ToolStripMenuItem _undoPlaylistEditMenuItem = null!;
		private ToolStripMenuItem _undoPlaylistContextMenuItem = null!;
		private ToolStripMenuItem _redoPlaylistEditMenuItem = null!;
		private ToolStripMenuItem _redoPlaylistContextMenuItem = null!;
		private ToolStripMenuItem _rescanMenuItem = null!;
		private ToolStripMenuItem _scanPlaylistFacesMenuItem = null!;
		private ToolStripMenuItem _rescanPlaylistFacesMenuItem = null!;
		private ToolStripMenuItem _manageFaceSubjectsMenuItem = null!;
		private ToolStripMenuItem _clearFaceDataMenuItem = null!;
		private ToolStripMenuItem _sortByMenu = null!;
		private ToolStripMenuItem _columnsMenu = null!;
		private SplitContainer _splitContainer = null!;
		private Panel _controlPanel = null!;
		private Panel _videoHostPanel = null!;
		private VideoView _videoView = null!;
		private IntPtr _videoViewHandle;
		private FaceOverlayForm? _faceOverlayForm;
		private Panel _faceAnalysisSummaryBar = null!;
		private Label _faceAnalysisSummaryLabel = null!;
		private Panel _ffmpegNoticeBar = null!;
		private Label _ffmpegNoticeLabel = null!;
		private Button _ffmpegNoticeDismissButton = null!;
		private bool _ffmpegNoticeDismissed;
		private bool _ffmpegNoticeVisibleBeforeFullscreen;
		private PlaylistListView _playlistView = null!;
		private ImageList _thumbnailImageList = null!;
		private SeekTrackBar _seekBar = null!;
		private VolumeTrackBar _volumeBar = null!;
		private Label _timeLabel = null!;
		private Label _durationLabel = null!;
		private TransportButton _playPauseButton = null!;
		private TransportButton _stopButton = null!;
		private TransportButton _nextButton = null!;
		private TransportButton _prevButton = null!;
		private TransportButton _muteButton = null!;
		private TransportButton _shuffleButton = null!;
		private TransportButton _loopButton = null!;
		private ToolStripComboBox _filterFieldStrip = null!;
		private WindowTheming.ThemedComboBoxBorder? _filterFieldBorder;
		private ToolStripTextBox _filterSearchStrip = null!;
		private ToolStripButton _filterClearStrip = null!;
		private TableLayoutPanel _playlistLayout = null!;
		private PlaylistFilterField _playlistFilterField = PlaylistFilterField.All;
		private ProgressBar _progressBar = null!;
		private System.Windows.Forms.Timer _uiTimer = null!;
		private CancellationTokenSource? _searchDebounceCts;
		private CancellationTokenSource? _chapterExportCts;
		private Task? _chapterExportTask;
		private CancellationTokenSource? _clipExportCts;
		private Task? _clipExportTask;
		private CancellationTokenSource? _clipListCts;
		/// <summary>The clips to be saved together. They stay when the dialog closes, and go when another video opens or this one stops.</summary>
		private readonly List<ClipToSave> _clipsToSave = new();
		private readonly PlaylistColumnLayout _columnLayout = new();
		private bool _isConfiguringPlaylistColumns;
		private readonly PlaylistSortStack _sortStack = new();
		private readonly PlayNextQueue _playNextQueue = new();
		private ToolStripMenuItem _playNextQueueMenu = null!;
		private ContextMenuStrip? _playlistContextMenuStrip;
		private ToolStripMenuItem _playOnAddMenuItem = null!;
		private int _lastSeekBarValue = -1;
		private string _lastTimeLabelText = string.Empty;
		private string _lastDurationLabelText = string.Empty;
		private ToolTip _toolTip = null!;
		private ToolTip _seekDragToolTip = null!;
		private ToolTip _volumeDragToolTip = null!;
		private SeekPreviewService? _seekPreviewService;
		private SeekPreviewForm? _seekPreviewForm;
		private System.Windows.Forms.Timer? _seekHoverDwellTimer;
		private long? _keyboardSeekPreviewMs;
		private int _pendingHoverClientX;
		private long _pendingHoverTimeMs;
		private string? _pendingHoverName;
		private bool _isMouseOverSeekBar;
		private long _seekPreviewRequestGen;
		private (string Path, long PlaceMs, long PictureTimeMs)? _shownSeekPreview;
		private (long Generation, IReadOnlyList<MediaChapterInfo> Chapters) _seekPreviewChapters = (-1, Array.Empty<MediaChapterInfo>());
		private ToolStripMenuItem _faceAnalysisEnableMenuItem = null!;
		private ToolStripMenuItem _faceAnalysisShowBoxesMenuItem = null!;
		private ToolStripMenuItem _faceAnalysisAgeGenderMenuItem = null!;
		private ToolStripMenuItem _faceAnalysisRaceMenuItem = null!;
		private ToolStripMenuItem _faceAnalysisAutoScanMenuItem = null!;
		private ToolStripMenuItem _faceAnalysisLinkAcrossVideosMenuItem = null!;
		private ToolStripMenuItem _playlistViewDetailsItem = null!;
		private ToolStripMenuItem _playlistViewThumbnailsItem = null!;
		private ToolStripMenuItem _playlistViewHiddenItem = null!;
		private ToolStripMenuItem _showExtendedColumnsMenuItem = null!;
		private ToolStripMenuItem _displayFitItem = null!;
		private ToolStripMenuItem _displayStretchItem = null!;
		private ToolStripMenuItem _displayNativeItem = null!;
		private ToolStripMenuItem _displayFullscreenItem = null!;
		private ToolStripMenuItem _audioNormNoneItem = null!;
		private ToolStripMenuItem _audioNormPeakItem = null!;
		private ToolStripMenuItem _audioNormLoudnessItem = null!;
		private ToolStripMenuItem _subtitleTrackMenu = null!;
		private ToolStripMenuItem _audioTrackMenu = null!;
		private ToolStripMenuItem _chaptersMenu = null!;
		private ToolStripMenuItem _bookmarksMenu = null!;
		private ToolStripMenuItem _deinterlaceMenu = null!;
		private List<VideoBookmark> _activeFileBookmarks = new();
		private ToolStripMenuItem _goToTimeMenuItem = null!;
		private ToolStripMenuItem _pictureAndSoundMenuItem = null!;
		private ToolStripMenuItem _resumePlaybackMenuItem = null!;
		private ToolStripMenuItem _rememberTrackPreferencesMenuItem = null!;
		private ToolStripMenuItem _rotation0Item = null!;
		private ToolStripMenuItem _rotation90Item = null!;
		private ToolStripMenuItem _rotation180Item = null!;
		private ToolStripMenuItem _rotation270Item = null!;
		private readonly Dictionary<UITheme, ToolStripMenuItem> _themeMenuItems = new();
		private readonly Dictionary<int, ToolStripMenuItem> _textSizeMenuItems = new();
		private int _textSizePercent = UiTextScale.DefaultPercent;
		private float _playlistBaseFontSize;
		private Font? _playlistScaledFont;
		private readonly Dictionary<float, ToolStripMenuItem> _speedMenuItems = new();
		private static readonly float[] PlaybackSpeedPresets = { 0.25f, 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f, 3.0f, 4.0f };

		public MainForm(IReadOnlyList<string>? startupPaths = null)
		{
			if (startupPaths != null) _pendingExternalPaths.AddRange(startupPaths);
			Text = UiStrings.Get("App_Name");
			Icon = AppIcon.Get();
			// On a small screen, the controls would otherwise lie behind the taskbar.
			var room = Screen.FromPoint(MousePosition).WorkingArea.Size;
			Size = new Size(Math.Min(1200, room.Width), Math.Min(800, room.Height));
			StartPosition = FormStartPosition.CenterScreen;
			MinimumSize = new Size(900, 600);
			KeyPreview = true;
			_themeColors = ThemeManager.GetEffectiveThemeColors(_currentTheme);
			// Paint in theme colors from the first frame instead of flashing a white window during startup.
			BackColor = _themeColors.Background;
			ForeColor = _themeColors.Foreground;
			HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(this, _themeColors);

			Shown += async (_, __) => await InitializeAsync();
			FormClosing += OnFormClosing;
			ResizeEnd += (_, __) => SyncFaceOverlayLayout();
			Move += (_, __) => SyncFaceOverlayLayout();
			KeyDown += OnMainFormKeyDown;
			DpiChanged += (_, __) => { UpdateDpiScale(); ScaleControls(); ApplyMenuIcons(); };
			Disposed += (_, __) =>
			{
				if (_userPreferenceSubscribed)
				{
					SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
					_userPreferenceSubscribed = false;
				}
				_nowPlayingFont?.Dispose();
				_playlistScaledFont?.Dispose();
				_playlistScaledFont = null;
				_filterFieldBorder?.Dispose();
			};
		}

		private async Task InitializeAsync()
		{
			if (IsReady || _isClosing) return;
			try
			{
				await InitializeCoreAsync();
			}
			catch (Exception ex) when (!_isClosing && !IsDisposed)
			{
				Logger.Log(Logger.Level.Critical, $"Initialization failed: {ex}");
				MessageBox.Show(this, UiStrings.Format("MainForm_InitFailed", UiStrings.Get("App_Name"), Environment.NewLine),
					UiStrings.Get("App_Name"), MessageBoxButtons.OK, MessageBoxIcon.Error);
				Close();
			}
		}

		private async Task InitializeCoreAsync()
		{
			SetStatus(UiStrings.Get("MainForm_StatusInitializing"));
			var settings = await Task.Run(UserSettings.Load).ConfigureAwait(true);
			_audioNormalization = settings.AudioNormalization;
			_videoRotation = settings.VideoRotation;
			_subtitleLook = (settings.Subtitles ?? new SubtitleLook()).Sanitized();

			SetStatus(UiStrings.Get("MainForm_StatusInitializingVlc"));
			var vlcInitialized = await InitializeVlcAsync(settings.AudioNormalization);
			if (!vlcInitialized)
			{
				MessageBox.Show(this, UiStrings.Get("MainForm_VlcInitFailed"),
					UiStrings.Get("App_Name"), MessageBoxButtons.OK, MessageBoxIcon.Error);
				Close();
				return;
			}

			SetupUI();
			ApplyUserSettings(settings);
			_uiReady = true;
			_videoView.MediaPlayer = _mediaPlayer;
			UpdateDpiScale();
			BeginInvoke((Action)StoreOriginalBounds);

			bool newDatabase = !File.Exists(AppPaths.PlaylistDatabasePath);
			await InitializeDatabaseAsync();
			await Task.Run(() => CleanUpFaceAnalysisArtifacts(AppPaths.FaceSnapshotsDirectory)).ConfigureAwait(true);
			await RestoreSavedPlaylistAsync();
			// D-17: Surface any open-time quarantine notice AFTER "Ready" so startup does not overwrite it.
			var startupQuarantineNotice = _playlistDatabase?.StartupQuarantineNotice;
			if (!string.IsNullOrWhiteSpace(startupQuarantineNotice))
			{
				SetStatus(startupQuarantineNotice);
				if (IsHandleCreated)
				{
					AccessibilityObject.RaiseAutomationNotification(
						AutomationNotificationKind.ActionCompleted,
						AutomationNotificationProcessing.ImportantMostRecent,
						startupQuarantineNotice);
				}
			}
			else
			{
				SetStatus(UiStrings.Get("Common_Ready"));
			}
			StartWatchingFolders(playlistWasLost: newDatabase || !string.IsNullOrWhiteSpace(startupQuarantineNotice));
			IsReady = true;
			Logger.Log(Logger.Level.Info, "MainForm ready");
			OpenPendingExternalPaths();
		}

		/// <summary>True once VLC, the UI, and the playlist database have finished initializing.</summary>
		internal bool IsReady { get; private set; }

		/// <summary>True once the controls exist and saved settings have been applied to them.</summary>
		private bool _uiReady;

		private async Task<bool> InitializeVlcAsync(AudioNormalizationMode normalizationMode)
		{
			try
			{
				var vlcPath = FindVlcPath();
				if (!string.IsNullOrWhiteSpace(vlcPath))
				{
					Core.Initialize(vlcPath);
				}
				else
				{
					try
					{
						Core.Initialize();
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Warning, $"Automatic VLC runtime discovery failed: {ex.Message}");
						var userSelectedPath = PromptForVlcPath();
						if (string.IsNullOrWhiteSpace(userSelectedPath))
						{
							return false;
						}

						Core.Initialize(userSelectedPath);
					}
				}

				return await Task.Run(() => CreateLibVlcEngine(normalizationMode, _videoRotation)).ConfigureAwait(true);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"VLC init failed: {ex.Message}");
				return false;
			}
		}

		private string? PromptForVlcPath()
		{
			var result = MessageBox.Show(
				UiStrings.Get("MainForm_VlcNotFoundPrompt"),
				UiStrings.Get("MainForm_VlcNotFoundTitle"),
				MessageBoxButtons.YesNo,
				MessageBoxIcon.Question);
			if (result != DialogResult.Yes)
			{
				return null;
			}

			using var dialog = new FolderBrowserDialog { Description = UiStrings.Get("MainForm_VlcSelectFolder") };
			if (dialog.ShowDialog(this) != DialogResult.OK)
			{
				return null;
			}

			var direct = dialog.SelectedPath;
			if (ContainsLibVlcBinary(direct))
			{
				return direct;
			}

			var knownChildren = new[]
			{
				Path.Combine(direct, "libvlc"),
				Path.Combine(direct, "x64"),
				Path.Combine(direct, "win-x64"),
				Path.Combine(direct, "runtimes", "win-x64", "native"),
				Path.Combine(direct, "runtimes", "win-x64", "native", "libvlc")
			};
			foreach (var child in knownChildren)
			{
				if (Directory.Exists(child) && ContainsLibVlcBinary(child))
				{
					return child;
				}
			}

			MessageBox.Show(
				UiStrings.Get("MainForm_VlcInvalidFolder"),
				UiStrings.Get("MainForm_VlcInvalidFolderTitle"),
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning);
			return null;
		}

		private async Task InitializeDatabaseAsync()
		{
			try
			{
				var (playlistDb, thumbCache, scanner) = await Task.Run(() =>
				{
					Directory.CreateDirectory(AppPaths.DataDirectory);
					return (
						new PlaylistDatabase(AppPaths.PlaylistDatabasePath),
						new ThumbnailCache(AppPaths.ThumbnailsDirectory),
						new MediaScanner());
				}).ConfigureAwait(true);
			_playlistDatabase = playlistDb;
			_playlistDatabase.DatabaseQuarantined += msg => UiHelpers.SafeInvoke(this, () =>
			{
				SetStatus(msg);
				if (IsHandleCreated)
				{
					AccessibilityObject.RaiseAutomationNotification(
						AutomationNotificationKind.ActionCompleted,
						AutomationNotificationProcessing.ImportantMostRecent,
						msg);
				}
				_ = ReloadWatchEntriesAsync();
			}, "PlaylistDbQuarantined");
			// It is read before the list is asked for, so that a long list does not open later.
			_ownOrderReading = Task.Run(playlistDb.GetOwnOrderAsync);
			PersistentDiskDatabase.AnyDatabaseQuarantined += OnDiskDatabaseQuarantined;
			_thumbnailCache = thumbCache;
			_seekPreviewService?.Dispose();
			_seekPreviewService = new SeekPreviewService(_thumbnailCache);
				_scanner = scanner;
				_thumbnailCache.FfmpegMissing += OnFfmpegMissing;
				_scanner.FfmpegMissing += OnFfmpegMissing;
				SetScanningEnabled(true);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Database init failed: {ex.Message}");
				SetStatus(UiStrings.Get("MainForm_DatabaseUnavailable"));
				SetScanningEnabled(false);
			}
		}

		private void SetupUI()
		{
			SuspendLayout();
			InitializeBackgroundWork();
			_columnLayout.Reset(false);
			SetupMenu();
			SetupSplitContainer();
			SetupControlPanel();
			SetupStatusStrip();
			SetupContextMenus();
			SetupVideoMouse();
			SetupFullscreen();
			SetupEventHandlers();
			ApplyMenuIcons();
			// Dock order: Fill first, bottom chrome, notice bar, top menu last — avoids client area overlapping the menu.
			Controls.Add(_splitContainer);
			Controls.Add(_faceAnalysisSummaryBar);
			Controls.Add(_statusStrip);
			Controls.Add(_ffmpegNoticeBar);
			_menuStrip.Dock = DockStyle.Top;
			Controls.Add(_menuStrip);
			MainMenuStrip = _menuStrip;
			SubscribeUserPreferenceChanged();
			ApplyTheme();
			ResumeLayout(true);
		}

		private void SubscribeUserPreferenceChanged()
		{
			if (_userPreferenceSubscribed) return;
			SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
			_userPreferenceSubscribed = true;
		}

		private void OnSystemUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
		{
			if (!ThemeManager.ShouldRefreshThemeOnPreferenceChange(e.Category)) return;
			UiHelpers.SafeInvoke(this, ApplyTheme, "SystemPreferenceChanged");
		}

		private static string[] GetPlaylistFilterFieldLabels() => new[]
		{
			UiStrings.Get("Filter_Field_All"),
			UiStrings.Get("Filter_Field_DisplayName"),
			UiStrings.Get("Filter_Field_Title"),
			UiStrings.Get("Filter_Field_Artist"),
			UiStrings.Get("Filter_Field_Album"),
			UiStrings.Get("Filter_Field_Genre"),
			UiStrings.Get("Filter_Field_Comment"),
			UiStrings.Get("Filter_Field_Filename"),
			UiStrings.Get("Filter_Field_Directory"),
			UiStrings.Get("Filter_Field_FilePath"),
			UiStrings.Get("Filter_Field_Extension"),
			UiStrings.Get("Filter_Field_Format"),
			UiStrings.Get("Filter_Field_VideoCodec"),
			UiStrings.Get("Filter_Field_AudioCodec"),
			UiStrings.Get("Filter_Field_Resolution"),
			UiStrings.Get("Filter_Field_Metadata"),
			UiStrings.Get("Filter_Field_FaceSubjects"),
			UiStrings.Get("Filter_Field_FaceAge"),
			UiStrings.Get("Filter_Field_FaceGender"),
			UiStrings.Get("Filter_Field_FaceRace"),
			UiStrings.Get("Filter_Field_Watched"),
			UiStrings.Get("Filter_Field_LastPlayed")
		};

		private void SetupMenu()
		{
			_menuStrip = new MenuStrip { AccessibleName = UiStrings.Get("Menu_MainAccessibleName") };
			var fileMenu = new ToolStripMenuItem(UiStrings.Get("Menu_File"));
			fileMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_File_ContinueWatching"), null, async (_, __) => await ContinueWatchingAsync())
			{
				ShortcutKeys = Keys.Control | Keys.R,
			});
			fileMenu.DropDownItems.Add(new ToolStripSeparator());
			_openFileMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_File_AddFiles"), null, async (_, __) => await OpenFileAsync())
			{
				ShortcutKeys = Keys.Control | Keys.O,
			};
			_openDirMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_File_AddFolder"), null, async (_, __) => await OpenDirectoryAsync())
			{
				ShortcutKeys = Keys.Control | Keys.Shift | Keys.O,
			};
			fileMenu.DropDownItems.Add(WithIcon(_openFileMenuItem, IconType.AddFiles));
			fileMenu.DropDownItems.Add(WithIcon(_openDirMenuItem, IconType.AddFolder));
			fileMenu.DropDownItems.Add(new ToolStripSeparator());
			_loadPlaylistMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_File_OpenPlaylist"), null, async (_, __) => await LoadPlaylistAsync())
			{
				ShortcutKeys = Keys.Control | Keys.L,
			};
			_savePlaylistMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_File_SavePlaylist"), null, async (_, __) => await SavePlaylistAsync())
			{
				ShortcutKeys = Keys.Control | Keys.S,
			};
			fileMenu.DropDownItems.Add(WithIcon(_loadPlaylistMenuItem, IconType.OpenPlaylist));
			fileMenu.DropDownItems.Add(WithIcon(_savePlaylistMenuItem, IconType.SavePlaylist));
			fileMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_File_ClearPlaylist"), null, async (_, __) => await ConfirmAndClearPlaylistAsync()), IconType.Trash));
			_undoPlaylistEditMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_File_UndoPlaylistEdit"), null, async (_, __) => await UndoPlaylistEditAsync())
			{
				ShortcutKeyDisplayString = "Ctrl+Z",
				AccessibleName = UiStrings.Get("Menu_File_UndoPlaylistEditAcc"),
				Enabled = false
			};
			fileMenu.DropDownItems.Add(_undoPlaylistEditMenuItem);
			_redoPlaylistEditMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_File_RedoPlaylistEdit"), null, async (_, __) => await RedoPlaylistEditAsync())
			{
				ShortcutKeyDisplayString = "Ctrl+Y",
				AccessibleName = UiStrings.Get("Menu_File_RedoPlaylistEditAcc"),
				Enabled = false
			};
			fileMenu.DropDownItems.Add(_redoPlaylistEditMenuItem);
			fileMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_File_OpenFileLocation"), null, (_, __) => OpenPlaylistItemFileLocation()), IconType.Folder));
			fileMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_File_RelinkMovedFolder"), null, (_, __) => BeginInvoke(ShowRelinkMovedFolderDialog))
			{
				AccessibleName = UiStrings.Get("Menu_File_RelinkMovedFolderAcc")
			}, IconType.Folder));
			fileMenu.DropDownItems.Add(new ToolStripSeparator());
			fileMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_File_Exit"), null, (_, __) => Close())
			{
				ShortcutKeys = Keys.Alt | Keys.F4,
			});

			var playbackMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback"));
			playbackMenu.DropDownOpening += (_, __) => SyncChaptersMenuVisibility();
			playbackMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_PlayPause"), null, async (_, __) => await TogglePlayPauseAsync())
			{
				ShortcutKeys = Keys.Control | Keys.P,
			}, IconType.Play));
			playbackMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Stop"), null, async (_, __) => await StopPlaybackAsync())
			{
				ShortcutKeys = Keys.Control | Keys.Shift | Keys.S,
			}, IconType.Stop));
			SetupStopAfter();
			playbackMenu.DropDownItems.Add(_stopAfterMenu);
			playbackMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Next"), null, async (_, __) => await PlayNextAsync())
			{
				ShortcutKeys = Keys.Control | Keys.N,
			}, IconType.Next));
			playbackMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Previous"), null, async (_, __) => await PlayPreviousAsync())
			{
				ShortcutKeys = Keys.Control | Keys.B,
			}, IconType.Previous));
			_playNextQueueMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_PlayNextQueue"))
			{
				AccessibleName = UiStrings.Get("Menu_Playback_PlayNextQueueAcc")
			};
			_playNextQueueMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_PlayNextEmpty")) { Enabled = false });
			_playNextQueueMenu.DropDownOpening += (_, __) => PopulatePlayNextQueueMenu();
			playbackMenu.DropDownItems.Add(_playNextQueueMenu);
			playbackMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ManagePlayNextQueue"), null, (_, __) => ShowManagePlayNextQueueDialog())
			{
				ShortcutKeys = Keys.Control | Keys.Shift | Keys.Q,
				AccessibleName = UiStrings.Get("Menu_Playback_ManagePlayNextQueueAcc")
			});
			_frameStepMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_FrameStep"), null, async (_, __) => await StepFrameAsync())
			{
				ShortcutKeyDisplayString = "E",
				AccessibleName = UiStrings.Get("Menu_Playback_FrameStep")
			};
			_frameStepBackMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_FrameStepBack"), null, async (_, __) => await StepFrameBackAsync())
			{
				ShortcutKeyDisplayString = "Shift+E",
				AccessibleName = UiStrings.Get("Menu_Playback_FrameStepBack")
			};
			_saveStillFrameMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_SaveStillFrame"), null, async (_, __) => await SaveStillFrameAsync())
			{
				ShortcutKeyDisplayString = "Shift+S",
				AccessibleName = UiStrings.Get("Menu_Playback_SaveStillFrame")
			};
			_setSnapshotFolderMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_SetStillFrameFolder"), null, (_, __) => ChooseSnapshotDirectory())
			{
				AccessibleName = UiStrings.Get("Menu_Playback_SetStillFrameFolder")
			};
			_saveClipMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_SaveClip"), null, async (_, __) => await PromptSaveClipAsync())
			{
				Enabled = false,
				AccessibleName = UiStrings.Get("Menu_Playback_SaveClipAcc")
			};
			_abRepeatMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_AbRepeat"))
			{
				AccessibleName = UiStrings.Get("Menu_Playback_AbRepeat")
			};
			_abRepeatMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_MarkA"), null, (_, __) => MarkAbRepeatA())
			{
				ShortcutKeyDisplayString = "Shift+A",
				AccessibleName = UiStrings.Get("Menu_Playback_MarkA")
			});
			_abRepeatMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_MarkB"), null, (_, __) => MarkAbRepeatB())
			{
				ShortcutKeyDisplayString = "Shift+B",
				AccessibleName = UiStrings.Get("Menu_Playback_MarkB")
			});
			_abRepeatMenu.DropDownItems.Add(new ToolStripSeparator());
			_abRepeatMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ClearAbRepeat"), null, (_, __) => ClearAbRepeat())
			{
				ShortcutKeyDisplayString = "Shift+C",
				AccessibleName = UiStrings.Get("Menu_Playback_ClearAbRepeat")
			});
			_delayMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_TimingAndDelay"))
			{
				AccessibleName = UiStrings.Get("Menu_Playback_TimingAndDelayAcc")
			};
			_delayMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_SubDelayMinus"), null, (_, __) => AdjustSubtitleDelay(-1))
			{
				ShortcutKeyDisplayString = "G",
				AccessibleName = UiStrings.Get("Menu_Playback_SubDelayMinus")
			});
			_delayMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_SubDelayPlus"), null, (_, __) => AdjustSubtitleDelay(1))
			{
				ShortcutKeyDisplayString = "H",
				AccessibleName = UiStrings.Get("Menu_Playback_SubDelayPlus")
			});
			_delayMenu.DropDownItems.Add(new ToolStripSeparator());
			_delayMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_AudioDelayMinus"), null, (_, __) => AdjustAudioDelay(-1))
			{
				ShortcutKeyDisplayString = "J",
				AccessibleName = UiStrings.Get("Menu_Playback_AudioDelayMinus")
			});
			_delayMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_AudioDelayPlus"), null, (_, __) => AdjustAudioDelay(1))
			{
				ShortcutKeyDisplayString = "K",
				AccessibleName = UiStrings.Get("Menu_Playback_AudioDelayPlus")
			});
			_delayMenu.DropDownItems.Add(new ToolStripSeparator());
			_delayMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ResetDelays"), null, (_, __) => ResetDelays())
			{
				ShortcutKeyDisplayString = "Shift+D",
				AccessibleName = UiStrings.Get("Menu_Playback_ResetDelays")
			});
			_chaptersMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Chapters"))
			{
				Visible = false,
				AccessibleName = UiStrings.Get("Menu_Playback_Chapters")
			};
			_chaptersMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoChapters")) { Enabled = false });
			_chaptersMenu.DropDownOpening += (_, __) => PopulateChaptersMenu();
			_bookmarksMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Bookmarks"))
			{
				AccessibleName = UiStrings.Get("Menu_Playback_Bookmarks")
			};
			_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoBookmarks")) { Enabled = false });
			_bookmarksMenu.DropDownOpening += (_, __) => PopulateBookmarksMenu();
			_deinterlaceMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Deinterlace"))
			{
				AccessibleName = UiStrings.Get("Menu_Playback_Deinterlace")
			};
			_deinterlaceMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Common_Off")));
			_deinterlaceMenu.DropDownOpening += (_, __) => PopulateDeinterlaceMenu();
			var audioMenu = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_AudioNormalization")), IconType.AudioLevels);
			_audioNormNoneItem = new ToolStripMenuItem(UiStrings.Get("Common_None"), null, async (_, __) => await ApplyAudioNormalizationAsync(AudioNormalizationMode.None));
			_audioNormPeakItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_VolumeNormalizer"), null, async (_, __) => await ApplyAudioNormalizationAsync(AudioNormalizationMode.Peak));
			_audioNormLoudnessItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ReplayGain"), null, async (_, __) => await ApplyAudioNormalizationAsync(AudioNormalizationMode.Loudness));
			audioMenu.DropDownItems.AddRange(new ToolStripItem[] { _audioNormNoneItem, _audioNormPeakItem, _audioNormLoudnessItem });
			_subtitleTrackMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Subtitles"));
			_subtitleTrackMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoActiveMedia")) { Enabled = false });
			_subtitleTrackMenu.DropDownOpening += (_, __) => PopulateSubtitleTrackMenu(_subtitleTrackMenu);
			_findSubtitlesMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_FindSubtitles"), null, (_, __) => ShowFindSubtitlesDialog())
			{
				ShortcutKeyDisplayString = "Ctrl+Shift+L",
				AccessibleName = UiStrings.Get("Menu_Playback_FindSubtitles")
			};
			_audioTrackMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_AudioTrack"));
			_audioTrackMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoActiveMedia")) { Enabled = false });
			_audioTrackMenu.DropDownOpening += (_, __) => PopulateAudioTrackMenu(_audioTrackMenu);
			SetupSoundDevice();
			var rotationMenu = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Rotation")), IconType.Rotate);
			_rotation0Item = new ToolStripMenuItem("0°", null, async (_, __) => await ApplyRotationAsync(VideoRotation.Rotate0));
			_rotation90Item = new ToolStripMenuItem("90°", null, async (_, __) => await ApplyRotationAsync(VideoRotation.Rotate90));
			_rotation180Item = new ToolStripMenuItem("180°", null, async (_, __) => await ApplyRotationAsync(VideoRotation.Rotate180));
			_rotation270Item = new ToolStripMenuItem("270°", null, async (_, __) => await ApplyRotationAsync(VideoRotation.Rotate270));
			rotationMenu.DropDownItems.AddRange(new ToolStripItem[] { _rotation0Item, _rotation90Item, _rotation180Item, _rotation270Item });
			playbackMenu.DropDownItems.Add(new ToolStripSeparator());
			playbackMenu.DropDownItems.Add(_frameStepMenuItem);
			playbackMenu.DropDownItems.Add(_frameStepBackMenuItem);
			playbackMenu.DropDownItems.Add(_saveStillFrameMenuItem);
			playbackMenu.DropDownItems.Add(_setSnapshotFolderMenuItem);
			playbackMenu.DropDownItems.Add(_saveClipMenuItem);
			playbackMenu.DropDownItems.Add(_abRepeatMenu);
			playbackMenu.DropDownItems.Add(_delayMenu);
			playbackMenu.DropDownItems.Add(new ToolStripSeparator());
			playbackMenu.DropDownItems.Add(_chaptersMenu);
			playbackMenu.DropDownItems.Add(_bookmarksMenu);
			playbackMenu.DropDownItems.Add(_subtitleTrackMenu);
			playbackMenu.DropDownItems.Add(_findSubtitlesMenuItem);
			playbackMenu.DropDownItems.Add(_audioTrackMenu);
			playbackMenu.DropDownItems.Add(_soundDeviceMenu);
			playbackMenu.DropDownItems.Add(audioMenu);
			playbackMenu.DropDownItems.Add(rotationMenu);
			playbackMenu.DropDownItems.Add(_deinterlaceMenu);
			playbackMenu.DropDownItems.Add(new ToolStripSeparator());
			var speedMenu = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Speed")), IconType.Speed);
			foreach (var (label, rate) in new (string, float)[]
			{
				("0.25×", 0.25f), ("0.5×", 0.5f), ("0.75×", 0.75f),
				(UiStrings.Get("Common_Normal"), 1.0f), ("1.25×", 1.25f), ("1.5×", 1.5f),
				("2×", 2.0f), ("3×", 3.0f), ("4×", 4.0f)
			})
			{
				var item = new ToolStripMenuItem(label, null, (_, __) => SetPlaybackRate(rate));
				_speedMenuItems[rate] = item;
				speedMenu.DropDownItems.Add(item);
			}
			playbackMenu.DropDownItems.Add(speedMenu);
			_goToTimeMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_GoToTime"), null, async (_, __) => await PromptGoToTimeAsync())
			{
				ShortcutKeys = Keys.Control | Keys.G,
				AccessibleName = UiStrings.Get("Menu_Playback_GoToTimeAcc")
			};
			playbackMenu.DropDownItems.Add(_goToTimeMenuItem);
			_pictureAndSoundMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_PictureAndSound"), null, (_, __) => BeginInvoke(ShowPictureAndSoundDialog))
			{
				ShortcutKeys = Keys.Control | Keys.E,
				AccessibleName = UiStrings.Get("Menu_Playback_PictureAndSoundAcc")
			};
			playbackMenu.DropDownItems.Add(_pictureAndSoundMenuItem);
			_resumePlaybackMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ResumePlayback"), null, (_, __) =>
			{
				_resumePlayback = _resumePlaybackMenuItem.Checked;
				RequestSaveUserSettings();
			})
			{
				CheckOnClick = true,
				Checked = true,
				AccessibleName = UiStrings.Get("Menu_Playback_ResumePlayback")
			};
			_rememberTrackPreferencesMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_RememberTrackPreferences"), null, (_, __) =>
			{
				ToggleRememberTrackPreferences();
			})
			{
				CheckOnClick = false,
				Checked = true,
				AccessibleName = UiStrings.Get("Menu_Playback_RememberTrackPreferences")
			};
			_playOnAddMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_PlayWhenAdding"), null, (_, __) =>
			{
				_playOnAdd = _playOnAddMenuItem.Checked;
				RequestSaveUserSettings();
			})
			{
				CheckOnClick = true,
				Checked = true
			};
			playbackMenu.DropDownItems.Add(new ToolStripSeparator());
			playbackMenu.DropDownItems.Add(_resumePlaybackMenuItem);
			playbackMenu.DropDownItems.Add(_rememberTrackPreferencesMenuItem);
			playbackMenu.DropDownItems.Add(_playOnAddMenuItem);

			var viewMenu = new ToolStripMenuItem(UiStrings.Get("Menu_View"));
			var playlistViewMenu = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_View_PlaylistView")), IconType.PlaylistView);
			_playlistViewDetailsItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_Details"), null, (_, __) => SetPlaylistViewMode(PlaylistViewMode.Details));
			_playlistViewThumbnailsItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_Thumbnails"), null, (_, __) => SetPlaylistViewMode(PlaylistViewMode.Thumbnails));
			_playlistViewHiddenItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_Hidden"), null, (_, __) => SetPlaylistViewMode(PlaylistViewMode.Hidden));
			playlistViewMenu.DropDownItems.AddRange(new ToolStripItem[] { _playlistViewDetailsItem, _playlistViewThumbnailsItem, _playlistViewHiddenItem });
			_showExtendedColumnsMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_ShowAllMetadataColumns"), null, (_, __) => ToggleExtendedPlaylistColumns())
			{
				CheckOnClick = true
			};
			_sortByMenu = new ToolStripMenuItem(UiStrings.Get("Menu_View_SortBy"));
			_sortByMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_View_Placeholder")));
			_sortByMenu.DropDownOpening += (_, __) => PopulateSortBySubmenu(_sortByMenu);
			_columnsMenu = new ToolStripMenuItem(UiStrings.Get("Menu_View_Columns"));
			_columnsMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_View_Placeholder")));
			_columnsMenu.DropDownOpening += (_, __) => PopulateColumnsSubmenu(_columnsMenu);
			var displayMenu = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_View_DisplayMode")), IconType.DisplayMode);
			_displayFitItem = new ToolStripMenuItem(DescribeDisplayMode(VideoDisplayMode.FitFrame), null, (_, __) => SetDisplayMode(VideoDisplayMode.FitFrame));
			_displayStretchItem = new ToolStripMenuItem(DescribeDisplayMode(VideoDisplayMode.Stretch), null, (_, __) => SetDisplayMode(VideoDisplayMode.Stretch));
			_displayNativeItem = new ToolStripMenuItem(DescribeDisplayMode(VideoDisplayMode.Native), null, (_, __) => SetDisplayMode(VideoDisplayMode.Native));
			_displayFullscreenItem = new ToolStripMenuItem(DescribeDisplayMode(VideoDisplayMode.Fullscreen), null, (_, __) => ToggleFullscreen())
			{
				ShortcutKeys = Keys.F11
			};
			displayMenu.DropDownItems.AddRange(new ToolStripItem[] { _displayFitItem, _displayStretchItem, _displayNativeItem, _displayFullscreenItem });
			var themeMenu = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_View_Theme")), IconType.Theme);
			foreach (UITheme theme in Enum.GetValues(typeof(UITheme)))
			{
				var item = new ToolStripMenuItem(ThemeManager.DisplayName(theme), null, (_, __) => SetTheme(theme));
				_themeMenuItems[theme] = item;
				themeMenu.DropDownItems.Add(item);
			}
			_faceAnalysisEnableMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_EnableFaceDetection"), null, (_, __) => ToggleFaceAnalysisEnabled())
			{
				AccessibleName = UiStrings.Get("Menu_View_EnableFaceDetection")
			};
			_faceAnalysisShowBoxesMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_ShowFaceBoxes"), null, (_, __) => ToggleFaceAnalysisShowBoxes())
			{
				Checked = true,
				AccessibleName = UiStrings.Get("Menu_View_ShowFaceBoxes")
			};
			_faceAnalysisAgeGenderMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_EstimateAgeGender"), null, (_, __) => ToggleFaceAnalysisEstimateAgeGender())
			{
				AccessibleName = UiStrings.Get("Menu_View_EstimateAgeGender")
			};
			_faceAnalysisRaceMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_EstimateRace"), null, (_, __) => ToggleFaceAnalysisEstimateRace())
			{
				AccessibleName = UiStrings.Get("Menu_View_EstimateRaceAcc")
			};
			_faceAnalysisAutoScanMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_AutoScanFaces"), null, (_, __) => ToggleFaceAnalysisAutoScanPlaylist())
			{
				AccessibleName = UiStrings.Get("Menu_View_AutoScanFaces")
			};
			_faceAnalysisLinkAcrossVideosMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_LinkFaceSubjects"), null, (_, __) => ToggleFaceAnalysisLinkAcrossVideos())
			{
				AccessibleName = UiStrings.Get("Menu_View_LinkFaceSubjects")
			};
			viewMenu.DropDownItems.AddRange(new ToolStripItem[] { playlistViewMenu, _sortByMenu, _columnsMenu, _showExtendedColumnsMenuItem, displayMenu });
			viewMenu.DropDownItems.Add(new ToolStripSeparator());
			viewMenu.DropDownItems.Add(_faceAnalysisEnableMenuItem);
			viewMenu.DropDownItems.Add(_faceAnalysisShowBoxesMenuItem);
			viewMenu.DropDownItems.Add(_faceAnalysisAgeGenderMenuItem);
			viewMenu.DropDownItems.Add(_faceAnalysisRaceMenuItem);
			viewMenu.DropDownItems.Add(_faceAnalysisAutoScanMenuItem);
			viewMenu.DropDownItems.Add(_faceAnalysisLinkAcrossVideosMenuItem);
			viewMenu.DropDownItems.Add(new ToolStripSeparator());
			viewMenu.DropDownItems.Add(themeMenu);
			var textSizeMenu = new ToolStripMenuItem(UiStrings.Get("Menu_View_TextSize"))
			{
				AccessibleName = UiStrings.Get("Menu_View_TextSizeAcc")
			};
			foreach (int pct in UiTextScale.Presets)
			{
				int capturedPct = pct;
				string label = pct == UiTextScale.DefaultPercent
					? UiStrings.Format("Menu_View_TextSizePercentDefault", pct)
					: UiStrings.Format("Menu_View_TextSizePercent", pct);
				var item = new ToolStripMenuItem(label, null, (_, __) => SetTextSizePercent(capturedPct, save: true))
				{
					AccessibleName = UiStrings.Format("Menu_View_TextSizePercentAcc", pct)
				};
				_textSizeMenuItems[pct] = item;
				textSizeMenu.DropDownItems.Add(item);
			}
			viewMenu.DropDownItems.Add(textSizeMenu);
			_windowsMediaControlsMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_View_WindowsMediaControls"), null, (_, __) => SetShowInWindowsMediaControls(!_showInWindowsMediaControls))
			{
				Checked = _showInWindowsMediaControls
			};
			viewMenu.DropDownItems.Add(_windowsMediaControlsMenuItem);

			var toolsMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Tools"));
			_rescanMenuItem = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_RescanLastFolder"), null, async (_, __) => await RescanLastDirectoryAsync()), IconType.Refresh);
			_scanPlaylistFacesMenuItem = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_ScanFaces"), null, (_, __) => StartPlaylistFaceScan())
			{
				AccessibleName = UiStrings.Get("Menu_Tools_ScanFaces")
			}, IconType.FaceScan);
			_rescanPlaylistFacesMenuItem = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_RescanFaces"), null, (_, __) => StartPlaylistFaceScan(forceRescan: true))
			{
				AccessibleName = UiStrings.Get("Menu_Tools_RescanFaces")
			}, IconType.FaceScan);
			_manageFaceSubjectsMenuItem = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_ManageFaceSubjects"), null, (_, __) => BeginInvoke(ShowManageFaceSubjectsDialog))
			{
				AccessibleName = UiStrings.Get("Menu_Tools_ManageFaceSubjectsAcc")
			}, IconType.FaceScan);
			_clearFaceDataMenuItem = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_ClearFaceData"), null, (_, __) => BeginInvoke(() => _ = ClearAllFaceDataAsync(confirmPrompt: true)))
			{
				AccessibleName = UiStrings.Get("Menu_Tools_ClearFaceDataAcc")
			}, IconType.Broom);
			toolsMenu.DropDownItems.Add(_rescanMenuItem);
			toolsMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_WatchedFolders"), null, (_, __) => BeginInvoke(ShowWatchedFoldersDialog))
			{
				AccessibleName = UiStrings.Get("Menu_Tools_WatchedFoldersAcc")
			}, IconType.Folder));
			toolsMenu.DropDownItems.Add(_scanPlaylistFacesMenuItem);
			toolsMenu.DropDownItems.Add(_rescanPlaylistFacesMenuItem);
			toolsMenu.DropDownItems.Add(_manageFaceSubjectsMenuItem);
			toolsMenu.DropDownItems.Add(_clearFaceDataMenuItem);
			toolsMenu.DropDownItems.Add(new ToolStripSeparator());
			toolsMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_DatabaseViewer"), null, (_, __) => BeginInvoke(ShowDatabaseViewer)), IconType.Database));
			toolsMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_CleanCache"), null, async (_, __) => await CleanupCacheAsync()), IconType.Broom));
			toolsMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_CacheStatistics"), null, async (_, __) => await ShowCacheStatisticsAsync()), IconType.BarChart));
			_cancelBackgroundWorkMenuItem = WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_CancelBackgroundTask"), null, (_, __) => CancelBackgroundWork())
			{
				Enabled = false
			}, IconType.Cancel);
			toolsMenu.DropDownItems.Add(new ToolStripSeparator());
			toolsMenu.DropDownItems.Add(_cancelBackgroundWorkMenuItem);

			_menuStrip.Items.AddRange(new ToolStripItem[] { fileMenu, playbackMenu, viewMenu, toolsMenu, BuildHelpMenu() });
			SetupPlaylistFilterMenuItems();
		}

		private void SetupPlaylistFilterMenuItems()
		{
			_menuStrip.CanOverflow = true;
			var filterInLabel = new ToolStripLabel(UiStrings.Get("Common_In")) { Alignment = ToolStripItemAlignment.Right };
			var filterLabels = GetPlaylistFilterFieldLabels();
			int defaultLabelWidth = TextRenderer.MeasureText(filterLabels[0], _menuStrip.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + 32;
			int fieldDropDownWidth = Math.Max(140, defaultLabelWidth);
			foreach (var fl in filterLabels)
			{
				fieldDropDownWidth = Math.Max(fieldDropDownWidth, TextRenderer.MeasureText(fl, _menuStrip.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + 32);
			}
			int stripWidth = Math.Clamp(defaultLabelWidth, 140, 185);
			_filterFieldStrip = new ToolStripComboBox
			{
				Alignment = ToolStripItemAlignment.Right,
				DropDownStyle = ComboBoxStyle.DropDownList,
				FlatStyle = FlatStyle.Flat,
				AutoSize = false,
				Width = stripWidth,
				DropDownWidth = Math.Max(stripWidth, fieldDropDownWidth),
				AccessibleName = UiStrings.Get("Filter_FieldAccessibleName")
			};
			_filterFieldStrip.Items.AddRange(filterLabels);
			_filterFieldStrip.SelectedIndex = 0;
			_filterFieldStrip.Margin = new Padding(4, 2, 6, 2);
			_filterFieldStrip.ComboBox.AccessibleName = UiStrings.Get("Filter_FieldAccessibleName");
			_filterFieldBorder = new WindowTheming.ThemedComboBoxBorder(
				_filterFieldStrip.ComboBox,
				WindowTheming.GetInputBorderColor(_themeColors));
			_filterFieldStrip.SelectedIndexChanged += async (_, __) =>
			{
				ApplyPlaylistFilterFieldFromIndex(_filterFieldStrip.SelectedIndex);
				RequestSaveUserSettings();
				await SearchPlaylistAsync(_filterSearchStrip.Text);
			};

			_filterSearchStrip = new ToolStripTextBox
			{
				Alignment = ToolStripItemAlignment.Right,
				AutoSize = false,
				Width = 200,
				BorderStyle = BorderStyle.FixedSingle,
				Margin = new Padding(2, 2, 4, 2),
				AccessibleName = UiStrings.Get("Filter_SearchAccessibleName")
			};
			_filterSearchStrip.TextBox.AccessibleName = UiStrings.Get("Filter_SearchAccessibleName");
			_filterSearchStrip.TextBox.PlaceholderText = UiStrings.Get("Filter_SearchPlaceholder");
			_filterSearchStrip.TextChanged += async (_, __) =>
			{
				RequestSaveUserSettings();
				await SearchPlaylistAsync(_filterSearchStrip.Text);
			};

			_filterClearStrip = new ToolStripButton(UiStrings.Get("Common_Clear"))
			{
				Alignment = ToolStripItemAlignment.Right,
				DisplayStyle = ToolStripItemDisplayStyle.Text,
				AccessibleName = UiStrings.Get("Filter_ClearAccessibleName")
			};
			_filterClearStrip.Click += async (_, __) =>
			{
				_filterSearchStrip.Clear();
				await SearchPlaylistAsync(string.Empty);
			};

			_menuStrip.Items.Add(_filterClearStrip);
			_menuStrip.Items.Add(_filterSearchStrip);
			_menuStrip.Items.Add(_filterFieldStrip);
			_menuStrip.Items.Add(filterInLabel);
		}

		private void ApplyPlaylistFilterFieldFromIndex(int selectedIndex)
		{
			_playlistFilterField = selectedIndex switch
			{
				1 => PlaylistFilterField.DisplayName,
				2 => PlaylistFilterField.Title,
				3 => PlaylistFilterField.Artist,
				4 => PlaylistFilterField.Album,
				5 => PlaylistFilterField.Genre,
				6 => PlaylistFilterField.Comment,
				7 => PlaylistFilterField.Filename,
				8 => PlaylistFilterField.Directory,
				9 => PlaylistFilterField.FilePath,
				10 => PlaylistFilterField.Extension,
				11 => PlaylistFilterField.Format,
				12 => PlaylistFilterField.VideoCodec,
				13 => PlaylistFilterField.AudioCodec,
				14 => PlaylistFilterField.Resolution,
				15 => PlaylistFilterField.Metadata,
				16 => PlaylistFilterField.FaceSubjects,
				17 => PlaylistFilterField.FaceAge,
				18 => PlaylistFilterField.FaceGender,
				19 => PlaylistFilterField.FaceRace,
				20 => PlaylistFilterField.Watched,
				21 => PlaylistFilterField.LastPlayed,
				_ => PlaylistFilterField.All
			};
		}

		internal Control FfmpegNoticeBarForTests => _ffmpegNoticeBar;
		internal Label FfmpegNoticeLabelForTests => _ffmpegNoticeLabel;
		internal TextBox FilterSearchTextBoxForTests => _filterSearchStrip.TextBox;
		internal ToolStripStatusLabel StatusLabelForTests => _statusLabel;
		internal StatusStrip StatusStripForTests => _statusStrip;
		internal PlaylistListView PlaylistViewForTests => _playlistView;
		internal System.Drawing.Size VideoViewSizeForTests => _videoView?.Size ?? System.Drawing.Size.Empty;
		internal Control PlayPauseButtonForTests => _playPauseButton;
		internal TrackBar VolumeBarForTests => _volumeBar;
		internal VolumeTrackBar VolumeTrackBarForTests => _volumeBar;
		internal bool IsFullscreenForTests => _isFullscreen;
		internal bool IsMutedForTests => _isMuted;
		internal int VolumeForTests => _volumeBar.Value;
		internal void SetThemeForTests(UITheme theme) => SetTheme(theme);
		internal ThemeColors ActiveThemeColorsForTests => _themeColors;
		internal FaceOverlayForm? FaceOverlayFormForTests => _faceOverlayForm;
		internal void EnsureOverlayFormForTests() => EnsureOverlayFormCreated();
		internal void HandleUserPreferenceChangedForTests(UserPreferenceCategory category)
		{
			if (!ThemeManager.ShouldRefreshThemeOnPreferenceChange(category)) return;
			ApplyTheme();
		}

		private void SetupSplitContainer()
		{
			_splitContainer = new SplitContainer
			{
				Dock = DockStyle.Fill,
				Orientation = Orientation.Vertical
			};
			_splitContainer.Resize += (_, __) => ApplySplitContainerConstraints();
			_splitContainer.SplitterMoved += (_, __) =>
			{
				SyncFaceOverlayLayout();
				if (_uiReady && !_isFullscreen)
				{
					_hasCustomSplitterDistance = true;
					RequestSaveUserSettings();
				}
			};

			var playlistPanel = new Panel { Dock = DockStyle.Fill, AccessibleName = UiStrings.Get("Panel_PlaylistContainer") };
			_playlistLayout = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				ColumnCount = 1,
				RowCount = 2,
				Padding = Padding.Empty,
				Margin = Padding.Empty
			};
			_playlistLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
			_playlistLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));

			_progressBar = new ProgressBar { Dock = DockStyle.Fill, Height = 14, Visible = false, Margin = Padding.Empty, AccessibleName = UiStrings.Get("Control_ProgressBar") };

			_playlistView = new PlaylistListView(virtualMode: true)
			{
				Dock = DockStyle.Fill,
				Margin = Padding.Empty,
				View = View.Details,
				HeaderStyle = ColumnHeaderStyle.Clickable,
				FullRowSelect = true,
				MultiSelect = true,
				HideSelection = false,
				AllowColumnReorder = true,
				AccessibleName = UiStrings.Get("Control_Playlist"),
				EmptyText = UiStrings.Format("Playlist_EmptyText", Environment.NewLine)
			};
			ConfigurePlaylistColumns();
			_playlistView.DoubleClick += async (_, __) =>
			{
				try
				{
					await PlaySelectedAsync();
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Error, $"Double-click play error: {ex.Message}");
					SetStatus(UiStrings.Get("Status_PlaySelectedError"));
				}
			};
			_playlistView.ColumnClick += (_, e) => SortPlaylist(e.Column);
			_playlistView.ColumnReordered += OnPlaylistColumnReordered;
			_playlistView.ColumnWidthChanged += OnPlaylistColumnWidthChanged;
			_playlistView.ColumnHeaderRightClicked += OnPlaylistColumnHeaderRightClicked;
			_playlistView.VisibleItemsChanged += (_, __) => ScheduleVisibleThumbnailReload();

			_thumbnailImageList = new ImageList { ImageSize = new Size(Constants.ThumbnailWidth, Constants.ThumbnailHeight), ColorDepth = ColorDepth.Depth32Bit };
			_playlistView.LargeImageList = _thumbnailImageList;
			_playlistView.SetThumbnailImageIndexResolver(key => _thumbnailImageList.Images.IndexOfKey(key));

			_playlistLayout.Controls.Add(_playlistView, 0, 0);
			_playlistLayout.Controls.Add(_progressBar, 0, 1);
			playlistPanel.Controls.Add(_playlistLayout);
			_splitContainer.Panel1.Controls.Add(playlistPanel);

			_videoHostPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, AccessibleName = UiStrings.Get("Panel_VideoContainer") };
			_videoView = new VideoView { Dock = DockStyle.Fill, BackColor = Color.Black, AccessibleName = UiStrings.Get("Control_Video") };
			_videoView.HandleCreated += (_, __) => Volatile.Write(ref _videoViewHandle, _videoView.Handle);
			_videoView.HandleDestroyed += (_, __) => Volatile.Write(ref _videoViewHandle, IntPtr.Zero);
			_videoView.SizeChanged += (_, __) =>
			{
				if (_displayMode == VideoDisplayMode.Stretch || _pictureAdjustments.ZoomToFill) ApplyVideoScaling();
			};
			_videoHostPanel.Controls.Add(_videoView);
			_videoHostPanel.Resize += (_, __) => SyncFaceOverlayLayout();
			_videoView.Resize += (_, __) => SyncFaceOverlayLayout();
			_splitContainer.Panel2.Controls.Add(_videoHostPanel);

			ApplySplitContainerConstraints();
			if (IsHandleCreated) BeginInvoke((Action)(() => ApplySplitContainerConstraints()));
		}

		private void ApplySplitContainerConstraints(int? requestedDistance = null)
		{
			if (_splitContainer.IsDisposed)
			{
				return;
			}

			var width = _splitContainer.ClientSize.Width;
			var available = Math.Max(0, width - _splitContainer.SplitterWidth);
			if (available <= 0)
			{
				return;
			}

			const int desiredPanel1Min = 240;
			const int desiredPanel2Min = 680;

			var panel1Min = desiredPanel1Min;
			var panel2Min = desiredPanel2Min;
			if (panel1Min + panel2Min > available)
			{
				panel1Min = Math.Max(80, available / 3);
				panel2Min = Math.Max(80, available - panel1Min);
				if (panel1Min + panel2Min > available)
				{
					panel2Min = Math.Max(0, available - panel1Min);
				}
			}

			// Reset mins first to avoid transient invalid state inside WinForms ApplyPanel*MinSize.
			if (_splitContainer.Panel1MinSize != 0) _splitContainer.Panel1MinSize = 0;
			if (_splitContainer.Panel2MinSize != 0) _splitContainer.Panel2MinSize = 0;
			_splitContainer.Panel1MinSize = panel1Min;
			_splitContainer.Panel2MinSize = panel2Min;

			var min = _splitContainer.Panel1MinSize;
			var max = width - _splitContainer.Panel2MinSize;
			if (max < min)
			{
				return;
			}

			var preferred = requestedDistance is > 0
				? requestedDistance.Value
				: _hasCustomSplitterDistance
					? _splitContainer.SplitterDistance
					: (int)(width * 0.22f);
			var clamped = Math.Clamp(preferred, min, max);
			if (_splitContainer.SplitterDistance == clamped)
			{
				return;
			}

			_splitContainer.SplitterDistance = clamped;
		}

		private void SetupControlPanel()
		{
			_controlPanel = new Panel { Dock = DockStyle.Bottom, Height = 70, AccessibleName = UiStrings.Get("Panel_PlaybackControls") };
			var layout = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				ColumnCount = 11,
				RowCount = 1
			};
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));

			_toolTip = new ToolTip { AutoPopDelay = 8000 };
			_seekDragToolTip = new ToolTip { AutoPopDelay = 60000, ShowAlways = true };
			_volumeDragToolTip = new ToolTip { AutoPopDelay = 60000, ShowAlways = true };

			_prevButton = CreateIconButton(IconType.Previous, async (_, __) => await PlayPreviousAsync(), UiStrings.Get("Transport_Previous"), UiStrings.Get("Transport_Tooltip_Previous"));
			_playPauseButton = CreateIconButton(IconType.Play, async (_, __) => await TogglePlayPauseAsync(), UiStrings.Get("Transport_Play"), UiStrings.Get("Transport_Tooltip_Play"), primary: true);
			_stopButton = CreateIconButton(IconType.Stop, async (_, __) => await StopPlaybackAsync(), UiStrings.Get("Transport_Stop"), UiStrings.Get("Transport_Tooltip_Stop"));
			_nextButton = CreateIconButton(IconType.Next, async (_, __) => await PlayNextAsync(), UiStrings.Get("Transport_Next"), UiStrings.Get("Transport_Tooltip_Next"));
			_shuffleButton = CreateIconButton(IconType.Shuffle, (_, __) => CycleShuffleMode(), UiStrings.Get("Transport_Shuffle"), UiStrings.Get("Transport_ShuffleOff"));
			_loopButton = CreateIconButton(IconType.Repeat, (_, __) => CycleLoopMode(), UiStrings.Get("Transport_Repeat"), UiStrings.Get("Transport_RepeatOff"));
			_muteButton = CreateIconButton(IconType.VolumeHigh, (_, __) => ToggleMute(), UiStrings.Get("Transport_Mute"), UiStrings.Get("Transport_Tooltip_Mute"));
			_muteButton.MouseUp += MuteButton_MouseUp;
			_muteButton.KeyUp += (_, e) => { if (IsContextMenuKey(e)) ShowMuteContextMenu(_muteButton, new Point(0, _muteButton.Height)); };
			_shuffleButton.MouseUp += ShuffleButton_MouseUp;
			_shuffleButton.KeyUp += (_, e) => { if (IsContextMenuKey(e)) ShowShuffleContextMenu(_shuffleButton, new Point(0, _shuffleButton.Height)); };
			_loopButton.MouseUp += LoopButton_MouseUp;
			_loopButton.KeyUp += (_, e) => { if (IsContextMenuKey(e)) ShowLoopContextMenu(_loopButton, new Point(0, _loopButton.Height)); };

			_seekBar = new SeekTrackBar
			{
				Minimum = 0,
				Maximum = Constants.SeekBarMaxValue,
				TickStyle = TickStyle.None,
				Dock = DockStyle.Fill,
				MinimumSize = new Size(120, 0),
				AccessibleName = UiStrings.Get("Control_Seek")
			};
			_seekBar.MouseDown += SeekBar_MouseDown;
			_seekBar.MouseUp += SeekBar_MouseUp;
			_seekBar.MouseMove += SeekBar_MouseMove;
			_seekBar.MouseLeave += SeekBar_MouseLeave;
			_seekBar.LostFocus += SeekBar_LostFocus;
			_seekBar.Scroll += SeekBar_Scroll;
			_seekBar.ValueChanged += SeekBar_ValueChanged;
			_seekHoverDwellTimer = new System.Windows.Forms.Timer { Interval = Constants.SeekPreviewHoverDwellMs };
			_seekHoverDwellTimer.Tick += SeekHoverDwellTimer_Tick;
			Deactivate += (_, __) => HideSeekPreview();
			Move += (_, __) => HideSeekPreview();
			Resize += (_, __) => HideSeekPreview();

			_timeLabel = new Label
			{
				Text = "00:00",
				Dock = DockStyle.Fill,
				TextAlign = ContentAlignment.MiddleCenter,
				AccessibleName = UiStrings.Get("Control_ElapsedTime")
			};
			_durationLabel = new Label
			{
				Text = "00:00",
				Dock = DockStyle.Fill,
				TextAlign = ContentAlignment.MiddleCenter,
				AccessibleName = UiStrings.Get("Control_TotalDuration")
			};

			_volumeBar = new VolumeTrackBar
			{
				Minimum = 0,
				Maximum = 100,
				Value = Constants.DefaultVolumePercent,
				TickStyle = TickStyle.None,
				Dock = DockStyle.Fill,
				AccessibleName = UiStrings.Get("Control_Volume")
			};
			_volumeBar.SetAccessibleVolumeState(_volumeBar.Value, _isMuted);
			_volumeBar.ValueChanged += VolumeBar_ValueChanged;
			_volumeBar.MouseClick += (_, e) => VolumeBar_MouseClick(e);
			_volumeBar.MouseDown += VolumeBar_MouseDown;
			_volumeBar.MouseMove += VolumeBar_MouseMove;
			_volumeBar.MouseUp += VolumeBar_MouseUp;
			_volumeBar.Scroll += VolumeBar_Scroll;
			if (_playbackBackend != null)
			{
				_playbackBackend.Volume = _volumeBar.Value;
			}

			_prevButton.TabIndex = 0;
			_playPauseButton.TabIndex = 1;
			_stopButton.TabIndex = 2;
			_nextButton.TabIndex = 3;
			_seekBar.TabIndex = 4;
			_volumeBar.TabIndex = 5;
			_muteButton.TabIndex = 6;
			_shuffleButton.TabIndex = 7;
			_loopButton.TabIndex = 8;

			layout.Controls.Add(_prevButton, 0, 0);
			layout.Controls.Add(_playPauseButton, 1, 0);
			layout.Controls.Add(_stopButton, 2, 0);
			layout.Controls.Add(_nextButton, 3, 0);
			layout.Controls.Add(_timeLabel, 4, 0);
			layout.Controls.Add(_seekBar, 5, 0);
			layout.Controls.Add(_durationLabel, 6, 0);
			layout.Controls.Add(_volumeBar, 7, 0);
			layout.Controls.Add(_muteButton, 8, 0);
			layout.Controls.Add(_shuffleButton, 9, 0);
			layout.Controls.Add(_loopButton, 10, 0);

			_controlPanel.Controls.Add(layout);
			_splitContainer.Panel2.Controls.Add(_controlPanel);

			_uiTimer = new System.Windows.Forms.Timer { Interval = Constants.UIUpdateIntervalMs };
			_uiTimer.Tick += (_, __) => UpdatePlaybackUi();
		}

		private void SetupStatusStrip()
		{
			_ffmpegNoticeBar = new Panel
			{
				Dock = DockStyle.Top,
				Height = 32,
				Padding = new Padding(8, 3, 8, 3),
				Visible = false,
				AccessibleName = UiStrings.Get("FfmpegNotice_AccessibleName")
			};
			_ffmpegNoticeDismissButton = new Button
			{
				Dock = DockStyle.Right,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(76, 0),
				Padding = new Padding(8, 0, 8, 0),
				Text = UiStrings.Get("FfmpegNotice_Dismiss"),
				FlatStyle = FlatStyle.Flat,
				AccessibleName = UiStrings.Get("FfmpegNotice_DismissAcc")
			};
			_ffmpegNoticeDismissButton.Click += (_, __) => DismissFfmpegMissingNotice();
			KeepArrowKeys(_ffmpegNoticeDismissButton);
			_ffmpegNoticeLabel = new Label
			{
				Dock = DockStyle.Fill,
				TextAlign = ContentAlignment.MiddleLeft,
				AutoEllipsis = true,
				Text = UiStrings.Get("FfmpegNotice_Text"),
				AccessibleName = UiStrings.Get("FfmpegNotice_DetailsAcc")
			};
			_ffmpegNoticeBar.Controls.Add(_ffmpegNoticeLabel);
			_ffmpegNoticeBar.Controls.Add(_ffmpegNoticeDismissButton);

			_faceAnalysisSummaryBar = new Panel
			{
				Dock = DockStyle.Bottom,
				Height = 26,
				Visible = false
			};
			_faceAnalysisSummaryLabel = new Label
			{
				Dock = DockStyle.Fill,
				TextAlign = ContentAlignment.MiddleLeft,
				Padding = new Padding(8, 4, 8, 4),
				AutoEllipsis = true,
				Text = UiStrings.Get("FaceSummary_NoFaces"),
				AccessibleName = UiStrings.Get("FaceSummary_AccessibleName")
			};
			_faceAnalysisSummaryBar.Controls.Add(_faceAnalysisSummaryLabel);

			_statusStrip = new StatusStrip { AccessibleName = UiStrings.Get("Control_StatusStrip") };
			// Leave AccessibleName unset on ToolStripStatusLabel so UIA Name exposes the live Text
			// to screen readers (setting AccessibleName to a static string masks Text in WinForms).
			_statusLabel = new ToolStripStatusLabel(UiStrings.Get("Common_Ready"))
			{
				AccessibleDescription = UiStrings.Get("Common_Status"),
				Spring = true,
				TextAlign = ContentAlignment.MiddleLeft
			};
			_playbackToolsStatusLabel = new ToolStripStatusLabel(string.Empty)
			{
				AccessibleDescription = UiStrings.Get("Control_PlaybackToolsStatusDesc"),
				Visible = false
			};
			_statusStrip.Items.Add(_statusLabel);
			_statusStrip.Items.Add(_playbackToolsStatusLabel);
		}

		private void OnFfmpegMissing() =>
			UiHelpers.SafeInvoke(this, ShowFfmpegMissingNotice, "FfmpegMissingNotice");

		internal void ShowFfmpegMissingNotice()
		{
			if (_ffmpegNoticeDismissed || _ffmpegNoticeBar == null || _ffmpegNoticeBar.IsDisposed) return;
			_ffmpegNoticeBar.Visible = true;
		}

		internal void DismissFfmpegMissingNotice()
		{
			_ffmpegNoticeDismissed = true;
			if (_ffmpegNoticeBar != null && !_ffmpegNoticeBar.IsDisposed)
			{
				_ffmpegNoticeBar.Visible = false;
			}
		}

		internal bool IsFfmpegNoticeVisible => _ffmpegNoticeBar is { IsDisposed: false, Visible: true };

		private void SetScanProgressVisible(bool visible)
		{
			_progressBar.Visible = visible;
			_playlistLayout.RowStyles[1] = new RowStyle(SizeType.Absolute, visible ? 14f : 0f);
			if (!visible)
			{
				_progressBar.Value = 0;
			}
		}

	private void SetupContextMenus()
	{
		// Context menu for playlist
		_playlistContextMenuStrip = new ContextMenuStrip();
		_playlistContextMenuStrip.Items.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Context_Play"), null, async (_, __) => await PlaySelectedAsync()), IconType.Play));
		_playlistContextMenuStrip.Items.Add(new ToolStripMenuItem(UiStrings.Get("Context_PlayNext"), null, (_, __) => QueueSelectedToPlayNext())
		{
			ShortcutKeyDisplayString = "Q",
			AccessibleName = UiStrings.Get("Context_PlayNextAcc")
		});
		_playlistContextMenuStrip.Items.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Context_RemoveFromPlaylist"), null, async (_, __) => await RemoveSelectedFromPlaylistAsync()), IconType.RemoveFromList));
		_playlistContextMenuStrip.Items.Add(new ToolStripSeparator());
		_playlistContextMenuStrip.Items.Add(new ToolStripMenuItem(UiStrings.Get("Context_MarkSeen"), null, async (_, __) => await MarkSelectedAsync(isSeen: true)));
		_playlistContextMenuStrip.Items.Add(new ToolStripMenuItem(UiStrings.Get("Context_MarkNew"), null, async (_, __) => await MarkSelectedAsync(isSeen: false)));
		_playlistContextMenuStrip.Items.Add(new ToolStripSeparator());
		_playlistContextMenuStrip.Items.Add(new ToolStripMenuItem(UiStrings.Get("Context_MoveUp"), null, async (_, __) => await MoveSelectedAsync(-1)) { ShortcutKeyDisplayString = "Alt+Up" });
		_playlistContextMenuStrip.Items.Add(new ToolStripMenuItem(UiStrings.Get("Context_MoveDown"), null, async (_, __) => await MoveSelectedAsync(1)) { ShortcutKeyDisplayString = "Alt+Down" });
		_playlistContextMenuStrip.Items.Add(new ToolStripSeparator());
		_playlistContextMenuStrip.Items.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_File_ClearPlaylist"), null, async (_, __) => await ConfirmAndClearPlaylistAsync()), IconType.Trash));
		_undoPlaylistContextMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_File_UndoPlaylistEdit"), null, async (_, __) => await UndoPlaylistEditAsync())
		{
			ShortcutKeyDisplayString = "Ctrl+Z",
			AccessibleName = UiStrings.Get("Menu_File_UndoPlaylistEditAcc"),
			Enabled = false
		};
		_playlistContextMenuStrip.Items.Add(_undoPlaylistContextMenuItem);
		_redoPlaylistContextMenuItem = new ToolStripMenuItem(UiStrings.Get("Menu_File_RedoPlaylistEdit"), null, async (_, __) => await RedoPlaylistEditAsync())
		{
			ShortcutKeyDisplayString = "Ctrl+Y",
			AccessibleName = UiStrings.Get("Menu_File_RedoPlaylistEditAcc"),
			Enabled = false
		};
		_playlistContextMenuStrip.Items.Add(_redoPlaylistContextMenuItem);
		_playlistContextMenuStrip.Items.Add(new ToolStripSeparator());
			_playlistContextMenuStrip.Items.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Tools_ScanFaces"), null, (_, __) => StartPlaylistFaceScan()), IconType.FaceScan));
			_playlistContextMenuStrip.Items.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_File_OpenFileLocation"), null, (_, __) => OpenPlaylistItemFileLocation()), IconType.Folder));
			BuildPlaylistColumnsContextMenu(_playlistContextMenuStrip);
		
		// Attach context menu to playlist view
		if (_playlistView != null)
		{
			_playlistView.ContextMenuStrip = _playlistContextMenuStrip;
		}
	}

	private async Task ConfirmAndClearPlaylistAsync()
	{
		if (MessageBox.Show(
			this,
			UiStrings.Get("Dialog_ClearPlaylistPrompt"),
			UiStrings.Get("Dialog_ClearPlaylistTitle"),
			MessageBoxButtons.YesNo,
			MessageBoxIcon.Question) == DialogResult.Yes)
		{
			await ClearPlaylistAsync();
		}
	}

	private void OpenPlaylistItemFileLocation()
	{
		if (_playlistView.SelectedItems.Count == 0)
		{
			MessageBox.Show(UiStrings.Get("Dialog_SelectVideoFirst"), UiStrings.Get("Dialog_NoSelectionTitle"), MessageBoxButtons.OK, MessageBoxIcon.Information);
			return;
		}

		try
		{
			var selectedItem = _playlistView.SelectedItems[0];
				if (selectedItem?.Tag is not VideoFileInfo videoFile) return;

			if (videoFile != null && File.Exists(videoFile.FilePath))
			{
				// Open Windows Explorer and select the file
				System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
				{
					FileName = "explorer.exe",
					Arguments = $"/select,\"{videoFile.FilePath}\"",
					UseShellExecute = true
				});
			}
			else
			{
				MessageBox.Show(UiStrings.Get("Dialog_FileNotFound"), UiStrings.Get("Common_Error"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}
		catch (Exception ex)
		{
			Logger.Log(Logger.Level.Error, $"Open file location failed: {ex.Message}");
			MessageBox.Show(UiStrings.Get("Dialog_OpenFileLocError"), UiStrings.Get("Common_Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
		}
	}

	private void SetupEventHandlers()
	{
		AllowDrop = true;
		DragEnter += MainForm_DragEnter;
		DragDrop += async (_, e) => await MainForm_DragDropAsync(e);
		SetupRowDragging();
	}

		private TransportButton CreateIconButton(IconType icon, EventHandler handler, string accessibleName, string toolTip, bool primary = false)
		{
			var btn = new TransportButton
			{
				Width = 48,
				Height = 36,
				IsPrimary = primary,
				AllowDrop = false,
				AccessibleName = accessibleName,
				AccessibleRole = AccessibleRole.PushButton
			};
			btn.ApplyTheme(_themeColors);
			btn.Click += handler;
			KeepArrowKeys(btn);
			_toolTip.SetToolTip(btn, toolTip);
			ApplyButtonIcon(btn, icon);
			return btn;
		}

		/// <summary>Otherwise the arrow keys would look for the next control instead of seeking and changing the volume.</summary>
		private static void KeepArrowKeys(Control control) =>
			control.PreviewKeyDown += (_, e) => e.IsInputKey |= e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down;

		private IEnumerable<TransportButton> TransportButtons =>
			new[] { _prevButton, _playPauseButton, _stopButton, _nextButton, _muteButton, _shuffleButton, _loopButton };

		/// <summary>Renders <paramref name="icon"/> at the button's size: on the accent circle for the primary
		/// button, otherwise in <paramref name="colorOverride"/> or the theme's button color.</summary>
		private void ApplyButtonIcon(TransportButton button, IconType icon, Color? colorOverride = null)
		{
			var primaryGlyph = _themeColors.IsHighContrast
				? _themeColors.HighlightText
				: ThemeManager.ReadableOn(_themeColors.Accent);
			var color = colorOverride ?? (button.IsPrimary ? primaryGlyph : _themeColors.ButtonForeground);
			button.Image = IconRenderer.GetIcon(icon, button.IconPixelSize, color);
		}

		private void RefreshTransportButtonIcons()
		{
			ApplyButtonIcon(_playPauseButton, _currentPlayIcon);
			ApplyButtonIcon(_stopButton, IconType.Stop);
			ApplyButtonIcon(_nextButton, IconType.Next);
			ApplyButtonIcon(_prevButton, IconType.Previous);
			UpdateShuffleButtonImage();
			SyncLoopButtonImage();
			SyncMuteButtonImage();
		}

		/// <summary>Records the player state on the UI thread. LibVLC callbacks post here first via
		/// <see cref="PostPlayerStateFromCallback"/> so LibVLC is never re-entered on a callback thread.</summary>
		internal void UpdatePlayerState(PlayerState state)
		{
			if (InvokeRequired)
			{
				UiHelpers.SafeInvoke(this, () => UpdatePlayerState(state), "UpdatePlayerState");
				return;
			}
			if (_isStoppingMedia) return;

			state = TransportButtonState.ReconcileIncomingState(state, _playbackBackend?.IsPlaying == true);

			lock (_stateLock)
			{
				_playerState = state;
			}

			SyncPlaybackUiTimer();
			if (state == PlayerState.Playing) NotePointerRestStart();
			else if (state is PlayerState.Paused or PlayerState.Stopped or PlayerState.Error) ShowPointer();
			SyncPlayPauseButtonIcon();
			UpdatePlaybackUi();
		}

		private void OnDiskDatabaseQuarantined(string message) =>
			UiHelpers.SafeInvoke(this, () => SetStatus(message), "DiskDbQuarantined");

		private void SyncPlaybackUiTimer()
		{
			if (_uiTimer == null || _isClosing) return;
			if (_isStoppingMedia)
			{
				if (_uiTimer.Enabled) _uiTimer.Stop();
				return;
			}

			PlayerState state;
			lock (_stateLock) { state = _playerState; }

			if (TransportButtonState.ShouldRunPlaybackUiTimer(state, _playbackBackend?.IsPlaying == true))
			{
				if (!_uiTimer.Enabled) _uiTimer.Start();
			}
			else if (_uiTimer.Enabled)
			{
				_uiTimer.Stop();
			}
		}

		private void UpdateDpiScale()
		{
			_scaleFactor = DeviceDpi / 96.0f;
		}

		private void StoreOriginalBounds()
		{
			_originalBounds.Clear();
			_originalFontSizes.Clear();
			StoreOriginalBoundsRecursive(this);
		}

		private void StoreOriginalBoundsRecursive(Control control)
		{
			foreach (Control child in control.Controls)
			{
				if (ShouldTrackBoundsForScaling(child) && !_originalBounds.ContainsKey(child))
				{
					_originalBounds[child] = child.Bounds;
					_originalFontSizes[child] = child.Font.Size;
				}
				if (child.HasChildren)
				{
					StoreOriginalBoundsRecursive(child);
				}
			}
		}

		private static bool ShouldTrackBoundsForScaling(Control control)
		{
			if (control.Dock != DockStyle.None)
			{
				return false;
			}

			for (Control? parent = control.Parent; parent != null; parent = parent.Parent)
			{
				if (parent is TableLayoutPanel or SplitContainer or ListView)
				{
					return false;
				}
			}

			return true;
		}

		private void ScaleControls()
		{
			foreach (var pair in _originalBounds)
			{
				var control = pair.Key;
				var original = pair.Value;
				if (control.IsDisposed || !ShouldTrackBoundsForScaling(control)) continue;
				var newBounds = new Rectangle(
					(int)(original.X * _scaleFactor),
					(int)(original.Y * _scaleFactor),
					(int)(original.Width * _scaleFactor),
					(int)(original.Height * _scaleFactor));
				if (control.Bounds != newBounds)
				{
					control.Bounds = newBounds;
				}
				if (_originalFontSizes.TryGetValue(control, out var originalSize))
				{
					var targetSize = Math.Max(6, originalSize * _scaleFactor);
					if (Math.Abs(control.Font.Size - targetSize) > 0.01f)
					{
						var nextFont = new Font(control.Font.FontFamily, targetSize, control.Font.Style);
						control.Font = nextFont;
						if (_scaledFonts.TryGetValue(control, out var previousFont))
						{
							previousFont.Dispose();
						}
						_scaledFonts[control] = nextFont;
					}
				}
			}

			RefreshTransportButtonIcons();
		}

		private void ApplyTheme()
		{
			IconRenderer.ClearCache();
			_themeColors = ThemeManager.GetEffectiveThemeColors(_currentTheme);
			if (_themeColors.IsHighContrast && _lastAppliedHighContrast != true)
			{
				Logger.Log(Logger.Level.Info, "High Contrast theme active (SystemColors)");
			}
			else if (!_themeColors.IsHighContrast && _lastAppliedHighContrast == true)
			{
				Logger.Log(Logger.Level.Info, "High Contrast theme deactivated; restored custom theme");
			}
			_lastAppliedHighContrast = _themeColors.IsHighContrast;

			ToolStripManager.Renderer = new ThemedToolStripRenderer(_themeColors);
			WindowTheming.ApplyTitleBar(this, _themeColors);
			BackColor = _themeColors.Background;
			ForeColor = _themeColors.Foreground;
			_menuStrip.BackColor = _themeColors.MenuBackground;
			_menuStrip.ForeColor = _themeColors.Foreground;
			ApplyMenuStripFilterTheme();
			_controlPanel.BackColor = _themeColors.ControlBackground;
			_playlistView.ApplyTheme(_themeColors);
			if (!_playlistView.VirtualMode)
			{
				foreach (ListViewItem listItem in _playlistView.Items)
				{
					listItem.BackColor = _playlistView.BackColor;
					listItem.ForeColor = _playlistView.ForeColor;
				}
			}
			RefreshDefaultThumbnail();
			HighlightCurrentPlayingItem();
			_videoView.BackColor = _themeColors.VideoBackground;
			_videoHostPanel.BackColor = _themeColors.VideoBackground;
			_faceAnalysisSummaryBar.BackColor = _themeColors.ControlBackground;
			_faceAnalysisSummaryLabel.ForeColor = _themeColors.Foreground;
			_faceAnalysisSummaryLabel.BackColor = _themeColors.ControlBackground;
			if (_themeColors.IsHighContrast)
			{
				_ffmpegNoticeBar.BackColor = _themeColors.Highlight;
				_ffmpegNoticeLabel.BackColor = _themeColors.Highlight;
				_ffmpegNoticeLabel.ForeColor = _themeColors.HighlightText;
				_ffmpegNoticeDismissButton.BackColor = _themeColors.ControlBackground;
				_ffmpegNoticeDismissButton.ForeColor = _themeColors.ButtonForeground;
				_ffmpegNoticeDismissButton.FlatAppearance.BorderColor = _themeColors.Border;
			}
			else
			{
				var noticeBack = ThemeManager.Blend(_themeColors.ControlBackground, _themeColors.Accent, 0.14f);
				var noticeFore = ThemeManager.EnsureContrast(_themeColors.Foreground, noticeBack, 4.5);
				_ffmpegNoticeBar.BackColor = noticeBack;
				_ffmpegNoticeLabel.BackColor = noticeBack;
				_ffmpegNoticeLabel.ForeColor = noticeFore;
				_ffmpegNoticeDismissButton.BackColor = _themeColors.ControlBackground;
				_ffmpegNoticeDismissButton.ForeColor = ThemeManager.EnsureContrast(_themeColors.Foreground, _themeColors.ControlBackground, 4.5);
				_ffmpegNoticeDismissButton.FlatAppearance.BorderColor = ThemeManager.EnsureContrast(_themeColors.Accent, _themeColors.ControlBackground, 3.0);
			}
			_statusStrip.BackColor = _themeColors.MenuBackground;
			_statusLabel.ForeColor = _themeColors.Foreground;
			_playbackToolsStatusLabel.ForeColor = _themeColors.Foreground;
			_progressBar.ForeColor = _themeColors.ProgressBar;
			_seekBar.ApplyTheme(_themeColors);
			_seekPreviewForm?.ApplyTheme(_themeColors);
			WindowTheming.ApplyTrackBar(_volumeBar, _themeColors);
			_timeLabel.ForeColor = _themeColors.Foreground;
			_durationLabel.ForeColor = _themeColors.Foreground;
			foreach (var button in TransportButtons)
			{
				button.BackColor = _themeColors.ControlBackground;
				button.ForeColor = _themeColors.ButtonForeground;
				button.ApplyTheme(_themeColors);
			}
			RefreshTransportButtonIcons();
			ApplyMenuIcons();
			SyncPlayPauseButtonIcon();
			UpdatePlaybackUi();
			if (_faceOverlayForm is { IsDisposed: false } overlay)
			{
				overlay.ApplyTheme(_themeColors);
			}
			foreach (var owned in OwnedForms)
			{
				if (!owned.IsDisposed && owned is IThemeAwareForm aware)
				{
					aware.ApplyTheme(_themeColors);
				}
			}
		}

		private void ApplyMenuStripFilterTheme()
		{
			_filterFieldStrip.BackColor = _themeColors.InputBackground;
			_filterFieldStrip.ForeColor = _themeColors.Foreground;
			_filterFieldStrip.ComboBox.BackColor = _themeColors.InputBackground;
			_filterFieldStrip.ComboBox.ForeColor = _themeColors.Foreground;
			_filterFieldBorder?.SetBorderColor(WindowTheming.GetInputBorderColor(_themeColors));
			_filterSearchStrip.BackColor = _themeColors.InputBackground;
			_filterSearchStrip.ForeColor = _themeColors.Foreground;
			_filterSearchStrip.TextBox.BackColor = _themeColors.InputBackground;
			_filterSearchStrip.TextBox.ForeColor = _themeColors.Foreground;
			_filterClearStrip.BackColor = _themeColors.MenuBackground;
			_filterClearStrip.ForeColor = _themeColors.Foreground;
		}

		// Column widths are saved as they are at 100% text size and 96 DPI.
		private int ColumnWidthToDevice(int logicalWidth) =>
			LogicalToDeviceUnits(logicalWidth * _textSizePercent / 100);

		private int ColumnWidthFromDevice(int devicePixels) =>
			(int)Math.Round(devicePixels * 96.0 / Math.Max(96, DeviceDpi) * 100 / _textSizePercent);

		private void ConfigurePlaylistColumns()
		{
			_isConfiguringPlaylistColumns = true;
			try
			{
				_playlistView.Columns.Clear();
				foreach (var spec in _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns))
				{
					_playlistView.Columns.Add(spec.Header, ColumnWidthToDevice(_columnLayout.GetColumnWidth(spec)));
				}
				_playlistView.InvalidateVirtualCache();
				UpdateSortIndicator();
			}
			finally
			{
				_isConfiguringPlaylistColumns = false;
			}
		}

		private void OnPlaylistColumnWidthChanged(object? sender, ColumnWidthChangedEventArgs e)
		{
			if (_isConfiguringPlaylistColumns || !_uiReady) return;
			if (e.ColumnIndex < 0 || e.ColumnIndex >= _playlistView.Columns.Count) return;
			var visibleSpecs = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns);
			if (e.ColumnIndex >= visibleSpecs.Count) return;

			var logicalWidth = ColumnWidthFromDevice(_playlistView.Columns[e.ColumnIndex].Width);
			if (_columnLayout.SetColumnWidth(visibleSpecs[e.ColumnIndex].Key, logicalWidth))
			{
				RequestSaveUserSettings();
			}
		}

		private void SyncPlaylistColumnWidthsFromView()
		{
			if (_isConfiguringPlaylistColumns || _playlistView == null || _playlistView.IsDisposed || _playlistView.View != View.Details)
			{
				return;
			}
			var visibleSpecs = _columnLayout.GetVisibleSpecs(_showExtendedPlaylistColumns);
			if (_playlistView.Columns.Count != visibleSpecs.Count) return;

			for (int i = 0; i < visibleSpecs.Count; i++)
			{
				var expectedDeviceWidth = ColumnWidthToDevice(_columnLayout.GetColumnWidth(visibleSpecs[i]));
				var actualDeviceWidth = _playlistView.Columns[i].Width;
				if (actualDeviceWidth != expectedDeviceWidth)
				{
					_columnLayout.SetColumnWidth(visibleSpecs[i].Key, ColumnWidthFromDevice(actualDeviceWidth));
				}
			}
		}

		internal void SimulateColumnWidthChangedForTests(int columnIndex) =>
			OnPlaylistColumnWidthChanged(_playlistView, new ColumnWidthChangedEventArgs(columnIndex));

		internal bool SimulateProcessCmdKeyForTests(Keys keyData, Message msg = default) => ProcessCmdKey(ref msg, keyData);

		private bool _keyCameWithAlt;

		protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
		{
			// When a program sends Alt and a letter at once, Alt can be up again by now, and keyData is without it.
			const int WmSysKeyDown = 0x0104;
			const long AltIsDown = 1L << 29;
			_keyCameWithAlt = msg.Msg == WmSysKeyDown && (msg.LParam.ToInt64() & AltIsDown) != 0;
			if (TabIntoFullscreenBar(keyData)) return true;
			if (MoveRowsWithKey(keyData))
			{
				// Windows has to see the key too. Otherwise it opens the menu bar when Alt goes up.
				DefWndProc(ref msg);
				return true;
			}
			if (IsReady && !UiInputFocus.ShouldDeferToFocusedEditor(ActiveControl))
			{
				if (keyData == (Keys.Control | Keys.Shift | Keys.Left))
				{
					MoveActivePlaylistColumn(-1);
					return true;
				}
				if (keyData == (Keys.Control | Keys.Shift | Keys.Right))
				{
					MoveActivePlaylistColumn(1);
					return true;
				}
			}
			return base.ProcessCmdKey(ref msg, keyData);
		}

		private void OnPlaylistColumnReordered(object? sender, ColumnReorderedEventArgs e)
		{
			if (e.OldDisplayIndex < 0 || e.NewDisplayIndex < 0 || e.OldDisplayIndex == e.NewDisplayIndex) return;
			// The layout model owns column order. Cancel the native header move and rebuild the columns from
			// the model, so column indices, display order, and row data can never drift apart.
			e.Cancel = true;
			var movedSpecIdx = _columnLayout.SpecIndexFromDisplay(e.OldDisplayIndex, _showExtendedPlaylistColumns);
			var specs = PlaylistColumns.GetSpecs(_showExtendedPlaylistColumns);
			if (movedSpecIdx >= 0 && movedSpecIdx < specs.Count)
			{
				_activeReorderColumnKey = specs[movedSpecIdx].Key;
			}
			_columnLayout.MoveDisplayIndex(e.OldDisplayIndex, e.NewDisplayIndex, _showExtendedPlaylistColumns);
			BeginInvoke(() =>
			{
				ConfigurePlaylistColumns();
				_ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true);
			});
			RequestSaveUserSettings();
		}

		private void ToggleExtendedPlaylistColumns()
		{
			_showExtendedPlaylistColumns = _showExtendedColumnsMenuItem.Checked;
			_columnLayout.Reset(_showExtendedPlaylistColumns, preserveWidths: true);
			ConfigurePlaylistColumns();
			_ = RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true);
			RequestSaveUserSettings();
		}

		private void SyncMenuCheckedStates()
		{
			foreach (var pair in _themeMenuItems)
				pair.Value.Checked = pair.Key == _currentTheme;
			foreach (var pair in _textSizeMenuItems)
				pair.Value.Checked = pair.Key == _textSizePercent;
			_playlistViewDetailsItem.Checked = _playlistViewMode == PlaylistViewMode.Details;
			_playlistViewThumbnailsItem.Checked = _playlistViewMode == PlaylistViewMode.Thumbnails;
			_playlistViewHiddenItem.Checked = _playlistViewMode == PlaylistViewMode.Hidden;
			_showExtendedColumnsMenuItem.Checked = _showExtendedPlaylistColumns;
			_displayFitItem.Checked = _displayMode == VideoDisplayMode.FitFrame;
			_displayStretchItem.Checked = _displayMode == VideoDisplayMode.Stretch;
			_displayNativeItem.Checked = _displayMode == VideoDisplayMode.Native;
			_displayFullscreenItem.Checked = _isFullscreen;
			_audioNormNoneItem.Checked = _audioNormalization == AudioNormalizationMode.None;
			_audioNormPeakItem.Checked = _audioNormalization == AudioNormalizationMode.Peak;
			_audioNormLoudnessItem.Checked = _audioNormalization == AudioNormalizationMode.Loudness;
			_rotation0Item.Checked = _videoRotation == VideoRotation.Rotate0;
			_rotation90Item.Checked = _videoRotation == VideoRotation.Rotate90;
			_rotation180Item.Checked = _videoRotation == VideoRotation.Rotate180;
			_rotation270Item.Checked = _videoRotation == VideoRotation.Rotate270;
			_resumePlaybackMenuItem.Checked = _resumePlayback;
			_rememberTrackPreferencesMenuItem.Checked = _rememberTrackPreferences;
			_playOnAddMenuItem.Checked = _playOnAdd;
			SyncChaptersMenuVisibility();
		}

		private void SetTheme(UITheme theme)
		{
			_currentTheme = theme;
			ApplyTheme();
			SyncMenuCheckedStates();
			RequestSaveUserSettings();
			if (_themeColors.IsHighContrast)
			{
				SetStatus(UiStrings.Get("Status_HighContrastActive"));
			}
		}

		internal int TextSizePercentForTests => _textSizePercent;
		internal void SetTextSizePercentForTests(int percent) => SetTextSizePercent(percent, save: true);

		private void SetTextSizePercent(int percent, bool save = true)
		{
			int clamped = UiTextScale.ClampPercent(percent);
			// When settings are being loaded, the caller lays out the columns with the loaded widths.
			if (save) SyncPlaylistColumnWidthsFromView();
			_textSizePercent = clamped;
			UiTextScale.SetCurrentPercent(clamped);

			if (_playlistView != null && !_playlistView.IsDisposed)
			{
				if (_playlistBaseFontSize <= 0f)
				{
					_playlistBaseFontSize = _playlistView.Font.Size;
				}
				var nextFont = new Font(
					_playlistView.Font.FontFamily,
					_playlistBaseFontSize * (clamped / 100f),
					_playlistView.Font.Style,
					_playlistView.Font.Unit);
				var previousFont = _playlistScaledFont;
				_playlistScaledFont = nextFont;
				_playlistView.Font = nextFont;
				previousFont?.Dispose();

				if (save) ConfigurePlaylistColumns();
				_playlistView.InvalidateVirtualCache();
				HighlightCurrentPlayingItem();
			}

			SyncMenuCheckedStates();
			if (save)
			{
				RequestSaveUserSettings();
				var msg = UiStrings.Format("Status_TextSizeChanged", clamped);
				SetStatus(msg);
				AnnouncePlaylistAction(msg);
			}
		}

		private void SetStatus(string message, string? spoken = null)
		{
			if (_statusLabel == null) return;
			UiHelpers.SafeInvoke(this, () =>
			{
				_statusLabel.Text = message;
				ShowPictureMessage(message, spoken);
			}, "SetStatus");
		}

		/// <summary>For work that goes on behind a film: in full screen it says nothing.</summary>
		private void SetBackgroundStatus(string message)
		{
			if (_statusLabel == null) return;
			UiHelpers.SafeInvoke(this, () => _statusLabel.Text = message, "SetBackgroundStatus");
		}

		private void OnFormClosing(object? sender, FormClosingEventArgs e)
		{
			_isClosing = true;
			RemoveWindowsMediaControls();
			_watchedFolderService.Dispose();
			_watchedFolderMemory?.Save();
			PersistActivePlaybackPositionSync();
			PersistActiveTrackPreferenceSync();
			SaveUserSettings();
			_formCts.Cancel();
			_backgroundWork?.CancelAll();
			var pendingExports = new System.Collections.Generic.List<Task>(2);
			if (_chapterExportTask != null) pendingExports.Add(_chapterExportTask);
			if (_clipExportTask != null) pendingExports.Add(_clipExportTask);
			if (pendingExports.Count > 0)
			{
				// Lets canceled exports delete their unfinished files before the process ends.
				Task.WaitAll(pendingExports.ToArray(), TimeSpan.FromSeconds(3));
			}
			// The face-analysis worker snapshots the player, so it has to stop before the player is disposed.
			DisposeFaceAnalysisResources();
			_backgroundWork?.WaitForIdle(TimeSpan.FromSeconds(2));

			PersistentDiskDatabase.AnyDatabaseQuarantined -= OnDiskDatabaseQuarantined;
			try { _scanGate.Dispose(); } catch { }
			try { _playlistEditGate.Dispose(); } catch { }
			_watchedFolderGate.Dispose();
			if (_thumbnailCache != null) _thumbnailCache.FfmpegMissing -= OnFfmpegMissing;
			if (_scanner != null) _scanner.FfmpegMissing -= OnFfmpegMissing;
			_searchDebounceCts?.Cancel();
			_searchDebounceCts?.Dispose();
			_uiTimer?.Stop();
			_uiTimer?.Dispose();

			var backendToDispose = _playbackBackend;
			var libToDispose = _libVLC;
			_playbackBackend = null;
			_mediaPlayer = null;
			_libVLC = null;
			if (_videoView != null)
			{
				_videoView.MediaPlayer = null;
			}

			// Tear LibVLC down off the UI thread (Stop can block on the decoder), but wait for it, bounded:
			// a fire-and-forget teardown races process exit and can crash inside libvlc on the way out.
			var vlcTeardown = Task.Run(() =>
			{
				try { backendToDispose?.Stop(); } catch (Exception ex) { Logger.Log(Logger.Level.Debug, $"Form close stop: {ex.Message}"); }
				try { backendToDispose?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose media player: {ex.Message}"); }
				try { libToDispose?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose LibVLC: {ex.Message}"); }
			});
			if (!vlcTeardown.Wait(TimeSpan.FromSeconds(3)))
			{
				Logger.Log(Logger.Level.Warning, "LibVLC teardown did not finish within 3 s; exiting anyway.");
			}

			_thumbnailCache?.Dispose();
			_scanner?.Dispose();
			// A move of the last moment is still being saved, or an earlier one could not be.
			SaveOwnOrder();
			_ownOrderSaving.Wait(TimeSpan.FromSeconds(5));
			_playlistDatabase?.Dispose();
			var thumbnails = new List<Image>(_loadedThumbnails.Values);
			_loadedThumbnails.Clear();
			_ = Task.Run(() =>
			{
				foreach (var image in thumbnails)
				{
					try { image.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose thumbnail image: {ex.Message}"); }
				}
			});
			try { _thumbnailImageList?.Images.Clear(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to clear thumbnail images: {ex.Message}"); }
			try { _thumbnailImageList?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose thumbnail image list: {ex.Message}"); }
			try { _playbackSemaphore.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose playback semaphore: {ex.Message}"); }
			_backgroundWork?.Dispose();
			DisposeThumbnailReloadResources();
			_settingsSaveDebounceTimer?.Stop();
			_seekHoverDwellTimer?.Stop();
			_seekHoverDwellTimer?.Dispose();
			_seekHoverDwellTimer = null;
			_seekPreviewService?.Dispose();
			_seekPreviewService = null;
			if (_seekPreviewForm != null && !_seekPreviewForm.IsDisposed)
			{
				_seekPreviewForm.Close();
				_seekPreviewForm.Dispose();
			}
			_seekPreviewForm = null;
			_settingsSaveDebounceTimer?.Dispose();
			_toolTip?.Dispose();
			_seekDragToolTip?.Dispose();
			_volumeDragToolTip?.Dispose();
			_playlistContextMenuStrip?.Dispose();
			foreach (var font in _scaledFonts.Values)
			{
				try { font.Dispose(); } catch { }
			}
			_scaledFonts.Clear();
			_formCts.Dispose();
			IconRenderer.ClearCache();
		}
	}
}
