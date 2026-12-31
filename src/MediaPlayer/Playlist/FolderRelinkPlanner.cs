using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MediaPlayer
{
	internal readonly record struct MissingFolderCandidate(string FolderPath, int MissingFileCount);

	internal readonly record struct FolderRelinkResult(
		int RelinkedMediaFiles,
		int RelinkedBookmarks,
		int RelinkedPlaybackPositions,
		int RelinkedTrackPreferences,
		int RelinkedFaceLinks,
		bool Failed = false,
		int RelinkedWatchHistory = 0);

	/// <summary>
	/// Pure path-normalization, missing-folder detection, and verified mapping builder for
	/// relinking a moved media folder (including moves across drive letters).
	/// </summary>
	internal static class FolderRelinkPlanner
	{
		public static string? NormalizeFolderRoot(string? folderPath)
		{
			if (string.IsNullOrWhiteSpace(folderPath)) return null;
			if (!PathValidator.TryGetLocalFilePath(folderPath, out var localPath)) return null;
			try
			{
				var full = Path.GetFullPath(localPath);
				var root = Path.GetPathRoot(full);
				if (!string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\', '/') + "\\", root, StringComparison.OrdinalIgnoreCase))
				{
					return root;
				}
				return full.TrimEnd('\\', '/');
			}
			catch
			{
				return null;
			}
		}

		public static bool TryRewritePath(
			string? filePath,
			string? oldFolderRoot,
			string? newFolderRoot,
			out string rewrittenPath)
		{
			rewrittenPath = string.Empty;
			if (string.IsNullOrWhiteSpace(filePath)) return false;

			var normOld = NormalizeFolderRoot(oldFolderRoot);
			var normNew = NormalizeFolderRoot(newFolderRoot);
			if (normOld == null || normNew == null) return false;
			if (!PathValidator.TryGetLocalFilePath(filePath, out var localFile)) return false;

			string fullFile;
			try
			{
				fullFile = Path.GetFullPath(localFile);
			}
			catch
			{
				return false;
			}

			string oldPrefix = normOld.EndsWith('\\') ? normOld : normOld + "\\";
			if (!fullFile.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			string relative = fullFile.Substring(oldPrefix.Length).TrimStart('\\', '/');
			if (relative.Length == 0) return false;

			string combined;
			try
			{
				combined = Path.GetFullPath(Path.Combine(normNew, relative));
			}
			catch
			{
				return false;
			}

			return PathValidator.TryGetLocalFilePath(combined, out rewrittenPath);
		}

		/// <summary>The place of a remembered subtitle file after the move, or its old place when it is not there.</summary>
		public static string RelinkExternalSubtitle(string subtitlePath, string? oldRoot, string? newRoot) =>
			!string.IsNullOrWhiteSpace(subtitlePath) &&
			!string.IsNullOrWhiteSpace(oldRoot) &&
			!string.IsNullOrWhiteSpace(newRoot) &&
			TryRewritePath(subtitlePath, oldRoot, newRoot, out var rewritten) &&
			File.Exists(rewritten)
				? rewritten
				: subtitlePath;

		/// <summary>The place of a remembered folder after the move, or its old place when it is not there.</summary>
		public static string RelinkFolder(string folderPath, string? oldRoot, string? newRoot) =>
			TryRewritePath(Path.Combine(folderPath, "_"), oldRoot, newRoot, out var rewritten) &&
			Path.GetDirectoryName(rewritten) is { } moved &&
			Directory.Exists(moved)
				? moved
				: folderPath;

		public static List<MissingFolderCandidate> FindMissingFolderCandidates(
			IEnumerable<string>? filePaths,
			Func<string, bool>? fileExists = null,
			Func<string, bool>? directoryExists = null)
		{
			var result = new List<MissingFolderCandidate>();
			if (filePaths == null) return result;

			fileExists ??= File.Exists;
			directoryExists ??= Directory.Exists;

			var missingByDrive = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
			var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var raw in filePaths)
			{
				if (string.IsNullOrWhiteSpace(raw)) continue;
				if (!PathValidator.TryGetLocalFilePath(raw, out var localFile)) continue;
				string fullFile;
				try
				{
					fullFile = Path.GetFullPath(localFile);
				}
				catch
				{
					continue;
				}
				if (!seenFiles.Add(fullFile)) continue;
				if (fileExists(fullFile)) continue;

				string? dir = Path.GetDirectoryName(fullFile);
				if (string.IsNullOrEmpty(dir)) continue;
				string? root = Path.GetPathRoot(dir);
				if (string.IsNullOrEmpty(root)) continue;

				if (!missingByDrive.TryGetValue(root, out var list))
				{
					list = new List<string>();
					missingByDrive[root] = list;
				}
				list.Add(dir);
			}

			var candidateCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

			foreach (var (driveRoot, dirs) in missingByDrive)
			{
				bool driveExists = directoryExists(driveRoot);
				if (!driveExists)
				{
					// Entire drive letter vanished (e.g. Z:\OldLib\Sub0..Sub9): group by longest common
					// directory prefix on that drive (falling back to drive root if files sit directly on Z:\).
					var common = ComputeLongestCommonDirectoryPrefix(dirs, driveRoot);
					candidateCounts[common] = candidateCounts.GetValueOrDefault(common) + dirs.Count;
					continue;
				}

				foreach (var dir in dirs)
				{
					var topMissing = dir;
					if (!directoryExists(topMissing))
					{
						var cur = topMissing;
						while (true)
						{
							var parent = Path.GetDirectoryName(cur);
							if (string.IsNullOrEmpty(parent) ||
								string.Equals(cur, driveRoot, StringComparison.OrdinalIgnoreCase))
							{
								break;
							}
							if (directoryExists(parent))
							{
								topMissing = cur;
								break;
							}
							cur = parent;
							topMissing = cur;
						}
					}

					var normalized = NormalizeFolderRoot(topMissing) ?? driveRoot;
					candidateCounts[normalized] = candidateCounts.GetValueOrDefault(normalized) + 1;
				}
			}

			foreach (var (folder, count) in candidateCounts
				.OrderByDescending(kv => kv.Value)
				.ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
			{
				result.Add(new MissingFolderCandidate(folder, count));
			}

			return result;
		}

		public static List<(string OldPath, string NewPath)> BuildRelinkMappings(
			IEnumerable<string>? trackedPaths,
			string? oldFolderRoot,
			string? newFolderRoot,
			Func<string, bool>? fileExists = null)
		{
			var mappings = new List<(string OldPath, string NewPath)>();
			if (trackedPaths == null) return mappings;

			var normOld = NormalizeFolderRoot(oldFolderRoot);
			var normNew = NormalizeFolderRoot(newFolderRoot);
			if (normOld == null || normNew == null) return mappings;
			if (string.Equals(normOld, normNew, StringComparison.OrdinalIgnoreCase)) return mappings;

			fileExists ??= File.Exists;
			var seen = new HashSet<string>(StringComparer.Ordinal);
			// One file keeps one spelling: that of an entry which is already in the new folder, else the first one found.
			var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			var candidates = new List<(string OldPath, string NewPath)>();

			foreach (var raw in trackedPaths)
			{
				if (string.IsNullOrWhiteSpace(raw) || !seen.Add(raw)) continue;
				if (TryRewritePath(raw, normOld, normNew, out var newPath))
				{
					candidates.Add((raw, newPath));
				}
				else
				{
					spelling.TryAdd(raw, raw);
				}
			}

			foreach (var (oldPath, newPath) in candidates)
			{
				if (!spelling.TryGetValue(newPath, out var target))
				{
					if (!fileExists(newPath)) continue;
					spelling[newPath] = target = newPath;
				}
				else if (!fileExists(target))
				{
					continue;
				}
				mappings.Add((oldPath, target));
			}

			return mappings;
		}

		private static string ComputeLongestCommonDirectoryPrefix(IReadOnlyList<string> dirs, string driveRoot)
		{
			if (dirs.Count == 0) return driveRoot;
			string[] SplitSegments(string path)
			{
				var rel = path.Substring(Math.Min(path.Length, driveRoot.Length)).Trim('\\', '/');
				return rel.Length == 0
					? Array.Empty<string>()
					: rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
			}

			var common = SplitSegments(dirs[0]);
			int commonLen = common.Length;
			for (int i = 1; i < dirs.Count && commonLen > 0; i++)
			{
				var segs = SplitSegments(dirs[i]);
				int max = Math.Min(commonLen, segs.Length);
				int matched = 0;
				while (matched < max && string.Equals(common[matched], segs[matched], StringComparison.OrdinalIgnoreCase))
				{
					matched++;
				}
				commonLen = matched;
			}

			if (commonLen == 0) return driveRoot;
			var combined = Path.Combine(driveRoot, Path.Combine(common.Take(commonLen).ToArray()));
			return NormalizeFolderRoot(combined) ?? driveRoot;
		}
	}
}
