using System.Drawing;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class FaceOverlayTests
	{
		[Fact]
		public void MapNormalizedRect_FitMode_AccountsForLetterbox()
		{
			// 16:9 video in a 1000x1000 view: 1000x562.5 display rect centred vertically.
			var mapped = VideoFaceLayoutMapper.MapNormalizedRectToOverlay(
				new RectangleF(0.5f, 0.5f, 0.1f, 0.1f),
				new SizeF(1920, 1080),
				new Rectangle(0, 0, 1000, 1000),
				VideoDisplayMode.FitFrame);

			Assert.Equal(500f, mapped.X, 1);
			Assert.Equal(218.75f + 281.25f, mapped.Y, 1);
			Assert.Equal(100f, mapped.Width, 1);
			Assert.Equal(56.25f, mapped.Height, 1);
		}

		[Fact]
		public void MapNormalizedRect_NativeMode_UsesNativePixelSize()
		{
			var mapped = VideoFaceLayoutMapper.MapNormalizedRectToOverlay(
				new RectangleF(0f, 0f, 1f, 1f),
				new SizeF(640, 360),
				new Rectangle(0, 0, 1280, 720),
				VideoDisplayMode.Native);

			Assert.Equal(new RectangleF(320, 180, 640, 360), mapped);
		}

		[Fact]
		public void TrackAssigner_KeepsIdsStableAcrossFramesAtTheSameScale()
		{
			var assigner = new FaceTrackAssigner(Constants.FaceTrackMatchIoU, Constants.FaceTrackMaxMissedFrames);

			var first = assigner.Update(new[] { new FaceBox(100, 100, 50, 50, 0.9f) });
			var second = assigner.Update(new[] { new FaceBox(104, 102, 50, 50, 0.9f) });

			Assert.Equal(first[0].Id, Assert.Single(second).Id);
		}

		[Fact]
		public void TrackAssigner_ResetDoesNotInvalidateReturnedSnapshot()
		{
			var assigner = new FaceTrackAssigner(Constants.FaceTrackMatchIoU, Constants.FaceTrackMaxMissedFrames);
			var faces = assigner.Update(new[] { new FaceBox(0, 0, 10, 10, 0.9f) });

			assigner.Reset();

			Assert.Single(faces);
		}

		[Theory]
		[InlineData("Male", "#3 25-32M")]
		[InlineData("Female", "#3 25-32F")]
		[InlineData("—", "#3 25-32")]
		public void BuildLabel_AbbreviatesGender(string gender, string expected)
		{
			var face = new TrackedFace { Id = 3, AgeLabel = "25-32", GenderLabel = gender };
			Assert.Equal(expected, FaceOverlayForm.BuildLabel(face));
		}

		[Fact]
		public void ModelManager_PinsEveryModel()
		{
			foreach (var name in new[]
			{
				FaceOnnxModelManager.BuffaloDetFileName,
				FaceOnnxModelManager.BuffaloGenderAgeFileName,
				FaceOnnxModelManager.FairFaceEthnicityFileName
			})
			{
				Assert.Matches("^[0-9a-f]{64}$", FaceOnnxModelManager.ExpectedSha256[name]);
			}
		}
	}
}
