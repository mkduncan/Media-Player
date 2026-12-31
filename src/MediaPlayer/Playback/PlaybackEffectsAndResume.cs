using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public readonly record struct MediaChapterInfo(int Index, string Name, long TimeOffsetMs, long DurationMs);

	public sealed record VideoBookmark(long Id, string FilePath, string Name, long PositionMs, string CreatedUtc);

	public static class BookmarkHelper
	{
		public const int MaxNameLength = 256;

		public static string FormatDefaultName(long positionMs) =>
			UiStrings.Format("Bookmark_DefaultName", VideoFileInfo.FormatTime(Math.Max(0L, positionMs)));

		public static string SanitizeName(string? name, long fallbackPositionMs)
		{
			var cleaned = SanitizeOptionalName(name);
			return string.IsNullOrEmpty(cleaned) ? FormatDefaultName(fallbackPositionMs) : cleaned;
		}

		public static string SanitizeOptionalName(string? name)
		{
			if (string.IsNullOrWhiteSpace(name)) return string.Empty;
			var chars = new char[Math.Min(name.Length, MaxNameLength * 2)];
			int len = 0;
			foreach (var ch in name.Trim())
			{
				if (char.IsControl(ch)) continue;
				if (len < MaxNameLength)
				{
					chars[len++] = ch;
				}
			}
			return new string(chars, 0, len).Trim();
		}

		public static string FormatMenuLabel(VideoBookmark bookmark) =>
			$"{VideoFileInfo.FormatTime(Math.Max(0L, bookmark.PositionMs))} — {bookmark.Name}";

		public static string FormatTooltipLabel(VideoBookmark bookmark) =>
			$"{bookmark.Name} ({VideoFileInfo.FormatTime(Math.Max(0L, bookmark.PositionMs))})";

		public static string FormatNearestSummary(string name, long positionMs) =>
			UiStrings.Format("Bookmark_NearestSummary", name, VideoFileInfo.FormatTime(Math.Max(0L, positionMs)));

		public static string FormatNavigationAnnouncement(VideoBookmark bookmark) =>
			UiStrings.Format("Bookmark_NavAnnouncement", bookmark.Name, VideoFileInfo.FormatTime(Math.Max(0L, bookmark.PositionMs)));

		/// <summary>Returns the bookmark closest to <paramref name="currentPositionMs"/>, breaking exact
		/// ties in favor of the earlier timestamp.</summary>
		public static VideoBookmark? FindNearest(
			IReadOnlyList<VideoBookmark>? bookmarks,
			long currentPositionMs)
		{
			if (bookmarks == null || bookmarks.Count == 0) return null;
			long pos = Math.Max(0L, currentPositionMs);
			VideoBookmark best = bookmarks[0];
			long bestDist = Math.Abs(best.PositionMs - pos);
			for (int i = 1; i < bookmarks.Count; i++)
			{
				var candidate = bookmarks[i];
				long dist = Math.Abs(candidate.PositionMs - pos);
				if (dist < bestDist || (dist == bestDist && candidate.PositionMs < best.PositionMs))
				{
					best = candidate;
					bestDist = dist;
				}
			}
			return best;
		}

		/// <summary>Returns the next or previous bookmark relative to <paramref name="currentPositionMs"/>,
		/// skipping the bookmark the player is already sitting on within <paramref name="toleranceMs"/>.</summary>
		public static VideoBookmark? FindAdjacent(
			IReadOnlyList<VideoBookmark>? sortedBookmarks,
			long currentPositionMs,
			bool forward,
			long toleranceMs = 500)
		{
			if (sortedBookmarks == null || sortedBookmarks.Count == 0) return null;
			long tol = Math.Max(0L, toleranceMs);
			if (forward)
			{
				long threshold = currentPositionMs > long.MaxValue - tol ? long.MaxValue : currentPositionMs + tol;
				for (int i = 0; i < sortedBookmarks.Count; i++)
				{
					if (sortedBookmarks[i].PositionMs > threshold) return sortedBookmarks[i];
				}
				return null;
			}

			long backThreshold = currentPositionMs - tol;
			for (int i = sortedBookmarks.Count - 1; i >= 0; i--)
			{
				if (sortedBookmarks[i].PositionMs < backThreshold) return sortedBookmarks[i];
			}
			return null;
		}

		/// <summary>Filters bookmarks whose name contains <paramref name="query"/> (case-insensitive substring),
		/// preserving input order. Null/blank queries return all bookmarks.</summary>
		public static List<VideoBookmark> FilterByName(
			IReadOnlyList<VideoBookmark>? bookmarks,
			string? query)
		{
			if (bookmarks == null || bookmarks.Count == 0) return new List<VideoBookmark>();
			var trimmed = query?.Trim() ?? string.Empty;
			if (trimmed.Length == 0) return new List<VideoBookmark>(bookmarks);
			var matches = new List<VideoBookmark>();
			for (int i = 0; i < bookmarks.Count; i++)
			{
				var bm = bookmarks[i];
				if (bm != null && bm.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
				{
					matches.Add(bm);
				}
			}
			return matches;
		}
	}

	/// <summary>
	/// Computes lightweight local-file content fingerprints from the exact file size plus
	/// SHA-256 digests of 64 KiB samples. Version 2 (<c>v2:&lt;len&gt;:&lt;hex&gt;</c>) samples
	/// start, 25%, 50%, 75%, and end to reduce collisions across files that share headers and
	/// trailers; legacy version 1 (<c>v1:&lt;len&gt;:&lt;hex&gt;</c>) samples start and end so
	/// pre-schema-8 database rows and v1.10.0 playlist exports can reattach and upgrade cleanly.
	/// </summary>
	public static class ContentFingerprintHelper
	{
		public const int ChunkSizeBytes = 64 * 1024;

		public static (string? Current, string? LegacyV1) ComputeFingerprintsForFile(string? filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath) || !PathValidator.TryGetLocalFilePath(filePath, out var normalized))
			{
				return (null, null);
			}

			try
			{
				using var stream = new FileStream(
					normalized,
					FileMode.Open,
					FileAccess.Read,
					FileShare.ReadWrite | FileShare.Delete,
					8192,
					FileOptions.None);
				long length = stream.Length;
				if (length <= 0) return (null, null);

				int chunkLen = (int)Math.Min(ChunkSizeBytes, length);
				long maxOffset = length - chunkLen;
				var buffer = new byte[chunkLen];
				using var hasherV2 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
				using var hasherV1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

				Span<byte> lenBytes = stackalloc byte[8];
				BinaryPrimitives.WriteInt64LittleEndian(lenBytes, length);
				hasherV2.AppendData(lenBytes);
				hasherV1.AppendData(lenBytes);

				if (!TryReadChunk(stream, buffer, chunkLen)) return (null, null);
				hasherV2.AppendData(buffer, 0, chunkLen);
				hasherV1.AppendData(buffer, 0, chunkLen);

				if (length > ChunkSizeBytes)
				{
					long halfChunk = chunkLen / 2;
					long quarterLen = length / 4;
					long[] middleOffsets =
					{
						Math.Clamp(quarterLen - halfChunk, 0L, maxOffset),
						Math.Clamp((length / 2) - halfChunk, 0L, maxOffset),
						Math.Clamp((quarterLen * 3) - halfChunk, 0L, maxOffset)
					};
					foreach (var offset in middleOffsets)
					{
						stream.Seek(offset, SeekOrigin.Begin);
						if (!TryReadChunk(stream, buffer, chunkLen)) return (null, null);
						hasherV2.AppendData(buffer, 0, chunkLen);
					}

					stream.Seek(maxOffset, SeekOrigin.Begin);
					if (!TryReadChunk(stream, buffer, chunkLen)) return (null, null);
					hasherV2.AppendData(buffer, 0, chunkLen);
				}
				hasherV1.AppendData(buffer, 0, chunkLen);

				var hexV2 = Convert.ToHexString(hasherV2.GetHashAndReset()).ToLowerInvariant();
				var hexV1 = Convert.ToHexString(hasherV1.GetHashAndReset()).ToLowerInvariant();
				return ($"v2:{length}:{hexV2}", $"v1:{length}:{hexV1}");
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
			{
				Logger.Log(Logger.Level.Debug, $"Content fingerprint skipped for '{normalized}': {ex.Message}");
				return (null, null);
			}
		}

		public static Task<(string? Current, string? LegacyV1)> ComputeFingerprintsForFileAsync(string? filePath, CancellationToken cancellationToken = default) =>
			Task.Run(() => ComputeFingerprintsForFile(filePath), cancellationToken);

		public static string? ComputeForFile(string? filePath) =>
			ComputeFingerprintsForFile(filePath).Current;

		public static string? ComputeV1ForFile(string? filePath) =>
			ComputeFingerprintsForFile(filePath).LegacyV1;

		public static Task<string?> ComputeForFileAsync(string? filePath, CancellationToken cancellationToken = default) =>
			Task.Run(() => ComputeForFile(filePath), cancellationToken);

		private static bool TryReadChunk(Stream stream, byte[] buffer, int count)
		{
			int offset = 0;
			while (offset < count)
			{
				int read = stream.Read(buffer, offset, count - offset);
				if (read <= 0) return false;
				offset += read;
			}
			return true;
		}
	}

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

		/// <summary>The last part of a video, from which it does not go on again, counts as its end.</summary>
		public static bool IsAtEnd(long positionMs, long durationMs) =>
			durationMs > 0 && positionMs >= (long)(durationMs * MaxResumeFraction);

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
			_ => UiStrings.Get("Common_None")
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

	/// <summary>Supported LibVLC deinterlace modes.</summary>
	public enum VideoDeinterlaceMode
	{
		Off = 0,
		Auto = 1,
		Blend = 2,
		Bob = 3,
		Yadif = 4,
		Yadif2x = 5
	}

	public static class VideoDeinterlaceModes
	{
		public static readonly IReadOnlyList<VideoDeinterlaceMode> All = new[]
		{
			VideoDeinterlaceMode.Off,
			VideoDeinterlaceMode.Auto,
			VideoDeinterlaceMode.Blend,
			VideoDeinterlaceMode.Bob,
			VideoDeinterlaceMode.Yadif,
			VideoDeinterlaceMode.Yadif2x
		};

		public static string ToLabel(VideoDeinterlaceMode mode) => mode switch
		{
			VideoDeinterlaceMode.Auto => UiStrings.Get("Deinterlace_Auto"),
			VideoDeinterlaceMode.Blend => UiStrings.Get("Deinterlace_Blend"),
			VideoDeinterlaceMode.Bob => UiStrings.Get("Deinterlace_Bob"),
			VideoDeinterlaceMode.Yadif => UiStrings.Get("Deinterlace_Yadif"),
			VideoDeinterlaceMode.Yadif2x => UiStrings.Get("Deinterlace_Yadif2x"),
			_ => UiStrings.Get("Common_Off")
		};

		/// <summary>Returns the mode string accepted by LibVLC <c>libvlc_video_set_deinterlace</c>, or <c>null</c> for <see cref="VideoDeinterlaceMode.Off"/>.</summary>
		public static string? ToVlcMode(VideoDeinterlaceMode mode) => mode switch
		{
			VideoDeinterlaceMode.Auto => "auto",
			VideoDeinterlaceMode.Blend => "blend",
			VideoDeinterlaceMode.Bob => "bob",
			VideoDeinterlaceMode.Yadif => "yadif",
			VideoDeinterlaceMode.Yadif2x => "yadif2x",
			_ => null
		};
	}

	/// <summary>Persisted LibVLC video picture filter, crop preset, zoom-to-fill, and deinterlace settings.</summary>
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
		public VideoDeinterlaceMode DeinterlaceMode { get; set; } = VideoDeinterlaceMode.Off;

		public bool HasColorAdjustments =>
			MathF.Abs(Brightness - DefaultBrightness) >= 0.005f ||
			MathF.Abs(Contrast - DefaultContrast) >= 0.005f ||
			MathF.Abs(Saturation - DefaultSaturation) >= 0.005f ||
			MathF.Abs(Gamma - DefaultGamma) >= 0.005f;

		public bool IsDefault =>
			!HasColorAdjustments &&
			CropPreset == VideoCropPreset.None &&
			!ZoomToFill &&
			DeinterlaceMode == VideoDeinterlaceMode.Off;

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
			if (!Enum.IsDefined(DeinterlaceMode))
			{
				DeinterlaceMode = VideoDeinterlaceMode.Off;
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
				ZoomToFill = ZoomToFill,
				DeinterlaceMode = DeinterlaceMode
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
			DeinterlaceMode = VideoDeinterlaceMode.Off;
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
