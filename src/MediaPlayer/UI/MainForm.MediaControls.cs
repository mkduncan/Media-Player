using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>
	/// The video in Windows' own media controls, and the media keys of keyboard and headset. While the entry is there, the
	/// keys come only through Windows, or one press would count twice. Without it the program takes them itself.
	/// </summary>
	public sealed partial class MainForm
	{
		private const int MediaTimelineEveryMs = 5_000;
		private const int MediaTimelineJumpMs = 1_000;

		private bool _showInWindowsMediaControls = true;
		private bool _hasNoWindowsMediaControls;
		private WindowsMediaControls? _windowsMediaControls;
		private string? _windowsMediaTitle;
		private string? _lastVideoName;
		private MediaControlState _windowsMediaState;
		private long _windowsMediaPositionMs;
		private long _windowsMediaLengthMs;
		private float _windowsMediaRate;
		private long _windowsMediaTimelineTick;
		private ToolStripMenuItem _windowsMediaControlsMenuItem = null!;

		private int _mediaControlPresses;

		internal bool HasWindowsMediaControlsForTests => _windowsMediaControls != null;
		internal int MediaControlPressesForTests => Volatile.Read(ref _mediaControlPresses);
		internal void SetShowInWindowsMediaControlsForTests(bool show) => SetShowInWindowsMediaControls(show);

		private void SetShowInWindowsMediaControls(bool show)
		{
			_showInWindowsMediaControls = show;
			_windowsMediaControlsMenuItem.Checked = show;
			if (show) SyncWindowsMediaControls();
			else RemoveWindowsMediaControls();
			RequestSaveUserSettings();
		}

		/// <summary>Otherwise Windows goes on listing the video of a window that is gone.</summary>
		protected override void OnHandleDestroyed(EventArgs e)
		{
			RemoveWindowsMediaControls();
			base.OnHandleDestroyed(e);
		}

		private void RemoveWindowsMediaControls()
		{
			_windowsMediaControls?.Dispose();
			_windowsMediaControls = null;
		}

		/// <summary>Shows the video of now. The entry appears with the first video and stays after Stop, so that Play works again.</summary>
		private void SyncWindowsMediaControls()
		{
			if (_isClosing || _isStoppingMedia) return;
			lock (_stateLock)
			{
				bool hasVideo = _currentIndex >= 0 && _currentIndex < _playlist.Count;
				_lastVideoName = _currentlyPlayingVideoName ?? (hasVideo ? _lastVideoName : null);
			}
			// The name above is kept while the setting is off too, for the moment when it is turned on again.
			if (!_showInWindowsMediaControls || _hasNoWindowsMediaControls || !IsHandleCreated) return;
			if (_lastVideoName is not { } name)
			{
				RemoveWindowsMediaControls();
				return;
			}
			if (_windowsMediaControls is not { HasFailed: false })
			{
				_windowsMediaControls = _windowsMediaControls == null ? WindowsMediaControls.TryCreate(Handle, OnMediaControlPressed) : null;
				if (_windowsMediaControls == null)
				{
					_hasNoWindowsMediaControls = true;
					return;
				}
				_windowsMediaTitle = null;
			}
			bool isNew = _windowsMediaTitle != name;
			if (isNew)
			{
				_windowsMediaTitle = name;
				_windowsMediaControls.ShowVideo(name);
			}
			SyncWindowsMediaState(_windowsMediaControls, isNew);
		}

		private void SyncWindowsMediaState(WindowsMediaControls controls, bool isNew)
		{
			var state = IsTransportPlaying() ? MediaControlState.Playing : _playbackBackend?.HasMedia == true ? MediaControlState.Paused : MediaControlState.Stopped;
			bool stateChanged = isNew || state != _windowsMediaState;
			long now = Environment.TickCount64;
			long position = state == MediaControlState.Stopped ? 0 : GetPlaybackTimeMs();
			long length = state == MediaControlState.Stopped && !isNew ? _windowsMediaLengthMs : GetPlaybackLengthMs();
			long passed = now - _windowsMediaTimelineTick;
			// Windows counts on by itself, so it needs the place only now and then, and after a jump.
			long expected = _windowsMediaPositionMs + (_windowsMediaState == MediaControlState.Playing ? (long)(passed * (double)_windowsMediaRate) : 0);
			if (stateChanged || length != _windowsMediaLengthMs || _playbackRate != _windowsMediaRate || Math.Abs(position - expected) > MediaTimelineJumpMs
				|| (state == MediaControlState.Playing && passed >= MediaTimelineEveryMs))
			{
				_windowsMediaPositionMs = position;
				_windowsMediaLengthMs = length;
				_windowsMediaRate = _playbackRate;
				_windowsMediaTimelineTick = now;
				controls.ShowTimeline(position, length, _playbackRate);
			}
			if (stateChanged)
			{
				_windowsMediaState = state;
				controls.ShowState(state);
			}
		}

		private void OnMediaControlPressed(MediaControlButton button)
		{
			Interlocked.Increment(ref _mediaControlPresses);
			UiHelpers.SafeInvoke(this, () => _ = PressMediaControlAsync(button), "MediaControlPressed");
		}

		private Task PressMediaControlAsync(MediaControlButton button) => button switch
		{
			MediaControlButton.Play => SetPlayingAsync(true),
			MediaControlButton.Pause => SetPlayingAsync(false),
			MediaControlButton.Stop => StopPlaybackAsync(),
			MediaControlButton.Next => PlayNextAsync(),
			_ => PlayPreviousAsync()
		};

		private bool HandleMediaKey(Keys key)
		{
			if (_windowsMediaControls is { HasFailed: false }) return false;
			switch (key)
			{
				case Keys.MediaPlayPause:
					_ = TogglePlayPauseAsync();
					return true;
				case Keys.MediaStop:
					_ = StopPlaybackAsync();
					return true;
				case Keys.MediaNextTrack:
					_ = PlayNextAsync();
					return true;
				case Keys.MediaPreviousTrack:
					_ = PlayPreviousAsync();
					return true;
				default:
					return false;
			}
		}
	}
}
