using System;
using System.IO;

namespace MediaPlayer
{
	/// <summary>Centralizes per-user storage paths under <c>%LocalAppData%\MediaPlayer</c>.</summary>
	internal static class AppPaths
	{
		public const string DataFolderName = "MediaPlayer";

		public static string DataDirectory { get; } = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			DataFolderName);

		public static string SettingsFilePath { get; } = Path.Combine(DataDirectory, "settings.json");
		public static string PlaylistDatabasePath { get; } = Path.Combine(DataDirectory, "playlist.db");
		public static string DiskCacheDirectory { get; } = Path.Combine(DataDirectory, "DiskCache");
		public static string ThumbnailsDirectory { get; } = Path.Combine(DataDirectory, "thumbnails");
		public static string ModelsDirectory { get; } = Path.Combine(DataDirectory, "Models");
		public static string LogsDirectory { get; } = Path.Combine(DataDirectory, "Logs");
		public static string FaceSnapshotsDirectory { get; } = Path.Combine(DataDirectory, "FaceAnalysisSnapshots");
	}
}
