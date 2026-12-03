using System.Drawing;
using System.Drawing.Drawing2D;

namespace MediaPlayer
{
	public static class ThumbnailPlaceholder
	{
		/// <summary>Themed tile shown until a file's thumbnail is ready: a subtle panel with a play mark.</summary>
		public static Bitmap CreateDefaultBitmap(ThemeColors theme)
		{
			var bitmap = new Bitmap(Constants.ThumbnailWidth, Constants.ThumbnailHeight);
			using var g = Graphics.FromImage(bitmap);
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			g.Clear(ThemeManager.Blend(theme.ListBackground, theme.Foreground, 0.07f));

			var mark = ThemeManager.Blend(theme.ListBackground, theme.Foreground, 0.4f);
			const float diameter = 40f;
			var circle = new RectangleF((bitmap.Width - diameter) / 2f, (bitmap.Height - diameter) / 2f, diameter, diameter);
			using (var pen = new Pen(mark, 2f))
			{
				g.DrawEllipse(pen, circle);
			}
			const int glyph = 22;
			using var play = IconRenderer.Render(IconType.Play, glyph, mark);
			g.DrawImage(play, (bitmap.Width - glyph) / 2, (bitmap.Height - glyph) / 2, glyph, glyph);
			return bitmap;
		}
	}
}
