using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Groups per-frame <see cref="FaceObservation"/> detections from a video into unique human subjects:
	/// <list type="number">
	///   <item>Builds within-shot <see cref="FaceTracklet"/> sequences via ByteTrack-style two-stage association
	///   (<see cref="FaceTrackletBuilder"/>) with quality-weighted L2-normalized tracklet embeddings.</item>
	///   <item>Clusters tracklets across shots via average-linkage agglomerative clustering on cosine similarity,
	///   enforcing the same-frame cannot-link constraint.</item>
	///   <item>Runs a stricter second-pass centroid merge with an anti-chaining minimum-link guard.</item>
	///   <item>Orders subjects stably by screen time descending, then first appearance ascending.</item>
	/// </list>
	/// </summary>
	public static class FaceSubjectClusterer
	{
		/// <summary>Minimum cross-tracklet similarity guard during second-pass centroid merge to prevent chain-merging distinct people.</summary>
		public const float DefaultAntiChainMinSimilarity = 0.22f;

		private sealed class SubjectCluster
		{
			public List<FaceTracklet> Tracklets { get; } = new();
			public List<(int OriginalIndex, FaceObservation Observation)> Observations { get; } = new();
			public HashSet<int> FrameIndices { get; } = new();
			public double[] WeightedEmbeddingSum { get; private set; } = Array.Empty<double>();
			public float[] Centroid { get; private set; } = Array.Empty<float>();
			public double TotalWeight { get; private set; }

			public void AddTracklet(FaceTracklet tracklet)
			{
				Tracklets.Add(tracklet);
				foreach (var (origIdx, obs) in tracklet.Members)
				{
					Observations.Add((origIdx, obs));
					FrameIndices.Add(obs.FrameIndex);

					if (obs.Embedding.Length == 0) continue;
					if (WeightedEmbeddingSum.Length == 0)
					{
						WeightedEmbeddingSum = new double[obs.Embedding.Length];
						Centroid = new float[obs.Embedding.Length];
					}
					else if (WeightedEmbeddingSum.Length != obs.Embedding.Length)
					{
						continue;
					}

					double weight = FaceTracklet.ComputeObservationWeight(obs);
					TotalWeight += weight;
					for (int i = 0; i < obs.Embedding.Length; i++)
					{
						WeightedEmbeddingSum[i] += obs.Embedding[i] * weight;
					}
				}

				RecomputeCentroid();
			}

			public void MergeFrom(SubjectCluster other)
			{
				foreach (var tracklet in other.Tracklets)
				{
					AddTracklet(tracklet);
				}
			}

			public bool SharesFrameWith(SubjectCluster other)
			{
				var smaller = FrameIndices.Count <= other.FrameIndices.Count ? FrameIndices : other.FrameIndices;
				var larger = ReferenceEquals(smaller, FrameIndices) ? other.FrameIndices : FrameIndices;
				foreach (var frameIndex in smaller)
				{
					if (larger.Contains(frameIndex))
					{
						return true;
					}
				}

				return false;
			}

			/// <summary>
			/// Quality-weighted average-linkage cosine similarity across all tracklet pairs between two clusters,
			/// plus the minimum cross-tracklet similarity for anti-chaining checks.
			/// </summary>
			public static (float AverageSimilarity, float MinSimilarity, bool HasComparableEmbeddings)
				ComputeLinkageSimilarity(SubjectCluster a, SubjectCluster b)
			{
				double weightedSum = 0.0;
				double totalPairWeight = 0.0;
				float minSim = float.PositiveInfinity;
				int pairs = 0;

				foreach (var ta in a.Tracklets)
				{
					if (ta.Embedding.Length == 0) continue;
					double wa = Math.Max(0.1, ta.TotalWeight);
					foreach (var tb in b.Tracklets)
					{
						if (tb.Embedding.Length != ta.Embedding.Length) continue;
						double wb = Math.Max(0.1, tb.TotalWeight);
						float sim = CosineSimilarity(ta.Embedding, tb.Embedding);
						double pairWeight = Math.Sqrt(wa * wb);
						weightedSum += sim * pairWeight;
						totalPairWeight += pairWeight;
						if (sim < minSim) minSim = sim;
						pairs++;
					}
				}

				if (pairs == 0 || totalPairWeight <= 0.0)
				{
					return (-1f, -1f, false);
				}

				return ((float)(weightedSum / totalPairWeight), minSim, true);
			}

			private void RecomputeCentroid()
			{
				double normSq = 0.0;
				for (int i = 0; i < WeightedEmbeddingSum.Length; i++)
				{
					double v = WeightedEmbeddingSum[i];
					normSq += v * v;
				}

				if (normSq <= 1e-12)
				{
					Array.Clear(Centroid);
					return;
				}

				double invNorm = 1.0 / Math.Sqrt(normSq);
				for (int i = 0; i < WeightedEmbeddingSum.Length; i++)
				{
					Centroid[i] = (float)(WeightedEmbeddingSum[i] * invNorm);
				}
			}
		}

		public static float CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
		{
			if (a.Length == 0 || a.Length != b.Length)
			{
				return -1f;
			}

			double dot = 0;
			double normA = 0;
			double normB = 0;
			for (int i = 0; i < a.Length; i++)
			{
				double av = a[i];
				double bv = b[i];
				dot += av * bv;
				normA += av * av;
				normB += bv * bv;
			}

			if (normA <= 1e-12 || normB <= 1e-12)
			{
				return -1f;
			}

			return (float)(dot / Math.Sqrt(normA * normB));
		}

		/// <summary>
		/// Clusters all face observations from a single video into stably ordered unique human subjects.
		/// </summary>
		public static IReadOnlyList<ClassifiedFaceSubject> Cluster(
			IReadOnlyList<FaceObservation> observations,
			float matchThreshold = Constants.FaceSubjectMatchCosineThreshold,
			float mergeThreshold = Constants.FaceSubjectMergeCosineThreshold) =>
			ClusterWithAssignments(observations, matchThreshold, mergeThreshold).Subjects;

		internal static (IReadOnlyList<ClassifiedFaceSubject> Subjects, int[] ObservationSubjectIds) ClusterWithAssignments(
			IReadOnlyList<FaceObservation> observations,
			float matchThreshold = Constants.FaceSubjectMatchCosineThreshold,
			float mergeThreshold = Constants.FaceSubjectMergeCosineThreshold)
		{
			if (observations == null || observations.Count == 0)
			{
				return (Array.Empty<ClassifiedFaceSubject>(), Array.Empty<int>());
			}

			// Step 1: within-shot ByteTrack-style tracklets with quality-weighted L2 embeddings.
			var tracklets = FaceTrackletBuilder.BuildTracklets(observations, embeddingMatchThreshold: matchThreshold);
			var clusters = new List<SubjectCluster>(tracklets.Count);
			foreach (var tracklet in tracklets)
			{
				var cluster = new SubjectCluster();
				cluster.AddTracklet(tracklet);
				clusters.Add(cluster);
			}

			// Step 2: average-linkage agglomerative clustering across shots with same-frame cannot-link.
			RunAverageLinkageAgglomerative(clusters, matchThreshold);

			// Step 3: stricter second-pass centroid merge with anti-chaining guard.
			ConsolidateByCentroid(clusters, Math.Max(matchThreshold, mergeThreshold), DefaultAntiChainMinSimilarity);

			// Estimate representative per-frame duration step for stable screen-time computation.
			long nominalFrameStepMs = EstimateNominalFrameStepMs(observations);
			var scored = clusters
				.Select(c => new
				{
					Cluster = c,
					ScreenTimeMs = ComputeScreenTimeMs(c.Observations, nominalFrameStepMs),
					FirstSeenMs = c.Observations.Min(o => o.Observation.TimestampMs),
					AvgConf = c.Observations.Average(o => (double)o.Observation.Confidence)
				})
				.OrderByDescending(x => x.ScreenTimeMs)
				.ThenByDescending(x => x.Cluster.Observations.Count)
				.ThenBy(x => x.FirstSeenMs)
				.ThenByDescending(x => x.AvgConf)
				.ToList();

			var results = new List<ClassifiedFaceSubject>(scored.Count);
			var assignments = new int[observations.Count];
			for (int i = 0; i < scored.Count; i++)
			{
				int subjectId = i + 1;
				var item = scored[i];
				results.Add(BuildSubject(
					subjectId,
					item.ScreenTimeMs,
					item.Cluster.Centroid,
					item.Cluster.Observations.Select(o => o.Observation).ToList()));
				foreach (var (origIdx, _) in item.Cluster.Observations)
				{
					assignments[origIdx] = subjectId;
				}
			}

			return (results, assignments);
		}

		private static void RunAverageLinkageAgglomerative(List<SubjectCluster> clusters, float averageLinkageThreshold)
		{
			while (clusters.Count > 1)
			{
				int bestA = -1;
				int bestB = -1;
				float bestAvgSim = averageLinkageThreshold;

				for (int i = 0; i < clusters.Count; i++)
				{
					var a = clusters[i];
					if (a.Centroid.Length == 0) continue;

					for (int j = i + 1; j < clusters.Count; j++)
					{
						var b = clusters[j];
						if (b.Centroid.Length != a.Centroid.Length) continue;
						if (a.SharesFrameWith(b)) continue;

						var (avgSim, minSim, ok) = SubjectCluster.ComputeLinkageSimilarity(a, b);
						if (!ok) continue;
						if (avgSim >= bestAvgSim && minSim >= DefaultAntiChainMinSimilarity * 0.75f)
						{
							bestAvgSim = avgSim;
							bestA = i;
							bestB = j;
						}
					}
				}

				if (bestA < 0)
				{
					break;
				}

				clusters[bestA].MergeFrom(clusters[bestB]);
				clusters.RemoveAt(bestB);
			}
		}

		private static void ConsolidateByCentroid(
			List<SubjectCluster> clusters,
			float strictCentroidThreshold,
			float antiChainMinSimilarity)
		{
			while (clusters.Count > 1)
			{
				int bestA = -1;
				int bestB = -1;
				float bestSim = strictCentroidThreshold;

				for (int i = 0; i < clusters.Count; i++)
				{
					var a = clusters[i];
					if (a.Centroid.Length == 0) continue;

					for (int j = i + 1; j < clusters.Count; j++)
					{
						var b = clusters[j];
						if (b.Centroid.Length != a.Centroid.Length) continue;
						if (a.SharesFrameWith(b)) continue;

						var (_, minSim, ok) = SubjectCluster.ComputeLinkageSimilarity(a, b);
						if (!ok || minSim < antiChainMinSimilarity) continue;

						var sim = CosineSimilarity(a.Centroid, b.Centroid);
						if (sim >= bestSim)
						{
							bestSim = sim;
							bestA = i;
							bestB = j;
						}
					}
				}

				if (bestA < 0)
				{
					break;
				}

				clusters[bestA].MergeFrom(clusters[bestB]);
				clusters.RemoveAt(bestB);
			}
		}

		private static long EstimateNominalFrameStepMs(IReadOnlyList<FaceObservation> observations)
		{
			var distinctTs = observations
				.Select(o => o.TimestampMs)
				.Distinct()
				.OrderBy(t => t)
				.ToList();
			if (distinctTs.Count < 2)
			{
				return 1000;
			}

			var gaps = new List<long>(distinctTs.Count - 1);
			for (int i = 1; i < distinctTs.Count; i++)
			{
				long dt = distinctTs[i] - distinctTs[i - 1];
				if (dt > 0) gaps.Add(dt);
			}

			if (gaps.Count == 0) return 1000;
			gaps.Sort();
			return Math.Clamp(gaps[gaps.Count / 2], 250, 10_000);
		}

		private static long ComputeScreenTimeMs(
			List<(int OriginalIndex, FaceObservation Observation)> members,
			long nominalFrameStepMs)
		{
			if (members.Count == 0) return 0;

			// Sum contiguous shot coverage spans so screen time reflects true on-screen presence,
			// not merely first-to-last elapsed wall-clock span across long absences.
			long totalMs = 0;
			var byShot = members
				.GroupBy(m => m.Observation.ShotId);

			foreach (var shot in byShot)
			{
				var ts = shot.Select(m => m.Observation.TimestampMs).OrderBy(t => t).ToList();
				long shotTotal = nominalFrameStepMs;
				for (int i = 1; i < ts.Count; i++)
				{
					long dt = ts[i] - ts[i - 1];
					if (dt > 0)
					{
						shotTotal += Math.Min(dt, nominalFrameStepMs * 3);
					}
				}
				totalMs += shotTotal;
			}

			return totalMs;
		}

		private static ClassifiedFaceSubject BuildSubject(
			int subjectId,
			long screenTimeMs,
			float[] centroidEmbedding,
			List<FaceObservation> observations)
		{
			long firstSeen = long.MaxValue;
			long lastSeen = 0;
			double confidenceSum = 0;
			double qualitySum = 0;

			// Prefer good-quality faces for demographic attribute voting; fall back to all faces if none pass gate.
			bool hasGoodAttrFaces = observations.Any(o => o.IsGoodForAttributes);
			var ages = new List<int>();
			var genderVotes = new Dictionary<string, (int Count, double Weight)>(StringComparer.OrdinalIgnoreCase);
			var raceVotes = new Dictionary<string, (int Count, double Weight)>(StringComparer.OrdinalIgnoreCase);

			foreach (var obs in observations)
			{
				if (obs.TimestampMs < firstSeen) firstSeen = obs.TimestampMs;
				if (obs.TimestampMs > lastSeen) lastSeen = obs.TimestampMs;
				confidenceSum += obs.Confidence;
				qualitySum += Math.Clamp(obs.QualityScore, 0f, 1f);

				if (hasGoodAttrFaces && !obs.IsGoodForAttributes)
				{
					continue;
				}

				double weight = FaceTracklet.ComputeObservationWeight(obs);

				if (obs.EstimatedAge.HasValue && obs.EstimatedAge.Value > 0)
				{
					ages.Add(obs.EstimatedAge.Value);
				}

				if (!string.IsNullOrWhiteSpace(obs.Gender) && obs.Gender != "—")
				{
					AddVote(genderVotes, obs.Gender.Trim(), weight);
				}

				if (!string.IsNullOrWhiteSpace(obs.Race) && obs.Race != "—")
				{
					AddVote(raceVotes, obs.Race.Trim(), weight);
				}
			}

			int? medianAge = null;
			int? ageMin = null;
			int? ageMax = null;
			if (ages.Count > 0)
			{
				ages.Sort();
				ageMin = ages[0];
				ageMax = ages[^1];
				int mid = ages.Count / 2;
				medianAge = ages.Count % 2 == 1
					? ages[mid]
					: (int)Math.Round((ages[mid - 1] + ages[mid]) / 2.0);
			}

			return new ClassifiedFaceSubject
			{
				SubjectId = subjectId,
				AppearanceCount = observations.Count,
				ScreenTimeMs = screenTimeMs,
				FirstSeenMs = firstSeen == long.MaxValue ? 0 : firstSeen,
				LastSeenMs = lastSeen,
				AverageConfidence = observations.Count > 0 ? (float)(confidenceSum / observations.Count) : 0f,
				AverageQuality = observations.Count > 0 ? (float)(qualitySum / observations.Count) : 0f,
				CentroidEmbedding = centroidEmbedding.Length > 0 ? (float[])centroidEmbedding.Clone() : Array.Empty<float>(),
				EstimatedAge = medianAge,
				AgeMin = ageMin,
				AgeMax = ageMax,
				Gender = ResolveMajority(genderVotes),
				Race = ResolveMajority(raceVotes)
			};
		}

		private static void AddVote(Dictionary<string, (int Count, double Weight)> votes, string label, double weight)
		{
			if (votes.TryGetValue(label, out var existing))
			{
				votes[label] = (existing.Count + 1, existing.Weight + weight);
			}
			else
			{
				votes[label] = (1, weight);
			}
		}

		private static string? ResolveMajority(Dictionary<string, (int Count, double Weight)> votes)
		{
			if (votes.Count == 0)
			{
				return null;
			}

			return votes
				.OrderByDescending(kvp => kvp.Value.Weight)
				.ThenByDescending(kvp => kvp.Value.Count)
				.ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
				.First()
				.Key;
		}
	}
}
