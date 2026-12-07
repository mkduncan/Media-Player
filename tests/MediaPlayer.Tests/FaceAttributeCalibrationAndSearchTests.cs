using System;
using System.Collections.Generic;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class FaceAttributeCalibrationAndSearchTests
	{
		// ----------------------------------------------------------------
		// Versioned label sets & scan-hash binding
		// ----------------------------------------------------------------

		[Fact]
		public void LabelSet_BindsToPinnedModelsAndChangesScanHashOnDetectorChange()
		{
			var sigYuNet = FaceModelLabelSet.BuildVersionSignature(true, true, FaceOnnxModelManager.YuNetFileName);
			var sigScfrd = FaceModelLabelSet.BuildVersionSignature(true, true, FaceOnnxModelManager.BuffaloDetFileName);

			Assert.Contains(FaceModelLabelSet.CurrentSchemaVersion, sigYuNet, StringComparison.Ordinal);
			Assert.NotEqual(sigYuNet, sigScfrd);

			var hashYuNet = FaceScanMetadata.ComputeScanHash("filehash1", new FaceScanOptions(true, true, DetectorModelName: FaceOnnxModelManager.YuNetFileName));
			var hashScfrd = FaceScanMetadata.ComputeScanHash("filehash1", new FaceScanOptions(true, true, DetectorModelName: FaceOnnxModelManager.BuffaloDetFileName));
			Assert.NotEqual(hashYuNet, hashScfrd);
		}

		[Fact]
		public void LabelSet_SupportsLegacyAndCanonicalRaceSpellingsBidirectionally()
		{
			Assert.True(FaceModelLabelSet.RaceMatchesQuery("Southeast Asian", "SE Asian"));
			Assert.True(FaceModelLabelSet.RaceMatchesQuery("SE Asian", "Southeast Asian"));
			Assert.True(FaceModelLabelSet.RaceMatchesQuery("Latino/Hispanic", "Latino_Hispanic"));
			Assert.True(FaceModelLabelSet.RaceMatchesQuery("Latino_Hispanic", "Latino/Hispanic"));
			Assert.True(FaceModelLabelSet.RaceMatchesQuery("Latino/Hispanic", "Hispanic"));
			Assert.True(FaceModelLabelSet.RaceMatchesQuery("East Asian", "Asian"));
			Assert.False(FaceModelLabelSet.RaceMatchesQuery("uncertain", "Asian"));
			Assert.True(FaceModelLabelSet.RaceMatchesQuery("uncertain", "uncertain"));
		}

		// ----------------------------------------------------------------
		// Quality-weighted mean log-probability pooling, ensemble, & abstention
		// ----------------------------------------------------------------

		[Fact]
		public void AggregateCategorical_LogProbPoolingRespectsConfidenceAndQuality()
		{
			// 2 weak ambiguous votes slightly favoring White vs 2 strong crisp votes favoring East Asian.
			var observations = new[]
			{
				new FaceObservation { Confidence = 0.70f, QualityScore = 0.45f, IsGoodForAttributes = true, RaceLogits = new[] { 0.4f, 0f, 0f, 0.2f, 0f, 0f, 0f } },
				new FaceObservation { Confidence = 0.70f, QualityScore = 0.45f, IsGoodForAttributes = true, RaceLogits = new[] { 0.4f, 0f, 0f, 0.2f, 0f, 0f, 0f } },
				new FaceObservation { Confidence = 0.96f, QualityScore = 0.92f, IsGoodForAttributes = true, RaceLogits = new[] { -1.5f, -2f, -2f, 3.8f, -1f, -2f, -2f } },
				new FaceObservation { Confidence = 0.95f, QualityScore = 0.90f, IsGoodForAttributes = true, RaceLogits = new[] { -1.4f, -2f, -2f, 3.6f, -1f, -2f, -2f } }
			};

			var result = FaceAttributeAggregator.AggregateCategorical(
				observations,
				FaceAttributeAggregator.ComputeObservationRaceProbabilities,
				FaceModelLabelSet.FairFace.RaceLabels,
				FaceAttributeAggregator.RaceAbstainThreshold,
				o => o.Race);

			Assert.Equal("East Asian", result.Label);
			Assert.False(result.IsUncertain);
			Assert.True(result.Confidence > 0.75f);
		}

		[Fact]
		public void AggregateCategorical_AbstainsAsUncertainBelowThreshold()
		{
			// Nearly uniform 7-class logits -> calibrated confidence ~0.18 < 0.50 -> must abstain as "uncertain".
			var ambiguous = new[]
			{
				new FaceObservation { Confidence = 0.90f, QualityScore = 0.85f, IsGoodForAttributes = true, RaceLogits = new[] { 0.3f, 0.2f, 0.1f, 0.0f, 0.1f, 0.2f, 0.1f } }
			};

			var result = FaceAttributeAggregator.AggregateCategorical(
				ambiguous,
				FaceAttributeAggregator.ComputeObservationRaceProbabilities,
				FaceModelLabelSet.FairFace.RaceLabels,
				FaceAttributeAggregator.RaceAbstainThreshold,
				o => o.Race);

			Assert.True(result.IsUncertain);
			Assert.Equal(FaceModelLabelSet.UncertainLabel, result.Label);
			Assert.InRange(result.Confidence, 0.10f, 0.49f);
		}

		[Fact]
		public void GenderEnsemble_CombinesFairFaceAndGenderAgeCalibratedLogProbs()
		{
			// FairFace strongly favors Female (+3.5 vs -3.5); GenderAge mildly favors Male (-0.3 vs +0.3).
			// Weighted calibrated ensemble (0.72 FairFace / 0.28 GenderAge) should decisively pick Female.
			var obs = new FaceObservation
			{
				Confidence = 0.95f,
				QualityScore = 0.90f,
				FairFaceGenderLogits = new[] { 3.5f, -3.5f },
				GenderAgeGenderLogits = new[] { -0.3f, 0.3f }
			};

			var probs = FaceAttributeAggregator.ComputeObservationGenderProbabilities(obs);
			Assert.NotNull(probs);
			Assert.Equal(2, probs!.Length);
			Assert.Equal(1.0f, probs[0] + probs[1], precision: 5);
			Assert.True(probs[0] > 0.90f, $"Expected Female prob >0.90, got {probs[0]:F3}");
		}

		[Fact]
		public void AggregateAge_DerivesRangeFromPooledBucketCdfAndIgnoresLowQualityOutliers()
		{
			// Single-frame FairFace distribution centered on 30-39 bucket -> honest central 80% CDF range.
			var logits30s = new[] { -5f, -5f, -3f, 0.5f, 3.2f, 0.6f, -2f, -4f, -5f };
			var singleObs = new[]
			{
				new FaceObservation
				{
					Confidence = 0.92f,
					QualityScore = 0.88f,
					IsGoodForAttributes = true,
					FairFaceAgeLogits = logits30s
				}
			};

			var singleAge = FaceAttributeAggregator.AggregateAge(singleObs);
			Assert.False(singleAge.IsUncertain);
			Assert.Equal("30-39", singleAge.BucketLabel);
			Assert.NotNull(singleAge.MedianYears);
			Assert.NotNull(singleAge.IqrLowYears);
			Assert.NotNull(singleAge.IqrHighYears);
			Assert.True(singleAge.IqrLowYears < singleAge.IqrHighYears);
			Assert.InRange(singleAge.MedianYears!.Value, 30, 39);
			Assert.True(singleAge.Confidence >= 0.78f, $"Expected central-80% interval probability mass >= 0.78, got {singleAge.Confidence:F3}");

			// 20 identical frames must yield the EXACT same range as 1 frame (never collapsing via per-frame means).
			var twentyIdentical = new FaceObservation[20];
			for (int i = 0; i < 20; i++)
			{
				twentyIdentical[i] = new FaceObservation
				{
					Confidence = 0.92f,
					QualityScore = 0.88f,
					IsGoodForAttributes = true,
					FairFaceAgeLogits = logits30s
				};
			}

			var twentyAge = FaceAttributeAggregator.AggregateAge(twentyIdentical);
			Assert.Equal(singleAge.IqrLowYears, twentyAge.IqrLowYears);
			Assert.Equal(singleAge.MedianYears, twentyAge.MedianYears);
			Assert.Equal(singleAge.IqrHighYears, twentyAge.IqrHighYears);
			Assert.Equal(singleAge.Confidence, twentyAge.Confidence, precision: 4);

			// Multi-frame observations with a low-quality extreme outlier: outlier is excluded from the pooled CDF.
			var multiObs = new[]
			{
				new FaceObservation { Confidence = 0.92f, QualityScore = 0.90f, IsGoodForAttributes = true, GenderAgePredictedYears = 28f },
				new FaceObservation { Confidence = 0.94f, QualityScore = 0.92f, IsGoodForAttributes = true, GenderAgePredictedYears = 30f },
				new FaceObservation { Confidence = 0.91f, QualityScore = 0.88f, IsGoodForAttributes = true, GenderAgePredictedYears = 32f },
				new FaceObservation { Confidence = 0.93f, QualityScore = 0.89f, IsGoodForAttributes = true, GenderAgePredictedYears = 34f },
				new FaceObservation { Confidence = 0.60f, QualityScore = 0.15f, IsGoodForAttributes = false, GenderAgePredictedYears = 75f }
			};

			var multiAge = FaceAttributeAggregator.AggregateAge(multiObs);
			Assert.InRange(multiAge.MedianYears!.Value, 28, 36);
			Assert.True(multiAge.IqrLowYears < multiAge.MedianYears);
			Assert.True(multiAge.IqrHighYears > multiAge.MedianYears);
			Assert.True(multiAge.IqrHighYears < 55, $"Low-quality age-75 outlier must not pull high bound to {multiAge.IqrHighYears}");
		}

		// ----------------------------------------------------------------
		// Search semantics: confident default, uncertain queries, age ranges, legacy labels
		// ----------------------------------------------------------------

		[Fact]
		public void Search_MatchesConfidentByDefault_SupportsUncertainAgeRangesAndLegacyLabels()
		{
			var confidentVideo = new VideoFileInfo
			{
				FilePath = @"C:\Videos\confident.mp4",
				Filename = "confident.mp4",
				Metadata = new Dictionary<string, string>()
			};
			FaceScanMetadata.ApplyScanResult(
				confidentVideo.Metadata,
				"h1",
				new FaceScanOptions(true, true),
				new VideoFaceScanResult
				{
					SampledFrameCount = 10,
					Subjects = new[]
					{
						new ClassifiedFaceSubject
						{
							SubjectId = 1,
							AppearanceCount = 6,
							EstimatedAge = 32,
							AgeMin = 28,
							AgeMax = 36,
							AgeBucket = "30-39",
							AgeConfidence = 0.71f,
							Gender = "Female",
							GenderConfidence = 0.96f,
							Race = "Southeast Asian",
							RaceConfidence = 0.82f
						}
					}
				});

			var uncertainVideo = new VideoFileInfo
			{
				FilePath = @"C:\Videos\uncertain.mp4",
				Filename = "uncertain.mp4",
				Metadata = new Dictionary<string, string>()
			};
			FaceScanMetadata.ApplyScanResult(
				uncertainVideo.Metadata,
				"h2",
				new FaceScanOptions(true, true),
				new VideoFaceScanResult
				{
					SampledFrameCount = 6,
					Subjects = new[]
					{
						new ClassifiedFaceSubject
						{
							SubjectId = 1,
							AppearanceCount = 2,
							EstimatedAge = 30,
							AgeMin = 22,
							AgeMax = 40,
							AgeBucket = "uncertain",
							AgeConfidence = 0.34f,
							AgeUncertain = true,
							Gender = "uncertain",
							GenderConfidence = 0.58f,
							GenderUncertain = true,
							Race = "uncertain",
							RaceConfidence = 0.39f,
							RaceUncertain = true
						}
					}
				});

			// Legacy v1.1 video with old "SE Asian" and single-integer age tag
			var legacyVideo = new VideoFileInfo
			{
				FilePath = @"C:\Videos\legacy.mp4",
				Filename = "legacy.mp4",
				Metadata = new Dictionary<string, string>
				{
					[FaceScanMetadata.SubjectsCountKey] = "1",
					[FaceScanMetadata.AgesKey] = "31",
					[FaceScanMetadata.GendersKey] = "Female",
					[FaceScanMetadata.RacesKey] = "SE Asian"
				}
			};

			// 1. Confident default: confident matches normal queries; uncertain does NOT match confident queries.
			Assert.True(PlaylistColumns.MatchesFilter(confidentVideo, "gender:female", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(uncertainVideo, "gender:female", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(uncertainVideo, "race:Southeast Asian", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(uncertainVideo, "age:25-40", PlaylistFilterField.All));

			// 2. Explicit uncertain & include:uncertain modifier.
			Assert.True(PlaylistColumns.MatchesFilter(uncertainVideo, "gender:uncertain", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(uncertainVideo, "race:uncertain", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(uncertainVideo, "age:uncertain", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(confidentVideo, "race:uncertain", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(uncertainVideo, "gender:female include:uncertain", PlaylistFilterField.All));

			// 3. Age range overlap matching (subject IQR 28-36 overlaps 25-30 and 35-45, not 40-50).
			Assert.True(PlaylistColumns.MatchesFilter(confidentVideo, "age:25-30", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(confidentVideo, "age:35-45", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(confidentVideo, "age:40-50", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(legacyVideo, "age:25-40", PlaylistFilterField.All));

			// 4. Backward-compatible race aliases ("SE Asian" <-> "Southeast Asian").
			Assert.True(PlaylistColumns.MatchesFilter(confidentVideo, "race:SE Asian", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(legacyVideo, "race:Southeast Asian", PlaylistFilterField.All));
			Assert.Contains("[96%]", confidentVideo.Metadata[FaceScanMetadata.SubjectsSummaryKey]);
			Assert.Contains("Age 28-36", confidentVideo.Metadata[FaceScanMetadata.SubjectsSummaryKey]);
			Assert.Contains("uncertain", uncertainVideo.Metadata[FaceScanMetadata.SubjectsSummaryKey]);
		}
	}
}
