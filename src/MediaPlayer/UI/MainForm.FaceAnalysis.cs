using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LibVLCSharp.Shared;
using MediaPlayer.FaceAnalysis;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private FacialAnalyzer? _facialAnalyzer;
		private FaceOnnxModelManager? _faceModelManager;
		private FaceTrackAssigner? _faceTrackAssigner;
		private CancellationTokenSource? _faceAnalysisCts;
		private Task? _faceAnalysisWorker;
		private readonly SemaphoreSlim _faceAnalysisGate = new(1, 1);
		private bool _faceOverlayClearedWhileIdle;
		private string _lastFaceOverlayHash = string.Empty;
		private Task? _faceModelSetupTask;
		private CancellationTokenSource? _faceModelSetupCts;
		private int _liveAnalysisWindowFrames;
		private long _liveAnalysisWindowStartTicks;
		private int _consecutiveBlackLiveFrames;
		private bool _blackLiveCaptureWarned;

		internal const int ConsecutiveBlackFramesWarnThreshold = 5;

		/// <summary>Most recently logged live analysis throughput (analyses/sec).</summary>
		internal double LastLoggedLiveAnalysesPerSecond { get; private set; }

		/// <summary>Current text of the live face-analysis summary label for unit tests.</summary>
		internal string FaceAnalysisSummaryTextForTests => _faceAnalysisSummaryLabel?.Text ?? string.Empty;

		/// <summary>Current tracked face overlay items for unit tests.</summary>
		internal IReadOnlyList<FaceOverlayItem> LastLiveOverlayItemsForTests => _lastLiveOverlayItems;
		private FaceOverlayItem[] _lastLiveOverlayItems = Array.Empty<FaceOverlayItem>();

		/// <summary>Test seam wiring a deterministic analyzer for live in-memory loop verification.</summary>
		internal void AttachLiveFaceAnalyzerForTests(FacialAnalyzer analyzer, bool enableFaceAnalysis = true)
		{
			_facialAnalyzer?.Dispose();
			_facialAnalyzer = analyzer;
			_faceAnalysisEnabled = enableFaceAnalysis;
		}

		/// <summary>Optional test seam overriding the first-use face-analysis consent prompt.</summary>
		[System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
		internal Func<string, bool>? FaceConsentPromptOverride { get; set; }

		/// <summary>Optional test seam observing whether consent has been accepted.</summary>
		internal bool FaceConsentAccepted => _faceAnalysisConsentAccepted;
		internal bool FaceAnalysisEnabledForTests => _faceAnalysisEnabled;
		internal bool FaceModelSetupStartedForTests => _faceModelSetupTask != null;
		internal bool FaceLiveWorkerRunningForTests => _faceAnalysisWorker is { IsCompleted: false };
		internal BackgroundWorkCoordinator BackgroundWorkForTests => _backgroundWork;

		internal static string BuildFaceConsentNoticeText() =>
			"Optional on-device face analysis can detect faces, compute numeric face identity embeddings, " +
			"and optionally estimate age, gender, and race/ethnicity.\n\n" +
			"Storage & Privacy:\n" +
			"• All inference runs locally on this device; no frames or embeddings are uploaded.\n" +
			"• Embeddings are encrypted at rest for your Windows user account (DPAPI) in playlist.db; " +
			"subject names and attribute tags are stored locally under %LocalAppData%\\MediaPlayer\\.\n" +
			"• You can erase stored face data at any time via Tools > Clear Face Data... " +
			"(overwriting freed database pages and truncating the WAL; manually exported JSON playlists and CSV files are not modified).\n\n" +
			"Model Downloads & Licences:\n" +
			"• Models are downloaded on demand and verified by SHA-256.\n" +
			"• OpenCV YuNet (MIT) and OpenCV SFace (Apache-2.0) are permissively licensed.\n" +
			"• Optional InsightFace buffalo_l models are restricted to non-commercial research use; " +
			"FairFace has no published upstream licence.\n\n" +
			"Legal Responsibility:\n" +
			"Inferring demographic attributes such as race or ethnicity from faces is restricted or regulated " +
			"in some jurisdictions (including EU AI Act Article 5(1)(g) and Illinois BIPA). " +
			"You are responsible for ensuring lawful use.\n\n" +
			"Do you consent to enabling local face analysis and downloading the required verified ONNX models?";

		internal bool EnsureFaceAnalysisConsent(string actionDescription)
		{
			if (_faceAnalysisConsentAccepted) return true;

			var message = BuildFaceConsentNoticeText();
			bool accepted;
			if (FaceConsentPromptOverride != null)
			{
				accepted = FaceConsentPromptOverride(message);
			}
			else
			{
				var result = MessageBox.Show(
					this,
					message,
					$"Face Analysis Notice — {actionDescription}",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Information,
					MessageBoxDefaultButton.Button2);
				accepted = result == DialogResult.Yes;
			}

			if (!accepted)
			{
				SetStatus("Face analysis cancelled (consent not granted)");
				return false;
			}

			_faceAnalysisConsentAccepted = true;
			RequestSaveUserSettings();
			return true;
		}

		// ----------------------------------------------------------------
		// Overlay form helpers
		// ----------------------------------------------------------------

		private void EnsureOverlayFormCreated()
		{
			if (_faceOverlayForm != null && !_faceOverlayForm.IsDisposed)
			{
				return;
			}

			_faceOverlayForm = new FaceOverlayForm { DrawBoxes = false };
			_faceOverlayForm.ApplyTheme(_themeColors);
			// Show with this form as owner so it stays above the main window
			// (and therefore above VLC's child HWND), then hide immediately.
			_faceOverlayForm.Show(this);
			_faceOverlayForm.Visible = false;
		}

		// ----------------------------------------------------------------
		// Toggle handlers
		// ----------------------------------------------------------------

		private void RevertFaceAnalysisEnabled(string statusMessage)
		{
			_faceAnalysisEnabled = false;
			_faceAnalysisEnableMenuItem.Checked = false;
			CancelFaceModelSetup();
			StopFaceAnalysisWorker();
			_faceTrackAssigner?.Reset();
			UiHelpers.SafeInvoke(this, () =>
			{
				if (_faceOverlayForm != null && !_faceOverlayForm.IsDisposed)
				{
					_faceOverlayForm.Visible = false;
					_faceOverlayForm.Items = Array.Empty<FaceOverlayItem>();
				}
				_faceAnalysisSummaryBar.Visible = false;
				SetStatus(statusMessage);
				RequestSaveUserSettings();
			}, "FaceAnalysisRevert");
		}

		internal void ToggleFaceAnalysisEnabled()
		{
			if (!_faceAnalysisEnabled && !EnsureFaceAnalysisConsent("Enable Face Detection"))
			{
				_faceAnalysisEnableMenuItem.Checked = false;
				return;
			}

			_faceAnalysisEnabled = !_faceAnalysisEnabled;
			_faceAnalysisEnableMenuItem.Checked = _faceAnalysisEnabled;
			RequestSaveUserSettings();

			if (!_faceAnalysisEnabled)
			{
				CancelFaceModelSetup();
				StopFaceAnalysisWorker();
				_faceTrackAssigner?.Reset();
				UiHelpers.SafeInvoke(this, () =>
				{
					if (_faceOverlayForm != null && !_faceOverlayForm.IsDisposed)
					{
						_faceOverlayForm.Visible = false;
						_faceOverlayForm.Items = Array.Empty<FaceOverlayItem>();
					}

					_faceAnalysisSummaryBar.Visible = false;
				}, "FaceAnalysisDisable");
				SetStatus("Face detection disabled");
				return;
			}

			_faceAnalysisSummaryBar.Visible = true;
			SetStatus("Face detection enabled; preparing models…");
			EnsureFaceModelsAndStartLoop();
		}

		private void ToggleFaceAnalysisEstimateAgeGender()
		{
			if (!_faceAnalysisEstimateAgeGender && !EnsureFaceAnalysisConsent("Estimate Age and Gender"))
			{
				_faceAnalysisAgeGenderMenuItem.Checked = false;
				return;
			}

			_faceAnalysisEstimateAgeGender = !_faceAnalysisEstimateAgeGender;
			_faceAnalysisAgeGenderMenuItem.Checked = _faceAnalysisEstimateAgeGender;
			RequestSaveUserSettings();

			if (!_faceAnalysisEstimateAgeGender)
			{
				_facialAnalyzer?.UnloadGenderAgeModel();
				_faceTrackAssigner?.Reset();
				SetStatus("Age and gender estimation disabled");
				return;
			}

			SetStatus("Age and gender estimation enabled");
			if (_faceAnalysisEnabled && (_facialAnalyzer == null || !_facialAnalyzer.HasGenderAgeModel))
			{
				EnsureFaceModelsAndStartLoop();
			}
		}

		private void ToggleFaceAnalysisEstimateRace()
		{
			if (!_faceAnalysisEstimateRace && !EnsureFaceAnalysisConsent("Estimate Race / Ethnicity"))
			{
				_faceAnalysisRaceMenuItem.Checked = false;
				return;
			}

			_faceAnalysisEstimateRace = !_faceAnalysisEstimateRace;
			_faceAnalysisRaceMenuItem.Checked = _faceAnalysisEstimateRace;
			RequestSaveUserSettings();

			if (!_faceAnalysisEstimateRace)
			{
				_facialAnalyzer?.UnloadEthnicityModel();
				_faceTrackAssigner?.Reset();
				SetStatus("Race/ethnicity estimation disabled");
				return;
			}

			SetStatus("Race/ethnicity estimation enabled");
			if (_faceAnalysisEnabled && (_facialAnalyzer == null || !_facialAnalyzer.HasEthnicityModel))
			{
				EnsureFaceModelsAndStartLoop();
			}
		}

		private void ToggleFaceAnalysisAutoScanPlaylist()
		{
			if (!_faceAnalysisAutoScanPlaylist && !EnsureFaceAnalysisConsent("Auto-Scan Added Videos for Faces"))
			{
				_faceAnalysisAutoScanMenuItem.Checked = false;
				return;
			}

			_faceAnalysisAutoScanPlaylist = !_faceAnalysisAutoScanPlaylist;
			_faceAnalysisAutoScanMenuItem.Checked = _faceAnalysisAutoScanPlaylist;
			RequestSaveUserSettings();

			if (!_faceAnalysisAutoScanPlaylist)
			{
				SetStatus("Automatic playlist face scanning disabled");
				return;
			}

			SetStatus("Automatic playlist face scanning enabled (already-scanned videos will be skipped)");
			if (GetPlaylistSnapshot().Count > 0 && !_backgroundWork.IsBusy(BackgroundWorkKind.FaceScan))
			{
				StartPlaylistFaceScan(triggeredAutomatically: true);
			}
		}

		private void ToggleFaceAnalysisLinkAcrossVideos()
		{
			_faceAnalysisLinkAcrossVideos = !_faceAnalysisLinkAcrossVideos;
			_faceAnalysisLinkAcrossVideosMenuItem.Checked = _faceAnalysisLinkAcrossVideos;
			RequestSaveUserSettings();
			SetStatus(_faceAnalysisLinkAcrossVideos
				? "Cross-video face subject linking enabled (opt-in)"
				: "Cross-video face subject linking disabled (subjects scoped per video)");
		}

		internal Task RefreshVideosAfterSubjectEditForTestsAsync(PlaylistDatabase db, IReadOnlyList<string> paths)
		{
			_playlistDatabase = db;
			return RefreshVideosAfterSubjectEditAsync(paths);
		}

		internal void StartPlaylistFaceScanForTests(bool forceRescan = false, bool triggeredAutomatically = false) =>
			StartPlaylistFaceScan(forceRescan, triggeredAutomatically);

		private void ShowManageFaceSubjectsDialog()
		{
			if (_playlistDatabase == null)
			{
				SetStatus("Playlist database is not ready yet");
				return;
			}

			using var dialog = new ManageFaceSubjectsForm(
				_playlistDatabase,
				_themeColors,
				RefreshVideosAfterSubjectEditAsync);
			dialog.ShowDialog(this);
		}

		private async Task RefreshVideosAfterSubjectEditAsync(IReadOnlyList<string> affectedPaths)
		{
			if (_playlistDatabase == null || affectedPaths.Count == 0) return;
			var updatedPaths = new List<string>();
			var store = new PersistentFaceMetadataStore(_playlistDatabase);

			foreach (var path in affectedPaths)
			{
				var links = await _playlistDatabase.GetVideoFaceSubjectsAsync(path).ConfigureAwait(false);
				var current = GetPlaylistSnapshot().FirstOrDefault(f =>
					string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase))
					?? await _playlistDatabase.GetFileAsync(path).ConfigureAwait(false);
				if (current == null || links.Count == 0) continue;

				// Rebuild derived face metadata strictly from structured DB records so custom names with
				// punctuation (e.g. ";", "|", "(") never corrupt stored tags or summaries.
				var updatedMeta = FaceScanMetadata.RebuildMetadataFromStructuredRecords(current.Metadata, links);

				var updated = ClonePlaylistEntryWithFaceMetadata(current, updatedMeta, current.FileHash);
				await store.SaveFileAsync(updated).ConfigureAwait(false);
				ApplyFaceScanUpdateToPlaylist(updated);
				updatedPaths.Add(updated.FilePath);
			}

			if (updatedPaths.Count > 0)
			{
				await UpdatePlaylistRowsForPathsAsync(updatedPaths).ConfigureAwait(false);
			}
		}

		/// <summary>
		/// One-click command that permanently erases all stored face subjects, embeddings, video-subject links,
		/// <c>face_*</c> metadata tags across <c>playlist.db</c> and volume caches (with <c>secure_delete</c>,
		/// <c>VACUUM</c>, and WAL truncation), quarantined <c>*.corrupt.*</c> copies, temporary snapshots,
		/// and in-memory playlist entries. Surfaces errors instead of falsely reporting success.
		/// </summary>
		internal async Task ClearAllFaceDataAsync(bool confirmPrompt = true)
		{
			if (confirmPrompt)
			{
				var confirm = MessageBox.Show(
					this,
					"Permanently erase all stored face subjects, custom names, encrypted embeddings, face metadata, " +
					"quarantined corrupt database copies, and temporary snapshots from this device?\n\n" +
					"Your video files, playlists, and non-face media metadata will not be touched.\n" +
					"Note: Any playlists or CSV files you previously exported are not modified by this action.",
					"Clear Face Data",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Warning,
					MessageBoxDefaultButton.Button2);
				if (confirm != DialogResult.Yes)
				{
					return;
				}
			}

			SetStatus("Erasing all stored face data…");
			var (cleanedVideos, errors) = await ClearAllFaceDataCoreAsync().ConfigureAwait(false);

			if (errors.Count > 0)
			{
				var summary = $"Clear Face Data completed with {errors.Count} error(s): {errors[0]}";
				await FinishPlaylistFaceScanUiAsync(summary, rowsChanged: cleanedVideos > 0).ConfigureAwait(false);
				if (confirmPrompt)
				{
					UiHelpers.SafeInvoke(this, () => MessageBox.Show(
						this,
						$"Some face data could not be erased:{Environment.NewLine}{Environment.NewLine}{string.Join(Environment.NewLine, errors)}",
						"Clear Face Data — Error",
						MessageBoxButtons.OK,
						MessageBoxIcon.Error), "ClearFaceDataError");
				}
				return;
			}

			await FinishPlaylistFaceScanUiAsync(
				$"Erased all stored face data ({cleanedVideos} {(cleanedVideos == 1 ? "video" : "videos")} cleaned)",
				rowsChanged: cleanedVideos > 0).ConfigureAwait(false);
		}

		internal async Task<(int CleanedVideos, IReadOnlyList<string> Errors)> ClearAllFaceDataCoreAsync()
		{
			var errors = new List<string>();
			int playlistDbCleared = 0;
			int cacheDbCleared = 0;

			// D-8: Stop live face analysis and cancel/drain any active or queued FaceScan job BEFORE erasing databases,
			// so an in-flight scan cannot re-write subjects or tags after Clear Face Data completes.
			CancelFaceModelSetup();
			StopFaceAnalysisWorker(waitForDrain: true);
			_faceTrackAssigner?.Reset();
			UiHelpers.SafeInvoke(this, () =>
			{
				if (_faceOverlayForm != null && !_faceOverlayForm.IsDisposed)
				{
					_faceOverlayForm.Items = Array.Empty<FaceOverlayItem>();
					_faceOverlayForm.Invalidate();
				}
			}, "ClearFaceDataStopOverlay");

			_backgroundWork.Cancel(BackgroundWorkKind.FaceScan);
			bool scanDrained = await _backgroundWork.WaitForKindIdleAsync(BackgroundWorkKind.FaceScan, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
			if (!scanDrained)
			{
				errors.Add("Active face scan did not stop within the cancellation timeout.");
				return (0, errors);
			}

			if (_playlistDatabase != null)
			{
				try
				{
					playlistDbCleared = await _playlistDatabase.ClearAllFaceDataAsync().ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					errors.Add($"Playlist database: {ex.Message}");
				}
			}

			try
			{
				cacheDbCleared = await PersistentDiskDatabase.ClearAllFaceMetadataAsync(CancellationToken.None).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				errors.Add($"Volume cache: {ex.Message}");
			}

			try
			{
				if (Directory.Exists(AppPaths.FaceSnapshotsDirectory))
				{
					foreach (var entry in Directory.EnumerateFileSystemEntries(AppPaths.FaceSnapshotsDirectory))
					{
						try
						{
							if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
							else File.Delete(entry);
						}
						catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
						{
							errors.Add($"Snapshot {Path.GetFileName(entry)}: {ex.Message}");
							Logger.Log(Logger.Level.Warning, $"Face snapshot delete failed: {ex.Message}");
						}
					}
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				errors.Add($"Snapshot directory: {ex.Message}");
				Logger.Log(Logger.Level.Warning, $"Face snapshot directory cleanup failed: {ex.Message}");
			}

			var clearedPaths = new List<string>();
			lock (_stateLock)
			{
				for (int i = 0; i < _playlist.Count; i++)
				{
					var item = _playlist[i];
					if (item.Metadata.Keys.Any(FaceScanMetadata.IsFaceMetadataKey))
					{
						var cleanedMeta = new Dictionary<string, string>(item.Metadata, StringComparer.OrdinalIgnoreCase);
						FaceScanMetadata.RemoveFaceTags(cleanedMeta);
						_playlist[i] = ClonePlaylistEntryWithFaceMetadata(item, cleanedMeta, item.FileHash);
						clearedPaths.Add(item.FilePath);
					}
				}
			}

			if (clearedPaths.Count > 0)
			{
				await UpdatePlaylistRowsForPathsAsync(clearedPaths).ConfigureAwait(false);
			}

			return (Math.Max(Math.Max(playlistDbCleared, cacheDbCleared), clearedPaths.Count), errors);
		}

		// ----------------------------------------------------------------
		// Automated playlist-wide face subject scanning
		// ----------------------------------------------------------------

		internal void StartPlaylistFaceScan(bool forceRescan = false, bool triggeredAutomatically = false)
		{
			if (_isClosing) return;

			if (triggeredAutomatically && !_faceAnalysisConsentAccepted)
			{
				return;
			}

			if (!EnsureFaceAnalysisConsent("Scan Playlist for Faces"))
			{
				return;
			}

			var snapshot = GetPlaylistSnapshot();
			if (snapshot.Count == 0)
			{
				if (!triggeredAutomatically)
				{
					SetStatus("The playlist is empty; nothing to scan for faces");
				}
				return;
			}

			if (_backgroundWork.IsBusy(BackgroundWorkKind.FaceScan))
			{
				if (!triggeredAutomatically)
				{
					SetStatus("A playlist face scan is already in progress");
				}
				return;
			}

			var options = new FaceScanOptions(
				EstimateAgeGender: _faceAnalysisEstimateAgeGender,
				EstimateRace: _faceAnalysisEstimateRace,
				MaxFramesPerVideo: Constants.FaceScanDefaultMaxFramesPerVideo,
				ForceRescan: forceRescan,
				LinkAcrossVideos: _faceAnalysisLinkAcrossVideos,
				DetectorModelName: FaceOnnxModelManager.GetPreferredCachedDetectorFileName(),
				RecognitionModelName: FaceOnnxModelManager.GetPreferredCachedRecognitionFileName());

			SetStatus($"Preparing playlist face scan ({options.DescribeEnabledModules()})…");

			_backgroundWork.Enqueue(BackgroundWorkKind.FaceScan, async (progress, ct) =>
			{
				var store = new PersistentFaceMetadataStore(_playlistDatabase);
				var pendingToScan = new List<VideoFileInfo>();
				int cachedSkipped = 0;
				int missingCount = 0;
				int cachedSubjects = 0;
				var updatedPaths = new List<string>();

				// Phase 1: check saved face_scan_hash attributes before touching ONNX models or ffmpeg,
				// so an unchanged playlist completes immediately without loading models into memory.
				for (int i = 0; i < snapshot.Count; i++)
				{
					ct.ThrowIfCancellationRequested();
					var file = snapshot[i];
					var stat = PlaylistFaceScanner.GetDiskFileIdentity(file.FilePath);
					if (!stat.Exists)
					{
						missingCount++;
						continue;
					}

					var fileHash = PlaylistFaceScanner.ResolveFileIdentityHash(stat);
					if (!FaceScanMetadata.NeedsScan(file.Metadata, fileHash, options))
					{
						cachedSkipped++;
						cachedSubjects += Math.Max(0, FaceScanMetadata.GetSubjectCount(file));
						continue;
					}

					var cached = await store.GetCachedFileAsync(file.FilePath, fileHash).ConfigureAwait(false);
					if (cached != null && !FaceScanMetadata.NeedsScan(cached.Metadata, fileHash, options))
					{
						var mergedMeta = FaceScanMetadata.MergeMetadataPreservingFaceTags(file.Metadata, cached.Metadata);
						var hydrated = ClonePlaylistEntryWithFaceMetadata(file, mergedMeta, fileHash);
						ApplyFaceScanUpdateToPlaylist(hydrated);
						updatedPaths.Add(hydrated.FilePath);
						cachedSkipped++;
						cachedSubjects += Math.Max(0, FaceScanMetadata.GetSubjectCount(hydrated));
						continue;
					}

					pendingToScan.Add(file);
				}

				if (updatedPaths.Count > 0)
				{
					await UpdatePlaylistRowsForPathsAsync(updatedPaths).ConfigureAwait(false);
				}

				if (pendingToScan.Count == 0)
				{
					var upToDateMessage = BuildFaceScanCompletionMessage(
						new PlaylistFaceScanSummary(snapshot.Count, 0, cachedSkipped, 0, missingCount, cachedSubjects),
						options);
					await FinishPlaylistFaceScanUiAsync(upToDateMessage, rowsChanged: updatedPaths.Count > 0).ConfigureAwait(false);
					return;
				}

				// Phase 2: download & verify required ONNX models on demand for the videos that need scanning.
				using var modelManager = new FaceOnnxModelManager();
				FacialAnalyzer? batchAnalyzer = null;
				var extractor = new FfmpegVideoFrameExtractor();
				extractor.FfmpegMissing += OnFfmpegMissing;

				try
				{
					void ReportModelProgress(string msg) =>
						progress.Report(new BackgroundWorkProgress(0, snapshot.Count, msg));

					var detectorPath = await modelManager.EnsureDetectorModelPresentAsync(
						ReportModelProgress,
						ct).ConfigureAwait(false);

					// Default subject recognition uses Apache-2.0 OpenCV SFace so playlist scans never
					// require non-commercial InsightFace buffalo_l models unless age/gender is opted in.
					var recognitionPath = await modelManager.EnsureRecognitionModelPresentAsync(
						ReportModelProgress,
						ct).ConfigureAwait(false);

					if (options.EstimateAgeGender)
					{
						await modelManager.EnsureBuffaloModelsPresentAsync(
							requireGenderAge: true,
							ReportModelProgress,
							ct,
							requireRecognition: false).ConfigureAwait(false);
					}

					var needFairFace = options.EstimateRace || options.EstimateAgeGender;
					var fairFaceAvailable = false;
					if (needFairFace)
					{
						try
						{
							await modelManager.EnsureModelPresentAsync(
								FaceOnnxModelManager.FairFaceEthnicityFileName,
								FaceOnnxModelManager.FairFaceDownloadUrl,
								ct,
								ReportModelProgress).ConfigureAwait(false);
							fairFaceAvailable = true;
						}
						catch (OperationCanceledException)
						{
							throw;
						}
						catch (Exception ex)
						{
							Logger.Log(Logger.Level.Warning,
								$"Playlist face scan: FairFace model unavailable, continuing with fallback: {ex.Message}");
						}
					}

					// App2-E5: Construct via the shared production factory so product scans and FaceEval run identical configuration.
					var genderAgePath = options.EstimateAgeGender
						? FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloGenderAgeFileName)
						: null;
					var ethnicityPath = fairFaceAvailable
						? FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.FairFaceEthnicityFileName)
						: null;
					batchAnalyzer = FacialAnalyzer.CreateForPlaylistScan(
						detectorPath,
						recognitionPath,
						genderAgePath,
						ethnicityPath,
						skipAttributesOnLowQualityFaces: true);

					if (!batchAnalyzer.HasWorkingDetector)
					{
						UiHelpers.SafeInvoke(this, () => SetStatus("Playlist face scan: face detector model could not be loaded (see log)"), "FaceScanNoDetector");
						return;
					}

					if (!batchAnalyzer.HasRecognitionModel)
					{
						UiHelpers.SafeInvoke(this, () => SetStatus("Playlist face scan: face recognition model could not be loaded (see log)"), "FaceScanNoRecognition");
						return;
					}

					var effectiveOptions = options with
					{
						EstimateAgeGender = options.EstimateAgeGender && (batchAnalyzer.HasGenderAgeModel || batchAnalyzer.HasEthnicityModel),
						EstimateRace = options.EstimateRace && batchAnalyzer.HasEthnicityModel,
						DetectorModelName = batchAnalyzer.DetectorModelName,
						RecognitionModelName = batchAnalyzer.RecognitionModelName
					};

					var scanner = new PlaylistFaceScanner(extractor, batchAnalyzer, store, subjectRegistryDb: _playlistDatabase);
					var scanProgress = new Progress<PlaylistFaceScanProgress>(p =>
					{
						var overallCompleted = cachedSkipped + missingCount + p.Completed;
						progress.Report(new BackgroundWorkProgress(overallCompleted, snapshot.Count, p.Message));
					});

					void OnFileFaceScanned(VideoFileInfo updated)
					{
						ApplyFaceScanUpdateToPlaylist(updated);
						lock (_scanPendingRowLock)
						{
							_scanPendingRowPaths.Add(updated.FilePath);
						}
						ScheduleScanRowUpdate();
					}

					var batchSummary = await scanner.ScanPlaylistAsync(
						pendingToScan,
						effectiveOptions,
						scanProgress,
						OnFileFaceScanned,
						ct).ConfigureAwait(false);

					await FlushScanRowUpdatesAsync().ConfigureAwait(false);

					var combined = new PlaylistFaceScanSummary(
						snapshot.Count,
						batchSummary.ScannedCount,
						cachedSkipped + batchSummary.SkippedCount,
						batchSummary.FailedCount,
						missingCount + batchSummary.MissingCount,
						cachedSubjects + batchSummary.TotalUniqueSubjects);

					var summaryMessage = BuildFaceScanCompletionMessage(combined, effectiveOptions);
					await FinishPlaylistFaceScanUiAsync(summaryMessage, rowsChanged: batchSummary.ScannedCount > 0 || updatedPaths.Count > 0)
						.ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					await FlushScanRowUpdatesAsync().ConfigureAwait(false);
					UiHelpers.SafeInvoke(this, () => SetStatus("Playlist face scan cancelled"), "FaceScanCancelled");
					throw;
				}
				catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
				{
					UiHelpers.SafeInvoke(this, () => SetStatus("Playlist face scan requires FFmpeg on PATH to sample video frames"), "FaceScanNoFfmpeg");
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Warning, $"Playlist face scan failed: {ex.Message}");
					UiHelpers.SafeInvoke(this, () => SetStatus($"Playlist face scan failed: {ex.Message}"), "FaceScanFailed");
				}
				finally
				{
					extractor.FfmpegMissing -= OnFfmpegMissing;
					batchAnalyzer?.Dispose();
				}
			}, cancelSameKindQueued: false);
		}

		private void ApplyFaceScanUpdateToPlaylist(VideoFileInfo updated)
		{
			lock (_stateLock)
			{
				if (TryGetPlaylistIndexLocked(updated.FilePath, out var index))
				{
					_playlist[index] = MergeScanIntoEntry(_playlist[index], updated);
				}
			}
		}

		private static VideoFileInfo ClonePlaylistEntryWithFaceMetadata(
			VideoFileInfo existing,
			Dictionary<string, string> metadata,
			string fileHash) => new()
		{
			FilePath = existing.FilePath,
			Filename = existing.Filename,
			Extension = existing.Extension,
			Directory = existing.Directory,
			FileSize = existing.FileSize,
			LastModified = existing.LastModified,
			LastAccessed = existing.LastAccessed,
			CreationDate = existing.CreationDate,
			DurationMs = existing.DurationMs,
			Width = existing.Width,
			Height = existing.Height,
			FrameRate = existing.FrameRate,
			VideoBitrate = existing.VideoBitrate,
			VideoCodec = existing.VideoCodec,
			FormatName = existing.FormatName,
			PixelFormat = existing.PixelFormat,
			AspectRatio = existing.AspectRatio,
			HasAudio = existing.HasAudio,
			AudioChannels = existing.AudioChannels,
			AudioSampleRate = existing.AudioSampleRate,
			AudioBitrate = existing.AudioBitrate,
			AudioCodec = existing.AudioCodec,
			Title = existing.Title,
			Artist = existing.Artist,
			Album = existing.Album,
			Genre = existing.Genre,
			Comment = existing.Comment,
			Metadata = metadata,
			ThumbnailPath = existing.ThumbnailPath,
			ProbingError = existing.ProbingError,
			ProbeErrorMessage = existing.ProbeErrorMessage,
			FileHash = string.IsNullOrWhiteSpace(fileHash) ? existing.FileHash : fileHash,
			LastScanned = existing.LastScanned,
			ScanCount = existing.ScanCount
		};

		private async Task FinishPlaylistFaceScanUiAsync(string statusMessage, bool rowsChanged)
		{
			if (rowsChanged)
			{
				bool resorted;
				lock (_stateLock)
				{
					resorted = SortPlaylistLocked();
				}

				if (resorted || !string.IsNullOrWhiteSpace(_activePlaylistSearchTerm))
				{
					await RefreshPlaylistViewAsync(GetVisiblePlaylistSnapshot(), clearFirst: true).ConfigureAwait(false);
				}
			}

			UiHelpers.SafeInvoke(this, () => SetStatus(statusMessage), "FaceScanComplete");
		}

		internal static string BuildFaceScanCompletionMessage(PlaylistFaceScanSummary summary, FaceScanOptions options)
		{
			var parts = new List<string>(4);
			if (summary.ScannedCount > 0) parts.Add($"{summary.ScannedCount:N0} scanned");
			if (summary.SkippedCount > 0) parts.Add($"{summary.SkippedCount:N0} cached");
			if (summary.FailedCount > 0) parts.Add($"{summary.FailedCount:N0} failed");
			if (summary.MissingCount > 0) parts.Add($"{summary.MissingCount:N0} missing");
			if (parts.Count == 0) parts.Add("0 videos");

			var subjectWord = summary.TotalUniqueSubjects == 1 ? "unique subject" : "unique subjects";
			return $"Face scan complete: {string.Join(", ", parts)} — {summary.TotalUniqueSubjects:N0} {subjectWord} ({options.DescribeEnabledModules()})";
		}

		private void ToggleFaceAnalysisShowBoxes()
		{
			_faceAnalysisShowBoxes = !_faceAnalysisShowBoxes;
			_faceAnalysisShowBoxesMenuItem.Checked = _faceAnalysisShowBoxes;
			RequestSaveUserSettings();

			if (_faceOverlayForm == null || _faceOverlayForm.IsDisposed)
			{
				return;
			}

			bool show = _faceAnalysisEnabled && _faceAnalysisShowBoxes;
			_faceOverlayForm.DrawBoxes = show;
			if (!show)
			{
				_faceOverlayForm.Items = Array.Empty<FaceOverlayItem>();
			}

			_faceOverlayForm.Visible = show;
			SyncFaceOverlayLayout();
		}

		// ----------------------------------------------------------------
		// Overlay layout sync
		// ----------------------------------------------------------------

		private void SyncFaceOverlayLayout()
		{
			if (_faceOverlayForm == null || _faceOverlayForm.IsDisposed)
			{
				return;
			}

			if (!_faceAnalysisEnabled || !_faceAnalysisShowBoxes)
			{
				return;
			}

			UiHelpers.SafeInvoke(this, () =>
			{
				if (_faceOverlayForm == null || _faceOverlayForm.IsDisposed) return;

				// Position the overlay exactly over the video host panel (screen coords).
				var screenBounds = _videoHostPanel.RectangleToScreen(_videoHostPanel.ClientRectangle);
				_faceOverlayForm.Bounds = screenBounds;
				_faceOverlayForm.DisplayMode = _displayMode;
				_faceOverlayForm.Invalidate();
			}, "SyncFaceOverlayLayout");
		}

		// ----------------------------------------------------------------
		// Model loading and loop startup
		// ----------------------------------------------------------------

		/// <summary>Starts model preparation unless it is already running; at most one setup runs at a time.</summary>
		private void EnsureFaceModelsAndStartLoop()
		{
			if (_isClosing || !_faceAnalysisConsentAccepted || _faceModelSetupTask is { IsCompleted: false }) return;
			_faceModelSetupCts?.Dispose();
			_faceModelSetupCts = CancellationTokenSource.CreateLinkedTokenSource(_formCts.Token);
			_faceModelSetupCts.CancelAfter(TimeSpan.FromMinutes(45));
			_faceModelSetupTask = EnsureFaceModelsAndStartLoopAsync(_faceModelSetupCts.Token);
		}

		private void CancelFaceModelSetup()
		{
			try { _faceModelSetupCts?.Cancel(); }
			catch (ObjectDisposedException) { }
		}

		private async Task EnsureFaceModelsAndStartLoopAsync(CancellationToken cancellationToken)
		{
			(bool ageGenderFailed, bool raceFailed) loadWarnings;
			try
			{
				loadWarnings = await EnsureFaceModelsLoadedInternalAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Face model preparation failed: {ex.Message}");
				UiHelpers.SafeInvoke(this, () => RevertFaceAnalysisEnabled("Face detection: model download or load failed (see log)"), "FaceModels");
				return;
			}

			if (_facialAnalyzer == null || !_facialAnalyzer.HasWorkingDetector)
			{
				UiHelpers.SafeInvoke(this, () => RevertFaceAnalysisEnabled("Face detection: detector unavailable"), "FaceModels");
				return;
			}

			UiHelpers.SafeInvoke(this, () =>
			{
				if (!_faceAnalysisEnabled || cancellationToken.IsCancellationRequested) return;
				var warnings = new List<string>(2);
				if (loadWarnings.ageGenderFailed)
				{
					_faceAnalysisEstimateAgeGender = false;
					_faceAnalysisAgeGenderMenuItem.Checked = false;
					warnings.Add("age/gender model failed to load");
				}
				if (loadWarnings.raceFailed)
				{
					_faceAnalysisEstimateRace = false;
					_faceAnalysisRaceMenuItem.Checked = false;
					warnings.Add("race/ethnicity model download or load failed");
				}
				if (warnings.Count > 0)
				{
					RequestSaveUserSettings();
					SetStatus($"Face detection ready ({string.Join("; ", warnings)} — see log)");
				}
				else
				{
					SetStatus("Face detection ready");
				}
				EnsureOverlayFormCreated();
				bool show = _faceAnalysisEnabled && _faceAnalysisShowBoxes;
				_faceOverlayForm!.DrawBoxes = show;
				_faceOverlayForm.ShowLabels = true;
				_faceOverlayForm.Visible = show;
				SyncFaceOverlayLayout();

				// The loop idles while nothing is playing, so it can start even when paused.
				StartFaceAnalysisWorker();
			}, "FaceModelsReady");
		}

		private async Task<(bool AgeGenderFailed, bool RaceFailed)> EnsureFaceModelsLoadedInternalAsync(CancellationToken cancellationToken)
		{
			var needAgeGender = _faceAnalysisEstimateAgeGender;
			var needRace = _faceAnalysisEstimateRace;
			var detectorReady = _facialAnalyzer != null && _facialAnalyzer.HasWorkingDetector;
			var ageGenderReady = !needAgeGender || (_facialAnalyzer != null && _facialAnalyzer.HasGenderAgeModel);
			var raceReady = !needRace || (_facialAnalyzer != null && _facialAnalyzer.HasEthnicityModel);
			if (detectorReady && ageGenderReady && raceReady)
			{
				return (false, false);
			}

			_faceModelManager ??= new FaceOnnxModelManager();

			// Primary detector is MIT-licensed OpenCV YuNet (~233 KB); buffalo_l (~288 MB) is only fetched
			// when age/gender estimation (or playlist recognition scanning) is explicitly enabled.
			void Progress(string msg) =>
				UiHelpers.SafeInvoke(this, () => SetStatus(msg), "FaceModelProgress");

			string? detectorPath = null;
			if (!detectorReady)
			{
				detectorPath = await _faceModelManager.EnsureDetectorModelPresentAsync(Progress, cancellationToken)
					.ConfigureAwait(false);
			}

			if (needAgeGender && !ageGenderReady)
			{
				await _faceModelManager.EnsureBuffaloModelsPresentAsync(requireGenderAge: true, Progress, cancellationToken)
					.ConfigureAwait(false);
			}

			bool raceDownloadFailed = false;
			bool needFairFace = needRace || needAgeGender;
			if (needFairFace && (_facialAnalyzer == null || !_facialAnalyzer.HasEthnicityModel))
			{
				try
				{
					await _faceModelManager.EnsureModelPresentAsync(
						FaceOnnxModelManager.FairFaceEthnicityFileName,
						FaceOnnxModelManager.FairFaceDownloadUrl,
						cancellationToken,
						Progress).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception ex)
				{
					if (needRace) raceDownloadFailed = true;
					Logger.Log(Logger.Level.Warning,
						$"FairFace attribute model download failed (continuing with fallback): {ex.Message}");
				}
			}

			if (!detectorReady)
			{
				_facialAnalyzer?.Dispose();
				var initialGaPath = needAgeGender
					? FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloGenderAgeFileName)
					: null;
				var initialFfPath = needFairFace && !raceDownloadFailed
					? FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.FairFaceEthnicityFileName)
					: null;
				_facialAnalyzer = FacialAnalyzer.CreateForLiveAnalysis(detectorPath, initialGaPath, initialFfPath);
			}

			bool ageGenderFailed = false;
			if (needAgeGender && !_facialAnalyzer!.HasGenderAgeModel)
			{
				_facialAnalyzer.LoadGenderAgeModel(
					FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloGenderAgeFileName));
			}

			bool raceFailed = raceDownloadFailed;
			if (needFairFace && !raceDownloadFailed && !_facialAnalyzer!.HasEthnicityModel)
			{
				var fairPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.FairFaceEthnicityFileName);
				if (FaceOnnxModelManager.IsVerifiedModel(fairPath, FaceOnnxModelManager.FairFaceEthnicityFileName))
				{
					_facialAnalyzer.LoadEthnicityModel(fairPath);
				}
				if (needRace) raceFailed = !_facialAnalyzer.HasEthnicityModel;
			}

			if (needAgeGender)
			{
				ageGenderFailed = !_facialAnalyzer!.HasGenderAgeModel && !_facialAnalyzer.HasEthnicityModel;
			}

			_faceTrackAssigner ??= new FaceTrackAssigner(Constants.FaceTrackMatchIoU, Constants.FaceTrackMaxMissedFrames);
			return (ageGenderFailed, raceFailed);
		}

		/// <summary>Removes snapshots and temporary scan frame directories left behind by a crash.
		/// Called unconditionally on application startup.</summary>
		internal static void CleanUpFaceAnalysisArtifacts(string snapshotDirectory)
		{
			if (string.IsNullOrWhiteSpace(snapshotDirectory) || !Directory.Exists(snapshotDirectory)) return;
			try
			{
				foreach (var file in Directory.EnumerateFiles(snapshotDirectory, "*.png"))
				{
					try { File.Delete(file); }
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						Logger.Log(Logger.Level.Debug, $"Face snapshot cleanup skipped ({Path.GetFileName(file)}): {ex.Message}");
					}
				}
				foreach (var dir in Directory.EnumerateDirectories(snapshotDirectory, "scan_*"))
				{
					try { Directory.Delete(dir, recursive: true); }
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						Logger.Log(Logger.Level.Debug, $"Face scan temp dir cleanup skipped ({Path.GetFileName(dir)}): {ex.Message}");
					}
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Debug, $"Face analysis artifact cleanup: {ex.Message}");
			}
		}

		// ----------------------------------------------------------------
		// Background analysis worker
		// ----------------------------------------------------------------

		private void StartFaceAnalysisWorker()
		{
			if (!_faceAnalysisEnabled || !_faceAnalysisConsentAccepted || _isClosing)
			{
				return;
			}

			StopFaceAnalysisWorker();
			_consecutiveBlackLiveFrames = 0;
			_blackLiveCaptureWarned = false;
			_faceAnalysisCts = new CancellationTokenSource();
			var ct = _faceAnalysisCts.Token;
			_faceAnalysisWorker = Task.Run(() => FaceAnalysisLoopAsync(ct), ct);
		}

		/// <param name="waitForDrain">
		/// When true, blocks up to <paramref name="drainTimeout"/> so the background loop exits before
		/// disposing shared resources (e.g. <see cref="_faceAnalysisGate"/>). Use from form shutdown only;
		/// use false from playback stop to avoid deadlocking the UI thread.
		/// </param>
		private void StopFaceAnalysisWorker(bool waitForDrain = false, TimeSpan? drainTimeout = null)
		{
			var cts = _faceAnalysisCts;
			var worker = _faceAnalysisWorker;

			_faceAnalysisCts = null;
			_faceAnalysisWorker = null;

			try { cts?.Cancel(); } catch { }

			if (worker == null)
			{
				try { cts?.Dispose(); } catch { }
				return;
			}

			if (waitForDrain)
			{
				var timeout = drainTimeout ?? TimeSpan.FromSeconds(5);
				try
				{
					if (!worker.Wait(timeout))
					{
						Logger.Log(Logger.Level.Warning,
							$"Face analysis worker did not exit within {timeout.TotalSeconds:F0}s during shutdown");
					}
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Face analysis worker wait: {ex.Message}");
				}

				try { cts?.Dispose(); } catch { }
			}
			else
			{
				_ = worker.ContinueWith(_ =>
				{
					try { cts?.Dispose(); } catch { }
				}, TaskScheduler.Default);
			}
		}

		/// <summary>Cancels the worker and waits (without blocking the UI thread) for it to exit, so callers can
		/// safely dispose the media player it snapshots.</summary>
		private async Task StopFaceAnalysisWorkerAsync(TimeSpan timeout)
		{
			var worker = _faceAnalysisWorker;
			StopFaceAnalysisWorker();
			if (worker != null)
			{
				await Task.WhenAny(worker, Task.Delay(timeout)).ConfigureAwait(false);
			}
		}

		private async Task FaceAnalysisLoopAsync(CancellationToken ct)
		{
			while (!ct.IsCancellationRequested)
			{
				try
				{
					await Task.Delay(Constants.FaceAnalysisLoopIntervalMs, ct).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					break;
				}

				if (!_faceAnalysisEnabled || _isClosing) break;

				var backend = _playbackBackend;
				if (backend == null || !backend.IsPlaying)
				{
					if (!_faceOverlayClearedWhileIdle)
					{
						UiHelpers.SafeInvoke(this, () =>
						{
							if (_faceOverlayForm != null && !_faceOverlayForm.IsDisposed)
							{
								_faceOverlayForm.Items = Array.Empty<FaceOverlayItem>();
								_faceOverlayForm.Invalidate();
							}
						}, "FaceOverlayClearIdle");
						_faceOverlayClearedWhileIdle = true;
						_lastFaceOverlayHash = string.Empty;
					}
					continue;
				}

				_faceOverlayClearedWhileIdle = false;

				if (_facialAnalyzer == null || !_facialAnalyzer.HasWorkingDetector)
				{
					continue;
				}

				bool entered = false;
				try
				{
					await _faceAnalysisGate.WaitAsync(ct).ConfigureAwait(false);
					entered = true;
					await ProcessOneFaceAnalysisFrameAsync(ct).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					break;
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Warning, $"Face analysis frame error: {ex.Message}");
				}
				finally
				{
					if (entered)
					{
						try { _faceAnalysisGate.Release(); } catch { }
					}
				}
			}
		}

		/// <summary>
		/// Captures one live frame strictly in memory (zero temporary files written to disk), runs face detection
		/// and per-track smoothed/pooled attribute analysis, updates the overlay/summary bar, and periodically logs
		/// measured analyses per second.
		/// </summary>
		internal async Task ProcessOneFaceAnalysisFrameAsync(CancellationToken ct)
		{
			var backend = _playbackBackend;
			var analyzer = _facialAnalyzer;
			if (backend == null || analyzer == null || !analyzer.HasWorkingDetector || ct.IsCancellationRequested) return;

			uint nativeWidth = 0, nativeHeight = 0;
			if (!backend.IsPlaying || !backend.HasMedia) return;
			backend.TryGetVideoSize(out nativeWidth, out nativeHeight);

			// D-16: Marshal PrintWindow capture safely onto the UI thread when a window handle exists
			// instead of invoking WM_PRINT from a worker thread.
			Bitmap? captured = null;
			if (IsHandleCreated && InvokeRequired)
			{
				await UiHelpers.RunOnUiThreadAsync(this, () => captured = backend.CaptureFrameInMemory(), "CaptureFrameInMemory").ConfigureAwait(false);
			}
			else
			{
				captured = backend.CaptureFrameInMemory();
			}

			using var bmp = captured;
			if (bmp == null) return;
			ct.ThrowIfCancellationRequested();

			// D-16: Detect repeated black frames returned when LibVLC renders via a hardware D3D surface
			// that PrintWindow cannot read back, and warn clearly instead of silently reporting "No faces detected".
			if (IsBlackFrame(bmp))
			{
				_consecutiveBlackLiveFrames++;
				if (_consecutiveBlackLiveFrames >= ConsecutiveBlackFramesWarnThreshold)
				{
					if (!_blackLiveCaptureWarned)
					{
						_blackLiveCaptureWarned = true;
						Logger.Log(
							Logger.Level.Warning,
							$"Live face analysis captured {_consecutiveBlackLiveFrames} consecutive black frames via PrintWindow " +
							"(hardware-accelerated video surface cannot be read back); use Tools > Scan Playlist for Faces.");
					}

					const string blankNotice = "Live capture blank (hardware video surface) — use Tools > Scan Playlist for Faces";
					UiHelpers.SafeInvoke(this, () =>
					{
						if (ct.IsCancellationRequested || !_faceAnalysisEnabled) return;
						_faceAnalysisSummaryLabel.Text = blankNotice;
					}, "FaceAnalysisBlankWarning");
					return;
				}
			}
			else
			{
				_consecutiveBlackLiveFrames = 0;
				_blackLiveCaptureWarned = false;
			}

			_faceTrackAssigner ??= new FaceTrackAssigner(Constants.FaceTrackMatchIoU, Constants.FaceTrackMaxMissedFrames);

			Bitmap analysisBitmap = bmp;
			Bitmap? scaledBitmap = null;
			if (bmp.Width > Constants.FaceAnalysisMaxDetectWidth)
			{
				int targetWidth = Constants.FaceAnalysisMaxDetectWidth;
				int targetHeight = Math.Max(1, (int)Math.Round(bmp.Height * (targetWidth / (float)bmp.Width)));
				scaledBitmap = new Bitmap(targetWidth, targetHeight);
				using (var g = Graphics.FromImage(scaledBitmap))
				{
					g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
					g.DrawImage(bmp, 0, 0, targetWidth, targetHeight);
				}
				analysisBitmap = scaledBitmap;
			}

			FaceAnalysisFrameResult result;
			float frameWidth = analysisBitmap.Width;
			float frameHeight = analysisBitmap.Height;
			var estimateAgeGender = _faceAnalysisEstimateAgeGender;
			var estimateRace = _faceAnalysisEstimateRace;
			try
			{
				result = analyzer.Analyze(analysisBitmap, _faceTrackAssigner, estimateAgeGender, estimateRace);
			}
			finally
			{
				scaledBitmap?.Dispose();
			}

			RecordLiveAnalysisThroughputSample();

			// Tracker objects stay in detection coordinates; the overlay gets an immutable, normalized copy.
			var items = new FaceOverlayItem[result.Faces.Length];
			for (int i = 0; i < items.Length; i++)
			{
				var face = result.Faces[i];
				var box = face.Box;
				items[i] = new FaceOverlayItem(
					face.Id,
					new RectangleF(box.X / frameWidth, box.Y / frameHeight, box.Width / frameWidth, box.Height / frameHeight),
					FaceOverlayForm.BuildLabel(face, estimateAgeGender));
			}

			var displaySize = _displayMode == VideoDisplayMode.Native && nativeWidth > 0
				? new SizeF(nativeWidth, nativeWidth * (bmp.Height / (float)bmp.Width))
				: new SizeF(bmp.Width, bmp.Height);
			var overlayHash = ComputeFaceOverlayHash(items);
			_lastLiveOverlayItems = items;
			var summary = result.SummaryLine;

			UiHelpers.SafeInvoke(this, () =>
			{
				if (ct.IsCancellationRequested || !_faceAnalysisEnabled) return;
				_faceAnalysisSummaryLabel.Text = summary;

				if (_faceOverlayForm == null || _faceOverlayForm.IsDisposed) return;
				_faceOverlayForm.VideoDisplaySize = displaySize;
				_faceOverlayForm.Items = _faceAnalysisShowBoxes && _faceOverlayForm.Visible
					? items
					: Array.Empty<FaceOverlayItem>();

				if (!string.Equals(overlayHash, _lastFaceOverlayHash, StringComparison.Ordinal))
				{
					_lastFaceOverlayHash = overlayHash;
					_faceOverlayForm.Invalidate();
				}
			}, "FaceAnalysisUi");
		}

		/// <summary>
		/// Returns true when an 8×8 interior pixel sample of <paramref name="bitmap"/> is uniformly near-black
		/// (max RGB channel &lt;= 8), indicating a hardware-accelerated video surface that <c>PrintWindow</c> could not read back.
		/// </summary>
		internal static bool IsBlackFrame(Bitmap bitmap)
		{
			if (bitmap == null || bitmap.Width < 8 || bitmap.Height < 8) return true;
			const int grid = 8;
			for (int gy = 1; gy <= grid; gy++)
			{
				int y = (bitmap.Height * gy) / (grid + 1);
				for (int gx = 1; gx <= grid; gx++)
				{
					int x = (bitmap.Width * gx) / (grid + 1);
					var px = bitmap.GetPixel(x, y);
					if (px.R > 8 || px.G > 8 || px.B > 8)
					{
						return false;
					}
				}
			}
			return true;
		}

		private void RecordLiveAnalysisThroughputSample()
		{
			long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			if (_liveAnalysisWindowStartTicks == 0)
			{
				_liveAnalysisWindowStartTicks = nowTicks;
				_liveAnalysisWindowFrames = 1;
				return;
			}

			_liveAnalysisWindowFrames++;
			double elapsedSec = (nowTicks - _liveAnalysisWindowStartTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
			if (_liveAnalysisWindowFrames >= 20 || elapsedSec >= 10.0)
			{
				if (elapsedSec > 0.001)
				{
					double rate = _liveAnalysisWindowFrames / elapsedSec;
					LastLoggedLiveAnalysesPerSecond = rate;
					Logger.Log(Logger.Level.Info, $"Live face analysis throughput: {rate:F2} analyses/sec ({_liveAnalysisWindowFrames} frames in {elapsedSec:F2}s)");
				}
				_liveAnalysisWindowFrames = 0;
				_liveAnalysisWindowStartTicks = nowTicks;
			}
		}

		// ----------------------------------------------------------------
		// Cleanup
		// ----------------------------------------------------------------

		private void DisposeFaceAnalysisResources()
		{
			CancelFaceModelSetup();
			StopFaceAnalysisWorker(waitForDrain: true);

			try { _faceAnalysisGate.Dispose(); }
			catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Face analysis gate dispose: {ex.Message}"); }

			_facialAnalyzer?.Dispose();
			_facialAnalyzer = null;
			_faceModelManager?.Dispose();
			_faceModelManager = null;
			_faceModelSetupCts?.Dispose();
			_faceModelSetupCts = null;
			_faceTrackAssigner = null;

			try
			{
				if (_faceOverlayForm != null && !_faceOverlayForm.IsDisposed)
				{
					_faceOverlayForm.Owner = null;
					_faceOverlayForm.Dispose();
				}
			}
			catch { }

			_faceOverlayForm = null;
		}

		// ----------------------------------------------------------------
		// Playback integration hooks
		// ----------------------------------------------------------------

		internal void OnPlaybackStartedForFaceAnalysis()
		{
			_faceOverlayClearedWhileIdle = false;
			_lastFaceOverlayHash = string.Empty;
			_faceTrackAssigner?.Reset();

			if (!_faceAnalysisConsentAccepted)
			{
				SyncFaceOverlayLayout();
				return;
			}

			if (_faceAnalysisEnabled && _facialAnalyzer != null && _facialAnalyzer.HasWorkingDetector)
			{
				StartFaceAnalysisWorker();
			}
			else if (_faceAnalysisEnabled)
			{
				EnsureFaceModelsAndStartLoop();
			}

			SyncFaceOverlayLayout();
		}

		internal void OnPlaybackStoppedForFaceAnalysis()
		{
			StopFaceAnalysisWorker();
			_faceTrackAssigner?.Reset();

			UiHelpers.SafeInvoke(this, () =>
			{
				if (_faceOverlayForm != null && !_faceOverlayForm.IsDisposed)
				{
					_faceOverlayForm.Items = Array.Empty<FaceOverlayItem>();
					_faceOverlayForm.Invalidate();
				}

				if (_faceAnalysisSummaryLabel != null)
				{
					_faceAnalysisSummaryLabel.Text = "No faces detected";
				}
			}, "FaceAnalysisStopUi");
		}

		private static string ComputeFaceOverlayHash(IReadOnlyList<FaceOverlayItem> items)
		{
			if (items.Count == 0) return "0";
			var parts = new string[items.Count];
			for (int i = 0; i < items.Count; i++)
			{
				var b = items[i].NormalizedBox;
				parts[i] = $"{items[i].Id}:{b.X:F3}:{b.Y:F3}:{b.Width:F3}:{b.Height:F3}:{items[i].Label}";
			}
			return string.Join("|", parts);
		}
	}
}
