using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Groups per-frame <see cref="FaceObservation"/> detections from a video into unique human subjects
	/// using cosine similarity over L2-normalized identity embeddings while enforcing that two faces visible
	/// in the same frame never collapse into one subject. Aggregates per-subject age, gender, and
	/// race/ethnicity classifications across all appearances.
	/// </summary>
	public static class FaceSubjectClusterer
	{
		private sealed class SubjectCluster
		{
			public List<(int OriginalIndex, FaceObservation Observation)> Observations { get; } = new();
			public HashSet<int> FrameIndices { get; } = new();
			public double[] WeightedEmbeddingSum { get; private set; } = Array.Empty<double>();
			public float[] Centroid { get; private set; } = Array.Empty<float>();
			public double TotalWeight { get; private set; }

			public void Add(int originalIndex, FaceObservation observation)
			{
				Observations.Add((originalIndex, observation));
				FrameIndices.Add(observation.FrameIndex);

				if (observation.Embedding.Length == 0)
				{
					return;
				}

				if (WeightedEmbeddingSum.Length == 0)
				{
					WeightedEmbeddingSum = new double[observation.Embedding.Length];
					Centroid = new float[observation.Embedding.Length];
				}
				else if (WeightedEmbeddingSum.Length != observation.Embedding.Length)
				{
					return;
				}

				double weight = Math.Clamp(observation.Confidence, 0.1f, 1.0f);
				TotalWeight += weight;
				for (int i = 0; i < observation.Embedding.Length; i++)
				{
					WeightedEmbeddingSum[i] += observation.Embedding[i] * weight;
				}

				RecomputeCentroid();
			}

			public void MergeFrom(SubjectCluster other)
			{
				foreach (var (idx, obs) in other.Observations)
				{
					Add(idx, obs);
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

			private void RecomputeCentroid()
			{
				double normSq = 0;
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
		/// Clusters all face observations from a single video into ordered unique human subjects.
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

			var clusters = new List<SubjectCluster>();
			var byFrame = observations
				.Select((obs, idx) => (Index: idx, Obs: obs))
				.GroupBy(x => x.Obs.FrameIndex)
				.OrderBy(g => g.Key);

			foreach (var frameGroup in byFrame)
			{
				var frameObs = frameGroup.OrderByDescending(x => x.Obs.Confidence).ToList();
				var candidates = new List<(int ObsIndex, int ClusterIndex, float Similarity)>();

				for (int oi = 0; oi < frameObs.Count; oi++)
				{
					var obs = frameObs[oi].Obs;
					if (obs.Embedding.Length == 0) continue;

					for (int ci = 0; ci < clusters.Count; ci++)
					{
						var cluster = clusters[ci];
						if (cluster.Centroid.Length != obs.Embedding.Length) continue;
						if (cluster.FrameIndices.Contains(obs.FrameIndex)) continue;

						var sim = CosineSimilarity(obs.Embedding, cluster.Centroid);
						if (sim >= matchThreshold)
						{
							candidates.Add((oi, ci, sim));
						}
					}
				}

				candidates.Sort((x, y) => y.Similarity.CompareTo(x.Similarity));
				var assignedObs = new HashSet<int>();
				var assignedClusters = new HashSet<int>();

				foreach (var (obsIndex, clusterIndex, _) in candidates)
				{
					if (assignedObs.Contains(obsIndex) || assignedClusters.Contains(clusterIndex))
					{
						continue;
					}

					assignedObs.Add(obsIndex);
					assignedClusters.Add(clusterIndex);
					clusters[clusterIndex].Add(frameObs[obsIndex].Index, frameObs[obsIndex].Obs);
				}

				for (int oi = 0; oi < frameObs.Count; oi++)
				{
					if (assignedObs.Contains(oi)) continue;
					var created = new SubjectCluster();
					created.Add(frameObs[oi].Index, frameObs[oi].Obs);
					clusters.Add(created);
				}
			}

			ConsolidateClusters(clusters, Math.Max(matchThreshold, mergeThreshold));

			var ordered = clusters
				.OrderByDescending(c => c.Observations.Count)
				.ThenBy(c => c.Observations.Min(o => o.Observation.TimestampMs))
				.ThenByDescending(c => c.Observations.Average(o => o.Observation.Confidence))
				.ToList();

			var results = new List<ClassifiedFaceSubject>(ordered.Count);
			var assignments = new int[observations.Count];
			for (int i = 0; i < ordered.Count; i++)
			{
				int subjectId = i + 1;
				results.Add(BuildSubject(subjectId, ordered[i].Observations.Select(o => o.Observation).ToList()));
				foreach (var (origIdx, _) in ordered[i].Observations)
				{
					assignments[origIdx] = subjectId;
				}
			}

			return (results, assignments);
		}

		private static void ConsolidateClusters(List<SubjectCluster> clusters, float mergeThreshold)
		{
			while (clusters.Count > 1)
			{
				int bestA = -1;
				int bestB = -1;
				float bestSim = mergeThreshold;

				for (int i = 0; i < clusters.Count; i++)
				{
					var a = clusters[i];
					if (a.Centroid.Length == 0) continue;

					for (int j = i + 1; j < clusters.Count; j++)
					{
						var b = clusters[j];
						if (b.Centroid.Length != a.Centroid.Length) continue;
						if (a.SharesFrameWith(b)) continue;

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

		private static ClassifiedFaceSubject BuildSubject(int subjectId, List<FaceObservation> observations)
		{
			long firstSeen = long.MaxValue;
			long lastSeen = 0;
			double confidenceSum = 0;
			var ages = new List<int>();
			var genderVotes = new Dictionary<string, (int Count, double Weight)>(StringComparer.OrdinalIgnoreCase);
			var raceVotes = new Dictionary<string, (int Count, double Weight)>(StringComparer.OrdinalIgnoreCase);

			foreach (var obs in observations)
			{
				if (obs.TimestampMs < firstSeen) firstSeen = obs.TimestampMs;
				if (obs.TimestampMs > lastSeen) lastSeen = obs.TimestampMs;
				confidenceSum += obs.Confidence;
				double weight = Math.Clamp(obs.Confidence, 0.1f, 1.0f);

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
				FirstSeenMs = firstSeen == long.MaxValue ? 0 : firstSeen,
				LastSeenMs = lastSeen,
				AverageConfidence = observations.Count > 0 ? (float)(confidenceSum / observations.Count) : 0f,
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
				.OrderByDescending(kvp => kvp.Value.Count)
				.ThenByDescending(kvp => kvp.Value.Weight)
				.ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
				.First()
				.Key;
		}
	}
}
