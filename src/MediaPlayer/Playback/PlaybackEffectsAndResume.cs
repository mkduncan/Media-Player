using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	public readonly record struct MediaChapterInfo(int Index, string Name, long TimeOffsetMs, long DurationMs);

	public sealed record EqualizerPresetInfo(uint Index, string Name, float PreampDb, float[] BandGainsDb);

	/// <summary>
	/// Pure resume threshold policy: resumes saved positions strictly between 5 seconds and
	/// 95% of media duration so files near the beginning or end start cleanly from 0.
	/// </summary>
	public static class PlaybackResumePolicy
	{
		public const long MinResumeMs = 5_000;
		public const double MaxResumeFraction = 0.95;

		public static bool ShouldResume(long positionMs, long durationMs)
		{
			if (durationMs <= 0 || positionMs < MinResumeMs) return false;
			var maxResumeMs = (long)(durationMs * MaxResumeFraction);
			return maxResumeMs > MinResumeMs && positionMs < maxResumeMs;
		}

		public static long GetEffectiveResumePositionMs(long storedPositionMs, long durationMs) =>
			ShouldResume(storedPositionMs, durationMs) ? storedPositionMs : 0L;

		public static long GetPositionToPersistMs(long positionMs, long durationMs) =>
			ShouldResume(positionMs, durationMs) ? positionMs : 0L;
	}

	/// <summary>Supported aspect-ratio crop presets applied through LibVLC's <c>CropGeometry</c>.</summary>
	public enum VideoCropPreset
	{
		None = 0,
		Ratio16x9 = 1,
		Ratio4x3 = 2,
		Ratio185x100 = 3,
		Ratio235x100 = 4
	}

	public static class VideoCropPresets
	{
		public static readonly IReadOnlyList<VideoCropPreset> All = new[]
		{
			VideoCropPreset.None,
			VideoCropPreset.Ratio16x9,
			VideoCropPreset.Ratio4x3,
			VideoCropPreset.Ratio185x100,
			VideoCropPreset.Ratio235x100
		};

		public static string ToLabel(VideoCropPreset preset) => preset switch
		{
			VideoCropPreset.Ratio16x9 => "16:9",
			VideoCropPreset.Ratio4x3 => "4:3",
			VideoCropPreset.Ratio185x100 => "1.85:1",
			VideoCropPreset.Ratio235x100 => "2.35:1",
			_ => "None"
		};

		/// <summary>Returns the integer-ratio geometry string accepted by LibVLC <c>libvlc_video_set_crop_geometry</c>, or <c>null</c> for <see cref="VideoCropPreset.None"/>.</summary>
		public static string? ToVlcGeometry(VideoCropPreset preset) => preset switch
		{
			VideoCropPreset.Ratio16x9 => "16:9",
			VideoCropPreset.Ratio4x3 => "4:3",
			VideoCropPreset.Ratio185x100 => "185:100",
			VideoCropPreset.Ratio235x100 => "235:100",
			_ => null
		};
	}

	/// <summary>Persisted LibVLC video picture filter, crop preset, and zoom-to-fill settings.</summary>
	public sealed class PictureAdjustments
	{
		public const float DefaultBrightness = 1.0f;
		public const float DefaultContrast = 1.0f;
		public const float DefaultSaturation = 1.0f;
		public const float DefaultGamma = 1.0f;

		public float Brightness { get; set; } = DefaultBrightness;
		public float Contrast { get; set; } = DefaultContrast;
		public float Saturation { get; set; } = DefaultSaturation;
		public float Gamma { get; set; } = DefaultGamma;
		public VideoCropPreset CropPreset { get; set; } = VideoCropPreset.None;
		public bool ZoomToFill { get; set; }

		public bool HasColorAdjustments =>
			MathF.Abs(Brightness - DefaultBrightness) >= 0.005f ||
			MathF.Abs(Contrast - DefaultContrast) >= 0.005f ||
			MathF.Abs(Saturation - DefaultSaturation) >= 0.005f ||
			MathF.Abs(Gamma - DefaultGamma) >= 0.005f;

		public bool IsDefault =>
			!HasColorAdjustments &&
			CropPreset == VideoCropPreset.None &&
			!ZoomToFill;

		public void Sanitize()
		{
			Brightness = SanitizeComponent(Brightness, 0.0f, 2.0f, DefaultBrightness);
			Contrast = SanitizeComponent(Contrast, 0.0f, 2.0f, DefaultContrast);
			Saturation = SanitizeComponent(Saturation, 0.0f, 3.0f, DefaultSaturation);
			Gamma = SanitizeComponent(Gamma, 0.1f, 3.0f, DefaultGamma);
			if (!Enum.IsDefined(CropPreset))
			{
				CropPreset = VideoCropPreset.None;
			}
		}

		public PictureAdjustments CloneSanitized()
		{
			var copy = new PictureAdjustments
			{
				Brightness = Brightness,
				Contrast = Contrast,
				Saturation = Saturation,
				Gamma = Gamma,
				CropPreset = CropPreset,
				ZoomToFill = ZoomToFill
			};
			copy.Sanitize();
			return copy;
		}

		public void Reset()
		{
			Brightness = DefaultBrightness;
			Contrast = DefaultContrast;
			Saturation = DefaultSaturation;
			Gamma = DefaultGamma;
			CropPreset = VideoCropPreset.None;
			ZoomToFill = false;
		}

		private static float SanitizeComponent(float value, float min, float max, float fallback) =>
			float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
	}

	/// <summary>Persisted LibVLC 10-band graphic equalizer settings.</summary>
	public sealed class EqualizerSettings
	{
		public const int BandCount = 10;
		public const float MinDb = -20.0f;
		public const float MaxDb = 20.0f;

		public static readonly float[] StandardBandFrequenciesHz =
		{
			60f, 170f, 310f, 600f, 1000f, 3000f, 6000f, 12000f, 14000f, 16000f
		};

		public static readonly string[] StandardBandLabels =
		{
			"60 Hz", "170 Hz", "310 Hz", "600 Hz", "1 kHz", "3 kHz", "6 kHz", "12 kHz", "14 kHz", "16 kHz"
		};

		public bool Enabled { get; set; }
		public string PresetName { get; set; } = string.Empty;
		public float PreampDb { get; set; }
		public float[] BandGainsDb { get; set; } = new float[BandCount];

		public void Sanitize()
		{
			PresetName ??= string.Empty;
			PreampDb = float.IsFinite(PreampDb) ? Math.Clamp(PreampDb, MinDb, MaxDb) : 0.0f;
			var normalized = new float[BandCount];
			if (BandGainsDb != null)
			{
				int count = Math.Min(BandCount, BandGainsDb.Length);
				for (int i = 0; i < count; i++)
				{
					normalized[i] = float.IsFinite(BandGainsDb[i])
						? Math.Clamp(BandGainsDb[i], MinDb, MaxDb)
						: 0.0f;
				}
			}
			BandGainsDb = normalized;
		}

		public EqualizerSettings CloneSanitized()
		{
			var copy = new EqualizerSettings
			{
				Enabled = Enabled,
				PresetName = PresetName ?? string.Empty,
				PreampDb = PreampDb,
				BandGainsDb = BandGainsDb != null ? (float[])BandGainsDb.Clone() : new float[BandCount]
			};
			copy.Sanitize();
			return copy;
		}

		public void Reset()
		{
			Enabled = false;
			PresetName = string.Empty;
			PreampDb = 0.0f;
			BandGainsDb = new float[BandCount];
		}
	}
}
