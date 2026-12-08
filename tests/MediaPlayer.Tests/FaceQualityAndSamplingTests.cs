using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class FaceQualityAndSamplingTests
	{
		private static Bitmap CreateTexturedFaceBitmap(int width, int height, Rectangle faceRect, bool dark = false, bool flatBlur = false)
		{
			var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
			using var g = Graphics.FromImage(bmp);
			g.Clear(dark ? Color.FromArgb(10, 10, 12) : Color.FromArgb(90, 100, 110));

			if (flatBlur)
			{
				using var flatBrush = new SolidBrush(dark ? Color.FromArgb(18, 18, 18) : Color.FromArgb(140, 130, 125));
				g.FillRectangle(flatBrush, faceRect);
				return bmp;
			}

			// Draw high-contrast facial-like structure across upper and lower halves so Laplacian variance and contrast are high.
			using var baseBrush = new SolidBrush(dark ? Color.FromArgb(20, 18, 16) : Color.FromArgb(185, 150, 130));
			g.FillRectangle(baseBrush, faceRect);

			var darkPen = new Pen(dark ? Color.FromArgb(8, 8, 8) : Color.FromArgb(30, 25, 22), 2f);
			var lightPen = new Pen(dark ? Color.FromArgb(30, 28, 26) : Color.FromArgb(235, 220, 205), 2f);
			using (darkPen)
			using (lightPen)
			{
				for (int y = faceRect.Top + 4; y < faceRect.Bottom - 4; y += 6)
				{
					g.DrawLine((y / 6) % 2 == 0 ? darkPen : lightPen, faceRect.Left + 4, y, faceRect.Right - 4, y);
				}
				for (int x = faceRect.Left + 4; x < faceRect.Right - 4; x += 8)
				{
					g.DrawLine((x / 8) % 2 == 0 ? darkPen : lightPen, x, faceRect.Top + 4, x, faceRect.Bottom - 4);
				}
			}

			return bmp;
		}

		private static PointF[] MakeFrontalKeypoints(RectangleF box) => new[]
		{
			new PointF(box.X + box.Width * 0.34f, box.Y + box.Height * 0.42f),
			new PointF(box.X + box.Width * 0.66f, box.Y + box.Height * 0.42f),
			new PointF(box.X + box.Width * 0.50f, box.Y + box.Height * 0.60f),
			new PointF(box.X + box.Width * 0.37f, box.Y + box.Height * 0.79f),
			new PointF(box.X + box.Width * 0.63f, box.Y + box.Height * 0.79f)
		};

		// ----------------------------------------------------------------
		// FaceQualityScorer tests
		// ----------------------------------------------------------------

		[Fact]
		public void QualityScorer_SharpFrontalWellLitFace_PassesAttributeGate()
		{
			var faceRect = new Rectangle(120, 80, 140, 160);
			using var bmp = CreateTexturedFaceBitmap(400, 320, faceRect);
			var box = new FaceBox(faceRect.X, faceRect.Y, faceRect.Width, faceRect.Height, 0.92f, MakeFrontalKeypoints(faceRect));

			var q = FaceQualityScorer.Assess(bmp, box);

			Assert.True(q.OverallScore > 0.70f, $"Expected >0.70, got {q.OverallScore:F3}");
			Assert.True(q.SharpnessScore > 0.60f);
			Assert.True(q.PoseScore > 0.90f);
			Assert.True(q.LightingScore > 0.75f);
			Assert.True(q.IsGoodForAttributes);
		}

		[Fact]
		public void QualityScorer_BlurryFlatFace_ScoresLowAndFailsAttributeGate()
		{
			var faceRect = new Rectangle(120, 80, 140, 160);
			using var bmp = CreateTexturedFaceBitmap(400, 320, faceRect, flatBlur: true);
			var box = new FaceBox(faceRect.X, faceRect.Y, faceRect.Width, faceRect.Height, 0.92f, MakeFrontalKeypoints(faceRect));

			var q = FaceQualityScorer.Assess(bmp, box);

			Assert.True(q.SharpnessScore < 0.05f);
			Assert.True(q.OverallScore < FaceQualityScorer.DefaultAttributeMinQuality);
			Assert.False(q.IsGoodForAttributes);
		}

		[Fact]
		public void QualityScorer_SevereProfilePoseAndDarkLighting_PenalizeScore()
		{
			var faceRect = new Rectangle(120, 80, 120, 140);
			using var sharpBmp = CreateTexturedFaceBitmap(400, 320, faceRect, dark: false);
			using var darkBmp = CreateTexturedFaceBitmap(400, 320, faceRect, dark: true);

			// Profile landmarks: nose pushed past right eye.
			var profileKps = new[]
			{
				new PointF(faceRect.X + 40, faceRect.Y + 55),
				new PointF(faceRect.X + 80, faceRect.Y + 55),
				new PointF(faceRect.X + 95, faceRect.Y + 80),
				new PointF(faceRect.X + 45, faceRect.Y + 110),
				new PointF(faceRect.X + 85, faceRect.Y + 110)
			};

			var frontal = FaceQualityScorer.Assess(sharpBmp, new FaceBox(faceRect.X, faceRect.Y, faceRect.Width, faceRect.Height, 0.90f, MakeFrontalKeypoints(faceRect)));
			var profile = FaceQualityScorer.Assess(sharpBmp, new FaceBox(faceRect.X, faceRect.Y, faceRect.Width, faceRect.Height, 0.90f, profileKps));
			var dark = FaceQualityScorer.Assess(darkBmp, new FaceBox(faceRect.X, faceRect.Y, faceRect.Width, faceRect.Height, 0.90f, MakeFrontalKeypoints(faceRect)));

			Assert.True(profile.EstimatedYawRatio > 1.0f);
			Assert.True(profile.PoseScore < 0.50f);
			Assert.True(profile.OverallScore < frontal.OverallScore);
			Assert.True(dark.LightingScore < 0.30f);
			Assert.False(dark.IsGoodForAttributes);
		}

		[Fact]
		public void QualityScorer_TinyEdgeClippedFace_FailsAttributeGate()
		{
			var tinyRect = new Rectangle(0, 0, 18, 18);
			using var bmp = CreateTexturedFaceBitmap(400, 320, tinyRect);
			var box = new FaceBox(tinyRect.X, tinyRect.Y, tinyRect.Width, tinyRect.Height, 0.70f, MakeFrontalKeypoints(tinyRect));

			var q = FaceQualityScorer.Assess(bmp, box);

			Assert.True(q.SizeScore < 0.20f);
			Assert.True(q.OcclusionScore < 0.70f);
			Assert.False(q.IsGoodForAttributes);
		}

		// ----------------------------------------------------------------
		// AdaptiveFrameSelector & FFmpeg adaptive filter tests
		// ----------------------------------------------------------------

		[Fact]
		public void AdaptiveFrameSelector_PrioritizesSceneCutsOverStaticRuns()
		{
			// 30 frames: frames 0..14 static blue, frame 15 cut to bright red (15..24 static), frame 25 cut to green (25..29).
			var signatures = new List<FrameVisualSignature>(30);
			var timestamps = new List<long>(30);
			using var blue = new Bitmap(64, 36, PixelFormat.Format32bppArgb);
			using var red = new Bitmap(64, 36, PixelFormat.Format32bppArgb);
			using var green = new Bitmap(64, 36, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(blue)) g.Clear(Color.FromArgb(20, 40, 210));
			using (var g = Graphics.FromImage(red)) g.Clear(Color.FromArgb(220, 30, 30));
			using (var g = Graphics.FromImage(green)) g.Clear(Color.FromArgb(30, 210, 40));

			var sigBlue = FrameVisualSignature.Compute(blue);
			var sigRed = FrameVisualSignature.Compute(red);
			var sigGreen = FrameVisualSignature.Compute(green);

			for (int i = 0; i < 30; i++)
			{
				timestamps.Add(i * 500L);
				signatures.Add(i < 15 ? sigBlue : (i < 25 ? sigRed : sigGreen));
			}

			var picked = AdaptiveFrameSelector.SelectIndices(signatures, timestamps, maxFrames: 8, staticMinGapMs: 4000);

			Assert.Equal(8, picked.Count);
			Assert.Equal(picked.OrderBy(i => i).ToList(), picked);
			Assert.Contains(0, picked);
			Assert.Contains(15, picked); // Scene cut 1
			Assert.Contains(25, picked); // Scene cut 2
		}

		[Fact]
		public void FfmpegAdaptiveFilterAndPtsParser_EmitSceneSelectAndParseTimestamps()
		{
			var filter = FfmpegProcessRunner.BuildAdaptiveSampleFramesFilter(2.5, 1280, "pts.txt");
			Assert.Contains("gt(scene,0.22)", filter, StringComparison.Ordinal);
			Assert.Contains("gte(t-prev_selected_t,2.5)", filter, StringComparison.Ordinal);
			Assert.Contains("metadata=print:file=pts.txt", filter, StringComparison.Ordinal);
			Assert.EndsWith("scale=in_range=auto:out_range=full,format=rgb24", filter, StringComparison.Ordinal);

			const string samplePts = """
			frame:0    pts:0       pts_time:0
			frame:1    pts:19456   pts_time:1.52
			frame:2    pts:38400   pts_time:3.000
			lavfi.some.key=123
			frame:3    pts:96000   pts_time:7.5
			""";

			var parsed = FfmpegProcessRunner.ParseMetadataPtsTimesMs(samplePts);
			Assert.Equal(new long[] { 0, 1520, 3000, 7500 }, parsed);
		}

		// ----------------------------------------------------------------
		// YuNet BGR tensor, overlapping tiles, and UserSettings clamping
		// ----------------------------------------------------------------

		[Fact]
		public void YuNetTensor_UsesExactRawBgrOrderAndZeroPadding()
		{
			using var src = new Bitmap(1280, 720, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(src)) g.Clear(Color.FromArgb(255, 210, 130, 45));

			var tensor = FacePreprocessor.BuildYuNetTensorForRegion(src, new Rectangle(0, 0, 1280, 720), 640, out var info);

			Assert.Equal(new[] { 1, 3, 640, 640 }, tensor.Dimensions.ToArray());
			Assert.Equal(640, info.ResizedWidth);
			Assert.Equal(360, info.ResizedHeight);

			// Channel 0 = B (45), Channel 1 = G (130), Channel 2 = R (210)
			Assert.Equal(45f, tensor[0, 0, 100, 100], precision: 3);
			Assert.Equal(130f, tensor[0, 1, 100, 100], precision: 3);
			Assert.Equal(210f, tensor[0, 2, 100, 100], precision: 3);

			// Zero-padded bottom strip (y = 400 >= 360)
			Assert.Equal(0f, tensor[0, 0, 400, 100], precision: 5);
			Assert.Equal(0f, tensor[0, 1, 400, 100], precision: 5);
			Assert.Equal(0f, tensor[0, 2, 400, 100], precision: 5);
		}

		[Fact]
		public void ComputeOverlapTiles_CoversFullContentRectWithCenterOverlap()
		{
			var content = new Rectangle(0, 90, 1280, 540);
			var tiles = ScfrdFaceDetector.ComputeOverlapTiles(content, 0.18f);

			Assert.Equal(4, tiles.Count);
			Assert.Equal(content.Left, tiles.Min(t => t.Left));
			Assert.Equal(content.Top, tiles.Min(t => t.Top));
			Assert.Equal(content.Right, tiles.Max(t => t.Right));
			Assert.Equal(content.Bottom, tiles.Max(t => t.Bottom));

			// Adjacent horizontal and vertical tiles must overlap across the center seam.
			Assert.True(tiles[0].Right > tiles[1].Left);
			Assert.True(tiles[0].Bottom > tiles[2].Top);
		}

		[Fact]
		public void UserSettings_ClampsPlaybackRateAndVolumeOnMigration()
		{
			var settings = new UserSettings
			{
				SettingsVersion = "99",
				PlaybackRate = 12.0f,
				VolumePercent = 250
			};

			settings.MigrateLegacySettings();

			Assert.Equal(4.0f, settings.PlaybackRate, precision: 4);
			Assert.Equal(100, settings.VolumePercent);
			Assert.Equal("99", settings.SettingsVersion);

			var nanSettings = new UserSettings { PlaybackRate = float.NaN, VolumePercent = -10 };
			nanSettings.MigrateLegacySettings();
			Assert.Equal(1.0f, nanSettings.PlaybackRate, precision: 4);
			Assert.Equal(0, nanSettings.VolumePercent);
		}
	}
}
