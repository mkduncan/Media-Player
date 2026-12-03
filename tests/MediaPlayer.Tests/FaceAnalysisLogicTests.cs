using System;
using System.Drawing;
using System.IO;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class FaceAnalysisLogicTests
	{
		[Fact]
		public void IoU_IdenticalBoxes_IsOne()
		{
			var a = new RectangleF(10, 20, 30, 40);
			Assert.Equal(1f, FaceGeometry.IoU(a, a), precision: 5);
		}

		[Fact]
		public void IoU_NoOverlap_IsZero()
		{
			var a = new RectangleF(0, 0, 10, 10);
			var b = new RectangleF(20, 20, 10, 10);
			Assert.Equal(0f, FaceGeometry.IoU(a, b));
		}

		[Fact]
		public void IoU_PartialOverlap_MatchesExpected()
		{
			var a = new RectangleF(0, 0, 10, 10);
			var b = new RectangleF(5, 5, 10, 10);
			float inter = 5 * 5;
			float union = 100 + 100 - inter;
			float expected = inter / union;
			Assert.Equal(expected, FaceGeometry.IoU(a, b), precision: 5);
		}

		[Fact]
		public void Nms_SuppressesLowerScoreOverlappingBox()
		{
			var boxes = new[]
			{
				new RectangleF(0, 0, 10, 10),
				new RectangleF(1, 1, 10, 10)
			};
			var scores = new[] { 0.9f, 0.7f };
			var keep = FaceGeometry.NonMaxSuppressionIndices(boxes, scores, 0.5f, 0.5f, topK: 10);
			Assert.Single(keep);
			Assert.Equal(0, keep[0]);
		}

		[Fact]
		public void Nms_KeepsSeparatedBoxes()
		{
			var boxes = new[]
			{
				new RectangleF(0, 0, 10, 10),
				new RectangleF(50, 50, 10, 10)
			};
			var scores = new[] { 0.9f, 0.85f };
			var keep = FaceGeometry.NonMaxSuppressionIndices(boxes, scores, 0.5f, 0.5f, topK: 10);
			Assert.Equal(2, keep.Count);
		}

		[Fact]
		public void TrackAssigner_PreservesIdWhenBoxShiftsSlightly()
		{
			var assigner = new FaceTrackAssigner(0.25f, maxMissedFrames: 5);
			var d1 = new[] { new FaceBox(10, 10, 20, 20, 0.9f) };
			var t1 = assigner.Update(d1);
			Assert.Single(t1);
			int id = t1[0].Id;
			var d2 = new[] { new FaceBox(12, 11, 20, 20, 0.9f) };
			var t2 = assigner.Update(d2);
			Assert.Single(t2);
			Assert.Equal(id, t2[0].Id);
		}

		[Fact]
		public void TrackAssigner_ExpiresAfterMissedFrames()
		{
			var assigner = new FaceTrackAssigner(0.25f, maxMissedFrames: 1);
			assigner.Update(new[] { new FaceBox(0, 0, 10, 10, 0.9f) });
			assigner.Update(Array.Empty<FaceBox>());
			var t = assigner.Update(Array.Empty<FaceBox>());
			Assert.Empty(t);
		}

		[Fact]
		public void TrackAssigner_ReturnsOnlyCurrentlyVisibleFaces()
		{
			var assigner = new FaceTrackAssigner(0.25f, maxMissedFrames: 5);
			assigner.Update(new[] { new FaceBox(0, 0, 10, 10, 0.9f) });

			var visible = assigner.Update(Array.Empty<FaceBox>());

			Assert.Empty(visible);
		}

		[Fact]
		public void TrackAssigner_IgnoresStaticFaceAfterTenSecondsUntilItMoves()
		{
			var assigner = new FaceTrackAssigner(
				0.25f,
				maxMissedFrames: 5,
				staticIgnoreAfter: TimeSpan.FromSeconds(10),
				staticMovementTolerancePx: 4f);

			var start = new DateTimeOffset(2026, 4, 8, 12, 0, 0, TimeSpan.Zero);
			var first = assigner.Update(new[] { new FaceBox(10, 10, 20, 20, 0.9f) }, start);
			Assert.Single(first);
			int id = first[0].Id;

			var hidden = assigner.Update(new[] { new FaceBox(10, 10, 20, 20, 0.9f) }, start.AddSeconds(11));
			Assert.Empty(hidden);

			var moved = assigner.Update(new[] { new FaceBox(20, 10, 20, 20, 0.9f) }, start.AddSeconds(12));
			Assert.Single(moved);
			Assert.Equal(id, moved[0].Id);
		}

		[Fact]
		public void ModelManager_Root_IsUnderLocalAppData()
		{
			var root = FaceOnnxModelManager.GetModelsRootDirectory();
			Assert.Contains("MediaPlayer", root);
			Assert.Contains("Models", root);
		}

		[Fact]
		public void ModelManager_IsValidOnnxFile_RejectsMissingAndTiny()
		{
			Assert.False(FaceOnnxModelManager.IsValidOnnxFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString() + ".onnx")));
			var tiny = Path.Combine(Path.GetTempPath(), $"tiny_{Guid.NewGuid()}.onnx");
			File.WriteAllText(tiny, "abc");
			try
			{
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(tiny));
			}
			finally
			{
				try { File.Delete(tiny); } catch { }
			}
		}
	}
}
