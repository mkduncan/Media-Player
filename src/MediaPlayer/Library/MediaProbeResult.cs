using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	/// <summary>One stream as ffprobe lists it. <c>FileName</c> and <c>MimeType</c> are set for Matroska attachments.</summary>
	internal sealed record MediaStreamInfo(
		int Index,
		string Type,
		string Codec,
		bool IsAttachedPicture,
		string FileName,
		string MimeType,
		string Disposition = "");

	internal sealed class MediaProbeResult
	{
		public List<MediaStreamInfo> Streams { get; } = new();
		public long DurationMs { get; set; }
		public double StartTimeSeconds { get; set; }
		public string FormatName { get; set; } = string.Empty;
		public int Width { get; set; }
		public int Height { get; set; }
		public double FrameRate { get; set; }
		public string VideoCodec { get; set; } = string.Empty;
		public long VideoBitrate { get; set; }
		public string PixelFormat { get; set; } = string.Empty;
		public string AspectRatio { get; set; } = string.Empty;
		public string SampleAspectRatio { get; set; } = string.Empty;
		public string ColorSpace { get; set; } = string.Empty;
		public string ColorTransfer { get; set; } = string.Empty;
		public string ColorPrimaries { get; set; } = string.Empty;
		public string ColorRange { get; set; } = string.Empty;
		public int RotationDegrees { get; set; }
		public VideoTransform DisplayOrientation { get; set; } = VideoTransform.None;
		public bool HasAudio { get; set; }

		/// <summary>
		/// True when the video stream uses an HDR transfer function (PQ <c>smpte2084</c> or HLG <c>arib-std-b67</c>)
		/// or BT.2020 wide-gamut 10/12-bit encoding that benefits from SDR tone-mapping before RGB conversion.
		/// </summary>
		public bool IsHdr
		{
			get
			{
				if (string.Equals(ColorTransfer, "smpte2084", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}

				if ((string.Equals(ColorPrimaries, "bt2020", StringComparison.OrdinalIgnoreCase) ||
					 string.Equals(ColorSpace, "bt2020nc", StringComparison.OrdinalIgnoreCase) ||
					 string.Equals(ColorSpace, "bt2020c", StringComparison.OrdinalIgnoreCase)) &&
					(PixelFormat.Contains("10", StringComparison.OrdinalIgnoreCase) ||
					 PixelFormat.Contains("12", StringComparison.OrdinalIgnoreCase)))
				{
					return true;
				}

				return false;
			}
		}

		/// <summary>True when <see cref="SampleAspectRatio"/> indicates non-square (anamorphic) pixels.</summary>
		public bool HasAnamorphicSar
		{
			get
			{
				if (string.IsNullOrWhiteSpace(SampleAspectRatio)) return false;
				var parts = SampleAspectRatio.Split(':');
				return parts.Length == 2 &&
					int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var num) &&
					int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var den) &&
					num > 0 && den > 0 && num != den;
			}
		}
		public int AudioChannels { get; set; }
		public int AudioSampleRate { get; set; }
		public long AudioBitrate { get; set; }
		public string AudioCodec { get; set; } = string.Empty;
		public string Title { get; set; } = string.Empty;
		public string Artist { get; set; } = string.Empty;
		public string Album { get; set; } = string.Empty;
		public string Genre { get; set; } = string.Empty;
		public string Comment { get; set; } = string.Empty;
		public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
	}
}
