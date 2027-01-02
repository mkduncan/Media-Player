using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private System.Windows.Forms.Timer? _settingsSaveDebounceTimer;
		private string? _preservedHigherSettingsVersion;

		private void ApplyUserSettings(UserSettings settings)
		{
			_preservedHigherSettingsVersion =
				int.TryParse(settings.SettingsVersion, out var loadedVersion) && loadedVersion > UserSettings.CurrentSettingsVersion
					? settings.SettingsVersion
					: null;
			lock (_stateLock)
			{
				_shuffleMode = settings.ShuffleMode;
				_loopMode = settings.LoopMode;
				_playNextQueue.Load(settings.PlayNextQueue);
			}
			_playbackRate = float.IsFinite(settings.PlaybackRate)
				? Math.Clamp(settings.PlaybackRate, 0.25f, 4.0f)
				: 1.0f;
			_playOnAdd = settings.PlayOnAdd;
			_playOnAddMenuItem.Checked = settings.PlayOnAdd;
			_resumePlayback = settings.ResumePlayback;
			_resumePlaybackMenuItem.Checked = settings.ResumePlayback;
			_rememberTrackPreferences = settings.RememberTrackPreferences;
			_rememberTrackPreferencesMenuItem.Checked = settings.RememberTrackPreferences;
			_showSeekBarBookmarkTicks = settings.ShowSeekBarBookmarkTicks;
			_seekBar.ShowBookmarkTicks = _showSeekBarBookmarkTicks;
			_showInWindowsMediaControls = settings.ShowInWindowsMediaControls;
			LoadSoundDevice(settings);
			_subtitleLook = (settings.Subtitles ?? new SubtitleLook()).Sanitized();
			_windowsMediaControlsMenuItem.Checked = _showInWindowsMediaControls;
			_autoLoadSidecarSubtitles = settings.AutoLoadSidecarSubtitles;
			_preferredAudioLanguage = PreferredTrackLanguageHelper.SanitizeLanguageCode(settings.PreferredAudioLanguage, allowOff: false);
			_preferredSubtitleLanguage = PreferredTrackLanguageHelper.SanitizeLanguageCode(settings.PreferredSubtitleLanguage, allowOff: true);
			_extraSubtitleFolders = UserSettings.SanitizeExtraSubtitleFolders(settings.ExtraSubtitleFolders);
			_watchedFolders = UserSettings.SanitizeWatchedFolders(settings.WatchedFolders);
			_watchAddedFolders = settings.WatchAddedFolders;
			_snapshotDirectory = settings.SnapshotDirectory;
			_pictureAdjustments = (settings.Picture ?? new PictureAdjustments()).CloneSanitized();
			_equalizerSettings = (settings.Equalizer ?? new EqualizerSettings()).CloneSanitized();
			_playbackBackend?.ApplyPictureAdjustments(_pictureAdjustments);
			_playbackBackend?.ApplyEqualizer(_equalizerSettings);
			_lastScannedDirectory = settings.LastScannedDirectory;
			_faceAnalysisShowBoxes = settings.FaceAnalysisShowBoxes;
			_faceAnalysisShowBoxesMenuItem.Checked = settings.FaceAnalysisShowBoxes;
			_faceAnalysisConsentAccepted = settings.FaceAnalysisConsentAccepted;

			// D-7: Never activate restored opt-in face toggles on upgrade before explicit first-use consent is recorded.
			bool hasConsent = _faceAnalysisConsentAccepted;
			if (!hasConsent && (settings.FaceAnalysisEnabled || settings.FaceAnalysisEstimateAgeGender || settings.FaceAnalysisEstimateRace || settings.FaceAnalysisAutoScanPlaylist || settings.FaceAnalysisLinkAcrossVideos))
			{
				Logger.Log(Logger.Level.Warning,
					"Restored face-analysis switches were suspended because FaceAnalysisConsentAccepted is false; re-enable in View menu to review consent.");
			}

			_faceAnalysisEstimateAgeGender = hasConsent && settings.FaceAnalysisEstimateAgeGender;
			_faceAnalysisAgeGenderMenuItem.Checked = _faceAnalysisEstimateAgeGender;
			_faceAnalysisEstimateRace = hasConsent && settings.FaceAnalysisEstimateRace;
			_faceAnalysisRaceMenuItem.Checked = _faceAnalysisEstimateRace;
			_faceAnalysisAutoScanPlaylist = hasConsent && settings.FaceAnalysisAutoScanPlaylist;
			_faceAnalysisAutoScanMenuItem.Checked = _faceAnalysisAutoScanPlaylist;
			_faceAnalysisLinkAcrossVideos = hasConsent && settings.FaceAnalysisLinkAcrossVideos;
			_faceAnalysisLinkAcrossVideosMenuItem.Checked = _faceAnalysisLinkAcrossVideos;
			_faceAnalysisEnabled = hasConsent && settings.FaceAnalysisEnabled;
			_faceAnalysisEnableMenuItem.Checked = _faceAnalysisEnabled;
			SyncFaceSummaryBar();
			_audioNormalization = settings.AudioNormalization;
			_videoRotation = settings.VideoRotation;
			_showExtendedPlaylistColumns = settings.ShowExtendedPlaylistColumns;
			_showExtendedColumnsMenuItem.Checked = settings.ShowExtendedPlaylistColumns;
			_displayMode = settings.DisplayMode == VideoDisplayMode.Fullscreen
				? VideoDisplayMode.FitFrame
				: settings.DisplayMode;

			_columnLayout.Load(_showExtendedPlaylistColumns, settings.PlaylistColumnOrderKeys, settings.HiddenPlaylistColumnKeys, settings.PlaylistColumnWidths);
			lock (_stateLock)
			{
				_sortStack.Load(settings.PlaylistSortStack?.Select(dto => new PlaylistSortEntry(
					dto.ColumnKey,
					string.Equals(dto.Order, "Descending", StringComparison.OrdinalIgnoreCase) ? SortOrder.Descending : SortOrder.Ascending)));
			}

			SetTheme(settings.Theme);
			SetTextSizePercent(settings.TextSizePercent, save: false);
			_volumeBar.Value = Math.Max(_volumeBar.Minimum, Math.Min(_volumeBar.Maximum, settings.VolumePercent));
			if (settings.IsMuted)
			{
				_isMuted = true;
				_volumeBeforeMute = settings.VolumePercent;
				if (_playbackBackend != null)
				{
					_playbackBackend.Volume = 0;
				}
			}
			else
			{
				_isMuted = false;
				if (_playbackBackend != null)
				{
					_playbackBackend.Volume = _volumeBar.Value;
				}
			}
			_volumeBar.SetAccessibleVolumeState(_volumeBar.Value, _isMuted);

			if (settings.WindowWidth >= MinimumSize.Width && settings.WindowHeight >= MinimumSize.Height)
			{
				var bounds = new Rectangle(settings.WindowX, settings.WindowY, settings.WindowWidth, settings.WindowHeight);
				var onScreen = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds));
				if (onScreen)
					Bounds = bounds;
				else
					StartPosition = FormStartPosition.CenterScreen;

				if (settings.WindowState == FormWindowState.Maximized)
					WindowState = FormWindowState.Maximized;
			}

			if (settings.SplitterDistance > 0)
			{
				_hasCustomSplitterDistance = true;
				ApplySplitContainerConstraints(settings.SplitterDistance);
			}

			ConfigurePlaylistColumns();
			ApplyPlaylistSortStack();

			if (_filterFieldStrip != null && settings.PlaylistFilterFieldIndex >= 0 && settings.PlaylistFilterFieldIndex < _filterFieldStrip.Items.Count)
			{
				_filterFieldStrip.SelectedIndex = settings.PlaylistFilterFieldIndex;
				ApplyPlaylistFilterFieldFromIndex(settings.PlaylistFilterFieldIndex);
			}

			if (_filterSearchStrip != null)
			{
				_filterSearchStrip.Text = settings.PlaylistFilterSearch ?? string.Empty;
			}

			SetPlaylistViewMode(settings.PlaylistViewMode);
			if (_displayMode != VideoDisplayMode.Fullscreen)
				SetDisplayMode(_displayMode);

			UpdateShuffleButtonImage();
			SyncLoopButtonImage();
			SyncSpeedMenuChecks();
			SyncMenuCheckedStates();
		}

		private void RequestSaveUserSettings()
		{
			if (_settingsSaveDebounceTimer == null)
			{
				_settingsSaveDebounceTimer = new System.Windows.Forms.Timer { Interval = 400 };
				_settingsSaveDebounceTimer.Tick += (_, __) =>
				{
					_settingsSaveDebounceTimer!.Stop();
					_ = SaveUserSettingsAsync();
				};
			}

			_settingsSaveDebounceTimer.Stop();
			_settingsSaveDebounceTimer.Start();
		}

		internal void ApplyUserSettingsForTests(UserSettings settings) => ApplyUserSettings(settings);
		internal UserSettings BuildUserSettingsSnapshotForTests() => BuildUserSettingsSnapshot();

		private UserSettings BuildUserSettingsSnapshot()
		{
			SyncPlaylistColumnWidthsFromView();
			var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
			ShuffleMode shuffleMode;
			LoopMode loopMode;
			List<PlaylistSortEntryDto> sortEntries;
			List<string> playNextQueue;
			lock (_stateLock)
			{
				shuffleMode = _shuffleMode;
				loopMode = _loopMode;
				sortEntries = _sortStack.Entries.Select(e => new PlaylistSortEntryDto
				{
					ColumnKey = e.ColumnKey,
					Order = e.Order == SortOrder.Descending ? "Descending" : "Ascending"
				}).ToList();
				playNextQueue = _playNextQueue.Snapshot().ToList();
			}

			return new UserSettings
			{
				SettingsVersion = _preservedHigherSettingsVersion ?? UserSettings.CurrentSettingsVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
				Theme = _currentTheme,
				TextSizePercent = _textSizePercent,
				VolumePercent = _isMuted ? _volumeBeforeMute : _volumeBar.Value,
				IsMuted = _isMuted,
				WindowX = bounds.X,
				WindowY = bounds.Y,
				WindowWidth = bounds.Width,
				WindowHeight = bounds.Height,
				WindowState = WindowState,
				SplitterDistance = _splitContainer.SplitterDistance,
				PlaylistViewMode = _playlistViewMode,
				DisplayMode = _displayMode,
				ShuffleMode = shuffleMode,
				LoopMode = loopMode,
				FaceAnalysisEnabled = _faceAnalysisEnabled,
				FaceAnalysisShowBoxes = _faceAnalysisShowBoxes,
				FaceAnalysisEstimateAgeGender = _faceAnalysisEstimateAgeGender,
				FaceAnalysisEstimateRace = _faceAnalysisEstimateRace,
				FaceAnalysisAutoScanPlaylist = _faceAnalysisAutoScanPlaylist,
				FaceAnalysisLinkAcrossVideos = _faceAnalysisLinkAcrossVideos,
				FaceAnalysisConsentAccepted = _faceAnalysisConsentAccepted,
				LastScannedDirectory = _lastScannedDirectory,
				PlaybackRate = _playbackRate,
				PlayOnAdd = _playOnAdd,
				ResumePlayback = _resumePlayback,
				RememberTrackPreferences = _rememberTrackPreferences,
				ShowSeekBarBookmarkTicks = _showSeekBarBookmarkTicks,
				ShowInWindowsMediaControls = _showInWindowsMediaControls,
				SoundDeviceId = _soundDevice.Id,
				SoundDeviceName = _soundDevice.Name,
				Subtitles = _subtitleLook,
				AutoLoadSidecarSubtitles = _autoLoadSidecarSubtitles,
				PreferredAudioLanguage = PreferredTrackLanguageHelper.SanitizeLanguageCode(_preferredAudioLanguage, allowOff: false),
				PreferredSubtitleLanguage = PreferredTrackLanguageHelper.SanitizeLanguageCode(_preferredSubtitleLanguage, allowOff: true),
				ExtraSubtitleFolders = UserSettings.SanitizeExtraSubtitleFolders(_extraSubtitleFolders),
				WatchedFolders = UserSettings.SanitizeWatchedFolders(_watchedFolders),
				WatchAddedFolders = _watchAddedFolders,
				SnapshotDirectory = _snapshotDirectory,
				Picture = _pictureAdjustments.CloneSanitized(),
				Equalizer = _equalizerSettings.CloneSanitized(),
				AudioNormalization = _audioNormalization,
				VideoRotation = _videoRotation,
				ShowExtendedPlaylistColumns = _showExtendedPlaylistColumns,
				PlaylistFilterFieldIndex = _filterFieldStrip?.SelectedIndex ?? 0,
				PlaylistFilterSearch = _filterSearchStrip?.Text ?? string.Empty,
				PlaylistColumnOrderKeys = _columnLayout.GetColumnOrderKeysForSave(_showExtendedPlaylistColumns).ToList(),
				HiddenPlaylistColumnKeys = _columnLayout.HiddenKeys.ToList(),
				PlaylistColumnWidths = _columnLayout.GetColumnWidthsForSave(),
				PlaylistSortStack = sortEntries,
				PlayNextQueue = playNextQueue
			};
		}

		private async Task SaveUserSettingsAsync()
		{
			// Before the UI exists the snapshot would be built from defaults and clobber the saved settings.
			if (!_uiReady || _isClosing) return;
			try
			{
				await BuildUserSettingsSnapshot().SaveAsync(_formCts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// Closing: the synchronous save in OnFormClosing writes the final state.
			}
		}

		private void SaveUserSettings()
		{
			if (!_uiReady) return;
			_settingsSaveDebounceTimer?.Stop();
			BuildUserSettingsSnapshot().Save();
		}
	}
}
