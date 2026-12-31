using System;
using System.Drawing;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>A message in the corner of the picture. The mouse goes through it to the video.</summary>
	internal sealed class PictureMessage : Control
	{
		private const int WmNcHitTest = 0x0084;
		private const int HtTransparent = -1;
		private const float FontSize = 18f;
		private const TextFormatFlags Format = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.TextBoxControl;

		private Font _messageFont = new(Constants.DefaultFontFamily, FontSize);
		private Color _border = Color.Gray;

		internal PictureMessage()
		{
			SetStyle(ControlStyles.Selectable, false);
			SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
			TabStop = false;
			AccessibleRole = AccessibleRole.StaticText;
		}

		private int TextMargin => LogicalToDeviceUnits(12);

		internal void ShowText(string text, ThemeColors theme)
		{
			var area = Parent!.ClientSize;
			_messageFont.Dispose();
			_messageFont = new Font(Constants.DefaultFontFamily, FontSize * UiTextScale.ScaleFactor);
			BackColor = SeekPreviewForm.ResolveBackgroundColor(theme);
			ForeColor = SeekPreviewForm.ResolveTextColor(theme);
			_border = SeekPreviewForm.ResolveBorderColor(theme);
			Text = text;
			AccessibleName = text;
			int corner = LogicalToDeviceUnits(24);
			var widest = new Size(Math.Max(1, area.Width - 2 * (corner + TextMargin)), Math.Max(1, area.Height / 2));
			var needed = TextRenderer.MeasureText(text, _messageFont, widest, Format);
			Bounds = new Rectangle(corner, corner, Math.Min(needed.Width, widest.Width) + 2 * TextMargin, Math.Min(needed.Height, widest.Height) + 2 * TextMargin);
			Visible = true;
			Invalidate();
			Update();
		}

		protected override void OnPaint(PaintEventArgs e)
		{
			e.Graphics.Clear(BackColor);
			using (var pen = new Pen(_border)) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
			TextRenderer.DrawText(e.Graphics, Text, _messageFont, Rectangle.Inflate(ClientRectangle, -TextMargin, -TextMargin), ForeColor, Format);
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

		protected override void Dispose(bool disposing)
		{
			if (disposing) _messageFont.Dispose();
			base.Dispose(disposing);
		}
	}
}
