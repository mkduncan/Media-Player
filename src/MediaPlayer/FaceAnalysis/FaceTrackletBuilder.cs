using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// A contiguous within-shot sequence of face detections belonging to one tracked face,
	/// represented by a quality-weighted, L2-normalized identity embedding.
	/// </summary>
	public sealed class FaceTracklet
	{
		public int TrackletId { get; init; }
		public int ShotId { get; init; }
		public List<(int OriginalIndex, FaceObservation Observation)> Members { get; } = new();
		public HashSet<int> FrameIndices { get; } = new();
		public float[] Embedding { get; private set; } = Array.Empty<float>();
		public double TotalWeight { get; private set; }
		public FaceBox LastBox { get; private set; }
		public int LastFrameIndex { get; private set; } = -1;
		public long LastTimestampMs { get; private set; }

		private double[] _weightedEmbeddingSum = Array.Empty<double>();

		public void Add(int originalIndex, FaceObservation observation)
		{
			Members.Add((originalIndex, observation));
			FrameIndices.Add(observation.FrameIndex);
			LastBox = observation.Box;
			LastFrameIndex = observation.FrameIndex;
			LastTimestampMs = observation.TimestampMs;

			if (observation.Embedding.Length == 0)
			{
				return;
			}

			if (_weightedEmbeddingSum.Length == 0)
			{
				_weightedEmbeddingSum = new double[observation.Embedding.Length];
				Embedding = new float[observation.Embedding.Length];
			}
			else if (_weightedEmbeddingSum.Length != observation.Embedding.Length)
			{
				return;
			}

			double weight = ComputeObservationWeight(observation);
			TotalWeight += weight;
			for (int i = 0; i < observation.Embedding.Length; i++)
			{
				_weightedEmbeddingSum[i] += observation.Embedding[i] * weight;
			}

			RecomputeNormalizedEmbedding();
		}

		public static double ComputeObservationWeight(FaceObservation observation)
		{
			double conf = Math.Clamp(observation.Confidence, 0.1f, 1.0f);
			double quality = Math.Clamp(observation.QualityScore, FaceQualityScorer.MinGroupingWeight, 1.0f);
			return conf * quality;
		}

		private void RecomputeNormalizedEmbedding()
		{
			double normSq = 0.0;
			for (int i = 0; i < _weightedEmbeddingSum.Length; i++)
			{
				double v = _weightedEmbeddingSum[i];
				normSq += v * v;
			}

			if (normSq <= 1e-12)
			{
				Array.Clear(Embedding);
				return;
			}

			double invNorm = 1.0 / Math.Sqrt(normSq);
			for (int i = 0; i < _weightedEmbeddingSum.Length; i++)
			{
				Embedding[i] = (float)(_weightedEmbeddingSum[i] * invNorm);
			}
		}
	}

	/// <summary>
	/// Detects camera shot boundaries between sampled video frames using color-histogram distance,
	/// frame-to-frame motion difference, and large timestamp gaps.
	/// </summary>
	public static class ShotBoundaryDetector
	{
		public const float DefaultHistogramThreshold = 0.24f;
		public const float DefaultMotionThreshold = 0.22f;
		public const long DefaultTimeGapMs = 12_000;

		/// <summary>
		/// Assigns a monotonically non-decreasing <c>ShotId</c> to each sampled frame.
		/// When <paramref name="maxTimeGapMs"/> is omitted, derives an adaptive time-gap limit
		/// (<c>max(DefaultTimeGapMs, 2.5 * medianStepMs)</c>) so sparse sampling intervals on long videos
		/// do not split every frame into an isolated 1-frame shot.
		/// </summary>
		public static int[] DetectShots(
			IReadOnlyList<FrameVisualSignature> signatures,
			IReadOnlyList<long> timestampsMs,
			float histogramThreshold = DefaultHistogramThreshold,
			float motionThreshold = DefaultMotionThreshold,
			long? maxTimeGapMs = null)
		{
			ArgumentNullException.ThrowIfNull(signatures);
			ArgumentNullException.ThrowIfNull(timestampsMs);
			int count = signatures.Count;
			if (count == 0)
			{
				return Array.Empty<int>();
			}

			long effectiveMaxTimeGapMs = maxTimeGapMs ?? ComputeAdaptiveTimeGapMs(timestampsMs, count);

			var shotIds = new int[count];
			int currentShot = 0;
			shotIds[0] = 0;

			for (int i = 1; i < count; i++)
			{
				float histDist = FrameVisualSignature.ComputeHistogramDistance(signatures[i - 1], signatures[i]);
				float motion = FrameVisualSignature.ComputeMotionDifference(signatures[i - 1], signatures[i]);
				long dt = (i < timestampsMs.Count && i - 1 < timestampsMs.Count)
					? timestampsMs[i] - timestampsMs[i - 1]
					: 0;

				if (histDist >= histogramThreshold || motion >= motionThreshold || dt >= effectiveMaxTimeGapMs)
				{
					currentShot++;
				}

				shotIds[i] = currentShot;
			}

			return shotIds;
		}

		private static long ComputeAdaptiveTimeGapMs(IReadOnlyList<long> timestampsMs, int count)
		{
			int usable = Math.Min(count, timestampsMs.Count);
			if (usable < 2)
			{
				return DefaultTimeGapMs;
			}

			var positiveGaps = new List<long>(usable - 1);
			for (int i = 1; i < usable; i++)
			{
				long dt = timestampsMs[i] - timestampsMs[i - 1];
				if (dt > 0)
				{
					positiveGaps.Add(dt);
				}
			}

			if (positiveGaps.Count == 0)
			{
				return DefaultTimeGapMs;
			}

			positiveGaps.Sort();
			long medianGap = positiveGaps[positiveGaps.Count / 2];
			long scaled = (long)Math.Ceiling(medianGap * 2.5);
			return Math.Max(DefaultTimeGapMs, scaled);
		}
	}

	/// <summary>
	/// Builds within-shot <see cref="FaceTracklet"/> sequences using ByteTrack-style two-stage association:
	/// Stage 1 matches high-confidence detections on combined spatial IoU + ArcFace embedding similarity;
	/// Stage 2 recovers low-confidence / blurry detections into remaining active tracklets using spatial IoU
	/// and non-contradictory embedding similarity. Tracklets never cross shot boundaries or link two faces
	/// visible in the same frame.
	/// </summary>
	public static class FaceTrackletBuilder
	{
		public const float DefaultHighConfidenceThreshold = 0.70f;
		public const float DefaultStage1IoUThreshold = 0.25f;
		public const float DefaultStage2IoUThreshold = 0.22f;
		public const int DefaultMaxFrameGapWithinShot = 3;

		public static List<FaceTracklet> BuildTracklets(
			IReadOnlyList<FaceObservation> observations,
			float embeddingMatchThreshold = Constants.FaceSubjectMatchCosineThreshold,
			float highConfidenceThreshold = DefaultHighConfidenceThreshold)
		{
			if (observations == null || observations.Count == 0)
			{
				return new List<FaceTracklet>();
			}

			var allTracklets = new List<FaceTracklet>();
			int nextTrackletId = 1;

			var byShot = observations
				.Select((obs, idx) => (Index: idx, Obs: obs))
				.GroupBy(x => x.Obs.ShotId)
				.OrderBy(g => g.Key);

			foreach (var shotGroup in byShot)
			{
				int shotId = shotGroup.Key;
				var activeInShot = new List<FaceTracklet>();

				var framesInShot = shotGroup
					.GroupBy(x => x.Obs.FrameIndex)
					.OrderBy(g => g.Key);

				foreach (var frameGroup in framesInShot)
				{
					int frameIdx = frameGroup.Key;
					var frameItems = frameGroup.ToList();

					var highConf = new List<(int Index, FaceObservation Obs)>();
					var lowConf = new List<(int Index, FaceObservation Obs)>();
					foreach (var item in frameItems)
					{
						bool isHigh = item.Obs.Confidence >= highConfidenceThreshold &&
							item.Obs.QualityScore >= 0.30f;
						if (isHigh) highConf.Add(item);
						else lowConf.Add(item);
					}

					var matchedTracklets = new HashSet<int>();

					// Stage 1: match high-confidence detections to active within-shot tracklets (IoU + ArcFace similarity).
					var matchedHigh = AssociateStage(
						highConf,
						activeInShot,
						matchedTracklets,
						frameIdx,
						embeddingMatchThreshold,
						minIoU: DefaultStage1IoUThreshold,
						minEmbeddingWithIoU: 0.28f,
						allowPureEmbeddingMatch: true);

					// Stage 2 (ByteTrack low-score recovery): match remaining active tracklets to low-confidence / blurry detections.
					var matchedLow = AssociateStage(
						lowConf,
						activeInShot,
						matchedTracklets,
						frameIdx,
						embeddingMatchThreshold: MathF.Max(0.32f, embeddingMatchThreshold - 0.06f),
						minIoU: DefaultStage2IoUThreshold,
						minEmbeddingWithIoU: 0.18f,
						allowPureEmbeddingMatch: true);

					// Start new tracklets for unmatched high-confidence detections.
					for (int i = 0; i < highConf.Count; i++)
					{
						if (matchedHigh.Contains(i)) continue;
						var t = new FaceTracklet { TrackletId = nextTrackletId++, ShotId = shotId };
						t.Add(highConf[i].Index, highConf[i].Obs);
						activeInShot.Add(t);
						allTracklets.Add(t);
					}

					// Start new tracklets for unmatched low-confidence detections if they carry a usable signal.
					for (int i = 0; i < lowConf.Count; i++)
					{
						if (matchedLow.Contains(i)) continue;
						var t = new FaceTracklet { TrackletId = nextTrackletId++, ShotId = shotId };
						t.Add(lowConf[i].Index, lowConf[i].Obs);
						activeInShot.Add(t);
						allTracklets.Add(t);
					}
				}
			}

			return allTracklets;
		}

		private static HashSet<int> AssociateStage(
			List<(int Index, FaceObservation Obs)> detections,
			List<FaceTracklet> activeTracklets,
			HashSet<int> matchedTracklets,
			int currentFrameIndex,
			float embeddingMatchThreshold,
			float minIoU,
			float minEmbeddingWithIoU,
			bool allowPureEmbeddingMatch)
		{
			var matchedDetections = new HashSet<int>();
			if (detections.Count == 0 || activeTracklets.Count == 0)
			{
				return matchedDetections;
			}

			var candidates = new List<(int DetIdx, int TrackIdx, float Score)>();
			for (int di = 0; di < detections.Count; di++)
			{
				var obs = detections[di].Obs;
				bool hasBox = obs.Box.Width > 0f && obs.Box.Height > 0f;
				bool hasEmb = obs.Embedding.Length > 0;

				for (int ti = 0; ti < activeTracklets.Count; ti++)
				{
					if (matchedTracklets.Contains(ti)) continue;
					var track = activeTracklets[ti];
					if (track.FrameIndices.Contains(currentFrameIndex)) continue;

					int frameGap = currentFrameIndex - track.LastFrameIndex;
					bool withinSpatialGap = frameGap >= 1 && frameGap <= DefaultMaxFrameGapWithinShot;
					float iou = (withinSpatialGap && hasBox && track.LastBox.Width > 0f && track.LastBox.Height > 0f)
						? FaceGeometry.IoU(obs.Box.ToRectangleF(), track.LastBox.ToRectangleF())
						: 0f;

					bool bothHaveEmb = hasEmb && track.Embedding.Length == obs.Embedding.Length;
					float cosSim = bothHaveEmb
						? FaceSubjectClusterer.CosineSimilarity(obs.Embedding, track.Embedding)
						: 0f;

					float combinedScore = -1f;
					if (iou >= minIoU)
					{
						if (!bothHaveEmb)
						{
							combinedScore = iou;
						}
						else if (cosSim >= minEmbeddingWithIoU)
						{
							combinedScore = (0.45f * iou) + (0.55f * cosSim);
						}
					}
					else if (allowPureEmbeddingMatch && bothHaveEmb && cosSim >= embeddingMatchThreshold)
					{
						// Slight bonus when closer in time within the same shot.
						float recencyBonus = withinSpatialGap ? 0.03f : 0f;
						combinedScore = (0.55f * cosSim) + recencyBonus;
					}

					if (combinedScore >= 0f)
					{
						candidates.Add((di, ti, combinedScore));
					}
				}
			}

			candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
			foreach (var (detIdx, trackIdx, _) in candidates)
			{
				if (matchedDetections.Contains(detIdx) || matchedTracklets.Contains(trackIdx))
				{
					continue;
				}

				matchedDetections.Add(detIdx);
				matchedTracklets.Add(trackIdx);
				activeTracklets[trackIdx].Add(detections[detIdx].Index, detections[detIdx].Obs);
			}

			return matchedDetections;
		}
	}
}
