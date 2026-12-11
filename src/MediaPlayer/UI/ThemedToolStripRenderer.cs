using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>Renders menus, context menus, and the status bar in the active theme's colors. The stock
	/// renderer draws drop-downs in system colors, which leaves light menus (and unreadable selected
	/// items) under a dark theme.</summary>
	internal sealed class ThemedToolStripRenderer : ToolStripProfessionalRenderer
	{
		private readonly ThemeColors _theme;

		public ThemedToolStripRenderer(ThemeColors theme) : base(new ThemedColorTable(theme))
		{
			_theme = theme;
			RoundedEdges = false;
		}

		internal ThemeColors Theme => _theme;

		private Color DisabledText => _theme.IsHighContrast
			? _theme.DisabledForeground
			: ThemeManager.Blend(_theme.Foreground, _theme.MenuBackground, 0.55f);

		internal Color ResolveItemTextColor(bool enabled, bool selectedOrPressed)
		{
			if (!enabled) return DisabledText;
			if (_theme.IsHighContrast && selectedOrPressed) return _theme.HighlightText;
			return _theme.Foreground;
		}

		protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
		{
			e.TextColor = ResolveItemTextColor(e.Item.Enabled, e.Item.Selected || e.Item.Pressed);
			base.OnRenderItemText(e);
		}

		protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
		{
			bool enabled = e.Item?.Enabled != false;
			bool selectedOrPressed = e.Item is { Selected: true } or { Pressed: true };
			e.ArrowColor = ResolveItemTextColor(enabled, selectedOrPressed);
			base.OnRenderArrow(e);
		}

		protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
		{
			var box = Rectangle.Inflate(e.ImageRectangle, 2, 2);
			var boxFill = _theme.IsHighContrast
				? _theme.Highlight
				: ThemeManager.Blend(_theme.MenuBackground, _theme.Accent, 0.35f);
			using (var fill = new SolidBrush(boxFill))
			{
				e.Graphics.FillRectangle(fill, box);
			}
			// Items with an icon show the icon on the tinted box; plain items get a check glyph.
			if (e.Item.Image != null) return;

			var g = e.Graphics;
			var oldMode = g.SmoothingMode;
			g.SmoothingMode = SmoothingMode.AntiAlias;
			var r = e.ImageRectangle;
			var glyphColor = _theme.IsHighContrast ? _theme.HighlightText : _theme.Foreground;
			using var pen = new Pen(glyphColor, Math.Max(1.5f, r.Height / 9f))
			{
				StartCap = LineCap.Round,
				EndCap = LineCap.Round,
				LineJoin = LineJoin.Round
			};
			g.DrawLines(pen, new[]
			{
				new PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f),
				new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f),
				new PointF(r.Left + r.Width * 0.78f, r.Top + r.Height * 0.30f)
			});
			g.SmoothingMode = oldMode;
		}

		private sealed class ThemedColorTable : ProfessionalColorTable
		{
			private readonly ThemeColors _t;

			public ThemedColorTable(ThemeColors theme)
			{
				_t = theme;
				UseSystemColors = false;
			}

			private Color Selected => _t.IsHighContrast ? _t.Highlight : ThemeManager.Blend(_t.MenuBackground, _t.Accent, 0.28f);
			private Color Pressed => _t.IsHighContrast ? _t.Highlight : ThemeManager.Blend(_t.MenuBackground, _t.Accent, 0.35f);
			private Color Border => _t.IsHighContrast ? _t.Border : ThemeManager.Blend(_t.MenuBackground, _t.Foreground, 0.18f);

			public override Color MenuStripGradientBegin => _t.MenuBackground;
			public override Color MenuStripGradientEnd => _t.MenuBackground;
			public override Color ToolStripDropDownBackground => _t.MenuBackground;
			public override Color ImageMarginGradientBegin => _t.MenuBackground;
			public override Color ImageMarginGradientMiddle => _t.MenuBackground;
			public override Color ImageMarginGradientEnd => _t.MenuBackground;
			public override Color MenuBorder => Border;
			public override Color MenuItemBorder => Selected;
			public override Color MenuItemSelected => Selected;
			public override Color MenuItemSelectedGradientBegin => Selected;
			public override Color MenuItemSelectedGradientEnd => Selected;
			public override Color MenuItemPressedGradientBegin => Pressed;
			public override Color MenuItemPressedGradientMiddle => Pressed;
			public override Color MenuItemPressedGradientEnd => Pressed;
			public override Color SeparatorDark => Border;
			public override Color SeparatorLight => _t.MenuBackground;
			public override Color CheckBackground => Selected;
			public override Color CheckSelectedBackground => Pressed;
			public override Color CheckPressedBackground => Pressed;
			public override Color ButtonSelectedHighlight => Selected;
			public override Color ButtonSelectedBorder => Selected;
			public override Color ButtonSelectedGradientBegin => Selected;
			public override Color ButtonSelectedGradientMiddle => Selected;
			public override Color ButtonSelectedGradientEnd => Selected;
			public override Color ButtonPressedGradientBegin => Pressed;
			public override Color ButtonPressedGradientMiddle => Pressed;
			public override Color ButtonPressedGradientEnd => Pressed;
			public override Color ButtonPressedBorder => Pressed;
			public override Color StatusStripGradientBegin => _t.MenuBackground;
			public override Color StatusStripGradientEnd => _t.MenuBackground;
			public override Color ToolStripBorder => _t.MenuBackground;
			public override Color ToolStripGradientBegin => _t.ToolbarBackground;
			public override Color ToolStripGradientMiddle => _t.ToolbarBackground;
			public override Color ToolStripGradientEnd => _t.ToolbarBackground;
		}
	}
}
