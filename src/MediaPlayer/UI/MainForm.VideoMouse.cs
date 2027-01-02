using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>
	/// The mouse on the video: a double click for full screen, the wheel for the volume, a right click for the menu, and a
	/// pointer that goes away while a film plays. VLC's own window lies on the video view and is disabled
	/// (see <see cref="LibVlcPlaybackBackend"/>), so Windows gives the mouse to the view.
	/// </summary>
	public sealed partial class MainForm
	{
		internal const int PointerRestMs = 3_000;
		private const int WheelVolumeStep = 5;
		private const int WheelNotch = 120;

		private static readonly Lazy<Cursor> NoPointer = new(CreateNoPointer);

		private VideoMouseFilter? _videoMouseFilter;
		private System.Windows.Forms.Timer _pointerRestTimer = null!;
		private long _lastPointerActivityTick;
		private Point _lastPointerPosition;
		private bool _isPointerHidden;
		private int _wheelRest;
		private int _openPictureMenus;
		private ContextMenuStrip _videoMenu = null!;
		private ToolStripMenuItem _videoMenuPlayPauseItem = null!;
		private ToolStripMenuItem _videoMenuAudioTrackItem = null!;
		private ToolStripMenuItem _videoMenuSubtitlesItem = null!;
		private ToolStripMenuItem _videoMenuAspectRatioItem = null!;
		private ToolStripMenuItem _videoMenuFullscreenItem = null!;

		internal bool IsPointerHiddenForTests => _isPointerHidden;
		internal ContextMenuStrip VideoMenuForTests => _videoMenu;
		internal Control VideoViewForTests => _videoView;

		private void SetupVideoMouse()
		{
			_videoView.MouseDoubleClick += (_, e) =>
			{
				if (IsReady && e.Button == MouseButtons.Left) ToggleFullscreen();
			};
			KeepArrowKeys(_videoView);
			_pointerRestTimer = new System.Windows.Forms.Timer { Interval = PointerRestMs };
			_pointerRestTimer.Tick += (_, __) => OnPointerRestTimer();
			_videoMouseFilter = new VideoMouseFilter(this);
			Application.AddMessageFilter(_videoMouseFilter);
			Disposed += (_, __) =>
			{
				Application.RemoveMessageFilter(_videoMouseFilter);
				_pointerRestTimer.Dispose();
				_videoMenu.Dispose();
			};
			SetupVideoMenu();
		}

		private void SetupVideoMenu()
		{
			_videoMenuPlayPauseItem = new ToolStripMenuItem(string.Empty, null, async (_, __) => await TogglePlayPauseAsync()) { ShortcutKeyDisplayString = "Space" };
			var previousItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Previous"), null, async (_, __) => await PlayPreviousAsync()) { ShortcutKeyDisplayString = "P" };
			var nextItem = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_Next"), null, async (_, __) => await PlayNextAsync()) { ShortcutKeyDisplayString = "N" };
			var stopAfterItem = CreateVideoSubmenu("Menu_Playback_StopAfter", PopulateStopAfterMenu);
			_videoMenuAudioTrackItem = CreateVideoSubmenu("Menu_Playback_AudioTrack", PopulateAudioTrackMenu);
			var soundDeviceItem = CreateVideoSubmenu("Menu_Playback_SoundDevice", PopulateSoundDeviceMenu);
			_videoMenuSubtitlesItem = CreateVideoSubmenu("Menu_Playback_Subtitles", PopulateSubtitleTrackMenu);
			_videoMenuAspectRatioItem = CreateVideoSubmenu("VideoMenu_AspectRatio", PopulateAspectRatioMenu);
			_videoMenuFullscreenItem = new ToolStripMenuItem(DescribeDisplayMode(VideoDisplayMode.Fullscreen), null, (_, __) => ToggleFullscreen()) { ShortcutKeyDisplayString = "F" };

			_videoMenu = BuildThemedContextMenu();
			_videoMenu.AccessibleName = UiStrings.Get("VideoMenu_AccessibleName");
			_videoMenu.Items.AddRange(new ToolStripItem[]
			{
				_videoMenuPlayPauseItem, previousItem, nextItem, stopAfterItem,
				new ToolStripSeparator(),
				_videoMenuAudioTrackItem, soundDeviceItem, _videoMenuSubtitlesItem, _videoMenuAspectRatioItem,
				new ToolStripSeparator(),
				_videoMenuFullscreenItem
			});
			_videoMenu.Opening += (_, __) =>
			{
				bool isPlaying = IsTransportPlaying();
				_videoMenuPlayPauseItem.Text = UiStrings.Get(isPlaying ? "Transport_Pause" : "Transport_Play");
				_videoMenuFullscreenItem.Checked = _isFullscreen;
			};
			KeepBarWhileOpen(_videoMenu);
		}

		private static ToolStripMenuItem CreateVideoSubmenu(string textKey, Action<ToolStripMenuItem> populate)
		{
			var item = new ToolStripMenuItem(UiStrings.Get(textKey));
			// An item without a list below it does not open, and the list is made only then.
			item.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Menu_Playback_NoActiveMedia")) { Enabled = false });
			item.DropDownOpening += (_, __) => populate(item);
			return item;
		}

		private void PopulateAspectRatioMenu(ToolStripMenuItem menu)
		{
			menu.DropDownItems.Clear();
			foreach (var mode in new[] { VideoDisplayMode.FitFrame, VideoDisplayMode.Stretch, VideoDisplayMode.Native })
			{
				menu.DropDownItems.Add(new ToolStripMenuItem(DescribeDisplayMode(mode), null, (_, __) => SetDisplayMode(mode)) { Checked = _displayMode == mode });
			}
			menu.DropDownItems.Add(new ToolStripSeparator());
			foreach (var preset in VideoCropPresets.All)
			{
				menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Format("Status_Crop", VideoCropPresets.ToLabel(preset)), null, (_, __) => SetCropPreset(preset))
				{
					Checked = _pictureAdjustments.CropPreset == preset
				});
			}
			menu.DropDownItems.Add(new ToolStripSeparator());
			menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("PicSound_ZoomAcc"), null, (_, __) => ToggleZoomToFill())
			{
				Checked = _pictureAdjustments.ZoomToFill,
				ShortcutKeyDisplayString = "Z"
			});
		}

		private void KeepBarWhileOpen(ContextMenuStrip menu)
		{
			menu.Opened += (_, __) => _openPictureMenus++;
			menu.Closed += (_, __) =>
			{
				_openPictureMenus--;
				NotePointerActivity();
			};
		}

		protected override void WndProc(ref Message m)
		{
			const int WmContextMenu = 0x007B;
			// Windows passes it on to the parent until a window has a menu for it. The keyboard gives no place.
			if (m.Msg == WmContextMenu && IsReady)
			{
				bool fromKeyboard = unchecked((int)(long)m.LParam) == -1;
				// Each window on the way puts itself in as the sender, so the message does not say where it began.
				if (fromKeyboard ? !HasMenuForKeyboard(FindFocusedControl()) : WindowFromPoint(new NativePoint(PointFromLParam(m.LParam))) == _videoView.Handle)
				{
					ShowVideoMenu(fromKeyboard ? null : PointFromLParam(m.LParam));
					return;
				}
			}
			base.WndProc(ref m);
		}

		// These three open their menu when the key goes up.
		private bool HasMenuForKeyboard(Control? control) =>
			control != null && (ReferenceEquals(control, _muteButton) || ReferenceEquals(control, _shuffleButton) || ReferenceEquals(control, _loopButton));

		private void ShowVideoMenu(Point? screenPosition)
		{
			ShowPointer();
			if (screenPosition is { } position)
			{
				_videoMenu.Show(_videoView, _videoView.PointToClient(position));
				return;
			}
			_videoMenu.Show(_videoView, new Point(_videoView.Width / 2, _videoView.Height / 2));
			_videoMenuPlayPauseItem.Select();
		}

		/// <summary>The mouse moved or was pressed: the pointer is there, in full screen the controls too, and both go away after a rest.</summary>
		private void NotePointerActivity()
		{
			_lastPointerActivityTick = Environment.TickCount64;
			ShowPointer();
			if (_isFullscreen) ShowControlBar();
			StartPointerRest();
		}

		/// <summary>A film starts: the pointer goes away after the same time as if it had just moved.</summary>
		private void NotePointerRestStart()
		{
			if (_isPointerHidden) return;
			_lastPointerActivityTick = Environment.TickCount64;
			StartPointerRest();
		}

		private void StartPointerRest()
		{
			if (_isClosing || _pointerRestTimer.Enabled) return;
			_pointerRestTimer.Interval = PointerRestMs;
			_pointerRestTimer.Start();
		}

		private void OnPointerRestTimer()
		{
			_pointerRestTimer.Stop();
			if (MouseButtons != MouseButtons.None || _openPictureMenus > 0) _lastPointerActivityTick = Environment.TickCount64;
			long left = _lastPointerActivityTick + PointerRestMs - Environment.TickCount64;
			if (left > 0)
			{
				_pointerRestTimer.Interval = (int)left;
				_pointerRestTimer.Start();
				return;
			}
			// While VLC takes its window down, this does not ask it.
			if (IsTransportPlaying() && !_isPointerHidden)
			{
				_isPointerHidden = true;
				_videoView.Cursor = NoPointer.Value;
			}
			if (_isFullscreen) HideControlBar();
		}

		private void ShowPointer()
		{
			if (!_isPointerHidden) return;
			_isPointerHidden = false;
			_videoView.ResetCursor();
		}

		private void OnPointerMoved()
		{
			// Windows also sends the message when only the window under the pointer has changed.
			var position = Cursor.Position;
			if (position == _lastPointerPosition) return;
			_lastPointerPosition = position;
			NotePointerActivity();
		}

		private bool OnMouseWheelAt(Point screenPosition, int delta)
		{
			if (!IsReady || !CanFocus || _openPictureMenus > 0 || WindowFromPoint(new NativePoint(screenPosition)) != _videoView.Handle) return false;
			if (Math.Sign(delta) != Math.Sign(_wheelRest)) _wheelRest = 0;
			_wheelRest += delta;
			int notches = _wheelRest / WheelNotch;
			_wheelRest %= WheelNotch;
			if (notches != 0) ChangeVolume(notches * WheelVolumeStep);
			return true;
		}

		private static Point PointFromLParam(IntPtr lParam) =>
			unchecked(new Point((short)(long)lParam, (short)((long)lParam >> 16)));

		private static Cursor CreateNoPointer()
		{
			const int size = 32;
			var andMask = new byte[size * size / 8];
			Array.Fill(andMask, (byte)0xFF);
			var handle = CreateCursor(IntPtr.Zero, 0, 0, size, size, andMask, new byte[andMask.Length]);
			return handle == IntPtr.Zero ? Cursors.Default : new Cursor(handle);
		}

		/// <summary>Sees the messages of the whole UI thread, because in full screen a movement counts over the controls too.</summary>
		private sealed class VideoMouseFilter(MainForm form) : IMessageFilter
		{
			private const int WmNcMouseMove = 0x00A0;
			private const int WmMouseMove = 0x0200;
			private const int WmLButtonDown = 0x0201;
			private const int WmRButtonDown = 0x0204;
			private const int WmMouseWheel = 0x020A;

			public bool PreFilterMessage(ref Message m)
			{
				switch (m.Msg)
				{
					case WmNcMouseMove:
					case WmMouseMove:
						form.OnPointerMoved();
						return false;
					case WmLButtonDown:
					case WmRButtonDown:
						form.NotePointerActivity();
						return false;
					case WmMouseWheel:
						return form.OnMouseWheelAt(PointFromLParam(m.LParam), unchecked((short)((long)m.WParam >> 16)));
					default:
						return false;
				}
			}
		}

		[StructLayout(LayoutKind.Sequential)]
		private readonly struct NativePoint(Point point)
		{
			public readonly int X = point.X;
			public readonly int Y = point.Y;
		}

		[DllImport("user32.dll", SetLastError = false)]
		private static extern IntPtr WindowFromPoint(NativePoint point);

		[DllImport("user32.dll", SetLastError = false)]
		private static extern IntPtr CreateCursor(IntPtr instance, int hotX, int hotY, int width, int height, byte[] andPlane, byte[] xorPlane);
	}
}
