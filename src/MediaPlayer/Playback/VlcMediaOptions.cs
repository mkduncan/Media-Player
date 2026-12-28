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

		public static string[] BuildLibVlcStartupArguments(AudioNormalizationMode normalizationMode, VideoRotation rotation = VideoRotation.Rotate0) =>
			BuildLibVlcStartupArguments(normalizationMode, VideoOrientationTransform.FromUserRotation(rotation));

		public static string[] BuildLibVlcStartupArguments(AudioNormalizationMode normalizationMode, VideoTransform transform)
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
			args.AddRange(GetVideoTransformArguments(transform));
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
		public static string[] GetVideoRotationArguments(VideoRotation rotation) =>
			GetVideoTransformArguments(VideoOrientationTransform.FromUserRotation(rotation));

		public static string[] GetVideoTransformArguments(VideoTransform transform)
		{
			var transformType = VideoOrientationTransform.ToVlcTransformType(transform);
			if (transformType == null)
			{
				return Array.Empty<string>();
			}

			return new[]
			{
				"--video-filter=transform",
				$"--transform-type={transformType}"
			};
		}

		public static string GetTransformType(VideoRotation rotation) =>
			GetTransformType(VideoOrientationTransform.FromUserRotation(rotation));

		public static string GetTransformType(VideoTransform transform) =>
			VideoOrientationTransform.ToVlcTransformType(transform) ?? "0";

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
