using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>
	/// Real-model ONNX end-to-end tests verifying SHA-256 model integrity, YuNet &amp; SCRFD detection,
	/// batched vs single-face ArcFace &amp; FairFace equivalence, calibrated probabilities, and multi-subject
	/// clustering using two CC-BY-4.0 FairFace validation portraits.
	/// </summary>
	[Trait("Category", "FaceModels")]
	public sealed class FaceOnnxEndToEndTests
	{
		private static string SampleAPath => Path.Combine(AppContext.BaseDirectory, "TestData", "sample_adult_a.jpg");
		private static string SampleBPath => Path.Combine(AppContext.BaseDirectory, "TestData", "sample_adult_b.jpg");

		[Fact]
		public void CachedModels_PassSha256Verification()
		{
			var models = new[]
			{
				FaceOnnxModelManager.YuNetFileName,
				FaceOnnxModelManager.BuffaloDetFileName,
				FaceOnnxModelManager.BuffaloRecognitionFileName,
				FaceOnnxModelManager.BuffaloGenderAgeFileName,
				FaceOnnxModelManager.FairFaceEthnicityFileName
			};

			foreach (var name in models)
			{
				var path = FaceOnnxModelManager.GetModelPath(name);
				Assert.True(
					FaceOnnxModelManager.IsVerifiedModel(path, name),
					$"Expected SHA-256 verified ONNX model '{name}' at '{path}'. " +
					"Download/cache models or run with --filter \"Category!=FaceModels\".");
			}
		}

		[Fact]
		public void RealModels_DetectAlignBatchEmbedCalibrateAndClusterEndToEnd()
		{
			Assert.True(File.Exists(SampleAPath), $"Missing test fixture: {SampleAPath}");
			Assert.True(File.Exists(SampleBPath), $"Missing test fixture: {SampleBPath}");

			var yunetPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.YuNetFileName);
			var scfrdPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloDetFileName);
			var recPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloRecognitionFileName);
			var gaPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloGenderAgeFileName);
			var ffPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.FairFaceEthnicityFileName);

			Assert.True(FaceOnnxModelManager.IsVerifiedModel(yunetPath, FaceOnnxModelManager.YuNetFileName),
				"YuNet model must be cached and verified to run FaceModels end-to-end tests.");

			using var bmpA = new Bitmap(SampleAPath);
			using var bmpB = new Bitmap(SampleBPath);

			// Build a 2-person side-by-side frame (896x448) to exercise real multi-face detection & ONNX batching.
			using var sideBySide = new Bitmap(bmpA.Width + bmpB.Width, Math.Max(bmpA.Height, bmpB.Height), PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(sideBySide))
			{
				g.Clear(Color.Black);
				g.DrawImage(bmpA, 0, 0, bmpA.Width, bmpA.Height);
				g.DrawImage(bmpB, bmpA.Width, 0, bmpB.Width, bmpB.Height);
			}

			// 1. Blank negative frame produces 0 detections on YuNet.
			using (var blank = new Bitmap(640, 480, PixelFormat.Format32bppArgb))
			using (var g = Graphics.FromImage(blank))
			using (var yunet = new YuNetFaceDetector(yunetPath))
			{
				g.Clear(Color.FromArgb(40, 45, 52));
				Assert.Empty(yunet.Detect(blank));
			}

			// 2. SCRFD offline fallback detector detects both faces on side-by-side frame.
			using (var scfrd = new ScfrdFaceDetector(scfrdPath))
			{
				var scfrdBoxes = scfrd.Detect(sideBySide);
				Assert.Equal(2, scfrdBoxes.Count);
			}

			// 3. Full FacialAnalyzer with YuNet + ArcFace + GenderAge + FairFace.
			using var analyzer = new FacialAnalyzer();
			analyzer.LoadDetector(yunetPath);
			analyzer.LoadRecognitionModel(recPath);
			analyzer.LoadGenderAgeModel(gaPath);
			analyzer.LoadEthnicityModel(ffPath);

			Assert.True(analyzer.HasWorkingDetector);
			Assert.True(analyzer.HasRecognitionModel);
			Assert.True(analyzer.HasGenderAgeModel);
			Assert.True(analyzer.HasEthnicityModel);

			var obsFrame0 = analyzer.AnalyzeFrameForScan(sideBySide, frameIndex: 0, timestampMs: 1000, extractEmbedding: true, estimateAgeGender: true, estimateRace: true);
			Assert.Equal(2, obsFrame0.Count);

			foreach (var obs in obsFrame0)
			{
				Assert.True(obs.Confidence >= 0.70f);
				Assert.Equal(5, obs.Box.Keypoints.Length);
				Assert.Equal(512, obs.Embedding.Length);
				float norm = MathF.Sqrt(obs.Embedding.Sum(v => v * v));
				Assert.InRange(norm, 0.99f, 1.01f);
				Assert.NotNull(obs.RaceLogits);
				Assert.Equal(7, obs.RaceLogits!.Length);
				Assert.NotNull(obs.FairFaceGenderLogits);
				Assert.Equal(2, obs.FairFaceGenderLogits!.Length);
				Assert.NotNull(obs.FairFaceAgeLogits);
				Assert.Equal(9, obs.FairFaceAgeLogits!.Length);
				Assert.NotNull(obs.GenderAgeGenderLogits);
				Assert.Equal(2, obs.GenderAgeGenderLogits!.Length);

				var genderProbs = FaceAttributeAggregator.ComputeObservationGenderProbabilities(obs);
				Assert.NotNull(genderProbs);
				Assert.InRange(genderProbs!.Sum(), 0.999f, 1.001f);

				var raceProbs = FaceAttributeAggregator.ComputeObservationRaceProbabilities(obs);
				Assert.NotNull(raceProbs);
				Assert.InRange(raceProbs!.Sum(), 0.999f, 1.001f);
			}

			// 4. Verify batched ArcFace & FairFace ONNX inference matches single-face inference mathematically.
			var boxes = obsFrame0.Select(o => o.Box).ToList();
			var batchedEmbs = analyzer.ExtractFaceEmbeddingsBatch(sideBySide, boxes);
			var batchedFf = analyzer.InferFairFaceBatch(sideBySide, boxes);
			Assert.Equal(2, batchedEmbs.Count);
			Assert.Equal(2, batchedFf.Count);

			for (int i = 0; i < boxes.Count; i++)
			{
				var singleEmb = analyzer.ExtractFaceEmbedding(sideBySide, boxes[i]);
				float cos = FaceSubjectClusterer.CosineSimilarity(singleEmb, batchedEmbs[i]);
				Assert.True(cos >= 0.9999f, $"Batched vs single ArcFace cosine similarity too low: {cos}");

				var singleFf = analyzer.InferFairFace(sideBySide, boxes[i]);
				Assert.NotNull(singleFf);
				Assert.NotNull(batchedFf[i]);
				for (int c = 0; c < 7; c++)
				{
					Assert.InRange(MathF.Abs(singleFf!.RaceLogits[c] - batchedFf[i]!.RaceLogits[c]), 0f, 1e-3f);
				}
				for (int c = 0; c < 2; c++)
				{
					Assert.InRange(MathF.Abs(singleFf!.GenderLogits[c] - batchedFf[i]!.GenderLogits[c]), 0f, 1e-3f);
				}
				for (int c = 0; c < 9; c++)
				{
					Assert.InRange(MathF.Abs(singleFf!.AgeLogits[c] - batchedFf[i]!.AgeLogits[c]), 0f, 1e-3f);
				}
			}

			// 5. Repeat person A alone (shot 1) and person B alone (shot 2) -> clusterer must merge cleanly into 2 subjects!
			var obsA = analyzer.AnalyzeFrameForScan(bmpA, frameIndex: 1, timestampMs: 4000, extractEmbedding: true, estimateAgeGender: true, estimateRace: true);
			var obsB = analyzer.AnalyzeFrameForScan(bmpB, frameIndex: 2, timestampMs: 8000, extractEmbedding: true, estimateAgeGender: true, estimateRace: true);
			Assert.Single(obsA);
			Assert.Single(obsB);

			var allObs = new List<FaceObservation>();
			allObs.AddRange(obsFrame0.Select(o => WithShot(o, 0)));
			allObs.AddRange(obsA.Select(o => WithShot(o, 1)));
			allObs.AddRange(obsB.Select(o => WithShot(o, 2)));

			var subjects = FaceSubjectClusterer.Cluster(allObs);
			Assert.Equal(2, subjects.Count);
			Assert.All(subjects, s =>
			{
				Assert.Equal(2, s.AppearanceCount);
				Assert.False(string.IsNullOrWhiteSpace(s.Gender));
				Assert.False(string.IsNullOrWhiteSpace(s.Race));
				Assert.True(s.EstimatedAge.HasValue || s.AgeUncertain);
			});
		}

		private static FaceObservation WithShot(FaceObservation o, int shotId) => new()
		{
			FrameIndex = o.FrameIndex,
			ShotId = shotId,
			TimestampMs = o.TimestampMs,
			Confidence = o.Confidence,
			Box = o.Box,
			QualityScore = o.QualityScore,
			IsGoodForAttributes = o.IsGoodForAttributes,
			Embedding = o.Embedding,
			EstimatedAge = o.EstimatedAge,
			AgeBucket = o.AgeBucket,
			AgeConfidence = o.AgeConfidence,
			Gender = o.Gender,
			GenderConfidence = o.GenderConfidence,
			Race = o.Race,
			RaceConfidence = o.RaceConfidence,
			RaceLogits = o.RaceLogits,
			GenderAgeGenderLogits = o.GenderAgeGenderLogits,
			GenderAgePredictedYears = o.GenderAgePredictedYears,
			FairFaceGenderLogits = o.FairFaceGenderLogits,
			FairFaceAgeLogits = o.FairFaceAgeLogits
		};
	}
}
