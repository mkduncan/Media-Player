using System;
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

		// VLC unloads its plugins when its last instance is released and loads them again for the next one, and
		// loading them for the 67th time in one process ends in abort(). This idle instance, kept until the process
		// ends, keeps them loaded, so that the engine can be started again any number of times.
		private static readonly Lazy<LibVLC> VlcPluginHolder = new(
			() => new LibVLC(VlcMediaOptions.BuildLibVlcStartupArguments(AudioNormalizationMode.None)),
			LazyThreadSafetyMode.PublicationOnly);

		private bool CreateLibVlcEngine(AudioNormalizationMode normalizationMode)
		{
			_libVLC = new LibVLC(VlcMediaOptions.BuildLibVlcStartupArguments(normalizationMode));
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

			_playbackBackend = null;
			_mediaPlayer = null;
			_libVLC = null;

			await Task.Run(() =>
			{
				try { oldBackend?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Debug, $"Old media player dispose: {ex.Message}"); }
				try { oldLib?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Debug, $"Old LibVLC dispose: {ex.Message}"); }
			}).ConfigureAwait(false);

			var mode = _audioNormalization;
			// Awaited, so callers can play on the new engine as soon as this returns.
			await UiHelpers.RunOnUiThreadAsync(this, () =>
			{
				CreateLibVlcEngine(mode);
				if (_videoView != null)
				{
					_videoView.MediaPlayer = _mediaPlayer;
				}
				ApplyVideoScaling();
			}, "ReinitializeLibVlcEngine").ConfigureAwait(false);
		}
	}
}
