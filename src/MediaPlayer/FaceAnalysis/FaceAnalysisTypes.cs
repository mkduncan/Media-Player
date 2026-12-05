using System;
using System.Drawing;

namespace MediaPlayer.FaceAnalysis
{
	public readonly struct FaceBox
	{
		public FaceBox(float x, float y, float width, float height, float score, PointF[]? keypoints = null)
		{
			X = x;
			Y = y;
			Width = width;
			Height = height;
			Score = score;
			Keypoints = keypoints == null || keypoints.Length == 0 ? Array.Empty<PointF>() : (PointF[])keypoints.Clone();
		}

		public float X { get; }
		public float Y { get; }
		public float Width { get; }
		public float Height { get; }
		public float Score { get; }
		public PointF[] Keypoints { get; }

		public RectangleF ToRectangleF() => new(X, Y, Width, Height);
	}

	public sealed class TrackedFace
	{
		public int Id { get; set; }
		public FaceBox Box { get; set; }
		public PointF[] Keypoints { get; set; } = Array.Empty<PointF>();
		public int MissedFrames { get; set; }
		public string AgeLabel { get; set; } = "—";
		public string GenderLabel { get; set; } = "—";
		public string EthnicityLabel { get; set; } = "—";
		internal RectangleF LastMotionRectangle { get; set; }
		internal DateTimeOffset StaticSinceUtc { get; set; }
		internal bool IsIgnoredAsStatic { get; set; }
		internal int LastAttributeFrame { get; set; } = -1;
	}

	public sealed class FaceAnalysisFrameResult
	{
		public TrackedFace[] Faces { get; init; } = [];
		public string SummaryLine { get; init; } = string.Empty;
	}

	/// <summary>Immutable snapshot of one face for the overlay. <see cref="NormalizedBox"/> is in 0..1 frame units.</summary>
	public readonly record struct FaceOverlayItem(int Id, RectangleF NormalizedBox, string Label);
}
