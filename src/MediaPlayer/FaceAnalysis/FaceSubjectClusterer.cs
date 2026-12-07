using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Groups per-frame <see cref="FaceObservation"/> detections from a video into unique human subjects:
	/// <list type="number">
	///   <item>Builds within-shot <see cref="FaceTracklet"/> sequences via two-stage association
	///   (<see cref="FaceTrackletBuilder"/>) with quality-weighted L2-normalized tracklet embeddings.</item>
	///   <item>Clusters quality-gated core tracklets across shots via quality-weighted average-linkage
	///   agglomerative clustering with a weighted 10th-percentile anti-chaining guard and same-frame cannot-link.</item>
	///   <item>Runs a stricter second-pass centroid merge with the weighted 10th-percentile guard, attaches
	///   remaining low-quality tracklets above threshold, and requires minimum evidence (>=2 detections or
	///   >=1 high-quality detection) before promoting a cluster to a subject.</item>
	///   <item>Orders subjects stably by screen time descending, then first appearance ascending, then observation count descending.</item>
	/// </list>
	/// </summary>
	public static class FaceSubjectClusterer
	{
		/// <summary>Weighted low-percentile cross-tracklet similarity guard during merge passes to prevent chain-merging distinct people.</summary>
		public const float DefaultAntiChainMinSimilarity = 0.22f;

		/// <summary>Minimum quality for a singleton tracklet to join core clustering before low-quality attachment.</summary>
		public const float CoreTrackletMinQuality = 0.30f;

		/// <summary>Minimum quality required for a 1-detection cluster to be promoted to a subject without a second detection.</summary>
		public const float SingleDetectionMinQuality = 0.45f;

		/// <summary>Quantile (0..1) of quality-weighted pairwise similarities used for the anti-chaining guard.</summary>
		public const double AntiChainLinkageQuantile = 0.10;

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
			/// plus the quality-weighted low-percentile similarity for anti-chaining checks (so a single outlier
			/// pair cannot veto merging two large clusters of the same identity).
			/// </summary>
			public static (float AverageSimilarity, float LowPercentileSimilarity, bool HasComparableEmbeddings)
				ComputeLinkageSimilarity(SubjectCluster a, SubjectCluster b)
			{
				double weightedSum = 0.0;
				double totalPairWeight = 0.0;
				var pairSims = new List<(float Sim, double Weight)>(a.Tracklets.Count * b.Tracklets.Count);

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
						pairSims.Add((sim, pairWeight));
					}
				}

				if (pairSims.Count == 0 || totalPairWeight <= 0.0)
				{
					return (-1f, -1f, false);
				}

				pairSims.Sort((x, y) => x.Sim.CompareTo(y.Sim));
				double targetWeight = AntiChainLinkageQuantile * totalPairWeight;
				double cumWeight = 0.0;
				float lowPercentileSim = pairSims[0].Sim;
				for (int i = 0; i < pairSims.Count; i++)
				{
					cumWeight += pairSims[i].Weight;
					if (cumWeight >= targetWeight)
					{
						lowPercentileSim = pairSims[i].Sim;
						break;
					}
				}

				return ((float)(weightedSum / totalPairWeight), lowPercentileSim, true);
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
			float mergeThreshold = Constants.FaceSubjectMergeCosineThreshold,
			bool includeAgeGender = true,
			bool includeRace = true) =>
			ClusterWithAssignments(observations, matchThreshold, mergeThreshold, includeAgeGender, includeRace).Subjects;

		internal static (IReadOnlyList<ClassifiedFaceSubject> Subjects, int[] ObservationSubjectIds) ClusterWithAssignments(
			IReadOnlyList<FaceObservation> observations,
			float matchThreshold = Constants.FaceSubjectMatchCosineThreshold,
			float mergeThreshold = Constants.FaceSubjectMergeCosineThreshold,
			bool includeAgeGender = true,
			bool includeRace = true)
		{
			if (observations == null || observations.Count == 0)
			{
				return (Array.Empty<ClassifiedFaceSubject>(), Array.Empty<int>());
			}

			// Step 1: within-shot two-stage tracklets with quality-weighted L2 embeddings.
			var tracklets = FaceTrackletBuilder.BuildTracklets(observations, embeddingMatchThreshold: matchThreshold);

			// Partition tracklets into quality-gated core tracklets and low-quality singletons so blurry stray
			// detections cannot corrupt cluster centroids or spawn spurious subjects.
			var coreClusters = new List<SubjectCluster>(tracklets.Count);
			var lowQualityTracklets = new List<FaceTracklet>();
			foreach (var tracklet in tracklets)
			{
				float maxQuality = tracklet.Members.Count > 0
					? tracklet.Members.Max(m => m.Observation.QualityScore)
					: 0f;
				bool isCore = tracklet.Members.Count >= 2 || maxQuality >= CoreTrackletMinQuality;
				if (isCore)
				{
					var cluster = new SubjectCluster();
					cluster.AddTracklet(tracklet);
					coreClusters.Add(cluster);
				}
				else
				{
					lowQualityTracklets.Add(tracklet);
				}
			}

			List<SubjectCluster> clusters;
			if (coreClusters.Count > 0)
			{
				// Step 2: average-linkage agglomerative clustering on core tracklets with same-frame cannot-link.
				RunAverageLinkageAgglomerative(coreClusters, matchThreshold);

				// Step 3: stricter second-pass centroid merge with weighted low-percentile anti-chaining guard.
				ConsolidateByCentroid(coreClusters, Math.Max(matchThreshold, mergeThreshold), DefaultAntiChainMinSimilarity);

				// Step 4: attach remaining low-quality tracklets to the nearest compatible core cluster above threshold.
				float attachThreshold = MathF.Max(0.28f, matchThreshold * 0.85f);
				foreach (var lowTracklet in lowQualityTracklets)
				{
					if (lowTracklet.Embedding.Length == 0) continue;
					var temp = new SubjectCluster();
					temp.AddTracklet(lowTracklet);

					int bestCluster = -1;
					float bestSim = attachThreshold;
					for (int i = 0; i < coreClusters.Count; i++)
					{
						var candidate = coreClusters[i];
						if (candidate.Centroid.Length != lowTracklet.Embedding.Length) continue;
						if (candidate.SharesFrameWith(temp)) continue;
						float sim = CosineSimilarity(candidate.Centroid, lowTracklet.Embedding);
						if (sim >= bestSim)
						{
							bestSim = sim;
							bestCluster = i;
						}
					}

					if (bestCluster >= 0)
					{
						coreClusters[bestCluster].AddTracklet(lowTracklet);
					}
				}

				clusters = coreClusters;
			}
			else
			{
				// Fallback when every detection in the video is low quality: cluster them together so repeated
				// sightings of the same low-quality subject still form a cluster (minimum evidence filter below
				// still drops isolated 1-detection noise).
				clusters = new List<SubjectCluster>(lowQualityTracklets.Count);
				foreach (var tracklet in lowQualityTracklets)
				{
					var cluster = new SubjectCluster();
					cluster.AddTracklet(tracklet);
					clusters.Add(cluster);
				}

				RunAverageLinkageAgglomerative(clusters, matchThreshold);
				ConsolidateByCentroid(clusters, Math.Max(matchThreshold, mergeThreshold), DefaultAntiChainMinSimilarity);
			}

			// Step 5: require minimum evidence (>=2 detections or >=1 high-quality detection) before creating a subject.
			clusters = clusters
				.Where(c => c.Observations.Count >= 2 ||
					c.Observations.Any(o => o.Observation.QualityScore >= SingleDetectionMinQuality))
				.ToList();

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
				.ThenBy(x => x.FirstSeenMs)
				.ThenByDescending(x => x.Cluster.Observations.Count)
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
					item.Cluster.Observations.Select(o => o.Observation).ToList(),
					includeAgeGender,
					includeRace));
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

						var (avgSim, lowPercentileSim, ok) = SubjectCluster.ComputeLinkageSimilarity(a, b);
						if (!ok) continue;
						if (avgSim >= bestAvgSim && lowPercentileSim >= DefaultAntiChainMinSimilarity * 0.75f)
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

						var (_, lowPercentileSim, ok) = SubjectCluster.ComputeLinkageSimilarity(a, b);
						if (!ok || lowPercentileSim < antiChainMinSimilarity) continue;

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
			List<FaceObservation> observations,
			bool includeAgeGender = true,
			bool includeRace = true)
		{
			long firstSeen = long.MaxValue;
			long lastSeen = 0;
			double confidenceSum = 0;
			double qualitySum = 0;

			foreach (var obs in observations)
			{
				if (obs.TimestampMs < firstSeen) firstSeen = obs.TimestampMs;
				if (obs.TimestampMs > lastSeen) lastSeen = obs.TimestampMs;
				confidenceSum += obs.Confidence;
				qualitySum += Math.Clamp(obs.QualityScore, 0f, 1f);
			}

			var ageResult = includeAgeGender
				? FaceAttributeAggregator.AggregateAge(observations)
				: new CalibratedAgeResult(null, null, null, null, 0f, false, Array.Empty<float>());
			var genderResult = includeAgeGender
				? FaceAttributeAggregator.AggregateCategorical(
					observations,
					FaceAttributeAggregator.ComputeObservationGenderProbabilities,
					FaceModelLabelSet.InsightFaceGenderAge.GenderLabels,
					FaceAttributeAggregator.GenderAbstainThreshold,
					o => o.Gender)
				: new CalibratedAttributeResult(null, 0f, false, Array.Empty<float>());
			var raceResult = includeRace
				? FaceAttributeAggregator.AggregateCategorical(
					observations,
					FaceAttributeAggregator.ComputeObservationRaceProbabilities,
					FaceModelLabelSet.FairFace.RaceLabels,
					FaceAttributeAggregator.RaceAbstainThreshold,
					o => o.Race)
				: new CalibratedAttributeResult(null, 0f, false, Array.Empty<float>());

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
				EstimatedAge = ageResult.MedianYears,
				AgeMin = ageResult.IqrLowYears,
				AgeMax = ageResult.IqrHighYears,
				AgeBucket = ageResult.BucketLabel,
				AgeConfidence = ageResult.Confidence,
				AgeUncertain = ageResult.IsUncertain,
				Gender = genderResult.Label,
				GenderConfidence = genderResult.Confidence,
				GenderUncertain = genderResult.IsUncertain,
				Race = raceResult.Label,
				RaceConfidence = raceResult.Confidence,
				RaceUncertain = raceResult.IsUncertain
			};
		}
	}
}
