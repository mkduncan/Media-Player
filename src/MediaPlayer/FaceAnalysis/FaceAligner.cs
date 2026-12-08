using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// 2D orientation-preserving similarity transform (<c>x' = A*x - B*y + Tx</c>, <c>y' = B*x + A*y + Ty</c>).
	/// </summary>
	public readonly record struct SimilarityTransform2D(float A, float B, float Tx, float Ty)
	{
		public PointF Apply(PointF point) => new(
			A * point.X - B * point.Y + Tx,
			B * point.X + A * point.Y + Ty);

		public Matrix ToDrawingMatrix() => new(A, B, -B, A, Tx, Ty);
	}

	/// <summary>Selects the canonical 5-point reference geometry used for FairFace 224×224 chips.</summary>
	public enum FairFaceAlignmentTemplate
	{
		/// <summary>Scaled ArcFace 112×112 reference coordinates mapped to 224×224.</summary>
		ArcFaceScaled = 0,

		/// <summary>Empirically fitted YuNet 5-point median geometry on FairFace <c>padding=0.25</c> calibration chips.</summary>
		FairFaceFitted025 = 1
	}

	/// <summary>
	/// Aligns detected faces to canonical reference geometries for ArcFace (112×112), FairFace (224×224),
	/// and InsightFace GenderAge (96×96) using 5-point landmarks, with centered square-crop fallbacks
	/// when landmarks are missing or degenerate.
	/// </summary>
	public static class FaceAligner
	{
		public const int AlignedSize = 112;
		public const int FairFaceAlignedSize = 224;
		public const int GenderAgeAlignedSize = 96;

		/// <summary>
		/// Default 5-point landmark template, zoom, and offsets for FairFace 224×224 alignment.
		/// Retained at <see cref="FairFaceAlignmentTemplate.ArcFaceScaled"/> (<c>zoom=1.15</c>) after a
		/// clean-tree held-out head-to-head on pinned FairFace <c>test_125</c> (<c>n=699</c>) showed all
		/// differences vs <see cref="FairFaceAlignmentTemplate.FairFaceFitted025"/> (<c>zoom=1.00</c>)
		/// inside overlapping 95% confidence intervals (ADR-002).
		/// </summary>
		public const FairFaceAlignmentTemplate DefaultFairFaceTemplate = FairFaceAlignmentTemplate.ArcFaceScaled;
		public const float DefaultFairFaceZoom = 1.15f;
		public const float DefaultFairFaceOffsetX = 0.0f;
		public const float DefaultFairFaceOffsetY = 0.0f;
		public const float DefaultFairFaceVerticalStretch = 1.0f;

		/// <summary>
		/// Standard InsightFace/ArcFace 112x112 reference coordinates:
		/// left eye, right eye, nose tip, left mouth corner, right mouth corner.
		/// </summary>
		public static readonly PointF[] ArcFaceReference112 =
		{
			new(38.2946f, 51.6963f),
			new(73.5318f, 51.5014f),
			new(56.0252f, 71.7366f),
			new(41.5493f, 92.3655f),
			new(70.7299f, 92.2041f)
		};

		/// <summary>
		/// Empirically fitted FairFace <c>padding=0.25</c> 224×224 canonical 5-point reference landmarks
		/// (symmetrized median YuNet 5-point landmarks fitted strictly on 348 disjoint FairFace
		/// <c>calibration_025</c> chips: left eye, right eye, nose tip, left mouth corner, right mouth corner).
		/// </summary>
		public static readonly PointF[] FairFaceDlib025Reference224 =
		{
			new(71.56f, 67.89f),
			new(152.44f, 67.89f),
			new(112.00f, 115.03f),
			new(78.18f, 150.19f),
			new(145.82f, 150.19f)
		};

		/// <summary>
		/// Canonical 224×224 5-point reference landmarks for FairFace attribute classification.
		/// </summary>
		public static readonly PointF[] FairFaceReference224 = BuildFairFaceReference224(
			DefaultFairFaceZoom,
			DefaultFairFaceOffsetY,
			DefaultFairFaceOffsetX,
			DefaultFairFaceVerticalStretch,
			DefaultFairFaceTemplate);

		/// <summary>
		/// Builds scaled 224×224 5-point reference landmarks around canvas center (112, 112) from either
		/// <see cref="ArcFaceReference112"/> or <see cref="FairFaceDlib025Reference224"/>.
		/// </summary>
		public static PointF[] BuildFairFaceReference224(
			float zoom = DefaultFairFaceZoom,
			float offsetY = DefaultFairFaceOffsetY,
			float offsetX = DefaultFairFaceOffsetX,
			float verticalStretch = DefaultFairFaceVerticalStretch,
			FairFaceAlignmentTemplate template = DefaultFairFaceTemplate)
		{
			const float half = FairFaceAlignedSize * 0.5f;
			const float baseScale = FairFaceAlignedSize / (float)AlignedSize;
			var points = new PointF[ArcFaceReference112.Length];
			for (int i = 0; i < points.Length; i++)
			{
				float baseX = template == FairFaceAlignmentTemplate.FairFaceFitted025
					? FairFaceDlib025Reference224[i].X
					: ArcFaceReference112[i].X * baseScale;
				float baseY = template == FairFaceAlignmentTemplate.FairFaceFitted025
					? FairFaceDlib025Reference224[i].Y
					: ArcFaceReference112[i].Y * baseScale;
				float x = half + (baseX - half) * zoom + offsetX;
				float y = half + (baseY - half) * zoom * verticalStretch + offsetY;
				points[i] = new PointF(x, y);
			}

			return points;
		}

		/// <summary>
		/// Computes the least-squares 2D similarity transform mapping <paramref name="source"/> points to
		/// <paramref name="destination"/> points. Returns false if the point sets are mismatched or collinearly collapsed.
		/// </summary>
		public static bool TryEstimateSimilarityTransform(
			ReadOnlySpan<PointF> source,
			ReadOnlySpan<PointF> destination,
			out SimilarityTransform2D transform)
		{
			transform = default;
			if (source.Length < 2 || source.Length != destination.Length)
			{
				return false;
			}

			int n = source.Length;
			double srcMeanX = 0;
			double srcMeanY = 0;
			double dstMeanX = 0;
			double dstMeanY = 0;
			for (int i = 0; i < n; i++)
			{
				if (!float.IsFinite(source[i].X) || !float.IsFinite(source[i].Y) ||
					!float.IsFinite(destination[i].X) || !float.IsFinite(destination[i].Y))
				{
					return false;
				}
				srcMeanX += source[i].X;
				srcMeanY += source[i].Y;
				dstMeanX += destination[i].X;
				dstMeanY += destination[i].Y;
			}

			srcMeanX /= n;
			srcMeanY /= n;
			dstMeanX /= n;
			dstMeanY /= n;

			double denom = 0;
			double numA = 0;
			double numB = 0;
			for (int i = 0; i < n; i++)
			{
				double dx = source[i].X - srcMeanX;
				double dy = source[i].Y - srcMeanY;
				double ux = destination[i].X - dstMeanX;
				double uy = destination[i].Y - dstMeanY;
				denom += dx * dx + dy * dy;
				numA += dx * ux + dy * uy;
				numB += dx * uy - dy * ux;
			}

			if (denom < 1e-6)
			{
				return false;
			}

			double a = numA / denom;
			double b = numB / denom;
			if (a * a + b * b < 1e-6)
			{
				return false;
			}

			double tx = dstMeanX - (a * srcMeanX - b * srcMeanY);
			double ty = dstMeanY - (b * srcMeanX + a * srcMeanY);
			transform = new SimilarityTransform2D((float)a, (float)b, (float)tx, (float)ty);
			return true;
		}

		/// <summary>
		/// Produces a 112x112 32bpp aligned face crop suitable for ArcFace (<c>w600k_r50.onnx</c>) inference.
		/// </summary>
		public static Bitmap AlignFace112(Bitmap source, FaceBox face) =>
			AlignToReference(source, face, AlignedSize, ArcFaceReference112, fallbackExpandFactor: 1.15f);

		/// <summary>
		/// Produces a 224x224 32bpp similarity-aligned face crop matching FairFace's dlib-aligned 0.25-margin training framing.
		/// </summary>
		public static Bitmap AlignForFairFace224(
			Bitmap source,
			FaceBox face,
			float zoom = DefaultFairFaceZoom,
			float offsetY = DefaultFairFaceOffsetY,
			float offsetX = DefaultFairFaceOffsetX,
			float verticalStretch = DefaultFairFaceVerticalStretch,
			FairFaceAlignmentTemplate template = FairFaceAlignmentTemplate.ArcFaceScaled)
		{
			var reference = template == FairFaceAlignmentTemplate.ArcFaceScaled
				&& MathF.Abs(zoom - DefaultFairFaceZoom) < 1e-5f
				&& MathF.Abs(offsetY - DefaultFairFaceOffsetY) < 1e-5f
				&& MathF.Abs(offsetX - DefaultFairFaceOffsetX) < 1e-5f
				&& MathF.Abs(verticalStretch - DefaultFairFaceVerticalStretch) < 1e-5f
				? FairFaceReference224
				: BuildFairFaceReference224(zoom, offsetY, offsetX, verticalStretch, template);
			return AlignToReference(source, face, FairFaceAlignedSize, reference, fallbackExpandFactor: 1.45f);
		}

		/// <summary>
		/// Computes the exact InsightFace <c>Attribute.get()</c> affine transform for <c>genderage.onnx</c>:
		/// centered on the face bounding box with <c>scale = 96 / (max(w, h) * 1.5)</c> and <c>rotate = 0</c>.
		/// </summary>
		public static bool TryComputeGenderAgeTransform(FaceBox box, out SimilarityTransform2D transform)
		{
			transform = default;
			if (box.Width < 4f || box.Height < 4f)
			{
				return false;
			}

			float cx = box.X + box.Width * 0.5f;
			float cy = box.Y + box.Height * 0.5f;
			float scale = GenderAgeAlignedSize / (Math.Max(box.Width, box.Height) * 1.5f);
			float tx = GenderAgeAlignedSize * 0.5f - cx * scale;
			float ty = GenderAgeAlignedSize * 0.5f - cy * scale;
			transform = new SimilarityTransform2D(scale, 0f, tx, ty);
			return true;
		}

		/// <summary>
		/// Produces a 96x96 32bpp face crop matching InsightFace <c>attribute.py</c> (<c>genderage.onnx</c>).
		/// </summary>
		public static Bitmap? AlignForGenderAge96(Bitmap source, FaceBox face)
		{
			if (!TryComputeGenderAgeTransform(face, out var transform))
			{
				return null;
			}

			var cropped = new Bitmap(GenderAgeAlignedSize, GenderAgeAlignedSize, PixelFormat.Format32bppArgb);
			using var g = Graphics.FromImage(cropped);
			g.Clear(Color.Black);
			g.CompositingMode = CompositingMode.SourceCopy;
			g.InterpolationMode = InterpolationMode.HighQualityBilinear;
			g.PixelOffsetMode = PixelOffsetMode.Half;
			using var matrix = transform.ToDrawingMatrix();
			g.Transform = matrix;
			g.DrawImage(source, 0, 0, source.Width, source.Height);
			return cropped;
		}

		private static Bitmap AlignToReference(
			Bitmap source,
			FaceBox face,
			int outputSize,
			PointF[] referenceLandmarks,
			float fallbackExpandFactor)
		{
			var aligned = new Bitmap(outputSize, outputSize, PixelFormat.Format32bppArgb);
			using var g = Graphics.FromImage(aligned);
			g.Clear(Color.Black);
			g.CompositingMode = CompositingMode.SourceCopy;
			g.InterpolationMode = InterpolationMode.HighQualityBilinear;
			g.PixelOffsetMode = PixelOffsetMode.Half;

			if (face.Keypoints.Length == referenceLandmarks.Length &&
				TryEstimateSimilarityTransform(face.Keypoints, referenceLandmarks, out var transform))
			{
				using var matrix = transform.ToDrawingMatrix();
				g.Transform = matrix;
				g.DrawImage(source, 0, 0, source.Width, source.Height);
				return aligned;
			}

			// Fallback: centered square crop of the bounding box scaled to outputSize x outputSize.
			float side = Math.Max(4f, Math.Max(face.Width, face.Height) * fallbackExpandFactor);
			float cx = face.X + face.Width * 0.5f;
			float cy = face.Y + face.Height * 0.5f;
			var srcRect = new RectangleF(cx - side * 0.5f, cy - side * 0.5f, side, side);
			g.DrawImage(source, new RectangleF(0, 0, outputSize, outputSize), srcRect, GraphicsUnit.Pixel);
			return aligned;
		}

		/// <summary>
		/// Computes a compact L2-normalized 192-element spatial color descriptor from an aligned 112x112 crop.
		/// Used only as a deterministic fallback when the ArcFace ONNX recognition model is not loaded.
		/// </summary>
		public static float[] ComputeAppearanceDescriptor(Bitmap aligned112)
		{
			const int grid = 8;
			var descriptor = new float[grid * grid * 3];
			int w = aligned112.Width;
			int h = aligned112.Height;
			if (w <= 0 || h <= 0)
			{
				return descriptor;
			}

			var counts = new int[grid * grid];
			var rect = new Rectangle(0, 0, w, h);
			var data = aligned112.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
			try
			{
				unsafe
				{
					byte* basePtr = (byte*)data.Scan0;
					for (int y = 0; y < h; y++)
					{
						int gy = Math.Min(grid - 1, y * grid / h);
						for (int x = 0; x < w; x++)
						{
							int gx = Math.Min(grid - 1, x * grid / w);
							int cell = gy * grid + gx;
							byte* px = basePtr + y * data.Stride + x * 4;
							descriptor[cell * 3 + 0] += (px[2] - 127.5f) / 127.5f;
							descriptor[cell * 3 + 1] += (px[1] - 127.5f) / 127.5f;
							descriptor[cell * 3 + 2] += (px[0] - 127.5f) / 127.5f;
							counts[cell]++;
						}
					}
				}
			}
			finally
			{
				aligned112.UnlockBits(data);
			}

			for (int cell = 0; cell < counts.Length; cell++)
			{
				if (counts[cell] <= 0) continue;
				float inv = 1f / counts[cell];
				descriptor[cell * 3 + 0] *= inv;
				descriptor[cell * 3 + 1] *= inv;
				descriptor[cell * 3 + 2] *= inv;
			}

			return NormalizeL2(descriptor);
		}

		public static float[] NormalizeL2(float[] vector)
		{
			double sumSq = 0;
			for (int i = 0; i < vector.Length; i++)
			{
				double v = vector[i];
				sumSq += v * v;
			}

			if (sumSq <= 1e-12)
			{
				return vector;
			}

			float invNorm = (float)(1.0 / Math.Sqrt(sumSq));
			for (int i = 0; i < vector.Length; i++)
			{
				vector[i] *= invNorm;
			}

			return vector;
		}
	}
}
