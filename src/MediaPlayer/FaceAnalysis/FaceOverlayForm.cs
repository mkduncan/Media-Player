using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Top-level, borderless, transparent, click-through window that draws face bounding boxes over the
	/// VLC video surface. A child control cannot paint above VLC's video window; only a peer top-level
	/// window owned by the main form sits above it.
	/// </summary>
	public sealed class FaceOverlayForm : Form, IThemeAwareForm
	{
		// Avoid #00FF00 pure green used by Windows High Contrast #1.
		private static readonly Color KeyColor = Color.FromArgb(255, 1, 254, 1);

		private const int WsExNoActivate = 0x08000000;
		private const int WsExToolWindow = 0x00000080;
		private const int WmNcHitTest = 0x0084;
		private const int HtTransparent = -1;

		private Pen _outlinePen = new(Color.Black, 3f);
		private Pen _innerPen = new(Color.Gold, 1.5f);
		private Pen _textOutlinePen = new(Color.Black, 2f) { LineJoin = LineJoin.Round };
		private SolidBrush _textBrush = new(Color.White);
		private readonly FontFamily _labelFamily = new(Constants.DefaultFontFamily);
		private (Color Outline, Color InnerBox, Color TextOutline, Color TextFill) _activeColors =
			(Color.Black, Color.Gold, Color.Black, Color.White);

		public FaceOverlayForm()
		{
			FormBorderStyle = FormBorderStyle.None;
			ShowInTaskbar = false;
			StartPosition = FormStartPosition.Manual;
			AllowTransparency = true;
			BackColor = KeyColor;
			TransparencyKey = KeyColor;
			TabStop = false;
			SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
			UpdateStyles();
		}

		internal (Color Outline, Color InnerBox, Color TextOutline, Color TextFill) ActiveOverlayColorsForTests => _activeColors;

		public static (Color Outline, Color InnerBox, Color TextOutline, Color TextFill) ResolveOverlayColors(ThemeColors theme) =>
			theme.IsHighContrast
				? (theme.Background, theme.Highlight, theme.Background, theme.Foreground)
				: (Color.Black, Color.Gold, Color.Black, Color.White);

		public void ApplyTheme(ThemeColors theme)
		{
			var colors = ResolveOverlayColors(theme);
			_activeColors = colors;

			var oldOutline = _outlinePen;
			var oldInner = _innerPen;
			var oldTextOutline = _textOutlinePen;
			var oldTextBrush = _textBrush;

			_outlinePen = new Pen(colors.Outline, 3f);
			_innerPen = new Pen(colors.InnerBox, 1.5f);
			_textOutlinePen = new Pen(colors.TextOutline, 2f) { LineJoin = LineJoin.Round };
			_textBrush = new SolidBrush(colors.TextFill);

			oldOutline.Dispose();
			oldInner.Dispose();
			oldTextOutline.Dispose();
			oldTextBrush.Dispose();

			if (IsHandleCreated)
			{
				Invalidate();
			}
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

		[Browsable(false)]
		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public IReadOnlyList<FaceOverlayItem> Items { get; set; } = Array.Empty<FaceOverlayItem>();

		[Browsable(false)]
		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public bool DrawBoxes { get; set; }

		/// <summary>Size used to place the video inside the overlay: the frame's display size for Fit and
		/// Stretch, and the decoded pixel size for Native.</summary>
		[Browsable(false)]
		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public SizeF VideoDisplaySize { get; set; } = new(1f, 1f);

		[Browsable(false)]
		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public VideoDisplayMode DisplayMode { get; set; } = VideoDisplayMode.FitFrame;

		[Browsable(false)]
		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public bool ShowLabels { get; set; } = true;

		protected override void OnPaint(PaintEventArgs e)
		{
			var g = e.Graphics;
			g.Clear(KeyColor);
			if (!DrawBoxes || Items.Count == 0) return;

			g.SmoothingMode = SmoothingMode.AntiAlias;
			var labelEmPixels = 9f * DeviceDpi / 72f;
			foreach (var item in Items)
			{
				var mapped = VideoFaceLayoutMapper.MapNormalizedRectToOverlay(item.NormalizedBox, VideoDisplaySize, ClientRectangle, DisplayMode);
				if (mapped.Width < 2 || mapped.Height < 2) continue;

				g.DrawRectangle(_outlinePen, mapped.X, mapped.Y, mapped.Width, mapped.Height);
				g.DrawRectangle(_innerPen, mapped.X, mapped.Y, mapped.Width, mapped.Height);

				if (ShowLabels && item.Label.Length > 0)
				{
					var labelPoint = new PointF(mapped.X + 2, Math.Max(0, mapped.Y - labelEmPixels * 1.3f - 2));
					using var path = new GraphicsPath();
					path.AddString(item.Label, _labelFamily, (int)FontStyle.Bold, labelEmPixels, labelPoint, StringFormat.GenericDefault);
					g.DrawPath(_textOutlinePen, path);
					g.FillPath(_textBrush, path);
				}
			}
		}

		protected override void OnFormClosing(FormClosingEventArgs e)
		{
			if (e.CloseReason == CloseReason.UserClosing)
			{
				e.Cancel = true;
				Visible = false;
				return;
			}

			base.OnFormClosing(e);
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_outlinePen.Dispose();
				_innerPen.Dispose();
				_textOutlinePen.Dispose();
				_textBrush.Dispose();
				_labelFamily.Dispose();
			}
			base.Dispose(disposing);
		}

		/// <summary>
		/// Builds the short overlay label (<c>#3</c> for detection-only, <c>#3 28F</c> when confident,
		/// or <c>?</c> for uncertain age/gender estimates).
		/// </summary>
		public static string BuildLabel(TrackedFace face, bool includeAgeGender = false)
		{
			if (!includeAgeGender)
			{
				return $"#{face.Id}";
			}

			var gender = face.GenderLabel;
			char genderChar = ' ';
			if (!string.IsNullOrEmpty(gender) && gender != "—")
			{
				genderChar = FaceModelLabelSet.IsUncertain(gender) ? '?'
					: gender.StartsWith("Male", StringComparison.OrdinalIgnoreCase) ? 'M'
					: gender.StartsWith("Female", StringComparison.OrdinalIgnoreCase) ? 'F'
					: gender[0];
			}

			var rawAge = face.AgeLabel;
			string? ageToken = null;
			if (!string.IsNullOrEmpty(rawAge) && rawAge != "—")
			{
				ageToken = FaceModelLabelSet.IsUncertain(rawAge) ? "?" : rawAge;
			}

			if (string.IsNullOrEmpty(ageToken))
			{
				return genderChar == ' ' ? $"#{face.Id}" : $"#{face.Id} {genderChar}";
			}

			return genderChar == ' ' ? $"#{face.Id} {ageToken}" : $"#{face.Id} {ageToken}{genderChar}";
		}
	}
}
