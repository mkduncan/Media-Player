using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Geometry mapping describing how an input image (or its active letterbox-cropped region) was resized
	/// and zero-padded onto a square SCRFD detector input canvas.
	/// </summary>
	public readonly record struct ScfrdLetterboxInfo(
		int InputSize,
		int SourceWidth,
		int SourceHeight,
		int ContentWidth,
		int ContentHeight,
		int ResizedWidth,
		int ResizedHeight,
		float ScaleX,
		float ScaleY,
		int OffsetX,
		int OffsetY)
	{
		/// <summary>Maps a bounding box in detector-canvas coordinates back to original source image coordinates.</summary>
		public RectangleF UnmapBox(RectangleF modelBox)
		{
			float invX = ScaleX > 1e-6f ? 1f / ScaleX : 1f;
			float invY = ScaleY > 1e-6f ? 1f / ScaleY : 1f;
			float x1 = modelBox.Left * invX + OffsetX;
			float y1 = modelBox.Top * invY + OffsetY;
			float x2 = modelBox.Right * invX + OffsetX;
			float y2 = modelBox.Bottom * invY + OffsetY;
			return RectangleF.FromLTRB(
				Math.Clamp(x1, 0f, SourceWidth),
				Math.Clamp(y1, 0f, SourceHeight),
				Math.Clamp(x2, 0f, SourceWidth),
				Math.Clamp(y2, 0f, SourceHeight));
		}

		/// <summary>Maps 5-point facial landmarks from detector-canvas coordinates back to source image coordinates.</summary>
		public PointF[] UnmapKeypoints(ReadOnlySpan<PointF> modelKeypoints)
		{
			if (modelKeypoints.Length == 0)
			{
				return Array.Empty<PointF>();
			}

			float invX = ScaleX > 1e-6f ? 1f / ScaleX : 1f;
			float invY = ScaleY > 1e-6f ? 1f / ScaleY : 1f;
			var result = new PointF[modelKeypoints.Length];
			for (int i = 0; i < modelKeypoints.Length; i++)
			{
				result[i] = new PointF(
					Math.Clamp(modelKeypoints[i].X * invX + OffsetX, 0f, SourceWidth),
					Math.Clamp(modelKeypoints[i].Y * invY + OffsetY, 0f, SourceHeight));
			}

			return result;
		}
	}

	/// <summary>
	/// Reference-matched preprocessing helpers for all local ONNX face models:
	/// <list type="bullet">
	///   <item>SCRFD (<c>det_10g.onnx</c>): square letterbox (default 640×640), top-left placement on a zero-filled
	///   canvas, RGB order, <c>(x - 127.5) / 128.0</c>, matching <c>insightface/model_zoo/retinaface.py</c>.</item>
	///   <item>ArcFace (<c>w600k_r50.onnx</c>): 112×112 RGB, <c>(x - 127.5) / 127.5</c>, matching
	///   <c>insightface/model_zoo/arcface_onnx.py</c>.</item>
	///   <item>GenderAge (<c>genderage.onnx</c>): 96×96 RGB, raw <c>[0, 255]</c> float32 (<c>mean=0, std=1</c>),
	///   matching <c>insightface/model_zoo/attribute.py</c>.</item>
	///   <item>FairFace (<c>fairface_ethnicity.onnx</c>): 224×224 RGB, ImageNet normalization
	///   <c>(x/255 - mean) / std</c> with <c>mean=[0.485, 0.456, 0.406]</c>, <c>std=[0.229, 0.224, 0.225]</c>,
	///   matching <c>yakhyo/fairface-onnx</c>.</item>
	/// </list>
	/// </summary>
	public static class FacePreprocessor
	{
		public const int ScfrdDefaultInputSize = 640;
		public const float ScfrdMean = 127.5f;
		public const float ScfrdStd = 128.0f;

		public const int ArcFaceInputSize = 112;
		public const float ArcFaceMean = 127.5f;
		public const float ArcFaceStd = 127.5f;

		// OpenCV SFace (face_recognition_sface_2021dec.onnx) bakes (x - 127.5) / 127.5 inside the ONNX graph
		// and takes 112×112 RGB float32 in [0, 255] (matching OpenCV FaceRecognizerSFImpl::feature swapRB=true).
		public const int SFaceInputSize = 112;
		public const float SFaceMean = 0.0f;
		public const float SFaceStd = 1.0f;

		public const int GenderAgeInputSize = 96;
		public const float GenderAgeMean = 0.0f;
		public const float GenderAgeStd = 1.0f;

		public const int FairFaceInputSize = 224;
		public static readonly float[] FairFaceMean = { 0.485f, 0.456f, 0.406f };
		public static readonly float[] FairFaceStd = { 0.229f, 0.224f, 0.225f };

		/// <summary>
		/// Computes the aspect-preserving SCRFD letterbox transform onto a square canvas without upscaling
		/// inputs that already fit inside <paramref name="targetSize"/> (avoiding oversized faces exceeding
		/// stride-32 anchors on tight crops).
		/// </summary>
		public static ScfrdLetterboxInfo ComputeScfrdLetterbox(
			int sourceWidth,
			int sourceHeight,
			int targetSize = ScfrdDefaultInputSize,
			Rectangle? contentRect = null)
		{
			if (sourceWidth <= 0) throw new ArgumentOutOfRangeException(nameof(sourceWidth));
			if (sourceHeight <= 0) throw new ArgumentOutOfRangeException(nameof(sourceHeight));
			if (targetSize < 32 || targetSize % 32 != 0)
			{
				throw new ArgumentOutOfRangeException(nameof(targetSize), "SCRFD input size must be a positive multiple of 32.");
			}

			var rect = contentRect ?? new Rectangle(0, 0, sourceWidth, sourceHeight);
			int cx = Math.Clamp(rect.X, 0, sourceWidth - 1);
			int cy = Math.Clamp(rect.Y, 0, sourceHeight - 1);
			int cw = Math.Clamp(rect.Width, 1, sourceWidth - cx);
			int ch = Math.Clamp(rect.Height, 1, sourceHeight - cy);

			int newW;
			int newH;
			if (cw <= targetSize && ch <= targetSize)
			{
				newW = cw;
				newH = ch;
			}
			else
			{
				float imRatio = (float)ch / cw;
				if (imRatio > 1.0f)
				{
					newH = targetSize;
					newW = Math.Clamp((int)MathF.Round(newH / imRatio), 1, targetSize);
				}
				else
				{
					newW = targetSize;
					newH = Math.Clamp((int)MathF.Round(newW * imRatio), 1, targetSize);
				}
			}

			float scaleX = (float)newW / cw;
			float scaleY = (float)newH / ch;

			return new ScfrdLetterboxInfo(
				InputSize: targetSize,
				SourceWidth: sourceWidth,
				SourceHeight: sourceHeight,
				ContentWidth: cw,
				ContentHeight: ch,
				ResizedWidth: newW,
				ResizedHeight: newH,
				ScaleX: scaleX,
				ScaleY: scaleY,
				OffsetX: cx,
				OffsetY: cy);
		}

		/// <summary>
		/// Detects uniform near-black horizontal letterbox or vertical pillarbox bars around a video frame so
		/// face detection does not waste canvas resolution on matte bars. Returns the full frame rectangle when
		/// no clear letterbox/pillarbox bars are present or when cropping would remove more than 60% of an axis.
		/// </summary>
		public static Rectangle DetectLetterboxContentRect(Bitmap bitmap)
		{
			ArgumentNullException.ThrowIfNull(bitmap);
			int w = bitmap.Width;
			int h = bitmap.Height;
			var full = new Rectangle(0, 0, w, h);
			if (w < 64 || h < 64)
			{
				return full;
			}

			Bitmap? owned = null;
			Bitmap src = bitmap;
			if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
			{
				owned = ConvertTo32bppArgb(bitmap);
				src = owned;
			}

			try
			{
				var data = src.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
				try
				{
					unsafe
					{
						byte* basePtr = (byte*)data.Scan0;
						int stride = data.Stride;
						const byte darkThreshold = 16;

						int maxTopBottom = (int)(h * 0.30);
						int maxLeftRight = (int)(w * 0.30);
						int sampleStepX = Math.Max(1, w / 96);
						int sampleStepY = Math.Max(1, h / 96);

						int top = 0;
						while (top < maxTopBottom && IsBlackRow(basePtr, stride, w, top, sampleStepX, darkThreshold))
						{
							top++;
						}

						int bottom = h - 1;
						while (h - 1 - bottom < maxTopBottom && bottom > top && IsBlackRow(basePtr, stride, w, bottom, sampleStepX, darkThreshold))
						{
							bottom--;
						}

						int left = 0;
						while (left < maxLeftRight && IsBlackColumn(basePtr, stride, h, left, sampleStepY, darkThreshold))
						{
							left++;
						}

						int right = w - 1;
						while (w - 1 - right < maxLeftRight && right > left && IsBlackColumn(basePtr, stride, h, right, sampleStepY, darkThreshold))
						{
							right--;
						}

						int minBarY = Math.Max(8, (int)(h * 0.04));
						int minBarX = Math.Max(8, (int)(w * 0.04));

						// Require paired or substantial bars; ignore tiny 1-2px encoding borders.
						bool hasVerticalBars = top >= minBarY && (h - 1 - bottom) >= minBarY;
						bool hasHorizontalBars = left >= minBarX && (w - 1 - right) >= minBarX;

						int cropY = hasVerticalBars ? top : 0;
						int cropH = hasVerticalBars ? (bottom - top + 1) : h;
						int cropX = hasHorizontalBars ? left : 0;
						int cropW = hasHorizontalBars ? (right - left + 1) : w;

						if (cropW < w * 0.40 || cropH < h * 0.40)
						{
							return full;
						}

						return new Rectangle(cropX, cropY, cropW, cropH);
					}
				}
				finally
				{
					src.UnlockBits(data);
				}
			}
			finally
			{
				owned?.Dispose();
			}
		}

		/// <summary>
		/// Builds the exact SCRFD <c>[1, 3, targetSize, targetSize]</c> RGB NCHW float32 tensor with top-left
		/// aspect-preserving placement on a zero-filled canvas and <c>(px - 127.5) / 128.0</c> normalization.
		/// </summary>
		public static DenseTensor<float> BuildScfrdTensor(
			Bitmap source,
			int targetSize,
			out ScfrdLetterboxInfo info,
			bool stripLetterbox = true)
		{
			ArgumentNullException.ThrowIfNull(source);
			Rectangle? contentRect = stripLetterbox ? DetectLetterboxContentRect(source) : null;
			return BuildScfrdTensorForRegion(source, contentRect ?? new Rectangle(0, 0, source.Width, source.Height), targetSize, out info);
		}

		/// <summary>
		/// Builds a SCRFD <c>[1, 3, targetSize, targetSize]</c> tensor for a specific source sub-region (used
		/// both for full-frame letterbox-stripped inference and tiled small-face passes).
		/// </summary>
		public static DenseTensor<float> BuildScfrdTensorForRegion(
			Bitmap source,
			Rectangle sourceRegion,
			int targetSize,
			out ScfrdLetterboxInfo info)
		{
			ArgumentNullException.ThrowIfNull(source);
			info = ComputeScfrdLetterbox(source.Width, source.Height, targetSize, sourceRegion);

			using var canvas = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(canvas))
			{
				g.Clear(Color.Black);
				g.CompositingMode = CompositingMode.SourceCopy;
				g.InterpolationMode = InterpolationMode.HighQualityBilinear;
				g.PixelOffsetMode = PixelOffsetMode.Half;

				using var wrap = new ImageAttributes();
				wrap.SetWrapMode(WrapMode.TileFlipXY);
				g.DrawImage(
					source,
					new Rectangle(0, 0, info.ResizedWidth, info.ResizedHeight),
					info.OffsetX,
					info.OffsetY,
					info.ContentWidth,
					info.ContentHeight,
					GraphicsUnit.Pixel,
					wrap);
			}

			return BuildRgbNormalizedTensor(canvas, ScfrdMean, ScfrdStd);
		}

		/// <summary>
		/// Builds a YuNet (<c>face_detection_yunet_2023mar.onnx</c>) <c>[1, 3, targetSize, targetSize]</c>
		/// raw BGR float32 <c>[0, 255]</c> NCHW tensor matching OpenCV <c>FaceDetectorYN</c>.
		/// </summary>
		public static DenseTensor<float> BuildYuNetTensorForRegion(
			Bitmap source,
			Rectangle sourceRegion,
			int targetSize,
			out ScfrdLetterboxInfo info)
		{
			ArgumentNullException.ThrowIfNull(source);
			info = ComputeScfrdLetterbox(source.Width, source.Height, targetSize, sourceRegion);

			using var canvas = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(canvas))
			{
				g.Clear(Color.Black);
				g.CompositingMode = CompositingMode.SourceCopy;
				g.InterpolationMode = InterpolationMode.HighQualityBilinear;
				g.PixelOffsetMode = PixelOffsetMode.Half;

				using var wrap = new ImageAttributes();
				wrap.SetWrapMode(WrapMode.TileFlipXY);
				g.DrawImage(
					source,
					new Rectangle(0, 0, info.ResizedWidth, info.ResizedHeight),
					info.OffsetX,
					info.OffsetY,
					info.ContentWidth,
					info.ContentHeight,
					GraphicsUnit.Pixel,
					wrap);
			}

			var tensor = new DenseTensor<float>(new[] { 1, 3, targetSize, targetSize });
			var data = canvas.LockBits(new Rectangle(0, 0, targetSize, targetSize), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
			try
			{
				unsafe
				{
					byte* basePtr = (byte*)data.Scan0;
					int stride = data.Stride;
					for (int y = 0; y < targetSize; y++)
					{
						byte* row = basePtr + y * stride;
						for (int x = 0; x < targetSize; x++)
						{
							byte* px = row + x * 4;
							tensor[0, 0, y, x] = px[0]; // B
							tensor[0, 1, y, x] = px[1]; // G
							tensor[0, 2, y, x] = px[2]; // R
						}
					}
				}
			}
			finally
			{
				canvas.UnlockBits(data);
			}

			return tensor;
		}

		/// <summary>
		/// Builds a <c>[1, 3, H, W]</c> RGB NCHW float32 tensor normalized as <c>(px - mean) / std</c>.
		/// </summary>
		public static DenseTensor<float> BuildRgbNormalizedTensor(Bitmap bitmap, float mean, float std)
		{
			ArgumentNullException.ThrowIfNull(bitmap);
			return BuildRgbNormalizedBatchTensor(new[] { bitmap }, bitmap.Width, bitmap.Height, mean, std);
		}

		/// <summary>
		/// Builds a batched <c>[N, 3, height, width]</c> RGB NCHW float32 tensor normalized as <c>(px - mean) / std</c>.
		/// </summary>
		public static DenseTensor<float> BuildRgbNormalizedBatchTensor(
			IReadOnlyList<Bitmap> bitmaps,
			int width,
			int height,
			float mean,
			float std)
		{
			ArgumentNullException.ThrowIfNull(bitmaps);
			int count = bitmaps.Count;
			var tensor = new DenseTensor<float>(new[] { count, 3, height, width });
			float invStd = 1.0f / std;

			for (int n = 0; n < count; n++)
			{
				Bitmap? owned = null;
				Bitmap src = bitmaps[n];
				if (src.PixelFormat != PixelFormat.Format32bppArgb || src.Width != width || src.Height != height)
				{
					owned = ResizeTo32bppArgb(src, width, height);
					src = owned;
				}

				try
				{
					var rect = new Rectangle(0, 0, width, height);
					var data = src.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
					try
					{
						unsafe
						{
							byte* basePtr = (byte*)data.Scan0;
							int stride = data.Stride;
							for (int y = 0; y < height; y++)
							{
								byte* row = basePtr + y * stride;
								for (int x = 0; x < width; x++)
								{
									byte* px = row + x * 4;
									float b = px[0];
									float g = px[1];
									float r = px[2];
									tensor[n, 0, y, x] = (r - mean) * invStd;
									tensor[n, 1, y, x] = (g - mean) * invStd;
									tensor[n, 2, y, x] = (b - mean) * invStd;
								}
							}
						}
					}
					finally
					{
						src.UnlockBits(data);
					}
				}
				finally
				{
					owned?.Dispose();
				}
			}

			return tensor;
		}

		/// <summary>
		/// Builds the exact ArcFace (<c>w600k_r50.onnx</c>) <c>[1, 3, 112, 112]</c> RGB tensor.
		/// </summary>
		public static DenseTensor<float> BuildArcFaceTensor(Bitmap aligned112) =>
			BuildRgbNormalizedBatchTensor(new[] { aligned112 }, ArcFaceInputSize, ArcFaceInputSize, ArcFaceMean, ArcFaceStd);

		/// <summary>
		/// Builds a batched ArcFace <c>[N, 3, 112, 112]</c> RGB tensor.
		/// </summary>
		public static DenseTensor<float> BuildArcFaceBatchTensor(IReadOnlyList<Bitmap> aligned112s) =>
			BuildRgbNormalizedBatchTensor(aligned112s, ArcFaceInputSize, ArcFaceInputSize, ArcFaceMean, ArcFaceStd);

		/// <summary>
		/// Builds the exact OpenCV SFace (<c>face_recognition_sface_2021dec.onnx</c>) <c>[1, 3, 112, 112]</c>
		/// RGB float32 tensor in <c>[0, 255]</c> (matching <c>FaceRecognizerSFImpl::feature</c>).
		/// </summary>
		public static DenseTensor<float> BuildSFaceTensor(Bitmap aligned112) =>
			BuildRgbNormalizedBatchTensor(new[] { aligned112 }, SFaceInputSize, SFaceInputSize, SFaceMean, SFaceStd);

		/// <summary>
		/// Builds a batched OpenCV SFace <c>[N, 3, 112, 112]</c> RGB float32 tensor in <c>[0, 255]</c>.
		/// </summary>
		public static DenseTensor<float> BuildSFaceBatchTensor(IReadOnlyList<Bitmap> aligned112s) =>
			BuildRgbNormalizedBatchTensor(aligned112s, SFaceInputSize, SFaceInputSize, SFaceMean, SFaceStd);

		/// <summary>
		/// Builds the exact InsightFace <c>genderage.onnx</c> <c>[1, 3, 96, 96]</c> RGB float32 tensor in <c>[0, 255]</c>.
		/// </summary>
		public static DenseTensor<float> BuildGenderAgeTensor(Bitmap crop96) =>
			BuildRgbNormalizedBatchTensor(new[] { crop96 }, GenderAgeInputSize, GenderAgeInputSize, GenderAgeMean, GenderAgeStd);

		/// <summary>
		/// Builds the exact FairFace <c>[1, 3, 224, 224]</c> ImageNet-normalized RGB float32 tensor.
		/// </summary>
		public static DenseTensor<float> BuildFairFaceTensor(Bitmap aligned224) =>
			BuildFairFaceBatchTensor(new[] { aligned224 });

		/// <summary>
		/// Builds a batched FairFace <c>[N, 3, 224, 224]</c> ImageNet-normalized RGB float32 tensor.
		/// </summary>
		public static DenseTensor<float> BuildFairFaceBatchTensor(IReadOnlyList<Bitmap> aligned224s)
		{
			ArgumentNullException.ThrowIfNull(aligned224s);
			int count = aligned224s.Count;
			var tensor = new DenseTensor<float>(new[] { count, 3, FairFaceInputSize, FairFaceInputSize });

			float meanR = FairFaceMean[0], meanG = FairFaceMean[1], meanB = FairFaceMean[2];
			float invStdR = 1.0f / FairFaceStd[0];
			float invStdG = 1.0f / FairFaceStd[1];
			float invStdB = 1.0f / FairFaceStd[2];
			const float inv255 = 1.0f / 255.0f;

			for (int n = 0; n < count; n++)
			{
				Bitmap? owned = null;
				Bitmap src = aligned224s[n];
				if (src.PixelFormat != PixelFormat.Format32bppArgb ||
					src.Width != FairFaceInputSize ||
					src.Height != FairFaceInputSize)
				{
					owned = ResizeTo32bppArgb(src, FairFaceInputSize, FairFaceInputSize);
					src = owned;
				}

				try
				{
					var rect = new Rectangle(0, 0, FairFaceInputSize, FairFaceInputSize);
					var data = src.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
					try
					{
						unsafe
						{
							byte* basePtr = (byte*)data.Scan0;
							int stride = data.Stride;
							for (int y = 0; y < FairFaceInputSize; y++)
							{
								byte* row = basePtr + y * stride;
								for (int x = 0; x < FairFaceInputSize; x++)
								{
									byte* px = row + x * 4;
									float b = px[0] * inv255;
									float g = px[1] * inv255;
									float r = px[2] * inv255;
									tensor[n, 0, y, x] = (r - meanR) * invStdR;
									tensor[n, 1, y, x] = (g - meanG) * invStdG;
									tensor[n, 2, y, x] = (b - meanB) * invStdB;
								}
							}
						}
					}
					finally
					{
						src.UnlockBits(data);
					}
				}
				finally
				{
					owned?.Dispose();
				}
			}

			return tensor;
		}

		/// <summary>Computes a numerically stable softmax over <paramref name="logits"/> with optional temperature scaling.</summary>
		public static float[] Softmax(ReadOnlySpan<float> logits, float temperature = 1.0f)
		{
			if (logits.Length == 0)
			{
				return Array.Empty<float>();
			}

			float invTemp = temperature > 1e-6f ? 1.0f / temperature : 1.0f;
			float maxVal = float.NegativeInfinity;
			for (int i = 0; i < logits.Length; i++)
			{
				float scaled = logits[i] * invTemp;
				if (scaled > maxVal) maxVal = scaled;
			}

			var probs = new float[logits.Length];
			double sum = 0.0;
			for (int i = 0; i < logits.Length; i++)
			{
				double e = Math.Exp((logits[i] * invTemp) - maxVal);
				probs[i] = (float)e;
				sum += e;
			}

			if (sum > 0.0)
			{
				float invSum = (float)(1.0 / sum);
				for (int i = 0; i < probs.Length; i++)
				{
					probs[i] *= invSum;
				}
			}

			return probs;
		}

		internal static Bitmap ConvertTo32bppArgb(Bitmap source)
		{
			var converted = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
			using var g = Graphics.FromImage(converted);
			g.CompositingMode = CompositingMode.SourceCopy;
			g.DrawImage(source, 0, 0, source.Width, source.Height);
			return converted;
		}

		internal static Bitmap ResizeTo32bppArgb(Bitmap source, int width, int height)
		{
			var resized = new Bitmap(width, height, PixelFormat.Format32bppArgb);
			using var g = Graphics.FromImage(resized);
			g.CompositingMode = CompositingMode.SourceCopy;
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.PixelOffsetMode = PixelOffsetMode.Half;
			using var wrap = new ImageAttributes();
			wrap.SetWrapMode(WrapMode.TileFlipXY);
			g.DrawImage(
				source,
				new Rectangle(0, 0, width, height),
				0,
				0,
				source.Width,
				source.Height,
				GraphicsUnit.Pixel,
				wrap);
			return resized;
		}

		private static unsafe bool IsBlackRow(byte* basePtr, int stride, int width, int y, int stepX, byte threshold)
		{
			byte* row = basePtr + y * stride;
			int sampled = 0;
			int dark = 0;
			for (int x = 0; x < width; x += stepX)
			{
				byte* px = row + x * 4;
				sampled++;
				if (px[0] <= threshold && px[1] <= threshold && px[2] <= threshold)
				{
					dark++;
				}
			}

			return sampled > 0 && (dark * 100 >= sampled * 98);
		}

		private static unsafe bool IsBlackColumn(byte* basePtr, int stride, int height, int x, int stepY, byte threshold)
		{
			int sampled = 0;
			int dark = 0;
			for (int y = 0; y < height; y += stepY)
			{
				byte* px = basePtr + y * stride + x * 4;
				sampled++;
				if (px[0] <= threshold && px[1] <= threshold && px[2] <= threshold)
				{
					dark++;
				}
			}

			return sampled > 0 && (dark * 100 >= sampled * 98);
		}
	}
}
