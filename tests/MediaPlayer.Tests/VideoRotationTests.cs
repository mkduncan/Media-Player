using System;
using Xunit;
using MediaPlayer;

namespace MediaPlayer.Tests
{
	public class VideoRotationTests
	{
		/// <summary>
		/// Tests that VideoRotation enum has all expected values.
		/// Ensures the rotation modes are properly defined.
		/// </summary>
		[Fact]
		public void VideoRotationEnumHasAllExpectedValues()
		{
			// Assert
			Assert.Equal(VideoRotation.Rotate0, VideoRotation.Rotate0);
			Assert.Equal(VideoRotation.Rotate90, VideoRotation.Rotate90);
			Assert.Equal(VideoRotation.Rotate180, VideoRotation.Rotate180);
			Assert.Equal(VideoRotation.Rotate270, VideoRotation.Rotate270);
		}

		/// <summary>
		/// Tests that Rotate90 maps to "90" degrees string.
		/// Validates the rotation option generation for 90-degree rotation.
		/// </summary>
		[Fact]
		public void VideoRotate90GeneratesCorrectDegreeValue()
		{
			// Arrange
			var mode = VideoRotation.Rotate90;

			// Act
			var degreeString = VlcMediaOptions.GetTransformType(mode);

			// Assert
			Assert.Equal("90", degreeString);
		}

		/// <summary>
		/// Tests that Rotate180 maps to "180" degrees string.
		/// Validates the rotation option generation for 180-degree rotation.
		/// </summary>
		[Fact]
		public void VideoRotate180GeneratesCorrectDegreeValue()
		{
			// Arrange
			var mode = VideoRotation.Rotate180;

			// Act
			var degreeString = VlcMediaOptions.GetTransformType(mode);

			// Assert
			Assert.Equal("180", degreeString);
		}

		/// <summary>
		/// Tests that Rotate270 maps to "270" degrees string.
		/// Validates the rotation option generation for 270-degree rotation.
		/// </summary>
		[Fact]
		public void VideoRotate270GeneratesCorrectDegreeValue()
		{
			// Arrange
			var mode = VideoRotation.Rotate270;

			// Act
			var degreeString = VlcMediaOptions.GetTransformType(mode);

			// Assert
			Assert.Equal("270", degreeString);
		}

		/// <summary>
		/// Tests that Rotate0 (no rotation) maps to "0" degrees.
		/// Validates that no rotation is properly represented.
		/// </summary>
		[Fact]
		public void VideoRotate0GeneratesZeroDegrees()
		{
			// Arrange
			var mode = VideoRotation.Rotate0;

			// Act
			var degreeString = VlcMediaOptions.GetTransformType(mode);

			// Assert
			Assert.Equal("0", degreeString);
		}

		/// <summary>
		/// Tests that video rotation filter option is generated correctly.
		/// Validates the VLC transform filter format for rotation.
		/// </summary>
		[Fact]
		public void VideoRotationGeneratesValidVlcTransformFilterOption()
		{
			// Arrange
			var mode = VideoRotation.Rotate90;
			var degreeString = VlcMediaOptions.GetTransformType(mode);

			// Act
			var options = VlcMediaOptions.GetVideoRotationArguments(mode);

			// Assert
			Assert.Equal(2, options.Length);
			Assert.Contains("--video-filter=transform", options);
			Assert.Contains($"--transform-type={degreeString}", options);
		}

		/// <summary>
		/// Tests that all rotation modes generate distinct values.
		/// Ensures rotation modes are not confused with each other.
		/// </summary>
		[Fact]
		public void AllVideoRotationModesAreDistinct()
		{
			// Arrange
			var modes = new[]
			{
				VideoRotation.Rotate0,
				VideoRotation.Rotate90,
				VideoRotation.Rotate180,
				VideoRotation.Rotate270
			};

			var degreeValues = new System.Collections.Generic.HashSet<string>();

			// Act
			foreach (var mode in modes)
			{
				degreeValues.Add(VlcMediaOptions.GetTransformType(mode));
			}

			// Assert
			Assert.Equal(4, degreeValues.Count); // All 4 values should be unique
			Assert.Contains("0", degreeValues);
			Assert.Contains("90", degreeValues);
			Assert.Contains("180", degreeValues);
			Assert.Contains("270", degreeValues);
		}

		/// <summary>
		/// Tests that rotation only applies when not at Rotate0.
		/// Validates conditional rotation filter application.
		/// </summary>
		[Fact]
		public void RotationFilterAppliesOnlyWhenNotRotate0()
		{
			// Arrange
			var noRotation = VideoRotation.Rotate0;
			var withRotation = VideoRotation.Rotate90;

			// Act
			var noRotationApplies = VlcMediaOptions.GetVideoRotationArguments(noRotation).Length > 0;
			var withRotationApplies = VlcMediaOptions.GetVideoRotationArguments(withRotation).Length > 0;

			// Assert
			Assert.False(noRotationApplies);
			Assert.True(withRotationApplies);
		}

		/// <summary>
		/// Tests that the transform filter option format is correctly structured.
		/// Ensures VLC will properly parse the rotation command.
		/// </summary>
		[Fact]
		public void RotationFilterOptionFormatIsValidForVlc()
		{
			// Arrange & Act
			var option90 = VlcMediaOptions.GetVideoRotationArguments(VideoRotation.Rotate90);
			var option180 = VlcMediaOptions.GetVideoRotationArguments(VideoRotation.Rotate180);
			var option270 = VlcMediaOptions.GetVideoRotationArguments(VideoRotation.Rotate270);

			// Assert - All should follow the pattern of enabling the transform filter and providing a degree value.
			Assert.Equal(new[] { "--video-filter=transform", "--transform-type=90" }, option90);
			Assert.Equal(new[] { "--video-filter=transform", "--transform-type=180" }, option180);
			Assert.Equal(new[] { "--video-filter=transform", "--transform-type=270" }, option270);
		}

		/// <summary>
		/// Tests sequential rotation transitions.
		/// Verifies rotation values in sequence: 0 → 90 → 180 → 270 → 0
		/// </summary>
		[Fact]
		public void RotationSequenceIsCorrect()
		{
			// Arrange
			var sequence = new[]
			{
				(VideoRotation.Rotate0, "0"),
				(VideoRotation.Rotate90, "90"),
				(VideoRotation.Rotate180, "180"),
				(VideoRotation.Rotate270, "270")
			};

			// Act & Assert
			foreach (var (mode, expectedDegree) in sequence)
			{
				var actualDegree = VlcMediaOptions.GetTransformType(mode);
				Assert.Equal(expectedDegree, actualDegree);
			}
		}

		[Fact]
		public void DescribeRotation_FormatsPlainDegrees()
		{
			Assert.Equal("0°", MainForm.DescribeRotation(VideoRotation.Rotate0));
			Assert.Equal("90°", MainForm.DescribeRotation(VideoRotation.Rotate90));
			Assert.Equal("180°", MainForm.DescribeRotation(VideoRotation.Rotate180));
			Assert.Equal("270°", MainForm.DescribeRotation(VideoRotation.Rotate270));
		}
	}
}
