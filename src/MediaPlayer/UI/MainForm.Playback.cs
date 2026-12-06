using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LibVLCSharp.Shared;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private bool _isSeekBarDragging;
		private bool _isVolumeBarDragging;
		private int _lastSeekDragClientX;
		private int _lastVolumeDragClientX;
		private long _lastSeekApplyTick;

		private async Task TogglePlayPauseAsync()
		{
			await RunPlaybackActionAsync(async () =>
			{
				if (_mediaPlayer == null) return;
				if (_mediaPlayer.IsPlaying)
				{
					_mediaPlayer.Pause();
					UpdatePlayerState(PlayerState.Paused);
					SetStatus("Paused");
					return;
				}

				// After Stop the media is released, so Play restarts the current entry instead of resuming.
				if (_currentIndex < 0 || _currentMedia == null)
				{
					await PlayCurrentInternalAsync();
					return;
				}

				var result = _mediaPlayer.Play();
				if (result)
				{
					UpdatePlayerState(PlayerState.Playing);
				}
				SetStatus(result ? "Playing" : "Play failed");
			});
		}

		private async Task StopPlaybackAsync()
		{
			await RunPlaybackActionAsync(async () =>
			{
				await StopAndDisposeCurrentMediaAsync();
				SetStatus("Stopped");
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
				SetStatus("Playback error");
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

		private async Task<bool> PlayCurrentInternalAsync(int? forcedIndex = null)
		{
			if (_mediaPlayer == null) return false;
			int index;
			lock (_stateLock)
			{
				if (forcedIndex.HasValue) _currentIndex = forcedIndex.Value;
				if (_currentIndex < 0) _currentIndex = 0;
				index = _currentIndex;
			}

			int attempts = 0;
			while (attempts < Constants.MaxPlaybackRetries)
			{
				int count;
				lock (_stateLock) count = _playlist.Count;
				if (count == 0)
				{
					SetStatus("Playlist is empty");
					return false;
				}
				if (index < 0 || index >= count)
				{
					index = 0;
				}
				if (await TryPlayIndexAsync(index).ConfigureAwait(true))
				{
					return true;
				}
				index = GetNextIndex(index, forward: true, count);
				if (index < 0) break;
				attempts++;
			}

			SetStatus("No playable media found");
			return false;
		}

		private async Task PlayNextInternalAsync()
		{
			VideoFileInfo[] snapshot;
			int currentIndex;
			lock (_stateLock)
			{
				snapshot = _playlist.ToArray();
				currentIndex = _currentIndex;
			}
			if (snapshot.Length == 0)
			{
				SetStatus("Playlist is empty");
				return;
			}

			var nextIndex = GetNextIndex(currentIndex, forward: true, snapshot.Length);
			if (nextIndex < 0)
			{
				SetStatus("End of playlist");
				return;
			}

			await PlayCurrentInternalAsync(nextIndex).ConfigureAwait(true);
		}

		private async Task PlayPreviousInternalAsync()
		{
			VideoFileInfo[] snapshot;
			int currentIndex;
			ShuffleMode shuffleMode;
			lock (_stateLock)
			{
				snapshot = _playlist.ToArray();
				currentIndex = _currentIndex;
				shuffleMode = _shuffleMode;
			}
			if (snapshot.Length == 0)
			{
				SetStatus("Playlist is empty");
				return;
			}

			if (currentIndex < 0 && shuffleMode == ShuffleMode.None)
			{
				await PlayCurrentInternalAsync(0).ConfigureAwait(true);
				return;
			}

			var prevIndex = GetNextIndex(currentIndex, forward: false, snapshot.Length);
			if (prevIndex < 0)
			{
				SetStatus("Start of playlist");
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

		private async Task<bool> TryPlayIndexAsync(int index)
		{
			if (_mediaPlayer == null || _libVLC == null) return false;
			VideoFileInfo? file;
			lock (_stateLock)
			{
				if (index < 0 || index >= _playlist.Count) return false;
				file = _playlist[index];
			}
			if (file == null || !System.IO.File.Exists(file.FilePath))
			{
				SetStatus("File missing");
				return false;
			}

			await StopAndDisposeCurrentMediaAsync().ConfigureAwait(true);
			Media? media = null;
			try
			{
				media = CreateMedia(file.FilePath);
				_mediaPlayer.Media = media;
				var rateResult = _mediaPlayer.SetRate(_playbackRate);
				if (rateResult < 0)
				{
					Logger.Log(Logger.Level.Debug, "Failed to apply playback rate");
				}
				_mediaPlayer.Volume = _isMuted ? 0 : _volumeBar.Value;
				
				// Run Play() on background thread to avoid UI freezing on unmanaged I/O
				var started = await Task.Run(() => _mediaPlayer.Play()).ConfigureAwait(true);
				if (!started)
				{
					try { _mediaPlayer.Media = null; } catch { }
					media.Dispose();
					return false;
				}

				lock (_stateLock)
				{
					_currentIndex = index;
					_currentMedia = media;
					_currentlyPlayingVideoName = file.Filename;
					if (_shuffleMode == ShuffleMode.All && _shuffledIndices.Count > 0)
					{
						_shuffledPosition = _shuffledIndices.IndexOf(index);
					}
				}
				SetStatus($"Playing: {file.Filename}");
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
				bool adopted;
				lock (_stateLock)
				{
					adopted = media != null && ReferenceEquals(_currentMedia, media);
				}
				// Once the media is the current media, StopAndDisposeCurrentMediaAsync owns it; disposing it here
				// would leave the player holding a freed native object.
				if (!adopted && media != null)
				{
					try { _mediaPlayer.Media = null; } catch (Exception detachEx) { Logger.Log(Logger.Level.Debug, $"Detach media after error: {detachEx.Message}"); }
					try { media.Dispose(); } catch (Exception disposeEx) { Logger.Log(Logger.Level.Warning, $"Failed to dispose media after error: {disposeEx.Message}"); }
				}
				return false;
			}
		}

		private Media CreateMedia(string filePath)
		{
			if (_libVLC == null) throw new InvalidOperationException("LibVLC not initialized");
			Media media;
			if (PathValidator.TryCreateFileUri(filePath, out var uri) && uri != null)
			{
				media = new Media(_libVLC, uri);
			}
			else
			{
				media = new Media(_libVLC, filePath, FromType.FromPath);
			}
			ApplyMediaOptions(media);
			return media;
		}

		private void ApplyMediaOptions(Media media)
		{
			foreach (var option in VlcMediaOptions.GetVideoRotationOptions(_videoRotation))
			{
				media.AddOption(option);
			}
		}

		private async Task StopAndDisposeCurrentMediaAsync()
		{
			if (_mediaPlayer == null) return;
			Media? mediaToDispose = null;
			PlayerState playerState;
			lock (_stateLock)
			{
				mediaToDispose = _currentMedia;
				_currentMedia = null;
				_currentlyPlayingVideoName = null;
				playerState = _playerState;
			}
			if (mediaToDispose == null) return;

			var shouldStop =
				_mediaPlayer.IsPlaying ||
				playerState == PlayerState.Playing ||
				playerState == PlayerState.Paused ||
				playerState == PlayerState.Buffering ||
				playerState == PlayerState.Opening ||
				playerState == PlayerState.Seeking;

			OnPlaybackStoppedForFaceAnalysis();

			try
			{
				if (shouldStop)
				{
					// libvlc_media_player_stop is synchronous in LibVLC 3, so no settle delay is needed.
					await Task.Run(() =>
					{
						try { _mediaPlayer.Stop(); } catch (Exception ex) { Logger.Log(Logger.Level.Debug, $"Media stop: {ex.Message}"); }
					}).ConfigureAwait(false);
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Stop media failed: {ex.Message}");
			}

			var player = _mediaPlayer;
			await Task.Run(() =>
			{
				try { player.Media = null; } catch { }
				try { mediaToDispose.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose media: {ex.Message}"); }
			}).ConfigureAwait(false);

			UiHelpers.SafeInvoke(this, () =>
			{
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
			var player = _mediaPlayer;
			if (player == null) return false;
			return TransportButtonState.ShouldShowPauseIcon(player.IsPlaying, _playerState);
		}

		private void SyncPlayPauseButtonIcon()
		{
			UiHelpers.SafeInvoke(this, () =>
			{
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
			var label = icon == IconType.Pause ? "Pause" : "Play";
			_playPauseButton.AccessibleName = label;
			_toolTip.SetToolTip(_playPauseButton, $"{label} (Space)");
		}

		private long GetPlaybackLengthMs()
		{
			var player = _mediaPlayer;
			if (player != null)
			{
				var length = player.Length;
				if (length > 0) return length;
			}

			var media = _currentMedia;
			if (media != null)
			{
				var mediaDuration = media.Duration;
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
			var player = _mediaPlayer;
			if (player == null) return 0;
			var time = player.Time;
			return time > 0 ? time : 0;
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

		private void UpdatePlaybackUi()
		{
			UiHelpers.SafeInvoke(this, () =>
			{
				if (_mediaPlayer == null) return;
				var length = GetPlaybackLengthMs();
				var time = GetPlaybackTimeMs();
				if (!_isSeekBarDragging && length > 0)
				{
					var percent = Math.Min(1.0, Math.Max(0.0, (double)time / length));
					var newSeek = (int)(percent * Constants.SeekBarMaxValue);
					if (newSeek != _lastSeekBarValue)
					{
						_seekBar.Value = newSeek;
						_lastSeekBarValue = newSeek;
					}
				}
				else if (!_isSeekBarDragging && _lastSeekBarValue != 0 && length <= 0 && !IsTransportPlaying())
				{
					_seekBar.Value = 0;
					_lastSeekBarValue = 0;
				}

				SetElapsedTimeLabel(time);
				SetDurationLabel(length);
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

				SyncPlaybackUiTimer();
			}, "UpdatePlaybackUi");
		}

		private ListViewItem? _nowPlayingItem;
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

			string? currentFilePath = null;
			lock (_stateLock)
			{
				if (_currentIndex >= 0 && _currentIndex < _playlist.Count)
				{
					currentFilePath = _playlist[_currentIndex].FilePath;
				}
			}

			ListViewItem? item = null;
			if (!string.IsNullOrWhiteSpace(currentFilePath))
			{
				_filePathToListViewItem.TryGetValue(currentFilePath, out item);
			}

			if (_nowPlayingItem != null && !ReferenceEquals(_nowPlayingItem, item) && _nowPlayingItem.ListView != null)
			{
				_nowPlayingItem.Font = _playlistView.Font;
				_nowPlayingItem.BackColor = _playlistView.BackColor;
			}
			_nowPlayingItem = item;
			if (item == null) return;

			if (_nowPlayingFont == null || !_nowPlayingFont.Size.Equals(_playlistView.Font.Size))
			{
				_nowPlayingFont?.Dispose();
				_nowPlayingFont = new Font(_playlistView.Font, FontStyle.Bold);
			}
			item.Font = _nowPlayingFont;
			item.BackColor = ThemeManager.Blend(_themeColors.ListBackground, _themeColors.Accent, 0.28f);
			if (reveal)
			{
				item.EnsureVisible();
			}
		}


		private void SeekBar_MouseDown(object? sender, MouseEventArgs e)
		{
			if (_mediaPlayer == null) return;
			_isSeekBarDragging = true;
			_seekBar.Capture = true;
			_lastSeekDragClientX = e.X;
			UpdateSeekBarValueFromMouse(e.X);
			ApplySeekFromTrackBar(force: true);
			ShowSeekDragTooltip(e.X);
		}

		private void SeekBar_MouseMove(object? sender, MouseEventArgs e)
		{
			if (!_isSeekBarDragging) return;
			_lastSeekDragClientX = e.X;
			UpdateSeekBarValueFromMouse(e.X);
			ApplySeekFromTrackBar(force: false);
			ShowSeekDragTooltip(e.X);
		}

		private void SeekBar_MouseUp(object? sender, MouseEventArgs e)
		{
			if (_mediaPlayer == null) return;
			UpdateSeekBarValueFromMouse(e.X);
			var appliedDirectly = ApplySeekFromTrackBar(force: true);
			var finalPercent = _seekBar.Value / (float)Constants.SeekBarMaxValue;
			_isSeekBarDragging = false;
			_seekBar.Capture = false;
			_seekDragToolTip.Hide(_seekBar);
			if (!appliedDirectly)
			{
				_ = RunPlaybackActionAsync(async () =>
				{
					if (_mediaPlayer == null) return;
					_mediaPlayer.Position = finalPercent;
					UpdatePlaybackUi();
					await Task.CompletedTask;
				});
			}
		}

		private void SeekBar_Scroll(object? sender, EventArgs e)
		{
			if (_mediaPlayer == null || !_isSeekBarDragging) return;
			ApplySeekFromTrackBar(force: false);
			ShowSeekDragTooltip(_lastSeekDragClientX);
		}

		private void UpdateSeekBarValueFromMouse(int clientX)
		{
			int trackWidth = _seekBar.Width;
			if (trackWidth <= 0) return;
			float percent = Math.Clamp((float)clientX / trackWidth, 0f, 1f);
			int value = (int)(percent * Constants.SeekBarMaxValue);
			if (_seekBar.Value != value)
			{
				_seekBar.Value = value;
			}
		}

		private bool IsPlaybackActionInProgress => _playbackSemaphore.CurrentCount == 0;

		private bool ApplySeekFromTrackBar(bool force)
		{
			var player = _mediaPlayer;
			if (player == null || !_isSeekBarDragging) return false;

			var percent = _seekBar.Value / (float)Constants.SeekBarMaxValue;
			var length = GetPlaybackLengthMs();
			var previewTime = length > 0 ? (long)(length * percent) : 0;
			SetElapsedTimeLabel(previewTime);
			_lastSeekBarValue = _seekBar.Value;

			if (!SeekGate.ShouldAllowDirectSeek(_isClosing, playerIsNull: false, IsPlaybackActionInProgress)) return false;

			var now = Environment.TickCount64;
			if (!force && now - _lastSeekApplyTick < Constants.SeekDragApplyIntervalMs) return false;
			_lastSeekApplyTick = now;
			player.Position = percent;
			return true;
		}

		private void ShowSeekDragTooltip(int clientX)
		{
			if (_mediaPlayer == null) return;
			var length = GetPlaybackLengthMs();
			var percent = _seekBar.Value / (float)Constants.SeekBarMaxValue;
			var timeMs = length > 0 ? (long)(length * percent) : 0;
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
			if (_mediaPlayer == null) return;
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
			_mediaPlayer.Volume = _volumeBar.Value;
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
			if (_mediaPlayer == null) return;
			SetMuted(!_isMuted);
		}

		private void SetMuted(bool muted)
		{
			if (_mediaPlayer == null) return;
			if (_isMuted == muted) return;
			if (muted)
			{
				_volumeBeforeMute = _volumeBar.Value;
				_isMuted = true;
				_mediaPlayer.Volume = 0;
				SetStatus("Muted");
			}
			else
			{
				_isMuted = false;
				_mediaPlayer.Volume = _volumeBeforeMute;
				_volumeBar.Value = Math.Max(_volumeBar.Minimum, Math.Min(_volumeBar.Maximum, _volumeBeforeMute));
				SetStatus("Unmuted");
			}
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
			var label = _isMuted ? "Unmute" : "Mute";
			_muteButton.AccessibleName = label;
			_toolTip.SetToolTip(_muteButton, $"{label} (M)");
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
			SetStatus($"Shuffle: {DescribeShuffleMode(_shuffleMode)}");
			UpdateShuffleButtonImage();
			RequestSaveUserSettings();
		}

		internal static string DescribeShuffleMode(ShuffleMode mode) => mode switch
		{
			ShuffleMode.All => "Shuffle all",
			ShuffleMode.Random => "Random",
			_ => "Off"
		};

		internal static string DescribeLoopMode(LoopMode mode) => mode switch
		{
			LoopMode.One => "Repeat one",
			LoopMode.All => "Repeat all",
			_ => "Off"
		};

		/// <summary>Accent color for an active mode icon, adjusted to stay legible on the control bar.</summary>
		private Color ActiveModeColor => ThemeManager.EnsureContrast(_themeColors.Accent, _themeColors.ControlBackground);

		internal static IconType GetShuffleIconType(ShuffleMode mode) =>
			mode == ShuffleMode.Random ? IconType.ShuffleRandom : IconType.Shuffle;

		/// <summary>Off shows the plain icon; on shows it in the accent color with a dot underneath.</summary>
		private void UpdateShuffleButtonImage()
		{
			var on = _shuffleMode != ShuffleMode.None;
			_shuffleButton.ShowIndicator = on;
			ApplyButtonIcon(_shuffleButton, GetShuffleIconType(_shuffleMode), on ? ActiveModeColor : null);
			var state = on ? DescribeShuffleMode(_shuffleMode) : "Shuffle: Off";
			_shuffleButton.AccessibleDescription = state;
			_toolTip.SetToolTip(_shuffleButton, $"{state}{Environment.NewLine}Click to change, right-click to choose");
		}

		internal static IconType GetLoopIconType(LoopMode mode) =>
			mode == LoopMode.One ? IconType.RepeatOne : IconType.Repeat;

		private void SyncLoopButtonImage()
		{
			var on = _loopMode != LoopMode.None;
			_loopButton.ShowIndicator = on;
			ApplyButtonIcon(_loopButton, GetLoopIconType(_loopMode), on ? ActiveModeColor : null);
			var state = on ? DescribeLoopMode(_loopMode) : "Repeat: Off";
			_loopButton.AccessibleDescription = state;
			_toolTip.SetToolTip(_loopButton, $"{state}{Environment.NewLine}Click to change, right-click to choose");
		}

		private void CycleLoopMode()
		{
			var next = _loopMode switch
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
			SetStatus($"Repeat: {DescribeLoopMode(_loopMode)}");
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
				AddCheckedMenuItem(menu, "Unmuted", !_isMuted, GetVolumeIconType(false, _isMuted ? _volumeBeforeMute : _volumeBar.Value), () => SetMuted(false));
				AddCheckedMenuItem(menu, "Muted", _isMuted, IconType.Mute, () => SetMuted(true));
			});
		}

		private void ShowShuffleContextMenu(Control anchor, Point location)
		{
			ShowModeContextMenu(anchor, location, menu =>
			{
				AddCheckedMenuItem(menu, "Off", _shuffleMode == ShuffleMode.None, null, () => SetShuffleMode(ShuffleMode.None));
				AddCheckedMenuItem(menu, "Shuffle all", _shuffleMode == ShuffleMode.All, IconType.Shuffle, () => SetShuffleMode(ShuffleMode.All));
				AddCheckedMenuItem(menu, "Random", _shuffleMode == ShuffleMode.Random, IconType.ShuffleRandom, () => SetShuffleMode(ShuffleMode.Random));
			});
		}

		private void ShowLoopContextMenu(Control anchor, Point location)
		{
			ShowModeContextMenu(anchor, location, menu =>
			{
				AddCheckedMenuItem(menu, "Off", _loopMode == LoopMode.None, null, () => SetLoopMode(LoopMode.None));
				AddCheckedMenuItem(menu, "Repeat all", _loopMode == LoopMode.All, IconType.Repeat, () => SetLoopMode(LoopMode.All));
				AddCheckedMenuItem(menu, "Repeat one", _loopMode == LoopMode.One, IconType.RepeatOne, () => SetLoopMode(LoopMode.One));
			});
		}

		private void ShowModeContextMenu(Control anchor, Point location, Action<ContextMenuStrip> build)
		{
			var menu = BuildThemedContextMenu();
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
			if (_mediaPlayer != null && _currentMedia != null)
			{
				_mediaPlayer.SetRate(_playbackRate);
			}
			SetStatus($"Speed: {rate:0.##}×");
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
			if (_mediaPlayer == null) return;
			ApplyVideoScaling();
			SetStatus(DescribeDisplayMode(_displayMode));
			SyncMenuCheckedStates();
			SyncFaceOverlayLayout();
			RequestSaveUserSettings();
		}

		/// <summary>Applies the current display mode to VLC. Stretch depends on the view size, so it is
		/// re-applied whenever the video view is resized.</summary>
		private void ApplyVideoScaling()
		{
			var player = _mediaPlayer;
			if (player == null) return;
			switch (_displayMode)
			{
				case VideoDisplayMode.Stretch when _videoView.Width > 0 && _videoView.Height > 0:
					player.AspectRatio = $"{_videoView.Width}:{_videoView.Height}";
					player.Scale = 0;
					break;
				case VideoDisplayMode.Native:
					player.AspectRatio = null;
					player.Scale = 1;
					break;
				default:
					player.AspectRatio = null;
					player.Scale = 0;
					break;
			}
		}

		internal static string DescribeDisplayMode(VideoDisplayMode mode) => mode switch
		{
			VideoDisplayMode.FitFrame => "Fit to window",
			VideoDisplayMode.Stretch => "Stretch to fill",
			VideoDisplayMode.Native => "Original size",
			VideoDisplayMode.Fullscreen => "Full screen",
			_ => mode.ToString()
		};

		private void ToggleFullscreen()
		{
			if (_isFullscreen)
			{
				ExitFullscreen();
			}
			else
			{
				EnterFullscreen();
			}
		}

		private void EnterFullscreen()
		{
			if (_isFullscreen) return;
			_panel1CollapsedBeforeFullscreen = _splitContainer.Panel1Collapsed;
			_playlistViewModeBeforeFullscreen = _playlistViewMode;
			_windowStateBeforeFullscreen = WindowState;
			_previousBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
			// Going through Normal makes Windows re-evaluate the maximized size without the frame,
			// so the borderless window covers the taskbar.
			if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
			FormBorderStyle = FormBorderStyle.None;
			WindowState = FormWindowState.Maximized;
			_menuStrip.Visible = false;
			_ffmpegNoticeVisibleBeforeFullscreen = _ffmpegNoticeBar.Visible;
			_ffmpegNoticeBar.Visible = false;
			_statusStrip.Visible = false;
			_splitContainer.Panel1Collapsed = true;
			_isFullscreen = true;
			SyncMenuCheckedStates();
			SyncFaceOverlayLayout();
		}

		private void ExitFullscreen()
		{
			if (!_isFullscreen) return;
			FormBorderStyle = FormBorderStyle.Sizable;
			WindowState = FormWindowState.Normal;
			if (_previousBounds != Rectangle.Empty) Bounds = _previousBounds;
			if (_windowStateBeforeFullscreen == FormWindowState.Maximized) WindowState = FormWindowState.Maximized;
			_menuStrip.Visible = true;
			_ffmpegNoticeBar.Visible = _ffmpegNoticeVisibleBeforeFullscreen && !_ffmpegNoticeDismissed;
			_statusStrip.Visible = true;
			_splitContainer.Panel1Collapsed = _playlistViewModeBeforeFullscreen == PlaylistViewMode.Hidden
				|| _panel1CollapsedBeforeFullscreen;
			_isFullscreen = false;
			if (_displayMode == VideoDisplayMode.Fullscreen)
			{
				_displayMode = VideoDisplayMode.FitFrame;
			}
			SyncMenuCheckedStates();
			SyncFaceOverlayLayout();
		}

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
				name = _currentlyPlayingVideoName ?? "this file";
				count = _playlist.Count;
			}
			var errors = Interlocked.Increment(ref _consecutivePlaybackErrors);
			Logger.Log(Logger.Level.Warning, $"Playback error on {name} ({errors} in a row)");
			if (count <= 1 || errors >= Math.Min(count, Constants.MaxPlaybackRetries))
			{
				await StopPlaybackAsync();
				SetStatus($"Couldn't play {name}");
				return;
			}
			SetStatus($"Couldn't play {name}; skipping");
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

					if (currentLoopMode == LoopMode.One)
					{
						// Only replay if we have a valid current index
						if (currentIndexSnapshot >= 0)
						{
							Logger.Log(Logger.Level.Debug, $"Loop One: Replaying current video (index {currentIndexSnapshot})");
							await PlayCurrentInternalAsync(currentIndexSnapshot).ConfigureAwait(true);
						}
						else
						{
							Logger.Log(Logger.Level.Debug, $"Loop One: No current video to replay, playing first");
							await PlayCurrentInternalAsync(0).ConfigureAwait(true);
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

			if (UiInputFocus.ShouldDeferToFocusedEditor(ActiveControl))
				return;

			// Alt combinations belong to menu mnemonics; Ctrl/Shift combinations are listed explicitly.
			if (e.Alt) return;

			var playlistFocused = _playlistView != null && _playlistView.Focused;
			bool handled = true;
			switch (e.KeyData)
			{
				case Keys.Space when ActiveControl is not Button:
					_ = TogglePlayPauseAsync();
					break;
				case Keys.Enter when playlistFocused:
					_ = PlaySelectedAsync();
					break;
				case Keys.Delete when playlistFocused:
					_ = RemoveSelectedFromPlaylistAsync();
					break;
				case Keys.Right:
					SeekRelative(5);
					break;
				case Keys.Left:
					SeekRelative(-5);
					break;
				case Keys.Shift | Keys.Right:
					SeekRelative(30);
					break;
				case Keys.Shift | Keys.Left:
					SeekRelative(-30);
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
					if (_isFullscreen) ExitFullscreen();
					else handled = false;
					break;
				case Keys.F:
				case Keys.F11:
					ToggleFullscreen();
					break;
				case Keys.F1 when _isFullscreen:
					ShowKeyboardShortcuts();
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

		private void SeekRelative(int seconds)
		{
			_ = RunPlaybackActionAsync(async () =>
			{
				if (_mediaPlayer == null || !_mediaPlayer.IsSeekable) return;
				var length = _mediaPlayer.Length;
				var newTime = Math.Max(0, _mediaPlayer.Time + seconds * 1000L);
				// An unknown length (0 or -1) must not clamp every seek back to the start.
				if (length > 0) newTime = Math.Min(length, newTime);
				_mediaPlayer.Time = newTime;
				UpdatePlaybackUi();
				await Task.CompletedTask;
			});
		}

		private void ChangeVolume(int delta)
		{
			var newValue = Math.Max(_volumeBar.Minimum, Math.Min(_volumeBar.Maximum, _volumeBar.Value + delta));
			_volumeBar.Value = newValue;
		}
	}
}
