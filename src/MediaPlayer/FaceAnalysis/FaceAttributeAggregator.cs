using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>Calibrated demographic attribute estimate with honest abstention support.</summary>
	public readonly record struct CalibratedAttributeResult(
		string? Label,
		float Confidence,
		bool IsUncertain,
		float[] Probabilities);

	/// <summary>Aggregated age distribution with pooled-CDF median, central 80% interval, and calibrated bucket.</summary>
	public readonly record struct CalibratedAgeResult(
		int? MedianYears,
		int? IqrLowYears,
		int? IqrHighYears,
		string? BucketLabel,
		float Confidence,
		bool IsUncertain,
		float[] BucketProbabilities);

	/// <summary>
	/// Temperature-calibrated probability inference, FairFace + InsightFace <c>genderage.onnx</c> gender ensembling,
	/// quality-weighted mean log-probability temporal aggregation, pooled 9-bucket CDF age range estimation,
	/// and calibrated abstention (<c>"uncertain"</c>).
	///
	/// All temperature scalars, ensemble weights, and abstention thresholds are fitted exclusively on the
	/// disjoint FairFace validation <c>calibration_125</c> split (rows 0..699, recorded under <c>docs/eval/</c>)
	/// — never on the held-out test split (rows 700..1399).
	/// </summary>
	public static class FaceAttributeAggregator
	{
		// Temperature-scaling constants fitted by NLL minimization on calibration_125 (n=685, ArcFaceScaled zoom=1.15,
		// recorded in docs/eval/v1.3.1-calibration-fit.json):
		public const float RaceTemperature = 1.26f;
		public const float FairFaceGenderTemperature = 1.16f;
		public const float GenderAgeGenderTemperature = 2.46f;
		public const float GenderEnsembleFairFaceWeight = 0.74f;
		public const float GenderEnsembleTemperature = 0.78f;
		public const float FairFaceAgeTemperature = 1.04f;
		public const float GenderAgeGaussianSigmaYears = 11.0f;
		public const float GenderAgeGaussianTemperature = 1.62f;

		// Abstention thresholds tuned on calibration_125 ensemble selective-accuracy vs coverage curves:
		public const float RaceAbstainThreshold = 0.50f;
		public const float GenderAbstainThreshold = 0.70f;
		public const float AgeAbstainThreshold = 0.45f;

		private const float MinProb = 1e-6f;

		/// <summary>Returns calibrated 7-class race probabilities for a single observation, or null if FairFace did not run.</summary>
		public static float[]? ComputeObservationRaceProbabilities(FaceObservation obs)
		{
			if (obs.RaceLogits is not { Length: 7 }) return null;
			return FacePreprocessor.Softmax(obs.RaceLogits, RaceTemperature);
		}

		/// <summary>
		/// Returns calibrated 2-class canonical <c>[Female, Male]</c> gender probabilities for a single observation.
		/// When both FairFace and <c>genderage.onnx</c> logits are available, computes the calibrated
		/// log-linear ensemble (<c>0.74 * logP_FairFace + 0.26 * logP_GenderAge</c>, <c>T=0.78</c>).
		/// </summary>
		public static float[]? ComputeObservationGenderProbabilities(FaceObservation obs)
		{
			bool hasFf = obs.FairFaceGenderLogits is { Length: 2 };
			bool hasGa = obs.GenderAgeGenderLogits is { Length: 2 };

			if (hasFf && hasGa)
			{
				var pFf = FacePreprocessor.Softmax(obs.FairFaceGenderLogits!, FairFaceGenderTemperature);
				var pGa = FacePreprocessor.Softmax(obs.GenderAgeGenderLogits!, GenderAgeGenderTemperature);
				float w = GenderEnsembleFairFaceWeight;
				Span<float> logBlend = stackalloc float[2];
				logBlend[0] = (w * MathF.Log(MathF.Max(MinProb, pFf[0]))) + ((1f - w) * MathF.Log(MathF.Max(MinProb, pGa[0])));
				logBlend[1] = (w * MathF.Log(MathF.Max(MinProb, pFf[1]))) + ((1f - w) * MathF.Log(MathF.Max(MinProb, pGa[1])));
				return FacePreprocessor.Softmax(logBlend, GenderEnsembleTemperature);
			}

			if (hasFf)
			{
				return FacePreprocessor.Softmax(obs.FairFaceGenderLogits!, FairFaceGenderTemperature);
			}

			if (hasGa)
			{
				return FacePreprocessor.Softmax(obs.GenderAgeGenderLogits!, GenderAgeGenderTemperature);
			}

			return null;
		}

		/// <summary>
		/// Returns calibrated 9-bucket age probabilities and expected continuous age (years) for one observation.
		/// Uses FairFace's 9-bucket head when present (which outperformed both <c>genderage.onnx</c> alone and blends
		/// on <c>calibration_125</c>), falling back cleanly to a Gaussian prior around <c>genderage.onnx</c> years.
		/// </summary>
		public static (float[]? BucketProbabilities, float? ContinuousYears) ComputeObservationAgeEstimate(FaceObservation obs)
		{
			var labelSet = FaceModelLabelSet.FairFace;
			if (obs.FairFaceAgeLogits is { Length: 9 })
			{
				var probs = FacePreprocessor.Softmax(obs.FairFaceAgeLogits, FairFaceAgeTemperature);
				float expectedYears = 0f;
				for (int k = 0; k < 9; k++)
				{
					expectedYears += probs[k] * labelSet.AgeBucketMidpoints[k];
				}
				return (probs, expectedYears);
			}

			if (obs.GenderAgePredictedYears.HasValue && float.IsFinite(obs.GenderAgePredictedYears.Value))
			{
				float yrs = Math.Clamp(obs.GenderAgePredictedYears.Value, 1f, 100f);
				Span<float> raw = stackalloc float[9];
				for (int k = 0; k < 9; k++)
				{
					float diff = (yrs - labelSet.AgeBucketMidpoints[k]) / GenderAgeGaussianSigmaYears;
					raw[k] = -0.5f * diff * diff;
				}
				return (FacePreprocessor.Softmax(raw, GenderAgeGaussianTemperature), yrs);
			}

			if (obs.EstimatedAge.HasValue && obs.EstimatedAge.Value > 0)
			{
				return (null, obs.EstimatedAge.Value);
			}

			return (null, null);
		}

		/// <summary>
		/// Aggregates calibrated probabilities over a subject's good-quality faces using quality-weighted
		/// mean log-probabilities (log-opinion pooling), applying honest abstention below <paramref name="abstainThreshold"/>.
		/// </summary>
		public static CalibratedAttributeResult AggregateCategorical(
			IReadOnlyList<FaceObservation> subjectObservations,
			Func<FaceObservation, float[]?> probExtractor,
			IReadOnlyList<string> labels,
			float abstainThreshold,
			Func<FaceObservation, string?> legacyLabelExtractor)
		{
			if (subjectObservations.Count == 0)
			{
				return new CalibratedAttributeResult(null, 0f, false, Array.Empty<float>());
			}

			var goodObs = SelectAttributeObservations(subjectObservations);
			if (goodObs.Count == 0)
			{
				// Never fall back to low-quality faces; honestly report "uncertain" when no face passes the quality gate.
				return new CalibratedAttributeResult(
					Label: FaceModelLabelSet.UncertainLabel,
					Confidence: 0f,
					IsUncertain: true,
					Probabilities: Array.Empty<float>());
			}

			int numClasses = labels.Count;
			var weightedLogSums = new double[numClasses];
			double totalWeight = 0.0;
			int probCount = 0;

			foreach (var obs in goodObs)
			{
				var probs = probExtractor(obs);
				if (probs == null || probs.Length != numClasses) continue;
				double w = FaceTracklet.ComputeObservationWeight(obs);
				totalWeight += w;
				probCount++;
				for (int c = 0; c < numClasses; c++)
				{
					weightedLogSums[c] += w * Math.Log(Math.Max(MinProb, probs[c]));
				}
			}

			if (probCount > 0 && totalWeight > 0.0)
			{
				var meanLogProbs = new float[numClasses];
				for (int c = 0; c < numClasses; c++)
				{
					meanLogProbs[c] = (float)(weightedLogSums[c] / totalWeight);
				}

				var pooled = FacePreprocessor.Softmax(meanLogProbs, temperature: 1.0f);
				int bestIdx = ArgMax(pooled);
				float conf = bestIdx >= 0 ? pooled[bestIdx] : 0f;
				bool uncertain = conf < abstainThreshold;

				return new CalibratedAttributeResult(
					Label: uncertain ? FaceModelLabelSet.UncertainLabel : labels[bestIdx],
					Confidence: conf,
					IsUncertain: uncertain,
					Probabilities: pooled);
			}

			// Fallback for synthetic/legacy observations that carry string labels without ONNX logits.
			var votes = new Dictionary<string, (int Count, double Weight)>(StringComparer.OrdinalIgnoreCase);
			double sumVoteWeight = 0.0;
			foreach (var obs in goodObs)
			{
				var lbl = legacyLabelExtractor(obs);
				if (string.IsNullOrWhiteSpace(lbl) || lbl == "—") continue;
				double w = FaceTracklet.ComputeObservationWeight(obs);
				sumVoteWeight += w;
				if (votes.TryGetValue(lbl.Trim(), out var existing))
				{
					votes[lbl.Trim()] = (existing.Count + 1, existing.Weight + w);
				}
				else
				{
					votes[lbl.Trim()] = (1, w);
				}
			}

			if (votes.Count == 0)
			{
				return new CalibratedAttributeResult(null, 0f, false, Array.Empty<float>());
			}

			var winner = votes
				.OrderByDescending(kv => kv.Value.Weight)
				.ThenByDescending(kv => kv.Value.Count)
				.ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
				.First();
			float voteConf = sumVoteWeight > 0 ? (float)(winner.Value.Weight / sumVoteWeight) : 0f;
			return new CalibratedAttributeResult(winner.Key, voteConf, FaceModelLabelSet.IsUncertain(winner.Key), Array.Empty<float>());
		}

		/// <summary>
		/// Aggregates age across a subject's good-quality faces: computes quality-weighted mean log-probabilities
		/// over the 9 age buckets for calibrated confidence and abstention, and derives the age range from
		/// the pooled bucket CDF (central 80% interval, 10th..90th percentile) with confidence equal to the
		/// probability mass inside the reported range for all ONNX-analyzed observations (falling back to
		/// weighted quantiles only for legacy/synthetic observations that carry an integer age without logits).
		/// </summary>
		public static CalibratedAgeResult AggregateAge(IReadOnlyList<FaceObservation> subjectObservations)
		{
			if (subjectObservations.Count == 0)
			{
				return new CalibratedAgeResult(null, null, null, null, 0f, false, Array.Empty<float>());
			}

			var labelSet = FaceModelLabelSet.FairFace;
			var goodObs = SelectAttributeObservations(subjectObservations);
			if (goodObs.Count == 0)
			{
				// Never fall back to low-quality faces; emit "uncertain" when no face passes the quality gate.
				return new CalibratedAgeResult(
					MedianYears: null,
					IqrLowYears: null,
					IqrHighYears: null,
					BucketLabel: FaceModelLabelSet.UncertainLabel,
					Confidence: 0f,
					IsUncertain: true,
					BucketProbabilities: Array.Empty<float>());
			}

			int numBuckets = labelSet.AgeBuckets.Count;
			var weightedLogSums = new double[numBuckets];
			double probWeightSum = 0.0;
			int probCount = 0;

			var ageSamples = new List<(float Years, double Weight)>(goodObs.Count);

			foreach (var obs in goodObs)
			{
				var (probs, continuousYears) = ComputeObservationAgeEstimate(obs);
				double w = FaceTracklet.ComputeObservationWeight(obs);

				if (probs is { Length: 9 })
				{
					probWeightSum += w;
					probCount++;
					for (int k = 0; k < numBuckets; k++)
					{
						weightedLogSums[k] += w * Math.Log(Math.Max(MinProb, probs[k]));
					}
				}

				if (continuousYears.HasValue && continuousYears.Value > 0f)
				{
					ageSamples.Add((continuousYears.Value, w));
				}
			}

			if (probCount == 0 && ageSamples.Count == 0)
			{
				return new CalibratedAgeResult(null, null, null, null, 0f, false, Array.Empty<float>());
			}

			float[] pooledProbs = Array.Empty<float>();
			string? bucketLabel = null;
			float conf = 1.0f;
			bool uncertain = false;

			if (probCount > 0 && probWeightSum > 0.0)
			{
				var meanLog = new float[numBuckets];
				for (int k = 0; k < numBuckets; k++)
				{
					meanLog[k] = (float)(weightedLogSums[k] / probWeightSum);
				}

				pooledProbs = FacePreprocessor.Softmax(meanLog, temperature: 1.0f);
				int bestIdx = ArgMax(pooledProbs);
				conf = bestIdx >= 0 ? pooledProbs[bestIdx] : 0f;
				uncertain = conf < AgeAbstainThreshold;
				bucketLabel = uncertain ? FaceModelLabelSet.UncertainLabel : labelSet.AgeBuckets[bestIdx];
			}

			int medianYears;
			int iqrLow;
			int iqrHigh;

			if (pooledProbs.Length == numBuckets)
			{
				// Always derive the age range from the pooled 9-bucket CDF (central 80% interval: 10%..90%),
				// never from quantiles of per-frame means (which collapse on repeated identical frames).
				(iqrLow, medianYears, iqrHigh) = DistributionQuantiles(pooledProbs, labelSet.AgeBucketBounds, lowQuantile: 0.10, highQuantile: 0.90);
				if (!uncertain)
				{
					conf = ComputeIntervalProbabilityMass(pooledProbs, labelSet.AgeBucketBounds, iqrLow, iqrHigh);
				}
			}
			else if (ageSamples.Count >= 2)
			{
				medianYears = Math.Clamp((int)Math.Round(WeightedQuantile(ageSamples, 0.50)), 1, 100);
				iqrLow = Math.Clamp((int)Math.Floor(WeightedQuantile(ageSamples, 0.25)), 1, medianYears);
				iqrHigh = Math.Clamp((int)Math.Ceiling(WeightedQuantile(ageSamples, 0.75)), medianYears, 100);
			}
			else
			{
				int single = Math.Clamp((int)Math.Round(ageSamples[0].Years), 1, 100);
				medianYears = single;
				iqrLow = single;
				iqrHigh = single;
			}

			return new CalibratedAgeResult(
				MedianYears: medianYears,
				IqrLowYears: iqrLow,
				IqrHighYears: iqrHigh,
				BucketLabel: bucketLabel,
				Confidence: conf,
				IsUncertain: uncertain,
				BucketProbabilities: pooledProbs);
		}

		/// <summary>
		/// Computes a continuous weighted quantile (<paramref name="q"/> in [0, 1]) over (value, weight) samples
		/// using standard mid-rank linear interpolation.
		/// </summary>
		public static double WeightedQuantile(IReadOnlyList<(float Value, double Weight)> samples, double q)
		{
			if (samples.Count == 0) return 0.0;
			if (samples.Count == 1) return samples[0].Value;

			var sorted = samples.OrderBy(s => s.Value).ToList();
			double totalWeight = sorted.Sum(s => Math.Max(1e-6, s.Weight));
			double clampedQ = Math.Clamp(q, 0.0, 1.0);

			var midRanks = new double[sorted.Count];
			double cum = 0.0;
			for (int i = 0; i < sorted.Count; i++)
			{
				double w = Math.Max(1e-6, sorted[i].Weight);
				midRanks[i] = (cum + 0.5 * w) / totalWeight;
				cum += w;
			}

			if (clampedQ <= midRanks[0]) return sorted[0].Value;
			if (clampedQ >= midRanks[^1]) return sorted[^1].Value;

			for (int i = 1; i < sorted.Count; i++)
			{
				if (clampedQ <= midRanks[i])
				{
					double span = midRanks[i] - midRanks[i - 1];
					double t = span > 1e-12 ? (clampedQ - midRanks[i - 1]) / span : 0.5;
					return sorted[i - 1].Value + t * (sorted[i].Value - sorted[i - 1].Value);
				}
			}

			return sorted[^1].Value;
		}

		/// <summary>Derives low, median (50%), and high age bounds in years from a calibrated 9-bucket age distribution CDF.</summary>
		public static (int Low, int Median, int High) DistributionQuantiles(
			float[] probs,
			IReadOnlyList<(int Low, int High)> bounds,
			double lowQuantile = 0.10,
			double highQuantile = 0.90)
		{
			int low = SampleCdf(probs, bounds, lowQuantile);
			int med = SampleCdf(probs, bounds, 0.50);
			int high = SampleCdf(probs, bounds, highQuantile);
			med = Math.Clamp(med, 1, 100);
			low = Math.Clamp(low, 1, med);
			high = Math.Clamp(high, med, 100);
			return (low, med, high);
		}

		/// <summary>
		/// Computes the probability mass of <paramref name="probs"/> contained inside the inclusive integer age
		/// interval <c>[lowYears, highYears]</c> assuming uniform density over each contiguous bucket span <c>[Low, High + 1)</c>.
		/// </summary>
		public static float ComputeIntervalProbabilityMass(
			float[] probs,
			IReadOnlyList<(int Low, int High)> bounds,
			int lowYears,
			int highYears)
		{
			int n = Math.Min(probs.Length, bounds.Count);
			if (n == 0 || highYears < lowYears) return 0f;

			double rangeStart = lowYears;
			double rangeEnd = highYears + 1.0;
			double mass = 0.0;
			for (int i = 0; i < n; i++)
			{
				double p = Math.Max(0.0, probs[i]);
				if (p <= 0.0) continue;
				double bStart = bounds[i].Low;
				double bEnd = bounds[i].High + 1.0;
				double overlap = Math.Max(0.0, Math.Min(rangeEnd, bEnd) - Math.Max(rangeStart, bStart));
				double width = Math.Max(1.0, bEnd - bStart);
				mass += p * (overlap / width);
			}

			return Math.Clamp((float)mass, 0f, 1f);
		}

		private static int SampleCdf(float[] probs, IReadOnlyList<(int Low, int High)> bounds, double q)
		{
			double cum = 0.0;
			int n = Math.Min(probs.Length, bounds.Count);
			for (int i = 0; i < n; i++)
			{
				double p = Math.Max(0.0, probs[i]);
				if (cum + p >= q && p > 1e-9)
				{
					double frac = Math.Clamp((q - cum) / p, 0.0, 1.0);
					double val = bounds[i].Low + frac * ((bounds[i].High + 1.0) - bounds[i].Low);
					return (int)Math.Floor(val);
				}
				cum += p;
			}

			return n > 0 ? bounds[n - 1].High : 30;
		}

		private static IReadOnlyList<FaceObservation> SelectAttributeObservations(
			IReadOnlyList<FaceObservation> observations) =>
			observations.Where(o => o.IsGoodForAttributes).ToList();

		private static int ArgMax(float[] values)
		{
			if (values.Length == 0) return -1;
			int best = 0;
			for (int i = 1; i < values.Length; i++)
			{
				if (values[i] > values[best]) best = i;
			}

			return best;
		}
	}
}
