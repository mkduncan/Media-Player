using System;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class MediaProbeParserTests
	{
		[Fact]
		public void ParseFfprobeJson_ParsesStreamsDurationAndFormatTags()
		{
			const string json = """
			{
				"format": {
					"format_name": "mov,mp4,m4a,3gp,3g2,mj2",
					"duration": "123.456",
					"tags": {
						"TITLE": "Sunrise Timelapse",
						"Artist": "Studio North",
						"album": "Nature Vol. 1",
						"genre": "Documentary",
						"comment": "Shot at 4K",
						"encoder": "Lavf61.1.100"
					}
				},
				"streams": [
					{
						"codec_type": "video",
						"codec_name": "hevc",
						"width": 3840,
						"height": 2160,
						"pix_fmt": "yuv420p10le",
						"bit_rate": "18500000",
						"display_aspect_ratio": "16:9",
						"r_frame_rate": "30000/1001"
					},
					{
						"codec_type": "audio",
						"codec_name": "aac",
						"channels": 2,
						"sample_rate": "48000",
						"bit_rate": "192000"
					}
				]
			}
			""";

			var result = MediaProbeParser.ParseFfprobeJson(json);

			Assert.Equal("mov,mp4,m4a,3gp,3g2,mj2", result.FormatName);
			Assert.Equal(123_456, result.DurationMs);
			Assert.Equal(3840, result.Width);
			Assert.Equal(2160, result.Height);
			Assert.Equal("hevc", result.VideoCodec);
			Assert.Equal("yuv420p10le", result.PixelFormat);
			Assert.Equal(18_500_000, result.VideoBitrate);
			Assert.Equal("16:9", result.AspectRatio);
			Assert.InRange(result.FrameRate, 29.96, 29.98);
			Assert.True(result.HasAudio);
			Assert.Equal("aac", result.AudioCodec);
			Assert.Equal(2, result.AudioChannels);
			Assert.Equal(48_000, result.AudioSampleRate);
			Assert.Equal(192_000, result.AudioBitrate);

			Assert.Equal("Sunrise Timelapse", result.Title);
			Assert.Equal("Studio North", result.Artist);
			Assert.Equal("Nature Vol. 1", result.Album);
			Assert.Equal("Documentary", result.Genre);
			Assert.Equal("Shot at 4K", result.Comment);
			Assert.Equal("Lavf61.1.100", result.Tags["encoder"]);
		}

		[Fact]
		public void ParseFfprobeJson_FallsBackToStreamTagDurationAndAlternateTagNames()
		{
			const string json = """
			{
				"format": {
					"format_name": "matroska,webm",
					"tags": {
						"album_artist": "Fallback Artist",
						"description": "Scene notes"
					}
				},
				"streams": [
					{
						"codec_type": "video",
						"codec_name": "vp9",
						"width": 1280,
						"height": 720,
						"r_frame_rate": "24",
						"tags": {
							"DURATION": "00:01:02.500000000",
							"title": "Stream Title",
							"album_artist": "Should Not Overwrite Format Tag"
						}
					}
				]
			}
			""";

			var result = MediaProbeParser.ParseFfprobeJson(json);

			Assert.Equal(62_500, result.DurationMs);
			Assert.Equal(24.0, result.FrameRate, precision: 3);
			Assert.Equal("Stream Title", result.Title);
			Assert.Equal("Fallback Artist", result.Artist);
			Assert.Equal("Scene notes", result.Comment);
			Assert.False(result.HasAudio);
		}

		[Fact]
		public void ParseFfprobeJson_HandlesNumericJsonFieldsAndEmptyStreams()
		{
			const string json = """
			{
				"format": {
					"format_name": "mp4",
					"duration": 10.5
				},
				"streams": [
					{
						"codec_type": "video",
						"codec_name": "h264",
						"width": "1920",
						"height": "1080",
						"bit_rate": 5000000
					}
				]
			}
			""";

			var result = MediaProbeParser.ParseFfprobeJson(json);

			Assert.Equal(10_500, result.DurationMs);
			Assert.Equal(1920, result.Width);
			Assert.Equal(1080, result.Height);
			Assert.Equal(5_000_000, result.VideoBitrate);
		}
	}
}
