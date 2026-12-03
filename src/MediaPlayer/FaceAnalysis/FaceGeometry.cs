using System;
using System.Collections.Generic;
using System.Drawing;

namespace MediaPlayer.FaceAnalysis
{
	public static class FaceGeometry
	{
		public static float IoU(RectangleF a, RectangleF b)
		{
			var interLeft = Math.Max(a.Left, b.Left);
			var interTop = Math.Max(a.Top, b.Top);
			var interRight = Math.Min(a.Right, b.Right);
			var interBottom = Math.Min(a.Bottom, b.Bottom);
			if (interRight <= interLeft || interBottom <= interTop)
			{
				return 0f;
			}

			var interArea = (interRight - interLeft) * (interBottom - interTop);
			var union = a.Width * a.Height + b.Width * b.Height - interArea;
			return union <= 0f ? 0f : interArea / union;
		}

		/// <summary>
		/// Greedy non-max suppression: keeps highest-score boxes first and drops later boxes whose IoU with any kept box exceeds <paramref name="nmsThreshold"/>.
		/// </summary>
		public static List<int> NonMaxSuppressionIndices(
			IReadOnlyList<RectangleF> boxes,
			IReadOnlyList<float> scores,
			float scoreThreshold,
			float nmsThreshold,
			int topK)
		{
			var order = new List<int>(boxes.Count);
			for (int i = 0; i < scores.Count; i++)
			{
				if (scores[i] >= scoreThreshold)
				{
					order.Add(i);
				}
			}

			order.Sort((ia, ib) => scores[ib].CompareTo(scores[ia]));

			var keep = new List<int>();
			foreach (var idx in order)
			{
				var rect = boxes[idx];
				bool suppressed = false;
				for (int k = 0; k < keep.Count; k++)
				{
					if (IoU(rect, boxes[keep[k]]) > nmsThreshold)
					{
						suppressed = true;
						break;
					}
				}

				if (!suppressed)
				{
					keep.Add(idx);
					if (topK > 0 && keep.Count >= topK)
					{
						break;
					}
				}
			}

			return keep;
		}
	}
}
