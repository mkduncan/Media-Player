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

		[Fact]
		public void BuildLabel_DetectionOnly_ShowsTrackIdOnly()
		{
			var face = new TrackedFace { Id = 3, AgeLabel = "28", GenderLabel = "Male", EthnicityLabel = "East Asian" };
			Assert.Equal("#3", FaceOverlayForm.BuildLabel(face));
			Assert.Equal("#3", FaceOverlayForm.BuildLabel(face, includeAgeGender: false));
		}

		[Theory]
		[InlineData("28", "Male", "#3 28M")]
		[InlineData("28", "Female", "#3 28F")]
		[InlineData("28", "—", "#3 28")]
		[InlineData("28", "uncertain", "#3 28?")]
		[InlineData("uncertain", "Male", "#3 ?M")]
		[InlineData("uncertain", "uncertain", "#3 ??")]
		[InlineData("—", "uncertain", "#3 ?")]
		[InlineData("uncertain", "—", "#3 ?")]
		public void BuildLabel_WithAgeGender_AbbreviatesGenderAndMapsUncertainToQuestionMark(string age, string gender, string expected)
		{
			var face = new TrackedFace { Id = 3, AgeLabel = age, GenderLabel = gender };
			Assert.Equal(expected, FaceOverlayForm.BuildLabel(face, includeAgeGender: true));
		}

		[Fact]
		public void BuildSummaryLine_HandlesAllSwitchCombinations()
		{
			var single = new[] { new TrackedFace { Id = 1, AgeLabel = "30", GenderLabel = "Female", EthnicityLabel = "East Asian" } };
			var pair = new[] { new TrackedFace { Id = 1 }, new TrackedFace { Id = 2 } };

			Assert.Equal("No faces detected", FacialAnalyzer.BuildSummaryLine(System.Array.Empty<TrackedFace>(), false, false));
			Assert.Equal("No faces detected", FacialAnalyzer.BuildSummaryLine(System.Array.Empty<TrackedFace>(), true, true));

			// Detection only
			Assert.Equal("1 face tracked", FacialAnalyzer.BuildSummaryLine(single, includeAgeGender: false, includeRace: false));
			Assert.Equal("2 faces tracked", FacialAnalyzer.BuildSummaryLine(pair, includeAgeGender: false, includeRace: false));

			// Age & gender only (uses "Genders", not "Sexes")
			Assert.Equal("Ages: { 30 }; Genders: { Female }", FacialAnalyzer.BuildSummaryLine(single, includeAgeGender: true, includeRace: false));

			// Race only
			Assert.Equal("Races: { East Asian }", FacialAnalyzer.BuildSummaryLine(single, includeAgeGender: false, includeRace: true));

			// Both age & gender and race
			Assert.Equal("Ages: { 30 }; Genders: { Female }; Races: { East Asian }", FacialAnalyzer.BuildSummaryLine(single, includeAgeGender: true, includeRace: true));
		}

		[Fact]
		public void ModelManager_PinsEveryModel()
		{
			Assert.Equal(6, FaceOnnxModelManager.ExpectedSha256.Count);
			foreach (var name in new[]
			{
				FaceOnnxModelManager.YuNetFileName,
				FaceOnnxModelManager.SFaceRecognitionFileName,
				FaceOnnxModelManager.BuffaloDetFileName,
				FaceOnnxModelManager.BuffaloGenderAgeFileName,
				FaceOnnxModelManager.BuffaloRecognitionFileName,
				FaceOnnxModelManager.FairFaceEthnicityFileName
			})
			{
				Assert.Matches("^[0-9a-f]{64}$", FaceOnnxModelManager.ExpectedSha256[name]);
			}

			// OpenCV Zoo URLs must be pinned to an immutable commit SHA rather than raw/main.
			Assert.Contains(FaceOnnxModelManager.OpenCvZooCommitSha, FaceOnnxModelManager.YuNetDownloadUrl, StringComparison.Ordinal);
			Assert.Contains(FaceOnnxModelManager.OpenCvZooCommitSha, FaceOnnxModelManager.SFaceDownloadUrl, StringComparison.Ordinal);
			Assert.DoesNotContain("/raw/main/", FaceOnnxModelManager.YuNetDownloadUrl, StringComparison.OrdinalIgnoreCase);
		}
	}
}
