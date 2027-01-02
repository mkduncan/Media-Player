using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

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
		internal ToolStripMenuItem SaveClipMenuItemForTests => _saveClipMenuItem;
		internal FindSubtitlesForm? FindSubtitlesFormForTests => _findSubtitlesForm;
		internal void ShowFindSubtitlesDialogForTests() => ShowFindSubtitlesDialog();

		internal void InvokeMarkAbRepeatForTests(bool markA, long timeMs)
		{
			if (markA)
			{
				_abRepeatLoop.MarkA(timeMs);
			}
			else
			{
				_abRepeatLoop.MarkB(timeMs);
			}
			UpdatePlaybackToolsStatusIndicator();
		}

		internal void InvokeClearAbRepeatForTests() => ClearAbRepeat();

		internal Task StepFrameForTestsAsync() => StepFrameAsync();
		internal Task<string?> SaveStillFrameForTestsAsync() => SaveStillFrameAsync();
		internal bool LoadExternalSubtitleForTests(string path) => TryLoadExternalSubtitle(path, out _);
		internal void AdjustSubtitleDelayForTests(int deltaSteps) => AdjustSubtitleDelay(deltaSteps);
		internal void AdjustAudioDelayForTests(int deltaSteps) => AdjustAudioDelay(deltaSteps);
		internal void ResetDelaysForTests() => ResetDelays();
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
				Description = UiStrings.Get("Dialog_StillFolderDesc"),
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
				SetStatus(UiStrings.Get("Status_StillFolderLocalOnly"));
				return;
			}
			_snapshotDirectory = normalized;
			SetStatus(UiStrings.Format("Status_StillFolderSet", normalized));
			RequestSaveUserSettings();
		}

		private async Task StepFrameAsync()
		{
			await WaitForExactFrameAsync();
			await RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia) return;
				CancelExactFrameSearch();
				long currentEffectiveMs = Math.Max(0L, GetPlaybackTimeMs());
				bool afterSeek = _nextStepNeedsCheck && !backend.IsPlaying;
				if (backend.IsPlaying)
				{
					Volatile.Write(ref _awaitingFrameStepPause, true);
					backend.Pause();
					UpdatePlayerState(PlayerState.Paused);
				}
				await ReadFurtherReferencesAsync(backend);
				if (!afterSeek || !await StepFirstFrameAfterSeekAsync(backend))
				{
					backend.NextFrame();
				}
				// LibVLC 3.0.x advances the displayed video frame on next_frame while keeping
				// libvlc_media_player_get_time() mostly frozen on the paused input clock (with
				// occasional small ticks such as +17 ms on keyframe boundaries). Track a monotonic
				// paused frame-step target so neither transient IsPlaying during async pause nor
				// small raw clock ticks wipe accumulated frame steps and jump the clock backwards.
				// After a seek the raw clock is stale, so only the time that was sought counts.
				long rawAfter = Volatile.Read(ref _pausedTargetIsSeek) ? 0L : Math.Max(0L, backend.Time);
				float fps = ResolveEffectiveFrameRate(backend);
				if (!TryAdvanceClockByReference() && float.IsFinite(fps) && fps > 0.1f && fps <= 240f)
				{
					bool continues = Volatile.Read(ref _hasPausedFrameStepTarget) && currentEffectiveMs == Interlocked.Read(ref _pausedFrameStepTargetMs);
					double nextTargetMs = Math.Max(rawAfter, (continues ? _pausedClockMs : currentEffectiveMs) + (1000.0 / fps));
					long length = GetPlaybackLengthMs();
					if (length > 0) nextTargetMs = Math.Min(length, nextTargetMs);
					SetPausedClock(nextTargetMs);
					Volatile.Write(ref _hasPausedFrameStepTarget, true);
				}
				UpdatePlayerState(PlayerState.Paused);
				UpdatePlaybackUi();
				SetStatus(UiStrings.Get("Status_SteppedFrame"));
			});
		}

		private float ResolveEffectiveFrameRate(IPlaybackBackend backend)
		{
			float fps = backend.Fps;
			if (float.IsFinite(fps) && fps > 0.1f && fps <= 240f)
			{
				Volatile.Write(ref _cachedActiveFps, fps);
				return fps;
			}
			float cached = Volatile.Read(ref _cachedActiveFps);
			if (float.IsFinite(cached) && cached > 0.1f && cached <= 240f)
			{
				return cached;
			}
			lock (_stateLock)
			{
				if (_currentIndex >= 0 && _currentIndex < _playlist.Count)
				{
					double probed = _playlist[_currentIndex].FrameRate;
					if (double.IsFinite(probed) && probed > 0.1 && probed <= 240.0)
					{
						float probedFps = (float)probed;
						Volatile.Write(ref _cachedActiveFps, probedFps);
						return probedFps;
					}
				}
			}
			return 0f;
		}

		private void CancelExactFrameSearch()
		{
			Interlocked.Increment(ref _pausedSeekVersion);
			Interlocked.Exchange(ref _alignCts, null)?.Cancel();
		}

		private void ClearPausedFrameStepOffset([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
		{
			Logger.Log(Logger.Level.Info, $"clear by {caller}");
			CancelExactFrameSearch();
			_shownReferences = null;
			_nextStepNeedsCheck = false;
			Volatile.Write(ref _pausedTargetIsSeek, false);
			Volatile.Write(ref _hasPausedFrameStepTarget, false);
			Volatile.Write(ref _awaitingFrameStepPause, false);
			Interlocked.Exchange(ref _pausedFrameStepTargetMs, 0L);
		}

		private async Task<string?> SaveStillFrameAsync()
		{
			string? savedPath = null;
			await WaitForEndOfExactFrameSearchAsync();
			await RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				if (backend == null || !backend.HasMedia)
				{
					SetStatus(UiStrings.Get("Status_NoActiveVideoStill"));
					return;
				}
				var dir = GetEffectiveSnapshotDirectory();
				if (!PathValidator.TryGetLocalFilePath(dir, out var safeDir))
				{
					SetStatus(UiStrings.Get("Status_StillFolderInvalid"));
					return;
				}
				try
				{
					Directory.CreateDirectory(safeDir);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Warning, $"Failed to create snapshot directory '{safeDir}': {ex.Message}");
					SetStatus(UiStrings.Get("Status_StillFolderCreateFailed"));
					return;
				}

				long timeMs = Math.Max(0L, GetPlaybackTimeMs());
				var stem = StillFrameNamer.BuildBaseStem(_activeMediaFilePath, timeMs);
				var tempPath = StillFrameNamer.BuildTempPath(safeDir, stem);
				bool colorsOff = SwitchColorsOffForCapture(backend);

				try
				{
					if (colorsOff) await Task.Delay(ColorsOffDelayMs).ConfigureAwait(true);
					if (await TakeSnapshotAsync(backend, tempPath, 0, 0, _formCts.Token).ConfigureAwait(true) is { } failure)
					{
						SetStatus(UiStrings.Get(failure));
						return;
					}

					if (VideoOrientationTransform.SwapsAxes(ActiveVlcTransform))
					{
						// VLC turns the picture but writes it with the width and height of the video, which squashes it.
						uint width, height;
						using (var sideways = new Bitmap(tempPath)) (width, height) = ((uint)sideways.Height, (uint)sideways.Width);
						File.Delete(tempPath);
						if (await TakeSnapshotAsync(backend, tempPath, width, height, _formCts.Token).ConfigureAwait(true) is { } sidewaysFailure)
						{
							SetStatus(UiStrings.Get(sidewaysFailure));
							return;
						}
					}

					if (colorsOff)
					{
						var colors = _pictureAdjustments.CloneSanitized();
						SwitchColorsOnAfterCapture();
						colorsOff = false;
						await Task.Run(() => StillFrameColors.Apply(tempPath, colors)).ConfigureAwait(true);
					}

					var turn = backend.PictureTurn;
					if (turn != RotateFlipType.RotateNoneFlipNone) await Task.Run(() => TurnPicture(tempPath, turn)).ConfigureAwait(true);

					savedPath = StillFrameNamer.CommitAtomicallyWithoutOverwrite(tempPath, safeDir, stem);
					SetStatus(UiStrings.Format("Status_StillSaved", Path.GetFileName(savedPath)));
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
				{
					Logger.Log(Logger.Level.Warning, $"Failed to save still frame: {ex.Message}");
					SetStatus(UiStrings.Get("Status_StillSaveFailed"));
				}
				finally
				{
					if (colorsOff) SwitchColorsOnAfterCapture();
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

		private static void TurnPicture(string pngPath, RotateFlipType turn)
		{
			using var stream = new MemoryStream(File.ReadAllBytes(pngPath));
			using var picture = new Bitmap(stream);
			picture.RotateFlip(turn);
			picture.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
		}

		/// <summary>
		/// Returns the name of the message to show when it fails. VLC writes the file before it returns, and reports
		/// success also when it got no picture in half a second, as it can happen just after it was started. So it is
		/// asked again, for three seconds.
		/// </summary>
		private static async Task<string?> TakeSnapshotAsync(IPlaybackBackend backend, string path, uint width, uint height, CancellationToken ct)
		{
			var deadline = Environment.TickCount64 + 3_000;
			do
			{
				if (!await Task.Run(() => backend.TakeSnapshot(path, width, height)).ConfigureAwait(true)) return "Status_StillCaptureFailed";
				if (await WaitForCompletedFileAsync(path, TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(true)) return null;
			}
			while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested);
			return "Status_StillTimeout";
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
			long timeMs = Math.Max(0L, GetPlaybackTimeMs());
			_abRepeatLoop.MarkA(timeMs);
			UpdatePlaybackToolsStatusIndicator();
			SetStatus(UiStrings.Format("Status_AbRepeatASet", VideoFileInfo.FormatTime(timeMs)));
		}

		private void MarkAbRepeatB()
		{
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia) return;
			long timeMs = Math.Max(0L, GetPlaybackTimeMs());
			if (!_abRepeatLoop.MarkB(timeMs))
			{
				SetStatus(_abRepeatLoop.PointAMs.HasValue
					? UiStrings.Get("Status_AbRepeatBAfterA")
					: UiStrings.Get("Status_AbRepeatMarkAFirst"));
				return;
			}
			UpdatePlaybackToolsStatusIndicator();
			SetStatus(UiStrings.Format("Status_AbRepeatActive", _abRepeatLoop.FormatIndicator()));
		}

		private void ClearAbRepeat()
		{
			if (!_abRepeatLoop.PointAMs.HasValue && !_abRepeatLoop.PointBMs.HasValue) return;
			_abRepeatLoop.Clear();
			UpdatePlaybackToolsStatusIndicator();
			SetStatus(UiStrings.Get("Status_AbRepeatCleared"));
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
				ClearPausedFrameStepOffset();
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
			SetStatus(UiStrings.Format("Status_ExtraSubFoldersSaved", _extraSubtitleFolders.Count));
		}

		private void PromptLoadExternalSubtitle()
		{
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia)
			{
				SetStatus(UiStrings.Get("Status_OpenVideoBeforeSub"));
				return;
			}
			using var dialog = new OpenFileDialog
			{
				Title = UiStrings.Get("Dialog_LoadSubtitleTitle"),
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
				SetStatus(UiStrings.Format("Status_LoadedSubtitle", Path.GetFileName(dialog.FileName)));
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
				error = UiStrings.Get("Status_SubNoActiveMedia");
				return false;
			}
			if (!SubtitleFileDiscovery.TryValidateLocalSubtitlePath(filePath, out var normalized))
			{
				error = UiStrings.Get("Status_SubUnsupported");
				return false;
			}
			if (!File.Exists(normalized))
			{
				error = UiStrings.Get("Status_SubNotFound");
				return false;
			}
			if (!backend.AddSubtitleFile(normalized, select: true))
			{
				error = UiStrings.Get("Status_SubAttachFailed");
				return false;
			}
			_attachedSidecarSubtitlePaths.Add(normalized);
			_pendingSidecarSubtitlePaths?.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
			_pendingSubtitleTrackRestore = false;
			_pendingExternalSubtitleRestore = false;
			_pendingPreferredSubtitleLanguage = null;
			FinalizePendingTrackPreferencesIfComplete();
			RecordAndPersistExternalSubtitlePreference(normalized);
			return true;
		}

		private void TryAttachPendingSidecarSubtitles()
		{
			if (!_autoLoadSidecarSubtitles) return;
			var pending = _pendingSidecarSubtitlePaths;
			if (pending == null || pending.Count == 0) return;
			var backend = _playbackBackend;
			if (backend == null || !backend.HasMedia) return;
			bool selectNext = _attachedSidecarSubtitlePaths.Count == 0 && !ShouldSuppressSidecarAutoSelect();
			List<string>? remaining = null;
			foreach (var path in pending)
			{
				if (string.IsNullOrWhiteSpace(path) || _attachedSidecarSubtitlePaths.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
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

		private void ShowFindSubtitlesDialog()
		{
			var mediaPath = _activeMediaFilePath;
			if (_playbackBackend is not { HasMedia: true } || string.IsNullOrWhiteSpace(mediaPath))
			{
				SetStatus(UiStrings.Get("Status_OpenVideoBeforeFindSubtitles"));
				return;
			}
			if (_findSubtitlesForm != null)
			{
				_findSubtitlesForm.Activate();
				_ = _findSubtitlesForm.ReloadAsync();
				return;
			}
			_findSubtitlesForm = new FindSubtitlesForm(
				token => FindSubtitleSourcesAsync(mediaPath, token),
				(source, token) => source.ReadAsync(mediaPath, FfmpegBinaryResolver.GetFfmpegPath(), token),
				GetPlaybackTimeMs,
				timeMs => _ = GoToTimeMsAsync(timeMs, mediaPath),
				_subtitleDelayMs,
				_themeColors);
			_findSubtitlesForm.FormClosed += (_, __) => _findSubtitlesForm = null;
			_findSubtitlesForm.Show(this);
		}

		/// <summary>The subtitle tracks as LibVLC lists them. With the subtitles off, the first one with text is chosen.</summary>
		private async Task<FindSubtitlesForm.Choice> FindSubtitleSourcesAsync(string mediaPath, CancellationToken cancellationToken)
		{
			IReadOnlyList<MediaStreamInfo>? streams = null;
			if (!string.IsNullOrWhiteSpace(FfmpegBinaryResolver.GetFfprobePath()))
			{
				try
				{
					var probe = await FfmpegProcessRunner.AnalyseMediaAsync(mediaPath, cancellationToken).ConfigureAwait(true);
					streams = probe.Streams.Where(s => s.Type == "subtitle").ToList();
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Logger.Log(Logger.Level.Warning, $"Could not ask for the subtitle streams of {mediaPath}: {ex.Message}");
				}
			}
			var backend = _playbackBackend;
			var tracks = backend is { HasMedia: true }
				? backend.GetSubtitleTracks().Where(t => t.Id >= 0).ToList()
				: new List<MediaTrackInfo>();
			var sources = SubtitleSource.FromTracks(tracks, streams, _attachedSidecarSubtitlePaths);
			int selected = tracks.FindIndex(t => t.Id == backend!.SubtitleTrackId);
			if (selected < 0) selected = Math.Max(0, sources.ToList().FindIndex(s => s.IsText));
			return new FindSubtitlesForm.Choice(sources, selected);
		}

		private void AdjustSubtitleDelay(int deltaSteps)
		{
			_subtitleDelayMs = PlaybackDelayPolicy.Step(_subtitleDelayMs, deltaSteps);
			_findSubtitlesForm?.SetDelay(_subtitleDelayMs);
			if (_playbackBackend != null && _playbackBackend.HasMedia)
			{
				_playbackBackend.SubtitleDelayUs = _subtitleDelayMs * 1000L;
				RecordAndPersistDelayPreferences();
			}
			UpdatePlaybackToolsStatusIndicator();
			SetStatus(UiStrings.Format("Status_SubtitleDelay", _subtitleDelayMs));
		}

		private void AdjustAudioDelay(int deltaSteps)
		{
			_audioDelayMs = PlaybackDelayPolicy.Step(_audioDelayMs, deltaSteps);
			if (_playbackBackend != null && _playbackBackend.HasMedia)
			{
				_playbackBackend.AudioDelayUs = _audioDelayMs * 1000L;
				RecordAndPersistDelayPreferences();
			}
			UpdatePlaybackToolsStatusIndicator();
			SetStatus(UiStrings.Format("Status_AudioDelay", _audioDelayMs));
		}

		private void ResetDelays()
		{
			_subtitleDelayMs = 0;
			_findSubtitlesForm?.SetDelay(0);
			_audioDelayMs = 0;
			if (_playbackBackend != null && _playbackBackend.HasMedia)
			{
				_playbackBackend.SubtitleDelayUs = 0L;
				_playbackBackend.AudioDelayUs = 0L;
				RecordAndPersistDelayPreferences();
			}
			UpdatePlaybackToolsStatusIndicator();
			SetStatus(UiStrings.Get("Status_DelaysReset"));
		}

		private void ResetPerFilePlaybackTools()
		{
			HideSeekPreview();
			_findSubtitlesForm?.Close();
			_abRepeatLoop.Clear();
			_clipsToSave.Clear();
			_subtitleDelayMs = 0;
			_audioDelayMs = 0;
			_pendingSidecarSubtitlePaths = null;
			_attachedSidecarSubtitlePaths.Clear();
			_lastAbLoopSeekTick = 0;
			ClearPausedFrameStepOffset();
			Volatile.Write(ref _cachedActiveFps, 0f);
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
			var text = string.Join("  ", new[] { PlaybackDelayPolicy.FormatStatus(_subtitleDelayMs, _audioDelayMs, _abRepeatLoop), DescribeStopAfter() }.Where(part => part.Length > 0));
			bool canSaveClip = (_abRepeatLoop.IsActive || _clipsToSave.Count > 0) && !string.IsNullOrWhiteSpace(_activeMediaFilePath);
			UiHelpers.SafeInvoke(this, () =>
			{
				_playbackToolsStatusLabel.Text = text;
				_playbackToolsStatusLabel.Visible = !string.IsNullOrEmpty(text);
				if (_saveClipMenuItem != null && !_saveClipMenuItem.IsDisposed)
				{
					_saveClipMenuItem.Enabled = canSaveClip;
				}
			}, "UpdatePlaybackToolsStatusIndicator");
		}
	}
}
