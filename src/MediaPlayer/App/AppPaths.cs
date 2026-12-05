using System;
using System.IO;

namespace MediaPlayer
{
	/// <summary>Centralizes per-user storage paths under <c>%LocalAppData%\MediaPlayer</c>.</summary>
	internal static class AppPaths
	{
		public const string DataFolderName = "MediaPlayer";
		internal const string DataDirectoryEnvVar = "MEDIAPLAYER_DATA_DIR";

		public static string DataDirectory { get; } = ResolveDataDirectory(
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

		public static string SettingsFilePath { get; } = Path.Combine(DataDirectory, "settings.json");
		public static string PlaylistDatabasePath { get; } = Path.Combine(DataDirectory, "playlist.db");
		public static string DiskCacheDirectory { get; } = Path.Combine(DataDirectory, "DiskCache");
		public static string ThumbnailsDirectory { get; } = Path.Combine(DataDirectory, "thumbnails");
		public static string ModelsDirectory { get; } = Path.Combine(DataDirectory, "Models");
		public static string LogsDirectory { get; } = Path.Combine(DataDirectory, "Logs");
		public static string FaceSnapshotsDirectory { get; } = Path.Combine(DataDirectory, "FaceAnalysisSnapshots");
	}
}
