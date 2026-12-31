using System;
using System.Drawing;
using System.Windows.Forms;
using System.Windows.Forms.Automation;

namespace MediaPlayer
{
	/// <summary>
	/// Full screen: the picture takes the whole screen and never changes its size. The controls lie above its lower edge
	/// while the mouse moves or one of them has the focus, and the messages of the status bar appear in a corner.
	/// </summary>
	public sealed partial class MainForm
	{
		internal const int PictureMessageMs = 2_000;

		private bool _barFocusCameFromMouse;
		private Control? _focusBeforeFullscreen;
		private PictureMessage _pictureMessage = null!;
		private System.Windows.Forms.Timer _pictureMessageTimer = null!;

		internal bool IsControlBarVisibleForTests => _controlPanel.Visible;
		internal Control ControlBarForTests => _controlPanel;
		internal string? PictureMessageForTests => _pictureMessage.Visible ? _pictureMessage.Text : null;
		internal Rectangle PictureMessageBoundsForTests => _pictureMessage.RectangleToScreen(_pictureMessage.ClientRectangle);
		internal Control? FocusedControlForTests => FindFocusedControl();

		private void SetupFullscreen()
		{
			_pictureMessage = new PictureMessage { Visible = false };
			_videoHostPanel.Controls.Add(_pictureMessage);
			_pictureMessage.BringToFront();
			_pictureMessageTimer = new System.Windows.Forms.Timer();
			_pictureMessageTimer.Tick += (_, __) => HidePictureMessage();
			_splitContainer.Panel2.SizeChanged += (_, __) => LayoutFullscreenBar();
			_videoView.TabStop = false;
			foreach (var control in new Control[] { _prevButton, _playPauseButton, _stopButton, _nextButton, _seekBar, _volumeBar, _muteButton, _shuffleButton, _loopButton })
			{
				// Someone who clicked a button does not use the keyboard, so the click does not keep the controls on the picture.
				control.GotFocus += (_, __) => _barFocusCameFromMouse = MouseButtons != MouseButtons.None;
				control.LostFocus += (_, __) =>
				{
					if (!_isFullscreen) return;
					_lastPointerActivityTick = Environment.TickCount64;
					StartPointerRest();
				};
			}
			Disposed += (_, __) => _pictureMessageTimer.Dispose();
		}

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
			_focusBeforeFullscreen = FindFocusedControl();
			// Before the list goes, or Windows would give its focus to the first button, which keeps the controls on the picture.
			_videoView.Focus();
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
			_controlPanel.Dock = DockStyle.None;
			_faceAnalysisSummaryBar.Dock = DockStyle.None;
			_controlPanel.BringToFront();
			_faceAnalysisSummaryBar.BringToFront();
			LayoutFullscreenBar();
			_videoView.TabStop = true;
			NotePointerActivity();
			SyncMenuCheckedStates();
			SyncFaceOverlayLayout();
		}

		private void ExitFullscreen()
		{
			if (!_isFullscreen) return;
			var focused = FindFocusedControl();
			_isFullscreen = false;
			HidePictureMessage();
			ShowControlBar();
			// The place in the list of controls decides which of them gets its space first.
			_splitContainer.Panel2.Controls.SetChildIndex(_controlPanel, 1);
			_controlPanel.Dock = DockStyle.Bottom;
			Controls.SetChildIndex(_faceAnalysisSummaryBar, 1);
			_faceAnalysisSummaryBar.Dock = DockStyle.Bottom;
			FormBorderStyle = FormBorderStyle.Sizable;
			WindowState = FormWindowState.Normal;
			if (_previousBounds != Rectangle.Empty) Bounds = _previousBounds;
			if (_windowStateBeforeFullscreen == FormWindowState.Maximized) WindowState = FormWindowState.Maximized;
			_menuStrip.Visible = true;
			_ffmpegNoticeBar.Visible = _ffmpegNoticeVisibleBeforeFullscreen && !_ffmpegNoticeDismissed;
			_statusStrip.Visible = true;
			_splitContainer.Panel1Collapsed = _playlistViewModeBeforeFullscreen == PlaylistViewMode.Hidden
				|| _panel1CollapsedBeforeFullscreen;
			if (_displayMode == VideoDisplayMode.Fullscreen)
			{
				_displayMode = VideoDisplayMode.FitFrame;
			}
			_videoView.TabStop = false;
			if (focused == null || ReferenceEquals(focused, _videoView))
			{
				var target = _focusBeforeFullscreen is { IsDisposed: false, CanFocus: true } before && !ReferenceEquals(before, _videoView) ? before : _playPauseButton;
				target.Focus();
			}
			_focusBeforeFullscreen = null;
			SyncMenuCheckedStates();
			SyncFaceOverlayLayout();
		}

		private void LayoutFullscreenBar()
		{
			if (!_isFullscreen) return;
			var area = _splitContainer.Panel2.ClientSize;
			_controlPanel.SetBounds(0, area.Height - _controlPanel.Height, area.Width, _controlPanel.Height);
			_faceAnalysisSummaryBar.SetBounds(0, ClientSize.Height - _controlPanel.Height - _faceAnalysisSummaryBar.Height, ClientSize.Width, _faceAnalysisSummaryBar.Height);
		}

		private void ShowControlBar()
		{
			if (!_controlPanel.Visible) _controlPanel.Visible = true;
			SyncFaceSummaryBar();
		}

		private void HideControlBar()
		{
			if (!_isFullscreen || !_controlPanel.Visible) return;
			// Whoever needs more time, or cannot see where the controls have gone, keeps them.
			if (AssistiveTechnology.IsScreenReaderRunning || AssistiveTechnology.MessagesStayLonger) return;
			if (_controlPanel.Contains(FindFocusedControl()))
			{
				if (!_barFocusCameFromMouse) return;
				_videoView.Focus();
			}
			HideSeekPreview();
			_controlPanel.Visible = false;
			SyncFaceSummaryBar();
		}

		private void SyncFaceSummaryBar() =>
			_faceAnalysisSummaryBar.Visible = _faceAnalysisEnabled && (!_isFullscreen || _controlPanel.Visible);

		/// <summary>Tab in full screen: the controls appear, and the focus goes from the video to the first or last of them.</summary>
		private bool TabIntoFullscreenBar(Keys keyData)
		{
			if (!_isFullscreen || (keyData & Keys.KeyCode) != Keys.Tab || (keyData & (Keys.Control | Keys.Alt)) != 0) return false;
			ShowControlBar();
			return ReferenceEquals(FindFocusedControl(), _videoView)
				&& _controlPanel.SelectNextControl(null, forward: (keyData & Keys.Shift) == 0, tabStopOnly: true, nested: true, wrap: false);
		}

		/// <summary>The control inside the containers. <see cref="ContainerControl.ActiveControl"/> of the window is only the container.</summary>
		private Control? FindFocusedControl()
		{
			var control = ActiveControl;
			while (control is ContainerControl { ActiveControl: { } inner }) control = inner;
			return control;
		}

		/// <summary>In full screen the status bar is away, so the message appears on the picture, and a screen reader is told.</summary>
		private void ShowPictureMessage(string message, string? spoken = null, bool replacesLast = false)
		{
			if (!_isFullscreen || string.IsNullOrWhiteSpace(message)) return;
			_pictureMessage.ShowText(message, _themeColors);
			_pictureMessageTimer.Stop();
			_pictureMessageTimer.Interval = AssistiveTechnology.MessageDurationMs(PictureMessageMs);
			_pictureMessageTimer.Start();
			AccessibilityObject.RaiseAutomationNotification(
				AutomationNotificationKind.ActionCompleted,
				replacesLast ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.ImportantAll,
				spoken ?? message);
		}

		private void HidePictureMessage()
		{
			_pictureMessageTimer.Stop();
			_pictureMessage.Visible = false;
		}

		/// <summary>A message for the status bar with other words, or the same ones, for a screen reader.</summary>
		private void SetStatusAndAnnounce(string message, string? spoken = null)
		{
			SetStatus(message, spoken ?? message);
			// In full screen the seek bar can be hidden, and the message on the picture has been announced.
			if (!_isFullscreen) UiHelpers.SafeInvoke(this, () => _seekBar?.AnnounceAccessibilityMessage(spoken ?? message), "AnnounceStatus");
		}
	}
}
