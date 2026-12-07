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
		public string SettingsVersion { get; set; } = "3";
		public UITheme Theme { get; set; } = UITheme.ModernDark;
		public int VolumePercent { get; set; } = Constants.DefaultVolumePercent;
		public bool IsMuted { get; set; }
		public int WindowX { get; set; }
		public int WindowY { get; set; }
		public int WindowWidth { get; set; } = 1200;
		public int WindowHeight { get; set; } = 800;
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
		public int FaceDetectionInputSize { get; set; } = FaceAnalysis.FacePreprocessor.ScfrdDefaultInputSize;
		public float FaceDetectionScoreThreshold { get; set; } = Constants.FaceScanMinDetectionScore;
		public float FaceScanMinFaceSizePx { get; set; } = Constants.FaceScanMinFaceSizePx;
		public bool FaceDetectionEnableSmallFaceTiling { get; set; } = true;

		/// <summary>Legacy v1.0.0 combined attribute toggle; migrated on load and omitted when saving.</summary>
		[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
		public bool? FaceAnalysisEstimateAttributes { get; set; }
		public string? LastScannedDirectory { get; set; }
		public float PlaybackRate { get; set; } = 1.0f;
		public bool PlayOnAdd { get; set; } = true;
		public AudioNormalizationMode AudioNormalization { get; set; } = AudioNormalizationMode.None;
		public VideoRotation VideoRotation { get; set; } = VideoRotation.Rotate0;
		public bool ShowExtendedPlaylistColumns { get; set; }
		public int PlaylistFilterFieldIndex { get; set; }
		public string PlaylistFilterSearch { get; set; } = string.Empty;
		public List<string> PlaylistColumnOrderKeys { get; set; } = new();
		public List<string> HiddenPlaylistColumnKeys { get; set; } = new();
		public List<PlaylistSortEntryDto> PlaylistSortStack { get; set; } = new();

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
			if (FaceAnalysisEstimateAttributes.HasValue)
			{
				if (FaceAnalysisEstimateAttributes.Value && !FaceAnalysisEstimateAgeGender && !FaceAnalysisEstimateRace)
				{
					FaceAnalysisEstimateAgeGender = true;
					FaceAnalysisEstimateRace = true;
				}
				FaceAnalysisEstimateAttributes = null;
			}

			FaceDetectionInputSize = FaceDetectionInputSize is 320 or 480 or 640 or 960
				? FaceDetectionInputSize
				: FaceAnalysis.FacePreprocessor.ScfrdDefaultInputSize;
			FaceDetectionScoreThreshold = float.IsFinite(FaceDetectionScoreThreshold)
				? Math.Clamp(FaceDetectionScoreThreshold, 0.25f, 0.90f)
				: Constants.FaceScanMinDetectionScore;
			FaceScanMinFaceSizePx = float.IsFinite(FaceScanMinFaceSizePx)
				? Math.Clamp(FaceScanMinFaceSizePx, 12f, 256f)
				: Constants.FaceScanMinFaceSizePx;

			SettingsVersion = "3";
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
