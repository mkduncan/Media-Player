using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Lightweight visual signature of a video frame (downsampled 32×18 luma grid + 48-bin RGB color histogram)
	/// shared by adaptive frame selection and shot boundary detection.
	/// </summary>
	public sealed class FrameVisualSignature
	{
		public const int GridWidth = 32;
		public const int GridHeight = 18;
		public const int HistogramBinsPerChannel = 16;

		public FrameVisualSignature(float[] lumaGrid, float[] colorHistogram)
		{
			LumaGrid = lumaGrid;
			ColorHistogram = colorHistogram;
		}

		public float[] LumaGrid { get; }
		public float[] ColorHistogram { get; }

		public static FrameVisualSignature Compute(Bitmap bitmap)
		{
			ArgumentNullException.ThrowIfNull(bitmap);
			var luma = new float[GridWidth * GridHeight];
			var hist = new float[HistogramBinsPerChannel * 3];

			int w = bitmap.Width;
			int h = bitmap.Height;
			if (w <= 0 || h <= 0)
			{
				return new FrameVisualSignature(luma, hist);
			}

			Bitmap? owned = null;
			Bitmap src = bitmap;
			if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
			{
				owned = FacePreprocessor.ConvertTo32bppArgb(bitmap);
				src = owned;
			}

			try
			{
				var data = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
				try
				{
					unsafe
					{
						byte* basePtr = (byte*)data.Scan0;
						int stride = data.Stride;
						int total = GridWidth * GridHeight;
						float invTotal = 1.0f / total;

						for (int gy = 0; gy < GridHeight; gy++)
						{
							int sy = Math.Min(h - 1, (gy * h) / GridHeight);
							byte* row = basePtr + sy * stride;
							for (int gx = 0; gx < GridWidth; gx++)
							{
								int sx = Math.Min(w - 1, (gx * w) / GridWidth);
								byte* px = row + sx * 4;
								byte b = px[0];
								byte g = px[1];
								byte r = px[2];

								luma[gy * GridWidth + gx] = ((0.2126f * r) + (0.7152f * g) + (0.0722f * b)) / 255f;
								hist[r >> 4] += invTotal;
								hist[HistogramBinsPerChannel + (g >> 4)] += invTotal;
								hist[(HistogramBinsPerChannel * 2) + (b >> 4)] += invTotal;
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

			return new FrameVisualSignature(luma, hist);
		}

		/// <summary>Mean absolute luma difference in [0, 1] measuring pixel-level motion between two frames.</summary>
		public static float ComputeMotionDifference(FrameVisualSignature a, FrameVisualSignature b)
		{
			int len = Math.Min(a.LumaGrid.Length, b.LumaGrid.Length);
			if (len == 0) return 0f;
			double sum = 0.0;
			for (int i = 0; i < len; i++)
			{
				sum += MathF.Abs(a.LumaGrid[i] - b.LumaGrid[i]);
			}

			return (float)(sum / len);
		}

		/// <summary>L1 color-histogram distance normalized to [0, 1] (0 = identical palette, 1 = completely disjoint).</summary>
		public static float ComputeHistogramDistance(FrameVisualSignature a, FrameVisualSignature b)
		{
			int len = Math.Min(a.ColorHistogram.Length, b.ColorHistogram.Length);
			if (len == 0) return 0f;
			double l1 = 0.0;
			for (int i = 0; i < len; i++)
			{
				l1 += MathF.Abs(a.ColorHistogram[i] - b.ColorHistogram[i]);
			}

			// Each of the 3 RGB channels sums to 1.0, so max L1 across 3 channels is 6.0.
			return Math.Clamp((float)(l1 / 6.0), 0f, 1f);
		}
	}

	/// <summary>
	/// Selects a bounded set of frames adaptively from a candidate stream: samples densely around
	/// scene changes and high-motion segments, and thins static scenes to sparse periodic keyframes.
	/// </summary>
	public static class AdaptiveFrameSelector
	{
		public const float DefaultSceneChangeHistogramThreshold = 0.24f;
		public const float DefaultMotionThreshold = 0.08f;
		public const float DefaultStaticMotionThreshold = 0.025f;

		/// <summary>
		/// Returns sorted indices into <paramref name="signatures"/> (at most <paramref name="maxFrames"/>)
		/// prioritizing shot/scene boundaries and motion while thinning static intervals.
		/// </summary>
		public static IReadOnlyList<int> SelectIndices(
			IReadOnlyList<FrameVisualSignature> signatures,
			IReadOnlyList<long> timestampsMs,
			int maxFrames,
			long staticMinGapMs = 6000)
		{
			ArgumentNullException.ThrowIfNull(signatures);
			ArgumentNullException.ThrowIfNull(timestampsMs);
			if (signatures.Count == 0 || maxFrames <= 0)
			{
				return Array.Empty<int>();
			}

			int count = signatures.Count;
			if (count <= maxFrames)
			{
				// Still thin redundant consecutive static duplicates only if over budget; otherwise keep all.
				var all = new List<int>(count);
				for (int i = 0; i < count; i++) all.Add(i);
				return all;
			}

			// Compute frame-to-frame motion and scene-change salience.
			var scores = new float[count];
			var isSceneCut = new bool[count];
			scores[0] = 10.0f; // Always anchor start of clip.

			for (int i = 1; i < count; i++)
			{
				float histDist = FrameVisualSignature.ComputeHistogramDistance(signatures[i - 1], signatures[i]);
				float motion = FrameVisualSignature.ComputeMotionDifference(signatures[i - 1], signatures[i]);

				if (histDist >= DefaultSceneChangeHistogramThreshold || motion >= 0.20f)
				{
					isSceneCut[i] = true;
					scores[i] = 5.0f + histDist * 4.0f + motion * 2.0f;
					// Also boost the immediately following frame so transition blur doesn't hurt face clarity.
					if (i + 1 < count)
					{
						scores[i + 1] = MathF.Max(scores[i + 1], 2.5f);
					}
				}
				else if (motion >= DefaultMotionThreshold)
				{
					scores[i] = MathF.Max(scores[i], 1.2f + motion * 5.0f);
				}
				else if (motion <= DefaultStaticMotionThreshold)
				{
					scores[i] = MathF.Max(scores[i], 0.05f + motion);
				}
				else
				{
					scores[i] = MathF.Max(scores[i], 0.4f + motion * 3.0f);
				}
			}

			var selected = new SortedSet<int> { 0 };
			if (count > 1 && maxFrames >= 2)
			{
				// Always anchor the end of the candidate stream so long videos never lose tail coverage.
				selected.Add(count - 1);
			}

			// 1. Keep strong scene cuts (up to 55% of budget) so cuts get dense coverage while preserving
			//    dedicated uniform temporal coverage across the full duration.
			int cutBudget = Math.Max(selected.Count, (int)(maxFrames * 0.55));
			var cutCandidates = new List<(int Index, float Score)>();
			for (int i = 1; i < count - 1; i++)
			{
				if (isSceneCut[i])
				{
					cutCandidates.Add((i, scores[i]));
				}
			}
			cutCandidates.Sort((a, b) => b.Score.CompareTo(a.Score));
			foreach (var cut in cutCandidates)
			{
				if (selected.Count >= cutBudget) break;
				selected.Add(cut.Index);
			}

			// 2. Thin uniformly across the full timestamp span (never greedily from the start),
			//    guaranteeing coverage across every tenth of the clip including long static spans.
			long startTs = timestampsMs.Count > 0 ? timestampsMs[0] : 0;
			long endTs = timestampsMs.Count >= count ? timestampsMs[count - 1] : (count - 1) * 1000L;
			long totalSpanMs = Math.Max(1, endTs - startTs);
			int remainingForUniform = maxFrames - selected.Count;
			if (remainingForUniform > 0)
			{
				long effectiveMinGap = Math.Max(1, staticMinGapMs);
				int desiredUniformSlots = Math.Min(
					remainingForUniform,
					Math.Max(2, (int)Math.Min(remainingForUniform, Math.Ceiling(totalSpanMs / (double)effectiveMinGap))));

				for (int slot = 1; slot <= desiredUniformSlots && selected.Count < maxFrames; slot++)
				{
					double frac = slot / (double)(desiredUniformSlots + 1);
					long targetTs = startTs + (long)Math.Round(frac * totalSpanMs);
					int bestIdx = -1;
					long bestDist = long.MaxValue;
					float bestScore = -1f;

					for (int i = 1; i < count - 1; i++)
					{
						if (selected.Contains(i)) continue;
						long ts = i < timestampsMs.Count ? timestampsMs[i] : i * 1000L;
						long dist = Math.Abs(ts - targetTs);
						if (dist < bestDist || (dist == bestDist && scores[i] > bestScore))
						{
							bestDist = dist;
							bestScore = scores[i];
							bestIdx = i;
						}
					}

					if (bestIdx >= 0)
					{
						selected.Add(bestIdx);
					}
				}
			}

			// 3. Fill remaining budget with highest-salience motion / post-cut frames, avoiding near-identical static runs.
			if (selected.Count < maxFrames)
			{
				var remaining = new List<(int Index, float Score)>();
				for (int i = 1; i < count; i++)
				{
					if (!selected.Contains(i))
					{
						remaining.Add((i, scores[i]));
					}
				}
				remaining.Sort((a, b) =>
				{
					int cmp = b.Score.CompareTo(a.Score);
					return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
				});

				foreach (var cand in remaining)
				{
					if (selected.Count >= maxFrames) break;
					// Skip purely static redundant frames when a close neighbor is already kept.
					if (cand.Score < 0.15f && HasCloseVisualNeighbor(cand.Index, selected, signatures))
					{
						continue;
					}
					selected.Add(cand.Index);
				}

				// If budget is still open (entire video is static), space remaining slots evenly.
				if (selected.Count < maxFrames)
				{
					foreach (var cand in remaining)
					{
						if (selected.Count >= maxFrames) break;
						selected.Add(cand.Index);
					}
				}
			}

			return new List<int>(selected);
		}

		private static bool HasCloseVisualNeighbor(int index, SortedSet<int> selected, IReadOnlyList<FrameVisualSignature> signatures)
		{
			foreach (var s in selected)
			{
				if (Math.Abs(s - index) <= 2 &&
					FrameVisualSignature.ComputeMotionDifference(signatures[s], signatures[index]) <= DefaultStaticMotionThreshold)
				{
					return true;
				}
			}

			return false;
		}
	}
}
