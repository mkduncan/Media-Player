using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		internal AbRepeatLoop AbRepeatLoopForTests => _abRepeatLoop;
		internal int SubtitleDelayMsForTests => _subtitleDelayMs;
		internal int AudioDelayMsForTests => _audioDelayMs;
		internal bool AutoLoadSidecarSubtitlesForTests => _autoLoadSidecarSubtitles;
		internal IReadOnlyList<string> ExtraSubtitleFoldersForTests => _extraSubtitleFolders;
		internal void SetExtraSubtitleFoldersForTests(IEnumerable<string>? folders)
		{
			_extraSubtitleFolders = UserSettings.SanitizeExtraSubtitleFolders(folders);
			RequestSaveUserSettings();
		}
		[System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
		internal string? SnapshotDirectoryForTests { get => _snapshotDirectory; set => _snapshotDirectory = value; }
		internal ToolStripStatusLabel PlaybackToolsStatusLabelForTests => _playbackToolsStatusLabel;

		internal Task StepFrameForTestsAsync() => StepFrameAsync();
		internal Task<string?> SaveStillFrameForTestsAsync() => SaveStillFrameAsync();
		internal bool LoadExternalSubtitleForTests(string path) => TryLoadExternalSubtitle(path, out _);
		internal long ReportedPlaybackTimeMsForTests => GetPlaybackTimeMs();

		private string GetEffectiveSnapshotDirectory()
		{
			if (!string.IsNullOrWhiteSpace(_snapshotDirectory) &&
				PathValidator.TryGetLocalFilePath(_snapshotDirectory, out var valid))
			{
				return valid;
			}
			return StillFrameNamer.GetDefaultSnapshotDirectory();
		}

		private void ChooseSnapshotDirectory()
		{
			using var dialog = new FolderBrowserDialog
			{
				Description = "Choose folder for saved still frames (PNG)",
				UseDescriptionForTitle = true,
				ShowNewFolderButton = true
			};
			var current = GetEffectiveSnapshotDirectory();
			if (Directory.Exists(current))
			{
				dialog.InitialDirectory = current;
			}
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			if (!PathValidator.TryGetLocalFilePath(dialog.SelectedPath, out var normalized))
			{
				SetStatus("Still frame folder must be a local drive path");
				return;
			}
			_snapshotDirectory = normalized;
			SetStatus($"Still frame folder: {normalized}");
			RequestSaveUserSettings();
		}

		private Task StepFrameAsync() =>
			RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia) return;
				if (backend.IsPlaying)
				{
					backend.Pause();
					UpdatePlayerState(PlayerState.Paused);
				}
				long rawBefore = Math.Max(0L, backend.Time);
				backend.NextFrame();
				// LibVLC 3.0.x advances the displayed video frame on next_frame while keeping
				// libvlc_media_player_get_time() frozen on the paused input clock; track the
				// stepped frame offset when raw Time does not move so the UI clock and snapshot
				// filenames reflect the stepped frame accurately.
				long rawAfter = Math.Max(0L, backend.Time);
				float fps = backend.Fps;
				if (rawAfter > rawBefore)
				{
					ClearPausedFrameStepOffset();
				}
				else if (float.IsFinite(fps) && fps > 0.1f && fps <= 240f)
				{
					long frameMs = Math.Max(1L, (long)Math.Round(1000.0 / fps));
					if (_pausedFrameStepAnchorBackendMs != rawBefore)
					{
						_pausedFrameStepAnchorBackendMs = rawBefore;
						_pausedFrameStepOffsetMs = frameMs;
					}
					else
					{
						_pausedFrameStepOffsetMs += frameMs;
					}
				}
				UpdatePlayerState(PlayerState.Paused);
				UpdatePlaybackUi();
				SetStatus("Stepped forward one frame");
				await Task.CompletedTask;
			});

		private void ClearPausedFrameStepOffset()
		{
			_pausedFrameStepAnchorBackendMs = -1;
			_pausedFrameStepOffsetMs = 0;
		}

		private async Task<string?> SaveStillFrameAsync()
		{
			string? savedPath = null;
			await RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia)
				{
					SetStatus("No active video to save a still frame");
					return;
				}
				var dir = GetEffectiveSnapshotDirectory();
				if (!PathValidator.TryGetLocalFilePath(dir, out var safeDir))
				{
					SetStatus("Still frame folder is not a valid local path");
					return;
				}
				try
				{
					Directory.CreateDirectory(safeDir);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Warning, $"Failed to create snapshot directory '{safeDir}': {ex.Message}");
					SetStatus("Could not create still frame folder");
					return;
				}

				long timeMs = Math.Max(0L, GetPlaybackTimeMs());
				var stem = StillFrameNamer.BuildBaseStem(_activeMediaFilePath, timeMs);
				var tempPath = StillFrameNamer.BuildTempPath(safeDir, stem);

				try
				{
					bool requested = await Task.Run(() => backend.TakeSnapshot(tempPath, 0, 0)).ConfigureAwait(true);
					if (!requested)
					{
						SetStatus("Could not capture still frame");
						return;
					}

					bool ready = await WaitForCompletedFileAsync(tempPath, TimeSpan.FromSeconds(3), _formCts.Token).ConfigureAwait(true);
					if (!ready)
					{
						SetStatus("Timed out waiting for still frame");
						return;
					}

					savedPath = StillFrameNamer.CommitAtomicallyWithoutOverwrite(tempPath, safeDir, stem);
					SetStatus($"Saved still frame: {Path.GetFileName(savedPath)}");
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Warning, $"Failed to save still frame: {ex.Message}");
					SetStatus("Failed to save still frame");
				}
				finally
				{
					try
					{
						if (File.Exists(tempPath)) File.Delete(tempPath);
					}
					catch
					{
						// Best-effort cleanup of temp snapshot file.
					}
				}
			});
			return savedPath;
		}

		private static async Task<bool> WaitForCompletedFileAsync(string path, TimeSpan timeout, CancellationToken ct)
		{
			var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
			while (Environment.TickCount64 <= deadline && !ct.IsCancellationRequested)
			{
				try
				{
					var info = new FileInfo(path);
					if (info.Exists && info.Length > 0)
					{
						using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
						if (probe.Length > 0) return true;
					}
				}
				catch (IOException)
				{
					// Writer still holds the file handle; retry briefly.
				}
				await Task.Delay(25, ct).ConfigureAwait(false);
			}
			return false;
		}

		private void MarkAbRepeatA()
		{
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia) return;
			long timeMs = Math.Max(0L, backend.Time);
			_abRepeatLoop.MarkA(timeMs);
			UpdatePlaybackToolsStatusIndicator();
			SetStatus($"A-B repeat: A set at {VideoFileInfo.FormatTime(timeMs)}");
		}

		private void MarkAbRepeatB()
		{
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia) return;
			long timeMs = Math.Max(0L, backend.Time);
			if (!_abRepeatLoop.MarkB(timeMs))
			{
				SetStatus(_abRepeatLoop.PointAMs.HasValue
					? "A-B repeat: point B must be after point A"
					: "A-B repeat: mark point A first");
				return;
			}
			UpdatePlaybackToolsStatusIndicator();
			SetStatus($"A-B repeat: {_abRepeatLoop.FormatIndicator()}");
		}

		private void ClearAbRepeat()
		{
			if (!_abRepeatLoop.PointAMs.HasValue && !_abRepeatLoop.PointBMs.HasValue) return;
			_abRepeatLoop.Clear();
			UpdatePlaybackToolsStatusIndicator();
			SetStatus("A-B repeat cleared");
		}

		private void OnBackendTimeChangedUi(long timeMs)
		{
			if (!_abRepeatLoop.ShouldLoopBack(timeMs)) return;
			var pointA = _abRepeatLoop.PointAMs;
			if (!pointA.HasValue) return;
			long now = Environment.TickCount64;
			if (now - _lastAbLoopSeekTick < 150) return;
			_lastAbLoopSeekTick = now;
			long targetA = pointA.Value;
			_ = RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia || !_abRepeatLoop.IsActive) return;
				backend.Time = targetA;
				UpdatePlaybackUi();
				await Task.CompletedTask;
			});
		}

		private void ShowExtraSubtitleFoldersDialog()
		{
			using var dialog = new SubtitleFoldersForm(_extraSubtitleFolders, _themeColors);
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			_extraSubtitleFolders = UserSettings.SanitizeExtraSubtitleFolders(dialog.Folders);
			RequestSaveUserSettings();
			SetStatus($"Extra subtitle folders saved ({_extraSubtitleFolders.Count})");
		}

		private void PromptLoadExternalSubtitle()
		{
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia)
			{
				SetStatus("Open a video before loading a subtitle file");
				return;
			}
			using var dialog = new OpenFileDialog
			{
				Title = "Load Subtitle File",
				Filter = SubtitleFileDiscovery.BuildOpenFileDialogFilter(),
				CheckFileExists = true,
				Multiselect = false
			};
			if (!string.IsNullOrWhiteSpace(_activeMediaFilePath))
			{
				var dir = Path.GetDirectoryName(_activeMediaFilePath);
				if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
				{
					dialog.InitialDirectory = dir;
				}
			}
			if (dialog.ShowDialog(this) != DialogResult.OK) return;
			if (TryLoadExternalSubtitle(dialog.FileName, out var error))
			{
				SetStatus($"Loaded subtitle: {Path.GetFileName(dialog.FileName)}");
			}
			else
			{
				SetStatus(error);
			}
		}

		private bool TryLoadExternalSubtitle(string filePath, out string error)
		{
			error = string.Empty;
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia)
			{
				error = "No active media";
				return false;
			}
			if (!SubtitleFileDiscovery.TryValidateLocalSubtitlePath(filePath, out var normalized))
			{
				error = "Subtitle must be a supported local subtitle file";
				return false;
			}
			if (!File.Exists(normalized))
			{
				error = "Subtitle file not found";
				return false;
			}
			if (!backend.AddSubtitleFile(normalized, select: true))
			{
				error = "Could not attach subtitle file";
				return false;
			}
			_attachedSidecarSubtitlePaths.Add(normalized);
			_pendingSidecarSubtitlePaths?.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
			return true;
		}

		private void TryAttachPendingSidecarSubtitles()
		{
			if (!_autoLoadSidecarSubtitles) return;
			var pending = _pendingSidecarSubtitlePaths;
			if (pending == null || pending.Count == 0) return;
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia) return;
			bool selectNext = _attachedSidecarSubtitlePaths.Count == 0;
			List<string>? remaining = null;
			foreach (var path in pending)
			{
				if (string.IsNullOrWhiteSpace(path) || _attachedSidecarSubtitlePaths.Contains(path)) continue;
				if (backend.AddSubtitleFile(path, select: selectNext))
				{
					_attachedSidecarSubtitlePaths.Add(path);
					selectNext = false;
					Logger.Log(Logger.Level.Info, $"Auto-loaded sidecar subtitle: {Path.GetFileName(path)}");
				}
				else
				{
					remaining ??= new List<string>();
					remaining.Add(path);
				}
			}
			_pendingSidecarSubtitlePaths = remaining;
		}

		private void AdjustSubtitleDelay(int deltaSteps)
		{
			_subtitleDelayMs = PlaybackDelayPolicy.Step(_subtitleDelayMs, deltaSteps);
			if (_playbackBackend != null && _playbackBackend.HasMedia)
			{
				_playbackBackend.SubtitleDelayUs = _subtitleDelayMs * 1000L;
			}
			UpdatePlaybackToolsStatusIndicator();
			SetStatus($"Subtitle delay: {_subtitleDelayMs:+0;-0;0} ms");
		}

		private void AdjustAudioDelay(int deltaSteps)
		{
			_audioDelayMs = PlaybackDelayPolicy.Step(_audioDelayMs, deltaSteps);
			if (_playbackBackend != null && _playbackBackend.HasMedia)
			{
				_playbackBackend.AudioDelayUs = _audioDelayMs * 1000L;
			}
			UpdatePlaybackToolsStatusIndicator();
			SetStatus($"Audio delay: {_audioDelayMs:+0;-0;0} ms");
		}

		private void ResetDelays()
		{
			_subtitleDelayMs = 0;
			_audioDelayMs = 0;
			if (_playbackBackend != null && _playbackBackend.HasMedia)
			{
				_playbackBackend.SubtitleDelayUs = 0L;
				_playbackBackend.AudioDelayUs = 0L;
			}
			UpdatePlaybackToolsStatusIndicator();
			SetStatus("Subtitle and audio delays reset");
		}

		private void ResetPerFilePlaybackTools()
		{
			_abRepeatLoop.Clear();
			_subtitleDelayMs = 0;
			_audioDelayMs = 0;
			_pendingSidecarSubtitlePaths = null;
			_attachedSidecarSubtitlePaths.Clear();
			_lastAbLoopSeekTick = 0;
			ClearPausedFrameStepOffset();
			if (_playbackBackend != null)
			{
				_playbackBackend.SubtitleDelayUs = 0L;
				_playbackBackend.AudioDelayUs = 0L;
			}
			UpdatePlaybackToolsStatusIndicator();
		}

		private void UpdatePlaybackToolsStatusIndicator()
		{
			if (_playbackToolsStatusLabel == null || _statusStrip == null || _statusStrip.IsDisposed) return;
			var text = PlaybackDelayPolicy.FormatStatus(_subtitleDelayMs, _audioDelayMs, _abRepeatLoop);
			UiHelpers.SafeInvoke(this, () =>
			{
				_playbackToolsStatusLabel.Text = text;
				_playbackToolsStatusLabel.Visible = !string.IsNullOrEmpty(text);
			}, "UpdatePlaybackToolsStatusIndicator");
		}
	}
}
