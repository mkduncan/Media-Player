using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;

namespace MediaPlayer
{
	public sealed class PlaylistSortEntryDto
	{
		public string ColumnKey { get; set; } = string.Empty;
		public string Order { get; set; } = "Ascending";
	}

	public sealed class UserSettings
	{
		public const int CurrentSettingsVersion = 11;
		public string SettingsVersion { get; set; } = "11";
		public UITheme Theme { get; set; } = UITheme.ModernDark;
		public int VolumePercent { get; set; } = Constants.DefaultVolumePercent;
		public bool IsMuted { get; set; }
		public int WindowX { get; set; }
		public int WindowY { get; set; }
		/// <summary>0 until the program was closed once. Its window then has the size that fits the screen.</summary>
		public int WindowWidth { get; set; }
		public int WindowHeight { get; set; }
		public FormWindowState WindowState { get; set; } = FormWindowState.Normal;
		public int SplitterDistance { get; set; }
		public PlaylistViewMode PlaylistViewMode { get; set; } = PlaylistViewMode.Details;
		public VideoDisplayMode DisplayMode { get; set; } = VideoDisplayMode.FitFrame;
		public ShuffleMode ShuffleMode { get; set; } = ShuffleMode.None;
		public LoopMode LoopMode { get; set; } = LoopMode.None;
		public bool FaceAnalysisEnabled { get; set; }
		public bool FaceAnalysisShowBoxes { get; set; } = true;
		public bool FaceAnalysisEstimateAgeGender { get; set; }
		public bool FaceAnalysisEstimateRace { get; set; }
		public bool FaceAnalysisAutoScanPlaylist { get; set; }
		public bool FaceAnalysisLinkAcrossVideos { get; set; }
		public bool FaceAnalysisConsentAccepted { get; set; }

		/// <summary>Legacy v1.0.0 combined attribute toggle; migrated on load and omitted when saving.</summary>
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
		public bool? FaceAnalysisEstimateAttributes { get; set; }
		public string? LastScannedDirectory { get; set; }
		public float PlaybackRate { get; set; } = 1.0f;
		public bool PlayOnAdd { get; set; } = true;
		public bool ResumePlayback { get; set; } = true;
		public bool RememberTrackPreferences { get; set; } = true;
		public bool ShowSeekBarBookmarkTicks { get; set; } = true;
		public bool ShowInWindowsMediaControls { get; set; } = true;
		/// <summary>Empty for Windows' default device. The name is for the time while the device is not there.</summary>
		public string SoundDeviceId { get; set; } = string.Empty;
		public string SoundDeviceName { get; set; } = string.Empty;
		public bool AutoLoadSidecarSubtitles { get; set; } = true;
		public string PreferredAudioLanguage { get; set; } = string.Empty;
		public string PreferredSubtitleLanguage { get; set; } = string.Empty;
		public List<string> ExtraSubtitleFolders { get; set; } = new();
		public List<string> WatchedFolders { get; set; } = new();
		public bool WatchAddedFolders { get; set; }
		public string? SnapshotDirectory { get; set; }
		public PictureAdjustments Picture { get; set; } = new();
		public EqualizerSettings Equalizer { get; set; } = new();
		public SubtitleLook Subtitles { get; set; } = new();
		public AudioNormalizationMode AudioNormalization { get; set; } = AudioNormalizationMode.None;
		public VideoRotation VideoRotation { get; set; } = VideoRotation.Rotate0;
		public bool ShowExtendedPlaylistColumns { get; set; }
		public int PlaylistFilterFieldIndex { get; set; }
		public string PlaylistFilterSearch { get; set; } = string.Empty;
		public List<string> PlaylistColumnOrderKeys { get; set; } = new();
		public List<string> HiddenPlaylistColumnKeys { get; set; } = new();
		public Dictionary<string, int> PlaylistColumnWidths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
		public List<PlaylistSortEntryDto> PlaylistSortStack { get; set; } = new();
		public List<string> PlayNextQueue { get; set; } = new();
		public int TextSizePercent { get; set; } = UiTextScale.DefaultPercent;

		/// <summary>Also keeps folders that are not there now, because their drive may be unplugged.</summary>
		public static List<string> SanitizeWatchedFolders(IEnumerable<string>? folders) =>
			SanitizeExtraSubtitleFolders(folders).Where(folder => !PathValidator.IsInProtectedDirectory(folder)).ToList();

		public static List<string> SanitizeExtraSubtitleFolders(IEnumerable<string>? folders)
		{
			var result = new List<string>();
			if (folders == null) return result;
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var raw in folders)
			{
				if (string.IsNullOrWhiteSpace(raw)) continue;
				if (!Path.IsPathFullyQualified(raw.Trim())) continue;
				if (!PathValidator.TryGetLocalFilePath(raw, out var normalized)) continue;
				var trimmed = Path.TrimEndingDirectorySeparator(normalized);
				if (seen.Add(trimmed))
				{
					result.Add(trimmed);
				}
			}
			return result;
		}

		public static string GetSettingsFilePath()
		{
			Directory.CreateDirectory(AppPaths.DataDirectory);
			return AppPaths.SettingsFilePath;
		}

		private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

		// Debounced async saves and the synchronous save on close must never interleave on the same file,
		// and an older snapshot that was waiting for the gate must never overwrite a newer one.
		private static readonly SemaphoreSlim SaveGate = new(1, 1);
		private static readonly Dictionary<string, long> LastWrittenSnapshot = new(StringComparer.OrdinalIgnoreCase);
		private static long _snapshotCounter;
		private readonly long _snapshot = Interlocked.Increment(ref _snapshotCounter);

		public static UserSettings Load() => LoadFromPath(GetSettingsFilePath());

		public static UserSettings LoadFromPath(string path)
		{
			if (!File.Exists(path)) return new UserSettings();
			try
			{
				var json = File.ReadAllText(path);
				var settings = JsonSerializer.Deserialize<UserSettings>(json) ?? new UserSettings();
				settings.MigrateLegacySettings();
				return settings;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
			{
				Logger.Log(Logger.Level.Warning, $"Failed to load settings: {ex.Message}");
				return new UserSettings();
			}
		}

		internal void MigrateLegacySettings()
		{
			bool hasNewerVersion = int.TryParse(SettingsVersion, out var parsedVersion) && parsedVersion > CurrentSettingsVersion;
			if (hasNewerVersion)
			{
				Logger.Log(Logger.Level.Warning,
					$"Settings file declares version '{SettingsVersion}', newer than supported version {CurrentSettingsVersion}; unknown fields were ignored and version tag preserved.");
			}

			if (FaceAnalysisEstimateAttributes.HasValue)
			{
				if (FaceAnalysisEstimateAttributes.Value && !FaceAnalysisEstimateAgeGender && !FaceAnalysisEstimateRace)
				{
					FaceAnalysisEstimateAgeGender = true;
					FaceAnalysisEstimateRace = true;
				}
				FaceAnalysisEstimateAttributes = null;
			}

			PlaybackRate = float.IsFinite(PlaybackRate)
				? Math.Clamp(PlaybackRate, 0.25f, 4.0f)
				: 1.0f;
			VolumePercent = Math.Clamp(VolumePercent, 0, 100);
			Picture ??= new PictureAdjustments();
			Picture.Sanitize();
			Equalizer ??= new EqualizerSettings();
			Equalizer.Sanitize();
			PlaylistColumnOrderKeys ??= new();
			HiddenPlaylistColumnKeys ??= new();
			PlaylistColumnWidths = PlaylistColumnLayout.SanitizeColumnWidths(PlaylistColumnWidths);
			PlaylistSortStack ??= new();
			PlayNextQueue = MediaPlayer.PlayNextQueue.SanitizeEntries(PlayNextQueue);
			TextSizePercent = UiTextScale.ClampPercent(TextSizePercent);
			ExtraSubtitleFolders = SanitizeExtraSubtitleFolders(ExtraSubtitleFolders);
			WatchedFolders = SanitizeWatchedFolders(WatchedFolders);
			PreferredAudioLanguage = PreferredTrackLanguageHelper.SanitizeLanguageCode(PreferredAudioLanguage, allowOff: false);
			PreferredSubtitleLanguage = PreferredTrackLanguageHelper.SanitizeLanguageCode(PreferredSubtitleLanguage, allowOff: true);
			if (!string.IsNullOrWhiteSpace(SnapshotDirectory))
			{
				SnapshotDirectory = PathValidator.TryGetLocalFilePath(SnapshotDirectory, out var validSnapDir)
					? validSnapDir
					: null;
			}
			else
			{
				SnapshotDirectory = null;
			}

			if (!hasNewerVersion)
			{
				SettingsVersion = CurrentSettingsVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
			}
		}

		public void Save()
		{
			SaveGate.Wait();
			try
			{
				WriteIfNewest(GetSettingsFilePath(), JsonSerializer.Serialize(this, SerializerOptions));
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Warning, $"Failed to save settings: {ex.Message}");
			}
			finally
			{
				SaveGate.Release();
			}
		}

		public Task SaveAsync(CancellationToken cancellationToken = default) =>
			SaveToPathAsync(GetSettingsFilePath(), cancellationToken);

		public async Task SaveToPathAsync(string path, CancellationToken cancellationToken = default)
		{
			var json = JsonSerializer.Serialize(this, SerializerOptions);
			await SaveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				await Task.Run(() => WriteIfNewest(path, json), CancellationToken.None).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Warning, $"Failed to save settings: {ex.Message}");
			}
			finally
			{
				SaveGate.Release();
			}
		}

		/// <summary>Caller holds <see cref="SaveGate"/>.</summary>
		private void WriteIfNewest(string path, string contents)
		{
			var fullPath = Path.GetFullPath(path);
			if (LastWrittenSnapshot.TryGetValue(fullPath, out var last) && _snapshot < last) return;
			WriteAtomically(fullPath, contents);
			LastWrittenSnapshot[fullPath] = _snapshot;
		}

		/// <summary>Writes to a sibling temp file and moves it over the target, so a crash or power loss
		/// mid-write can never leave a truncated settings file.</summary>
		private static void WriteAtomically(string path, string contents)
		{
			var tempPath = path + ".tmp";
			File.WriteAllText(tempPath, contents);
			File.Move(tempPath, path, overwrite: true);
		}
	}
}
