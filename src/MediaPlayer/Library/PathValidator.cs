using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
		public static string VideoOpenDialogFilter { get; } =
			$"Video files|{string.Join(';', AllowedExtensions.Order(StringComparer.OrdinalIgnoreCase).Select(e => "*" + e))}|All files|*.*";

		public static bool IsVideoFile(string? extension)
		{
			if (string.IsNullOrWhiteSpace(extension)) return false;
			if (!extension.StartsWith(".", StringComparison.Ordinal)) extension = "." + extension;
			return AllowedExtensions.Contains(extension);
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

		public static bool TryCreateFileUri(string path, out Uri? uri)
		{
			uri = null;
			if (!TryNormalizePath(path, out var fullPath)) return false;
			try
			{
				uri = new Uri(fullPath, UriKind.Absolute);
				return uri.IsFile;
			}
			catch
			{
				uri = null;
				return false;
			}
		}

		public static bool TryGetFilePath(string input, out string path)
		{
			path = string.Empty;
			if (string.IsNullOrWhiteSpace(input)) return false;
			input = input.Trim();
			if (Uri.TryCreate(input, UriKind.Absolute, out var uri) && uri.IsFile)
			{
				try
				{
					path = uri.LocalPath;
					return TryNormalizePath(path, out path);
				}
				catch
				{
					return false;
				}
			}
			return TryNormalizePath(input, out path);
		}

		public static bool IsValidMediaPath(string? path, IReadOnlyCollection<string>? allowedDirectories)
		{
			if (string.IsNullOrWhiteSpace(path)) return false;
			if (!TryNormalizePath(path, out var normalized)) return false;
			if (!File.Exists(normalized)) return false;
			var extension = Path.GetExtension(normalized);
			if (!IsVideoFile(extension)) return false;
			if (allowedDirectories == null || allowedDirectories.Count == 0) return true;
			return allowedDirectories.Any(dir => TryNormalizePath(dir, out var root) && IsSameOrUnder(normalized, root));
		}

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
				var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
				var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
				var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
				foreach (var protectedRoot in new[] { windows, programFiles, programFilesX86 })
				{
					if (!string.IsNullOrEmpty(protectedRoot) && IsSameOrUnder(normalized, Path.GetFullPath(protectedRoot)))
						return false;
				}
				return true;
			}
			catch
			{
				return false;
			}
		}
	}
}
