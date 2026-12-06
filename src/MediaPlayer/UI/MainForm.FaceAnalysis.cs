using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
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
		private string _faceSnapshotDirectory = string.Empty;
		private bool _faceOverlayClearedWhileIdle;
		private string _lastFaceOverlayHash = string.Empty;
		private Task? _faceModelSetupTask;
		private CancellationTokenSource? _faceModelSetupCts;
		private static int _faceArtifactsCleaned;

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

		private void ToggleFaceAnalysisEnabled()
		{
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
			if (_isClosing || _faceModelSetupTask is { IsCompleted: false }) return;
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

			// buffalo_l comes as a single ZIP; extract both det_10g and genderage on first download so
			// enabling age/gender later never re-downloads the ~288 MB archive.
			void Progress(string msg) =>
				UiHelpers.SafeInvoke(this, () => SetStatus(msg), "FaceModelProgress");

			await _faceModelManager.EnsureBuffaloModelsPresentAsync(needAgeGender, Progress, cancellationToken)
				.ConfigureAwait(false);

			bool raceDownloadFailed = false;
			if (needRace && !raceReady)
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
					raceDownloadFailed = true;
					Logger.Log(Logger.Level.Warning,
						$"Race/ethnicity model download failed (detection continues without it): {ex.Message}");
				}
			}

			if (!detectorReady)
			{
				_facialAnalyzer?.Dispose();
				_facialAnalyzer = new FacialAnalyzer();
				_facialAnalyzer.LoadDetector(
					FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloDetFileName));
			}

			bool ageGenderFailed = false;
			if (needAgeGender && !_facialAnalyzer!.HasGenderAgeModel)
			{
				_facialAnalyzer.LoadGenderAgeModel(
					FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloGenderAgeFileName));
				ageGenderFailed = !_facialAnalyzer.HasGenderAgeModel;
			}

			bool raceFailed = raceDownloadFailed;
			if (needRace && !raceDownloadFailed && !_facialAnalyzer!.HasEthnicityModel)
			{
				var fairPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.FairFaceEthnicityFileName);
				if (FaceOnnxModelManager.IsVerifiedModel(fairPath, FaceOnnxModelManager.FairFaceEthnicityFileName))
				{
					_facialAnalyzer.LoadEthnicityModel(fairPath);
				}
				raceFailed = !_facialAnalyzer.HasEthnicityModel;
			}

			_faceTrackAssigner ??= new FaceTrackAssigner(Constants.FaceTrackMatchIoU, Constants.FaceTrackMaxMissedFrames);
			_faceSnapshotDirectory = AppPaths.FaceSnapshotsDirectory;
			Directory.CreateDirectory(_faceSnapshotDirectory);
			CleanUpFaceAnalysisArtifacts(_faceSnapshotDirectory);
			return (ageGenderFailed, raceFailed);
		}

		/// <summary>Removes snapshots left behind by a crash.</summary>
		private static void CleanUpFaceAnalysisArtifacts(string snapshotDirectory)
		{
			if (Interlocked.Exchange(ref _faceArtifactsCleaned, 1) == 1) return;
			try
			{
				foreach (var file in Directory.EnumerateFiles(snapshotDirectory, "*.png"))
				{
					File.Delete(file);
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
			if (!_faceAnalysisEnabled || _isClosing)
			{
				return;
			}

			StopFaceAnalysisWorker();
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

				VlcMediaPlayer? mp = _mediaPlayer;
				if (mp == null || !mp.IsPlaying)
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

		private async Task ProcessOneFaceAnalysisFrameAsync(CancellationToken ct)
		{
			var player = _mediaPlayer;
			if (player == null || ct.IsCancellationRequested) return;

			string snapPath = Path.Combine(_faceSnapshotDirectory, $"{Guid.NewGuid():N}.png");
			try
			{
				// libVLC 3 takes snapshots synchronously (it waits for the next frame and encodes the PNG), so this
				// runs on the worker rather than the UI thread. Code that disposes the player stops this worker first.
				uint nativeWidth = 0, nativeHeight = 0;
				if (!player.IsPlaying || _currentMedia == null) return;
				player.Size(0, ref nativeWidth, ref nativeHeight);
				var taken = await Task.Run(() => player.TakeSnapshot(0u, snapPath, 1280u, 0u), ct).ConfigureAwait(false);
				if (!taken || !File.Exists(snapPath)) return;
				ct.ThrowIfCancellationRequested();

				using var bmp = LoadBitmapWithoutLock(snapPath);
				if (bmp == null) return;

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
					result = _facialAnalyzer!.Analyze(analysisBitmap, _faceTrackAssigner, estimateAgeGender, estimateRace);
				}
				finally
				{
					scaledBitmap?.Dispose();
				}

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
			finally
			{
				try
				{
					if (File.Exists(snapPath)) File.Delete(snapPath);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Debug, $"Face snapshot delete: {ex.Message}");
				}
			}
		}

		/// <summary>Decodes an image into memory so the file can be deleted immediately.</summary>
		private static Bitmap? LoadBitmapWithoutLock(string path)
		{
			try
			{
				using var stream = new MemoryStream(File.ReadAllBytes(path));
				using var decoded = new Bitmap(stream);
				return new Bitmap(decoded);
			}
			catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Debug, $"Face snapshot load: {ex.Message}");
				return null;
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
