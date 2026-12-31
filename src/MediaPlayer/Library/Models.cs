using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	public enum PlayerState { Closed, Opening, Playing, Paused, Stopped, Seeking, Error, Buffering }
	public enum VideoDisplayMode { Native, FitFrame, Stretch, Fullscreen }
	public enum VideoRotation { Rotate0, Rotate90, Rotate180, Rotate270 }
	public enum PlaylistViewMode { Hidden, Details, Thumbnails }
	public enum AudioNormalizationMode { None, Peak, Loudness }
	public enum LoopMode { None, One, All }
	public enum ShuffleMode { None, All, Random }
	public enum UITheme { ModernDark, LightMinimal, Cyberpunk, Retro, GlassMorphism }
	public enum ScanStatus { Discovered, LoadingFromDiskCache, Probing, Completed, Error }

	/// <summary>
	/// Represents metadata for a scanned video file.
	/// Properties marked as 'init' (FilePath, Filename, Extension, Directory, LastModified, LastAccessed, CreationDate, Metadata, ThumbnailPath) are identity fields immutable after construction.
	/// Properties marked as 'set' (Width, Height, DurationMs, FileSize, etc.) are mutable scan-derived metadata.
	/// </summary>
	public sealed class VideoFileInfo
	{
		private static readonly string[] SizeUnits = { "B", "KB", "MB", "GB", "TB" };
		private long _durationMs;
		private long _fileSize;
		private string _durationFormatted = "00:00";
		private string _fileSizeFormatted = "0 B";

		public string FilePath { get; init; } = string.Empty;
		public string Filename { get; init; } = string.Empty;
		public string Extension { get; init; } = string.Empty;
		public string Directory { get; init; } = string.Empty;
		public long FileSize
		{
			get => _fileSize;
			set
			{
				_fileSize = value;
				_fileSizeFormatted = FormatFileSize(value);
			}
		}
		public DateTime LastModified { get; init; }
		public DateTime LastAccessed { get; init; }
		public DateTime CreationDate { get; init; }
		public long DurationMs
		{
			get => _durationMs;
			set
			{
				_durationMs = value;
				_durationFormatted = FormatTime(value);
			}
		}
		public int Width { get; set; }
		public int Height { get; set; }
		public double FrameRate { get; set; }
		public long VideoBitrate { get; set; }
		public string VideoCodec { get; set; } = string.Empty;
		public string FormatName { get; set; } = string.Empty;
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
		public Dictionary<string, string> Metadata { get; init; } = new();
		public string ThumbnailPath { get; init; } = string.Empty;
		public bool ProbingError { get; set; }
		public string ProbeErrorMessage { get; set; } = string.Empty;
		public bool IsMissing { get; set; }
		public string FileHash { get; set; } = string.Empty;
		public DateTime LastScanned { get; set; }
		public int ScanCount { get; set; }
		internal WatchEntry Watch { get; set; }

		/// <summary>What the active filter of the list saw first. It stays, so that Next and Previous follow the rows that are shown.</summary>
		internal WatchEntry? WatchInFilter { get; set; }

		public string DurationFormatted => _durationFormatted;
		public string FileSizeFormatted => _fileSizeFormatted;
		public string Resolution => Width > 0 && Height > 0 ? $"{Width}x{Height}" : string.Empty;
		public bool HasVideo => Width > 0 && Height > 0;

		public const long MaxSafeDurationMs = 864_000_000_000L; // 10,000 days, safely within TimeSpan.MaxValue

		public static string FormatTime(long ms)
		{
			ms = Math.Clamp(ms, 0, MaxSafeDurationMs);
			var ts = TimeSpan.FromMilliseconds(ms);
			return ts.TotalHours >= 1
				? $"{(long)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
				: $"{ts.Minutes:D2}:{ts.Seconds:D2}";
		}

		public static string FormatFileSize(long bytes)
		{
			bytes = Math.Max(0, bytes);
			int unit = 0;
			double size = bytes;
			while (size >= 1024 && unit < SizeUnits.Length - 1)
			{
				size /= 1024;
				unit++;
			}
			return $"{size:F2} {SizeUnits[unit]}";
		}

		internal VideoFileInfo WithRelinkedPath(string newFilePath) => new()
		{
			Watch = Watch,
			WatchInFilter = WatchInFilter,
			FilePath = newFilePath,
			Filename = System.IO.Path.GetFileName(newFilePath),
			Extension = System.IO.Path.GetExtension(newFilePath),
			Directory = System.IO.Path.GetDirectoryName(newFilePath) ?? string.Empty,
			FileSize = FileSize,
			LastModified = LastModified,
			LastAccessed = LastAccessed,
			CreationDate = CreationDate,
			DurationMs = DurationMs,
			Width = Width,
			Height = Height,
			FrameRate = FrameRate,
			VideoBitrate = VideoBitrate,
			VideoCodec = VideoCodec,
			FormatName = FormatName,
			PixelFormat = PixelFormat,
			AspectRatio = AspectRatio,
			HasAudio = HasAudio,
			AudioChannels = AudioChannels,
			AudioSampleRate = AudioSampleRate,
			AudioBitrate = AudioBitrate,
			AudioCodec = AudioCodec,
			Title = Title,
			Artist = Artist,
			Album = Album,
			Genre = Genre,
			Comment = Comment,
			Metadata = new Dictionary<string, string>(Metadata, StringComparer.OrdinalIgnoreCase),
			ThumbnailPath = ThumbnailPath,
			ProbingError = ProbingError,
			ProbeErrorMessage = ProbeErrorMessage,
			FileHash = FileHash,
			LastScanned = LastScanned,
			ScanCount = ScanCount
		};
	}

	public sealed record ScanProgress(
		ScanStatus Status,
		int Current,
		int Total,
		int DiscoveredCount,
		string Message,
		string? FilePath = null);
}
