using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Microsoft.ML.OnnxRuntime.Tensors;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class FacePreprocessingGoldenTests
	{
		private static Bitmap CreateSolidBitmap(int width, int height, Color color)
		{
			var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
			using var g = Graphics.FromImage(bmp);
			g.Clear(color);
			return bmp;
		}

		// ----------------------------------------------------------------
		// SCRFD (det_10g.onnx) preprocessing & un-mapping
		// ----------------------------------------------------------------

		[Fact]
		public void ScfrdTensor_LandscapeImage_UsesRgbOrderTopLeftResizeAndZeroPadding()
		{
			// Distinct R, G, B values prove RGB (not BGR) channel ordering.
			using var src = CreateSolidBitmap(1280, 720, Color.FromArgb(255, 200, 100, 50));

			var tensor = FacePreprocessor.BuildScfrdTensor(src, 640, out var info, stripLetterbox: false);

			Assert.Equal(new[] { 1, 3, 640, 640 }, tensor.Dimensions.ToArray());
			Assert.Equal(640, info.ResizedWidth);
			Assert.Equal(360, info.ResizedHeight);
			Assert.Equal(0.5f, info.ScaleX, precision: 5);
			Assert.Equal(0.5f, info.ScaleY, precision: 5);

			// Independent literal golden values for RGB=(200, 100, 50) under (px - 127.5) / 128.0:
			// R=0.56640625, G=-0.21484375, B=-0.60546875; zero-pad=-0.99609375.
			Assert.Equal(0.56640625f, tensor[0, 0, 100, 100], precision: 4);
			Assert.Equal(-0.21484375f, tensor[0, 1, 100, 100], precision: 4);
			Assert.Equal(-0.60546875f, tensor[0, 2, 100, 100], precision: 4);

			Assert.Equal(-0.99609375f, tensor[0, 0, 400, 100], precision: 5);
			Assert.Equal(-0.99609375f, tensor[0, 1, 400, 100], precision: 5);
			Assert.Equal(-0.99609375f, tensor[0, 2, 400, 100], precision: 5);
		}

		[Fact]
		public void ScfrdTensor_PortraitImage_PadsRightSideWithZero()
		{
			using var src = CreateSolidBitmap(720, 1280, Color.FromArgb(255, 64, 192, 128));

			var tensor = FacePreprocessor.BuildScfrdTensor(src, 640, out var info, stripLetterbox: false);

			Assert.Equal(360, info.ResizedWidth);
			Assert.Equal(640, info.ResizedHeight);
			Assert.Equal(-0.49609375f, tensor[0, 0, 200, 100], precision: 4);
			Assert.Equal(0.50390625f, tensor[0, 1, 200, 100], precision: 4);
			Assert.Equal(0.00390625f, tensor[0, 2, 200, 100], precision: 4);

			Assert.Equal(-0.99609375f, tensor[0, 0, 200, 400], precision: 5);
			Assert.Equal(-0.99609375f, tensor[0, 1, 200, 400], precision: 5);
			Assert.Equal(-0.99609375f, tensor[0, 2, 200, 400], precision: 5);
		}

		[Fact]
		public void ScfrdTensor_SmallTightCrop_IsZeroPaddedWithoutUpscaling()
		{
			using var src = CreateSolidBitmap(224, 224, Color.FromArgb(255, 160, 120, 80));

			var tensor = FacePreprocessor.BuildScfrdTensor(src, 640, out var info, stripLetterbox: false);

			Assert.Equal(224, info.ResizedWidth);
			Assert.Equal(224, info.ResizedHeight);
			Assert.Equal(1.0f, info.ScaleX, precision: 5);
			Assert.Equal(1.0f, info.ScaleY, precision: 5);
			Assert.Equal(0.25390625f, tensor[0, 0, 100, 100], precision: 4);
			Assert.Equal(-0.99609375f, tensor[0, 0, 300, 300], precision: 5);
		}

		[Fact]
		public void ScfrdLetterbox_UnmapBoxAndKeypoints_RoundTripsWithAndWithoutCropOffset()
		{
			// 960x720 letterboxed frame with 90px top/bottom bars -> active region (0, 90, 960, 540).
			var info = FacePreprocessor.ComputeScfrdLetterbox(
				sourceWidth: 960,
				sourceHeight: 720,
				targetSize: 640,
				contentRect: new Rectangle(0, 90, 960, 540));

			Assert.Equal(640, info.ResizedWidth);
			Assert.Equal(360, info.ResizedHeight);
			Assert.Equal(640f / 960f, info.ScaleX, precision: 5);
			Assert.Equal(360f / 540f, info.ScaleY, precision: 5);

			// A box in model space at (200, 60, 120, 160) should map to (300, 90+90=180, 180, 240) in source space.
			var unmapped = info.UnmapBox(new RectangleF(200f, 60f, 120f, 160f));
			Assert.Equal(300f, unmapped.X, precision: 2);
			Assert.Equal(180f, unmapped.Y, precision: 2);
			Assert.Equal(180f, unmapped.Width, precision: 2);
			Assert.Equal(240f, unmapped.Height, precision: 2);

			var kps = info.UnmapKeypoints(new[] { new PointF(240f, 100f), new PointF(280f, 100f) });
			Assert.Equal(360f, kps[0].X, precision: 2);
			Assert.Equal(240f, kps[0].Y, precision: 2);
			Assert.Equal(420f, kps[1].X, precision: 2);
			Assert.Equal(240f, kps[1].Y, precision: 2);
		}

		[Fact]
		public void DetectLetterboxContentRect_StripsBlackBarsAndPreservesNormalFrames()
		{
			// 16:9 content inside 4:3 (90px black bars top and bottom)
			using var letterboxed = CreateSolidBitmap(960, 720, Color.Black);
			using (var g = Graphics.FromImage(letterboxed))
			{
				g.FillRectangle(Brushes.SteelBlue, 0, 90, 960, 540);
			}

			var rect = FacePreprocessor.DetectLetterboxContentRect(letterboxed);
			Assert.Equal(new Rectangle(0, 90, 960, 540), rect);

			// Pillarboxed content (120px black bars left and right)
			using var pillarboxed = CreateSolidBitmap(960, 540, Color.Black);
			using (var g = Graphics.FromImage(pillarboxed))
			{
				g.FillRectangle(Brushes.Coral, 120, 0, 720, 540);
			}

			var pillarRect = FacePreprocessor.DetectLetterboxContentRect(pillarboxed);
			Assert.Equal(new Rectangle(120, 0, 720, 540), pillarRect);

			// Normal bright scene with no bars -> untouched
			using var normal = CreateSolidBitmap(640, 360, Color.FromArgb(255, 80, 90, 100));
			Assert.Equal(new Rectangle(0, 0, 640, 360), FacePreprocessor.DetectLetterboxContentRect(normal));
		}

		// ----------------------------------------------------------------
		// ArcFace (w600k_r50.onnx), GenderAge (genderage.onnx), FairFace
		// ----------------------------------------------------------------

		[Fact]
		public void ArcFaceTensor_MatchesInsightFaceNormalizationAndBatchLayout()
		{
			using var img0 = CreateSolidBitmap(112, 112, Color.FromArgb(255, 255, 128, 0));
			using var img1 = CreateSolidBitmap(112, 112, Color.FromArgb(255, 0, 255, 127));

			var batch = FacePreprocessor.BuildArcFaceBatchTensor(new[] { img0, img1 });

			Assert.Equal(new[] { 2, 3, 112, 112 }, batch.Dimensions.ToArray());

			// Independent literal golden values for ArcFace (px - 127.5) / 127.5:
			// Sample 0: R=255 -> 1.0, G=128 -> 0.00392157, B=0 -> -1.0
			Assert.Equal(1.0f, batch[0, 0, 50, 50], precision: 5);
			Assert.Equal(0.00392157f, batch[0, 1, 50, 50], precision: 5);
			Assert.Equal(-1.0f, batch[0, 2, 50, 50], precision: 5);

			// Sample 1: R=0 -> -1.0, G=255 -> 1.0, B=127 -> -0.00392157
			Assert.Equal(-1.0f, batch[1, 0, 10, 10], precision: 5);
			Assert.Equal(1.0f, batch[1, 1, 10, 10], precision: 5);
			Assert.Equal(-0.00392157f, batch[1, 2, 10, 10], precision: 5);
		}

		[Fact]
		public void SFaceTensor_MatchesOpenCvFaceRecognizerSfRawRgbSpec()
		{
			// OpenCV FaceRecognizerSFImpl::feature uses blobFromImage(aligned, 1.0, 112x112, Scalar(0,0,0), swapRB=true).
			using var img = CreateSolidBitmap(112, 112, Color.FromArgb(255, 214, 132, 58));
			var tensor = FacePreprocessor.BuildSFaceTensor(img);

			Assert.Equal(new[] { 1, 3, 112, 112 }, tensor.Dimensions.ToArray());
			Assert.Equal(214.0f, tensor[0, 0, 56, 56], precision: 4);
			Assert.Equal(132.0f, tensor[0, 1, 56, 56], precision: 4);
			Assert.Equal(58.0f, tensor[0, 2, 56, 56], precision: 4);
		}

		[Fact]
		public void GenderAge_TransformAndTensor_MatchInsightFaceAttributeSpec()
		{
			var box = new FaceBox(100f, 50f, 80f, 120f, 0.95f);
			Assert.True(FaceAligner.TryComputeGenderAgeTransform(box, out var transform));

			// InsightFace attribute.py: scale = 96 / (120 * 1.5) = 0.53333333, center -> (48, 48), rotate = 0
			Assert.Equal(0.53333333f, transform.A, precision: 5);
			Assert.Equal(0f, transform.B, precision: 5);
			var mappedCenter = transform.Apply(new PointF(140f, 110f));
			Assert.Equal(48f, mappedCenter.X, precision: 4);
			Assert.Equal(48f, mappedCenter.Y, precision: 4);

			// Raw [0..255] RGB float32 tensor (mean=0, std=1)
			using var crop = CreateSolidBitmap(96, 96, Color.FromArgb(255, 210, 145, 73));
			var tensor = FacePreprocessor.BuildGenderAgeTensor(crop);
			Assert.Equal(new[] { 1, 3, 96, 96 }, tensor.Dimensions.ToArray());
			Assert.Equal(210f, tensor[0, 0, 48, 48], precision: 4);
			Assert.Equal(145f, tensor[0, 1, 48, 48], precision: 4);
			Assert.Equal(73f, tensor[0, 2, 48, 48], precision: 4);
		}

		[Fact]
		public void FairFaceTensor_MatchesExactImageNetNormalizationAndRgbOrder()
		{
			using var img = CreateSolidBitmap(224, 224, Color.FromArgb(255, 180, 120, 60));

			var tensor = FacePreprocessor.BuildFairFaceTensor(img);

			// Independent literal golden values for RGB=(180, 120, 60) under ImageNet normalization:
			// R=0.9645518, G=0.0651261, B=-0.7586928
			Assert.Equal(new[] { 1, 3, 224, 224 }, tensor.Dimensions.ToArray());
			Assert.Equal(0.9645518f, tensor[0, 0, 112, 112], precision: 4);
			Assert.Equal(0.0651261f, tensor[0, 1, 112, 112], precision: 4);
			Assert.Equal(-0.7586928f, tensor[0, 2, 112, 112], precision: 4);
		}

		[Fact]
		public void AlignmentTemplates_PinArcFaceAndFairFaceReferenceCoordinatesWithinOneTenthPixel()
		{
			// Exact InsightFace/ArcFace 112x112 5-point canonical template (ALN-R1).
			var expectedArcFace = new PointF[]
			{
				new(38.2946f, 51.6963f),
				new(73.5318f, 51.5014f),
				new(56.0252f, 71.7366f),
				new(41.5493f, 92.3655f),
				new(70.7299f, 92.2041f)
			};
			Assert.Equal(5, FaceAligner.ArcFaceReference112.Length);
			for (int i = 0; i < 5; i++)
			{
				Assert.InRange(MathF.Abs(FaceAligner.ArcFaceReference112[i].X - expectedArcFace[i].X), 0f, 0.1f);
				Assert.InRange(MathF.Abs(FaceAligner.ArcFaceReference112[i].Y - expectedArcFace[i].Y), 0f, 0.1f);
			}

			// Empirically fitted FairFace 0.25-margin 224x224 5-point canonical template (ALN-R3 / ALN-R4).
			var expectedDlib = new PointF[]
			{
				new(71.56f, 67.89f),
				new(152.44f, 67.89f),
				new(112.00f, 115.03f),
				new(78.18f, 150.19f),
				new(145.82f, 150.19f)
			};
			Assert.Equal(5, FaceAligner.FairFaceDlib025Reference224.Length);
			for (int i = 0; i < 5; i++)
			{
				Assert.InRange(MathF.Abs(FaceAligner.FairFaceDlib025Reference224[i].X - expectedDlib[i].X), 0f, 0.1f);
				Assert.InRange(MathF.Abs(FaceAligner.FairFaceDlib025Reference224[i].Y - expectedDlib[i].Y), 0f, 0.1f);
			}
		}

		// ----------------------------------------------------------------
		// Pure YuNet & SCRFD output tensor known-answer decode tests (E6)
		// ----------------------------------------------------------------

		[Fact]
		public void YuNetDecodeOutputs_HandBuiltTensors_DecodesExactBoxKeypointsAndSuppressesDuplicateAcrossStrides()
		{
			var letterbox = FacePreprocessor.ComputeScfrdLetterbox(sourceWidth: 1280, sourceHeight: 720, targetSize: 640);
			var cls16 = new DenseTensor<float>(new[] { 1, 1600, 1 });
			var obj16 = new DenseTensor<float>(new[] { 1, 1600, 1 });
			var bbox16 = new DenseTensor<float>(new[] { 1, 1600, 4 });
			var kps16 = new DenseTensor<float>(new[] { 1, 1600, 10 });

			// Stride 16 (40x40), cell (col=10, row=8) -> idx=330:
			// score = sqrt(0.81 * 1.00) = 0.90; cx=168, cy=132, bw=64, bh=80 -> model (136,92,64,80) -> source (272,184,128,160).
			const int idx16 = 8 * 40 + 10;
			cls16[0, idx16, 0] = 0.81f;
			obj16[0, idx16, 0] = 1.00f;
			bbox16[0, idx16, 0] = 0.50f;
			bbox16[0, idx16, 1] = 0.25f;
			bbox16[0, idx16, 2] = 1.38629436f; // ln(4)
			bbox16[0, idx16, 3] = 1.60943791f; // ln(5)

			float[] kpOffsets = { 0.0f, -0.5f, 1.0f, -0.5f, 0.5f, 0.25f, 0.125f, 1.0f, 0.875f, 1.0f };
			for (int k = 0; k < 10; k++) kps16[0, idx16, k] = kpOffsets[k];

			// Add a lower-score overlapping duplicate at stride 32 (20x20, col=5, row=4 -> idx=85, score=0.80)
			// to verify cross-stride NMS suppresses it cleanly.
			var cls32 = new DenseTensor<float>(new[] { 1, 400, 1 });
			var obj32 = new DenseTensor<float>(new[] { 1, 400, 1 });
			var bbox32 = new DenseTensor<float>(new[] { 1, 400, 4 });
			const int idx32 = 4 * 20 + 5;
			cls32[0, idx32, 0] = 0.64f;
			obj32[0, idx32, 0] = 1.00f;
			bbox32[0, idx32, 0] = 0.25f; // cx = 168
			bbox32[0, idx32, 1] = 0.125f; // cy = 132
			bbox32[0, idx32, 2] = 0.69314718f; // ln(2) -> 64
			bbox32[0, idx32, 3] = 0.91629073f; // ln(2.5) -> 80

			var outputs = new Dictionary<string, Tensor<float>>(StringComparer.OrdinalIgnoreCase)
			{
				["cls_16"] = cls16,
				["obj_16"] = obj16,
				["bbox_16"] = bbox16,
				["kps_16"] = kps16,
				["cls_32"] = cls32,
				["obj_32"] = obj32,
				["bbox_32"] = bbox32
			};

			var faces = YuNetFaceDetector.DecodeOutputs(outputs, letterbox, scoreThreshold: 0.50f, nmsThreshold: 0.35f);
			var face = Assert.Single(faces);
			Assert.Equal(0.90f, face.Score, precision: 4);
			Assert.Equal(272.0f, face.X, precision: 2);
			Assert.Equal(184.0f, face.Y, precision: 2);
			Assert.Equal(128.0f, face.Width, precision: 2);
			Assert.Equal(160.0f, face.Height, precision: 2);
			Assert.Equal(5, face.Keypoints.Length);
			Assert.Equal(320.0f, face.Keypoints[0].X, precision: 2);
			Assert.Equal(240.0f, face.Keypoints[0].Y, precision: 2);
			Assert.Equal(352.0f, face.Keypoints[1].X, precision: 2);
			Assert.Equal(240.0f, face.Keypoints[1].Y, precision: 2);
			Assert.Equal(336.0f, face.Keypoints[2].X, precision: 2);
			Assert.Equal(264.0f, face.Keypoints[2].Y, precision: 2);
			Assert.Equal(324.0f, face.Keypoints[3].X, precision: 2);
			Assert.Equal(288.0f, face.Keypoints[3].Y, precision: 2);
			Assert.Equal(348.0f, face.Keypoints[4].X, precision: 2);
			Assert.Equal(288.0f, face.Keypoints[4].Y, precision: 2);
		}

		[Fact]
		public void ScfrdDecodeOutputs_TwoAnchorsPerCellWithUnnamedNumericTensors_DecodesExactBoxAndKeypoints()
		{
			// 1280x720 with 60px top/bottom letterbox bars -> active rect (0, 60, 1280, 600), scale=0.5, offsetY=60.
			var letterbox = FacePreprocessor.ComputeScfrdLetterbox(
				sourceWidth: 1280,
				sourceHeight: 720,
				targetSize: 640,
				contentRect: new Rectangle(0, 60, 1280, 600));

			// Build 2-anchor-per-cell tensors (12800 / 3200 / 800 rows) with numeric ONNX names matching buffalo_l det_10g.onnx.
			var s8 = new DenseTensor<float>(new[] { 12800, 1 });
			var s16 = new DenseTensor<float>(new[] { 3200, 1 });
			var s32 = new DenseTensor<float>(new[] { 800, 1 });
			var b8 = new DenseTensor<float>(new[] { 12800, 4 });
			var b16 = new DenseTensor<float>(new[] { 3200, 4 });
			var b32 = new DenseTensor<float>(new[] { 800, 4 });
			var k8 = new DenseTensor<float>(new[] { 12800, 10 });
			var k16 = new DenseTensor<float>(new[] { 3200, 10 });
			var k32 = new DenseTensor<float>(new[] { 800, 10 });

			// Stride 16 (40x40 cells, 2 anchors/cell), cell (col=15, row=10) -> cellIndex=415, anchor 1 -> rowIdx=831.
			// Anchor center: cx=240, cy=160; bbox=[2.0, 2.5, 2.0, 2.5]*16 -> model (208, 120, 64, 80) -> source (416, 300, 128, 160).
			const int rowIdx = (10 * 40 + 15) * 2 + 1;
			s16[rowIdx, 0] = 0.88f;
			b16[rowIdx, 0] = 2.0f;
			b16[rowIdx, 1] = 2.5f;
			b16[rowIdx, 2] = 2.0f;
			b16[rowIdx, 3] = 2.5f;

			float[] kpVals = { -1.0f, -0.5f, 1.0f, -0.5f, 0.0f, 0.25f, -0.75f, 1.25f, 0.75f, 1.25f };
			for (int k = 0; k < 10; k++) k16[rowIdx, k] = kpVals[k];

			var outputs = new (string Name, Tensor<float> Tensor)[]
			{
				("448", s8), ("471", s16), ("494", s32),
				("451", b8), ("474", b16), ("497", b32),
				("454", k8), ("477", k16), ("500", k32)
			};

			var faces = ScfrdFaceDetector.DecodeOutputs(outputs, letterbox, scoreThreshold: 0.50f, nmsThreshold: 0.45f);
			var face = Assert.Single(faces);
			Assert.Equal(0.88f, face.Score, precision: 4);
			Assert.Equal(416.0f, face.X, precision: 2);
			Assert.Equal(300.0f, face.Y, precision: 2);
			Assert.Equal(128.0f, face.Width, precision: 2);
			Assert.Equal(160.0f, face.Height, precision: 2);
			Assert.Equal(5, face.Keypoints.Length);
			Assert.Equal(448.0f, face.Keypoints[0].X, precision: 2);
			Assert.Equal(364.0f, face.Keypoints[0].Y, precision: 2);
			Assert.Equal(512.0f, face.Keypoints[1].X, precision: 2);
			Assert.Equal(364.0f, face.Keypoints[1].Y, precision: 2);
			Assert.Equal(480.0f, face.Keypoints[2].X, precision: 2);
			Assert.Equal(388.0f, face.Keypoints[2].Y, precision: 2);
			Assert.Equal(456.0f, face.Keypoints[3].X, precision: 2);
			Assert.Equal(420.0f, face.Keypoints[3].Y, precision: 2);
			Assert.Equal(504.0f, face.Keypoints[4].X, precision: 2);
			Assert.Equal(420.0f, face.Keypoints[4].Y, precision: 2);
		}

		[Fact]
		public void FairFaceAlignmentAndOutputDecoding_AlignsUprightAndDecodesAllThreeHeads()
		{
			var reference = FaceAligner.FairFaceReference224;
			Assert.Equal(5, reference.Length);
			// Eyes should be roughly level and within the upper half of the 224x224 chip.
			Assert.InRange(MathF.Abs(reference[0].Y - reference[1].Y), 0f, 1.0f);
			Assert.True(reference[0].X < reference[1].X);
			Assert.InRange(reference[0].Y, 60f, 120f);

			// Verify 3-head decoding swaps FairFace gender [Male, Female] into canonical [Female, Male].
			var decoded = FacialAnalyzer.DecodeFairFaceOutputs(new (string Name, float[] Values)[]
			{
				("race_output", new[] { 0.1f, 0.2f, 0.3f, 2.5f, 0.4f, 0.5f, 0.6f }),
				("gender_output", new[] { -1.2f, 2.4f }), // FairFace: index 0 = Male (-1.2), index 1 = Female (+2.4)
				("age_output", new[] { -3f, -2f, -1f, 3.1f, 1.2f, 0f, -1f, -2f, -3f })
			});

			Assert.Equal(7, decoded.RaceLogits.Length);
			Assert.Equal(2.5f, decoded.RaceLogits[3], precision: 5);
			Assert.Equal(2, decoded.GenderLogits.Length);
			Assert.Equal(2.4f, decoded.GenderLogits[0], precision: 5);  // Canonical index 0 = Female
			Assert.Equal(-1.2f, decoded.GenderLogits[1], precision: 5); // Canonical index 1 = Male
			Assert.Equal(9, decoded.AgeLogits.Length);
			Assert.Equal(3.1f, decoded.AgeLogits[3], precision: 5);
		}

		[Fact]
		public void Softmax_IsNumericallyStableAndRespectsTemperature()
		{
			var probs = FacePreprocessor.Softmax(new[] { 1000f, 998f }, temperature: 1.0f);
			Assert.Equal(2, probs.Length);
			Assert.Equal(1.0f, probs[0] + probs[1], precision: 5);
			Assert.True(probs[0] > 0.85f && probs[0] < 0.90f);

			var softer = FacePreprocessor.Softmax(new[] { 1000f, 998f }, temperature: 2.0f);
			Assert.True(softer[0] < probs[0]);
			Assert.Equal(1.0f, softer[0] + softer[1], precision: 5);
		}

		// ----------------------------------------------------------------
		// Video source color-space, rotation, and SAR probe/filter tests
		// ----------------------------------------------------------------

		[Fact]
		public void MediaProbeParser_ParsesRotationAnamorphicSarHdrAndColorRange()
		{
			const string hdrJson = """
			{
				"format": { "format_name": "mp4", "duration": "4.0" },
				"streams": [
					{
						"codec_type": "video",
						"codec_name": "hevc",
						"width": 720,
						"height": 540,
						"pix_fmt": "yuv420p10le",
						"sample_aspect_ratio": "4:3",
						"display_aspect_ratio": "16:9",
						"color_space": "bt2020nc",
						"color_transfer": "smpte2084",
						"color_primaries": "bt2020",
						"color_range": "tv",
						"side_data_list": [
							{ "side_data_type": "Display Matrix", "rotation": -90 }
						]
					}
				]
			}
			""";

			var probe = MediaProbeParser.ParseFfprobeJson(hdrJson);

			Assert.Equal("4:3", probe.SampleAspectRatio);
			Assert.True(probe.HasAnamorphicSar);
			Assert.True(probe.IsHdr);
			Assert.Equal("smpte2084", probe.ColorTransfer);
			Assert.Equal("bt2020", probe.ColorPrimaries);
			Assert.Equal("tv", probe.ColorRange);
			Assert.Equal(-90, probe.RotationDegrees);
		}

		[Fact]
		public void FfmpegSampleFramesFilter_HandlesSarHdrToneMapAndFullRangeRgb()
		{
			var hdrProbe = new MediaProbeResult
			{
				PixelFormat = "yuv420p10le",
				ColorTransfer = "smpte2084",
				ColorPrimaries = "bt2020",
				ColorSpace = "bt2020nc",
				ColorRange = "tv"
			};

			var hdrFilter = FfmpegProcessRunner.BuildSampleFramesFilter(2.0, 1280, hdrProbe);
			Assert.Contains("scale=trunc(iw*sar/2)*2:ih,setsar=1", hdrFilter, StringComparison.Ordinal);
			Assert.Contains("zscale=tin=smpte2084:pin=bt2020:min=bt2020nc:rin=tv:t=linear:npl=100", hdrFilter, StringComparison.Ordinal);
			Assert.Contains("tonemap=tonemap=hable:desat=0", hdrFilter, StringComparison.Ordinal);
			Assert.EndsWith("format=rgb24", hdrFilter, StringComparison.Ordinal);

			var hlgProbe = new MediaProbeResult { ColorTransfer = "arib-std-b67", ColorRange = "tv" };
			var hlgFilter = FfmpegProcessRunner.BuildSampleFramesFilter(1.0, 1280, hlgProbe);
			Assert.Contains("zscale=tin=arib-std-b67:", hlgFilter, StringComparison.Ordinal);

			var sdrFilter = FfmpegProcessRunner.BuildSampleFramesFilter(1.0, 1280, probe: null);
			Assert.Contains("scale=trunc(iw*sar/2)*2:ih,setsar=1", sdrFilter, StringComparison.Ordinal);
			Assert.Contains("scale=in_range=auto:out_range=full,format=rgb24", sdrFilter, StringComparison.Ordinal);

			// Verify FFmpeg arguments rely on default auto-rotation (no -noautorotate) and omit JPEG -q:v for BMP output.
			var args = FfmpegProcessRunner.BuildSampleFramesArguments("clip.mp4", 10_000, 12, 1280, "frame_%04d.bmp", hdrProbe);
			Assert.DoesNotContain("-noautorotate", args);
			Assert.DoesNotContain("-q:v", args);
		}

		[Fact]
		public void NonSolidSpatiallyVaryingPattern_MatchesReferenceChannelAndRowMajorLayoutAcrossAllPreprocessors()
		{
			// App2-E6: Build an asymmetric 4-quadrant spatially varying pattern so channel swaps (RGB vs BGR),
			// axis transpositions (HWC/CHW or x/y flips), and normalization formulas are all pinned simultaneously.
			// Top-Left (x<half, y<half):     RGB = (220,  40,  10)
			// Top-Right (x>=half, y<half):   RGB = ( 30, 210,  60)
			// Bottom-Left (x<half, y>=half): RGB = ( 20,  50, 230)
			// Bottom-Right (x>=half,y>=half):RGB = (180, 160, 140)
			static Bitmap MakeQuadrantBitmap(int size)
			{
				var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
				int half = size / 2;
				using var g = Graphics.FromImage(bmp);
				using var tl = new SolidBrush(Color.FromArgb(255, 220, 40, 10));
				using var tr = new SolidBrush(Color.FromArgb(255, 30, 210, 60));
				using var bl = new SolidBrush(Color.FromArgb(255, 20, 50, 230));
				using var br = new SolidBrush(Color.FromArgb(255, 180, 160, 140));
				g.FillRectangle(tl, 0, 0, half, half);
				g.FillRectangle(tr, half, 0, size - half, half);
				g.FillRectangle(bl, 0, half, half, size - half);
				g.FillRectangle(br, half, half, size - half, size - half);
				return bmp;
			}

			// 1. YuNet (640x640, BGR [0, 255] raw float32) — inspect interior of all 4 quadrants.
			using (var img640 = MakeQuadrantBitmap(640))
			{
				var yunet = FacePreprocessor.BuildYuNetTensorForRegion(img640, new Rectangle(0, 0, 640, 640), 640, out _);
				// Top-Left (y=160, x=160): B=10, G=40, R=220
				Assert.Equal(10f, yunet[0, 0, 160, 160], precision: 2);
				Assert.Equal(40f, yunet[0, 1, 160, 160], precision: 2);
				Assert.Equal(220f, yunet[0, 2, 160, 160], precision: 2);
				// Top-Right (y=160, x=480): B=60, G=210, R=30
				Assert.Equal(60f, yunet[0, 0, 160, 480], precision: 2);
				Assert.Equal(210f, yunet[0, 1, 160, 480], precision: 2);
				Assert.Equal(30f, yunet[0, 2, 160, 480], precision: 2);
				// Bottom-Left (y=480, x=160): B=230, G=50, R=20
				Assert.Equal(230f, yunet[0, 0, 480, 160], precision: 2);
				Assert.Equal(50f, yunet[0, 1, 480, 160], precision: 2);
				Assert.Equal(20f, yunet[0, 2, 480, 160], precision: 2);

				// 2. SCRFD (640x640, RGB (px - 127.5) / 128.0)
				var scfrd = FacePreprocessor.BuildScfrdTensor(img640, 640, out _, stripLetterbox: false);
				Assert.Equal((220f - 127.5f) / 128f, scfrd[0, 0, 160, 160], precision: 4); // TL R
				Assert.Equal((210f - 127.5f) / 128f, scfrd[0, 1, 160, 480], precision: 4); // TR G
				Assert.Equal((230f - 127.5f) / 128f, scfrd[0, 2, 480, 160], precision: 4); // BL B
			}

			// 3. ArcFace (112x112, RGB (px - 127.5) / 127.5) & SFace (112x112, BGR [0, 255])
			using (var img112 = MakeQuadrantBitmap(112))
			{
				var arc = FacePreprocessor.BuildArcFaceBatchTensor(new[] { img112 });
				Assert.Equal((220f - 127.5f) / 127.5f, arc[0, 0, 28, 28], precision: 4); // TL R
				Assert.Equal((210f - 127.5f) / 127.5f, arc[0, 1, 28, 84], precision: 4); // TR G
				Assert.Equal((230f - 127.5f) / 127.5f, arc[0, 2, 84, 28], precision: 4); // BL B

				// SFace (112x112, RGB [0, 255] matching OpenCV FaceRecognizerSF swapRB=true)
				var sface = FacePreprocessor.BuildSFaceBatchTensor(new[] { img112 });
				Assert.Equal(220f, sface[0, 0, 28, 28], precision: 2); // TL R
				Assert.Equal(10f, sface[0, 2, 28, 28], precision: 2);  // TL B
				Assert.Equal(230f, sface[0, 2, 84, 28], precision: 2); // BL B
			}

			// 4. FairFace (224x224, RGB ImageNet normalization)
			using (var img224 = MakeQuadrantBitmap(224))
			{
				var ff = FacePreprocessor.BuildFairFaceBatchTensor(new[] { img224 });
				Assert.Equal(((220f / 255f) - 0.485f) / 0.229f, ff[0, 0, 56, 56], precision: 4);   // TL R
				Assert.Equal(((210f / 255f) - 0.456f) / 0.224f, ff[0, 1, 56, 168], precision: 4);  // TR G
				Assert.Equal(((230f / 255f) - 0.406f) / 0.225f, ff[0, 2, 168, 56], precision: 4);  // BL B
				Assert.Equal(((180f / 255f) - 0.485f) / 0.229f, ff[0, 0, 168, 168], precision: 4); // BR R
			}
		}
	}
}
