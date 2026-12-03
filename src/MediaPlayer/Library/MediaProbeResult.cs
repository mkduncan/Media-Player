using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	internal sealed class MediaProbeResult
	{
		public long DurationMs { get; set; }
		public string FormatName { get; set; } = string.Empty;
		public int Width { get; set; }
		public int Height { get; set; }
		public double FrameRate { get; set; }
		public string VideoCodec { get; set; } = string.Empty;
		public long VideoBitrate { get; set; }
		public string PixelFormat { get; set; } = string.Empty;
		public string AspectRatio { get; set; } = string.Empty;
		public bool HasAudio { get; set; }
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
