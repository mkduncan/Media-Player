using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>
	/// Icon button for the transport bar. It blends into the bar at rest and shows a rounded highlight on
	/// hover and press, plus a focus ring for keyboard users. <see cref="IsPrimary"/> draws the icon on an
	/// accent circle (play/pause), and <see cref="ShowIndicator"/> adds an accent dot under the icon to
	/// mark a mode that is on.
	/// </summary>
	internal sealed class TransportButton : Button
	{
		private ThemeColors? _theme;
		private bool _hovered;
		private bool _pressed;
		private bool _isPrimary;
		private bool _showIndicator;

		public TransportButton()
		{
			SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
			FlatStyle = FlatStyle.Flat;
			FlatAppearance.BorderSize = 0;
		}

		[DefaultValue(false)]
		public bool IsPrimary
		{
			get => _isPrimary;
			set { if (_isPrimary != value) { _isPrimary = value; Invalidate(); } }
		}

		[DefaultValue(false)]
		public bool ShowIndicator
		{
			get => _showIndicator;
			set { if (_showIndicator != value) { _showIndicator = value; Invalidate(); } }
		}

		/// <summary>Pixel size the icon should be rendered at for the button's current size.</summary>
		public int IconPixelSize
		{
			get
			{
				var extent = Math.Min(ClientSize.Width, ClientSize.Height);
				if (extent <= 0) extent = LogicalToDeviceUnits(36);
				var size = _isPrimary ? (extent - LogicalToDeviceUnits(4)) * 0.5f : extent * 0.56f;
				return Math.Clamp((int)MathF.Round(size), 12, 64);
			}
		}

		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			Invalidate();
		}

		protected override void OnMouseEnter(EventArgs e)
		{
			_hovered = true;
			Invalidate();
			base.OnMouseEnter(e);
		}

		protected override void OnMouseLeave(EventArgs e)
		{
			_hovered = false;
			_pressed = false;
			Invalidate();
			base.OnMouseLeave(e);
		}

		protected override void OnMouseDown(MouseEventArgs mevent)
		{
			if (mevent.Button == MouseButtons.Left)
			{
				_pressed = true;
				Invalidate();
			}
			base.OnMouseDown(mevent);
		}

		protected override void OnMouseUp(MouseEventArgs mevent)
		{
			if (_pressed)
			{
				_pressed = false;
				Invalidate();
			}
			base.OnMouseUp(mevent);
		}

		protected override void OnGotFocus(EventArgs e)
		{
			Invalidate();
			base.OnGotFocus(e);
		}

		protected override void OnLostFocus(EventArgs e)
		{
			Invalidate();
			base.OnLostFocus(e);
		}

		protected override void OnPaintBackground(PaintEventArgs pevent)
		{
			// Painted in OnPaint together with everything else to avoid flicker.
		}

		protected override void OnPaint(PaintEventArgs pevent)
		{
			var g = pevent.Graphics;
			var back = Parent?.BackColor ?? BackColor;
			g.Clear(back);
			if (_theme is not { } theme) return;

			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			var bounds = ClientRectangle;
			var inset = LogicalToDeviceUnits(2);
			var radius = LogicalToDeviceUnits(6);

			if (theme.IsHighContrast)
			{
				if (_isPrimary)
				{
					var diameter = Math.Min(bounds.Width, bounds.Height) - 2 * inset;
					var circle = new RectangleF((bounds.Width - diameter) / 2f, (bounds.Height - diameter) / 2f, diameter, diameter);
					var fill = Enabled ? theme.Highlight : back;
					using (var brush = new SolidBrush(fill))
					{
						g.FillEllipse(brush, circle);
					}
					var borderColor = !Enabled ? theme.DisabledForeground
						: (_hovered || _pressed) ? theme.Foreground
						: theme.Border;
					var borderWidth = (_hovered || _pressed) ? 2f : 1.5f;
					using var borderPen = new Pen(borderColor, borderWidth);
					g.DrawEllipse(borderPen, circle);
				}
				else if (Enabled && (_hovered || _pressed))
				{
					var outlineColor = _pressed ? theme.Foreground : theme.Highlight;
					using var pen = new Pen(outlineColor, 2f) { Alignment = PenAlignment.Inset };
					using var path = RoundedRect(Rectangle.Inflate(bounds, -inset, -inset), radius);
					g.DrawPath(pen, path);
				}
			}
			else if (_isPrimary)
			{
				var diameter = Math.Min(bounds.Width, bounds.Height) - 2 * inset;
				var circle = new RectangleF((bounds.Width - diameter) / 2f, (bounds.Height - diameter) / 2f, diameter, diameter);
				var fill = !Enabled ? ThemeManager.Blend(theme.Accent, back, 0.6f)
					: _pressed ? ThemeManager.Blend(theme.Accent, Color.Black, 0.2f)
					: _hovered ? ThemeManager.Blend(theme.Accent, Color.White, 0.16f)
					: theme.Accent;
				using var brush = new SolidBrush(fill);
				g.FillEllipse(brush, circle);
			}
			else if (Enabled && (_hovered || _pressed))
			{
				var highlight = ThemeManager.Blend(back, theme.Foreground, _pressed ? 0.2f : 0.11f);
				using var brush = new SolidBrush(highlight);
				using var path = RoundedRect(Rectangle.Inflate(bounds, -inset, -inset), radius);
				g.FillPath(brush, path);
			}

			if (Image is { } image)
			{
				var x = (bounds.Width - image.Width) / 2;
				var y = (bounds.Height - image.Height) / 2;
				if (_showIndicator) y -= LogicalToDeviceUnits(2);
				if (Enabled)
				{
					g.DrawImage(image, new Rectangle(x, y, image.Width, image.Height));
				}
				else
				{
					ControlPaint.DrawImageDisabled(g, image, x, y, back);
				}

				if (_showIndicator)
				{
					var dot = LogicalToDeviceUnits(4);
					var dotY = Math.Min(y + image.Height + LogicalToDeviceUnits(2), bounds.Height - dot - inset);
					var dotColor = theme.IsHighContrast
						? (theme.Highlight.ToArgb() == back.ToArgb() ? theme.Foreground : theme.Highlight)
						: ThemeManager.EnsureContrast(theme.Accent, back);
					using var brush = new SolidBrush(dotColor);
					g.FillEllipse(brush, (bounds.Width - dot) / 2f, dotY, dot, dot);
				}
			}

			if (Focused && ShowFocusCues)
			{
				using var pen = new Pen(theme.Foreground, LogicalToDeviceUnits(2)) { Alignment = PenAlignment.Inset };
				using var path = RoundedRect(Rectangle.Inflate(bounds, -1, -1), radius);
				g.DrawPath(pen, path);
			}
		}

		private static GraphicsPath RoundedRect(Rectangle r, int radius)
		{
			var path = new GraphicsPath();
			var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
			if (d <= 0)
			{
				path.AddRectangle(r);
				return path;
			}
			path.AddArc(r.X, r.Y, d, d, 180, 90);
			path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
			path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
			path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
			path.CloseFigure();
			return path;
		}
	}
}
