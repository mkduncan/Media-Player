using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Forms.Automation;

namespace MediaPlayer
{
	/// <summary>
	/// Seek slider that preserves WinForms' native <see cref="TrackBar"/> UI Automation
	/// <c>Slider</c> role and <c>ValuePattern</c>/<c>RangeValuePattern</c> while exposing a formatted
	/// elapsed/duration time string plus the nearest bookmark name/time (for example
	/// <c>01:25 / 05:00; Nearest bookmark: Intro (01:25)</c>) through both
	/// <see cref="Control.AccessibleDescription"/> (MSAA <c>accDescription</c>) and
	/// <see cref="Control.QueryAccessibilityHelp"/> (UIA <c>HelpText</c>), drawing theme-aware
	/// bookmark ticks and keyboard preview markers along the track, mapping mouse/tick/preview
	/// coordinates uniformly over the slider channel, and raising UIA notifications via
	/// <see cref="AccessibleObject.RaiseAutomationNotification"/> without adding child UIA controls.
	/// </summary>
	internal sealed class SeekTrackBar : TrackBar
	{
		private const int WmPaint = 0x000F;
		private const int WmPrintClient = 0x0318;
		private const int TbmGetThumbRect = 0x0419;
		private const int TbmGetChannelRect = 0x041A;
		private const int MarkerHitTolerancePx = 6;
		private const int MarkerTickWidthPx = 3;

		internal readonly record struct BookmarkMarker(long PositionMs, string Name);

		private string _accessibleTimeValue = "00:00 / 00:00";
		private long _currentPositionMs;
		private string? _lastAnnouncementForTests;
		private int _announcementCountForTests;
		private ThemeColors? _theme;
		private IReadOnlyList<VideoBookmark> _bookmarks = Array.Empty<VideoBookmark>();
		private long _bookmarkDurationMs;
		private bool _showBookmarkTicks = true;
		private long? _keyboardPreviewPositionMs;
		private long _keyboardPreviewDurationMs;

		public SeekTrackBar()
		{
			QueryAccessibilityHelp += (_, e) => e.HelpString = AccessibleDescription ?? _accessibleTimeValue;
			UpdateAccessibleDescription();
		}

		internal ThemeColors? AppliedThemeForTests => _theme;
		internal int BookmarkMarkerCountForTests => _bookmarks.Count;
		internal long BookmarkDurationMsForTests => _bookmarkDurationMs;
		internal long? KeyboardPreviewPositionMsForTests => _keyboardPreviewPositionMs;
		internal string? LastAccessibilityAnnouncementForTests => _lastAnnouncementForTests;
		internal int AccessibilityAnnouncementCountForTests => _announcementCountForTests;

		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public bool ShowBookmarkTicks
		{
			get => _showBookmarkTicks;
			set
			{
				if (_showBookmarkTicks == value) return;
				_showBookmarkTicks = value;
				if (IsHandleCreated)
				{
					Invalidate();
				}
			}
		}

		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			WindowTheming.ApplyTrackBar(this, theme);
			Invalidate();
		}

		public void SetBookmarkMarkers(IReadOnlyList<VideoBookmark>? bookmarks, long durationMs)
		{
			if (bookmarks == null || bookmarks.Count == 0 || durationMs <= 0)
			{
				bool hadMarkers = _bookmarks.Count > 0 || _bookmarkDurationMs != 0;
				_bookmarks = Array.Empty<VideoBookmark>();
				_bookmarkDurationMs = 0;
				UpdateAccessibleDescription();
				if (hadMarkers) Invalidate();
				return;
			}

			var clamped = new List<VideoBookmark>(bookmarks.Count);
			for (int i = 0; i < bookmarks.Count; i++)
			{
				var bm = bookmarks[i];
				clamped.Add(bm with { PositionMs = Math.Clamp(bm.PositionMs, 0L, durationMs) });
			}
			clamped.Sort(static (a, b) => a.PositionMs.CompareTo(b.PositionMs));
			_bookmarks = clamped;
			_bookmarkDurationMs = durationMs;
			UpdateAccessibleDescription();
			Invalidate();
		}

		internal void SetKeyboardPreviewMarker(long? positionMs, long durationMs)
		{
			long? nextPos = (positionMs.HasValue && durationMs > 0)
				? Math.Clamp(positionMs.Value, 0L, durationMs)
				: null;
			long nextDur = nextPos.HasValue ? durationMs : 0L;
			if (_keyboardPreviewPositionMs == nextPos && _keyboardPreviewDurationMs == nextDur) return;
			_keyboardPreviewPositionMs = nextPos;
			_keyboardPreviewDurationMs = nextDur;
			if (IsHandleCreated)
			{
				Invalidate();
			}
		}

		/// <summary>Single channel-based mapping from a client X coordinate to a normalized [0, 1] seek fraction.</summary>
		internal double ClientXToFraction(int clientX)
		{
			TryGetChannelBounds(out int trackLeft, out int trackWidth, out _, out _);
			return Math.Clamp((clientX - trackLeft) / (double)trackWidth, 0.0, 1.0);
		}

		/// <summary>Single channel-based mapping from a client X coordinate to a timestamp in milliseconds.</summary>
		internal long ClientXToTimeMs(int clientX, long durationMs)
		{
			if (durationMs <= 0) return 0L;
			return (long)Math.Round(ClientXToFraction(clientX) * durationMs);
		}

		/// <summary>Inverse channel-based mapping from a timestamp in milliseconds to a client X coordinate.</summary>
		internal int TimeMsToClientX(long positionMs, long durationMs)
		{
			TryGetChannelBounds(out int trackLeft, out int trackWidth, out _, out _);
			if (durationMs <= 0) return trackLeft;
			double frac = Math.Clamp((double)positionMs / durationMs, 0.0, 1.0);
			return trackLeft + (int)Math.Round(frac * trackWidth);
		}

		internal void GetChannelBoundsForTests(out int trackLeft, out int trackWidth) =>
			TryGetChannelBounds(out trackLeft, out trackWidth, out _, out _);

		internal Color ResolveMarkerColor()
		{
			if (_theme is not { } theme) return ForeColor;
			if (theme.IsHighContrast)
			{
				if (ThemeManager.ContrastRatio(theme.Highlight, theme.ControlBackground) >= 3.0)
				{
					return theme.Highlight;
				}
				if (ThemeManager.ContrastRatio(theme.Foreground, theme.ControlBackground) >= 3.0)
				{
					return theme.Foreground;
				}
				return ThemeManager.EnsureContrast(theme.Highlight, theme.ControlBackground, 3.0);
			}
			return ThemeManager.EnsureContrast(theme.Accent, theme.ControlBackground, 3.0);
		}

		internal int? GetMarkerClientX(long positionMs)
		{
			if (_bookmarkDurationMs <= 0) return null;
			return TimeMsToClientX(positionMs, _bookmarkDurationMs);
		}

		internal Size GetBookmarkTickSizeForTests()
		{
			GetBookmarkTickSegments(out _, out int aboveHeight, out _, out int belowHeight);
			return new Size(MarkerTickWidthPx, aboveHeight + belowHeight);
		}

		internal BookmarkMarker? HitTestBookmarkMarker(int clientX, int tolerancePx = MarkerHitTolerancePx)
		{
			int idx = FindClosestMarkerIndex(clientX, tolerancePx);
			return idx >= 0 ? new BookmarkMarker(_bookmarks[idx].PositionMs, _bookmarks[idx].Name) : null;
		}

		protected override bool IsInputKey(Keys keyData)
		{
			if (keyData is Keys.Enter or Keys.Escape or Keys.Oemcomma or Keys.OemPeriod)
			{
				return true;
			}
			return base.IsInputKey(keyData);
		}

		protected override void OnHandleCreated(EventArgs e)
		{
			base.OnHandleCreated(e);
			if (_theme is { } theme)
			{
				WindowTheming.ApplyTrackBar(this, theme);
			}
		}

		protected override void OnValueChanged(EventArgs e)
		{
			base.OnValueChanged(e);
			if (HasCustomMarkersToPaint && IsHandleCreated)
			{
				Invalidate();
			}
		}

		protected override void OnResize(EventArgs e)
		{
			base.OnResize(e);
			if (HasCustomMarkersToPaint && IsHandleCreated)
			{
				Invalidate();
			}
		}

		protected override void OnGotFocus(EventArgs e)
		{
			base.OnGotFocus(e);
			if (HasCustomMarkersToPaint && IsHandleCreated)
			{
				Invalidate();
			}
		}

		protected override void OnLostFocus(EventArgs e)
		{
			base.OnLostFocus(e);
			if (HasCustomMarkersToPaint && IsHandleCreated)
			{
				Invalidate();
			}
		}

		protected override void OnMouseLeave(EventArgs e)
		{
			base.OnMouseLeave(e);
			if (HasCustomMarkersToPaint && IsHandleCreated)
			{
				Invalidate();
			}
		}

		private bool HasCustomMarkersToPaint =>
			(_showBookmarkTicks && _bookmarks.Count > 0 && _bookmarkDurationMs > 0) ||
			(_keyboardPreviewPositionMs.HasValue && _keyboardPreviewDurationMs > 0);

		protected override void WndProc(ref Message m)
		{
			base.WndProc(ref m);
			if (!HasCustomMarkersToPaint || Width <= 2 || Height <= 2)
			{
				return;
			}

			if (m.Msg == WmPaint && IsHandleCreated)
			{
				using var g = Graphics.FromHwnd(Handle);
				PaintCustomMarkers(g);
			}
			else if (m.Msg == WmPrintClient && m.WParam != IntPtr.Zero)
			{
				using var g = Graphics.FromHdc(m.WParam);
				PaintCustomMarkers(g);
			}
		}

		private void GetBookmarkTickSegments(out int aboveTop, out int aboveHeight, out int belowTop, out int belowHeight)
		{
			TryGetChannelBounds(out _, out _, out int chTop, out int chBottom);
			aboveTop = Math.Max(1, chTop - 5);
			aboveHeight = Math.Max(0, chTop - aboveTop);
			belowTop = Math.Max(chBottom, aboveTop + aboveHeight);
			int belowBottom = Math.Min(Height - 2, belowTop + 4);
			belowHeight = Math.Max(0, belowBottom - belowTop + 1);
			if (aboveHeight + belowHeight < 4)
			{
				aboveTop = Math.Max(1, chTop - 5);
				int fallbackBottom = Math.Min(Height - 2, chBottom + 4);
				aboveHeight = Math.Max(4, fallbackBottom - aboveTop + 1);
				belowTop = 0;
				belowHeight = 0;
			}
		}

		private void PaintCustomMarkers(Graphics g)
		{
			if (_showBookmarkTicks && _bookmarks.Count > 0 && _bookmarkDurationMs > 0)
			{
				PaintBookmarkMarkers(g);
			}
			if (_keyboardPreviewPositionMs.HasValue && _keyboardPreviewDurationMs > 0)
			{
				PaintKeyboardPreviewMarker(g, _keyboardPreviewPositionMs.Value, _keyboardPreviewDurationMs);
			}
		}

		private void PaintKeyboardPreviewMarker(Graphics g, long positionMs, long durationMs)
		{
			int centerX = TimeMsToClientX(positionMs, durationMs);
			int x = Math.Clamp(centerX - 1, 0, Math.Max(0, Width - 3));
			Color color = _theme is { } theme
				? (theme.IsHighContrast ? theme.Highlight : ThemeManager.EnsureContrast(theme.Foreground, theme.ControlBackground, 4.5))
				: ForeColor;
			using var brush = new SolidBrush(color);
			g.FillRectangle(brush, x, 1, 3, Math.Max(4, Height - 2));
		}

		private void PaintBookmarkMarkers(Graphics g)
		{
			GetBookmarkTickSegments(out int aboveTop, out int aboveHeight, out int belowTop, out int belowHeight);
			var color = ResolveMarkerColor();
			using var brush = new SolidBrush(color);
			for (int i = 0; i < _bookmarks.Count; i++)
			{
				var centerX = GetMarkerClientX(_bookmarks[i].PositionMs);
				if (!centerX.HasValue) continue;
				int x = Math.Clamp(centerX.Value - (MarkerTickWidthPx / 2), 0, Math.Max(0, Width - MarkerTickWidthPx));
				if (aboveHeight > 0)
				{
					g.FillRectangle(brush, x, aboveTop, MarkerTickWidthPx, aboveHeight);
				}
				if (belowHeight > 0)
				{
					g.FillRectangle(brush, x, belowTop, MarkerTickWidthPx, belowHeight);
				}
			}
		}

		private int FindClosestMarkerIndex(int clientX, int tolerancePx)
		{
			if (!_showBookmarkTicks || _bookmarks.Count == 0 || _bookmarkDurationMs <= 0) return -1;
			int bestIdx = -1;
			int bestDist = Math.Max(0, tolerancePx) + 1;
			for (int i = 0; i < _bookmarks.Count; i++)
			{
				var mx = GetMarkerClientX(_bookmarks[i].PositionMs);
				if (!mx.HasValue) continue;
				int dist = Math.Abs(clientX - mx.Value);
				if (dist < bestDist)
				{
					bestDist = dist;
					bestIdx = i;
				}
			}
			return bestIdx;
		}

		private void TryGetChannelBounds(out int trackLeft, out int trackWidth, out int channelTop, out int channelBottom)
		{
			if (IsHandleCreated)
			{
				var channel = default(NativeRect);
				var thumb = default(NativeRect);
				_ = SendMessageRect(Handle, TbmGetChannelRect, IntPtr.Zero, ref channel);
				_ = SendMessageRect(Handle, TbmGetThumbRect, IntPtr.Zero, ref thumb);
				if (channel.Right > channel.Left)
				{
					int halfThumb = Math.Max(0, (thumb.Right - thumb.Left) / 2);
					trackLeft = channel.Left + halfThumb;
					trackWidth = Math.Max(1, (channel.Right - channel.Left) - (halfThumb * 2));
					channelTop = channel.Top;
					channelBottom = channel.Bottom;
					return;
				}
			}

			int margin = Math.Min(8, Math.Max(0, Width / 4));
			trackLeft = margin;
			trackWidth = Math.Max(1, Width - (margin * 2));
			channelTop = Math.Max(0, (Height / 2) - 2);
			channelBottom = Math.Min(Height - 1, (Height / 2) + 2);
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct NativeRect
		{
			public int Left;
			public int Top;
			public int Right;
			public int Bottom;
		}

		[DllImport("user32.dll", EntryPoint = "SendMessageW")]
		private static extern IntPtr SendMessageRect(IntPtr hWnd, int msg, IntPtr wParam, ref NativeRect lParam);

		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public string AccessibleTimeValue
		{
			get => _accessibleTimeValue;
			set
			{
				var next = string.IsNullOrWhiteSpace(value) ? "00:00 / 00:00" : value;
				if (!string.Equals(_accessibleTimeValue, next, StringComparison.Ordinal))
				{
					_accessibleTimeValue = next;
				}
				UpdateAccessibleDescription();
			}
		}

		public void SetAccessiblePlaybackPosition(long currentPositionMs, long durationMs)
		{
			_currentPositionMs = Math.Max(0L, currentPositionMs);
			long clampedDuration = Math.Max(0L, durationMs);
			_accessibleTimeValue = $"{VideoFileInfo.FormatTime(_currentPositionMs)} / {VideoFileInfo.FormatTime(clampedDuration)}";
			UpdateAccessibleDescription();
		}

		public void AnnounceAccessibilityMessage(string? message)
		{
			if (string.IsNullOrWhiteSpace(message)) return;
			_lastAnnouncementForTests = message;
			_announcementCountForTests++;
			if (IsHandleCreated)
			{
				AccessibilityObject.RaiseAutomationNotification(
					AutomationNotificationKind.ActionCompleted,
					AutomationNotificationProcessing.ImportantMostRecent,
					message);
			}
		}

		private void UpdateAccessibleDescription()
		{
			string next = _accessibleTimeValue;
			if (BookmarkHelper.FindNearest(_bookmarks, _currentPositionMs) is { } nearest)
			{
				next = $"{_accessibleTimeValue}; {BookmarkHelper.FormatNearestSummary(nearest.Name, nearest.PositionMs)}";
			}
			if (!string.Equals(AccessibleDescription, next, StringComparison.Ordinal))
			{
				AccessibleDescription = next;
			}
		}
	}
}
