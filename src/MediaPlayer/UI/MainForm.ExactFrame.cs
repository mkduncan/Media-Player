using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	// The clock and the picture after a seek while paused. LibVLC 3 keeps reporting an older time, shows a frame
	// that can be a few frames early, and does nothing visible at the first step.
	public sealed partial class MainForm
	{
		private const int ColorsOffDelayMs = 200;
		private const int ShownFrameWidth = 256;
		private const int MaxAlignAttempts = 3;
		private const int MaxRepeatedSeeks = 3;

		private double _pausedClockMs;
		private bool _pausedTargetIsSeek;
		private bool _nextStepNeedsCheck;
		private int _pausedSeekVersion;
		private CancellationTokenSource? _alignCts;
		private ExactFrameReferences? _shownReferences;
		private int _shownReferenceIndex;
		private Task _exactFrameSearch = Task.CompletedTask;
		private int _colorsOffHolds;
		private int _backSteps;
		private bool _isSteppingBack;
		private IPlaybackBackend? _colorsOffBackend;

		internal static TimeSpan[] ReferenceLimits { get; set; } = { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40) };
		internal bool IsPausedPictureAlignedForTests => _shownReferences != null;
		internal Task StepFrameBackForTestsAsync() => StepFrameBackAsync();
		internal static int ShownFrameCapturesForTests { get; set; }
		internal void CancelExactFrameSearchForTests() => _alignCts?.Cancel();
		internal Task ApplyRotationForTestsAsync(VideoRotation rotation) => ApplyRotationAsync(rotation);

		/// <summary>Seeks, and while paused keeps the wanted time as the clock.</summary>
		private void SeekToTime(IPlaybackBackend backend, long targetMs)
		{
			ClearPausedFrameStepOffset();
			backend.Time = targetMs;
			HoldPausedClock(backend, targetMs);
		}

		/// <summary>VLC was too slow for the repair before a seek, and has played on from there. Pauses it and shows the wanted frame again.</summary>
		private async Task FinishTimingRepairAsync(IPlaybackBackend backend)
		{
			long targetMs = -1;
			await RunPlaybackActionAsync(() =>
			{
				if (!ReferenceEquals(backend, _playbackBackend) || !backend.FinishTimingRepair()) return Task.CompletedTask;
				if (!IsPausedOnMedia(backend) || !Volatile.Read(ref _hasPausedFrameStepTarget)) return Task.CompletedTask;
				targetMs = Interlocked.Read(ref _pausedFrameStepTargetMs);
				SeekToTime(backend, targetMs);
				return Task.CompletedTask;
			}).ConfigureAwait(true);
			if (targetMs >= 0) await ShowExactFrameAsync(targetMs).ConfigureAwait(true);
		}

		private void SeekToFraction(IPlaybackBackend backend, float fraction)
		{
			ClearPausedFrameStepOffset();
			backend.Position = fraction;
			long length = GetPlaybackLengthMs();
			if (length > 0) HoldPausedClock(backend, (long)(length * (double)fraction));
		}

		private bool IsPausedOnMedia(IPlaybackBackend backend)
		{
			PlayerState state;
			lock (_stateLock) state = _playerState;
			// A seek while paused can leave the state at Buffering, because VLC reports the pause only once. Right after a
			// pause, VLC has stopped and its report is still on the way.
			return backend.HasMedia && (state == PlayerState.Paused || (state == PlayerState.Buffering && !backend.IsPlaying) || backend.IsPaused);
		}

		private void HoldPausedClock(IPlaybackBackend backend, long targetMs)
		{
			Logger.Log(Logger.Level.Info, $"hold {targetMs}: onMedia {IsPausedOnMedia(backend)}, playing {backend.IsPlaying}, paused {backend.IsPaused}");
			if (!IsPausedOnMedia(backend)) return;
			SetPausedClock(targetMs);
			Volatile.Write(ref _awaitingFrameStepPause, backend.IsPlaying);
			Volatile.Write(ref _pausedTargetIsSeek, true);
			Volatile.Write(ref _hasPausedFrameStepTarget, true);
			_nextStepNeedsCheck = true;
		}

		// Rounded down, so that a jump back to a time taken from this clock finds the same frame, not the one after it.
		private void SetPausedClock(double timeMs)
		{
			_pausedClockMs = Math.Max(0, timeMs);
			Interlocked.Exchange(ref _pausedFrameStepTargetMs, (long)Math.Floor(_pausedClockMs + 0.001));
		}

		/// <summary>The time to save or to come back to: the shown time while paused, or else VLC's.</summary>
		private long GetPositionToKeepMs(IPlaybackBackend? backend)
		{
			if (backend == null || !backend.HasMedia) return _lastKnownPositionMs;
			long shown = GetPlaybackTimeMs();
			return shown > 0 ? shown : _lastKnownPositionMs;
		}

		/// <summary>
		/// After a seek to <paramref name="targetMs"/> while paused, steps VLC forward until it shows the first frame at
		/// or after that time. Leaves VLC's own choice when FFmpeg is missing or the user does something else first.
		/// </summary>
		private Task<bool> ShowExactFrameAsync(long targetMs, ExactFrameReferences? known = null)
		{
			var search = SearchExactFrameAsync(targetMs, known);
			_exactFrameSearch = search;
			return search;
		}

		/// <summary>Lets a search that is still running finish first, so that a step starts from its frame. A step ends a slow one.</summary>
		private Task WaitForExactFrameAsync() =>
			_exactFrameSearch.IsCompleted ? Task.CompletedTask : Task.WhenAny(_exactFrameSearch, Task.Delay(2_000));

		/// <summary>Waits as long as the search takes, because a still picture carries the time of the jump in its name.</summary>
		private async Task WaitForEndOfExactFrameSearchAsync()
		{
			while (!_exactFrameSearch.IsCompleted) await Task.WhenAny(_exactFrameSearch).ConfigureAwait(true);
		}

		private async Task<bool> SearchExactFrameAsync(long targetMs, ExactFrameReferences? known)
		{
			var backend = _playbackBackend;
			var path = _activeMediaFilePath;
			if (backend == null || string.IsNullOrWhiteSpace(path) || !Volatile.Read(ref _pausedTargetIsSeek)) return false;
			if (string.IsNullOrWhiteSpace(FfmpegBinaryResolver.GetFfmpegPath())) return false;

			int version = Volatile.Read(ref _pausedSeekVersion);
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(_formCts.Token);
			Interlocked.Exchange(ref _alignCts, cts)?.Cancel();
			bool colorsOff = false;
			try
			{
				FramePixels? shown = null;
				await RunWhilePausedAsync(version, async () =>
				{
					colorsOff = SwitchColorsOffForCapture(backend);
					shown = await CaptureAfterSeekAsync(backend, cts.Token).ConfigureAwait(true);
					for (int repeat = 0; shown == null && known == null && repeat < MaxRepeatedSeeks; repeat++)
					{
						backend.Time = targetMs;
						shown = await CaptureAfterSeekAsync(backend, cts.Token).ConfigureAwait(true);
					}
				}).ConfigureAwait(true);
				// VLC shows nothing for a while when the next picture is seconds away. A seek to an earlier one brings it back.
				var references = known;
				if (references == null && shown != null)
				{
					references = await LoadReferencesAsync(backend, path, targetMs, shown.Width, shown.Height, cts.Token).ConfigureAwait(true);
				}
				Logger.Log(Logger.Level.Info, $"shown {shown != null}, references {references?.Frames.Count}");
				if (references == null) return false;

				int wanted = references.IndexFor(targetMs);
				if (!references.HasLeadFor(wanted))
				{
					(references, wanted) = await LoadWithLeadAsync(backend, path, references, wanted, cts.Token).ConfigureAwait(true);
				}
				bool reached = await StepToReferenceAsync(backend, shown, targetMs, references, wanted, version, cts.Token).ConfigureAwait(true);
				if (!reached) Logger.Log(Logger.Level.Info, $"The exact frame at {targetMs} ms was not reached.");
				return reached;
			}
			catch (OperationCanceledException)
			{
				Logger.Log(Logger.Level.Info, "search cancelled");
				return false;
			}
			catch (Exception ex) when (IsReferenceFailure(ex))
			{
				Logger.Log(Logger.Level.Warning, $"Exact frame at {targetMs} ms: {ex.Message}");
				return false;
			}
			finally
			{
				Interlocked.CompareExchange(ref _alignCts, null, cts);
				if (colorsOff)
				{
					// VLC can hang when it gets a setting while another thread stops the media, so this waits for its turn too.
					await RunPlaybackActionAsync(() =>
					{
						SwitchColorsOnAfterCapture();
						return Task.CompletedTask;
					}).ConfigureAwait(true);
				}
			}
		}

		/// <summary>
		/// Each step takes the playback lock for itself, so that playing or seeking goes first and ends the search.
		/// VLC sometimes passes a frame without showing it, or shows a damaged picture; then the search starts again a
		/// little earlier. When the picture has blocks of the one before, or its subtitle is missing, the same seek once
		/// more brings the right one. If it brings the same picture again, that is how it looks.
		/// </summary>
		private async Task<bool> StepToReferenceAsync(
			IPlaybackBackend backend, FramePixels? shown, long seekMs, ExactFrameReferences references, int wanted, int version, CancellationToken cancellationToken)
		{
			bool reached = false;
			int repeats = 0;
			FramePixels? doubted = null;
			for (int attempt = 0; attempt < MaxAlignAttempts && !reached; attempt++)
			{
				if ((attempt > 0 || repeats > 0) && !await RunWhilePausedAsync(version, async () =>
				{
					backend.Time = attempt > 0 ? GetEarlierSeekMs(references, wanted, attempt) : seekMs;
					_nextStepNeedsCheck = true;
					shown = await CaptureAfterSeekAsync(backend, cancellationToken).ConfigureAwait(true);
				}).ConfigureAwait(true)) return false;

				bool again = false;
				int unchanged = 0;
				// The wanted frame is not further away than this, so more steps mean that VLC passed it without showing it.
				for (int step = 0; shown != null && step < wanted + 5; step++)
				{
					int index = references.FindShown(shown, wanted);
					reached = index == wanted;
					Logger.Log(Logger.Level.Info, $"attempt {attempt}, repeat {repeats}, step {step}: shown {index} of wanted {wanted}, spu {backend.SubtitleTrackId}, time {backend.Time}");
					// Now and then VLC shows the right picture and leaves its clock at the key frame. The subtitle is
					// missing then.
					bool noSubtitle = reached && attempt == 0 && backend.SubtitleTrackId >= 0 && backend.Time < seekMs - 100;
					bool isMixed = (reached || step == 0) && repeats < MaxRepeatedSeeks
						&& references.HasOtherContent(shown, index) && doubted?.SameAs(shown) != true;
					if (noSubtitle || isMixed)
					{
						again = repeats < MaxRepeatedSeeks;
						doubted = shown;
						reached = false;
						break;
					}
					if (reached || index < 0 || index > wanted) break;
					// VLC cannot step into the last frames of a file: it shows them only when it plays to the end.
					if (unchanged > wanted - index + 2) return false;
					var before = shown;
					if (!await RunWhilePausedAsync(version, async () =>
					{
						shown = await StepAndCaptureAsync(backend, before, cancellationToken).ConfigureAwait(true);
						_nextStepNeedsCheck = false;
					}).ConfigureAwait(true)) return false;
					unchanged = shown != null && shown.SameAs(before) ? unchanged + 1 : 0;
				}
				if (again)
				{
					repeats++;
					attempt--;
				}
			}

			return reached && await RunWhilePausedAsync(version, () =>
			{
				_shownReferences = references;
				_shownReferenceIndex = wanted;
				return Task.CompletedTask;
			}).ConfigureAwait(true);
		}

		/// <summary>
		/// The first step after a seek: VLC often shows nothing new for it, or passes a frame. Returns false when the
		/// ordinary step has to do.
		/// </summary>
		private async Task<bool> StepFirstFrameAfterSeekAsync(IPlaybackBackend backend)
		{
			_nextStepNeedsCheck = false;
			var references = _shownReferences;
			int next = _shownReferenceIndex + 1;
			var token = _formCts.Token;
			bool colorsOff = SwitchColorsOffForCapture(backend);
			try
			{
				if (colorsOff) await Task.Delay(ColorsOffDelayMs, token).ConfigureAwait(true);
				var before = await CaptureShownFrameAsync(backend, token).ConfigureAwait(true);
				if (before == null) return false;
				var shown = await StepAndCaptureAsync(backend, before, token).ConfigureAwait(true);
				if (references == null || next >= references.Frames.Count)
				{
					if (shown != null && shown.SameAs(before)) await StepAndCaptureAsync(backend, before, token).ConfigureAwait(true);
					return true;
				}

				for (int attempt = 1; ; attempt++)
				{
					for (int step = 0; shown != null && step < 8; step++)
					{
						int index = references.FindShown(shown, next);
						if (index == next) return true;
						if (index < 0 || index > next) break;
						shown = await StepAndCaptureAsync(backend, shown, token).ConfigureAwait(true);
					}
					if (attempt == MaxAlignAttempts) return true;
					backend.Time = GetEarlierSeekMs(references, next, attempt);
					shown = await CaptureAfterSeekAsync(backend, token).ConfigureAwait(true);
				}
			}
			catch (OperationCanceledException)
			{
				// The program is closing.
			}
			finally
			{
				if (colorsOff) SwitchColorsOnAfterCapture();
			}
			return true;
		}

		/// <summary>
		/// Shows the frame before the shown one. VLC cannot step backwards, so FFmpeg says when that frame is, and the
		/// player jumps to it. That takes longer than a key repeats, so presses that come meanwhile go back together.
		/// </summary>
		private async Task StepFrameBackAsync()
		{
			_backSteps++;
			if (_isSteppingBack) return;
			_isSteppingBack = true;
			try
			{
				bool first = true;
				while (_backSteps > 0)
				{
					int steps = _backSteps;
					_backSteps = 0;
					// Playing in the meantime takes the presses back that are left.
					if (!await GoBackFramesAsync(steps, mayPause: first).ConfigureAwait(true)) return;
					first = false;
				}
			}
			finally
			{
				_backSteps = 0;
				_isSteppingBack = false;
			}
		}

		private async Task<bool> GoBackFramesAsync(int steps, bool mayPause)
		{
			if (string.IsNullOrWhiteSpace(FfmpegBinaryResolver.GetFfmpegPath()))
			{
				SetStatus(UiStrings.Get("Status_StepBackNeedsFfmpeg"));
				return false;
			}
			await WaitForExactFrameAsync().ConfigureAwait(true);

			var backend = _playbackBackend;
			var path = _activeMediaFilePath;
			if (backend == null || string.IsNullOrWhiteSpace(path)) return false;
			bool ready = false;
			int version = 0;
			long clockMs = 0;
			FramePixels? shown = null;
			await RunPlaybackActionAsync(async () =>
			{
				if (!ReferenceEquals(backend, _playbackBackend) || !backend.HasMedia || (backend.IsPlaying && !mayPause)) return;
				CancelExactFrameSearch();
				if (backend.IsPlaying)
				{
					backend.Pause();
					UpdatePlayerState(PlayerState.Paused);
					var deadline = Environment.TickCount64 + 1_000;
					while (backend.IsPlaying && Environment.TickCount64 < deadline) await Task.Delay(20, _formCts.Token).ConfigureAwait(true);
				}
				if (!IsPausedOnMedia(backend)) return;
				bool colorsOff = SwitchColorsOffForCapture(backend);
				try
				{
					if (colorsOff) await Task.Delay(ColorsOffDelayMs, _formCts.Token).ConfigureAwait(true);
					shown = await CaptureShownFrameAsync(backend, _formCts.Token).ConfigureAwait(true);
				}
				finally
				{
					if (colorsOff) SwitchColorsOnAfterCapture();
				}
				clockMs = Math.Max(0L, GetPlaybackTimeMs());
				version = Volatile.Read(ref _pausedSeekVersion);
				ready = true;
			}).ConfigureAwait(true);
			if (!ready) return false;

			// FFmpeg reads outside of the playback lock, so playing or seeking never waits for it.
			ExactFrameReferences? references = null;
			int index = -1;
			try
			{
				if (shown != null) (references, index) = await FindFrameBeforeAsync(backend, path, shown, clockMs, steps, _formCts.Token).ConfigureAwait(true);
			}
			catch (OperationCanceledException)
			{
				return false;
			}
			catch (Exception ex) when (IsReferenceFailure(ex))
			{
				Logger.Log(Logger.Level.Warning, $"The frame before {clockMs} ms: {ex.Message}");
			}

			long targetMs = -1;
			await RunPlaybackActionAsync(() =>
			{
				if (_isStoppingMedia || Volatile.Read(ref _pausedSeekVersion) != version || backend.IsPlaying) return Task.CompletedTask;
				if (references == null || index < 0)
				{
					SetStatus(UiStrings.Get(references == null ? "Status_StepBackFailed" : "Status_StepBackAtStart"));
					return Task.CompletedTask;
				}
				targetMs = (long)Math.Floor(references.Frames[index].TimeMs + 0.001);
				SeekToTime(backend, targetMs);
				UpdatePlaybackUi();
				return Task.CompletedTask;
			}).ConfigureAwait(true);
			if (targetMs < 0) return false;

			bool reached = await ShowExactFrameAsync(targetMs, references!.HasLeadFor(index) ? references : null).ConfigureAwait(true);
			// Another jump, or a step that came in between, has its own message.
			if (Interlocked.Read(ref _pausedFrameStepTargetMs) == targetMs) SetStatus(UiStrings.Get(reached ? "Status_SteppedFrameBack" : "Status_StepBackFailed"));
			return reached;
		}

		/// <summary>
		/// Returns the frame that is <paramref name="steps"/> before the shown one, or the first of the file. The index is
		/// -1 when the first one is shown already, and there are no references when FFmpeg cannot tell.
		/// </summary>
		private async Task<(ExactFrameReferences? References, int Index)> FindFrameBeforeAsync(
			IPlaybackBackend backend, string path, FramePixels shown, long clockMs, int steps, CancellationToken cancellationToken)
		{
			var references = _shownReferences;
			int index = references?.FindShown(shown, _shownReferenceIndex) ?? -1;
			if (index < 0)
			{
				references = await LoadReferencesAsync(backend, path, clockMs, shown.Width, shown.Height, cancellationToken).ConfigureAwait(true);
				// VLC's clock can be some frames away from the picture that it shows.
				index = references?.FindShown(shown, references.IndexFor(clockMs)) ?? -1;
				if (index < 0) return (null, -1);
			}

			bool moved = false;
			while (steps > 0)
			{
				if (index == 0)
				{
					if (references!.StartMs == 0) break;
					(references, index) = await LoadWithLeadAsync(backend, path, references!, index, cancellationToken).ConfigureAwait(true);
					if (index == 0) return (references.StartMs == 0 && !moved ? references : null, -1);
				}
				int part = Math.Min(steps, index);
				index -= part;
				steps -= part;
				moved = true;
			}
			return (references, moved ? index : -1);
		}

		/// <summary>
		/// Reads the same frame again with more frames before it. A slide show or a screen recording can keep a picture for
		/// a long time, and VLC can be on the other side of that. Returns what was given when there is nothing better.
		/// </summary>
		private async Task<(ExactFrameReferences References, int Index)> LoadWithLeadAsync(
			IPlaybackBackend backend, string path, ExactFrameReferences references, int index, CancellationToken cancellationToken)
		{
			long timeMs = (long)Math.Floor(references.Frames[index].TimeMs + 0.001);
			long leadMs = ExactFrameReferences.GetLeadMs(ResolveEffectiveFrameRate(backend));
			// A start with too few frames before this one is too late, and one with more of them than are read at once is too early.
			long tooLateMs = references.StartMs;
			long? tooEarlyMs = null;
			for (int attempt = 0; attempt < 10 && !references.HasLeadFor(index); attempt++)
			{
				leadMs *= 4;
				long startMs = tooEarlyMs is { } early ? (early + tooLateMs) / 2 : Math.Max(0L, timeMs - leadMs);
				var earlier = await LoadReferencesAsync(backend, path, timeMs, references.Width, references.Height, cancellationToken, timeMs - startMs).ConfigureAwait(true);
				if (earlier == null) break;
				int found = earlier.IndexFor(timeMs);
				if (earlier.Frames[found].TimeMs < timeMs - 1)
				{
					tooEarlyMs = (long)earlier.Frames[found].TimeMs;
					continue;
				}
				(references, index) = (earlier, found);
				tooLateMs = startMs;
			}
			return (references, index);
		}

		/// <summary>
		/// When other programs keep the computer busy, FFmpeg can need more than ten seconds for a moment's work. It is then
		/// asked again and gets more time. Until the answer comes, the picture is VLC's own choice; the next jump, a step or
		/// playing ends the wait.
		/// </summary>
		private async Task<ExactFrameReferences?> LoadReferencesAsync(
			IPlaybackBackend backend, string path, long timeMs, int width, int height, CancellationToken cancellationToken, long? leadMs = null, long? aheadMs = null)
		{
			for (int attempt = 0; ; attempt++)
			{
				try
				{
					return await ExactFrameReferences.LoadAsync(
						path, timeMs, ResolveEffectiveFrameRate(backend), width, height, ActiveVlcTransform, backend.CropGeometry, cancellationToken, leadMs, aheadMs,
						ReferenceLimits[attempt]).ConfigureAwait(true);
				}
				catch (TimeoutException ex) when (attempt + 1 < ReferenceLimits.Length)
				{
					Logger.Log(Logger.Level.Info, $"The frames around {timeMs} ms are read again: {ex.Message}");
				}
			}
		}

		private static bool IsReferenceFailure(Exception ex) =>
			ex is IOException or InvalidDataException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception;

		/// <summary>
		/// Reads on when the shown frame is the last one whose time is known, so that the clock stays exact in every step.
		/// It reads far ahead, because a step waits for it. When that takes too long, the frame rate has to do.
		/// </summary>
		private async Task ReadFurtherReferencesAsync(IPlaybackBackend backend)
		{
			var references = _shownReferences;
			var path = _activeMediaFilePath;
			if (references == null || _shownReferenceIndex + 1 < references.Frames.Count || string.IsNullOrWhiteSpace(path)) return;
			using var limit = CancellationTokenSource.CreateLinkedTokenSource(_formCts.Token);
			limit.CancelAfter(2_000);
			try
			{
				long lastMs = (long)Math.Floor(references.Frames[^1].TimeMs + 0.001);
				long aheadMs = 4 * ExactFrameReferences.GetLeadMs(ResolveEffectiveFrameRate(backend));
				var further = await LoadReferencesAsync(backend, path, lastMs, references.Width, references.Height, limit.Token, aheadMs: aheadMs).ConfigureAwait(true);
				if (further == null || !ReferenceEquals(_shownReferences, references)) return;
				_shownReferences = further;
				_shownReferenceIndex = further.IndexFor(lastMs);
			}
			catch (Exception ex) when (ex is OperationCanceledException || IsReferenceFailure(ex))
			{
				Logger.Log(Logger.Level.Info, $"The frame times after {_pausedClockMs:F0} ms are not known: {ex.Message}");
			}
		}

		/// <summary>Moves the clock to the next frame, whose own time is known near a frame that was jumped to.</summary>
		private bool TryAdvanceClockByReference()
		{
			var references = _shownReferences;
			if (references == null) return false;
			if (_shownReferenceIndex + 1 >= references.Frames.Count)
			{
				_shownReferences = null;
				return false;
			}
			_shownReferenceIndex++;
			SetPausedClock(references.Frames[_shownReferenceIndex].TimeMs);
			return true;
		}

		/// <summary>Runs one short action under the playback lock if the picture still belongs to the same paused seek.</summary>
		private async Task<bool> RunWhilePausedAsync(int version, Func<Task> action)
		{
			bool ran = false;
			await RunPlaybackActionAsync(async () =>
			{
				if (_isStoppingMedia || Volatile.Read(ref _pausedSeekVersion) != version || !Volatile.Read(ref _hasPausedFrameStepTarget)) return;
				try
				{
					await action().ConfigureAwait(true);
				}
				catch (OperationCanceledException)
				{
					// Another jump took over, which is no playback error.
					return;
				}
				ran = Volatile.Read(ref _pausedSeekVersion) == version;
			}).ConfigureAwait(true);
			return ran;
		}

		private static long GetEarlierSeekMs(ExactFrameReferences references, int wanted, int attempt) =>
			Math.Max(0L, (long)references.Frames[Math.Max(0, wanted - (attempt * 2))].TimeMs - 1);

		/// <summary>
		/// After a seek VLC can still show the old picture, or none. One step brings the first new one, and shows it
		/// again when it was already there.
		/// </summary>
		private static async Task<FramePixels?> CaptureAfterSeekAsync(IPlaybackBackend backend, CancellationToken cancellationToken)
		{
			for (int attempt = 0; attempt < 2; attempt++)
			{
				await Task.Delay(60, cancellationToken).ConfigureAwait(true);
				backend.NextFrame();
				await Task.Delay(60, cancellationToken).ConfigureAwait(true);
				var shown = await CaptureShownFrameAsync(backend, cancellationToken).ConfigureAwait(true);
				if (shown != null) return shown;
			}
			return null;
		}

		private static async Task<FramePixels?> StepAndCaptureAsync(IPlaybackBackend backend, FramePixels? before, CancellationToken cancellationToken)
		{
			backend.NextFrame();
			var deadline = Environment.TickCount64 + 160;
			while (true)
			{
				await Task.Delay(15, cancellationToken).ConfigureAwait(true);
				var shown = await CaptureShownFrameAsync(backend, cancellationToken).ConfigureAwait(true);
				if (shown == null || before == null || !shown.SameAs(before) || Environment.TickCount64 >= deadline) return shown;
			}
		}

		/// <summary>
		/// VLC's snapshots are unusable while its colour filter runs on the graphics card, although the screen is right.
		/// Returns whether the caller must call <see cref="SwitchColorsOnAfterCapture"/>. A search that another jump
		/// cancelled can end after the next one has begun, so the colours come back only when nobody needs them off.
		/// </summary>
		private bool SwitchColorsOffForCapture(IPlaybackBackend backend)
		{
			if (!_pictureAdjustments.HasColorAdjustments) return false;
			if (_colorsOffHolds++ == 0 || !ReferenceEquals(_colorsOffBackend, backend))
			{
				var plain = _pictureAdjustments.CloneSanitized();
				plain.Brightness = PictureAdjustments.DefaultBrightness;
				plain.Contrast = PictureAdjustments.DefaultContrast;
				plain.Saturation = PictureAdjustments.DefaultSaturation;
				plain.Gamma = PictureAdjustments.DefaultGamma;
				backend.ApplyPictureAdjustments(plain);
				_colorsOffBackend = backend;
			}
			return true;
		}

		private void SwitchColorsOnAfterCapture()
		{
			if (--_colorsOffHolds > 0) return;
			_colorsOffBackend = null;
			_playbackBackend?.ApplyPictureAdjustments(_pictureAdjustments);
		}

		/// <summary>A small copy of the picture that VLC shows now. It passes through a temporary file, which is deleted at once.</summary>
		private static async Task<FramePixels?> CaptureShownFrameAsync(IPlaybackBackend backend, CancellationToken cancellationToken)
		{
			ShownFrameCapturesForTests++;
			var path = Path.Combine(Path.GetTempPath(), $"mediaplayer_frame_{Guid.NewGuid():N}.png");
			try
			{
				if (!await Task.Run(() => backend.TakeSnapshot(path, ShownFrameWidth, 0), cancellationToken).ConfigureAwait(true)) return null;
				if (!await WaitForCompletedFileAsync(path, TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(true)) return null;
				using var bitmap = new Bitmap(path);
				return FramePixels.FromBitmap(bitmap);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
			{
				Logger.Log(Logger.Level.Debug, $"The shown frame could not be read: {ex.Message}");
				return null;
			}
			finally
			{
				try { File.Delete(path); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(Logger.Level.Debug, $"Could not delete {path}: {ex.Message}"); }
			}
		}
	}
}
