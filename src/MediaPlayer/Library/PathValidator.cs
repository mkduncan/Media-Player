using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public static class PathValidator
	{
		private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			".mp4", ".avi", ".mkv", ".mov", ".wmv", ".flv", ".webm", ".m4v",
			".mpg", ".mpeg", ".3gp", ".3g2", ".asf", ".rm", ".rmvb", ".vob",
			".ts", ".mts", ".m2ts", ".f4v", ".ogv", ".divx", ".xvid", ".qt",
			".mxf", ".gxf", ".dv", ".amv", ".nsv", ".yuv", ".y4m", ".mjpeg",
			".h264", ".h265", ".hevc", ".265", ".264", ".vc1", ".av1", ".vp8", ".vp9",
			".webp", ".gif", ".apng", ".heif", ".heic", ".avif"
		};

		/// <summary>Open-file dialog filter listing every extension the player accepts.</summary>
		public static string VideoOpenDialogFilter =>
			$"{UiStrings.Get("Filter_VideoFiles")}|{string.Join(';', AllowedExtensions.Order(StringComparer.OrdinalIgnoreCase).Select(e => "*" + e))}|{UiStrings.Get("Filter_AllFiles")}|*.*";

		public static bool IsVideoFile(string? extension)
		{
			if (string.IsNullOrWhiteSpace(extension)) return false;
			if (!extension.StartsWith(".", StringComparison.Ordinal)) extension = "." + extension;
			return AllowedExtensions.Contains(extension);
		}

		public static bool IsNonLocalOrDevicePrefix(string? path)
		{
			if (string.IsNullOrWhiteSpace(path)) return false;
			var trimmed = path.TrimStart();
			if (trimmed.Length < 2) return false;
			char c0 = trimmed[0];
			char c1 = trimmed[1];
			return (c0 == '\\' || c0 == '/') && (c1 == '\\' || c1 == '/');
		}

		public static bool IsLocalAbsolutePath(string? path)
		{
			if (string.IsNullOrWhiteSpace(path)) return false;
			var trimmed = path.Trim();
			if (IsNonLocalOrDevicePrefix(trimmed)) return false;
			return trimmed.Length >= 3
				&& char.IsAsciiLetter(trimmed[0])
				&& trimmed[1] == ':'
				&& (trimmed[2] == '\\' || trimmed[2] == '/');
		}

		public static bool TryNormalizePath(string? path, out string normalized)
		{
			normalized = string.Empty;
			if (string.IsNullOrWhiteSpace(path)) return false;
			try
			{
				normalized = Path.GetFullPath(path.Trim());
				return true;
			}
			catch
			{
				return false;
			}
		}

		public static bool TryCreateFileUri(string path, [NotNullWhen(true)] out Uri? uri)
		{
			uri = null;
			if (!TryNormalizePath(path, out var fullPath)) return false;
			if (!IsLocalAbsolutePath(fullPath)) return false;
			try
			{
				uri = new Uri(fullPath, UriKind.Absolute);
				return uri.IsFile && !uri.IsUnc && string.IsNullOrEmpty(uri.Host);
			}
			catch
			{
				uri = null;
				return false;
			}
		}

		/// <summary>
		/// Resolves a local drive-letter path or hostless <c>file:///</c> URI to a normalized local filesystem path.
		/// Rejects UNC shares, <c>file://host</c> URIs, device namespaces (<c>\\.\</c>), extended-length
		/// prefixes (<c>\\?\</c>), and all non-<c>file:</c> URI schemes before touching the filesystem.
		/// </summary>
		public static bool TryGetLocalFilePath(string input, out string path)
		{
			path = string.Empty;
			if (string.IsNullOrWhiteSpace(input)) return false;
			input = input.Trim();
			if (IsNonLocalOrDevicePrefix(input)) return false;

			if (Uri.TryCreate(input, UriKind.Absolute, out var uri) && uri.Scheme.Length > 1)
			{
				if (!uri.IsFile || uri.IsUnc || !string.IsNullOrEmpty(uri.Host))
				{
					return false;
				}
				try
				{
					var local = uri.LocalPath;
					if (IsNonLocalOrDevicePrefix(local)) return false;
					if (!TryNormalizePath(local, out var normalizedUriPath)) return false;
					if (!IsLocalAbsolutePath(normalizedUriPath)) return false;
					path = normalizedUriPath;
					return true;
				}
				catch
				{
					return false;
				}
			}

			if (!TryNormalizePath(input, out var normalized)) return false;
			if (!IsLocalAbsolutePath(normalized)) return false;
			path = normalized;
			return true;
		}

		public static bool TryGetFilePath(string input, out string path) =>
			TryGetLocalFilePath(input, out path);

		/// <summary>True when <paramref name="path"/> equals <paramref name="root"/> or lies inside it.
		/// Unlike a raw prefix test, <c>C:\Media</c> does not contain <c>C:\MediaBackup</c>.</summary>
		public static bool IsSameOrUnder(string path, string root)
		{
			var trimmedRoot = Path.TrimEndingDirectorySeparator(root);
			var trimmedPath = Path.TrimEndingDirectorySeparator(path);
			if (!trimmedPath.StartsWith(trimmedRoot, StringComparison.OrdinalIgnoreCase)) return false;
			if (trimmedPath.Length == trimmedRoot.Length) return true;
			var boundary = trimmedPath[trimmedRoot.Length];
			return boundary == Path.DirectorySeparatorChar || boundary == Path.AltDirectorySeparatorChar
				|| Path.EndsInDirectorySeparator(root);
		}

		public static bool IsDirectorySafeToScan(string? directory)
		{
			if (string.IsNullOrWhiteSpace(directory)) return false;
			if (!TryNormalizePath(directory, out var normalized)) return false;
			try
			{
				var info = new DirectoryInfo(normalized);
				if (!info.Exists) return false;
				if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
				return !IsInProtectedDirectory(normalized);
			}
			catch
			{
				return false;
			}
		}

		/// <summary>True for the Windows and Program Files folders and everything in them.</summary>
		public static bool IsInProtectedDirectory(string normalized)
		{
			var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
			var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
			var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
			foreach (var protectedRoot in new[] { windows, programFiles, programFilesX86 })
			{
				if (!string.IsNullOrEmpty(protectedRoot) && IsSameOrUnder(normalized, Path.GetFullPath(protectedRoot)))
					return true;
			}
			return false;
		}
	}
}
