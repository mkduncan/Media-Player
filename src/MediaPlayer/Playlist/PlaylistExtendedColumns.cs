using System;
using System.Collections.Generic;
using MediaPlayer.FaceAnalysis;

namespace MediaPlayer
{
	internal static class PlaylistExtendedColumns
	{
		internal static readonly IReadOnlyList<PlaylistColumnSpec> Specs = new List<PlaylistColumnSpec>
		{
			new("displayName", "Display Name", 220, f => PlaylistFilterParser.GetDisplayName(f)),
			new("title", "Title", 160, f => f.Title),
			new("artist", "Artist", 120, f => f.Artist),
			new("album", "Album", 120, f => f.Album),
			new("genre", "Genre", 100, f => f.Genre),
			new("comment", "Comment", 160, f => f.Comment),
			new("duration", "Duration", 90, f => f.DurationFormatted, (a, b) => a.DurationMs.CompareTo(b.DurationMs)),
			new("durationMs", "Duration (ms)", 100, f => f.DurationMs.ToString(), (a, b) => a.DurationMs.CompareTo(b.DurationMs)),
			new("resolution", "Resolution", 100, f => f.Resolution, (a, b) => a.Width != b.Width ? a.Width.CompareTo(b.Width) : a.Height.CompareTo(b.Height)),
			new("width", "Width", 70, f => f.Width.ToString(), (a, b) => a.Width.CompareTo(b.Width)),
			new("height", "Height", 70, f => f.Height.ToString(), (a, b) => a.Height.CompareTo(b.Height)),
			new("frameRate", "Frame Rate", 90, f => f.FrameRate > 0 ? f.FrameRate.ToString("0.###") : string.Empty, (a, b) => a.FrameRate.CompareTo(b.FrameRate)),
			new("aspectRatio", "Aspect Ratio", 90, f => f.AspectRatio),
			new("pixelFormat", "Pixel Format", 100, f => f.PixelFormat),
			new("format", "Format", 100, f => f.FormatName),
			new("videoCodec", "Video Codec", 110, f => f.VideoCodec),
			new("videoBitrate", "Video Bitrate", 110, f => f.VideoBitrate > 0 ? f.VideoBitrate.ToString() : string.Empty, (a, b) => a.VideoBitrate.CompareTo(b.VideoBitrate)),
			new("hasVideo", "Has Video", 80, f => f.HasVideo ? "Yes" : "No"),
			new("hasAudio", "Has Audio", 80, f => f.HasAudio ? "Yes" : "No"),
			new("audioCodec", "Audio Codec", 110, f => f.AudioCodec),
			new("audioChannels", "Audio Channels", 100, f => f.AudioChannels > 0 ? f.AudioChannels.ToString() : string.Empty, (a, b) => a.AudioChannels.CompareTo(b.AudioChannels)),
			new("audioSampleRate", "Audio Sample Rate", 120, f => f.AudioSampleRate > 0 ? f.AudioSampleRate.ToString() : string.Empty, (a, b) => a.AudioSampleRate.CompareTo(b.AudioSampleRate)),
			new("audioBitrate", "Audio Bitrate", 110, f => f.AudioBitrate > 0 ? f.AudioBitrate.ToString() : string.Empty, (a, b) => a.AudioBitrate.CompareTo(b.AudioBitrate)),
			new("filename", "Filename", 180, f => f.Filename),
			new("extension", "Extension", 90, f => f.Extension),
			new("directory", "Directory", 260, f => f.Directory),
			new("filePath", "File Path", 360, f => f.FilePath),
			new("fileSize", "File Size", 100, f => f.FileSizeFormatted, (a, b) => a.FileSize.CompareTo(b.FileSize)),
			new("fileSizeBytes", "File Size (bytes)", 120, f => f.FileSize.ToString(), (a, b) => a.FileSize.CompareTo(b.FileSize)),
			new("createdUtc", "Created (UTC)", 140, f => f.CreationDate == DateTime.MinValue ? string.Empty : f.CreationDate.ToString("u"), (a, b) => a.CreationDate.CompareTo(b.CreationDate)),
			new("modifiedUtc", "Modified (UTC)", 140, f => f.LastModified == DateTime.MinValue ? string.Empty : f.LastModified.ToString("u"), (a, b) => a.LastModified.CompareTo(b.LastModified)),
			new("accessedUtc", "Accessed (UTC)", 140, f => f.LastAccessed == DateTime.MinValue ? string.Empty : f.LastAccessed.ToString("u"), (a, b) => a.LastAccessed.CompareTo(b.LastAccessed)),
			new("fileHash", "File Hash", 220, f => f.FileHash),
			new("thumbnailPath", "Thumbnail Path", 180, f => f.ThumbnailPath),
			new("lastScannedUtc", "Last Scanned (UTC)", 150, f => f.LastScanned == DateTime.MinValue ? string.Empty : f.LastScanned.ToString("u"), (a, b) => a.LastScanned.CompareTo(b.LastScanned)),
			new("scanCount", "Scan Count", 90, f => f.ScanCount.ToString(), (a, b) => a.ScanCount.CompareTo(b.ScanCount)),
			new("probeError", "Probe Error", 90, f => f.ProbingError ? "Yes" : "No"),
			new("probeErrorMessage", "Probe Error Message", 220, f => f.ProbeErrorMessage),
			new("faceSubjectsCount", "Unique Subjects", 105, f => FaceScanMetadata.GetSubjectCount(f) is var c && c >= 0 ? c.ToString() : string.Empty, (a, b) => FaceScanMetadata.GetSubjectCount(a).CompareTo(FaceScanMetadata.GetSubjectCount(b))),
			new("faceSubjects", "Face Subjects", 420, FaceScanMetadata.GetSubjectsDisplay, PlaylistColumns.CompareFaceSubjects),
			new("faceScanHash", "Face Scan Hash", 180, FaceScanMetadata.GetScanHash),
			new("metadata", "Metadata", 300, PlaylistFilterParser.FormatMetadata)
		};
	}
}
