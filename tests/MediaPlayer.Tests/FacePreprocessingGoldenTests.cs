using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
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

			// Interior active pixel (x=100, y=100): RGB = (200, 100, 50) -> (px - 127.5) / 128.0
			Assert.Equal((200f - 127.5f) / 128f, tensor[0, 0, 100, 100], precision: 4);
			Assert.Equal((100f - 127.5f) / 128f, tensor[0, 1, 100, 100], precision: 4);
			Assert.Equal((50f - 127.5f) / 128f, tensor[0, 2, 100, 100], precision: 4);

			// Bottom zero-filled letterbox pad pixel (y=400 >= 360): RGB = (0, 0, 0) -> -127.5 / 128.0
			const float expectedPad = -127.5f / 128f;
			Assert.Equal(expectedPad, tensor[0, 0, 400, 100], precision: 5);
			Assert.Equal(expectedPad, tensor[0, 1, 400, 100], precision: 5);
			Assert.Equal(expectedPad, tensor[0, 2, 400, 100], precision: 5);
		}

		[Fact]
		public void ScfrdTensor_PortraitImage_PadsRightSideWithZero()
		{
			using var src = CreateSolidBitmap(720, 1280, Color.FromArgb(255, 64, 192, 128));

			var tensor = FacePreprocessor.BuildScfrdTensor(src, 640, out var info, stripLetterbox: false);

			Assert.Equal(360, info.ResizedWidth);
			Assert.Equal(640, info.ResizedHeight);
			Assert.Equal((64f - 127.5f) / 128f, tensor[0, 0, 200, 100], precision: 4);
			Assert.Equal((192f - 127.5f) / 128f, tensor[0, 1, 200, 100], precision: 4);
			Assert.Equal((128f - 127.5f) / 128f, tensor[0, 2, 200, 100], precision: 4);

			// Right zero-padded region (x=400 >= 360)
			const float expectedPad = -127.5f / 128f;
			Assert.Equal(expectedPad, tensor[0, 0, 200, 400], precision: 5);
			Assert.Equal(expectedPad, tensor[0, 1, 200, 400], precision: 5);
			Assert.Equal(expectedPad, tensor[0, 2, 200, 400], precision: 5);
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
			Assert.Equal((160f - 127.5f) / 128f, tensor[0, 0, 100, 100], precision: 4);
			Assert.Equal(-127.5f / 128f, tensor[0, 0, 300, 300], precision: 5);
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

			// Sample 0: R=255 -> +1.0, G=128 -> +0.5/127.5, B=0 -> -1.0
			Assert.Equal((255f - 127.5f) / 127.5f, batch[0, 0, 50, 50], precision: 5);
			Assert.Equal((128f - 127.5f) / 127.5f, batch[0, 1, 50, 50], precision: 5);
			Assert.Equal((0f - 127.5f) / 127.5f, batch[0, 2, 50, 50], precision: 5);

			// Sample 1: R=0 -> -1.0, G=255 -> +1.0, B=127 -> -0.5/127.5
			Assert.Equal((0f - 127.5f) / 127.5f, batch[1, 0, 10, 10], precision: 5);
			Assert.Equal((255f - 127.5f) / 127.5f, batch[1, 1, 10, 10], precision: 5);
			Assert.Equal((127f - 127.5f) / 127.5f, batch[1, 2, 10, 10], precision: 5);
		}

		[Fact]
		public void GenderAge_TransformAndTensor_MatchInsightFaceAttributeSpec()
		{
			var box = new FaceBox(100f, 50f, 80f, 120f, 0.95f);
			Assert.True(FaceAligner.TryComputeGenderAgeTransform(box, out var transform));

			// InsightFace attribute.py: scale = 96 / (max(w, h) * 1.5), center -> (48, 48), rotate = 0
			float expectedScale = 96f / (120f * 1.5f);
			Assert.Equal(expectedScale, transform.A, precision: 5);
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

			Assert.Equal(new[] { 1, 3, 224, 224 }, tensor.Dimensions.ToArray());
			Assert.Equal(((180f / 255f) - 0.485f) / 0.229f, tensor[0, 0, 112, 112], precision: 5);
			Assert.Equal(((120f / 255f) - 0.456f) / 0.224f, tensor[0, 1, 112, 112], precision: 5);
			Assert.Equal(((60f / 255f) - 0.406f) / 0.225f, tensor[0, 2, 112, 112], precision: 5);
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
	}
}
