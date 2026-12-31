using System;
using System.Collections.Generic;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	internal static class PlaylistExtendedColumns
	{
		private static (string Culture, IReadOnlyList<PlaylistColumnSpec> Specs) s_cache;

		internal static IReadOnlyList<PlaylistColumnSpec> Specs
		{
			get
			{
				if (UiStrings.HasTestResolverOverride) return BuildSpecs();
				var cultureName = System.Globalization.CultureInfo.CurrentUICulture.Name;
				var cached = s_cache;
				if (cached.Specs != null && string.Equals(cached.Culture, cultureName, StringComparison.Ordinal))
				{
					return cached.Specs;
				}
				var built = BuildSpecs();
				s_cache = (cultureName, built);
				return built;
			}
		}

		private static IReadOnlyList<PlaylistColumnSpec> BuildSpecs() => new List<PlaylistColumnSpec>
		{
			new("displayName", UiStrings.Get("Col_displayName"), 220, PlaylistColumns.FormatDisplayName),
			new("title", UiStrings.Get("Col_title"), 160, f => f.Title),
			new("artist", UiStrings.Get("Col_artist"), 120, f => f.Artist),
			new("album", UiStrings.Get("Col_album"), 120, f => f.Album),
			new("genre", UiStrings.Get("Col_genre"), 100, f => f.Genre),
			new("comment", UiStrings.Get("Col_comment"), 160, f => f.Comment),
			new("duration", UiStrings.Get("Col_duration"), 90, f => f.DurationFormatted, (a, b) => a.DurationMs.CompareTo(b.DurationMs)),
			new("durationMs", UiStrings.Get("Col_durationMs"), 100, f => f.DurationMs.ToString(), (a, b) => a.DurationMs.CompareTo(b.DurationMs)),
			new("watched", UiStrings.Get("Col_watched"), 120, PlaylistWatchColumns.DescribeState, PlaylistWatchColumns.CompareState),
			new("lastPlayed", UiStrings.Get("Col_lastPlayed"), 100, PlaylistWatchColumns.DescribeLastPlayed, PlaylistWatchColumns.CompareLastPlayed),
			new("resolution", UiStrings.Get("Col_resolution"), 100, f => f.Resolution, (a, b) => a.Width != b.Width ? a.Width.CompareTo(b.Width) : a.Height.CompareTo(b.Height)),
			new("width", UiStrings.Get("Col_width"), 70, f => f.Width.ToString(), (a, b) => a.Width.CompareTo(b.Width)),
			new("height", UiStrings.Get("Col_height"), 70, f => f.Height.ToString(), (a, b) => a.Height.CompareTo(b.Height)),
			new("frameRate", UiStrings.Get("Col_frameRate"), 90, f => f.FrameRate > 0 ? f.FrameRate.ToString("0.###") : string.Empty, (a, b) => a.FrameRate.CompareTo(b.FrameRate)),
			new("aspectRatio", UiStrings.Get("Col_aspectRatio"), 90, f => f.AspectRatio),
			new("pixelFormat", UiStrings.Get("Col_pixelFormat"), 100, f => f.PixelFormat),
			new("format", UiStrings.Get("Col_format"), 100, f => f.FormatName),
			new("videoCodec", UiStrings.Get("Col_videoCodec"), 110, f => f.VideoCodec),
			new("videoBitrate", UiStrings.Get("Col_videoBitrate"), 110, f => f.VideoBitrate > 0 ? f.VideoBitrate.ToString() : string.Empty, (a, b) => a.VideoBitrate.CompareTo(b.VideoBitrate)),
			new("hasVideo", UiStrings.Get("Col_hasVideo"), 80, f => UiStrings.Get(f.HasVideo ? "Col_Yes" : "Col_No")),
			new("hasAudio", UiStrings.Get("Col_hasAudio"), 80, f => UiStrings.Get(f.HasAudio ? "Col_Yes" : "Col_No")),
			new("audioCodec", UiStrings.Get("Col_audioCodec"), 110, f => f.AudioCodec),
			new("audioChannels", UiStrings.Get("Col_audioChannels"), 100, f => f.AudioChannels > 0 ? f.AudioChannels.ToString() : string.Empty, (a, b) => a.AudioChannels.CompareTo(b.AudioChannels)),
			new("audioSampleRate", UiStrings.Get("Col_audioSampleRate"), 120, f => f.AudioSampleRate > 0 ? f.AudioSampleRate.ToString() : string.Empty, (a, b) => a.AudioSampleRate.CompareTo(b.AudioSampleRate)),
			new("audioBitrate", UiStrings.Get("Col_audioBitrate"), 110, f => f.AudioBitrate > 0 ? f.AudioBitrate.ToString() : string.Empty, (a, b) => a.AudioBitrate.CompareTo(b.AudioBitrate)),
			new("filename", UiStrings.Get("Col_filename"), 180, f => f.Filename),
			new("extension", UiStrings.Get("Col_extension"), 90, f => f.Extension),
			new("directory", UiStrings.Get("Col_directory"), 260, f => f.Directory),
			new("filePath", UiStrings.Get("Col_filePath"), 360, f => f.FilePath),
			new("fileSize", UiStrings.Get("Col_fileSize"), 100, f => f.FileSizeFormatted, (a, b) => a.FileSize.CompareTo(b.FileSize)),
			new("fileSizeBytes", UiStrings.Get("Col_fileSizeBytes"), 120, f => f.FileSize.ToString(), (a, b) => a.FileSize.CompareTo(b.FileSize)),
			new("createdUtc", UiStrings.Get("Col_createdUtc"), 140, f => f.CreationDate == DateTime.MinValue ? string.Empty : f.CreationDate.ToString("u"), (a, b) => a.CreationDate.CompareTo(b.CreationDate)),
			new("modifiedUtc", UiStrings.Get("Col_modifiedUtc"), 140, f => f.LastModified == DateTime.MinValue ? string.Empty : f.LastModified.ToString("u"), (a, b) => a.LastModified.CompareTo(b.LastModified)),
			new("accessedUtc", UiStrings.Get("Col_accessedUtc"), 140, f => f.LastAccessed == DateTime.MinValue ? string.Empty : f.LastAccessed.ToString("u"), (a, b) => a.LastAccessed.CompareTo(b.LastAccessed)),
			new("fileHash", UiStrings.Get("Col_fileHash"), 220, f => f.FileHash),
			new("thumbnailPath", UiStrings.Get("Col_thumbnailPath"), 180, f => f.ThumbnailPath),
			new("lastScannedUtc", UiStrings.Get("Col_lastScannedUtc"), 150, f => f.LastScanned == DateTime.MinValue ? string.Empty : f.LastScanned.ToString("u"), (a, b) => a.LastScanned.CompareTo(b.LastScanned)),
			new("scanCount", UiStrings.Get("Col_scanCount"), 90, f => f.ScanCount.ToString(), (a, b) => a.ScanCount.CompareTo(b.ScanCount)),
			new("probeError", UiStrings.Get("Col_probeError"), 90, f => UiStrings.Get(f.ProbingError ? "Col_Yes" : "Col_No")),
			new("probeErrorMessage", UiStrings.Get("Col_probeErrorMessage"), 220, f => MediaScanner.FormatProbeErrorForDisplay(f.ProbeErrorMessage)),
			new("faceSubjectsCount", UiStrings.Get("Col_faceSubjectsCount"), 105, f => FaceScanMetadata.GetSubjectCount(f) is var c && c >= 0 ? c.ToString() : string.Empty, (a, b) => FaceScanMetadata.GetSubjectCount(a).CompareTo(FaceScanMetadata.GetSubjectCount(b))),
			new("faceSubjects", UiStrings.Get("Col_faceSubjects"), 420, FaceScanMetadata.GetSubjectsDisplay, PlaylistColumns.CompareFaceSubjects),
			new("faceScanHash", UiStrings.Get("Col_faceScanHash"), 180, FaceScanMetadata.GetScanHash),
			new("metadata", UiStrings.Get("Col_metadata"), 300, PlaylistFilterParser.FormatMetadata)
		};
	}
}
