using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>
	/// Seek slider that preserves WinForms' native <see cref="TrackBar"/> UI Automation
	/// <c>Slider</c> role and <c>ValuePattern</c>/<c>RangeValuePattern</c> while exposing a formatted
	/// elapsed/duration time string (for example <c>01:25 / 05:00</c>) through <see cref="Control.AccessibleDescription"/>
	/// (UIA <c>HelpText</c>), drawing theme-aware bookmark ticks along the track, and showing the
	/// hovered bookmark's name and timestamp in a tooltip without adding child UIA controls.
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
		private ThemeColors? _theme;
		private IReadOnlyList<BookmarkMarker> _bookmarkMarkers = Array.Empty<BookmarkMarker>();
		private long _bookmarkDurationMs;
		private readonly ToolTip _markerToolTip = new()
		{
			ShowAlways = true,
			InitialDelay = 120,
			ReshowDelay = 60,
			AutoPopDelay = 5000
		};
		private int _hoveredMarkerIndex = -1;
		private string? _lastMarkerTooltipText;

		public SeekTrackBar()
		{
			AccessibleDescription = _accessibleTimeValue;
		}

		internal ThemeColors? AppliedThemeForTests => _theme;
		internal int BookmarkMarkerCountForTests => _bookmarkMarkers.Count;
		internal long BookmarkDurationMsForTests => _bookmarkDurationMs;
		internal string? ActiveMarkerTooltipForTests => _lastMarkerTooltipText;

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
				bool hadMarkers = _bookmarkMarkers.Count > 0 || _bookmarkDurationMs != 0;
				_bookmarkMarkers = Array.Empty<BookmarkMarker>();
				_bookmarkDurationMs = 0;
				ClearMarkerTooltip();
				if (hadMarkers) Invalidate();
				return;
			}

			var markers = new List<BookmarkMarker>(bookmarks.Count);
			for (int i = 0; i < bookmarks.Count; i++)
			{
				var bm = bookmarks[i];
				markers.Add(new BookmarkMarker(Math.Clamp(bm.PositionMs, 0L, durationMs), bm.Name));
			}
			markers.Sort(static (a, b) => a.PositionMs.CompareTo(b.PositionMs));
			_bookmarkMarkers = markers;
			_bookmarkDurationMs = durationMs;
			ClearMarkerTooltip();
			Invalidate();
		}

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
			TryGetChannelBounds(out int trackLeft, out int trackWidth, out _, out _);
			double frac = Math.Clamp((double)positionMs / _bookmarkDurationMs, 0.0, 1.0);
			return trackLeft + (int)Math.Round(frac * trackWidth);
		}

		internal BookmarkMarker? HitTestBookmarkMarker(int clientX, int tolerancePx = MarkerHitTolerancePx)
		{
			int idx = FindClosestMarkerIndex(clientX, tolerancePx);
			return idx >= 0 ? _bookmarkMarkers[idx] : null;
		}

		internal string? UpdateMarkerHoverForTests(int clientX, int clientY = 0) =>
			UpdateMarkerHover(clientX, clientY, showPopup: false);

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
			if (_bookmarkMarkers.Count > 0 && IsHandleCreated)
			{
				Invalidate();
			}
		}

		protected override void OnResize(EventArgs e)
		{
			base.OnResize(e);
			if (_bookmarkMarkers.Count > 0 && IsHandleCreated)
			{
				Invalidate();
			}
		}

		protected override void OnMouseMove(MouseEventArgs e)
		{
			base.OnMouseMove(e);
			if ((e.Button & MouseButtons.Left) != 0)
			{
				ClearMarkerTooltip();
				return;
			}
			UpdateMarkerHover(e.X, e.Y, showPopup: true);
		}

		protected override void OnMouseDown(MouseEventArgs e)
		{
			base.OnMouseDown(e);
			ClearMarkerTooltip();
		}

		protected override void OnMouseLeave(EventArgs e)
		{
			base.OnMouseLeave(e);
			ClearMarkerTooltip();
		}

		protected override void WndProc(ref Message m)
		{
			base.WndProc(ref m);
			if (_bookmarkMarkers.Count == 0 || _bookmarkDurationMs <= 0 || Width <= 2 || Height <= 2)
			{
				return;
			}

			if (m.Msg == WmPaint && IsHandleCreated)
			{
				using var g = Graphics.FromHwnd(Handle);
				PaintBookmarkMarkers(g);
			}
			else if (m.Msg == WmPrintClient && m.WParam != IntPtr.Zero)
			{
				using var g = Graphics.FromHdc(m.WParam);
				PaintBookmarkMarkers(g);
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_markerToolTip.Dispose();
			}
			base.Dispose(disposing);
		}

		private void PaintBookmarkMarkers(Graphics g)
		{
			TryGetChannelBounds(out _, out _, out int chTop, out int chBottom);
			int tickTop = Math.Max(1, chTop - 5);
			int tickBottom = Math.Min(Height - 2, chBottom + 5);
			int tickHeight = Math.Max(4, tickBottom - tickTop + 1);
			var color = ResolveMarkerColor();
			using var brush = new SolidBrush(color);
			for (int i = 0; i < _bookmarkMarkers.Count; i++)
			{
				var centerX = GetMarkerClientX(_bookmarkMarkers[i].PositionMs);
				if (!centerX.HasValue) continue;
				int x = Math.Clamp(centerX.Value - (MarkerTickWidthPx / 2), 0, Math.Max(0, Width - MarkerTickWidthPx));
				g.FillRectangle(brush, x, tickTop, MarkerTickWidthPx, tickHeight);
			}
		}

		private int FindClosestMarkerIndex(int clientX, int tolerancePx)
		{
			if (_bookmarkMarkers.Count == 0 || _bookmarkDurationMs <= 0) return -1;
			int bestIdx = -1;
			int bestDist = Math.Max(0, tolerancePx) + 1;
			for (int i = 0; i < _bookmarkMarkers.Count; i++)
			{
				var mx = GetMarkerClientX(_bookmarkMarkers[i].PositionMs);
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

		private string? UpdateMarkerHover(int clientX, int clientY, bool showPopup)
		{
			int idx = FindClosestMarkerIndex(clientX, MarkerHitTolerancePx);
			if (idx < 0)
			{
				ClearMarkerTooltip();
				return null;
			}

			var marker = _bookmarkMarkers[idx];
			string text = $"{marker.Name} ({VideoFileInfo.FormatTime(marker.PositionMs)})";
			if (idx != _hoveredMarkerIndex || !string.Equals(_lastMarkerTooltipText, text, StringComparison.Ordinal))
			{
				_hoveredMarkerIndex = idx;
				_lastMarkerTooltipText = text;
				if (showPopup && IsHandleCreated)
				{
					int tipX = Math.Clamp(clientX + 8, 0, Math.Max(0, Width - 1));
					int tipY = Math.Max(-24, clientY - 22);
					_markerToolTip.Show(text, this, tipX, tipY);
				}
			}
			return _lastMarkerTooltipText;
		}

		private void ClearMarkerTooltip()
		{
			if (_hoveredMarkerIndex != -1 || _lastMarkerTooltipText != null)
			{
				_hoveredMarkerIndex = -1;
				_lastMarkerTooltipText = null;
				if (IsHandleCreated)
				{
					_markerToolTip.Hide(this);
				}
			}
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
				if (string.Equals(_accessibleTimeValue, next, StringComparison.Ordinal))
				{
					return;
				}
				_accessibleTimeValue = next;
				AccessibleDescription = next;
			}
		}
	}
}
