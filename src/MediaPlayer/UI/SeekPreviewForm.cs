using System;
using System.Drawing;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>
	/// Top-level, non-activating, click-through popup window that displays a seek-bar preview picture,
	/// formatted time, and optional bookmark name cleanly above VLC's native video surface.
	/// </summary>
	internal sealed class SeekPreviewForm : Form
	{
		private const int WsExNoActivate = 0x08000000;
		private const int WsExToolWindow = 0x00000080;
		private const int WmNcHitTest = 0x0084;
		private const int HtTransparent = -1;
		private const int OuterPadding = 6;
		private const int SectionGap = 4;

		private Bitmap? _picture;
		private string _timeText = string.Empty;
		private string? _bookmarkName;
		private long _timeMs;
		private ThemeColors _theme = ThemeManager.GetThemeColors(UITheme.ModernDark);
		private Font _timeFont;
		private Font _bookmarkFont;
		private long _pictureShownTickCount;

		internal long CurrentTimeMsForTests => _timeMs;
		internal string CurrentTimeTextForTests => _timeText;
		internal string? CurrentBookmarkNameForTests => _bookmarkName;
		internal bool HasPictureForTests => _picture != null;
		internal Size CurrentPictureSizeForTests => _picture?.Size ?? Size.Empty;
		internal Bitmap? DisplayBitmapForTests => _picture;
		internal long PictureShownTickCountForTests => _pictureShownTickCount;
		internal Color ResolvedTextColorForTests => ResolveTextColor(_theme);
		internal Color ResolvedBackgroundColorForTests => ResolveBackgroundColor(_theme);

		public SeekPreviewForm()
		{
			Name = "SeekPreviewForm";
			Text = UiStrings.Get("SeekPreview_WindowTitle");
			AccessibleName = UiStrings.Get("SeekPreview_WindowTitle");
			FormBorderStyle = FormBorderStyle.None;
			ShowInTaskbar = false;
			StartPosition = FormStartPosition.Manual;
			TabStop = false;
			SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
			UpdateStyles();

			_timeFont = CreateTimeFont();
			_bookmarkFont = CreateBookmarkFont();
		}

		protected override bool ShowWithoutActivation => true;

		protected override CreateParams CreateParams
		{
			get
			{
				var cp = base.CreateParams;
				cp.ExStyle |= WsExNoActivate | WsExToolWindow;
				return cp;
			}
		}

		protected override void WndProc(ref Message m)
		{
			if (m.Msg == WmNcHitTest)
			{
				m.Result = (IntPtr)HtTransparent;
				return;
			}
			base.WndProc(ref m);
		}

		internal static Color ResolveBackgroundColor(ThemeColors theme) =>
			theme.IsHighContrast ? theme.Background : theme.ControlBackground;

		internal static Color ResolveTextColor(ThemeColors theme)
		{
			var bg = ResolveBackgroundColor(theme);
			return theme.IsHighContrast
				? theme.Foreground
				: ThemeManager.EnsureContrast(theme.Foreground, bg, 4.5);
		}

		internal static Color ResolveBorderColor(ThemeColors theme)
		{
			var bg = ResolveBackgroundColor(theme);
			return theme.IsHighContrast
				? theme.Border
				: ThemeManager.EnsureContrast(theme.Border, bg, 3.0);
		}

		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			BackColor = ResolveBackgroundColor(theme);
			ForeColor = ResolveTextColor(theme);
			RefreshFonts();
			if (Visible && IsHandleCreated)
			{
				Invalidate();
			}
		}

		internal void RefreshFonts()
		{
			var oldTime = _timeFont;
			var oldBookmark = _bookmarkFont;
			_timeFont = CreateTimeFont();
			_bookmarkFont = CreateBookmarkFont();
			oldTime.Dispose();
			oldBookmark.Dispose();
		}

		private static Font CreateTimeFont() =>
			new(Constants.DefaultFontFamily, Math.Max(8.5f, 9f * UiTextScale.ScaleFactor), FontStyle.Bold);

		private static Font CreateBookmarkFont() =>
			new(Constants.DefaultFontFamily, Math.Max(8f, 8.5f * UiTextScale.ScaleFactor), FontStyle.Regular);

		/// <summary>Updates content and positions the popup above <paramref name="anchorControl"/> at <paramref name="anchorClientX"/>.</summary>
		public void ShowPreview(
			Control anchorControl,
			int anchorClientX,
			long timeMs,
			Bitmap? picture,
			string? bookmarkName,
			bool replacePicture)
		{
			ArgumentNullException.ThrowIfNull(anchorControl);
			if (IsDisposed)
			{
				picture?.Dispose();
				return;
			}

			_timeMs = Math.Max(0L, timeMs);
			_timeText = VideoFileInfo.FormatTime(_timeMs);
			_bookmarkName = string.IsNullOrWhiteSpace(bookmarkName) ? null : bookmarkName.Trim();
			AccessibleDescription = string.IsNullOrEmpty(_bookmarkName)
				? _timeText
				: $"{_timeText} — {_bookmarkName}";

			if (replacePicture)
			{
				var old = _picture;
				_picture = picture;
				old?.Dispose();
				if (_picture != null)
				{
					_pictureShownTickCount = Environment.TickCount64;
				}
			}
			else if (picture != null)
			{
				picture.Dispose();
			}

			RefreshFonts();
			var popupSize = ComputePopupSize();
			Size = popupSize;

			if (anchorControl.IsHandleCreated)
			{
				var screenAnchor = anchorControl.PointToScreen(new Point(anchorClientX, 0));
				var workArea = Screen.FromControl(anchorControl).WorkingArea;
				int x = screenAnchor.X - (popupSize.Width / 2);
				int y = screenAnchor.Y - popupSize.Height - 6;
				x = Math.Clamp(x, workArea.Left + 4, Math.Max(workArea.Left + 4, workArea.Right - popupSize.Width - 4));
				if (y < workArea.Top + 4)
				{
					y = Math.Min(workArea.Bottom - popupSize.Height - 4, anchorControl.PointToScreen(new Point(0, anchorControl.Height)).Y + 6);
				}
				Location = new Point(x, y);
			}

			if (!Visible)
			{
				Show();
			}
			Invalidate();
			Update();
		}

		public void HidePreview()
		{
			var old = _picture;
			_picture = null;
			old?.Dispose();
			_bookmarkName = null;
			if (Visible)
			{
				Hide();
			}
		}

		private Size ComputePopupSize()
		{
			int maxTextWidth = (int)Math.Round(Math.Max(Constants.SeekPreviewMaxWidth, 200) * UiTextScale.ScaleFactor);
			var timeSize = TextRenderer.MeasureText(_timeText, _timeFont, new Size(maxTextWidth, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
			int width = timeSize.Width;
			int height = timeSize.Height;

			if (_picture != null)
			{
				width = Math.Max(width, _picture.Width);
				height += _picture.Height + SectionGap;
			}

			if (!string.IsNullOrEmpty(_bookmarkName))
			{
				var bmSize = TextRenderer.MeasureText(_bookmarkName, _bookmarkFont, new Size(maxTextWidth, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
				width = Math.Max(width, Math.Min(bmSize.Width, maxTextWidth));
				height += bmSize.Height + SectionGap;
			}

			return new Size(width + (OuterPadding * 2), height + (OuterPadding * 2));
		}

		protected override void OnPaint(PaintEventArgs e)
		{
			var g = e.Graphics;
			var bg = ResolveBackgroundColor(_theme);
			var fg = ResolveTextColor(_theme);
			var border = ResolveBorderColor(_theme);

			g.Clear(bg);
			using (var pen = new Pen(border, 1f))
			{
				g.DrawRectangle(pen, 0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1));
			}

			int y = OuterPadding;
			int innerWidth = Math.Max(1, Width - (OuterPadding * 2));

			if (_picture != null)
			{
				int picX = OuterPadding + Math.Max(0, (innerWidth - _picture.Width) / 2);
				g.DrawImage(_picture, picX, y, _picture.Width, _picture.Height);
				y += _picture.Height + SectionGap;
			}

			var timeSize = TextRenderer.MeasureText(_timeText, _timeFont, new Size(innerWidth, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
			var timeRect = new Rectangle(OuterPadding, y, innerWidth, timeSize.Height);
			TextRenderer.DrawText(g, _timeText, _timeFont, timeRect, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
			y += timeSize.Height + SectionGap;

			if (!string.IsNullOrEmpty(_bookmarkName))
			{
				var bmRect = new Rectangle(OuterPadding, y, innerWidth, Math.Max(1, Height - OuterPadding - y));
				TextRenderer.DrawText(
					g,
					_bookmarkName,
					_bookmarkFont,
					bmRect,
					fg,
					TextFormatFlags.HorizontalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_picture?.Dispose();
				_picture = null;
				_timeFont.Dispose();
				_bookmarkFont.Dispose();
			}
			base.Dispose(disposing);
		}
	}
}
