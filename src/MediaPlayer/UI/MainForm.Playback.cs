using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LibVLCSharp.Shared;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private bool _isSeekBarDragging;
		private bool _isUpdatingSeekBarFromTimer;
		private bool _isVolumeBarDragging;
		private int _lastSeekDragClientX;
		private int _lastVolumeDragClientX;
		private long _lastSeekApplyTick;
		private volatile bool _isStoppingMedia;
		private volatile bool _pendingPositionIsExplicit;
		private string? _activeMediaFingerprint;
		private string? _activeMediaLegacyFingerprint;

		/// <summary>Initializes the form's UI with an injected <see cref="IPlaybackBackend"/> for deterministic STA tests.</summary>
		internal void InitializeForTestsWithBackend(IPlaybackBackend backend)
		{
			_playbackBackend = backend ?? throw new ArgumentNullException(nameof(backend));
			_mediaPlayer = backend.NativePlayer;
			WireMediaPlayerEvents();
			// A made-up player plays nothing that Windows could show.
			_hasNoWindowsMediaControls = true;
			_ = Handle;
			if (_menuStrip == null)
			{
				SetupUI();
			}
			_uiReady = true;
			IsReady = true;
		}

		internal SemaphoreSlim PlaybackSemaphoreForTests => _playbackSemaphore;
		internal SeekTrackBar SeekBarForTests => _seekBar;
		internal ToolStripMenuItem SubtitleTrackMenuForTests => _subtitleTrackMenu;
		internal ToolStripMenuItem AudioTrackMenuForTests => _audioTrackMenu;
		internal ToolStripMenuItem ChaptersMenuForTests => _chaptersMenu;
		internal ToolStripMenuItem PictureAndSoundMenuItemForTests => _pictureAndSoundMenuItem;
		internal ToolStripMenuItem ResumePlaybackMenuItemForTests => _resumePlaybackMenuItem;
		internal bool ResumePlaybackForTests => _resumePlayback;
		internal PictureAdjustments PictureAdjustmentsForTests => _pictureAdjustments.CloneSanitized();
		internal EqualizerSettings EqualizerSettingsForTests => _equalizerSettings.CloneSanitized();
		internal float PlaybackRateForTests => _playbackRate;
		internal IPlaybackBackend? PlaybackBackendForTests => _playbackBackend;
		internal int CurrentPlaylistIndexForTests { get { lock (_stateLock) return _currentIndex; } }

		internal Task PlayIndexForTestsAsync(int index, bool allowResume = true) =>
			RunPlaybackActionAsync(() => PlayCurrentInternalAsync(index, allowResume));

		internal void RefreshChaptersMenuForTests()
		{
			SyncChaptersMenuVisibility();
			PopulateChaptersMenu();
		}

		internal Task NextChapterForTestsAsync() => NextChapterAsync();
		internal Task PreviousChapterForTestsAsync() => PreviousChapterAsync();
		internal Task SelectChapterForTestsAsync(int chapterIndex) => SelectChapterAsync(chapterIndex);
		internal PictureAndSoundForm CreatePictureAndSoundDialogForTests() => CreatePictureAndSoundDialog();

		internal void ApplyPictureAdjustmentsForTests(PictureAdjustments adjustments)
		{
			_pictureAdjustments = (adjustments ?? new PictureAdjustments()).CloneSanitized();
			_playbackBackend?.ApplyPictureAdjustments(_pictureAdjustments);
		}

		internal void ApplyEqualizerForTests(EqualizerSettings settings)
		{
			_equalizerSettings = (settings ?? new EqualizerSettings()).CloneSanitized();
			_playbackBackend?.ApplyEqualizer(_equalizerSettings);
		}

		internal void SetPlaylistForTests(IEnumerable<VideoFileInfo> files, string? searchTerm = null)
		{
			lock (_stateLock)
			{
				_playlist.Clear();
				_playlist.AddRange(files);
				RebuildPlaylistPathIndexLocked();
				_currentIndex = -1;
				_shuffledIndices.Clear();
				_shuffledPosition = -1;
			}
			_activePlaylistSearchTerm = (searchTerm ?? string.Empty).Trim();
		}

		internal IReadOnlyList<string> PlayNextQueueSnapshotForTests { get { lock (_stateLock) return _playNextQueue.Snapshot(); } }
		internal ToolStripMenuItem PlayNextQueueMenuForTests => _playNextQueueMenu;
		internal void PopulatePlayNextQueueMenuForTests() => PopulatePlayNextQueueMenu();
		internal int QueueSelectedToPlayNextForTests() => QueueSelectedToPlayNext();
		internal void ClearPlayNextQueueForTests() => ClearPlayNextQueue();
		internal bool RemovePlayNextQueueEntryForTests(string filePath) => RemovePlayNextQueueEntry(filePath);
		internal ManagePlayNextQueueForm CreateManagePlayNextQueueFormForTests() => CreateManagePlayNextQueueForm();
		internal Task PlayQueuedEntryForTestsAsync(int queueIndex)
		{
			string? path = null;
			lock (_stateLock)
			{
				var snap = _playNextQueue.Snapshot();
				if (queueIndex >= 0 && queueIndex < snap.Count) path = snap[queueIndex];
			}
			return path != null ? PlayQueuedEntryAsync(path) : Task.CompletedTask;
		}
		internal Task PlayQueuedEntryByPathForTestsAsync(string filePath) => PlayQueuedEntryAsync(filePath);

		internal void SetLoopModeForTests(LoopMode mode) => SetLoopMode(mode);
		internal void SetShuffleModeForTests(ShuffleMode mode) => SetShuffleMode(mode);
		internal int CurrentIndexForTests => _currentIndex;
		internal IReadOnlyList<int> ShuffledIndicesForTests => _shuffledIndices.ToList();
		internal Task TogglePlayPauseForTestsAsync() => TogglePlayPauseAsync();
		internal Task StopPlaybackForTestsAsync() => StopPlaybackAsync();
		internal Task PlayNextForTestsAsync() => PlayNextAsync();
		internal Task PlayPreviousForTestsAsync() => PlayPreviousAsync();
		internal Task TriggerEndReachedForTestsAsync() => MediaPlayer_EndReachedAsync();
		internal Task TriggerEncounteredErrorForTestsAsync() => MediaPlayer_EncounteredErrorAsync();
		internal bool ApplySeekFromTrackBarForTests(bool force) => ApplySeekFromTrackBar(force);
		internal void SetSeekBarDraggingForTests(bool dragging) => _isSeekBarDragging = dragging;
		internal void InvokeSeekBarScrollForTests() => SeekBar_Scroll(_seekBar, EventArgs.Empty);
		internal void InvokeKeyDownForTests(KeyEventArgs e) => OnMainFormKeyDown(this, e);
		internal Task SeekRelativeForTestsAsync(int seconds) => SeekRelativeCoreAsync(seconds);
		internal void PopulateSubtitleTrackMenuForTests() => PopulateSubtitleTrackMenu(_subtitleTrackMenu);
		internal void PopulateAudioTrackMenuForTests() => PopulateAudioTrackMenu(_audioTrackMenu);
		internal string PreferredAudioLanguageForTests => _preferredAudioLanguage;
		internal string PreferredSubtitleLanguageForTests => _preferredSubtitleLanguage;
		internal bool RememberTrackPreferencesForTests => _rememberTrackPreferences;
		internal ToolStripMenuItem RememberTrackPreferencesMenuItemForTests => _rememberTrackPreferencesMenuItem;
		internal void SetPreferredAudioLanguageForTests(string code) => SetPreferredAudioLanguage(code);
		internal void SetPreferredSubtitleLanguageForTests(string code) => SetPreferredSubtitleLanguage(code);
		internal void SetRememberTrackPreferencesForTests(bool enabled) => SetRememberTrackPreferences(enabled);
		internal void CycleShuffleModeForTests() => CycleShuffleMode();
		internal void CycleLoopModeForTests() => CycleLoopMode();
		internal void SetDisplayModeForTests(VideoDisplayMode mode) => SetDisplayMode(mode);
		internal void TriggerSeekDragForTests(int downX, int moveX, int upX)
		{
			SeekBar_MouseDown(_seekBar, new MouseEventArgs(MouseButtons.Left, 1, downX, 5, 0));
			SeekBar_MouseMove(_seekBar, new MouseEventArgs(MouseButtons.Left, 0, moveX, 5, 0));
			SeekBar_MouseUp(_seekBar, new MouseEventArgs(MouseButtons.Left, 1, upX, 5, 0));
		}
		internal void TriggerVolumeDragAndClickForTests(int downX, int moveX, int upX, int clickX)
		{
			VolumeBar_MouseClick(new MouseEventArgs(MouseButtons.Left, 1, clickX, 5, 0));
			VolumeBar_MouseDown(_volumeBar, new MouseEventArgs(MouseButtons.Left, 1, downX, 5, 0));
			VolumeBar_MouseMove(_volumeBar, new MouseEventArgs(MouseButtons.Left, 0, moveX, 5, 0));
			VolumeBar_Scroll(_volumeBar, EventArgs.Empty);
			VolumeBar_MouseUp(_volumeBar, new MouseEventArgs(MouseButtons.Left, 1, upX, 5, 0));
		}
		internal void ToggleMuteForTests() => ToggleMute();
		internal void StepPlaybackRateForTests(bool increase) => StepPlaybackRate(increase);
		internal void SetPlaybackRateForTests(float rate) => SetPlaybackRate(rate);

		private void PopulateSubtitleTrackMenu(ToolStripMenuItem menu)
		{
			menu.DropDownItems.Clear();
			var backend = _playbackBackend;
			bool hasMedia = backend != null && backend.HasMedia;
			if (!hasMedia)
			{
				menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoActiveMedia")) { Enabled = false });
			}
			else
			{
				var tracks = backend!.GetSubtitleTracks();
				var currentId = backend.SubtitleTrackId;
				if (tracks.Count == 0)
				{
					menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoSubtitleTracks")) { Enabled = false });
				}
				else
				{
					bool hasDisableEntry = tracks.Any(t => t.Id < 0);
					if (!hasDisableEntry)
					{
						menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Common_Disable"), null, (_, __) => SelectSubtitleTrack(-1))
						{
							Checked = currentId < 0
						});
					}

					foreach (var track in tracks)
					{
						int id = track.Id;
						string name = track.Name;
						menu.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, __) => SelectSubtitleTrack(id))
						{
							Checked = id == currentId
						});
					}
				}
			}

			menu.DropDownItems.Add(new ToolStripSeparator());
			menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_LoadSubtitleFile"), null, (_, __) => PromptLoadExternalSubtitle())
			{
				Enabled = hasMedia,
				ShortcutKeyDisplayString = "Ctrl+Shift+T",
				AccessibleName = UiStrings.Get("Menu_Playback_LoadSubtitleFile")
			});
			var autoLoadItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_AutoLoadSidecar"))
			{
				CheckOnClick = true,
				Checked = _autoLoadSidecarSubtitles,
				AccessibleName = UiStrings.Get("Menu_Playback_AutoLoadSidecar")
			};
			autoLoadItem.Click += (_, __) =>
			{
				_autoLoadSidecarSubtitles = autoLoadItem.Checked;
				RequestSaveUserSettings();
			};
			menu.DropDownItems.Add(autoLoadItem);
			menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ExtraSubtitleFolders"), null, (_, __) => BeginInvoke(ShowExtraSubtitleFoldersDialog))
			{
				AccessibleName = UiStrings.Get("Menu_Playback_ExtraSubtitleFolders")
			});
			menu.DropDownItems.Add(BuildPreferredLanguageSubmenu(allowOff: true));
		}

		private ToolStripMenuItem BuildPreferredLanguageSubmenu(bool allowOff)
		{
			string titleKey = allowOff ? "Menu_Playback_PreferredSubtitleLanguage" : "Menu_Playback_PreferredAudioLanguage";
			string current = allowOff ? _preferredSubtitleLanguage : _preferredAudioLanguage;
			var presets = allowOff ? PreferredTrackLanguageHelper.SubtitlePresets : PreferredTrackLanguageHelper.AudioPresets;
			var submenu = new ToolStripMenuItem(UiStrings.Get(titleKey))
			{
				AccessibleName = UiStrings.Get(titleKey)
			};
			foreach (var opt in presets)
			{
				string code = opt.Code;
				string label = UiStrings.Get(opt.ResourceKey);
				var item = new ToolStripMenuItem(label, null, (_, __) =>
				{
					if (allowOff) SetPreferredSubtitleLanguage(code);
					else SetPreferredAudioLanguage(code);
				})
				{
					Checked = string.Equals(current, code, StringComparison.OrdinalIgnoreCase),
					AccessibleName = label
				};
				submenu.DropDownItems.Add(item);
			}
			return submenu;
		}

		private void SetPreferredAudioLanguage(string? code)
		{
			_preferredAudioLanguage = PreferredTrackLanguageHelper.SanitizeLanguageCode(code, allowOff: false);
			var message = string.IsNullOrEmpty(_preferredAudioLanguage)
				? UiStrings.Get("Status_PreferredAudioLanguageDefault")
				: UiStrings.Format("Status_PreferredAudioLanguageSet", PreferredTrackLanguageHelper.GetDisplayName(_preferredAudioLanguage, allowOff: false));
			SetStatus(message);
			AnnouncePlaylistAction(message);
			RequestSaveUserSettings();
		}

		private void SetPreferredSubtitleLanguage(string? code)
		{
			_preferredSubtitleLanguage = PreferredTrackLanguageHelper.SanitizeLanguageCode(code, allowOff: true);
			string message;
			if (string.IsNullOrEmpty(_preferredSubtitleLanguage))
			{
				message = UiStrings.Get("Status_PreferredSubtitleLanguageDefault");
			}
			else if (string.Equals(_preferredSubtitleLanguage, PreferredTrackLanguageHelper.OffCode, StringComparison.Ordinal))
			{
				message = UiStrings.Get("Status_PreferredSubtitleLanguageOff");
			}
			else
			{
				message = UiStrings.Format("Status_PreferredSubtitleLanguageSet", PreferredTrackLanguageHelper.GetDisplayName(_preferredSubtitleLanguage, allowOff: true));
			}
			SetStatus(message);
			AnnouncePlaylistAction(message);
			RequestSaveUserSettings();
		}

		private void ToggleRememberTrackPreferences() =>
			SetRememberTrackPreferences(!_rememberTrackPreferences);

		private void SetRememberTrackPreferences(bool enabled)
		{
			_rememberTrackPreferences = enabled;
			if (!enabled)
			{
				_hasActiveTrackPreferenceChanges = false;
			}
			if (_rememberTrackPreferencesMenuItem != null)
			{
				_rememberTrackPreferencesMenuItem.Checked = enabled;
			}
			var message = UiStrings.Get(enabled ? "Status_RememberTrackPreferencesOn" : "Status_RememberTrackPreferencesOff");
			SetStatus(message);
			AnnouncePlaylistAction(message);
			RequestSaveUserSettings();
		}

		internal void SelectSubtitleTrack(int trackId)
		{
			if (_playbackBackend == null || !_playbackBackend.HasMedia) return;
			_playbackBackend.SubtitleTrackId = trackId;
			if (_subtitleDelayMs != 0)
			{
				_playbackBackend.SubtitleDelayUs = _subtitleDelayMs * 1000L;
			}
			_pendingSubtitleTrackRestore = false;
			_pendingExternalSubtitleRestore = false;
			_pendingPreferredSubtitleLanguage = null;
			FinalizePendingTrackPreferencesIfComplete();
			RecordAndPersistSubtitleTrackPreference(trackId);
			SetStatus(trackId < 0 ? UiStrings.Get("Status_SubtitlesOff") : UiStrings.Format("Status_SubtitleTrackSelected", trackId));
			if (trackId >= 0) _ = _findSubtitlesForm?.ReloadAsync();
		}

		private void PopulateAudioTrackMenu(ToolStripMenuItem menu)
		{
			menu.DropDownItems.Clear();
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia)
			{
				menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoActiveMedia")) { Enabled = false });
			}
			else
			{
				var tracks = backend.GetAudioTracks();
				var currentId = backend.AudioTrackId;
				if (tracks.Count == 0)
				{
					menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoAudioTracks")) { Enabled = false });
				}
				else
				{
					foreach (var track in tracks)
					{
						int id = track.Id;
						string name = track.Name;
						menu.DropDownItems.Add(new ToolStripMenuItem(name, null, (_, __) => SelectAudioTrack(id))
						{
							Checked = id == currentId
						});
					}
				}
			}

			menu.DropDownItems.Add(new ToolStripSeparator());
			menu.DropDownItems.Add(BuildPreferredLanguageSubmenu(allowOff: false));
		}

		internal void SelectAudioTrack(int trackId)
		{
			if (_playbackBackend == null || !_playbackBackend.HasMedia) return;
			_playbackBackend.AudioTrackId = trackId;
			if (_audioDelayMs != 0)
			{
				_playbackBackend.AudioDelayUs = _audioDelayMs * 1000L;
			}
			_pendingAudioTrackRestore = false;
			_pendingPreferredAudioLanguage = null;
			FinalizePendingTrackPreferencesIfComplete();
			RecordAndPersistAudioTrackPreference(trackId);
			SetStatus(trackId < 0 ? UiStrings.Get("Status_AudioTrackDisabled") : UiStrings.Format("Status_AudioTrackSelected", trackId));
		}

		internal void SyncChaptersMenuVisibility()
		{
			if (_chaptersMenu == null || _isStoppingMedia) return;
			var backend = _playbackBackend;
			_chaptersMenu.Visible = backend != null && backend.HasMedia && backend.ChapterCount > 0;
		}

		private void PopulateChaptersMenu()
		{
			_chaptersMenu.DropDownItems.Clear();
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia || backend.ChapterCount <= 0)
			{
				_chaptersMenu.Visible = false;
				_chaptersMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoChapters")) { Enabled = false });
				return;
			}

			_chaptersMenu.Visible = true;
			var chapters = backend.GetChapters();
			var currentChapter = backend.Chapter;
			_chaptersMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NextChapter"), null, async (_, __) => await NextChapterAsync())
			{
				ShortcutKeyDisplayString = "Ctrl+Shift+N",
				Enabled = chapters.Count > 0 && currentChapter < chapters.Count - 1
			});
			_chaptersMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_PreviousChapter"), null, async (_, __) => await PreviousChapterAsync())
			{
				ShortcutKeyDisplayString = "Ctrl+Shift+P",
				Enabled = chapters.Count > 0 && currentChapter > 0
			});
			_chaptersMenu.DropDownItems.Add(new ToolStripSeparator());

			foreach (var ch in chapters)
			{
				int chapterIdx = ch.Index;
				string label = $"{chapterIdx + 1}. {ch.Name} ({VideoFileInfo.FormatTime(ch.TimeOffsetMs)})";
				_chaptersMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, async (_, __) => await SelectChapterAsync(chapterIdx))
				{
					Checked = chapterIdx == currentChapter
				});
			}
		}

		private Task NextChapterAsync() =>
			RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia || backend.ChapterCount <= 0) return;
				if (TrySeekToChapterWhilePaused(backend, GetNextChapterIndex)) return;
				if (backend.NextChapter())
				{
					ClearPausedFrameStepOffset();
					SyncChaptersMenuVisibility();
					UpdatePlaybackUi();
					SetStatus(UiStrings.Format("Status_Chapter", Math.Max(1, backend.Chapter + 1), backend.ChapterCount));
				}
				await Task.CompletedTask;
			});

		private Task PreviousChapterAsync() =>
			RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia || backend.ChapterCount <= 0) return;
				if (TrySeekToChapterWhilePaused(backend, GetPreviousChapterIndex)) return;
				if (backend.PreviousChapter())
				{
					ClearPausedFrameStepOffset();
					SyncChaptersMenuVisibility();
					UpdatePlaybackUi();
					SetStatus(UiStrings.Format("Status_Chapter", Math.Max(1, backend.Chapter + 1), backend.ChapterCount));
				}
				await Task.CompletedTask;
			});

		private Task SelectChapterAsync(int chapterIndex) =>
			RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia) return;
				var count = backend.ChapterCount;
				if (chapterIndex < 0 || chapterIndex >= count) return;
				if (TrySeekToChapterWhilePaused(backend, (_, _) => chapterIndex)) return;
				ClearPausedFrameStepOffset();
				backend.Chapter = chapterIndex;
				SyncChaptersMenuVisibility();
				UpdatePlaybackUi();
				SetStatus(UiStrings.Format("Status_Chapter", chapterIndex + 1, count));
				await Task.CompletedTask;
			});

		/// <summary>
		/// While paused VLC's time and chapter stay behind after a jump, so the chapter is found from the shown time.
		/// Returns false when VLC has to do it: during playback, or without chapter times.
		/// </summary>
		private bool TrySeekToChapterWhilePaused(IPlaybackBackend backend, Func<IReadOnlyList<MediaChapterInfo>, long, int> choose)
		{
			if (!IsPausedOnMedia(backend) || backend.IsPlaying) return false;
			var chapters = backend.GetChapters();
			if (chapters.Count == 0 || (chapters.Count > 1 && chapters[^1].TimeOffsetMs == 0)) return false;
			int index = choose(chapters, GetPlaybackTimeMs());
			if (index < 0 || index >= chapters.Count) return true;

			long targetMs = chapters[index].TimeOffsetMs;
			SeekToTime(backend, targetMs);
			_ = ShowExactFrameAsync(targetMs);
			SyncChaptersMenuVisibility();
			UpdatePlaybackUi();
			SetStatus(UiStrings.Format("Status_Chapter", index + 1, chapters.Count));
			return true;
		}

		internal static int GetNextChapterIndex(IReadOnlyList<MediaChapterInfo> chapters, long timeMs)
		{
			for (int i = 0; i < chapters.Count; i++)
			{
				if (chapters[i].TimeOffsetMs > timeMs) return i;
			}
			return -1;
		}

		/// <summary>The start of this chapter, or of the one before it during the first three seconds, as VLC does.</summary>
		internal static int GetPreviousChapterIndex(IReadOnlyList<MediaChapterInfo> chapters, long timeMs)
		{
			int current = 0;
			for (int i = 1; i < chapters.Count && chapters[i].TimeOffsetMs <= timeMs; i++) current = i;
			return current > 0 && timeMs - chapters[current].TimeOffsetMs < 3_000 ? current - 1 : current;
		}

		private PictureAndSoundForm CreatePictureAndSoundDialog()
		{
			var presets = _playbackBackend?.GetEqualizerPresets() ?? Array.Empty<EqualizerPresetInfo>();
			var dialog = new PictureAndSoundForm(
				_pictureAdjustments,
				_equalizerSettings,
				presets,
				_themeColors,
				picture =>
				{
					_pictureAdjustments = picture.CloneSanitized();
					_playbackBackend?.ApplyPictureAdjustments(_pictureAdjustments);
					ScheduleDeinterlaceAutoResetIfNeeded();
					ApplyVideoScaling();
					RequestSaveUserSettings();
				},
				equalizer =>
				{
					_equalizerSettings = equalizer.CloneSanitized();
					_playbackBackend?.ApplyEqualizer(_equalizerSettings);
					RequestSaveUserSettings();
				},
				_subtitleLook,
				SetSubtitleLook);
			dialog.Owner = this;
			return dialog;
		}

		private void ShowPictureAndSoundDialog()
		{
			using var dialog = CreatePictureAndSoundDialog();
			dialog.ShowDialog(this);
		}

		private Task TogglePlayPauseAsync() => SetPlayingAsync(null);

		/// <summary>Plays or pauses. Without a value it does whichever the video does not do now.</summary>
		private async Task SetPlayingAsync(bool? play)
		{
			await RunPlaybackActionAsync(async () =>
			{
				if (_playbackBackend == null || play == _playbackBackend.IsPlaying) return;
				if (_playbackBackend.IsPlaying)
				{
					_playbackBackend.Pause();
					UpdatePlayerState(PlayerState.Paused);
					SetStatus(UiStrings.Get("Status_Paused"));
					return;
				}

				// After Stop the media is released, so Play restarts the current entry instead of resuming.
				int curIndex;
				lock (_stateLock) curIndex = _currentIndex;
				if (curIndex < 0 || !_playbackBackend.HasMedia)
				{
					await PlayCurrentInternalAsync();
					return;
				}

				long? shownMs = Volatile.Read(ref _hasPausedFrameStepTarget) ? GetPlaybackTimeMs() : null;
				var result = _playbackBackend.Play();
				if (result)
				{
					ClearPausedFrameStepOffset();
					// After steps while paused VLC goes on about a second too late. A seek only helps once it plays again.
					if (shownMs is { } ms) _playbackBackend.Time = ms;
					UpdatePlayerState(PlayerState.Playing);
				}
				SetStatus(result ? UiStrings.Get("Status_Playing") : UiStrings.Get("Status_PlayFailed"));
			});
		}

		private async Task StopPlaybackAsync(string? message = null)
		{
			await RunPlaybackActionAsync(async () =>
			{
				_lastPlayedToolsFilePath = null;
				_activeFileBookmarks.Clear();
				_seekBar?.SetBookmarkMarkers(null, 0);
				ResetPerFilePlaybackTools();
				await StopAndDisposeCurrentMediaAsync();
				EndStopAfter();
				SetStatusAndAnnounce(message ?? UiStrings.Get("Status_Stopped"));
			});
		}

		private async Task PlayNextAsync()
		{
			await RunPlaybackActionAsync(async () =>
			{
				await PlayNextInternalAsync();
			});
		}

		private async Task PlayPreviousAsync()
		{
			await RunPlaybackActionAsync(async () =>
			{
				await PlayPreviousInternalAsync();
			});
		}

		private async Task RunPlaybackActionAsync(Func<Task> action)
		{
			if (_isClosing || _formCts.IsCancellationRequested)
			{
				return;
			}

			bool acquired = false;
			try { await _playbackSemaphore.WaitAsync(_formCts.Token).ConfigureAwait(true); }
			catch (OperationCanceledException) { return; }
			catch (ObjectDisposedException) when (_isClosing) { return; }
			try
			{
				acquired = true;
				await action().ConfigureAwait(true);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Playback error: {ex.Message}");
				SetStatus(UiStrings.Get("Status_PlaybackError"));
			}
			finally
			{
				if (acquired)
				{
					try
					{
						_playbackSemaphore.Release();
					}
					catch (ObjectDisposedException) when (_isClosing)
					{
						// Shutdown can cancel an in-flight action after the semaphore was acquired.
					}
				}
			}
		}

		private List<int> GetVisiblePlaylistIndicesLocked()
		{
			var indices = new List<int>(_playlist.Count);
			if (string.IsNullOrWhiteSpace(_activePlaylistSearchTerm))
			{
				for (int i = 0; i < _playlist.Count; i++) indices.Add(i);
				return indices;
			}
			for (int i = 0; i < _playlist.Count; i++)
			{
				if (PlaylistColumns.MatchesFilter(_playlist[i], _activePlaylistSearchTerm, _playlistFilterField))
				{
					indices.Add(i);
				}
			}
			return indices;
		}

		private async Task<bool> PlayCurrentInternalAsync(int? forcedIndex = null, bool allowResume = true, bool preferPlayNextQueue = false, long? startPositionMs = null, bool allowFallbackToNext = true, bool startSilently = false)
		{
			if (_playbackBackend == null) return false;
			int index;
			List<int> visibleIndices;
			lock (_stateLock)
			{
				visibleIndices = GetVisiblePlaylistIndicesLocked();
				if (forcedIndex.HasValue)
				{
					_currentIndex = forcedIndex.Value;
				}
				else if (_currentIndex < 0 && visibleIndices.Count > 0)
				{
					_currentIndex = visibleIndices[0];
				}
				index = _currentIndex;
			}

			int attempts = 0;
			while (attempts < Constants.MaxPlaybackRetries)
			{
				int count;
				lock (_stateLock)
				{
					count = _playlist.Count;
					visibleIndices = GetVisiblePlaylistIndicesLocked();
				}
				if (count == 0 || (visibleIndices.Count == 0 && (!forcedIndex.HasValue || attempts > 0)))
				{
					SetStatus(UiStrings.Get("Status_PlaylistEmpty"));
					return false;
				}
				if (index < 0 || index >= count)
				{
					index = visibleIndices[0];
				}
				long? attemptStartMs = attempts == 0 ? startPositionMs : null;
				if (await TryPlayIndexAsync(index, allowResume, attemptStartMs, startSilently && attempts == 0).ConfigureAwait(true))
				{
					return true;
				}
				if (!allowFallbackToNext)
				{
					return false;
				}
				if (preferPlayNextQueue)
				{
					int nextQueued = -1;
					bool queueChanged = false;
					lock (_stateLock)
					{
						int prevQueueCount = _playNextQueue.Count;
						if (_playNextQueue.TryDequeueNextIndex(_playlistPathIndex, out var dequeuedIdx))
						{
							nextQueued = dequeuedIdx;
						}
						queueChanged = _playNextQueue.Count != prevQueueCount;
					}
					if (queueChanged) RequestSaveUserSettings();
					if (nextQueued >= 0 && nextQueued < count)
					{
						index = nextQueued;
						attempts++;
						continue;
					}
				}
				index = GetNextIndex(index, forward: true, count);
				if (index < 0) break;
				attempts++;
			}

			SetStatus(UiStrings.Get("Status_NoPlayableMedia"));
			return false;
		}

		private async Task PlayNextInternalAsync()
		{
			int count;
			int visibleCount;
			int currentIndex;
			int queuedIndex = -1;
			bool queueChanged = false;
			lock (_stateLock)
			{
				count = _playlist.Count;
				visibleCount = GetVisiblePlaylistIndicesLocked().Count;
				currentIndex = _currentIndex;
				int prevQueueCount = _playNextQueue.Count;
				if (count > 0 && _playNextQueue.TryDequeueNextIndex(_playlistPathIndex, out var dequeuedIdx))
				{
					queuedIndex = dequeuedIdx;
				}
				queueChanged = _playNextQueue.Count != prevQueueCount;
			}
			if (queueChanged) RequestSaveUserSettings();
			if (count == 0)
			{
				SetStatus(UiStrings.Get("Status_PlaylistEmpty"));
				return;
			}
			if (queuedIndex >= 0 && queuedIndex < count)
			{
				await PlayCurrentInternalAsync(queuedIndex, preferPlayNextQueue: true).ConfigureAwait(true);
				return;
			}
			if (visibleCount == 0)
			{
				SetStatus(UiStrings.Get("Status_PlaylistEmpty"));
				return;
			}

			var nextIndex = GetNextIndex(currentIndex, forward: true, count);
			if (nextIndex < 0)
			{
				SetStatus(UiStrings.Get("Status_EndOfPlaylist"));
				return;
			}

			await PlayCurrentInternalAsync(nextIndex).ConfigureAwait(true);
		}

		internal int QueueSelectedToPlayNext()
		{
			var selected = _playlistView != null && !_playlistView.IsDisposed
				? _playlistView.GetSelectedFiles()
				: new List<VideoFileInfo>();
			if (selected.Count == 0)
			{
				var emptyMsg = UiStrings.Get("Status_SelectPlaylistItemToQueue");
				SetStatus(emptyMsg);
				AnnouncePlaylistAction(emptyMsg);
				return 0;
			}

			int added = 0;
			string firstAddedName = string.Empty;
			int queueCount;
			lock (_stateLock)
			{
				foreach (var item in selected)
				{
					if (!_playlistPathIndex.ContainsKey(item.FilePath)) continue;
					if (_playNextQueue.Enqueue(item.FilePath))
					{
						if (added == 0) firstAddedName = item.Filename;
						added++;
					}
				}
				queueCount = _playNextQueue.Count;
			}

			if (added > 0)
			{
				RequestSaveUserSettings();
			}
			string message = added == 0
				? UiStrings.Get("Status_AlreadyInPlayNextQueue")
				: added == 1
					? UiStrings.Format("Status_QueuedPlayNextOne", firstAddedName, queueCount)
					: UiStrings.Format("Status_QueuedPlayNextMany", added, queueCount);
			SetStatus(message);
			AnnouncePlaylistAction(message);
			return added;
		}

		private void ClearPlayNextQueue()
		{
			int cleared;
			lock (_stateLock) cleared = _playNextQueue.Clear();
			if (cleared > 0)
			{
				RequestSaveUserSettings();
				var msg = UiStrings.Get("Status_PlayNextQueueCleared");
				SetStatus(msg);
				AnnouncePlaylistAction(msg);
			}
		}

		private bool MovePlayNextQueueEntry(string filePath, int delta)
		{
			bool moved;
			lock (_stateLock) moved = _playNextQueue.TryMove(filePath, delta);
			if (moved) RequestSaveUserSettings();
			return moved;
		}

		private bool RemovePlayNextQueueEntry(string filePath)
		{
			bool removed;
			lock (_stateLock) removed = _playNextQueue.Remove(filePath);
			if (removed) RequestSaveUserSettings();
			return removed;
		}

		private List<(string FilePath, string DisplayName)> GetPlayNextQueueDisplayEntries()
		{
			var items = new List<(string FilePath, string DisplayName)>();
			lock (_stateLock)
			{
				foreach (var path in _playNextQueue.Snapshot())
				{
					string name = _playlistPathIndex.TryGetValue(path, out var idx) && idx >= 0 && idx < _playlist.Count
						? _playlist[idx].Filename
						: System.IO.Path.GetFileName(path);
					items.Add((path, name));
				}
			}
			return items;
		}

		private ManagePlayNextQueueForm CreateManagePlayNextQueueForm() =>
			new(
				GetPlayNextQueueDisplayEntries,
				MovePlayNextQueueEntry,
				RemovePlayNextQueueEntry,
				ClearPlayNextQueue,
				PlayQueuedEntryAsync,
				_themeColors);

		private void ShowManagePlayNextQueueDialog()
		{
			using var dlg = CreateManagePlayNextQueueForm();
			dlg.ShowDialog(this);
		}

		private Task PlayQueuedEntryAsync(string filePath) =>
			RunPlaybackActionAsync(async () =>
			{
				int targetIndex;
				lock (_stateLock)
				{
					if (!_playNextQueue.Contains(filePath)) return;
					targetIndex = _playlistPathIndex.TryGetValue(filePath, out var idx) && idx >= 0 && idx < _playlist.Count ? idx : -1;
					if (targetIndex >= 0) _playNextQueue.Remove(filePath);
				}
				if (targetIndex < 0)
				{
					SetStatus(UiStrings.Get("Status_FileMissing"));
					return;
				}
				RequestSaveUserSettings();
				await PlayCurrentInternalAsync(targetIndex, preferPlayNextQueue: true).ConfigureAwait(true);
			});

		private void PopulatePlayNextQueueMenu()
		{
			_playNextQueueMenu.DropDownItems.Clear();
			bool hasSelection = _playlistView != null && !_playlistView.IsDisposed && _playlistView.SelectedIndices.Count > 0;
			var items = new List<(string Path, string Label)>();
			lock (_stateLock)
			{
				foreach (var path in _playNextQueue.Snapshot())
				{
					string name = _playlistPathIndex.TryGetValue(path, out var idx) && idx >= 0 && idx < _playlist.Count
						? _playlist[idx].Filename
						: System.IO.Path.GetFileName(path);
					items.Add((path, name));
				}
			}

			_playNextQueueMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_QueueSelected"), null, (_, __) => QueueSelectedToPlayNext())
			{
				Enabled = hasSelection,
				ShortcutKeyDisplayString = "Q",
				AccessibleName = UiStrings.Get("Menu_Playback_QueueSelectedAcc")
			});
			_playNextQueueMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ClearPlayNextQueue"), null, (_, __) => ClearPlayNextQueue())
			{
				Enabled = items.Count > 0,
				AccessibleName = UiStrings.Get("Menu_Playback_ClearPlayNextQueueAcc")
			});
			_playNextQueueMenu.DropDownItems.Add(new ToolStripSeparator());
			if (items.Count == 0)
			{
				_playNextQueueMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_PlayNextEmpty")) { Enabled = false });
				return;
			}
			for (int i = 0; i < items.Count; i++)
			{
				string capturedPath = items[i].Path;
				string label = $"{i + 1}. {items[i].Label}";
				_playNextQueueMenu.DropDownItems.Add(new ToolStripMenuItem(label.Replace("&", "&&"), null, async (_, __) => await PlayQueuedEntryAsync(capturedPath))
				{
					AccessibleName = label
				});
			}
		}

		private void AnnouncePlaylistAction(string message)
		{
			if (string.IsNullOrWhiteSpace(message)) return;
			if (_playlistView != null && !_playlistView.IsDisposed && _playlistView.IsHandleCreated)
			{
				_playlistView.AccessibilityObject.RaiseAutomationNotification(
					System.Windows.Forms.Automation.AutomationNotificationKind.ActionCompleted,
					System.Windows.Forms.Automation.AutomationNotificationProcessing.ImportantMostRecent,
					message);
			}
		}

		private async Task PlayPreviousInternalAsync()
		{
			int count;
			List<int> visibleIndices;
			int currentIndex;
			ShuffleMode shuffleMode;
			lock (_stateLock)
			{
				count = _playlist.Count;
				visibleIndices = GetVisiblePlaylistIndicesLocked();
				currentIndex = _currentIndex;
				shuffleMode = _shuffleMode;
			}
			if (count == 0 || visibleIndices.Count == 0)
			{
				SetStatus(UiStrings.Get("Status_PlaylistEmpty"));
				return;
			}

			if (currentIndex < 0 && shuffleMode == ShuffleMode.None)
			{
				await PlayCurrentInternalAsync(visibleIndices[0]).ConfigureAwait(true);
				return;
			}

			var prevIndex = GetNextIndex(currentIndex, forward: false, count);
			if (prevIndex < 0)
			{
				SetStatus(UiStrings.Get("Status_StartOfPlaylist"));
				return;
			}

			await PlayCurrentInternalAsync(prevIndex).ConfigureAwait(true);
		}

		private int GetNextIndex(int currentIndex, bool forward, int count)
		{
			lock (_stateLock)
			{
				if (_shuffleMode == ShuffleMode.All && _shuffledIndices.Count != count)
					BuildShuffledPlaylistLocked();

				bool skipMissing = _playlist.Any(IsKnownMissing);
				if (skipMissing || !string.IsNullOrWhiteSpace(_activePlaylistSearchTerm))
				{
					var visible = GetVisiblePlaylistIndicesLocked();
					if (skipMissing) visible.RemoveAll(i => IsKnownMissing(_playlist[i]));
					return PlaybackNavigation.GetNextVisibleIndex(
						visible,
						_shuffleMode,
						_loopMode,
						currentIndex,
						_shuffledIndices,
						ref _shuffledPosition,
						forward);
				}

				return PlaybackNavigation.GetNextIndex(
					_shuffleMode,
					_loopMode,
					currentIndex,
					count,
					_shuffledIndices,
					ref _shuffledPosition,
					forward);
			}
		}

		private async Task<bool> TryPlayIndexAsync(int index, bool allowResume = true, long? startPositionMs = null, bool startSilently = false)
		{
			if (_playbackBackend == null) return false;
			VideoFileInfo? file;
			lock (_stateLock)
			{
				if (index < 0 || index >= _playlist.Count) return false;
				file = _playlist[index];
			}
			if (file == null || (!SkipFileExistenceCheckForTests && !System.IO.File.Exists(file.FilePath)))
			{
				if (file != null) await MarkMissingAsync(file, true).ConfigureAwait(true);
				SetStatus(UiStrings.Get("Status_FileMissing"));
				return false;
			}
			await MarkMissingAsync(file, false).ConfigureAwait(true);

			await StopAndDisposeCurrentMediaAsync().ConfigureAwait(true);
			try
			{
				string? contentFingerprint = null;
				string? legacyFingerprint = null;
				VideoTransform mediaOrientation = VideoTransform.None;
				if (!SkipFileExistenceCheckForTests || System.IO.File.Exists(file.FilePath))
				{
					var fingerprintTask = ContentFingerprintHelper.ComputeFingerprintsForFileAsync(file.FilePath);
					var orientationTask = VideoOrientationTransform.ReadContainerOrientationAsync(file.FilePath, cancellationToken: _formCts.Token);
					(contentFingerprint, legacyFingerprint) = await fingerprintTask.ConfigureAwait(true);
					mediaOrientation = await orientationTask.ConfigureAwait(true);
				}
				if (_playlistDatabase != null && !string.IsNullOrEmpty(contentFingerprint))
				{
					// A file that was moved brings along what was seen of it.
					if (await _playlistDatabase.ReattachByFingerprintAsync(file.FilePath, contentFingerprint, legacyFingerprint).ConfigureAwait(true)) await ReloadWatchEntriesAsync().ConfigureAwait(true);
				}

				bool isExplicitStart = startPositionMs.HasValue;
				long resumeMs = 0;
				if (isExplicitStart)
				{
					resumeMs = Math.Max(0L, startPositionMs!.Value);
				}
				else if (allowResume && _resumePlayback && _playlistDatabase != null)
				{
					var stored = await _playlistDatabase.GetPlaybackPositionAsync(file.FilePath).ConfigureAwait(true);
					resumeMs = file.DurationMs > 0
						? PlaybackResumePolicy.GetEffectiveResumePositionMs(stored, file.DurationMs)
						: (stored >= PlaybackResumePolicy.MinResumeMs ? stored : 0);
				}

				MediaTrackPreference? savedTrackPref = _rememberTrackPreferences && _playlistDatabase != null
					? await _playlistDatabase.GetTrackPreferenceAsync(file.FilePath).ConfigureAwait(true)
					: null;

				if (!string.Equals(_lastPlayedToolsFilePath, file.FilePath, StringComparison.OrdinalIgnoreCase))
				{
					_lastPlayedToolsFilePath = file.FilePath;
					ResetPerFilePlaybackTools();
				}
				if (savedTrackPref != null)
				{
					_audioDelayMs = PlaybackDelayPolicy.Clamp(savedTrackPref.AudioDelayMs);
					_subtitleDelayMs = PlaybackDelayPolicy.Clamp(savedTrackPref.SubtitleDelayMs);
					UpdatePlaybackToolsStatusIndicator();
				}

				var options = new List<string>();
				// Always disable LibVLC's automatic sidecar scanner so only PathValidator-checked local
				// sidecars (including language suffixes, Subs/Subtitles subfolders, and supported formats)
				// are loaded once via SubtitleFileDiscovery when AutoLoadSidecarSubtitles is enabled.
				options.Add(":no-sub-autodetect-file");
				options.AddRange(PreferredTrackLanguageHelper.BuildLibVlcMediaOptions(
					_preferredAudioLanguage,
					savedTrackPref?.HasAudioTrackPreference == true,
					_preferredSubtitleLanguage,
					savedTrackPref?.HasSubtitleTrackPreference == true || savedTrackPref?.HasExternalSubtitlePreference == true));
				if (resumeMs > 0)
				{
					options.Add($":start-time={(resumeMs / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
				}
				options.AddRange(VlcMediaOptions.GetDeinterlaceOptions(_pictureAdjustments.DeinterlaceMode));
				var volume = startSilently ? 0 : VolumeToSend;
				var rate = _playbackRate;
				_activeMediaOrientation = mediaOrientation;
				bool needsTransformRestart = _libVLC != null && _runningVlcTransform != NeededVlcTransform;
				if (needsTransformRestart
					|| (_pictureAdjustments.DeinterlaceMode == VideoDeinterlaceMode.Auto
						&& _playbackBackend is LibVlcPlaybackBackend pinnedVlc
						&& pinnedVlc.IsDeinterlacePinnedOnPlayer))
				{
					await ReinitializeLibVlcEngineAsync().ConfigureAwait(true);
				}
				var backend = _playbackBackend;
				if (backend == null) return false;
				backend.ApplyPictureAdjustments(_pictureAdjustments);
				backend.ApplyEqualizer(_equalizerSettings);
				bool hasSoundDeviceChanged = await LookForSoundDeviceAsync().ConfigureAwait(true);
				backend.SoundDeviceId = SoundDeviceIdToUse;

				// Run OpenAndPlay on a background thread to avoid UI freezing on unmanaged I/O.
				var started = await Task.Run(() => backend.OpenAndPlay(file.FilePath, options, rate, volume)).ConfigureAwait(true);
				if (!started)
				{
					return false;
				}

				_activeMediaFilePath = file.FilePath;
				_activeMediaOpenedUtc = DateTime.UtcNow;
				_activeMediaGeneration++;
				_activeMediaFingerprint = contentFingerprint;
				_activeMediaLegacyFingerprint = legacyFingerprint;
				_activeTrackPreference = savedTrackPref;
				_hasActiveTrackPreferenceChanges = false;
				BeginPendingTrackPreferences(savedTrackPref, _activeMediaGeneration);
				_attachedSidecarSubtitlePaths.Clear();
				_pendingSidecarSubtitlePaths = _autoLoadSidecarSubtitles
					? PreferredTrackLanguageHelper.OrderSidecarsByLanguage(
						SubtitleFileDiscovery.FindMatchingSidecars(file.FilePath, _extraSubtitleFolders),
						file.FilePath,
						_preferredSubtitleLanguage)
					: null;
				backend.SubtitleDelayUs = _subtitleDelayMs * 1000L;
				backend.AudioDelayUs = _audioDelayMs * 1000L;
				TryApplyPendingTrackPreferences();
				TryAttachPendingSidecarSubtitles();
				TryApplyPendingTrackPreferences();
				_lastKnownPositionMs = resumeMs;
				_lastKnownDurationMs = file.DurationMs;
				_pendingPositionIsExplicit = isExplicitStart && resumeMs > 0;
				Interlocked.Exchange(ref _pendingResumePositionMs, resumeMs);
				_lastPositionSavedTick = Environment.TickCount64;

				lock (_stateLock)
				{
					_currentIndex = index;
					_currentlyPlayingVideoName = file.Filename;
					if (_shuffleMode == ShuffleMode.All && _shuffledIndices.Count > 0)
					{
						_shuffledPosition = _shuffledIndices.IndexOf(index);
					}
				}
				TryApplyPendingResumePosition();
				SyncChaptersMenuVisibility();
				await RefreshActiveBookmarksAsync(file.FilePath).ConfigureAwait(true);
				SetStatus(resumeMs > 0
					? UiStrings.Format("Status_Resuming", file.Filename, VideoFileInfo.FormatTime(resumeMs))
					: UiStrings.Format("Status_PlayingFile", file.Filename));
				if (hasSoundDeviceChanged) TellAboutSoundDevice();
				UpdateWindowTitle();
				ResetPlaybackUiCache();
				HighlightCurrentPlayingItem(reveal: true);
				OnPlaybackStartedForFaceAnalysis();
				UpdatePlayerState(PlayerState.Playing);
				return true;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Play failed: {ex.Message}");
				return false;
			}
		}

		private void OnBackendPlayingStarted()
		{
			if (_isStoppingMedia) return;
			ClearPausedFrameStepOffset();
			if (_pictureAdjustments.HasColorAdjustments)
			{
				_playbackBackend?.ApplyPictureAdjustments(_pictureAdjustments);
			}
			ApplyVideoScaling();
			if (_playbackBackend != null)
			{
				_playbackBackend.SubtitleDelayUs = _subtitleDelayMs * 1000L;
				_playbackBackend.AudioDelayUs = _audioDelayMs * 1000L;
			}
			TryApplyPendingTrackPreferences();
			TryAttachPendingSidecarSubtitles();
			TryApplyPendingTrackPreferences();
			TryApplyPendingResumePosition();
			SyncChaptersMenuVisibility();
		}

		private void OnBackendLengthResolved()
		{
			if (_isStoppingMedia) return;
			TryApplyPendingTrackPreferences();
			TryApplyPendingResumePosition();
			SyncChaptersMenuVisibility();
			SyncSeekBarBookmarkMarkers();
		}

		private void TryApplyPendingResumePosition()
		{
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia) return;
			long pending = Interlocked.Read(ref _pendingResumePositionMs);
			if (pending <= 0) return;

			var length = GetPlaybackLengthMs();
			if (length <= 0) return;

			if (Interlocked.CompareExchange(ref _pendingResumePositionMs, 0, pending) != pending) return;
			bool isExplicit = _pendingPositionIsExplicit;
			_pendingPositionIsExplicit = false;

			if (isExplicit)
			{
				long target = Math.Clamp(pending, 0L, length);
				if (Math.Abs(backend.Time - target) > 250)
				{
					backend.Time = target;
				}
				_lastKnownPositionMs = target;
				_lastKnownDurationMs = length;
				UpdatePlaybackUi();
				return;
			}

			if (!PlaybackResumePolicy.ShouldResume(pending, length)) return;
			if (Math.Abs(backend.Time - pending) > 1500)
			{
				ClearPausedFrameStepOffset();
				backend.Time = pending;
			}
			_lastKnownPositionMs = pending;
			_lastKnownDurationMs = length;
			UpdatePlaybackUi();
		}

		private void PersistActivePlaybackPositionSync()
		{
			var path = _activeMediaFilePath;
			if (string.IsNullOrWhiteSpace(path) || _playlistDatabase == null) return;
			var backend = _playbackBackend;
			long pos = GetPositionToKeepMs(backend);
			long backendLength = backend != null && backend.HasMedia ? GetPlaybackLengthMs() : 0;
			long dur = backendLength > 0 ? backendLength : _lastKnownDurationMs;
			_playlistDatabase.SavePlaybackPositionSync(path, pos, dur, _activeMediaFingerprint, _activeMediaOpenedUtc);
		}

		private void PersistActiveTrackPreferenceSync()
		{
			if (!_rememberTrackPreferences || !_hasActiveTrackPreferenceChanges || _activeTrackPreference == null || _playlistDatabase == null || string.IsNullOrWhiteSpace(_activeMediaFilePath))
			{
				return;
			}
			_playlistDatabase.SaveTrackPreferenceSync(_activeTrackPreference);
		}

		private void BeginPendingTrackPreferences(MediaTrackPreference? savedPref, long generation)
		{
			ClearPendingTrackPreferences();
			bool hasExt = savedPref?.HasExternalSubtitlePreference == true;
			bool hasSub = savedPref?.HasSubtitleTrackPreference == true;
			bool hasAudio = savedPref?.HasAudioTrackPreference == true;
			string? prefAudio = !hasAudio && !string.IsNullOrWhiteSpace(_preferredAudioLanguage) ? _preferredAudioLanguage : null;
			string? prefSub = !hasSub && !hasExt && !string.IsNullOrWhiteSpace(_preferredSubtitleLanguage) ? _preferredSubtitleLanguage : null;
			if (!hasAudio && !hasSub && !hasExt && prefAudio == null && prefSub == null) return;
			_pendingTrackPrefGeneration = generation;
			_pendingTrackPref = (hasAudio || hasSub || hasExt) ? savedPref : null;
			_pendingAudioTrackRestore = hasAudio;
			_pendingExternalSubtitleRestore = hasExt;
			_pendingSubtitleTrackRestore = hasSub && !hasExt;
			_pendingPreferredAudioLanguage = prefAudio;
			_pendingPreferredSubtitleLanguage = prefSub;
			_pendingAudioApplyAttempts = 0;
			_pendingSubtitleApplyAttempts = 0;
		}

		private void ClearPendingTrackPreferences()
		{
			_pendingTrackPrefGeneration = 0;
			_pendingTrackPref = null;
			_pendingAudioTrackRestore = false;
			_pendingSubtitleTrackRestore = false;
			_pendingExternalSubtitleRestore = false;
			_pendingPreferredAudioLanguage = null;
			_pendingPreferredSubtitleLanguage = null;
			_pendingAudioApplyAttempts = 0;
			_pendingSubtitleApplyAttempts = 0;
		}

		private void FinalizePendingTrackPreferencesIfComplete()
		{
			if (!_pendingAudioTrackRestore && !_pendingSubtitleTrackRestore && !_pendingExternalSubtitleRestore)
			{
				_pendingTrackPref = null;
			}
		}

		private bool ShouldSuppressSidecarAutoSelect() =>
			(_pendingTrackPref != null &&
			 _pendingTrackPrefGeneration == _activeMediaGeneration &&
			 (_pendingSubtitleTrackRestore || _pendingExternalSubtitleRestore)) ||
			(_pendingTrackPrefGeneration == _activeMediaGeneration &&
			 string.Equals(_pendingPreferredSubtitleLanguage, PreferredTrackLanguageHelper.OffCode, StringComparison.Ordinal)) ||
			_preferredSubtitleAppliedGeneration == _activeMediaGeneration ||
			(_activeTrackPreference != null &&
			 (_activeTrackPreference.HasSubtitleTrackPreference || _activeTrackPreference.HasExternalSubtitlePreference));

		private void TryApplyPendingTrackPreferences()
		{
			if (_isStoppingMedia) return;
			if (_pendingTrackPrefGeneration != _activeMediaGeneration) return;
			var pref = _pendingTrackPref;
			bool hasAnyPending = pref != null || _pendingPreferredAudioLanguage != null || _pendingPreferredSubtitleLanguage != null;
			if (!hasAnyPending) return;
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia) return;

			if (_pendingAudioTrackRestore && pref != null)
			{
				var audioTracks = backend.GetAudioTracks();
				int? targetAudioId = MediaTrackSelectionHelper.ResolveTrackId(
					audioTracks, pref.AudioTrackId, pref.AudioTrackIndex, pref.AudioTrackName);
				bool hasPositiveAudioTracks = audioTracks.Any(t => t.Id >= 0);
				if (targetAudioId.HasValue && targetAudioId.Value < 0)
				{
					if (hasPositiveAudioTracks || (backend.IsPlaying && ++_pendingAudioApplyAttempts >= 8))
					{
						backend.AudioTrackId = -1;
						if (backend.AudioTrackId < 0 || _pendingAudioApplyAttempts >= 40)
						{
							_pendingAudioTrackRestore = false;
						}
						else
						{
							_pendingAudioApplyAttempts++;
						}
					}
				}
				else if (targetAudioId.HasValue)
				{
					if (backend.AudioTrackId != targetAudioId.Value)
					{
						backend.AudioTrackId = targetAudioId.Value;
						backend.AudioDelayUs = _audioDelayMs * 1000L;
					}
					if (backend.AudioTrackId == targetAudioId.Value)
					{
						_pendingAudioTrackRestore = false;
					}
					else if (hasPositiveAudioTracks && ++_pendingAudioApplyAttempts >= 40)
					{
						_pendingAudioTrackRestore = false;
					}
				}
				else if (backend.IsPlaying && hasPositiveAudioTracks && ++_pendingAudioApplyAttempts >= 40)
				{
					_pendingAudioTrackRestore = false;
				}
			}

			if (_pendingExternalSubtitleRestore && pref != null)
			{
				if (!SubtitleFileDiscovery.TryValidateLocalSubtitlePath(pref.ExternalSubtitlePath, out var validExt) ||
					!System.IO.File.Exists(validExt))
				{
					_pendingExternalSubtitleRestore = false;
				}
				else if (_attachedSidecarSubtitlePaths.Contains(validExt, StringComparer.OrdinalIgnoreCase))
				{
					var subTracks = backend.GetSubtitleTracks();
					int? targetExtId = MediaTrackSelectionHelper.ResolveTrackId(
						subTracks, savedId: null, savedIndex: null, savedName: System.IO.Path.GetFileName(validExt));
					if (targetExtId.HasValue && targetExtId.Value >= 0)
					{
						if (backend.SubtitleTrackId != targetExtId.Value)
						{
							backend.SubtitleTrackId = targetExtId.Value;
							backend.SubtitleDelayUs = _subtitleDelayMs * 1000L;
						}
						if (backend.SubtitleTrackId == targetExtId.Value || ++_pendingSubtitleApplyAttempts >= 40)
						{
							_pendingExternalSubtitleRestore = false;
							_pendingSubtitleTrackRestore = false;
						}
					}
					else if (backend.IsPlaying && ++_pendingSubtitleApplyAttempts >= 40)
					{
						_pendingExternalSubtitleRestore = false;
					}
				}
				else if (backend.AddSubtitleFile(validExt, select: true))
				{
					_attachedSidecarSubtitlePaths.Add(validExt);
					_pendingSidecarSubtitlePaths?.RemoveAll(p => string.Equals(p, validExt, StringComparison.OrdinalIgnoreCase));
					_pendingExternalSubtitleRestore = false;
					_pendingSubtitleTrackRestore = false;
					backend.SubtitleDelayUs = _subtitleDelayMs * 1000L;
				}
				else if (backend.IsPlaying && ++_pendingSubtitleApplyAttempts >= 40)
				{
					_pendingExternalSubtitleRestore = false;
				}
			}

			if (_pendingSubtitleTrackRestore && !_pendingExternalSubtitleRestore && pref != null)
			{
				var subTracks = backend.GetSubtitleTracks();
				int? targetSubId = MediaTrackSelectionHelper.ResolveTrackId(
					subTracks, pref.SubtitleTrackId, pref.SubtitleTrackIndex, pref.SubtitleTrackName);
				bool hasPositiveSubTracks = subTracks.Any(t => t.Id >= 0);
				if (targetSubId.HasValue && targetSubId.Value < 0)
				{
					if (hasPositiveSubTracks)
					{
						backend.SubtitleTrackId = -1;
						if (backend.SubtitleTrackId < 0 || ++_pendingSubtitleApplyAttempts >= 40)
						{
							_pendingSubtitleTrackRestore = false;
						}
					}
					else if (backend.IsPlaying && ++_pendingSubtitleApplyAttempts >= 8)
					{
						backend.SubtitleTrackId = -1;
						_pendingSubtitleTrackRestore = false;
					}
				}
				else if (targetSubId.HasValue)
				{
					if (backend.SubtitleTrackId != targetSubId.Value)
					{
						backend.SubtitleTrackId = targetSubId.Value;
						backend.SubtitleDelayUs = _subtitleDelayMs * 1000L;
					}
					if (backend.SubtitleTrackId == targetSubId.Value)
					{
						_pendingSubtitleTrackRestore = false;
					}
					else if (hasPositiveSubTracks && ++_pendingSubtitleApplyAttempts >= 40)
					{
						_pendingSubtitleTrackRestore = false;
					}
				}
				else if (backend.IsPlaying && hasPositiveSubTracks && ++_pendingSubtitleApplyAttempts >= 40)
				{
					_pendingSubtitleTrackRestore = false;
				}
			}

			if (!_pendingAudioTrackRestore && !string.IsNullOrWhiteSpace(_pendingPreferredAudioLanguage))
			{
				var audioTracks = backend.GetAudioTracks();
				int? targetAudioId = PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(audioTracks, _pendingPreferredAudioLanguage, allowOff: false);
				bool hasPositiveAudioTracks = audioTracks.Any(t => t.Id >= 0);
				if (targetAudioId.HasValue)
				{
					if (backend.AudioTrackId != targetAudioId.Value)
					{
						backend.AudioTrackId = targetAudioId.Value;
					}
					if (backend.AudioTrackId == targetAudioId.Value || ++_pendingAudioApplyAttempts >= 40)
					{
						_pendingPreferredAudioLanguage = null;
					}
				}
				else if (backend.IsPlaying && hasPositiveAudioTracks && ++_pendingAudioApplyAttempts >= 40)
				{
					_pendingPreferredAudioLanguage = null;
				}
			}

			if (!_pendingSubtitleTrackRestore && !_pendingExternalSubtitleRestore && !string.IsNullOrWhiteSpace(_pendingPreferredSubtitleLanguage))
			{
				var subTracks = backend.GetSubtitleTracks();
				int? targetSubId = PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(subTracks, _pendingPreferredSubtitleLanguage, allowOff: true);
				bool hasPositiveSubTracks = subTracks.Any(t => t.Id >= 0);
				if (targetSubId.HasValue && targetSubId.Value < 0)
				{
					if (hasPositiveSubTracks)
					{
						backend.SubtitleTrackId = -1;
						if (backend.SubtitleTrackId < 0 || ++_pendingSubtitleApplyAttempts >= 40)
						{
							_pendingPreferredSubtitleLanguage = null;
						}
					}
					else if (backend.IsPlaying && ++_pendingSubtitleApplyAttempts >= 8)
					{
						backend.SubtitleTrackId = -1;
						_pendingPreferredSubtitleLanguage = null;
					}
				}
				else if (targetSubId.HasValue)
				{
					if (backend.SubtitleTrackId != targetSubId.Value)
					{
						backend.SubtitleTrackId = targetSubId.Value;
					}
					if (backend.SubtitleTrackId == targetSubId.Value || ++_pendingSubtitleApplyAttempts >= 40)
					{
						_pendingPreferredSubtitleLanguage = null;
					}
				}
				else if (backend.IsPlaying && hasPositiveSubTracks && ++_pendingSubtitleApplyAttempts >= 40)
				{
					_pendingPreferredSubtitleLanguage = null;
				}
				if (targetSubId.HasValue && _pendingPreferredSubtitleLanguage == null)
				{
					_preferredSubtitleAppliedGeneration = _activeMediaGeneration;
				}
			}

			FinalizePendingTrackPreferencesIfComplete();
		}

		private void RecordAndPersistAudioTrackPreference(int trackId)
		{
			if (!_rememberTrackPreferences) return;
			var backend = _playbackBackend;
			if (backend == null || string.IsNullOrWhiteSpace(_activeMediaFilePath)) return;
			var (id, index, name) = MediaTrackSelectionHelper.CaptureTrackSelection(backend.GetAudioTracks(), trackId);
			UpdateAndPersistTrackPreference(p => p with
			{
				AudioTrackId = id,
				AudioTrackIndex = index,
				AudioTrackName = name,
				AudioDelayMs = _audioDelayMs
			});
		}

		private void RecordAndPersistSubtitleTrackPreference(int trackId)
		{
			if (!_rememberTrackPreferences) return;
			var backend = _playbackBackend;
			if (backend == null || string.IsNullOrWhiteSpace(_activeMediaFilePath)) return;
			var (id, index, name) = MediaTrackSelectionHelper.CaptureTrackSelection(backend.GetSubtitleTracks(), trackId);
			UpdateAndPersistTrackPreference(p =>
			{
				string extPath = p.ExternalSubtitlePath;
				if (id < 0 || string.IsNullOrWhiteSpace(extPath) ||
					!string.Equals(System.IO.Path.GetFileName(extPath), name, StringComparison.OrdinalIgnoreCase))
				{
					extPath = string.Empty;
				}
				return p with
				{
					SubtitleTrackId = id,
					SubtitleTrackIndex = index,
					SubtitleTrackName = name,
					ExternalSubtitlePath = extPath,
					SubtitleDelayMs = _subtitleDelayMs
				};
			});
		}

		private void RecordAndPersistExternalSubtitlePreference(string normalizedPath)
		{
			if (!_rememberTrackPreferences) return;
			if (string.IsNullOrWhiteSpace(_activeMediaFilePath)) return;
			UpdateAndPersistTrackPreference(p => p with
			{
				SubtitleTrackId = null,
				SubtitleTrackIndex = null,
				SubtitleTrackName = string.Empty,
				ExternalSubtitlePath = normalizedPath,
				SubtitleDelayMs = _subtitleDelayMs
			});
		}

		private void RecordAndPersistDelayPreferences()
		{
			if (!_rememberTrackPreferences) return;
			if (string.IsNullOrWhiteSpace(_activeMediaFilePath)) return;
			UpdateAndPersistTrackPreference(p => p with
			{
				AudioDelayMs = _audioDelayMs,
				SubtitleDelayMs = _subtitleDelayMs
			});
		}

		private void UpdateAndPersistTrackPreference(Func<MediaTrackPreference, MediaTrackPreference> mutator)
		{
			if (!_rememberTrackPreferences) return;
			var path = _activeMediaFilePath;
			if (string.IsNullOrWhiteSpace(path)) return;
			var fp = _activeMediaFingerprint ?? string.Empty;
			var current = _activeTrackPreference ?? new MediaTrackPreference(
				path,
				AudioTrackId: null,
				AudioTrackIndex: null,
				AudioTrackName: string.Empty,
				SubtitleTrackId: null,
				SubtitleTrackIndex: null,
				SubtitleTrackName: string.Empty,
				ExternalSubtitlePath: string.Empty,
				AudioDelayMs: _audioDelayMs,
				SubtitleDelayMs: _subtitleDelayMs,
				UpdatedUtc: DateTime.UtcNow.ToString("O"),
				ContentFingerprint: fp);
			var updated = mutator(current) with
			{
				FilePath = path,
				UpdatedUtc = DateTime.UtcNow.ToString("O"),
				ContentFingerprint = !string.IsNullOrEmpty(fp) ? fp : current.ContentFingerprint
			};
			_activeTrackPreference = updated;
			_hasActiveTrackPreferenceChanges = true;
			_ = SaveTrackPreferenceInBackgroundAsync(updated);
		}

		private async Task SaveTrackPreferenceInBackgroundAsync(MediaTrackPreference preference)
		{
			if (_playlistDatabase == null) return;
			try
			{
				await _playlistDatabase.SaveTrackPreferenceAsync(preference).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Failed to save track preference for {preference.FilePath}: {ex.Message}");
			}
		}

		private async Task SavePlaybackPositionAsync(string filePath, long positionMs, long durationMs, string? contentFingerprint = null, bool reachedEnd = false)
		{
			if (_playlistDatabase == null || _isRelinkingPaths || string.IsNullOrWhiteSpace(filePath)) return;
			var entry = await _playlistDatabase.SavePlaybackPositionAsync(filePath, positionMs, durationMs, contentFingerprint ?? _activeMediaFingerprint, reachedEnd, _activeMediaOpenedUtc).ConfigureAwait(true);
			if (entry is { } known) NoteWatchEntry(filePath, known);
		}

		[System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
		internal bool SkipFileExistenceCheckForTests { get; set; }

		private async Task StopAndDisposeCurrentMediaAsync(bool clearSavedPosition = false)
		{
			var backend = _playbackBackend;
			if (backend == null) return;
			bool hadMedia = backend.HasMedia;
			var outgoingPath = _activeMediaFilePath;
			var outgoingFingerprint = _activeMediaFingerprint;
			var outgoingTrackPref = _activeTrackPreference;
			bool outgoingTrackPrefDirty = _hasActiveTrackPreferenceChanges;
			long outgoingPos = GetPositionToKeepMs(backend);
			long backendLength = hadMedia ? GetPlaybackLengthMs() : 0;
			long outgoingDur = backendLength > 0 ? backendLength : _lastKnownDurationMs;
			_activeMediaFilePath = null;
			_activeMediaGeneration++;
			_activeMediaFingerprint = null;
			_activeMediaLegacyFingerprint = null;
			_activeTrackPreference = null;
			_hasActiveTrackPreferenceChanges = false;
			ClearPendingTrackPreferences();
			_lastKnownPositionMs = 0;
			_lastKnownDurationMs = 0;
			_pendingPositionIsExplicit = false;
			Interlocked.Exchange(ref _pendingResumePositionMs, 0);

			PlayerState playerState;
			lock (_stateLock)
			{
				_currentlyPlayingVideoName = null;
				playerState = _playerState;
			}
			if (!string.IsNullOrWhiteSpace(outgoingPath) && hadMedia)
			{
				await SavePlaybackPositionAsync(outgoingPath, clearSavedPosition ? 0 : outgoingPos, outgoingDur, outgoingFingerprint).ConfigureAwait(true);
				if (outgoingTrackPrefDirty && outgoingTrackPref != null && _playlistDatabase != null)
				{
					await _playlistDatabase.SaveTrackPreferenceAsync(outgoingTrackPref).ConfigureAwait(true);
				}
			}
			if (!hadMedia)
			{
				UiHelpers.SafeInvoke(this, SyncChaptersMenuVisibility, "ClearChaptersVisibility");
				return;
			}

			var shouldStop =
				backend.IsPlaying ||
				playerState == PlayerState.Playing ||
				playerState == PlayerState.Paused ||
				playerState == PlayerState.Buffering ||
				playerState == PlayerState.Opening ||
				playerState == PlayerState.Seeking;

			OnPlaybackStoppedForFaceAnalysis();

			// Prevent UI-thread timers and posted LibVLC callbacks from calling back into LibVLC
			// while Stop() tears down the native video output window on a worker thread (avoids AB-BA deadlock).
			_isStoppingMedia = true;
			UiHelpers.SafeInvoke(this, () => _uiTimer?.Stop(), "PauseUiTimerForStop");
			try
			{
				try
				{
					if (shouldStop)
					{
						await Task.Run(() =>
						{
							try { backend.Stop(); } catch (Exception ex) { Logger.Log(Logger.Level.Debug, $"Media stop: {ex.Message}"); }
						}).ConfigureAwait(false);
					}
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Warning, $"Stop media failed: {ex.Message}");
				}

				await Task.Run(() =>
				{
					try { backend.DetachAndDisposeMedia(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose media: {ex.Message}"); }
				}).ConfigureAwait(false);
			}
			finally
			{
				_isStoppingMedia = false;
			}

			UiHelpers.SafeInvoke(this, () =>
			{
				SyncChaptersMenuVisibility();
				UpdateWindowTitle();
				ResetPlaybackUiCache();
				UpdatePlayerState(PlayerState.Stopped);
			}, "StopPlaybackUi");
		}

		private void UpdateWindowTitle()
		{
			UiHelpers.SafeInvoke(this, () =>
			{
				string title = Constants.AppName;
				if (!string.IsNullOrWhiteSpace(_currentlyPlayingVideoName))
				{
					title = $"{_currentlyPlayingVideoName} - {Constants.AppName}";
				}
				Text = title;
			}, "UpdateWindowTitle");
		}

		private bool IsTransportPlaying()
		{
			var backend = _playbackBackend;
			if (backend == null || _isStoppingMedia) return false;
			PlayerState state;
			lock (_stateLock) state = _playerState;
			return TransportButtonState.ShouldShowPauseIcon(backend.IsPlaying, state);
		}

		private void SyncPlayPauseButtonIcon()
		{
			if (_isStoppingMedia) return;
			UiHelpers.SafeInvoke(this, () =>
			{
				if (_isStoppingMedia) return;
				var desiredPlayIcon = IsTransportPlaying() ? IconType.Pause : IconType.Play;
				if (_currentPlayIcon == desiredPlayIcon) return;
				ApplyPlayPauseIcon(desiredPlayIcon);
			}, "SyncPlayPauseButtonIcon");
		}

		/// <summary>Shows play or pause on the primary button, with a matching tooltip and accessible name.</summary>
		private void ApplyPlayPauseIcon(IconType icon)
		{
			_currentPlayIcon = icon;
			ApplyButtonIcon(_playPauseButton, icon);
			var label = icon == IconType.Pause ? UiStrings.Get("Transport_Pause") : UiStrings.Get("Transport_Play");
			_playPauseButton.AccessibleName = label;
			_toolTip.SetToolTip(_playPauseButton, UiStrings.Format("Transport_Tooltip_PlayPauseFmt", label));
		}

		private long GetPlaybackLengthMs()
		{
			var backend = _playbackBackend;
			if (backend != null)
			{
				var length = backend.Length;
				if (length > 0) return length;
				var mediaDuration = backend.CurrentMediaDuration;
				if (mediaDuration > 0) return mediaDuration;
			}

			lock (_stateLock)
			{
				if (_currentIndex >= 0 && _currentIndex < _playlist.Count)
				{
					var durationMs = _playlist[_currentIndex].DurationMs;
					if (durationMs > 0) return durationMs;
				}
			}

			return 0;
		}

		private long GetPlaybackTimeMs()
		{
			var backend = _playbackBackend;
			if (backend == null) return 0;
			var time = backend.Time;
			var clamped = time > 0 ? time : 0;
			if (Volatile.Read(ref _hasPausedFrameStepTarget))
			{
				if (!backend.IsPlaying)
				{
					Volatile.Write(ref _awaitingFrameStepPause, false);
				}
				else if (!Volatile.Read(ref _awaitingFrameStepPause))
				{
					ClearPausedFrameStepOffset();
					return clamped;
				}

				long target = Interlocked.Read(ref _pausedFrameStepTargetMs);
				var len = GetPlaybackLengthMs();
				long effective = Volatile.Read(ref _pausedTargetIsSeek) ? target : Math.Max(clamped, target);
				return len > 0 ? Math.Min(len, effective) : effective;
			}
			return clamped;
		}

		private void SetElapsedTimeLabel(long timeMs)
		{
			var timeText = VideoFileInfo.FormatTime(timeMs);
			if (string.Equals(timeText, _lastTimeLabelText, StringComparison.Ordinal)) return;
			_timeLabel.Text = timeText;
			_lastTimeLabelText = timeText;
		}

		private void SetDurationLabel(long lengthMs)
		{
			var durationText = VideoFileInfo.FormatTime(lengthMs);
			if (string.Equals(durationText, _lastDurationLabelText, StringComparison.Ordinal)) return;
			_durationLabel.Text = durationText;
			_lastDurationLabelText = durationText;
		}

		private void ResetPlaybackUiCache()
		{
			_lastSeekBarValue = -1;
			_lastTimeLabelText = string.Empty;
			_lastDurationLabelText = string.Empty;
		}

		private void UpdateSeekBarAccessibleValue(long timeMs, long lengthMs)
		{
			_seekBar.SetAccessiblePlaybackPosition(timeMs, lengthMs);
		}

		private void UpdatePlaybackUi()
		{
			if (_isStoppingMedia) return;
			UiHelpers.SafeInvoke(this, () =>
			{
				if (_playbackBackend == null || _isStoppingMedia) return;
				var length = GetPlaybackLengthMs();
				var time = GetPlaybackTimeMs();
				if (_abRepeatLoop.IsActive && _playbackBackend.IsPlaying)
				{
					OnBackendTimeChangedUi(time);
				}
				if (!_isSeekBarDragging && length > 0)
				{
					var percent = Math.Min(1.0, Math.Max(0.0, (double)time / length));
					var newSeek = (int)(percent * Constants.SeekBarMaxValue);
					if (newSeek != _lastSeekBarValue)
					{
						_isUpdatingSeekBarFromTimer = true;
						try
						{
							_seekBar.Value = newSeek;
							_lastSeekBarValue = newSeek;
						}
						finally
						{
							_isUpdatingSeekBarFromTimer = false;
						}
					}
				}
				else if (!_isSeekBarDragging && _lastSeekBarValue != 0 && length <= 0 && !IsTransportPlaying())
				{
					_isUpdatingSeekBarFromTimer = true;
					try
					{
						_seekBar.Value = 0;
						_lastSeekBarValue = 0;
					}
					finally
					{
						_isUpdatingSeekBarFromTimer = false;
					}
				}

				SetElapsedTimeLabel(time);
				SetDurationLabel(length);
				UpdateSeekBarAccessibleValue(time, length);
				if (_activeFileBookmarks.Count > 0 && length > 0 && _seekBar.BookmarkDurationMsForTests != length)
				{
					_seekBar.SetBookmarkMarkers(_activeFileBookmarks, length);
				}
				if (_playbackBackend.HasMedia && !string.IsNullOrWhiteSpace(_activeMediaFilePath))
				{
					TryApplyPendingTrackPreferences();
					_lastKnownPositionMs = time;
					if (length > 0) _lastKnownDurationMs = length;
					long nowTick = Environment.TickCount64;
					if (_playbackBackend.IsPlaying && length > 0 && time > 0 && nowTick - _lastPositionSavedTick >= 5_000)
					{
						_lastPositionSavedTick = nowTick;
						_ = SavePlaybackPositionAsync(_activeMediaFilePath, time, length);
					}
				}
				SyncChaptersMenuVisibility();
				var desiredPlayIcon = IsTransportPlaying() ? IconType.Pause : IconType.Play;
				if (_currentPlayIcon != desiredPlayIcon)
				{
					ApplyPlayPauseIcon(desiredPlayIcon);
				}
				var desiredMuteIcon = GetVolumeIconType(_isMuted, _volumeBar.Value);
				if (_currentMuteIcon != desiredMuteIcon)
				{
					SyncMuteButtonImage();
				}

				SyncWindowsMediaControls();
				SyncPlaybackUiTimer();
			}, "UpdatePlaybackUi");
		}

		private Font? _nowPlayingFont;

		/// <summary>Marks the now-playing row with a bold, accent-tinted style. The selection is left to the
		/// user; <paramref name="reveal"/> scrolls the row into view when playback moves to a new file.</summary>
		private void HighlightCurrentPlayingItem(bool reveal = false)
		{
			if (InvokeRequired)
			{
				UiHelpers.SafeInvoke(this, () => HighlightCurrentPlayingItem(reveal), "HighlightCurrentPlayingItem");
				return;
			}
			SyncWindowsMediaControls();

			string? currentFilePath = null;
			lock (_stateLock)
			{
				if (_currentIndex >= 0 && _currentIndex < _playlist.Count)
				{
					currentFilePath = _playlist[_currentIndex].FilePath;
				}
			}

			if (!string.IsNullOrWhiteSpace(currentFilePath) && (_nowPlayingFont == null || !_nowPlayingFont.Size.Equals(_playlistView.Font.Size)))
			{
				_nowPlayingFont?.Dispose();
				_nowPlayingFont = new Font(_playlistView.Font, FontStyle.Bold);
			}

			Color backColor;
			Color foreColor;
			if (_themeColors.IsHighContrast)
			{
				backColor = _themeColors.Highlight;
				foreColor = _themeColors.HighlightText;
			}
			else
			{
				backColor = ThemeManager.Blend(_themeColors.ListBackground, _themeColors.Accent, 0.28f);
				foreColor = _playlistView.ForeColor;
			}

			_playlistView.SetNowPlayingStyle(currentFilePath, _nowPlayingFont, backColor, foreColor, reveal);
		}


		private void SeekBar_MouseDown(object? sender, MouseEventArgs e)
		{
			if (_playbackBackend == null) return;
			HideSeekPreview();
			_isSeekBarDragging = true;
			_seekBar.Capture = true;
			_lastSeekDragClientX = e.X;
			UpdateSeekBarValueFromMouse(e.X);
			ApplySeekFromTrackBar(force: true);
			ShowSeekDragTooltip(e.X);
		}

		private void SeekBar_MouseMove(object? sender, MouseEventArgs e)
		{
			if (_isSeekBarDragging)
			{
				_lastSeekDragClientX = e.X;
				UpdateSeekBarValueFromMouse(e.X);
				ApplySeekFromTrackBar(force: false);
				ShowSeekDragTooltip(e.X);
				return;
			}

			if ((e.Button & MouseButtons.Left) != 0)
			{
				HideSeekPreview();
				return;
			}

			HandleSeekBarHoverMove(e.X);
		}

		private void SeekBar_MouseLeave(object? sender, EventArgs e)
		{
			_isMouseOverSeekBar = false;
			if (!_keyboardSeekPreviewMs.HasValue)
			{
				HideSeekPreview();
			}
		}

		private void SeekBar_LostFocus(object? sender, EventArgs e)
		{
			if (_keyboardSeekPreviewMs.HasValue)
			{
				HideSeekPreview();
			}
		}

		internal SeekPreviewForm? SeekPreviewFormForTests => _seekPreviewForm;
		internal SeekPreviewService? SeekPreviewServiceForTests => _seekPreviewService;
		internal long? KeyboardSeekPreviewMsForTests => _keyboardSeekPreviewMs;
		internal string? FindSeekPreviewChapterNameForTests(long timeMs) => FindSeekPreviewChapterName(timeMs);
		[System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
		internal Func<string?>? ResolveFfmpegPathForTests { get; set; }

		private bool HasFfmpegForSeekPreview()
		{
			var path = ResolveFfmpegPathForTests != null
				? ResolveFfmpegPathForTests()
				: FfmpegBinaryResolver.GetFfmpegPath();
			return !string.IsNullOrWhiteSpace(path);
		}

		internal void SetSeekPreviewServiceForTests(SeekPreviewService? service)
		{
			_seekPreviewService?.Dispose();
			_seekPreviewService = service;
		}

		internal void TriggerSeekHoverMoveForTests(int clientX) => HandleSeekBarHoverMove(clientX);

		internal async Task TriggerSeekHoverAndWaitPictureForTestsAsync(int clientX)
		{
			HandleSeekBarHoverMove(clientX);
			_seekHoverDwellTimer?.Stop();
			await RequestSeekPreviewPictureAsync(_pendingHoverClientX, _pendingHoverTimeMs, _pendingHoverName, isKeyboard: false).ConfigureAwait(true);
		}

		internal bool IsSeekPreviewVisible =>
			(_seekPreviewForm != null && !_seekPreviewForm.IsDisposed && _seekPreviewForm.Visible) ||
			_keyboardSeekPreviewMs.HasValue;

		private void EnsureSeekPreviewComponents()
		{
			if (_seekPreviewService == null && _thumbnailCache != null)
			{
				_seekPreviewService = new SeekPreviewService(_thumbnailCache);
			}
			if (_seekPreviewForm == null || _seekPreviewForm.IsDisposed)
			{
				_seekPreviewForm = new SeekPreviewForm { Owner = this };
				_seekPreviewForm.ApplyTheme(_themeColors);
			}
		}

		private string? FindSeekPreviewChapterName(long timeMs)
		{
			if (_seekPreviewChapters.Generation != _activeMediaGeneration || _seekPreviewChapters.Chapters.Count == 0)
			{
				_seekPreviewChapters = (_activeMediaGeneration, _playbackBackend!.GetChapters());
			}
			return SeekPreviewMath.FindChapterName(_seekPreviewChapters.Chapters, timeMs);
		}

		private bool CanKeepSeekPreviewPicture(long timeMs) =>
			_shownSeekPreview is { } shown &&
			string.Equals(shown.Path, _activeMediaFilePath, StringComparison.OrdinalIgnoreCase) &&
			SeekPreviewMath.CanKeepPicture(shown.PlaceMs, shown.PictureTimeMs, timeMs) &&
			_seekPreviewForm!.HasPicture;

		private void HandleSeekBarHoverMove(int clientX)
		{
			if (_isClosing || _isSeekBarDragging || _playbackBackend == null || !_playbackBackend.HasMedia)
			{
				HideSeekPreview();
				return;
			}

			long length = GetPlaybackLengthMs();
			if (length <= 0)
			{
				HideSeekPreview();
				return;
			}

			_isMouseOverSeekBar = true;
			_keyboardSeekPreviewMs = null;
			_seekBar.SetKeyboardPreviewMarker(null, 0);

			long hoverTimeMs = _seekBar.ClientXToTimeMs(clientX, length);
			string? name = null;
			int anchorX = clientX;
			if (_seekBar.HitTestBookmarkMarker(clientX) is { } marker)
			{
				hoverTimeMs = marker.PositionMs;
				name = marker.Name;
				anchorX = _seekBar.TimeMsToClientX(marker.PositionMs, length);
			}
			name ??= FindSeekPreviewChapterName(hoverTimeMs);

			_pendingHoverClientX = anchorX;
			_pendingHoverTimeMs = hoverTimeMs;
			_pendingHoverName = name;

			EnsureSeekPreviewComponents();
			bool keepPicture = CanKeepSeekPreviewPicture(hoverTimeMs);
			bool hasFfmpeg = HasFfmpegForSeekPreview();

			_seekPreviewForm!.ShowPreview(
				_seekBar,
				anchorX,
				hoverTimeMs,
				picture: null,
				name,
				replacePicture: !keepPicture || !hasFfmpeg);

			if (!hasFfmpeg || string.IsNullOrWhiteSpace(_activeMediaFilePath))
			{
				_seekHoverDwellTimer?.Stop();
				return;
			}

			if (!keepPicture)
			{
				_seekPreviewService?.CancelPending();
				if (_seekHoverDwellTimer != null)
				{
					_seekHoverDwellTimer.Stop();
					_seekHoverDwellTimer.Start();
				}
			}
		}

		private async void SeekHoverDwellTimer_Tick(object? sender, EventArgs e)
		{
			_seekHoverDwellTimer?.Stop();
			if (_isClosing || _isSeekBarDragging || !_isMouseOverSeekBar || _keyboardSeekPreviewMs.HasValue) return;
			await RequestSeekPreviewPictureAsync(_pendingHoverClientX, _pendingHoverTimeMs, _pendingHoverName, isKeyboard: false).ConfigureAwait(true);
		}

		private void StepSeekPreviewMarker(int direction)
		{
			if (_isClosing || _isSeekBarDragging || _playbackBackend == null || !_playbackBackend.HasMedia) return;
			long length = GetPlaybackLengthMs();
			if (length <= 0) return;

			long baseMs = _keyboardSeekPreviewMs ?? Math.Max(0L, GetPlaybackTimeMs());
			long nextMs = SeekPreviewMath.StepMarkerMs(baseMs, length, direction);
			_keyboardSeekPreviewMs = nextMs;
			_seekBar.SetKeyboardPreviewMarker(nextMs, length);

			int anchorX = _seekBar.TimeMsToClientX(nextMs, length);
			string? bookmarkName = null;
			if (_seekBar.HitTestBookmarkMarker(anchorX) is { } marker)
			{
				bookmarkName = marker.Name;
			}
			string? name = bookmarkName ?? FindSeekPreviewChapterName(nextMs);

			EnsureSeekPreviewComponents();
			_seekHoverDwellTimer?.Stop();
			bool keepPicture = CanKeepSeekPreviewPicture(nextMs);
			bool hasFfmpeg = HasFfmpegForSeekPreview();
			_seekPreviewForm!.ShowPreview(
				_seekBar,
				anchorX,
				nextMs,
				picture: null,
				name,
				replacePicture: !keepPicture || !hasFfmpeg);

			string time = VideoFileInfo.FormatTime(nextMs);
			string announcement = bookmarkName != null
				? UiStrings.Format("SeekPreview_AnnounceBookmark", time, bookmarkName)
				: name != null
					? UiStrings.Format("SeekPreview_AnnounceChapter", time, VideoFileInfo.FormatTime(length), name)
					: UiStrings.Format("SeekPreview_AnnounceTime", time, VideoFileInfo.FormatTime(length));
			_seekBar.AnnounceAccessibilityMessage(announcement);

			if (!keepPicture && hasFfmpeg && !string.IsNullOrWhiteSpace(_activeMediaFilePath))
			{
				_ = RequestSeekPreviewPictureAsync(anchorX, nextMs, name, isKeyboard: true);
			}
		}

		private async Task CommitSeekPreviewMarkerAsync()
		{
			if (!_keyboardSeekPreviewMs.HasValue || _playbackBackend == null || !_playbackBackend.IsSeekable) return;
			long targetMs = _keyboardSeekPreviewMs.Value;
			HideSeekPreview();
			await GoToTimeMsAsync(targetMs, null, _activeMediaGeneration).ConfigureAwait(true);
		}

		private async Task RequestSeekPreviewPictureAsync(int anchorX, long timeMs, string? name, bool isKeyboard)
		{
			var filePath = _activeMediaFilePath;
			if (_isClosing || _isSeekBarDragging || string.IsNullOrWhiteSpace(filePath)) return;
			EnsureSeekPreviewComponents();
			if (_seekPreviewService == null)
			{
				_seekPreviewService = new SeekPreviewService(_thumbnailCache);
			}

			long gen = Interlocked.Increment(ref _seekPreviewRequestGen);
			var picture = await _seekPreviewService.RequestPreviewAsync(filePath, timeMs, _formCts.Token).ConfigureAwait(true);

			bool stillValid = !_isClosing &&
				!_isSeekBarDragging &&
				gen == Volatile.Read(ref _seekPreviewRequestGen) &&
				string.Equals(filePath, _activeMediaFilePath, StringComparison.OrdinalIgnoreCase) &&
				(isKeyboard ? _keyboardSeekPreviewMs.HasValue : _isMouseOverSeekBar);

			if (!stillValid || _seekPreviewForm == null || _seekPreviewForm.IsDisposed)
			{
				picture?.Dispose();
				return;
			}

			if (picture == null)
			{
				_shownSeekPreview = null;
				_seekPreviewForm.ShowPreview(_seekBar, anchorX, timeMs, picture: null, name, replacePicture: true);
				return;
			}

			_shownSeekPreview = (filePath, timeMs, picture.TimeMs);
			// The stored picture is upright. It is turned here, so that another rotation does not need another picture.
			picture.Bitmap.RotateFlip(VideoOrientationTransform.ToRotateFlipType(VideoOrientationTransform.FromUserRotation(_videoRotation)));
			_seekPreviewForm.ShowPreview(_seekBar, anchorX, timeMs, picture.Bitmap, name, replacePicture: true);
		}

		internal void HideSeekPreview()
		{
			Interlocked.Increment(ref _seekPreviewRequestGen);
			_seekHoverDwellTimer?.Stop();
			_seekPreviewService?.CancelPending();
			_keyboardSeekPreviewMs = null;
			_shownSeekPreview = null;
			if (_seekBar != null && !_seekBar.IsDisposed)
			{
				_seekBar.SetKeyboardPreviewMarker(null, 0);
			}
			if (_seekPreviewForm != null && !_seekPreviewForm.IsDisposed)
			{
				_seekPreviewForm.HidePreview();
			}
		}

		private void SeekBar_MouseUp(object? sender, MouseEventArgs e)
		{
			if (_playbackBackend == null) return;
			UpdateSeekBarValueFromMouse(e.X);
			var appliedDirectly = ApplySeekFromTrackBar(force: true);
			var finalPercent = _seekBar.Value / (float)Constants.SeekBarMaxValue;
			_isSeekBarDragging = false;
			_seekBar.Capture = false;
			_seekDragToolTip.Hide(_seekBar);
			if (!appliedDirectly)
			{
				_ = SeekToPercentAsync(finalPercent);
			}
		}

		private void SeekBar_Scroll(object? sender, EventArgs e)
		{
			if (_playbackBackend == null) return;
			if (_isSeekBarDragging)
			{
				ApplySeekFromTrackBar(force: false);
				ShowSeekDragTooltip(_lastSeekDragClientX);
				return;
			}
			// Keyboard navigation (PageUp/PageDown/Home/End) or wheel scroll on the seek slider.
			if (_isUpdatingSeekBarFromTimer) return;
			var percent = _seekBar.Value / (float)Constants.SeekBarMaxValue;
			_lastSeekBarValue = _seekBar.Value;
			var length = GetPlaybackLengthMs();
			var previewTime = length > 0 ? (long)(length * percent) : 0;
			SetElapsedTimeLabel(previewTime);
			UpdateSeekBarAccessibleValue(previewTime, length);
			_ = SeekToPercentAsync(percent);
		}

		private void SeekBar_ValueChanged(object? sender, EventArgs e)
		{
			if (_playbackBackend == null || _isSeekBarDragging || _isUpdatingSeekBarFromTimer) return;
			if (_seekBar.Value == _lastSeekBarValue) return;
			var percent = _seekBar.Value / (float)Constants.SeekBarMaxValue;
			_lastSeekBarValue = _seekBar.Value;
			var length = GetPlaybackLengthMs();
			var previewTime = length > 0 ? (long)(length * percent) : 0;
			SetElapsedTimeLabel(previewTime);
			UpdateSeekBarAccessibleValue(previewTime, length);
			_ = SeekToPercentAsync(percent);
		}

		private Task SeekToPercentAsync(float percent) =>
			RunPlaybackActionAsync(async () =>
			{
				if (_playbackBackend == null) return;
				SeekToFraction(_playbackBackend, Math.Clamp(percent, 0f, 1f));
				UpdatePlaybackUi();
				await Task.CompletedTask;
			});

		private void UpdateSeekBarValueFromMouse(int clientX)
		{
			if (_seekBar.Width <= 0) return;
			double percent = _seekBar.ClientXToFraction(clientX);
			int value = (int)Math.Round(percent * Constants.SeekBarMaxValue);
			value = Math.Clamp(value, _seekBar.Minimum, _seekBar.Maximum);
			if (_seekBar.Value != value)
			{
				_seekBar.Value = value;
			}
		}

		private bool IsPlaybackActionInProgress => _playbackSemaphore.CurrentCount == 0;

		private bool ApplySeekFromTrackBar(bool force)
		{
			var backend = _playbackBackend;
			if (backend == null || !_isSeekBarDragging) return false;

			var percent = _seekBar.Value / (float)Constants.SeekBarMaxValue;
			var length = GetPlaybackLengthMs();
			var previewTime = length > 0 ? (long)(length * percent) : 0;
			SetElapsedTimeLabel(previewTime);
			UpdateSeekBarAccessibleValue(previewTime, length);
			_lastSeekBarValue = _seekBar.Value;

			if (_isClosing) return false;

			var now = Environment.TickCount64;
			if (!force && now - _lastSeekApplyTick < Constants.SeekDragApplyIntervalMs) return false;

			// Acquire the playback semaphore without blocking the UI thread so drag seeks are strictly
			// serialized with transport actions (ARCH-R15 / App1-B6).
			bool acquired = false;
			try
			{
				acquired = _playbackSemaphore.Wait(0);
			}
			catch (ObjectDisposedException)
			{
				return false;
			}
			if (!acquired) return false;

			try
			{
				_lastSeekApplyTick = now;
				SeekToFraction(backend, percent);
				return true;
			}
			finally
			{
				try { _playbackSemaphore.Release(); } catch (ObjectDisposedException) { }
			}
		}

		private void ShowSeekDragTooltip(int clientX)
		{
			if (_playbackBackend == null) return;
			var length = GetPlaybackLengthMs();
			var timeMs = _seekBar.ClientXToTimeMs(clientX, length);
			var text = length > 0
				? $"{VideoFileInfo.FormatTime(timeMs)} / {VideoFileInfo.FormatTime(length)}"
				: VideoFileInfo.FormatTime(timeMs);
			var x = Math.Clamp(clientX, 0, Math.Max(0, _seekBar.Width - 1));
			_seekDragToolTip.Show(text, _seekBar, x, -28, 5000);
		}

		private void VolumeBar_MouseDown(object? sender, MouseEventArgs e)
		{
			_isVolumeBarDragging = true;
			_lastVolumeDragClientX = e.X;
			ShowVolumeDragTooltip(e.X);
		}

		private void VolumeBar_MouseMove(object? sender, MouseEventArgs e)
		{
			if (!_isVolumeBarDragging) return;
			_lastVolumeDragClientX = e.X;
			ShowVolumeDragTooltip(e.X);
		}

		private void VolumeBar_MouseUp(object? sender, MouseEventArgs e)
		{
			_isVolumeBarDragging = false;
			_volumeDragToolTip.Hide(_volumeBar);
		}

		private void VolumeBar_Scroll(object? sender, EventArgs e)
		{
			ShowVolumeDragTooltip(_lastVolumeDragClientX);
		}

		private void ShowVolumeDragTooltip(int clientX)
		{
			var x = Math.Clamp(clientX, 0, Math.Max(0, _volumeBar.Width - 1));
			_volumeDragToolTip.Show($"{_volumeBar.Value}%", _volumeBar, x, -28, 5000);
		}

		private void VolumeBar_MouseClick(MouseEventArgs e)
		{
			// Calculate the position clicked on the volume bar
			int clickPosition = e.X;
			int trackWidth = _volumeBar.Width;
			if (trackWidth <= 0) return;
			
			// Convert click position to volume bar value
			float percent = Math.Max(0, Math.Min(1, (float)clickPosition / trackWidth));
			int newValue = (int)(percent * (_volumeBar.Maximum - _volumeBar.Minimum)) + _volumeBar.Minimum;
			_volumeBar.Value = Math.Max(_volumeBar.Minimum, Math.Min(_volumeBar.Maximum, newValue));
		}

		private void VolumeBar_ValueChanged(object? sender, EventArgs e)
		{
			_volumeBar.SetAccessibleVolumeState(_volumeBar.Value, _isMuted);
			if (_playbackBackend == null) return;
			if (_isMuted)
			{
				_volumeBeforeMute = _volumeBar.Value;
				RequestSaveUserSettings();
				if (_isVolumeBarDragging)
				{
					ShowVolumeDragTooltip(_lastVolumeDragClientX);
				}
				return;
			}
			_playbackBackend.Volume = VolumeToSend;
			if (GetVolumeIconType(false, _volumeBar.Value) != _currentMuteIcon)
			{
				SyncMuteButtonImage();
			}
			RequestSaveUserSettings();
			if (_isVolumeBarDragging)
			{
				ShowVolumeDragTooltip(_lastVolumeDragClientX);
			}
		}

		private void ToggleMute()
		{
			if (_playbackBackend == null) return;
			SetMuted(!_isMuted);
		}

		private void SetMuted(bool muted)
		{
			if (_playbackBackend == null) return;
			if (_isMuted == muted) return;
			if (muted)
			{
				_volumeBeforeMute = _volumeBar.Value;
				_isMuted = true;
				_playbackBackend.Volume = 0;
				SetStatus(UiStrings.Get("Transport_Muted"));
			}
			else
			{
				_isMuted = false;
				_volumeBar.Value = Math.Max(_volumeBar.Minimum, Math.Min(_volumeBar.Maximum, _volumeBeforeMute));
				_playbackBackend.Volume = VolumeToSend;
				SetStatus(UiStrings.Get("Transport_Unmuted"));
			}
			_volumeBar.SetAccessibleVolumeState(_volumeBar.Value, _isMuted);
			SyncMuteButtonImage();
			RequestSaveUserSettings();
			UpdatePlaybackUi();
		}

		/// <summary>The mute button shows the volume level: muted, silent, low (under half), or high.</summary>
		internal static IconType GetVolumeIconType(bool muted, int volume) =>
			muted ? IconType.Mute
			: volume <= 0 ? IconType.VolumeOff
			: volume < 50 ? IconType.VolumeLow
			: IconType.VolumeHigh;

		private void SyncMuteButtonImage()
		{
			var icon = GetVolumeIconType(_isMuted, _volumeBar.Value);
			_currentMuteIcon = icon;
			ApplyButtonIcon(_muteButton, icon);
			var label = _isMuted ? UiStrings.Get("Transport_Unmute") : UiStrings.Get("Transport_Mute");
			_muteButton.AccessibleName = label;
			_toolTip.SetToolTip(_muteButton, UiStrings.Format("Transport_Tooltip_MuteFmt", label));
		}

		private void CycleShuffleMode()
		{
			var next = _shuffleMode switch
			{
				ShuffleMode.None => ShuffleMode.All,
				ShuffleMode.All => ShuffleMode.Random,
				_ => ShuffleMode.None
			};
			SetShuffleMode(next);
		}

		private void SetShuffleMode(ShuffleMode mode)
		{
			lock (_stateLock)
			{
				if (_shuffleMode == mode) return;
				_shuffleMode = mode;
				if (_shuffleMode == ShuffleMode.None)
				{
					_shuffledIndices.Clear();
					_shuffledPosition = -1;
				}
				else if (_shuffleMode == ShuffleMode.All)
				{
					BuildShuffledPlaylistLocked();
				}
				else
				{
					_shuffledIndices.Clear();
					_shuffledPosition = -1;
				}
			}
			SetStatus(UiStrings.Format("Transport_ShuffleStatus", DescribeShuffleMode(mode)));
			UpdateShuffleButtonImage();
			RequestSaveUserSettings();
		}

		internal static string DescribeShuffleMode(ShuffleMode mode) => mode switch
		{
			ShuffleMode.All => UiStrings.Get("Transport_ShuffleAll"),
			ShuffleMode.Random => UiStrings.Get("Transport_ShuffleRandom"),
			_ => UiStrings.Get("Common_Off")
		};

		internal static string DescribeLoopMode(LoopMode mode) => mode switch
		{
			LoopMode.One => UiStrings.Get("Transport_RepeatOne"),
			LoopMode.All => UiStrings.Get("Transport_RepeatAll"),
			_ => UiStrings.Get("Common_Off")
		};

		/// <summary>Accent color for an active mode icon, adjusted to stay legible on the control bar.</summary>
		private Color ActiveModeColor => _themeColors.IsHighContrast
			? _themeColors.Accent
			: ThemeManager.EnsureContrast(_themeColors.Accent, _themeColors.ControlBackground);

		internal static IconType GetShuffleIconType(ShuffleMode mode) =>
			mode == ShuffleMode.Random ? IconType.ShuffleRandom : IconType.Shuffle;

		/// <summary>Off shows the plain icon; on shows it in the accent color with a dot underneath.</summary>
		private void UpdateShuffleButtonImage()
		{
			ShuffleMode mode;
			lock (_stateLock) mode = _shuffleMode;
			var on = mode != ShuffleMode.None;
			_shuffleButton.ShowIndicator = on;
			ApplyButtonIcon(_shuffleButton, GetShuffleIconType(mode), on ? ActiveModeColor : null);
			var state = on ? DescribeShuffleMode(mode) : UiStrings.Get("Transport_ShuffleOff");
			_shuffleButton.AccessibleDescription = state;
			_toolTip.SetToolTip(_shuffleButton, UiStrings.Format("Transport_Tooltip_ModeClickHint", state, Environment.NewLine));
		}

		internal static IconType GetLoopIconType(LoopMode mode) =>
			mode == LoopMode.One ? IconType.RepeatOne : IconType.Repeat;

		private void SyncLoopButtonImage()
		{
			LoopMode mode;
			lock (_stateLock) mode = _loopMode;
			var on = mode != LoopMode.None;
			_loopButton.ShowIndicator = on;
			ApplyButtonIcon(_loopButton, GetLoopIconType(mode), on ? ActiveModeColor : null);
			var state = on ? DescribeLoopMode(mode) : UiStrings.Get("Transport_RepeatOff");
			_loopButton.AccessibleDescription = state;
			_toolTip.SetToolTip(_loopButton, UiStrings.Format("Transport_Tooltip_ModeClickHint", state, Environment.NewLine));
		}

		private void CycleLoopMode()
		{
			LoopMode current;
			lock (_stateLock) current = _loopMode;
			var next = current switch
			{
				LoopMode.None => LoopMode.All,
				LoopMode.All => LoopMode.One,
				_ => LoopMode.None
			};
			SetLoopMode(next);
		}

		private void SetLoopMode(LoopMode mode)
		{
			lock (_stateLock)
			{
				if (_loopMode == mode) return;
				_loopMode = mode;
			}
			SyncLoopButtonImage();
			SetStatus(UiStrings.Format("Transport_RepeatStatus", DescribeLoopMode(mode)));
			RequestSaveUserSettings();
		}

		private void MuteButton_MouseUp(object? sender, MouseEventArgs e)
		{
			if (e.Button != MouseButtons.Right) return;
			ShowMuteContextMenu(_muteButton, e.Location);
		}

		private void ShuffleButton_MouseUp(object? sender, MouseEventArgs e)
		{
			if (e.Button != MouseButtons.Right) return;
			ShowShuffleContextMenu(_shuffleButton, e.Location);
		}

		private void LoopButton_MouseUp(object? sender, MouseEventArgs e)
		{
			if (e.Button != MouseButtons.Right) return;
			ShowLoopContextMenu(_loopButton, e.Location);
		}

		private void ShowMuteContextMenu(Control anchor, Point location)
		{
			ShowModeContextMenu(anchor, location, menu =>
			{
				AddCheckedMenuItem(menu, UiStrings.Get("Transport_Unmuted"), !_isMuted, GetVolumeIconType(false, _isMuted ? _volumeBeforeMute : _volumeBar.Value), () => SetMuted(false));
				AddCheckedMenuItem(menu, UiStrings.Get("Transport_Muted"), _isMuted, IconType.Mute, () => SetMuted(true));
			});
		}

		private void ShowShuffleContextMenu(Control anchor, Point location)
		{
			ShowModeContextMenu(anchor, location, menu =>
			{
				AddCheckedMenuItem(menu, UiStrings.Get("Common_Off"), _shuffleMode == ShuffleMode.None, null, () => SetShuffleMode(ShuffleMode.None));
				AddCheckedMenuItem(menu, UiStrings.Get("Transport_ShuffleAll"), _shuffleMode == ShuffleMode.All, IconType.Shuffle, () => SetShuffleMode(ShuffleMode.All));
				AddCheckedMenuItem(menu, UiStrings.Get("Transport_ShuffleRandom"), _shuffleMode == ShuffleMode.Random, IconType.ShuffleRandom, () => SetShuffleMode(ShuffleMode.Random));
			});
		}

		private void ShowLoopContextMenu(Control anchor, Point location)
		{
			ShowModeContextMenu(anchor, location, menu =>
			{
				AddCheckedMenuItem(menu, UiStrings.Get("Common_Off"), _loopMode == LoopMode.None, null, () => SetLoopMode(LoopMode.None));
				AddCheckedMenuItem(menu, UiStrings.Get("Transport_RepeatAll"), _loopMode == LoopMode.All, IconType.Repeat, () => SetLoopMode(LoopMode.All));
				AddCheckedMenuItem(menu, UiStrings.Get("Transport_RepeatOne"), _loopMode == LoopMode.One, IconType.RepeatOne, () => SetLoopMode(LoopMode.One));
			});
		}

		private void ShowModeContextMenu(Control anchor, Point location, Action<ContextMenuStrip> build)
		{
			var menu = BuildThemedContextMenu();
			KeepBarWhileOpen(menu);
			build(menu);
			menu.Closed += (_, __) => BeginInvoke(new Action(() => menu.Dispose()));
			menu.Show(anchor, location);
		}

		private ContextMenuStrip BuildThemedContextMenu()
		{
			// Drawn by the themed ToolStripManager renderer installed in ApplyTheme.
			return new ContextMenuStrip { ShowImageMargin = true };
		}

		private void AddCheckedMenuItem(ContextMenuStrip menu, string label, bool isChecked, IconType? icon, Action onSelect)
		{
			var item = new ToolStripMenuItem(label)
			{
				Checked = isChecked,
				CheckOnClick = false,
				Image = icon is { } type ? IconRenderer.CloneForMenu(type, LogicalToDeviceUnits(16), _themeColors.Foreground) : null
			};
			item.Click += (_, __) =>
			{
				onSelect();
				menu.Close(ToolStripDropDownCloseReason.ItemClicked);
			};
			menu.Items.Add(item);
		}

		private void SetPlaybackRate(float rate)
		{
			rate = Math.Clamp(rate, Constants.MinPlaybackRate, Constants.MaxPlaybackRate);
			_playbackRate = rate;
			SyncSpeedMenuChecks();
			if (_playbackBackend != null && _playbackBackend.HasMedia)
			{
				_playbackBackend.SetRate(_playbackRate);
			}
			SetStatus(UiStrings.Format("Status_Speed", rate));
			RequestSaveUserSettings();
		}

		private void SyncSpeedMenuChecks()
		{
			foreach (var pair in _speedMenuItems)
				pair.Value.Checked = Math.Abs(pair.Key - _playbackRate) < 0.001f;
		}

		private void StepPlaybackRate(bool increase)
		{
			int idx = Array.IndexOf(PlaybackSpeedPresets, _playbackRate);
			if (idx < 0)
			{
				idx = Array.FindIndex(PlaybackSpeedPresets, r => r >= _playbackRate);
				if (idx < 0) idx = PlaybackSpeedPresets.Length - 1;
			}
			int next = increase ? Math.Min(idx + 1, PlaybackSpeedPresets.Length - 1) : Math.Max(idx - 1, 0);
			SetPlaybackRate(PlaybackSpeedPresets[next]);
		}

		private void BuildShuffledPlaylist()
		{
			lock (_stateLock)
			{
				BuildShuffledPlaylistLocked();
			}
		}

		private void BuildShuffledPlaylistLocked()
		{
			int count = _playlist.Count;
			int currentIndex = _currentIndex;
			PlaybackNavigation.RebuildShuffledIndices(count, currentIndex, _shuffledIndices, out _shuffledPosition);
		}

		private void SetDisplayMode(VideoDisplayMode mode)
		{
			_displayMode = mode;
			if (mode == VideoDisplayMode.Fullscreen)
			{
				ToggleFullscreen();
				return;
			}
			if (_playbackBackend == null) return;
			ApplyVideoScaling();
			SetStatus(DescribeDisplayMode(_displayMode));
			SyncMenuCheckedStates();
			SyncFaceOverlayLayout();
			RequestSaveUserSettings();
		}

		/// <summary>Applies the current display mode, crop preset, and zoom-to-fill state to VLC.
		/// Stretch and zoom-to-fill depend on the view size, so this is re-applied on resize.</summary>
		private void ApplyVideoScaling()
		{
			var backend = _playbackBackend;
			if (backend == null || _isStoppingMedia) return;
			bool hasViewSize = _videoView != null && _videoView.Width > 0 && _videoView.Height > 0;
			var cropPreset = _pictureAdjustments.CropPreset;
			var zoomToFill = _pictureAdjustments.ZoomToFill;
			var cropBefore = backend.CropGeometry;

			if (cropPreset != VideoCropPreset.None)
			{
				backend.CropGeometry = VideoCropPresets.ToVlcGeometry(cropPreset);
			}
			else if (zoomToFill && hasViewSize)
			{
				backend.CropGeometry = $"{_videoView!.Width}:{_videoView.Height}";
			}
			else
			{
				backend.CropGeometry = null;
			}
			// The frames to compare with were cut like the picture before.
			if (backend.CropGeometry != cropBefore) _shownReferences = null;

			switch (_displayMode)
			{
				case VideoDisplayMode.Stretch when hasViewSize:
					backend.AspectRatio = $"{_videoView!.Width}:{_videoView.Height}";
					backend.Scale = 0;
					break;
				case VideoDisplayMode.Native:
					backend.AspectRatio = null;
					backend.Scale = 1;
					break;
				default:
					backend.AspectRatio = null;
					backend.Scale = 0;
					break;
			}
		}

		private void CycleCropPreset()
		{
			var all = VideoCropPresets.All;
			int idx = 0;
			for (int i = 0; i < all.Count; i++)
			{
				if (all[i] == _pictureAdjustments.CropPreset)
				{
					idx = (i + 1) % all.Count;
					break;
				}
			}
			SetCropPreset(all[idx]);
		}

		private void SetCropPreset(VideoCropPreset preset)
		{
			_pictureAdjustments.CropPreset = preset;
			ApplyVideoScaling();
			SetStatus(UiStrings.Format("Status_Crop", VideoCropPresets.ToLabel(_pictureAdjustments.CropPreset)));
			RequestSaveUserSettings();
		}

		private void ToggleZoomToFill()
		{
			_pictureAdjustments.ZoomToFill = !_pictureAdjustments.ZoomToFill;
			ApplyVideoScaling();
			SetStatus(UiStrings.Get(_pictureAdjustments.ZoomToFill ? "Status_ZoomOn" : "Status_ZoomOff"));
			RequestSaveUserSettings();
		}

		internal VideoDeinterlaceMode DeinterlaceModeForTests => _pictureAdjustments.DeinterlaceMode;
		internal IReadOnlyList<VideoBookmark> ActiveFileBookmarksForTests => _activeFileBookmarks;
		internal ToolStripMenuItem BookmarksMenuForTests => _bookmarksMenu;
		internal ToolStripMenuItem DeinterlaceMenuForTests => _deinterlaceMenu;
		internal void SetDeinterlaceModeForTests(VideoDeinterlaceMode mode) => SetDeinterlaceMode(mode);
		internal Task<VideoBookmark?> AddBookmarkForTestsAsync(string? name, long positionMs) => AddBookmarkCoreAsync(name, positionMs);
		internal Task JumpToBookmarkForTestsAsync(VideoBookmark bookmark) => JumpToBookmarkAsync(bookmark);
		internal Task NextBookmarkForTestsAsync() => JumpToAdjacentBookmarkAsync(forward: true);
		internal Task PreviousBookmarkForTestsAsync() => JumpToAdjacentBookmarkAsync(forward: false);
		internal Task RefreshActiveBookmarksForTestsAsync(string? filePath) => RefreshActiveBookmarksAsync(filePath);
		internal bool ShowSeekBarBookmarkTicksForTests => _showSeekBarBookmarkTicks;
		internal void SetShowSeekBarBookmarkTicksForTests(bool show) => SetShowSeekBarBookmarkTicks(show);
		internal void PopulateBookmarksMenuForTests() => PopulateBookmarksMenu();

		private int _deinterlaceAutoResetVersion;

		private void SetDeinterlaceMode(VideoDeinterlaceMode mode)
		{
			_pictureAdjustments.DeinterlaceMode = Enum.IsDefined(mode) ? mode : VideoDeinterlaceMode.Off;
			_playbackBackend?.ApplyPictureAdjustments(_pictureAdjustments);
			ScheduleDeinterlaceAutoResetIfNeeded();
			SetStatus(UiStrings.Format("Status_Deinterlace", VideoDeinterlaceModes.ToLabel(_pictureAdjustments.DeinterlaceMode)));
			RequestSaveUserSettings();
		}

		private void ScheduleDeinterlaceAutoResetIfNeeded()
		{
			int version = Interlocked.Increment(ref _deinterlaceAutoResetVersion);
			if (_pictureAdjustments.DeinterlaceMode != VideoDeinterlaceMode.Auto
				|| _playbackBackend is not LibVlcPlaybackBackend vlc
				|| !vlc.IsDeinterlacePinnedOnPlayer
				|| !vlc.HasMedia)
			{
				return;
			}
			_ = ResetDeinterlaceToAutoAfterDebounceAsync(version);
		}

		private async Task ResetDeinterlaceToAutoAfterDebounceAsync(int version)
		{
			try
			{
				await Task.Delay(300, _formCts.Token).ConfigureAwait(true);
			}
			catch (OperationCanceledException)
			{
				return;
			}
			if (Volatile.Read(ref _deinterlaceAutoResetVersion) != version
				|| _isClosing
				|| _pictureAdjustments.DeinterlaceMode != VideoDeinterlaceMode.Auto)
			{
				return;
			}
			await RunPlaybackActionAsync(async () =>
			{
				if (_isClosing
					|| _pictureAdjustments.DeinterlaceMode != VideoDeinterlaceMode.Auto
					|| _playbackBackend is not LibVlcPlaybackBackend vlc
					|| !vlc.IsDeinterlacePinnedOnPlayer)
				{
					return;
				}
				await RestartEngineKeepingPlaceAsync().ConfigureAwait(true);
			}).ConfigureAwait(true);
		}

		private void CycleDeinterlaceMode()
		{
			var all = VideoDeinterlaceModes.All;
			int idx = 0;
			for (int i = 0; i < all.Count; i++)
			{
				if (all[i] == _pictureAdjustments.DeinterlaceMode)
				{
					idx = (i + 1) % all.Count;
					break;
				}
			}
			SetDeinterlaceMode(all[idx]);
		}

		private void PopulateDeinterlaceMenu()
		{
			_deinterlaceMenu.DropDownItems.Clear();
			foreach (var mode in VideoDeinterlaceModes.All)
			{
				var target = mode;
				var label = VideoDeinterlaceModes.ToLabel(mode);
				_deinterlaceMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, __) => SetDeinterlaceMode(target))
				{
					Checked = _pictureAdjustments.DeinterlaceMode == mode,
					AccessibleName = label
				});
			}
		}

		private void SyncSeekBarBookmarkMarkers()
		{
			if (_seekBar == null || _isStoppingMedia) return;
			long dur = GetPlaybackLengthMs();
			if (dur <= 0) dur = _lastKnownDurationMs;
			_seekBar.SetBookmarkMarkers(_activeFileBookmarks, dur);
		}

		private async Task RefreshActiveBookmarksAsync(string? filePath)
		{
			if (_playlistDatabase == null || string.IsNullOrWhiteSpace(filePath))
			{
				_activeFileBookmarks = new List<VideoBookmark>();
				SyncSeekBarBookmarkMarkers();
				return;
			}
			var loaded = await _playlistDatabase.GetBookmarksAsync(filePath).ConfigureAwait(true);
			if (string.Equals(_activeMediaFilePath, filePath, StringComparison.OrdinalIgnoreCase))
			{
				_activeFileBookmarks = loaded;
				SyncSeekBarBookmarkMarkers();
			}
		}

		private void SetShowSeekBarBookmarkTicks(bool show)
		{
			_showSeekBarBookmarkTicks = show;
			if (_seekBar != null)
			{
				_seekBar.ShowBookmarkTicks = show;
			}
			RequestSaveUserSettings();
		}

		private void PopulateBookmarksMenu()
		{
			_bookmarksMenu.DropDownItems.Clear();
			bool hasMedia = _playbackBackend != null && _playbackBackend.HasMedia && !string.IsNullOrWhiteSpace(_activeMediaFilePath);
			bool hasBookmarks = hasMedia && _activeFileBookmarks.Count > 0;
			_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_AddBookmark"), null, async (_, __) => await PromptAddBookmarkAsync())
			{
				Enabled = hasMedia,
				ShortcutKeyDisplayString = "Ctrl+D",
				AccessibleName = UiStrings.Get("Menu_Playback_AddBookmark")
			});
			_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ManageBookmarks"), null, (_, __) => ShowManageBookmarksDialog())
			{
				Enabled = hasMedia,
				ShortcutKeyDisplayString = "Ctrl+Shift+B",
				AccessibleName = UiStrings.Get("Menu_Playback_ManageBookmarks")
			});
			_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_FindBookmark"), null, (_, __) => ShowFindBookmarksDialog())
			{
				Enabled = _playlistDatabase != null,
				ShortcutKeyDisplayString = "Ctrl+Shift+F",
				AccessibleName = UiStrings.Get("Menu_Playback_FindBookmark")
			});
			_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NextBookmark"), null, async (_, __) => await JumpToAdjacentBookmarkAsync(forward: true))
			{
				Enabled = hasBookmarks,
				ShortcutKeyDisplayString = "F2",
				AccessibleName = UiStrings.Get("Menu_Playback_NextBookmark")
			});
			_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_PreviousBookmark"), null, async (_, __) => await JumpToAdjacentBookmarkAsync(forward: false))
			{
				Enabled = hasBookmarks,
				ShortcutKeyDisplayString = "Shift+F2",
				AccessibleName = UiStrings.Get("Menu_Playback_PreviousBookmark")
			});
			_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ImportChaptersAsBookmarks"), null, async (_, __) => await ImportChaptersAsBookmarksAsync(filePathOverride: null, _formCts.Token))
			{
				Enabled = hasMedia,
				AccessibleName = UiStrings.Get("Menu_Playback_ImportChaptersAsBookmarks")
			});
			if (_chapterExportCts != null)
			{
				_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_CancelChapterExport"), null, (_, __) => _chapterExportCts?.Cancel())
				{
					AccessibleName = UiStrings.Get("Menu_Playback_CancelChapterExport")
				});
			}
			else
			{
				_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ExportBookmarksAsChapters"), null, async (_, __) => await PromptExportBookmarksAsChaptersAsync())
				{
					Enabled = hasBookmarks,
					AccessibleName = UiStrings.Get("Menu_Playback_ExportBookmarksAsChapters")
				});
			}
			_bookmarksMenu.DropDownItems.Add(new ToolStripSeparator());
			var showTicksItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_ShowSeekBarBookmarkTicks"))
			{
				CheckOnClick = true,
				Checked = _showSeekBarBookmarkTicks,
				AccessibleName = UiStrings.Get("Menu_Playback_ShowSeekBarBookmarkTicks")
			};
			showTicksItem.Click += (_, __) => SetShowSeekBarBookmarkTicks(showTicksItem.Checked);
			_bookmarksMenu.DropDownItems.Add(showTicksItem);
			_bookmarksMenu.DropDownItems.Add(new ToolStripSeparator());
			if (!hasMedia)
			{
				_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoActiveMedia")) { Enabled = false });
				return;
			}
			if (_activeFileBookmarks.Count == 0)
			{
				_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoBookmarks")) { Enabled = false });
				return;
			}
			foreach (var bm in _activeFileBookmarks)
			{
				var target = bm;
				var label = BookmarkHelper.FormatMenuLabel(bm);
				_bookmarksMenu.DropDownItems.Add(new ToolStripMenuItem(label.Replace("&", "&&"), null, async (_, __) => await JumpToBookmarkAsync(target))
				{
					AccessibleName = label
				});
			}
		}

		private async Task PromptGoToTimeAsync()
		{
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia)
			{
				SetStatus(UiStrings.Get("Status_OpenVideoBeforeGoToTime"));
				return;
			}
			if (!backend.IsSeekable)
			{
				SetStatus(UiStrings.Get("Status_CannotSeekMedia"));
				return;
			}
			var expectedMediaPath = _activeMediaFilePath;
			long expectedGeneration = _activeMediaGeneration;
			long currentMs = Math.Max(0L, ReportedPlaybackTimeMsForTests);
			long durationMs = backend.Length > 0 ? backend.Length : _lastKnownDurationMs;
			var targetMs = GoToTimeForm.PromptTargetTimeMs(this, currentMs, durationMs, _themeColors);
			if (targetMs.HasValue)
			{
				await GoToTimeMsAsync(targetMs.Value, expectedMediaPath, expectedGeneration).ConfigureAwait(true);
			}
		}

		internal long ActiveMediaGenerationForTests => _activeMediaGeneration;
		internal string? ActiveMediaFilePathForTests => _activeMediaFilePath;

		internal Task<bool> GoToTimeMsForTestsAsync(long targetMs, string? expectedMediaPath, long expectedMediaGeneration) =>
			GoToTimeMsAsync(targetMs, expectedMediaPath, expectedMediaGeneration);

		internal Task<bool> GoToTimeForTestsAsync(string input)
		{
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia)
			{
				SetStatus(UiStrings.Get("Status_OpenVideoBeforeGoToTime"));
				return Task.FromResult(false);
			}
			if (!backend.IsSeekable)
			{
				SetStatus(UiStrings.Get("Status_CannotSeekMedia"));
				return Task.FromResult(false);
			}
			var expectedMediaPath = _activeMediaFilePath;
			long expectedGeneration = _activeMediaGeneration;
			long durationMs = backend.Length > 0 ? backend.Length : _lastKnownDurationMs;
			if (!GoToTimeHelper.TryValidateTargetTime(input, durationMs, out var targetMs, out var errorKey))
			{
				var message = errorKey == "GoToTime_PastEnd"
					? UiStrings.Format(errorKey, GoToTimeHelper.FormatTime(targetMs), GoToTimeHelper.FormatTime(durationMs))
					: UiStrings.Get(errorKey);
				SetStatus(message);
				return Task.FromResult(false);
			}
			return GoToTimeMsAsync(targetMs, expectedMediaPath, expectedGeneration);
		}

		private async Task<bool> GoToTimeMsAsync(long targetMs, string? expectedMediaPath = null, long? expectedMediaGeneration = null)
		{
			bool jumped = false;
			await RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia)
				{
					SetStatus(UiStrings.Get("Status_OpenVideoBeforeGoToTime"));
					return;
				}
				if (expectedMediaGeneration.HasValue && _activeMediaGeneration != expectedMediaGeneration.Value)
				{
					return;
				}
				if (!string.IsNullOrEmpty(expectedMediaPath) &&
					!string.Equals(_activeMediaFilePath, expectedMediaPath, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}
				if (!backend.IsSeekable)
				{
					SetStatus(UiStrings.Get("Status_CannotSeekMedia"));
					return;
				}
				long length = backend.Length;
				if (length > 0 && targetMs > length)
				{
					SetStatus(UiStrings.Format("GoToTime_PastEnd", GoToTimeHelper.FormatTime(targetMs), GoToTimeHelper.FormatTime(length)));
					return;
				}
				SeekToTime(backend, targetMs);
				_lastKnownPositionMs = targetMs;
				UpdatePlaybackUi();
				var message = UiStrings.Format("Status_JumpedToTime", GoToTimeHelper.FormatTime(targetMs));
				long announceLength = length > 0 ? length : _lastKnownDurationMs;
				UiHelpers.SafeInvoke(this, () =>
				{
					_seekBar.SetAccessiblePlaybackPosition(targetMs, announceLength);
					SetStatusAndAnnounce(message);
				}, "GoToTime");
				jumped = true;
				await Task.CompletedTask;
			}).ConfigureAwait(true);
			if (jumped) await ShowExactFrameAsync(targetMs).ConfigureAwait(true);
			return jumped;
		}

		private async Task PromptAddBookmarkAsync()
		{
			var backend = _playbackBackend;
			var filePath = _activeMediaFilePath;
			if (backend == null || !backend.HasMedia || string.IsNullOrWhiteSpace(filePath) || _playlistDatabase == null)
			{
				SetStatus(UiStrings.Get("Status_OpenVideoBeforeBookmark"));
				return;
			}
			long posMs = Math.Max(0L, ReportedPlaybackTimeMsForTests);
			var defaultName = BookmarkHelper.FormatDefaultName(posMs);
			var entered = ManageBookmarksForm.PromptBookmarkName(this, defaultName, _themeColors);
			if (entered == null) return;
			await AddBookmarkCoreAsync(entered, posMs).ConfigureAwait(true);
		}

		private async Task<VideoBookmark?> AddBookmarkCoreAsync(string? name, long positionMs)
		{
			var filePath = _activeMediaFilePath;
			if (string.IsNullOrWhiteSpace(filePath) || _playlistDatabase == null) return null;
			var added = await _playlistDatabase.AddBookmarkAsync(filePath, name, positionMs, _activeMediaFingerprint).ConfigureAwait(true);
			if (added != null)
			{
				await RefreshActiveBookmarksAsync(filePath).ConfigureAwait(true);
				SetStatus(UiStrings.Format("Status_AddedBookmark", added.Name, VideoFileInfo.FormatTime(added.PositionMs)));
			}
			return added;
		}

		private void ShowFindBookmarksDialog()
		{
			if (_playlistDatabase == null) return;
			using var dialog = new FindBookmarksForm(
				_playlistDatabase,
				_themeColors,
				bm => OpenBookmarkAsync(bm));
			dialog.Owner = this;
			dialog.ShowDialog(this);
		}

		internal async Task<bool> OpenBookmarkAsync(VideoBookmark bookmark)
		{
			if (bookmark == null || string.IsNullOrWhiteSpace(bookmark.FilePath)) return false;

			if (_playbackBackend != null && _playbackBackend.HasMedia &&
				string.Equals(_activeMediaFilePath, bookmark.FilePath, StringComparison.OrdinalIgnoreCase))
			{
				await JumpToBookmarkAsync(bookmark).ConfigureAwait(true);
				return true;
			}

			if (!PathValidator.TryGetLocalFilePath(bookmark.FilePath, out var localPath) ||
				(!SkipFileExistenceCheckForTests && !System.IO.File.Exists(localPath)))
			{
				var missingMsg = UiStrings.Get("Status_BookmarkFileMissing");
				SetStatus(missingMsg);
				AnnouncePlaylistAction(missingMsg);
				return false;
			}

			int targetIndex;
			bool addedToPlaylist = false;
			lock (_stateLock)
			{
				if (!TryGetPlaylistIndexLocked(localPath, out targetIndex))
				{
					targetIndex = -1;
				}
			}

			if (targetIndex < 0)
			{
				VideoFileInfo? info = _playlistDatabase != null
					? await _playlistDatabase.GetFileAsync(localPath).ConfigureAwait(true)
					: null;
				info ??= new VideoFileInfo
				{
					FilePath = localPath,
					Filename = System.IO.Path.GetFileName(localPath),
					Directory = System.IO.Path.GetDirectoryName(localPath) ?? string.Empty
				};

				lock (_stateLock)
				{
					if (!TryGetPlaylistIndexLocked(localPath, out targetIndex))
					{
						_playlist.Add(info);
						_playlistUndoHistory.ClearRedo();
						RebuildPlaylistPathIndexLocked();
						if (!SortPlaylistLocked() && _shuffleMode == ShuffleMode.All)
						{
							BuildShuffledPlaylistLocked();
						}
						if (!TryGetPlaylistIndexLocked(localPath, out targetIndex))
						{
							targetIndex = _playlist.Count - 1;
						}
						addedToPlaylist = true;
					}
				}

				if (addedToPlaylist)
				{
					UpdateUndoMenuState();
					if (_playlistDatabase != null)
					{
						await _playlistDatabase.UpsertFileAsync(info).ConfigureAwait(true);
					}
					await RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true).ConfigureAwait(true);
				}
			}

			lock (_stateLock)
			{
				if (TryGetPlaylistIndexLocked(localPath, out var latestIndex))
				{
					targetIndex = latestIndex;
				}
			}

			long targetMs = Math.Max(0L, bookmark.PositionMs);
			bool started = false;
			await RunPlaybackActionAsync(async () =>
			{
				started = await PlayCurrentInternalAsync(
					forcedIndex: targetIndex,
					allowResume: false,
					preferPlayNextQueue: false,
					startPositionMs: targetMs,
					allowFallbackToNext: false).ConfigureAwait(true);
			}).ConfigureAwait(true);

			if (started)
			{
				var announceText = BookmarkHelper.FormatNavigationAnnouncement(bookmark);
				SetStatusAndAnnounce(UiStrings.Format("Status_JumpedBookmark", bookmark.Name, VideoFileInfo.FormatTime(targetMs)), announceText);
			}
			return started;
		}

		private void ShowManageBookmarksDialog()
		{
			var filePath = _activeMediaFilePath;
			if (_playbackBackend == null || !_playbackBackend.HasMedia || string.IsNullOrWhiteSpace(filePath) || _playlistDatabase == null)
			{
				SetStatus(UiStrings.Get("Status_OpenVideoBeforeManageBookmarks"));
				return;
			}
			using var dialog = new ManageBookmarksForm(
				_playlistDatabase,
				filePath,
				_themeColors,
				bm => JumpToBookmarkAsync(bm),
				() => _ = RefreshActiveBookmarksAsync(filePath),
				(bookmarks, progress) => PromptExportBookmarksAsChaptersAsync(filePath, bookmarks, progress),
				() => ImportChaptersAsBookmarksAsync(filePath, _formCts.Token),
				() => _chapterExportCts?.Cancel());
			dialog.Owner = this;
			dialog.ShowDialog(this);
			_ = RefreshActiveBookmarksAsync(filePath);
		}

		private async Task<BookmarkChapterExportResult?> PromptExportBookmarksAsChaptersAsync(
			string? filePathOverride = null,
			IReadOnlyList<VideoBookmark>? bookmarksOverride = null,
			IProgress<int>? percentProgress = null)
		{
			if (RefuseSecondChapterExport() is { } refused) return refused;
			var sourcePath = filePathOverride ?? _activeMediaFilePath;
			if (string.IsNullOrWhiteSpace(sourcePath))
			{
				var msg = UiStrings.Get("Status_OpenVideoBeforeManageBookmarks");
				SetStatus(msg);
				return new BookmarkChapterExportResult(false, null, 0, msg);
			}
			var bookmarks = bookmarksOverride ?? _activeFileBookmarks.ToList();
			if (bookmarks.Count == 0)
			{
				var msg = UiStrings.Get("Status_NoBookmarksForVideo");
				SetStatus(msg);
				return new BookmarkChapterExportResult(false, null, 0, msg);
			}

			var defaultOut = BookmarkChapterExporter.BuildDefaultOutputPath(sourcePath);
			var defaultExt = System.IO.Path.GetExtension(defaultOut);
			int filterIndex = defaultExt.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
				? 2
				: defaultExt.Equals(".mov", StringComparison.OrdinalIgnoreCase)
					? 3
					: 1;

			using var dlg = new SaveFileDialog
			{
				Title = UiStrings.Get("Bookmarks_ExportDialogTitle"),
				Filter = UiStrings.Get("Bookmarks_ExportDialogFilter"),
				FilterIndex = filterIndex,
				InitialDirectory = System.IO.Path.GetDirectoryName(sourcePath) ?? string.Empty,
				FileName = System.IO.Path.GetFileName(defaultOut),
				OverwritePrompt = true,
				AddExtension = true
			};
			if (dlg.ShowDialog(this) != DialogResult.OK)
			{
				return null;
			}

			return await ExportBookmarksAsChaptersCoreAsync(sourcePath, dlg.FileName, bookmarks, CancellationToken.None, percentProgress).ConfigureAwait(true);
		}

		private BookmarkChapterExportResult? RefuseSecondChapterExport()
		{
			if (_chapterExportCts == null && _clipExportCts == null) return null;
			var msg = UiStrings.Get("Status_ExportChaptersAlreadyRunning");
			SetStatus(msg);
			return new BookmarkChapterExportResult(false, null, 0, msg);
		}

		private async Task PromptSaveClipAsync()
		{
			var sourcePath = _activeMediaFilePath;
			if ((!_abRepeatLoop.IsActive && _clipsToSave.Count == 0) || string.IsNullOrWhiteSpace(sourcePath))
			{
				var msg = UiStrings.Get("Status_SaveClipRequiresAbRange");
				SetStatus(msg);
				AnnouncePlaylistAction(msg);
				return;
			}
			if (_chapterExportCts != null || _clipExportCts != null)
			{
				var msg = UiStrings.Get("Status_SaveClipAlreadyRunning");
				SetStatus(msg);
				AnnouncePlaylistAction(msg);
				return;
			}

			ClipKeyframePlan? plan = null;
			if (_abRepeatLoop.IsActive)
			{
				long pointAMs = _abRepeatLoop.PointAMs!.Value;
				long pointBMs = _abRepeatLoop.PointBMs!.Value;
				SetStatus(UiStrings.Get("Status_SaveClipCheckingStart"));

				string? planError;
				try
				{
					(plan, planError) = await ClipExporter.PlanClipAsync(sourcePath, pointAMs, pointBMs, _formCts.Token).ConfigureAwait(true);
				}
				catch (OperationCanceledException)
				{
					return;
				}
				catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or InvalidOperationException)
				{
					Logger.Log(Logger.Level.Warning, $"Save clip planning failed for {sourcePath}: {ex.Message}");
					planError = UiStrings.Get("Status_SaveClipFailed");
				}

				if (plan == null)
				{
					var msg = planError ?? UiStrings.Get("Status_SaveClipFailed");
					SetStatus(msg);
					AnnouncePlaylistAction(msg);
					return;
				}
			}

			// The next video of the playlist can begin behind the dialog, so the dialog has a list of its own.
			var clips = _clipsToSave.ToList();
			using var dialog = new SaveClipForm(
				plan,
				clips,
				ThemeManager.GetThemeColors(_currentTheme),
				(exactStart, progress) => PromptAndSaveClipCoreAsync(plan!, exactStart, progress),
				(joins, progress) => joins ? PromptAndJoinClipsAsync(clips, progress) : PromptAndSaveClipsCoreAsync(clips, progress),
				() => (_clipListCts ?? _clipExportCts)?.Cancel());
			dialog.Owner = this;
			dialog.ShowDialog(this);
			_clipsToSave.Clear();
			if (_activeMediaFilePath == null || string.Equals(_activeMediaFilePath, sourcePath, StringComparison.OrdinalIgnoreCase))
			{
				_clipsToSave.AddRange(clips);
			}
			UpdatePlaybackToolsStatusIndicator();
		}

		/// <summary>Asks for a folder, and once for all files that exist there already, before the first clip is saved.</summary>
		private async Task<ClipListResult?> PromptAndSaveClipsCoreAsync(List<ClipToSave> clips, IProgress<ClipListProgress> progress)
		{
			var sourcePath = clips[0].Plan.SourceFilePath;
			using var dlg = new FolderBrowserDialog
			{
				Description = UiStrings.Get("SaveClip_FolderTitle"),
				UseDescriptionForTitle = true,
				InitialDirectory = System.IO.Path.GetDirectoryName(sourcePath) ?? string.Empty,
				ShowNewFolderButton = true
			};
			if (dlg.ShowDialog(this) != DialogResult.OK)
			{
				return null;
			}

			var outputPaths = ClipExporter.BuildNumberedOutputPaths(sourcePath, dlg.SelectedPath, clips.Count, skipExisting: false);
			int existing = outputPaths.Count(System.IO.File.Exists);
			if (existing > 0)
			{
				var (page, replace, keep) = BuildExistingClipsDialogPage(existing, outputPaths.Count);
				var answer = TaskDialog.ShowDialog(this, page);
				if (answer == keep)
				{
					outputPaths = ClipExporter.BuildNumberedOutputPaths(sourcePath, dlg.SelectedPath, clips.Count, skipExisting: true);
				}
				else if (answer != replace)
				{
					return null;
				}
			}
			return await SaveClipsCoreAsync(clips, outputPaths, progress).ConfigureAwait(true);
		}

		/// <summary>Asks for one file for all clips of the list. They leave the list when it is whole.</summary>
		private async Task<ClipListResult?> PromptAndJoinClipsAsync(List<ClipToSave> clips, IProgress<ClipListProgress> progress)
		{
			var output = PromptForClipFile(clips[0].Plan, ClipJoiner.BuildDefaultOutputPath(clips[0].Plan.SourceFilePath));
			return output == null ? null : await JoinClipsCoreAsync(clips, output, progress).ConfigureAwait(true);
		}

		private async Task<ClipListResult> JoinClipsCoreAsync(List<ClipToSave> clips, string outputPath, IProgress<ClipListProgress> progress)
		{
			if (_chapterExportCts != null || _clipExportCts != null)
			{
				var msg = UiStrings.Get("Status_SaveClipAlreadyRunning");
				SetStatus(msg);
				return new ClipListResult(false, 0, msg);
			}

			using var exportCts = CancellationTokenSource.CreateLinkedTokenSource(_formCts.Token);
			_clipExportCts = exportCts;
			try
			{
				SetStatus(UiStrings.Get("Status_SaveClipStarting"));
				var statusProgress = new Progress<ClipListProgress>(p =>
				{
					if (_clipExportCts != exportCts) return;
					SetBackgroundStatus(SaveClipForm.FormatListProgress(p));
					progress.Report(p);
				});
				var export = ClipJoiner.ExportAsync(clips, outputPath, statusProgress, exportCts.Token);
				_clipExportTask = export;
				var result = await export.ConfigureAwait(true);
				if (result.Succeeded) clips.Clear();
				SetStatus(result.Message);
				AnnouncePlaylistAction(result.Message);
				return result;
			}
			finally
			{
				_clipExportCts = null;
				_clipExportTask = null;
			}
		}

		internal Task<ClipListResult> JoinClipsForTestsAsync(List<ClipToSave> clips, string outputPath, IProgress<ClipListProgress> progress) =>
			JoinClipsCoreAsync(clips, outputPath, progress);

		internal void CancelClipExportForTests() => _clipExportCts?.Cancel();

		internal static (TaskDialogPage Page, TaskDialogButton Replace, TaskDialogButton Keep) BuildExistingClipsDialogPage(int existing, int count)
		{
			var keep = new TaskDialogCommandLinkButton(
				UiStrings.Get("SaveClip_ExistingKeepTitle"),
				UiStrings.Get("SaveClip_ExistingKeepDesc"));
			var replace = new TaskDialogCommandLinkButton(
				UiStrings.Get("SaveClip_ExistingReplaceTitle"),
				UiStrings.Get("SaveClip_ExistingReplaceDesc"));
			var page = new TaskDialogPage
			{
				Caption = UiStrings.Get("SaveClip_Title"),
				Heading = UiStrings.Format("SaveClip_ExistingHeading", existing, count),
				Buttons = { keep, replace, TaskDialogButton.Cancel },
				DefaultButton = keep,
				AllowCancel = true
			};
			return (page, replace, keep);
		}

		/// <summary>
		/// Saves the clips of the list one after another. Each leaves the list when its file is whole; at the first that is
		/// canceled or fails, it and those after it stay there.
		/// </summary>
		private async Task<ClipListResult> SaveClipsCoreAsync(List<ClipToSave> clips, IReadOnlyList<string> outputPaths, IProgress<ClipListProgress> progress)
		{
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(_formCts.Token);
			_clipListCts = cts;
			try
			{
				ClipListResult? result = null;
				for (int i = 0; i < outputPaths.Count && result == null; i++)
				{
					int number = i + 1;
					var (plan, exactStart) = clips[0];
					var clip = await SaveClipCoreAsync(
						plan.SourceFilePath,
						outputPaths[i],
						plan.RequestedStartMs,
						plan.RequestedEndMs,
						exactStart,
						cts.Token,
						new Progress<int>(percent => progress.Report(new ClipListProgress(number, outputPaths.Count, percent))),
						plan).ConfigureAwait(true);
					if (clip.Succeeded)
					{
						clips.RemoveAt(0);
					}
					else
					{
						result = new ClipListResult(false, i, UiStrings.Format("Status_SaveClipListStopped", clip.Message, i, outputPaths.Count));
					}
				}
				result ??= new ClipListResult(true, outputPaths.Count, UiStrings.Format("Status_SaveClipListSaved", outputPaths.Count, System.IO.Path.GetDirectoryName(outputPaths[0])));
				SetStatus(result.Message);
				AnnouncePlaylistAction(result.Message);
				return result;
			}
			finally
			{
				_clipListCts = null;
			}
		}

		internal Task<ClipListResult> SaveClipsForTestsAsync(List<ClipToSave> clips, IReadOnlyList<string> outputPaths, IProgress<ClipListProgress> progress) =>
			SaveClipsCoreAsync(clips, outputPaths, progress);

		internal List<ClipToSave> ClipsToSaveForTests => _clipsToSave;

		internal void CancelClipListForTests() => _clipListCts?.Cancel();

		private string? PromptForClipFile(ClipKeyframePlan plan, string defaultPath)
		{
			using var dlg = new SaveFileDialog
			{
				Title = UiStrings.Get("SaveClip_DialogTitle"),
				Filter = ClipExporter.BuildSaveDialogFilter(plan.OutputExtension),
				FilterIndex = 1,
				InitialDirectory = System.IO.Path.GetDirectoryName(plan.SourceFilePath) ?? string.Empty,
				FileName = System.IO.Path.GetFileName(defaultPath),
				OverwritePrompt = true,
				AddExtension = true
			};
			return dlg.ShowDialog(this) == DialogResult.OK ? dlg.FileName : null;
		}

		private async Task<ClipExportResult?> PromptAndSaveClipCoreAsync(
			ClipKeyframePlan plan,
			bool exactStart,
			IProgress<int> percentProgress)
		{
			var output = PromptForClipFile(plan, ClipExporter.BuildDefaultOutputPath(plan.SourceFilePath));
			if (output == null)
			{
				return null;
			}

			return await SaveClipCoreAsync(
				plan.SourceFilePath,
				output,
				plan.RequestedStartMs,
				plan.RequestedEndMs,
				exactStart,
				CancellationToken.None,
				percentProgress,
				plan).ConfigureAwait(true);
		}

		internal Task<ClipExportResult> SaveClipForTestsAsync(
			string destinationPath,
			bool exactStart,
			System.Threading.CancellationToken cancellationToken = default,
			string? sourcePathOverride = null,
			long? pointAMsOverride = null,
			long? pointBMsOverride = null)
		{
			var sourcePath = sourcePathOverride ?? _activeMediaFilePath;
			long? pointA = pointAMsOverride ?? _abRepeatLoop.PointAMs;
			long? pointB = pointBMsOverride ?? _abRepeatLoop.PointBMs;
			if (string.IsNullOrWhiteSpace(sourcePath) || !pointA.HasValue || !pointB.HasValue || pointB.Value <= pointA.Value)
			{
				var msg = UiStrings.Get("Status_SaveClipRequiresAbRange");
				SetStatus(msg);
				return Task.FromResult(new ClipExportResult(false, null, 0, 0, exactStart, msg));
			}

			return SaveClipCoreAsync(sourcePath, destinationPath, pointA.Value, pointB.Value, exactStart, cancellationToken);
		}

		private async Task<ClipExportResult> SaveClipCoreAsync(
			string sourcePath,
			string destinationPath,
			long pointAMs,
			long pointBMs,
			bool exactStart,
			System.Threading.CancellationToken cancellationToken,
			IProgress<int>? percentProgress = null,
			ClipKeyframePlan? existingPlan = null)
		{
			if (_chapterExportCts != null || _clipExportCts != null)
			{
				var msg = UiStrings.Get("Status_SaveClipAlreadyRunning");
				SetStatus(msg);
				return new ClipExportResult(false, null, 0, 0, exactStart, msg);
			}

			using var exportCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _formCts.Token);
			_clipExportCts = exportCts;
			try
			{
				SetStatus(UiStrings.Get("Status_SaveClipStarting"));
				var statusProgress = new Progress<int>(percent =>
				{
					if (_clipExportCts != exportCts) return;
					SetBackgroundStatus(UiStrings.Format("Status_SaveClipProgress", percent));
					percentProgress?.Report(percent);
				});
				var export = ClipExporter.ExportAsync(
					sourcePath,
					destinationPath,
					pointAMs,
					pointBMs,
					exactStart,
					exportCts.Token,
					statusProgress,
					existingPlan);
				_clipExportTask = export;
				var result = await export.ConfigureAwait(true);
				SetStatus(result.Message);
				AnnouncePlaylistAction(result.Message);
				return result;
			}
			finally
			{
				_clipExportCts = null;
				_clipExportTask = null;
			}
		}

		internal Task<BookmarkChapterExportResult> ExportBookmarksAsChaptersForTestsAsync(
			string destinationPath,
			System.Threading.CancellationToken cancellationToken = default,
			string? sourcePathOverride = null,
			IReadOnlyList<VideoBookmark>? bookmarksOverride = null)
		{
			var sourcePath = sourcePathOverride ?? _activeMediaFilePath;
			if (string.IsNullOrWhiteSpace(sourcePath))
			{
				var msg = UiStrings.Get("Status_OpenVideoBeforeManageBookmarks");
				SetStatus(msg);
				return Task.FromResult(new BookmarkChapterExportResult(false, null, 0, msg));
			}
			var bookmarks = bookmarksOverride ?? _activeFileBookmarks.ToList();
			return ExportBookmarksAsChaptersCoreAsync(sourcePath, destinationPath, bookmarks, cancellationToken);
		}

		private async Task<BookmarkChapterExportResult> ExportBookmarksAsChaptersCoreAsync(
			string sourcePath,
			string destinationPath,
			IReadOnlyList<VideoBookmark> bookmarks,
			System.Threading.CancellationToken cancellationToken,
			IProgress<int>? percentProgress = null)
		{
			if (RefuseSecondChapterExport() is { } refused) return refused;
			using var exportCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _formCts.Token);
			_chapterExportCts = exportCts;
			try
			{
				SetStatus(UiStrings.Get("Status_ExportingBookmarksAsChapters"));
				long knownDurationMs = 0L;
				if (string.Equals(_activeMediaFilePath, sourcePath, StringComparison.OrdinalIgnoreCase))
				{
					knownDurationMs = GetPlaybackLengthMs();
					if (knownDurationMs <= 0)
					{
						knownDurationMs = _lastKnownDurationMs;
					}
				}
				var statusProgress = new Progress<int>(percent =>
				{
					// Reports are posted, so the last one can arrive after the result.
					if (_chapterExportCts != exportCts) return;
					SetBackgroundStatus(UiStrings.Format("Status_ExportChaptersProgress", percent));
					percentProgress?.Report(percent);
				});
				var export = BookmarkChapterExporter.ExportAsync(
					sourcePath,
					destinationPath,
					bookmarks,
					knownDurationMs,
					exportCts.Token,
					statusProgress);
				_chapterExportTask = export;
				var result = await export.ConfigureAwait(true);
				SetStatus(result.Message);
				AnnouncePlaylistAction(result.Message);
				return result;
			}
			finally
			{
				_chapterExportCts = null;
				_chapterExportTask = null;
			}
		}

		internal Task<ChapterBookmarkImportResult> ImportChaptersAsBookmarksForTestsAsync(
			string? filePathOverride = null,
			System.Threading.CancellationToken cancellationToken = default) =>
			ImportChaptersAsBookmarksAsync(filePathOverride, cancellationToken);

		private async Task<ChapterBookmarkImportResult> ImportChaptersAsBookmarksAsync(
			string? filePathOverride,
			System.Threading.CancellationToken cancellationToken)
		{
			var sourcePath = filePathOverride ?? _activeMediaFilePath;
			if (string.IsNullOrWhiteSpace(sourcePath) || _playlistDatabase == null)
			{
				var msg = UiStrings.Get("Status_OpenVideoBeforeManageBookmarks");
				SetStatus(msg);
				return new ChapterBookmarkImportResult(false, 0, 0, 0, msg);
			}

			SetStatus(UiStrings.Get("Status_ImportingChaptersAsBookmarks"));
			// Another file may have started playing since the bookmarks window was opened for this one.
			bool isPlaying = string.Equals(_activeMediaFilePath, sourcePath, StringComparison.OrdinalIgnoreCase);
			var fallback = isPlaying && _playbackBackend?.HasMedia == true ? _playbackBackend.GetChapters() : null;
			var fingerprint = isPlaying
				? _activeMediaFingerprint
				: (await ContentFingerprintHelper.ComputeFingerprintsForFileAsync(sourcePath, cancellationToken).ConfigureAwait(true)).Current;

			var result = await ChapterBookmarkImporter.ImportAsync(
				_playlistDatabase,
				sourcePath,
				fallback,
				fingerprint,
				cancellationToken).ConfigureAwait(true);

			if (result.ImportedCount > 0)
			{
				await RefreshActiveBookmarksAsync(sourcePath).ConfigureAwait(true);
			}

			SetStatus(result.Message);
			AnnouncePlaylistAction(result.Message);
			return result;
		}

		private async Task JumpToBookmarkAsync(VideoBookmark bookmark)
		{
			long? jumpedToMs = null;
			await RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia) return;
				long targetMs = Math.Max(0L, bookmark.PositionMs);
				var length = backend.Length;
				if (length > 0 && targetMs > length) targetMs = length;
				SeekToTime(backend, targetMs);
				_lastKnownPositionMs = targetMs;
				UpdatePlaybackUi();
				long announceLength = length > 0 ? length : _lastKnownDurationMs;
				var announceText = BookmarkHelper.FormatNavigationAnnouncement(bookmark);
				UiHelpers.SafeInvoke(this, () => _seekBar.SetAccessiblePlaybackPosition(targetMs, announceLength));
				SetStatusAndAnnounce(UiStrings.Format("Status_JumpedBookmark", bookmark.Name, VideoFileInfo.FormatTime(targetMs)), announceText);
				jumpedToMs = targetMs;
				await Task.CompletedTask;
			}).ConfigureAwait(true);
			if (jumpedToMs.HasValue) await ShowExactFrameAsync(jumpedToMs.Value).ConfigureAwait(true);
		}

		private async Task JumpToAdjacentBookmarkAsync(bool forward)
		{
			if (_playbackBackend == null || !_playbackBackend.HasMedia || string.IsNullOrWhiteSpace(_activeMediaFilePath))
			{
				SetStatus(UiStrings.Get("Status_OpenVideoBeforeJumpBookmark"));
				return;
			}
			if (_activeFileBookmarks.Count == 0)
			{
				var msg = UiStrings.Get("Status_NoBookmarksForVideo");
				SetStatusAndAnnounce(msg);
				return;
			}
			long currentMs = Math.Max(0L, ReportedPlaybackTimeMsForTests);
			var target = BookmarkHelper.FindAdjacent(_activeFileBookmarks, currentMs, forward);
			if (target == null)
			{
				var msg = UiStrings.Get(forward ? "Status_NoNextBookmark" : "Status_NoPrevBookmark");
				SetStatusAndAnnounce(msg);
				return;
			}
			await JumpToBookmarkAsync(target).ConfigureAwait(true);
		}

		internal static string DescribeDisplayMode(VideoDisplayMode mode) => mode switch
		{
			VideoDisplayMode.FitFrame => UiStrings.Get("Display_FitFrame"),
			VideoDisplayMode.Stretch => UiStrings.Get("Display_Stretch"),
			VideoDisplayMode.Native => UiStrings.Get("Display_Native"),
			VideoDisplayMode.Fullscreen => UiStrings.Get("Display_Fullscreen"),
			_ => mode.ToString()
		};

		private int _consecutivePlaybackErrors;

		/// <summary>Skips a file LibVLC cannot decode. Stops after a run of failures so a playlist of
		/// unplayable files (with Repeat All) cannot cycle forever.</summary>
		private async Task MediaPlayer_EncounteredErrorAsync()
		{
			if (_isClosing) return;
			string name;
			int count;
			lock (_stateLock)
			{
				name = _currentlyPlayingVideoName ?? UiStrings.Get("Status_ThisFile");
				count = _playlist.Count;
			}
			var errors = Interlocked.Increment(ref _consecutivePlaybackErrors);
			Logger.Log(Logger.Level.Warning, $"Playback error on {name} ({errors} in a row)");
			if (count <= 1 || errors >= Math.Min(count, Constants.MaxPlaybackRetries) || _stopAfter == AfterThisVideo)
			{
				await StopPlaybackAsync();
				SetStatus(UiStrings.Format("Status_CouldNotPlay", name));
				return;
			}
			SetStatus(UiStrings.Format("Status_CouldNotPlaySkipping", name));
			await PlayNextAsync();
		}

		private async Task MediaPlayer_EndReachedAsync()
		{
			if (_isClosing || _formCts.IsCancellationRequested) return;
			try
			{
				await RunPlaybackActionAsync(async () =>
				{
					// Get current loop mode and index safely
					LoopMode currentLoopMode;
					int currentIndexSnapshot;
					lock (_stateLock)
					{
						currentLoopMode = _loopMode;
						currentIndexSnapshot = _currentIndex;
					}

					var endedPath = _activeMediaFilePath;
					var endedDur = Math.Max(GetPlaybackLengthMs(), _lastKnownDurationMs);
					if (!string.IsNullOrWhiteSpace(endedPath))
					{
						_lastKnownPositionMs = 0;
						await SavePlaybackPositionAsync(endedPath, 0, endedDur, reachedEnd: true).ConfigureAwait(true);
						_activeMediaFilePath = null;
						_activeMediaGeneration++;
					}

					if (_stopAfter == AfterThisVideo)
					{
						var endedName = Path.GetFileName(endedPath ?? string.Empty);
						await StopAndDisposeCurrentMediaAsync().ConfigureAwait(true);
						EndStopAfter();
						SetStatusAndAnnounce(UiStrings.Format("Status_StoppedAfterVideo", endedName));
						return;
					}
					if (currentLoopMode == LoopMode.One)
					{
						// Only replay if we have a valid current index
						if (currentIndexSnapshot >= 0)
						{
							Logger.Log(Logger.Level.Debug, $"Loop One: Replaying current video (index {currentIndexSnapshot})");
							await PlayCurrentInternalAsync(currentIndexSnapshot, allowResume: false).ConfigureAwait(true);
						}
						else
						{
							Logger.Log(Logger.Level.Debug, $"Loop One: No current video to replay, playing first");
							await PlayCurrentInternalAsync(0, allowResume: false).ConfigureAwait(true);
						}
						return;
					}
					Logger.Log(Logger.Level.Debug, $"End of video: Loop mode is {currentLoopMode}, playing next");
					await PlayNextInternalAsync().ConfigureAwait(true);
				});
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"EndReached error: {ex.Message}");
			}
		}

		private static bool IsContextMenuKey(KeyEventArgs e) =>
			e.KeyCode == Keys.Apps || (e.Shift && e.KeyCode == Keys.F10);

		private void OnMainFormKeyDown(object? sender, KeyEventArgs e)
		{
			if (!IsReady) return;
			if (e.KeyData == (Keys.Control | Keys.F))
			{
				if (_isFullscreen) ExitFullscreen();
				_filterSearchStrip.Focus();
				_filterSearchStrip.SelectAll();
				e.Handled = true;
				e.SuppressKeyPress = true;
				return;
			}

			// They write nothing, so they work from a text box too.
			if (e.Modifiers == Keys.None && HandleMediaKey(e.KeyCode))
			{
				e.Handled = true;
				e.SuppressKeyPress = true;
				return;
			}

			if (UiInputFocus.ShouldDeferToFocusedEditor(ActiveControl))
				return;

			// Alt combinations belong to menu mnemonics; Ctrl/Shift combinations are listed explicitly.
			if (e.Alt || _keyCameWithAlt) return;

			var focused = FindFocusedControl();
			var volumeFocused = focused != null && ReferenceEquals(focused, _volumeBar);
			var playlistFocused = _playlistView != null && _playlistView.Focused;
			var seekBarFocused = _seekBar != null && _seekBar.Focused;
			var thumbnailsFocused = playlistFocused && _playlistViewMode == PlaylistViewMode.Thumbnails;
			bool handled = true;
			switch (e.KeyData)
			{
				case Keys.Space when focused is not ButtonBase:
					_ = TogglePlayPauseAsync();
					break;
				case Keys.Oemcomma when seekBarFocused:
					StepSeekPreviewMarker(-1);
					break;
				case Keys.OemPeriod when seekBarFocused:
					StepSeekPreviewMarker(1);
					break;
				case Keys.Enter when seekBarFocused && _keyboardSeekPreviewMs.HasValue:
					_ = CommitSeekPreviewMarkerAsync();
					break;
				case Keys.Enter when playlistFocused:
					_ = PlaySelectedAsync();
					break;
				case Keys.Delete when playlistFocused:
					_ = RemoveSelectedFromPlaylistAsync();
					break;
				case Keys.Alt | Keys.Up when playlistFocused:
					_ = MoveSelectedAsync(-1);
					break;
				case Keys.Alt | Keys.Down when playlistFocused:
					_ = MoveSelectedAsync(1);
					break;
				case Keys.Control | Keys.Z:
					_ = UndoPlaylistEditAsync();
					break;
				case Keys.Control | Keys.Y:
					_ = RedoPlaylistEditAsync();
					break;
				case Keys.Q:
					QueueSelectedToPlayNext();
					break;
				case Keys.Right when volumeFocused:
					ChangeVolume(5);
					break;
				case Keys.Left when volumeFocused:
					ChangeVolume(-5);
					break;
				case Keys.Right when !thumbnailsFocused:
					SeekRelative(5);
					break;
				case Keys.Left when !thumbnailsFocused:
					SeekRelative(-5);
					break;
				case Keys.Shift | Keys.Right:
					SeekRelative(30);
					break;
				case Keys.Shift | Keys.Left:
					SeekRelative(-30);
					break;
				case Keys.Control | Keys.Shift | Keys.Left:
					MoveActivePlaylistColumn(-1);
					break;
				case Keys.Control | Keys.Shift | Keys.Right:
					MoveActivePlaylistColumn(1);
					break;
				case Keys.Up when !playlistFocused:
				case Keys.Control | Keys.Up:
					ChangeVolume(5);
					break;
				case Keys.Down when !playlistFocused:
				case Keys.Control | Keys.Down:
					ChangeVolume(-5);
					break;
				case Keys.Escape:
					if (IsSeekPreviewVisible) HideSeekPreview();
					else if (_isFullscreen) ExitFullscreen();
					else handled = false;
					break;
				case Keys.F:
				case Keys.F11:
					ToggleFullscreen();
					break;
				case Keys.F1 when _isFullscreen:
					ShowKeyboardShortcuts();
					break;
				case Keys.Control | Keys.Shift | Keys.N:
					_ = NextChapterAsync();
					break;
				case Keys.Control | Keys.Shift | Keys.P:
					_ = PreviousChapterAsync();
					break;
				case Keys.Control | Keys.R when _isFullscreen:
					_ = ContinueWatchingAsync();
					break;
				case Keys.Control | Keys.E when _isFullscreen:
					ShowPictureAndSoundDialog();
					break;
				case Keys.M:
					ToggleMute();
					break;
				case Keys.N:
					_ = PlayNextAsync();
					break;
				case Keys.P:
					_ = PlayPreviousAsync();
					break;
				case Keys.OemOpenBrackets:
					StepPlaybackRate(increase: false);
					break;
				case Keys.OemCloseBrackets:
					StepPlaybackRate(increase: true);
					break;
				case Keys.C:
					CycleCropPreset();
					break;
				case Keys.Z:
					ToggleZoomToFill();
					break;
				case Keys.D:
					CycleDeinterlaceMode();
					break;
				case Keys.E:
					_ = StepFrameAsync();
					break;
				case Keys.Shift | Keys.E:
					_ = StepFrameBackAsync();
					break;
				case Keys.Shift | Keys.S:
					_ = SaveStillFrameAsync();
					break;
				case Keys.Shift | Keys.A:
					MarkAbRepeatA();
					break;
				case Keys.Shift | Keys.B:
					MarkAbRepeatB();
					break;
				case Keys.Shift | Keys.C:
					ClearAbRepeat();
					break;
				case Keys.Control | Keys.Shift | Keys.T:
					PromptLoadExternalSubtitle();
					break;
				case Keys.Control | Keys.Shift | Keys.L:
					ShowFindSubtitlesDialog();
					break;
				case Keys.G:
					AdjustSubtitleDelay(-1);
					break;
				case Keys.H:
					AdjustSubtitleDelay(1);
					break;
				case Keys.J:
					AdjustAudioDelay(-1);
					break;
				case Keys.K:
					AdjustAudioDelay(1);
					break;
				case Keys.Shift | Keys.D:
					ResetDelays();
					break;
				case Keys.Control | Keys.D:
					_ = PromptAddBookmarkAsync();
					break;
				case Keys.Control | Keys.G:
					_ = PromptGoToTimeAsync();
					break;
				case Keys.Control | Keys.Shift | Keys.B:
					ShowManageBookmarksDialog();
					break;
				case Keys.Control | Keys.Shift | Keys.F:
					ShowFindBookmarksDialog();
					break;
				case Keys.F2:
					_ = JumpToAdjacentBookmarkAsync(forward: true);
					break;
				case Keys.Shift | Keys.F2:
					_ = JumpToAdjacentBookmarkAsync(forward: false);
					break;
				default:
					handled = false;
					break;
			}
			if (handled)
			{
				e.Handled = true;
				e.SuppressKeyPress = true;
			}
		}

		private void SeekRelative(int seconds) => _ = SeekRelativeCoreAsync(seconds);

		private Task SeekRelativeCoreAsync(int seconds) =>
			RunPlaybackActionAsync(async () =>
			{
				if (_playbackBackend == null || !_playbackBackend.IsSeekable) return;
				var length = _playbackBackend.Length;
				var newTime = Math.Max(0, GetPlaybackTimeMs() + seconds * 1000L);
				// An unknown length (0 or -1) must not clamp every seek back to the start.
				if (length > 0) newTime = Math.Min(length, newTime);
				SeekToTime(_playbackBackend, newTime);
				UpdatePlaybackUi();
				UiHelpers.SafeInvoke(this, () => ShowPictureMessage(UiStrings.Format("Status_JumpedToTime", VideoFileInfo.FormatTime(newTime)), replacesLast: true), "SeekRelative");
				await Task.CompletedTask;
			});

		private void ChangeVolume(int delta)
		{
			var newValue = Math.Max(_volumeBar.Minimum, Math.Min(_volumeBar.Maximum, _volumeBar.Value + delta));
			_volumeBar.Value = newValue;
			ShowPictureMessage(VolumeTrackBar.FormatAccessibleState(newValue, _isMuted), replacesLast: true);
		}
	}
}
