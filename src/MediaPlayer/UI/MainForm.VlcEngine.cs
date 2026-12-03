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
			if (_mediaPlayer == null) return;

			// EndReached fires on a LibVLC thread; LibVLC must not be re-entered from its own callbacks,
			// so auto-advance is posted (never sent) to the UI thread.
			_mediaPlayer.EndReached += (_, __) =>
			{
				if (_isClosing) return;
				UiHelpers.SafeInvoke(this, () => _ = MediaPlayer_EndReachedAsync(), "EndReached");
			};
			// Audio normalization is applied through the LibVLC instance arguments (see VlcMediaOptions).
			_mediaPlayer.Playing += (_, __) => UpdatePlayerState(PlayerState.Playing);
			_mediaPlayer.Paused += (_, __) => UpdatePlayerState(PlayerState.Paused);
			_mediaPlayer.Stopped += (_, __) => UpdatePlayerState(PlayerState.Stopped);
			_mediaPlayer.EncounteredError += (_, __) =>
			{
				UpdatePlayerState(PlayerState.Error);
				if (_isClosing) return;
				UiHelpers.SafeInvoke(this, () => _ = MediaPlayer_EncounteredErrorAsync(), "EncounteredError");
			};
			_mediaPlayer.Buffering += (_, __) => UpdatePlayerState(PlayerState.Buffering);
			_mediaPlayer.LengthChanged += (_, __) => UpdatePlaybackUi();
			_mediaPlayer.TimeChanged += (_, e) =>
			{
				// Real progress ends a run of decode failures.
				if (e.Time > 2000) Volatile.Write(ref _consecutivePlaybackErrors, 0);
				UpdatePlaybackUi();
			};
		}

		private bool CreateLibVlcEngine(AudioNormalizationMode normalizationMode)
		{
			_libVLC = new LibVLC(VlcMediaOptions.BuildLibVlcStartupArguments(normalizationMode));
			_mediaPlayer = new VlcMediaPlayer(_libVLC);
			WireMediaPlayerEvents();
			return true;
		}

		private async Task ReinitializeLibVlcEngineAsync()
		{
			await StopAndDisposeCurrentMediaAsync().ConfigureAwait(false);
			// The face-analysis worker snapshots the player; it must be gone before the player is disposed.
			await StopFaceAnalysisWorkerAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

			var oldPlayer = _mediaPlayer;
			var oldLib = _libVLC;

			_mediaPlayer = null!;
			_libVLC = null!;

			await Task.Run(() =>
			{
				try { oldPlayer?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Debug, $"Old media player dispose: {ex.Message}"); }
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
