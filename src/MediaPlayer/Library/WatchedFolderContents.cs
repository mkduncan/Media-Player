using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MediaPlayer
{
	/// <summary>The videos that are in a watched folder now.</summary>
	/// <param name="Available">False when the folder is not there, for example because its drive is unplugged.</param>
	/// <param name="Complete">False when a folder in it could not be read, so that a file may be there although it is not listed.</param>
	internal sealed record WatchedFolderContents(bool Available, bool Complete, IReadOnlyDictionary<string, MediaScanner.FastFileStat> Files)
	{
		public static WatchedFolderContents Read(string folder, CancellationToken cancellationToken)
		{
			var files = new Dictionary<string, MediaScanner.FastFileStat>(StringComparer.OrdinalIgnoreCase);
			bool complete = true;
			var pending = new Stack<(string Path, int Depth)>();
			if (Directory.Exists(folder)) pending.Push((folder, 0));
			while (pending.TryPop(out var current))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					foreach (var file in MediaScanner.EnumerateFileStats(current.Path).Where(f => PathValidator.IsVideoFile(f.Extension)))
					{
						files[file.FullPath] = file;
					}
					if (current.Depth == Constants.MaxRecursionDepth) continue;
					foreach (var child in Directory.EnumerateDirectories(current.Path).Where(PathValidator.IsDirectorySafeToScan))
					{
						pending.Push((child, current.Depth + 1));
					}
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					complete = false;
					Logger.Log(Logger.Level.Debug, $"Watched folder: could not read '{current.Path}': {ex.Message}");
				}
			}
			// The drive can go away while it is read; then what was found says nothing.
			return new WatchedFolderContents(Directory.Exists(folder), complete, files);
		}

		/// <summary>Whether another program is still writing the file, for example while it is copied into the folder.</summary>
		public static bool IsBeingWritten(string path)
		{
			try
			{
				using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
				return false;
			}
			catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
			{
				return false;
			}
			catch (IOException)
			{
				return true;
			}
		}
	}
}
