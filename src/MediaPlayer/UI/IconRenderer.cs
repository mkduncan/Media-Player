using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace MediaPlayer
{
	public enum IconType
	{
		// Transport
		Play,
		Pause,
		Stop,
		Next,
		Previous,

		// Volume: the mute button shows the current level.
		VolumeHigh,
		VolumeLow,
		VolumeOff,
		Mute,

		// Play modes
		Shuffle,
		ShuffleRandom,
		Repeat,
		RepeatOne,

		// Commands
		AddFiles,
		AddFolder,
		Folder,
		OpenPlaylist,
		SavePlaylist,
		Speed,
		Rotate,
		AudioLevels,
		PlaylistView,
		DisplayMode,
		Theme,
		Refresh,
		Database,
		Broom,
		BarChart,
		Cancel,
		Keyboard,
		Document,
		Info,
		RemoveFromList,
		Trash,
		FaceScan
	}

	/// <summary>
	/// Draws the app's monochrome icons as vectors on a 24-unit grid, directly at the requested pixel
	/// size so they stay crisp at every DPI. Strokes are 2 units wide with round caps and joins, and
	/// fills that should have hard edges are snapped to whole pixels.
	/// </summary>
	public static class IconRenderer
	{
		private static readonly ConcurrentDictionary<(IconType Type, int Size, int Argb), Image> Cache = new();

		public static Image GetIcon(IconType type, int size, Color color) =>
			Cache.GetOrAdd((type, size, color.ToArgb()), key => Render(key.Type, key.Size, Color.FromArgb(key.Argb)));

		/// <summary>Clone for menus: disposing a menu or clearing the cache must not affect the other.</summary>
		public static Image CloneForMenu(IconType type, int size, Color color) =>
			(Image)GetIcon(type, size, color).Clone();

		public static void ClearCache()
		{
			foreach (var pair in Cache)
			{
				try { pair.Value.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose icon: {ex.Message}"); }
			}
			Cache.Clear();
		}

		internal static Bitmap Render(IconType type, int size, Color color)
		{
			var bitmap = new Bitmap(size, size);
			using var c = new Canvas(bitmap, size, color);
			switch (type)
			{
				case IconType.Play: c.FillRoundedPolygon(2.4f, (7.5f, 4.5f), (20f, 12f), (7.5f, 19.5f)); break;
				case IconType.Pause:
					c.FillRect(6.5f, 5f, 4f, 14f, 1.25f);
					c.FillRect(13.5f, 5f, 4f, 14f, 1.25f);
					break;
				case IconType.Stop: c.FillRect(6f, 6f, 12f, 12f, 2f); break;
				case IconType.Next:
					c.FillRoundedPolygon(2f, (5f, 5.5f), (15f, 12f), (5f, 18.5f));
					c.FillRect(16.5f, 5.5f, 2.5f, 13f, 1.25f);
					break;
				case IconType.Previous:
					c.FillRoundedPolygon(2f, (19f, 5.5f), (9f, 12f), (19f, 18.5f));
					c.FillRect(5f, 5.5f, 2.5f, 13f, 1.25f);
					break;
				case IconType.VolumeHigh: DrawSpeaker(c); DrawWave(c, 3.75f); DrawWave(c, 7.25f); break;
				case IconType.VolumeLow: DrawSpeaker(c); DrawWave(c, 3.75f); break;
				case IconType.VolumeOff: DrawSpeaker(c); break;
				case IconType.Mute:
					DrawSpeaker(c);
					c.Line(16f, 9.5f, 21f, 14.5f);
					c.Line(21f, 9.5f, 16f, 14.5f);
					break;
				case IconType.Shuffle: DrawShuffle(c); break;
				case IconType.ShuffleRandom:
					c.StrokeRect(4f, 4f, 16f, 16f, 3.5f);
					c.FillCircle(8.75f, 8.75f, 1.7f);
					c.FillCircle(12f, 12f, 1.7f);
					c.FillCircle(15.25f, 15.25f, 1.7f);
					break;
				case IconType.Repeat: DrawRepeat(c); break;
				case IconType.RepeatOne:
					DrawRepeat(c);
					c.Polyline((10.5f, 10.25f), (12.5f, 8.75f), (12.5f, 15.25f));
					break;
				case IconType.AddFiles: DrawDocument(c); c.PlusBadge(18f, 18f); break;
				case IconType.AddFolder: DrawFolder(c); c.PlusBadge(18f, 18f); break;
				case IconType.Folder: DrawFolder(c); break;
				case IconType.OpenPlaylist:
					c.Line(3f, 6f, 16f, 6f);
					c.Line(3f, 11f, 16f, 11f);
					c.Line(3f, 16f, 10f, 16f);
					c.FillRoundedPolygon(1.2f, (14f, 13f), (21.5f, 17.25f), (14f, 21.5f));
					break;
				case IconType.SavePlaylist:
					c.StrokeRoundedPolygon(2f, (3.5f, 3.5f), (17f, 3.5f), (20.5f, 7f), (20.5f, 20.5f), (3.5f, 20.5f));
					c.Polyline((7.5f, 3.5f), (7.5f, 8f), (15f, 8f), (15f, 3.5f));
					c.Polyline((7f, 20.5f), (7f, 14f), (17f, 14f), (17f, 20.5f));
					break;
				case IconType.Speed:
					c.Arc(12f, 13.5f, 8.5f, 150f, 240f);
					c.Line(12f, 13.5f, 16.25f, 9.25f);
					c.FillCircle(12f, 13.5f, 2f);
					break;
				case IconType.Rotate:
					c.Arc(12f, 13f, 7.5f, 0f, 270f);
					c.Chevron(12f, 5.5f, 1f, 0f);
					break;
				case IconType.AudioLevels:
					c.Line(4f, 10f, 4f, 14f);
					c.Line(8f, 7f, 8f, 17f);
					c.Line(12f, 3.5f, 12f, 20.5f);
					c.Line(16f, 7f, 16f, 17f);
					c.Line(20f, 10f, 20f, 14f);
					break;
				case IconType.PlaylistView:
					foreach (var y in new[] { 6f, 12f, 18f })
					{
						c.FillCircle(4.5f, y, 1.5f);
						c.Line(9f, y, 20.5f, y);
					}
					break;
				case IconType.DisplayMode:
					c.StrokeRect(2.5f, 4.5f, 19f, 15f, 2.5f);
					c.Polyline((6.5f, 11.5f), (6.5f, 8.5f), (9.5f, 8.5f));
					c.Polyline((17.5f, 12.5f), (17.5f, 15.5f), (14.5f, 15.5f));
					break;
				case IconType.Theme:
					c.StrokeCircle(12f, 12f, 8.5f);
					c.FillHalfCircle(12f, 12f, 8.5f);
					break;
				case IconType.Refresh:
					c.Arc(12f, 12f, 7.5f, 200f, 135f);
					c.ArcChevron(12f, 12f, 7.5f, 335f);
					c.Arc(12f, 12f, 7.5f, 20f, 135f);
					c.ArcChevron(12f, 12f, 7.5f, 155f);
					break;
				case IconType.Database:
					c.StrokeEllipse(12f, 6f, 7f, 2.75f);
					c.Line(5f, 6f, 5f, 18f);
					c.Line(19f, 6f, 19f, 18f);
					c.EllipseArc(12f, 12f, 7f, 2.75f, 0f, 180f);
					c.EllipseArc(12f, 18f, 7f, 2.75f, 0f, 180f);
					break;
				case IconType.Broom: DrawBroom(c); break;
				case IconType.BarChart:
					c.FillRect(4f, 12f, 4f, 8f, 1f);
					c.FillRect(10f, 4f, 4f, 16f, 1f);
					c.FillRect(16f, 8f, 4f, 12f, 1f);
					break;
				case IconType.Cancel:
					c.StrokeCircle(12f, 12f, 8.5f);
					c.Line(9f, 9f, 15f, 15f);
					c.Line(15f, 9f, 9f, 15f);
					break;
				case IconType.Keyboard:
					c.StrokeRect(2.5f, 5.5f, 19f, 13f, 2.5f);
					foreach (var x in new[] { 6.75f, 10.25f, 13.75f, 17.25f })
					{
						c.FillCircle(x, 9.75f, 1.2f);
					}
					c.Line(8f, 14.25f, 16f, 14.25f);
					break;
				case IconType.Document:
					DrawDocument(c);
					c.Line(8.5f, 12.5f, 15f, 12.5f);
					c.Line(8.5f, 16.5f, 13f, 16.5f);
					break;
				case IconType.Info:
					c.StrokeCircle(12f, 12f, 9f);
					c.FillCircle(12f, 7.75f, 1.4f);
					c.Line(12f, 11f, 12f, 16.75f);
					break;
				case IconType.RemoveFromList:
					c.Line(3f, 6f, 18f, 6f);
					c.Line(3f, 11f, 11f, 11f);
					c.Line(3f, 16f, 9f, 16f);
					c.Line(14.5f, 12.5f, 20.5f, 18.5f);
					c.Line(20.5f, 12.5f, 14.5f, 18.5f);
					break;
				case IconType.Trash:
					c.Line(4f, 6.5f, 20f, 6.5f);
					c.Polyline((9.5f, 6.5f), (9.5f, 3.75f), (14.5f, 3.75f), (14.5f, 6.5f));
					c.Polyline((6f, 6.5f), (7f, 20.5f), (17f, 20.5f), (18f, 6.5f));
					c.Line(10.25f, 10.5f, 10.5f, 16.5f);
					c.Line(13.75f, 10.5f, 13.5f, 16.5f);
					break;
				case IconType.FaceScan:
					// Viewfinder corners around a minimalist face silhouette.
					c.Polyline((3.5f, 8f), (3.5f, 3.5f), (8f, 3.5f));
					c.Polyline((16f, 3.5f), (20.5f, 3.5f), (20.5f, 8f));
					c.Polyline((20.5f, 16f), (20.5f, 20.5f), (16f, 20.5f));
					c.Polyline((8f, 20.5f), (3.5f, 20.5f), (3.5f, 16f));
					c.StrokeCircle(12f, 11.5f, 4.75f);
					c.FillCircle(10.25f, 10.75f, 0.9f);
					c.FillCircle(13.75f, 10.75f, 0.9f);
					c.Arc(12f, 12.25f, 2.25f, 25f, 130f);
					break;
				default:
					throw new ArgumentOutOfRangeException(nameof(type), type, null);
			}
			return bitmap;
		}

		private static void DrawSpeaker(Canvas c)
		{
			// Filled, then outlined with a thin round-joined stroke to soften the corners.
			var points = new (float, float)[] { (3.5f, 9f), (7.5f, 9f), (12.5f, 4.5f), (12.5f, 19.5f), (7.5f, 15f), (3.5f, 15f) };
			c.FillPolygonSoft(points);
		}

		private static void DrawWave(Canvas c, float radius) => c.Arc(13f, 12f, radius, -52f, 104f);

		private static void DrawShuffle(Canvas c)
		{
			using var down = new GraphicsPath();
			down.AddLine(c.P(3f, 7.5f), c.P(6.5f, 7.5f));
			down.AddBezier(c.P(6.5f, 7.5f), c.P(10.5f, 7.5f), c.P(12.5f, 16.5f), c.P(16.5f, 16.5f));
			down.AddLine(c.P(16.5f, 16.5f), c.P(20.5f, 16.5f));
			using var up = new GraphicsPath();
			up.AddLine(c.P(3f, 16.5f), c.P(6.5f, 16.5f));
			up.AddBezier(c.P(6.5f, 16.5f), c.P(10.5f, 16.5f), c.P(12.5f, 7.5f), c.P(16.5f, 7.5f));
			up.AddLine(c.P(16.5f, 7.5f), c.P(20.5f, 7.5f));
			using var crossing = new GraphicsPath();
			crossing.AddBezier(c.P(6.5f, 16.5f), c.P(10.5f, 16.5f), c.P(12.5f, 7.5f), c.P(16.5f, 7.5f));

			// Draw one path, cut a gap where the other crosses it, then draw the other on top.
			c.StrokePath(down);
			c.Chevron(20.5f, 16.5f, 1f, 0f);
			c.KnockoutStroke(crossing, 2.5f);
			c.StrokePath(up);
			c.Chevron(20.5f, 7.5f, 1f, 0f);
		}

		private static void DrawRepeat(Canvas c)
		{
			using var top = new GraphicsPath();
			top.AddLine(c.P(4.5f, 12.5f), c.P(4.5f, 9f));
			top.AddArc(c.Box(8f, 9f, 3.5f), 180f, 90f);
			top.AddLine(c.P(8f, 5.5f), c.P(19.5f, 5.5f));
			c.StrokePath(top);
			c.Chevron(19.5f, 5.5f, 1f, 0f);

			using var bottom = new GraphicsPath();
			bottom.AddLine(c.P(19.5f, 11.5f), c.P(19.5f, 15f));
			bottom.AddArc(c.Box(16f, 15f, 3.5f), 0f, 90f);
			bottom.AddLine(c.P(16f, 18.5f), c.P(4.5f, 18.5f));
			c.StrokePath(bottom);
			c.Chevron(4.5f, 18.5f, -1f, 0f);
		}

		private static void DrawDocument(Canvas c)
		{
			c.StrokeRoundedPolygon(1.5f, (5f, 2.5f), (13.5f, 2.5f), (19f, 8f), (19f, 21.5f), (5f, 21.5f));
			c.Polyline((13.5f, 2.5f), (13.5f, 8f), (19f, 8f));
		}

		private static void DrawFolder(Canvas c) =>
			c.StrokeRoundedPolygon(1.5f, (2.5f, 4.5f), (9f, 4.5f), (11.5f, 7f), (21.5f, 7f), (21.5f, 19.5f), (2.5f, 19.5f));

		private static void DrawBroom(Canvas c)
		{
			var state = c.G.Save();
			c.G.TranslateTransform(c.X(12f), c.X(12f));
			c.G.RotateTransform(35f);
			c.G.TranslateTransform(-c.X(12f), -c.X(12f));
			c.Line(12f, 1.5f, 12f, 10.5f);
			c.StrokeRoundedPolygon(1.25f, (7.5f, 10.5f), (16.5f, 10.5f), (18f, 21.5f), (6f, 21.5f));
			c.Line(10f, 15f, 9.5f, 21.5f);
			c.Line(14f, 15f, 14.5f, 21.5f);
			c.G.Restore(state);
		}

		/// <summary>Drawing helpers in grid units (0–24), converted to pixels for the target size.</summary>
		private sealed class Canvas : IDisposable
		{
			private const float Grid = 24f;
			private readonly Bitmap _bitmap;
			private readonly SolidBrush _brush;
			private readonly Pen _pen;
			private readonly float _k;

			public Canvas(Bitmap bitmap, int size, Color color)
			{
				_bitmap = bitmap;
				_k = size / Grid;
				G = Graphics.FromImage(bitmap);
				G.Clear(Color.Transparent);
				G.SmoothingMode = SmoothingMode.AntiAlias;
				G.PixelOffsetMode = PixelOffsetMode.HighQuality;
				G.CompositingQuality = CompositingQuality.HighQuality;
				_brush = new SolidBrush(color);
				// 2 units, but never thinner than 1.5 px so 16 px menu icons stay solid.
				_pen = new Pen(color, MathF.Max(1.5f, 2f * _k))
				{
					StartCap = LineCap.Round,
					EndCap = LineCap.Round,
					LineJoin = LineJoin.Round
				};
			}

			public Graphics G { get; }

			public float X(float units) => units * _k;

			public PointF P(float x, float y) => new(x * _k, y * _k);

			public RectangleF Box(float cx, float cy, float r) => new((cx - r) * _k, (cy - r) * _k, 2 * r * _k, 2 * r * _k);

			public void Line(float x1, float y1, float x2, float y2) => G.DrawLines(_pen, SnapStrokes(new[] { (x1, y1), (x2, y2) }, closed: false));

			public void Polyline(params (float X, float Y)[] points) => G.DrawLines(_pen, SnapStrokes(points, closed: false));

			public void StrokePath(GraphicsPath path) => G.DrawPath(_pen, path);

			public void Arc(float cx, float cy, float r, float start, float sweep) => G.DrawArc(_pen, Box(cx, cy, r), start, sweep);

			public void EllipseArc(float cx, float cy, float rx, float ry, float start, float sweep) =>
				G.DrawArc(_pen, (cx - rx) * _k, (cy - ry) * _k, 2 * rx * _k, 2 * ry * _k, start, sweep);

			public void StrokeEllipse(float cx, float cy, float rx, float ry) =>
				G.DrawEllipse(_pen, (cx - rx) * _k, (cy - ry) * _k, 2 * rx * _k, 2 * ry * _k);

			public void StrokeCircle(float cx, float cy, float r) => G.DrawEllipse(_pen, Box(cx, cy, r));

			public void FillCircle(float cx, float cy, float r) => G.FillEllipse(_brush, Box(cx, cy, r));

			public void FillHalfCircle(float cx, float cy, float r) => G.FillPie(_brush, Box(cx, cy, r), 90f, 180f);

			/// <summary>Open arrowhead whose tip is at (x, y), pointing along (dx, dy).</summary>
			public void Chevron(float x, float y, float dx, float dy, float arm = 3f)
			{
				var length = MathF.Sqrt(dx * dx + dy * dy);
				dx /= length;
				dy /= length;
				Polyline(
					(x - (dx - dy) * arm, y - (dy + dx) * arm),
					(x, y),
					(x - (dx + dy) * arm, y - (dy - dx) * arm));
			}

			/// <summary>Arrowhead at the end of a clockwise arc that stops at <paramref name="angle"/> degrees.</summary>
			public void ArcChevron(float cx, float cy, float r, float angle)
			{
				var radians = angle * MathF.PI / 180f;
				var x = cx + r * MathF.Cos(radians);
				var y = cy + r * MathF.Sin(radians);
				Chevron(x, y, -MathF.Sin(radians), MathF.Cos(radians), 2.75f);
			}

			/// <summary>Rounded rectangle fill with edges snapped to whole pixels.</summary>
			public void FillRect(float x, float y, float w, float h, float radius)
			{
				var left = MathF.Round(x * _k);
				var top = MathF.Round(y * _k);
				var right = MathF.Round((x + w) * _k);
				var bottom = MathF.Round((y + h) * _k);
				using var path = RoundedRect(left, top, right - left, bottom - top, radius * _k);
				G.FillPath(_brush, path);
			}

			public void StrokeRect(float x, float y, float w, float h, float radius)
			{
				var left = SnapStroke(x);
				var top = SnapStroke(y);
				using var path = RoundedRect(left, top, SnapStroke(x + w) - left, SnapStroke(y + h) - top, radius * _k);
				G.DrawPath(_pen, path);
			}

			public void FillRoundedPolygon(float radius, params (float X, float Y)[] points)
			{
				using var path = RoundedPolygon(ToPixels(points), radius * _k);
				G.FillPath(_brush, path);
			}

			public void StrokeRoundedPolygon(float radius, params (float X, float Y)[] points)
			{
				using var path = RoundedPolygon(SnapStrokes(points, closed: true), radius * _k);
				G.DrawPath(_pen, path);
			}

			/// <summary>Fills a polygon and traces it with a thin round-joined stroke, softening its corners.</summary>
			public void FillPolygonSoft(params (float X, float Y)[] points)
			{
				var pixels = ToPixels(points);
				G.FillPolygon(_brush, pixels);
				using var soft = new Pen(_brush.Color, 1.5f * _k) { LineJoin = LineJoin.Round };
				G.DrawPolygon(soft, pixels);
			}

			/// <summary>Clears a circle and draws a plus in it, as a badge over the bottom-right corner.</summary>
			public void PlusBadge(float cx, float cy)
			{
				var circle = Box(cx, cy, 6.25f);
				Knockout(mask => mask.FillEllipse(Brushes.Black, circle));
				Line(cx, cy - 3.5f, cx, cy + 3.5f);
				Line(cx - 3.5f, cy, cx + 3.5f, cy);
			}

			/// <summary>Erases a band around <paramref name="path"/>, <paramref name="gap"/> units wider than a stroke
			/// on each side, so a line drawn along it afterwards reads as passing over what is already there.</summary>
			public void KnockoutStroke(GraphicsPath path, float gap)
			{
				using var wide = new Pen(Color.Black, _pen.Width + 2 * gap * _k);
				Knockout(mask => mask.DrawPath(wide, path));
			}

			/// <summary>Draws a shape into an antialiased mask and removes that much coverage from the icon.</summary>
			private void Knockout(Action<Graphics> drawMask)
			{
				using var maskBitmap = new Bitmap(_bitmap.Width, _bitmap.Height);
				using (var mask = Graphics.FromImage(maskBitmap))
				{
					mask.SmoothingMode = SmoothingMode.AntiAlias;
					mask.PixelOffsetMode = PixelOffsetMode.HighQuality;
					drawMask(mask);
				}
				G.Flush(FlushIntention.Sync);
				for (int y = 0; y < _bitmap.Height; y++)
				{
					for (int x = 0; x < _bitmap.Width; x++)
					{
						var coverage = maskBitmap.GetPixel(x, y).A;
						if (coverage == 0) continue;
						var pixel = _bitmap.GetPixel(x, y);
						if (pixel.A == 0) continue;
						_bitmap.SetPixel(x, y, Color.FromArgb(pixel.A * (255 - coverage) / 255, pixel.R, pixel.G, pixel.B));
					}
				}
			}

			/// <summary>Pixel position for a stroke centred on <paramref name="units"/>, moved so the stroke's
			/// edge lands on a pixel boundary.</summary>
			private float SnapStroke(float units)
			{
				var half = _pen.Width / 2f;
				return MathF.Round(units * _k - half) + half;
			}

			/// <summary>Converts to pixels, snapping each vertex across any horizontal or vertical edge it
			/// belongs to, so straight strokes render crisp instead of smeared over two pixel rows.</summary>
			private PointF[] SnapStrokes((float X, float Y)[] points, bool closed)
			{
				var result = ToPixels(points);
				var n = points.Length;
				for (int i = 0; i < n; i++)
				{
					var vertical = false;
					var horizontal = false;
					foreach (var j in new[] { i - 1, i + 1 })
					{
						var k = closed ? (j + n) % n : j;
						if (k < 0 || k >= n || k == i) continue;
						vertical |= points[k].X == points[i].X;
						horizontal |= points[k].Y == points[i].Y;
					}
					if (vertical) result[i].X = SnapStroke(points[i].X);
					if (horizontal) result[i].Y = SnapStroke(points[i].Y);
				}
				return result;
			}

			private PointF[] ToPixels((float X, float Y)[] points)
			{
				var result = new PointF[points.Length];
				for (int i = 0; i < points.Length; i++) result[i] = P(points[i].X, points[i].Y);
				return result;
			}

			private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
			{
				var path = new GraphicsPath();
				r = MathF.Min(r, MathF.Min(w, h) / 2f);
				if (r <= 0.01f)
				{
					path.AddRectangle(new RectangleF(x, y, w, h));
					return path;
				}
				var d = 2 * r;
				path.AddArc(x, y, d, d, 180, 90);
				path.AddArc(x + w - d, y, d, d, 270, 90);
				path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
				path.AddArc(x, y + h - d, d, d, 90, 90);
				path.CloseFigure();
				return path;
			}

			/// <summary>Closed polygon whose corners are replaced by curves reaching <paramref name="r"/> along each edge.</summary>
			private static GraphicsPath RoundedPolygon(PointF[] points, float r)
			{
				var path = new GraphicsPath();
				var n = points.Length;
				for (int i = 0; i < n; i++)
				{
					var prev = points[(i - 1 + n) % n];
					var cur = points[i];
					var next = points[(i + 1) % n];
					var toPrev = Distance(cur, prev);
					var toNext = Distance(cur, next);
					var reach = MathF.Min(r, MathF.Min(toPrev, toNext) * 0.45f);
					var a = Lerp(cur, prev, reach / toPrev);
					var b = Lerp(cur, next, reach / toNext);
					// Quadratic curve a -> cur -> b expressed as a cubic Bezier.
					path.AddBezier(a, Lerp(a, cur, 2f / 3f), Lerp(b, cur, 2f / 3f), b);
				}
				path.CloseFigure();
				return path;
			}

			private static float Distance(PointF a, PointF b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

			private static PointF Lerp(PointF a, PointF b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

			public void Dispose()
			{
				_pen.Dispose();
				_brush.Dispose();
				G.Dispose();
			}
		}
	}
}
