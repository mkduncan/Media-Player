using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private void WireMediaPlayerEvents()
		{
			if (_playbackBackend == null) return;

			// Callbacks execute on LibVLC native threads; NEVER call back into LibVLC (not even IsPlaying)
			// from inside any callback — always post to the UI thread first.
			_playbackBackend.EndReached += (_, __) =>
			{
				if (_isClosing) return;
				UiHelpers.SafeInvoke(this, () => _ = MediaPlayer_EndReachedAsync(), "EndReached");
			};
			_playbackBackend.Playing += (_, __) => PostPlayerStateFromCallback(PlayerState.Playing);
			_playbackBackend.Paused += (_, __) => PostPlayerStateFromCallback(PlayerState.Paused);
			_playbackBackend.Stopped += (_, __) => PostPlayerStateFromCallback(PlayerState.Stopped);
			_playbackBackend.TimingRepairPlays += (sender, __) => UiHelpers.SafeInvoke(this, () => _ = FinishTimingRepairAsync((IPlaybackBackend)sender!), "TimingRepairPlays");
			_playbackBackend.EncounteredError += (_, __) =>
			{
				PostPlayerStateFromCallback(PlayerState.Error);
				if (_isClosing) return;
				UiHelpers.SafeInvoke(this, () => _ = MediaPlayer_EncounteredErrorAsync(), "EncounteredError");
			};
			_playbackBackend.Buffering += (_, __) => PostPlayerStateFromCallback(PlayerState.Buffering);
			_playbackBackend.LengthChanged += (_, __) =>
			{
				UiHelpers.SafeInvoke(this, OnBackendLengthResolved, "LengthChanged");
				UpdatePlaybackUi();
			};
			_playbackBackend.TimeChanged += (_, timeMs) =>
			{
				// Real progress ends a run of decode failures.
				if (timeMs > 2000) Volatile.Write(ref _consecutivePlaybackErrors, 0);
				if (_abRepeatLoop.IsActive)
				{
					long t = timeMs;
					UiHelpers.SafeInvoke(this, () => OnBackendTimeChangedUi(t), "AbRepeatCheck");
				}
				UpdatePlaybackUi();
			};
			_playbackBackend.ChapterChanged += (_, __) => UiHelpers.SafeInvoke(this, SyncChaptersMenuVisibility, "ChapterChanged");
			_playbackBackend.Playing += (_, __) => UiHelpers.SafeInvoke(this, OnBackendPlayingStarted, "PlayingStarted");
		}

		internal void PostPlayerStateFromCallback(PlayerState state)
		{
			if (_isClosing) return;
			UiHelpers.SafeInvoke(this, () => UpdatePlayerState(state), "PlayerStateCallback");
		}

		private VideoTransform _activeMediaOrientation = VideoTransform.None;
		private VideoTransform _runningVlcTransform = VideoTransform.None;
		private int _engineReinitCount;

		internal VideoTransform ActiveMediaOrientationForTests => _activeMediaOrientation;
		internal VideoTransform RunningVlcTransformForTests => _runningVlcTransform;
		internal int EngineReinitCountForTests => _engineReinitCount;
		internal VideoTransform NeededVlcTransform =>
			VideoOrientationTransform.ComputeVlcFilter(_activeMediaOrientation, _videoRotation);
		internal VideoTransform ActiveVlcTransform =>
			_libVLC != null ? _runningVlcTransform : NeededVlcTransform;

		// VLC unloads its plugins when its last instance is released and loads them again for the next one, and
		// loading them for the 67th time in one process ends in abort(). This idle instance, kept until the process
		// ends, keeps them loaded, so that the engine can be started again any number of times.
		private static readonly Lazy<LibVLC> VlcPluginHolder = new(
			() => new LibVLC(VlcMediaOptions.BuildLibVlcStartupArguments(AudioNormalizationMode.None)),
			LazyThreadSafetyMode.PublicationOnly);

		private bool CreateLibVlcEngine(AudioNormalizationMode normalizationMode, VideoRotation rotation) =>
			CreateLibVlcEngine(normalizationMode, VideoOrientationTransform.FromUserRotation(rotation));

		private bool CreateLibVlcEngine(AudioNormalizationMode normalizationMode, VideoTransform transform)
		{
			_libVLC = new LibVLC(VlcMediaOptions.BuildLibVlcStartupArguments(normalizationMode, transform).Concat(_subtitleLook.ToVlcArguments()).ToArray());
			_libVLC.Log += (_, e) => Logger.Log(Logger.Level.Info, $"vlc {e.Level} {e.Module}: {e.Message}");
			_runningVlcTransform = transform;
			_runningSubtitleLook = _subtitleLook;
			_ = VlcPluginHolder.Value;
			_playbackBackend = new LibVlcPlaybackBackend(_libVLC, () => Volatile.Read(ref _videoViewHandle));
			_playbackBackend.ApplyPictureAdjustments(_pictureAdjustments);
			_playbackBackend.ApplyEqualizer(_equalizerSettings);
			_mediaPlayer = _playbackBackend.NativePlayer;
			WireMediaPlayerEvents();
			return true;
		}

		private async Task ReinitializeLibVlcEngineAsync()
		{
			await StopAndDisposeCurrentMediaAsync().ConfigureAwait(false);
			// The face-analysis worker snapshots the player; it must be gone before the player is disposed.
			await StopFaceAnalysisWorkerAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

			var oldBackend = _playbackBackend;
			var oldLib = _libVLC;
			// A test's own backend has no engine that could be started again.
			if (oldLib == null) return;

			_playbackBackend = null;
			_mediaPlayer = null;
			_libVLC = null;

			await Task.Run(() =>
			{
				try { oldBackend?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Debug, $"Old media player dispose: {ex.Message}"); }
				try { oldLib?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Debug, $"Old LibVLC dispose: {ex.Message}"); }
			}).ConfigureAwait(false);

			var mode = _audioNormalization;
			var transform = NeededVlcTransform;
			// Awaited, so callers can play on the new engine as soon as this returns.
			await UiHelpers.RunOnUiThreadAsync(this, () =>
			{
				CreateLibVlcEngine(mode, transform);
				_engineReinitCount++;
				if (_videoView != null)
				{
					_videoView.MediaPlayer = _mediaPlayer;
				}
				ApplyVideoScaling();
			}, "ReinitializeLibVlcEngine").ConfigureAwait(false);
		}

		/// <summary>Starts VLC again, for a setting that it reads only then, and comes back to the same place in the video.</summary>
		private async Task RestartEngineKeepingPlaceAsync()
		{
			var backend = _playbackBackend;
			bool hadMedia = backend?.HasMedia == true;
			bool wasPlaying = backend?.IsPlaying == true;
			Logger.Log(Logger.Level.Info, $"restart: playing {wasPlaying}, paused {backend?.IsPaused}");
			long positionMs = hadMedia ? GetPositionToKeepMs(backend) : 0L;
			int index;
			lock (_stateLock) index = _currentIndex;
			if (!hadMedia)
			{
				_activeMediaOrientation = VideoTransform.None;
			}

			await ReinitializeLibVlcEngineAsync().ConfigureAwait(true);
			if (index < 0 || !hadMedia) return;
			// The video is opened anew, but it only goes on, so a mark that it got since then still holds.
			var openedUtc = _activeMediaOpenedUtc;
			bool started = await PlayCurrentInternalAsync(index, allowResume: false, startPositionMs: positionMs, startSilently: !wasPlaying).ConfigureAwait(true);
			_activeMediaOpenedUtc = openedUtc;
			if (started && !wasPlaying && _playbackBackend is { } restarted) await PauseAtFirstPictureAsync(restarted, positionMs).ConfigureAwait(true);
		}

		/// <summary>
		/// VLC shows nothing for a video that is paused before its first picture, so it plays that long without sound.
		/// It can take six seconds until VLC pauses: when a subtitle is due at this place and a subtitle file next to the
		/// video takes its turn, VLC first waits that long for a picture to draw the subtitle on.
		/// </summary>
		private async Task PauseAtFirstPictureAsync(IPlaybackBackend backend, long positionMs)
		{
			var deadline = Environment.TickCount64 + 3_000;
			while (Environment.TickCount64 < deadline && !_isClosing && !(backend.IsPlaying && backend.Time > 0))
			{
				await Task.Delay(20).ConfigureAwait(true);
			}
			Logger.Log(Logger.Level.Info, $"first picture: playing {backend.IsPlaying}, time {backend.Time}, left {deadline - Environment.TickCount64}");
			await Task.Delay(60).ConfigureAwait(true);
			backend.Pause();
			deadline = Environment.TickCount64 + 15_000;
			while (Environment.TickCount64 < deadline && !_isClosing && backend.IsPlaying)
			{
				await Task.Delay(20).ConfigureAwait(true);
			}
			Logger.Log(Logger.Level.Info, $"paused: playing {backend.IsPlaying}, paused {backend.IsPaused}, time {backend.Time}, left {deadline - Environment.TickCount64}");
			backend.Volume = VolumeToSend;
			UpdatePlayerState(PlayerState.Paused);
			SeekToTime(backend, positionMs);
			_ = ShowExactFrameAsync(positionMs);
		}
	}
}
