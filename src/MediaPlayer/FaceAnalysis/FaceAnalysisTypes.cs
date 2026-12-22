using System;
using System.Collections.Generic;
using System.Drawing;
using MediaPlayer.Resources;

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
		internal const int MaxAttributeHistory = 8;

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
		private readonly Queue<FaceObservation> _attributeHistory = new();

		internal void AddAttributeObservation(FaceObservation observation)
		{
			_attributeHistory.Enqueue(observation);
			while (_attributeHistory.Count > MaxAttributeHistory)
			{
				_attributeHistory.Dequeue();
			}
		}

		internal IReadOnlyList<FaceObservation> GetAttributeHistorySnapshot() => _attributeHistory.ToArray();
	}

	public sealed class FaceAnalysisFrameResult
	{
		public TrackedFace[] Faces { get; init; } = [];
		public string SummaryLine { get; init; } = string.Empty;
	}

	/// <summary>Immutable snapshot of one face for the overlay. <see cref="NormalizedBox"/> is in 0..1 frame units.</summary>
	public readonly record struct FaceOverlayItem(int Id, RectangleF NormalizedBox, string Label);

	/// <summary>Raw output logits from all three heads of <c>fairface_ethnicity.onnx</c>.</summary>
	public sealed class FairFacePrediction
	{
		/// <summary>7-class race/ethnicity logits: White, Black, Latino/Hispanic, East Asian, Southeast Asian, Indian, Middle Eastern.</summary>
		public float[] RaceLogits { get; init; } = Array.Empty<float>();

		/// <summary>2-class gender logits normalized to canonical <c>[Female, Male]</c> order (swapped from FairFace's raw <c>[Male, Female]</c>).</summary>
		public float[] GenderLogits { get; init; } = Array.Empty<float>();

		/// <summary>9-bucket age logits: 0-2, 3-9, 10-19, 20-29, 30-39, 40-49, 50-59, 60-69, 70+.</summary>
		public float[] AgeLogits { get; init; } = Array.Empty<float>();
	}

	/// <summary>One face detected in a sampled video frame during an automated playlist face scan.</summary>
	public sealed class FaceObservation
	{
		public int FrameIndex { get; init; }
		public int ShotId { get; init; }
		public long TimestampMs { get; init; }
		public float Confidence { get; init; }
		public FaceBox Box { get; init; }
		public float QualityScore { get; init; } = 1.0f;
		public bool IsGoodForAttributes { get; init; } = true;
		public float[] Embedding { get; init; } = Array.Empty<float>();
		public int? EstimatedAge { get; init; }
		public string? AgeBucket { get; init; }
		public float AgeConfidence { get; init; }
		public string? Gender { get; init; }
		public float GenderConfidence { get; init; }
		public string? Race { get; init; }
		public float RaceConfidence { get; init; }

		/// <summary>Raw 7-class FairFace race logits when FairFace ran on this observation.</summary>
		public float[]? RaceLogits { get; init; }

		/// <summary>Raw 2-class gender logits in canonical <c>[Female, Male]</c> order from <c>genderage.onnx</c>.</summary>
		public float[]? GenderAgeGenderLogits { get; init; }

		/// <summary>Continuous age prediction in years from <c>genderage.onnx</c>.</summary>
		public float? GenderAgePredictedYears { get; init; }

		/// <summary>Raw 2-class gender logits in canonical <c>[Female, Male]</c> order from FairFace.</summary>
		public float[]? FairFaceGenderLogits { get; init; }

		/// <summary>Raw 9-bucket age logits from FairFace.</summary>
		public float[]? FairFaceAgeLogits { get; init; }
	}

	/// <summary>Aggregated classification for one unique human subject detected across a video.</summary>
	public sealed class ClassifiedFaceSubject
	{
		public int SubjectId { get; init; }
		public string? SubjectKey { get; init; }
		public string? DisplayName { get; init; }
		public int AppearanceCount { get; init; }
		public long ScreenTimeMs { get; init; }
		public long FirstSeenMs { get; init; }
		public long LastSeenMs { get; init; }
		public float AverageConfidence { get; init; }
		public float AverageQuality { get; init; }
		public float[] CentroidEmbedding { get; init; } = Array.Empty<float>();
		public int? EstimatedAge { get; init; }
		public int? AgeMin { get; init; }
		public int? AgeMax { get; init; }
		public string? AgeBucket { get; init; }
		public float AgeConfidence { get; init; }
		public bool AgeUncertain { get; init; }
		public string? Gender { get; init; }
		public float GenderConfidence { get; init; }
		public bool GenderUncertain { get; init; }
		public string? Race { get; init; }
		public float RaceConfidence { get; init; }
		public bool RaceUncertain { get; init; }

		/// <summary>Canonical stored label: user-assigned name if set, otherwise <c>Subject {SubjectId}</c>.</summary>
		public string EffectiveName => string.IsNullOrWhiteSpace(DisplayName) ? $"Subject {SubjectId}" : DisplayName.Trim();

		/// <summary>Localized display label: user-assigned name if set, otherwise translated <c>Subject {SubjectId}</c>.</summary>
		public string LocalizedEffectiveName => string.IsNullOrWhiteSpace(DisplayName) ? UiStrings.Format("Face_DefaultSubjectName", SubjectId) : DisplayName.Trim();
	}

	/// <summary>Result of scanning one video's sampled frames for unique human subjects.</summary>
	public sealed class VideoFaceScanResult
	{
		public int SampledFrameCount { get; init; }
		public int TotalDetections { get; init; }
		public string? CoverageSummary { get; init; }
		public IReadOnlyList<ClassifiedFaceSubject> Subjects { get; init; } = Array.Empty<ClassifiedFaceSubject>();
	}
}
