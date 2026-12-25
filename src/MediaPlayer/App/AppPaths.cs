using System;
using System.IO;
using System.Threading;

namespace MediaPlayer
{
	/// <summary>Centralizes per-user storage paths under <c>%LocalAppData%\MediaPlayer</c>.</summary>
	internal static class AppPaths
	{
		public const string DataFolderName = "MediaPlayer";
		internal const string DataDirectoryEnvVar = "MEDIAPLAYER_DATA_DIR";

		private static readonly AsyncLocal<string?> TestDataDirectoryOverride = new();

		public static string DataDirectory =>
			TestDataDirectoryOverride.Value ?? ResolveDataDirectory(
				Environment.GetEnvironmentVariable(DataDirectoryEnvVar),
				Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

		internal static string ResolveDataDirectory(string? envOverride, string localAppData)
		{
			if (!string.IsNullOrWhiteSpace(envOverride))
			{
				try
				{
					return Path.GetFullPath(envOverride.Trim());
				}
				catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
				{
					// Fall back to the standard profile path if the override is malformed.
				}
			}

			return Path.Combine(localAppData, DataFolderName);
		}

		/// <summary>Redirects all <see cref="AppPaths"/> lookups for the current async/thread execution
		/// context until the returned scope is disposed, isolating in-process tests from the user's profile.</summary>
		internal static IDisposable OverrideDataDirectoryForTests(string path)
		{
			var previous = TestDataDirectoryOverride.Value;
			TestDataDirectoryOverride.Value = Path.GetFullPath(path);
			return new OverrideScope(previous);
		}

		private sealed class OverrideScope(string? previous) : IDisposable
		{
			private int _disposed;

			public void Dispose()
			{
				if (Interlocked.Exchange(ref _disposed, 1) == 0)
				{
					TestDataDirectoryOverride.Value = previous;
				}
			}
		}

		public static string SettingsFilePath => Path.Combine(DataDirectory, "settings.json");
		public static string WatchedFoldersFilePath => Path.Combine(DataDirectory, "watched-folders.json");
		public static string PlaylistDatabasePath => Path.Combine(DataDirectory, "playlist.db");
		public static string DiskCacheDirectory => Path.Combine(DataDirectory, "DiskCache");
		public static string ThumbnailsDirectory => Path.Combine(DataDirectory, "thumbnails");
		public static string ModelsDirectory => Path.Combine(DataDirectory, "Models");
		public static string LogsDirectory => Path.Combine(DataDirectory, "Logs");
		public static string FaceSnapshotsDirectory => Path.Combine(DataDirectory, "FaceAnalysisSnapshots");
	}
}
