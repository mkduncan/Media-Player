using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	internal static class VlcMediaOptions
	{
		/// <summary>
		/// LibVLC instance arguments for audio normalization. Audio filters and replay-gain
		/// must be configured at the LibVLC instance level — not via media.AddOption.
		/// </summary>
		public static string[] GetLibVlcInstanceArguments(AudioNormalizationMode mode)
		{
			return mode switch
			{
				AudioNormalizationMode.Peak => new[]
				{
					"--audio-filter=normvol",
					"--audio-replay-gain-mode=none"
				},
				AudioNormalizationMode.Loudness => new[]
				{
					"--audio-replay-gain-mode=track",
					"--audio-replay-gain-peak-protection"
				},
				_ => new[]
				{
					"--audio-replay-gain-mode=none"
				}
			};
		}

		public static string[] BuildLibVlcStartupArguments(AudioNormalizationMode normalizationMode)
		{
			var args = new List<string>
			{
				"--no-video-title-show",
				"--no-snapshot-preview",
				"--no-osd",
				"--quiet"
			};
			args.AddRange(GetLibVlcInstanceArguments(normalizationMode));
			return args.ToArray();
		}

		/// <summary>
		/// Legacy media-level options (kept for tests). Prefer LibVLC instance args + runtime filters.
		/// </summary>
		public static string[] GetAudioNormalizationOptions(AudioNormalizationMode mode)
		{
			return mode switch
			{
				AudioNormalizationMode.Peak => new[]
				{
					":audio-filter=normvol",
					":audio-replay-gain-mode=none"
				},
				AudioNormalizationMode.Loudness => new[]
				{
					":audio-replay-gain-mode=track",
					":audio-replay-gain-peak-protection"
				},
				_ => Array.Empty<string>()
			};
		}

		public static string[] GetVideoRotationOptions(VideoRotation rotation)
		{
			if (rotation == VideoRotation.Rotate0)
			{
				return Array.Empty<string>();
			}

			return new[]
			{
				":video-filter=transform",
				$":transform-type={GetTransformType(rotation)}"
			};
		}

		public static string GetTransformType(VideoRotation rotation)
		{
			return rotation switch
			{
				VideoRotation.Rotate90 => "90",
				VideoRotation.Rotate180 => "180",
				VideoRotation.Rotate270 => "270",
				_ => "0"
			};
		}
	}
}
