using System;
using System.Collections.Generic;
using MediaPlayer.Resources;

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

		public static string[] BuildLibVlcStartupArguments(AudioNormalizationMode normalizationMode, VideoRotation rotation = VideoRotation.Rotate0)
		{
			var args = new List<string>
			{
				"--no-video-title-show",
				"--no-snapshot-preview",
				"--snapshot-format=png",
				"--no-osd",
				"--quiet",
				"--deinterlace=-1",
				"--deinterlace-mode=auto"
			};
			args.AddRange(GetLibVlcInstanceArguments(normalizationMode));
			args.AddRange(GetVideoRotationArguments(rotation));
			return args.ToArray();
		}

		public static string DescribeAudioNormalization(AudioNormalizationMode mode) => mode switch
		{
			AudioNormalizationMode.Peak => UiStrings.Get("Menu_Playback_VolumeNormalizer"),
			AudioNormalizationMode.Loudness => UiStrings.Get("Menu_Playback_ReplayGain"),
			_ => UiStrings.Get("Common_None")
		};

		/// <summary>
		/// LibVLC instance arguments. LibVLC 3 ignores a video filter that is given with media.AddOption: its video
		/// output takes the filter from the player, not from the media.
		/// </summary>
		public static string[] GetVideoRotationArguments(VideoRotation rotation)
		{
			if (rotation == VideoRotation.Rotate0)
			{
				return Array.Empty<string>();
			}

			return new[]
			{
				"--video-filter=transform",
				$"--transform-type={GetTransformType(rotation)}"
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

		public static string[] GetDeinterlaceOptions(VideoDeinterlaceMode mode)
		{
			if (mode == VideoDeinterlaceMode.Off)
			{
				return new[] { ":deinterlace=0" };
			}
			if (mode == VideoDeinterlaceMode.Auto)
			{
				return new[] { ":deinterlace=-1", ":deinterlace-mode=auto" };
			}
			var vlcMode = VideoDeinterlaceModes.ToVlcMode(mode) ?? "blend";
			return new[] { ":deinterlace=1", $":deinterlace-mode={vlcMode}" };
		}
	}
}
