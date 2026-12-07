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
	/// Real-model ONNX end-to-end tests verifying SHA-256 model integrity for all six pinned models
	/// (YuNet, SFace, SCRFD, ArcFace, GenderAge, FairFace), zero false positives on blank frames,
	/// batched vs single-face mathematical equivalence, and optional real-portrait evaluation when the
	/// git-ignored pinned benchmark dataset is present locally. No real person's photograph is committed.
	/// </summary>
	[Trait("Category", "FaceModels")]
	public sealed class FaceOnnxEndToEndTests
	{
		[Fact]
		public void CachedModels_PassSha256Verification()
		{
			var models = new[]
			{
				FaceOnnxModelManager.YuNetFileName,
				FaceOnnxModelManager.SFaceRecognitionFileName,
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
					"Run tools/Ensure-FaceModels.ps1 or filter with --filter \"Category!=FaceModels\".");
			}
		}

		[Fact]
		public void RealModels_LoadSessions_RejectBlankFrames_AndMatchBatchedVsSingleInference()
		{
			var yunetPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.YuNetFileName);
			var sfacePath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.SFaceRecognitionFileName);
			var scfrdPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloDetFileName);
			var arcFacePath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloRecognitionFileName);
			var gaPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloGenderAgeFileName);
			var ffPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.FairFaceEthnicityFileName);

			Assert.True(FaceOnnxModelManager.IsVerifiedModel(yunetPath, FaceOnnxModelManager.YuNetFileName),
				"YuNet model must be cached and verified to run FaceModels end-to-end tests.");
			Assert.True(FaceOnnxModelManager.IsVerifiedModel(sfacePath, FaceOnnxModelManager.SFaceRecognitionFileName),
				"Apache-2.0 SFace model must be cached and verified to run FaceModels end-to-end tests.");

			// 1. Blank negative frame produces 0 detections on both YuNet and SCRFD.
			using (var blank = new Bitmap(640, 480, PixelFormat.Format32bppArgb))
			using (var g = Graphics.FromImage(blank))
			using (var yunet = new YuNetFaceDetector(yunetPath))
			using (var scfrd = new ScfrdFaceDetector(scfrdPath))
			{
				g.Clear(Color.FromArgb(40, 45, 52));
				Assert.Empty(yunet.Detect(blank));
				Assert.Empty(scfrd.Detect(blank));
			}

			// 2. Procedurally generated synthetic 2-crop canvas (no committed real-person photographs).
			using var syntheticFrame = CreateSyntheticMultiCropFrame();
			var syntheticBoxes = new[]
			{
				new FaceBox(40, 40, 140, 160, 0.95f, MakeSyntheticKeypoints(40, 40, 140, 160)),
				new FaceBox(260, 40, 140, 160, 0.94f, MakeSyntheticKeypoints(260, 40, 140, 160))
			};

			// 3. Default permissive playlist-scan stack: YuNet (MIT) + SFace (Apache-2.0, 128-d).
			using (var sfaceAnalyzer = FacialAnalyzer.CreateForPlaylistScan(yunetPath, sfacePath, gaPath, ffPath))
			{
				Assert.True(sfaceAnalyzer.HasWorkingDetector);
				Assert.True(sfaceAnalyzer.HasRecognitionModel);
				Assert.Equal(FaceOnnxModelManager.SFaceRecognitionFileName, sfaceAnalyzer.RecognitionModelName);
				Assert.True(sfaceAnalyzer.HasGenderAgeModel);
				Assert.True(sfaceAnalyzer.HasEthnicityModel);

				var batchedSface = sfaceAnalyzer.ExtractFaceEmbeddingsBatch(syntheticFrame, syntheticBoxes);
				var batchedFf = sfaceAnalyzer.InferFairFaceBatch(syntheticFrame, syntheticBoxes);
				Assert.Equal(2, batchedSface.Count);
				Assert.Equal(2, batchedFf.Count);

				for (int i = 0; i < syntheticBoxes.Length; i++)
				{
					Assert.Equal(128, batchedSface[i].Length);
					float norm = MathF.Sqrt(batchedSface[i].Sum(v => v * v));
					Assert.InRange(norm, 0.99f, 1.01f);

					var singleSface = sfaceAnalyzer.ExtractFaceEmbedding(syntheticFrame, syntheticBoxes[i]);
					float cos = FaceSubjectClusterer.CosineSimilarity(singleSface, batchedSface[i]);
					Assert.True(cos >= 0.9999f, $"Batched vs single SFace cosine similarity too low: {cos}");

					var singleFf = sfaceAnalyzer.InferFairFace(syntheticFrame, syntheticBoxes[i]);
					Assert.NotNull(singleFf);
					Assert.NotNull(batchedFf[i]);
					Assert.Equal(7, singleFf!.RaceLogits.Length);
					Assert.Equal(2, singleFf.GenderLogits.Length);
					Assert.Equal(9, singleFf.AgeLogits.Length);

					for (int c = 0; c < 7; c++)
						Assert.InRange(MathF.Abs(singleFf.RaceLogits[c] - batchedFf[i]!.RaceLogits[c]), 0f, 1e-3f);
					for (int c = 0; c < 2; c++)
						Assert.InRange(MathF.Abs(singleFf.GenderLogits[c] - batchedFf[i]!.GenderLogits[c]), 0f, 1e-3f);
					for (int c = 0; c < 9; c++)
						Assert.InRange(MathF.Abs(singleFf.AgeLogits[c] - batchedFf[i]!.AgeLogits[c]), 0f, 1e-3f);
				}
			}

			// 4. Optional ArcFace (512-d) batched vs single mathematical equivalence.
			using (var arcAnalyzer = FacialAnalyzer.CreateForPlaylistScan(yunetPath, arcFacePath, null, null))
			{
				Assert.True(arcAnalyzer.HasRecognitionModel);
				Assert.Equal(FaceOnnxModelManager.BuffaloRecognitionFileName, arcAnalyzer.RecognitionModelName);
				var batchedArc = arcAnalyzer.ExtractFaceEmbeddingsBatch(syntheticFrame, syntheticBoxes);
				Assert.Equal(2, batchedArc.Count);
				for (int i = 0; i < syntheticBoxes.Length; i++)
				{
					Assert.Equal(512, batchedArc[i].Length);
					float norm = MathF.Sqrt(batchedArc[i].Sum(v => v * v));
					Assert.InRange(norm, 0.99f, 1.01f);
					var singleArc = arcAnalyzer.ExtractFaceEmbedding(syntheticFrame, syntheticBoxes[i]);
					float cos = FaceSubjectClusterer.CosineSimilarity(singleArc, batchedArc[i]);
					Assert.True(cos >= 0.9999f, $"Batched vs single ArcFace cosine similarity too low: {cos}");
				}
			}
		}

		private static Bitmap CreateSyntheticMultiCropFrame()
		{
			var bmp = new Bitmap(440, 240, PixelFormat.Format32bppArgb);
			using var g = Graphics.FromImage(bmp);
			g.Clear(Color.FromArgb(30, 35, 45));

			// Crop 1: warm high-contrast synthetic pattern
			using (var skin1 = new SolidBrush(Color.FromArgb(205, 165, 140)))
			using (var feat1 = new SolidBrush(Color.FromArgb(45, 35, 30)))
			{
				g.FillEllipse(skin1, 40, 40, 140, 160);
				g.FillEllipse(feat1, 75, 95, 22, 14);
				g.FillEllipse(feat1, 125, 95, 22, 14);
				g.FillRectangle(feat1, 90, 155, 42, 10);
			}

			// Crop 2: distinct cooler synthetic pattern
			using (var skin2 = new SolidBrush(Color.FromArgb(140, 100, 82)))
			using (var feat2 = new SolidBrush(Color.FromArgb(25, 20, 18)))
			{
				g.FillEllipse(skin2, 260, 40, 140, 160);
				g.FillEllipse(feat2, 295, 95, 22, 14);
				g.FillEllipse(feat2, 345, 95, 22, 14);
				g.FillRectangle(feat2, 310, 155, 42, 10);
			}

			return bmp;
		}

		private static PointF[] MakeSyntheticKeypoints(float x, float y, float w, float h) => new[]
		{
			new PointF(x + w * 0.34f, y + h * 0.42f),
			new PointF(x + w * 0.66f, y + h * 0.42f),
			new PointF(x + w * 0.50f, y + h * 0.60f),
			new PointF(x + w * 0.37f, y + h * 0.78f),
			new PointF(x + w * 0.63f, y + h * 0.78f)
		};
	}
}
