using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Microsoft.Data.Sqlite;
using Xunit;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace MediaPlayer.Tests
{
	internal sealed class FakePlaybackBackend : IPlaybackBackend
	{
		public VlcMediaPlayer? NativePlayer => null;
		public bool IsPlaying { get; set; }
		public bool IsPaused { get; set; }
		public bool IsActive => IsPlaying;
		public bool IsSeekable { get; set; } = true;
		public bool HasMedia { get; set; }
		public long Length { get; set; } = 120_000;
		public long CurrentMediaDuration => Length;
		public long Time
		{
			get => _time;
			set
			{
				_time = value;
				TimeWrites.Add(value);
			}
		}
		private long _time;
		public List<long> TimeWrites { get; } = new();
		public float Position
		{
			get => _position;
			set
			{
				_position = value;
				PositionWrites.Add(value);
				if (Length > 0)
				{
					Time = (long)(Length * Math.Clamp(value, 0f, 1f));
				}
			}
		}
		private float _position;
		public int Volume { get; set; } = 80;
		public List<string> SoundDeviceWrites { get; } = new();
		private string _soundDeviceId = string.Empty;
		public string SoundDeviceId
		{
			get => _soundDeviceId;
			set
			{
				_soundDeviceId = value;
				SoundDeviceWrites.Add(value);
			}
		}
		public float Scale { get; set; }
		public string? AspectRatio { get; set; }
		public string? CropGeometry { get; set; }
		public int SubtitleTrackId { get; set; } = -1;
		public int AudioTrackId { get; set; } = 1;
		public long SubtitleDelayUs { get; set; }
		public long AudioDelayUs { get; set; }
		public float Fps { get; set; } = 30f;
		public List<MediaChapterInfo> Chapters { get; } = new();
		public int ChapterCount => Chapters.Count;
		private int _chapter = -1;
		public int Chapter
		{
			get => Chapters.Count == 0 ? -1 : _chapter;
			set
			{
				if (value >= 0 && value < Chapters.Count)
				{
					_chapter = value;
					if (Chapters[value].TimeOffsetMs > 0 || Length > 0)
					{
						Time = Chapters[value].TimeOffsetMs;
					}
					ChapterChanged?.Invoke(this, value);
				}
			}
		}
		public PictureAdjustments? LastAppliedPicture { get; private set; }
		public EqualizerSettings? LastAppliedEqualizer { get; private set; }
		public List<EqualizerPresetInfo> EqualizerPresets { get; } = new()
		{
			new(0, "Flat", 0f, new float[EqualizerSettings.BandCount]),
			new(1, "Rock", 2.5f, new[] { 4f, 3f, -1f, -2f, 0f, 1.5f, 3f, 4f, 4f, 4f })
		};

		public List<MediaTrackInfo> SubtitleTracks { get; } = new()
		{
			new(-1, "Disable"),
			new(2, "English"),
			new(3, "Spanish")
		};
		public List<MediaTrackInfo> AudioTracks { get; } = new()
		{
			new(1, "English Stereo"),
			new(2, "Director Commentary")
		};

		public List<string> PlayedFiles { get; } = new();
		public List<float> PositionWrites { get; } = new();
		public List<float> RatesSet { get; } = new();
		public List<int> IsPlayingCallerThreads { get; } = new();
		public int PauseCalls { get; private set; }
		public int StopCalls { get; private set; }
		public Func<string, bool>? OpenShouldSucceed { get; set; }
		public Action? OnStop { get; set; }
		public volatile bool TrackQueries;
		private int _trackedQueryCount;
		public int TrackedQueryCount => Volatile.Read(ref _trackedQueryCount);

		bool IPlaybackBackend.IsPlaying
		{
			get
			{
				if (TrackQueries) Interlocked.Increment(ref _trackedQueryCount);
				IsPlayingCallerThreads.Add(Environment.CurrentManagedThreadId);
				return IsPlaying;
			}
		}

		long IPlaybackBackend.Time
		{
			get
			{
				if (TrackQueries) Interlocked.Increment(ref _trackedQueryCount);
				return Time;
			}
			set => Time = value;
		}

		long IPlaybackBackend.Length
		{
			get
			{
				if (TrackQueries) Interlocked.Increment(ref _trackedQueryCount);
				return Length;
			}
		}

		int IPlaybackBackend.ChapterCount
		{
			get
			{
				if (TrackQueries) Interlocked.Increment(ref _trackedQueryCount);
				return Chapters.Count;
			}
		}

		public IReadOnlyList<MediaTrackInfo> GetSubtitleTracks() => SubtitleTracks;
		public IReadOnlyList<MediaTrackInfo> GetAudioTracks() => AudioTracks;
		public int GetChaptersCalls { get; private set; }
		public IReadOnlyList<MediaChapterInfo> GetChapters()
		{
			GetChaptersCalls++;
			return Chapters;
		}
		public bool NextChapter()
		{
			if (Chapters.Count == 0) return false;
			int next = _chapter < 0 ? 0 : Math.Min(Chapters.Count - 1, _chapter + 1);
			Chapter = next;
			return true;
		}
		public bool PreviousChapter()
		{
			if (Chapters.Count == 0) return false;
			int prev = _chapter <= 0 ? 0 : _chapter - 1;
			Chapter = prev;
			return true;
		}
		public void ApplyPictureAdjustments(PictureAdjustments adjustments) => LastAppliedPicture = adjustments.CloneSanitized();
		public void ApplyEqualizer(EqualizerSettings settings) => LastAppliedEqualizer = settings.CloneSanitized();
		public IReadOnlyList<EqualizerPresetInfo> GetEqualizerPresets() => EqualizerPresets;

		public bool Play()
		{
			IsPlaying = true;
			return true;
		}

		/// <summary>VLC goes on for a while after it was asked to pause, until the test ends that.</summary>
		public bool PausesLate { get; set; }

		public void Pause()
		{
			PauseCalls++;
			IsPlaying = PausesLate;
		}

		public void Stop()
		{
			StopCalls++;
			OnStop?.Invoke();
			IsPlaying = false;
		}

		public int NextFrameCalls { get; private set; }
		public List<string> AddedSubtitleFiles { get; } = new();
		public void NextFrame()
		{
			NextFrameCalls++;
			if (Fps > 0f) Time += (long)Math.Round(1000.0 / Fps);
		}
		public bool AddSubtitleFile(string filePath, bool select = true)
		{
			if (!SubtitleFileDiscovery.TryValidateLocalSubtitlePath(filePath, out var norm)) return false;
			AddedSubtitleFiles.Add(norm);
			int nextId = SubtitleTracks.Count == 0 ? 2 : SubtitleTracks.Max(t => t.Id) + 1;
			SubtitleTracks.Add(new MediaTrackInfo(nextId, Path.GetFileName(norm)));
			if (select) SubtitleTrackId = nextId;
			return true;
		}

		public int SetRate(float rate)
		{
			RatesSet.Add(rate);
			return 0;
		}

		public bool OpenAndPlay(string filePath, IEnumerable<string> mediaOptions, float rate, int volume)
		{
			PlayedFiles.Add(filePath);
			RatesSet.Add(rate);
			Volume = volume;
			Time = 0;
			_position = 0f;
			_chapter = -1;
			if (OpenShouldSucceed != null && !OpenShouldSucceed(filePath))
			{
				HasMedia = false;
				IsPlaying = false;
				return false;
			}
			HasMedia = true;
			IsPlaying = true;
			return true;
		}

		public void DetachAndDisposeMedia()
		{
			HasMedia = false;
			IsPlaying = false;
			Time = 0;
			_position = 0f;
			_chapter = -1;
		}

		public bool TryGetVideoSize(out uint width, out uint height)
		{
			width = 1280;
			height = 720;
			return true;
		}

		public int TakeSnapshotCalls { get; private set; }
		public int CaptureFrameInMemoryCalls { get; private set; }
		public Func<Bitmap?>? CaptureFrameOverride { get; set; }
		/// <summary>Without a picture no file is written, although the call succeeds, as in VLC.</summary>
		public Func<Bitmap?>? SnapshotOverride { get; set; }

		public bool TakeSnapshot(string filePath, uint width, uint height)
		{
			TakeSnapshotCalls++;
			if (SnapshotOverride == null) return false;
			using var picture = SnapshotOverride();
			picture?.Save(filePath);
			return true;
		}

		public RotateFlipType PictureTurn { get; set; }

		public Bitmap? CaptureFrameInMemory()
		{
			CaptureFrameInMemoryCalls++;
			return CaptureFrameOverride?.Invoke();
		}

		public void RaisePlaying() => Playing?.Invoke(this, EventArgs.Empty);
		public void RaisePaused() => Paused?.Invoke(this, EventArgs.Empty);
		public void RaiseStopped() => Stopped?.Invoke(this, EventArgs.Empty);
		public void RaiseBuffering() => Buffering?.Invoke(this, EventArgs.Empty);
		public void RaiseLengthChanged() => LengthChanged?.Invoke(this, EventArgs.Empty);
		public void RaiseTimeChanged(long ms) => TimeChanged?.Invoke(this, ms);
		public void RaiseEndReached() => EndReached?.Invoke(this, EventArgs.Empty);
		public void RaiseEncounteredError() => EncounteredError?.Invoke(this, EventArgs.Empty);

		public event EventHandler? EndReached;
		public event EventHandler? Playing;
		public event EventHandler? Paused;
		public event EventHandler? Stopped;
		public event EventHandler? EncounteredError;
		public event EventHandler? Buffering;
		public event EventHandler? LengthChanged;
		public event EventHandler<long>? TimeChanged;
		public event EventHandler<int>? ChapterChanged;

		public void RaiseChapterChanged(int chapterIndex) => ChapterChanged?.Invoke(this, chapterIndex);

		public void Dispose() { }
	}

	[Collection("DiskDatabase")]
	public sealed class PlaybackBackendAndConformanceTests
	{
		private static VideoFileInfo MakeClip(string name, string codec = "h264", long durationMs = 60_000) => new()
		{
			FilePath = $@"C:\Videos\{name}",
			Filename = name,
			Extension = Path.GetExtension(name),
			Directory = @"C:\Videos",
			VideoCodec = codec,
			DurationMs = durationMs
		};

		[Fact]
		public void PlaybackNavigation_GetNextVisibleIndex_FollowsFilteredVisibleOrder()
		{
			// 6 items where filter hides every second item -> visible indices are [0, 2, 4].
			var visible = new[] { 0, 2, 4 };
			var shuffled = new List<int>();
			int pos = -1;

			Assert.Equal(2, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, 0, shuffled, ref pos, forward: true));
			Assert.Equal(4, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, 2, shuffled, ref pos, forward: true));
			Assert.Equal(-1, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, 4, shuffled, ref pos, forward: true));
			Assert.Equal(0, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.All, 4, shuffled, ref pos, forward: true));
			Assert.Equal(2, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, 4, shuffled, ref pos, forward: false));
			Assert.Equal(4, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.All, 0, shuffled, ref pos, forward: false));
		}

		[Fact]
		public void MainForm_PlaybackSeam_CoversTransportRepeatErrorsSeekSpeedAndTracks()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_pb_seam_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 100_000, Time = 50_000 };
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);

					var clips = new[]
					{
						MakeClip("a.mp4", "h264"),
						MakeClip("b.mp4", "hevc"),
						MakeClip("c.mp4", "h264"),
						MakeClip("d.mp4", "hevc")
					};
					form.SetPlaylistForTests(clips);

					// Play -> Pause -> Resume -> Next -> Previous -> Stop.
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.Equal(0, form.CurrentPlaylistIndexForTests);
					Assert.True(backend.IsPlaying);

					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.Equal(1, backend.PauseCalls);
					Assert.False(backend.IsPlaying);

					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(backend.IsPlaying);

					StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
					Assert.Equal(1, form.CurrentPlaylistIndexForTests);

					StaTestHelper.WaitPumping(form.PlayPreviousForTestsAsync());
					Assert.Equal(0, form.CurrentPlaylistIndexForTests);

					// Repeat One replays the same index on EndReached.
					form.SetLoopModeForTests(LoopMode.One);
					int beforeRepeatCount = backend.PlayedFiles.Count;
					StaTestHelper.WaitPumping(form.TriggerEndReachedForTestsAsync());
					Assert.Equal(0, form.CurrentPlaylistIndexForTests);
					Assert.Equal(beforeRepeatCount + 1, backend.PlayedFiles.Count);

					// Filtered play order: filter to codec:h264 -> indices [0, 2]; Next jumps directly to 2!
					StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
					form.SetLoopModeForTests(LoopMode.None);
					form.SetPlaylistForTests(clips, searchTerm: "codec:h264");
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.Equal(0, form.CurrentPlaylistIndexForTests);
					StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
					Assert.Equal(2, form.CurrentPlaylistIndexForTests);

					// Seek clamping (0..Length) and unknown length (Length == 0 must not clamp to 0).
					backend.Length = 100_000;
					backend.Time = 95_000;
					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(30));
					Assert.Equal(100_000, backend.Time);
					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(-200));
					Assert.Equal(0, backend.Time);
					backend.Length = 0;
					backend.Time = 10_000;
					StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(5));
					Assert.Equal(15_000, backend.Time);

					// Speed stepping via '[' and ']'.
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemCloseBrackets));
					Assert.Equal(1.25f, form.PlaybackRateForTests);
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemOpenBrackets));
					Assert.Equal(1.0f, form.PlaybackRateForTests);

					// Subtitle and audio track selection menus.
					form.SelectSubtitleTrack(2);
					Assert.Equal(2, backend.SubtitleTrackId);
					form.SelectAudioTrack(2);
					Assert.Equal(2, backend.AudioTrackId);

					// Error skipping & stopping after Min(count, MaxPlaybackRetries) errors.
					StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
					form.SetPlaylistForTests(new[] { MakeClip("e1.mp4"), MakeClip("e2.mp4") });
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					StaTestHelper.WaitPumping(form.TriggerEncounteredErrorForTestsAsync());
					Assert.Equal(1, form.CurrentPlaylistIndexForTests); // skipped to second file
					StaTestHelper.WaitPumping(form.TriggerEncounteredErrorForTestsAsync()); // hit Min(2, 5) -> stops
					Assert.False(backend.HasMedia);

					StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
					Assert.False(backend.IsPlaying);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void LibVlcCallbacks_NeverCallBackendIsPlayingOnCallbackThread()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_cb_thread_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { IsPlaying = true };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					_ = form.Handle; // Create HWND so SafeInvoke posts asynchronously onto UI thread.

					backend.IsPlayingCallerThreads.Clear();
					int callbackThreadId = -1;
					var done = new ManualResetEventSlim(false);
					var worker = new Thread(() =>
					{
						callbackThreadId = Environment.CurrentManagedThreadId;
						backend.RaisePlaying();
						backend.RaisePaused();
						backend.RaiseStopped();
						backend.RaiseBuffering();
						backend.RaiseLengthChanged();
						backend.RaiseTimeChanged(3000);
						done.Set();
					});
					worker.Start();
					Assert.True(done.Wait(TimeSpan.FromSeconds(5)));

					// Pump message loop briefly so posted UI delegates execute on the STA thread.
					Application.DoEvents();
					Assert.NotEqual(-1, callbackThreadId);
					Assert.DoesNotContain(callbackThreadId, backend.IsPlayingCallerThreads);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void StopPlayback_DoesNotQueryBackendFromUiThreadWhileStopIsInFlight()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_stop_guard_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var enteredStop = new ManualResetEventSlim(false);
					using var releaseStop = new ManualResetEventSlim(false);
					using var backend = new FakePlaybackBackend
					{
						HasMedia = true,
						IsPlaying = true,
						OnStop = () =>
						{
							enteredStop.Set();
							releaseStop.Wait(TimeSpan.FromSeconds(5));
						}
					};
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = true;
					form.SetPlaylistForTests(new[] { MakeClip("a.mp4") });
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());

					var stopTask = form.StopPlaybackForTestsAsync();
					var waitDl = DateTime.UtcNow.AddSeconds(5);
					while (!enteredStop.IsSet && DateTime.UtcNow < waitDl)
					{
						Application.DoEvents();
						Thread.Sleep(5);
					}
					Assert.True(enteredStop.IsSet, "Stop() did not start on worker thread.");

					backend.TrackQueries = true;
					try
					{
						form.UpdatePlayerState(PlayerState.Playing);
						form.SyncChaptersMenuVisibility();
						backend.RaisePlaying();
						backend.RaiseLengthChanged();
						backend.RaiseTimeChanged(1500);
						backend.RaiseStopped();
						Application.DoEvents();
						Thread.Sleep(220); // allow >2 ticks of the 100 ms UI timer if still running
						Application.DoEvents();
						Assert.Equal(0, backend.TrackedQueryCount);
					}
					finally
					{
						backend.TrackQueries = false;
						releaseStop.Set();
					}

					StaTestHelper.WaitPumping(stopTask);
					Assert.False(backend.HasMedia);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void DragSeek_RespectsPlaybackSemaphore_AndProgrammaticSeekBarChangeSeeksWithTimeAccessibleValue()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_seek_sem_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 100_000, HasMedia = true };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					// Hold semaphore: drag seek MUST NOT write Position.
					form.PlaybackSemaphoreForTests.Wait();
					try
					{
						form.SetSeekBarDraggingForTests(true);
						form.SeekBarForTests.Value = 5000;
						bool applied = form.ApplySeekFromTrackBarForTests(force: true);
						Assert.False(applied);
						Assert.Empty(backend.PositionWrites);
					}
					finally
					{
						form.PlaybackSemaphoreForTests.Release();
					}

					// Once released, drag seek acquires semaphore and writes Position.
					Assert.True(form.ApplySeekFromTrackBarForTests(force: true));
					Assert.Single(backend.PositionWrites);
					Assert.Equal(0.5f, backend.PositionWrites[0], precision: 3);
					form.SetSeekBarDraggingForTests(false);

					// Programmatic / UIA seek slider value change triggers seek and exposes formatted time value.
					backend.PositionWrites.Clear();
					form.SeekBarForTests.Value = 2500;
					var seekDeadline = Environment.TickCount64 + 3000;
					while (Environment.TickCount64 < seekDeadline && backend.PositionWrites.Count == 0)
					{
						Application.DoEvents();
						Thread.Sleep(5);
					}
					Assert.Single(backend.PositionWrites);
					Assert.Equal(0.25f, backend.PositionWrites[0], precision: 3);
					Assert.Equal(AccessibleRole.Slider, form.SeekBarForTests.AccessibilityObject.Role);
					Assert.Equal("00:25 / 01:40", form.SeekBarForTests.AccessibilityObject.Description);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void ProcessPlaylistEntries_QueuesSecondBatchWhileFirstScanIsRunning()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_queue_add_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var clip1 = Path.Combine(tempDir, "first.mp4");
					var clip2 = Path.Combine(tempDir, "second.mp4");
					File.WriteAllBytes(clip1, new byte[16]);
					File.WriteAllBytes(clip2, new byte[16]);

					var firstProbeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
					var releaseFirstProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
					int probeCalls = 0;

					using var scanner = new MediaScanner(null, async (path, ct) =>
					{
						int call = Interlocked.Increment(ref probeCalls);
						if (call == 1)
						{
							firstProbeEntered.TrySetResult();
							await releaseFirstProbe.Task.WaitAsync(ct);
						}
						return new MediaProbeResult { DurationMs = 5000, VideoCodec = "h264" };
					});

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					_ = form.Handle;
					form.AttachScannerForTests(scanner);

					// Start first scan, wait until probe is in-flight, then add second file immediately.
					StaTestHelper.WaitPumping(form.ProcessPlaylistEntriesForTestsAsync(new[] { new PlaylistEntry { FilePath = clip1 } }, replace: false));
					StaTestHelper.WaitPumping(firstProbeEntered.Task, TimeSpan.FromSeconds(5));

					StaTestHelper.WaitPumping(form.ProcessPlaylistEntriesForTestsAsync(new[] { new PlaylistEntry { FilePath = clip2 } }, replace: false));

					// Release first scan and pump STA loop until second queued batch finishes.
					releaseFirstProbe.TrySetResult();
					var deadline = Environment.TickCount64 + 8000;
					while (Environment.TickCount64 < deadline && form.GetPlaylistSnapshotForTests().Count < 2)
					{
						Application.DoEvents();
						Thread.Sleep(15);
					}

					var snapshot = form.GetPlaylistSnapshotForTests();
					Assert.Equal(2, snapshot.Count);
					Assert.Contains(snapshot, f => f.FilePath.Equals(clip1, StringComparison.OrdinalIgnoreCase));
					Assert.Contains(snapshot, f => f.FilePath.Equals(clip2, StringComparison.OrdinalIgnoreCase));
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public async Task FolderEnumeration_CancelsViaBackgroundWorkCoordinator()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_cancel_enum_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				for (int i = 0; i < 40; i++)
				{
					var sub = Path.Combine(tempDir, $"dir_{i:D2}");
					Directory.CreateDirectory(sub);
					await File.WriteAllBytesAsync(Path.Combine(sub, $"v_{i:D2}.mp4"), new byte[8]);
				}

				using var coordinator = new BackgroundWorkCoordinator();
				var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
				coordinator.WorkCompleted += (_, err) => completed.TrySetResult(err);

				coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (progress, ct) =>
				{
					await MainForm.CollectVideoFilesRecursiveAsync(tempDir, ct, count =>
					{
						if (count >= 1)
						{
							started.TrySetResult();
							coordinator.CancelAll();
						}
					});
				});

				await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
				var err = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
				Assert.IsAssignableFrom<OperationCanceledException>(err);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task Databases_RecoverFromPostOpenCode11PageCorruption_AndNetworkCacheUsesTruncateJournal()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_code11_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				// 1. Network cache uses TRUNCATE journal mode (App1-E8).
				var netDbPath = Path.Combine(tempDir, "net_cache.db");
				using (var netDb = PersistentDiskDatabase.CreateIsolatedForTests(netDbPath, tempDir, isNetwork: true))
				{
					var mode = await netDb.GetJournalModeAsync();
					Assert.Equal("truncate", mode, ignoreCase: true);
				}

				// 2. Valid header + damaged B-tree pages (SQLITE_CORRUPT code 11) after open on PlaylistDatabase.
				var plPath = Path.Combine(tempDir, "playlist.db");
				using (var seed = new PlaylistDatabase(plPath))
				{
					for (int i = 0; i < 60; i++)
					{
						await seed.UpsertFileAsync(new VideoFileInfo
						{
							FilePath = $@"C:\Videos\clip_{i:D3}.mp4",
							Filename = $"clip_{i:D3}.mp4",
							Directory = @"C:\Videos",
							Metadata = new Dictionary<string, string> { ["pad"] = new string('X', 300) }
						});
					}
				}
				// Checkpoint WAL into main DB file, then corrupt data pages after page 1 (keeps SQLite header + schema page intact -> open succeeds, read throws code 11).
				using (var chk = new SqliteConnection($"Data Source={plPath};Pooling=False"))
				{
					chk.Open();
					using var c = new SqliteCommand("PRAGMA wal_checkpoint(TRUNCATE);", chk);
					c.ExecuteNonQuery();
				}
				using (var fs = new FileStream(plPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
				{
					Assert.True(fs.Length >= 12288, $"Expected multi-page DB, got {fs.Length} bytes.");
					var bytes = new byte[fs.Length];
					fs.ReadExactly(bytes);
					// Preserve sqlite_master pages (page 1 plus any interior B-tree child leaf pages when
					// the multi-line DDL spans 2 pages) so the DB opens and hits post-open SQLITE_CORRUPT.
					var schemaPages = new HashSet<int> { 1 };
					const int pageSize = 4096;
					if (bytes[100] == 0x05)
					{
						int nCells = (bytes[103] << 8) | bytes[104];
						int rightChild = (bytes[108] << 24) | (bytes[109] << 16) | (bytes[110] << 8) | bytes[111];
						schemaPages.Add(rightChild);
						for (int i = 0; i < nCells; i++)
						{
							int off = (bytes[112 + 2 * i] << 8) | bytes[113 + 2 * i];
							int leftChild = (bytes[off] << 24) | (bytes[off + 1] << 16) | (bytes[off + 2] << 8) | bytes[off + 3];
							schemaPages.Add(leftChild);
						}
					}
					var garbage = new byte[pageSize];
					Array.Fill(garbage, (byte)0xFF);
					int totalPages = (int)(fs.Length / pageSize);
					for (int p = 2; p <= totalPages; p++)
					{
						if (schemaPages.Contains(p)) continue;
						fs.Seek((long)(p - 1) * pageSize, SeekOrigin.Begin);
						fs.Write(garbage, 0, garbage.Length);
					}
					fs.Flush();
				}

				string? playlistNotice = null;
				using (var db = new PlaylistDatabase(plPath))
				{
					// Open succeeded because page 1 (header + schema) is intact; no quarantine yet.
					Assert.Empty(Directory.GetFiles(tempDir, "playlist.db*.corrupt.*"));
					db.DatabaseQuarantined += msg => playlistNotice = msg;

					// Post-open read hits damaged B-tree pages -> SQLITE_CORRUPT (11) -> quarantine + rebuild + retry.
					var files = await db.GetAllFilesAsync();
					Assert.Empty(files);
					Assert.NotNull(playlistNotice);
					Assert.NotEmpty(Directory.GetFiles(tempDir, "playlist.db*.corrupt.*"));

					// Fresh DB accepts new writes.
					Assert.True(await db.UpsertFileAsync(new VideoFileInfo
					{
						FilePath = @"C:\Videos\fresh.mp4",
						Filename = "fresh.mp4",
						Directory = @"C:\Videos"
					}));
					Assert.Single(await db.GetAllFilesAsync());
				}

				// 3. Valid header + damaged B-tree pages (SQLITE_CORRUPT code 11) after open on PersistentDiskDatabase.
				var diskDbPath = Path.Combine(tempDir, "disk_cache.db");
				using (var seedDisk = PersistentDiskDatabase.CreateIsolatedForTests(diskDbPath, tempDir))
				{
					for (int i = 0; i < 80; i++)
					{
						await seedDisk.UpsertFileAsync(new VideoFileInfo
						{
							FilePath = Path.Combine(tempDir, $"v_{i:D3}.mp4"),
							Filename = $"v_{i:D3}.mp4",
							Extension = ".mp4",
							Directory = tempDir,
							FileSize = 1024 + i,
							DurationMs = 10_000,
							Metadata = new Dictionary<string, string> { ["pad"] = new string('Y', 300) }
						});
					}
				}
				using (var chk = new SqliteConnection($"Data Source={diskDbPath};Pooling=False"))
				{
					chk.Open();
					using var c = new SqliteCommand("PRAGMA wal_checkpoint(TRUNCATE);", chk);
					c.ExecuteNonQuery();
				}
				using (var fs = new FileStream(diskDbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
				{
					Assert.True(fs.Length >= 12288, $"Expected multi-page disk cache DB, got {fs.Length} bytes.");
					fs.Seek(4096, SeekOrigin.Begin);
					var garbage = new byte[fs.Length - 4096];
					Array.Fill(garbage, (byte)0xFF);
					fs.Write(garbage, 0, garbage.Length);
					fs.Flush();
				}

				string? diskNotice = null;
				using (var diskDb = PersistentDiskDatabase.CreateIsolatedForTests(diskDbPath, tempDir))
				{
					Assert.Empty(Directory.GetFiles(tempDir, "disk_cache.db*.corrupt.*"));
					diskDb.DatabaseQuarantined += msg => diskNotice = msg;

					var loaded = await diskDb.GetCachedFileForFaceScanAsync(Path.Combine(tempDir, "v_040.mp4"), null);
					Assert.Null(loaded);
					Assert.NotNull(diskNotice);
					Assert.NotEmpty(Directory.GetFiles(tempDir, "disk_cache.db*.corrupt.*"));
				}
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task ThumbnailCache_ConcurrentRequestsForSamePath_DeduplicateAndAvoidPartialFileCollision()
		{
			// D-6b: 16 concurrent callers requesting the exact same video thumbnail must not race on a shared .partial.png.
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_thumb_d6b_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var videoPath = Path.Combine(tempDir, "sample.mp4");
				File.WriteAllBytes(videoPath, new byte[256]);
				var info = new VideoFileInfo
				{
					FilePath = videoPath,
					Filename = "sample.mp4",
					DurationMs = 10_000,
					LastModified = File.GetLastWriteTimeUtc(videoPath)
				};

				int ffmpegCalls = 0;
				using var cache = new ThumbnailCache(Path.Combine(tempDir, "thumbs"), async (args, ct) =>
				{
					System.Threading.Interlocked.Increment(ref ffmpegCalls);
					var outPath = args.Last();
					await Task.Delay(60, ct);
					File.WriteAllBytes(outPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 });
				});

				var tasks = Enumerable.Range(0, 16)
					.Select(_ => cache.GetThumbnailPathAsync(info, CancellationToken.None))
					.ToArray();
				var paths = await Task.WhenAll(tasks);

				Assert.Equal(1, ffmpegCalls);
				Assert.All(paths, p => Assert.False(string.IsNullOrWhiteSpace(p)));
				Assert.Single(paths.Distinct(StringComparer.OrdinalIgnoreCase));
				Assert.Empty(Directory.GetFiles(cache.CacheDirectory, "*.partial.png"));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void PlaylistDatabase_OpenTimeCorruption_ExposesStartupQuarantineNotice()
		{
			// D-17: When playlist.db is corrupt at open time (before callers can subscribe to DatabaseQuarantined),
			// StartupQuarantineNotice must preserve the message so MainForm displays it after "Ready".
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_quar_d17_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var dbPath = Path.Combine(tempDir, "playlist.db");
				File.WriteAllText(dbPath, "corrupt header bytes!");
				using var db = new PlaylistDatabase(dbPath);
				Assert.False(string.IsNullOrWhiteSpace(db.StartupQuarantineNotice));
				Assert.Contains("corrupted", db.StartupQuarantineNotice, StringComparison.OrdinalIgnoreCase);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void ScanDirectoryAndAddPaths_QueueBehindActiveMediaScanWithoutCancellingFirst()
		{
			// D-18 & App1-A5: Adding a folder (via ScanDirectoryAsync or drag-drop AddPathsAsync) while a MediaScan
			// is active must queue through BackgroundWorkCoordinator rather than cancelling the running scan.
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_scan_d18_{Guid.NewGuid():N}");
				var folderA = Path.Combine(tempDir, "FolderA");
				Directory.CreateDirectory(folderA);
				File.WriteAllBytes(Path.Combine(folderA, "clip.mp4"), new byte[128]);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.SetScannerForTests(new MediaScanner());

					int jobsStarted = 0;
					form.BackgroundWorkForTests.WorkStarted += _ => System.Threading.Interlocked.Increment(ref jobsStarted);

					var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
					var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
					bool firstWasCancelled = false;

					form.BackgroundWorkForTests.Enqueue(BackgroundWorkKind.MediaScan, async (_, ct) =>
					{
						firstStarted.TrySetResult();
						try
						{
							await releaseFirst.Task.WaitAsync(ct);
						}
						catch (OperationCanceledException)
						{
							firstWasCancelled = true;
							throw;
						}
					}, cancelSameKindQueued: false);

					StaTestHelper.WaitPumping(firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

					// Trigger drag-drop / Explorer folder addition while first MediaScan is running.
					StaTestHelper.WaitPumping(form.AddPathsAsync(new[] { folderA }));
					StaTestHelper.WaitPumping(Task.Delay(60));
					Assert.False(firstWasCancelled, "D-18 regression: folder add cancelled an in-flight MediaScan!");

					releaseFirst.TrySetResult();
					StaTestHelper.WaitPumping(form.BackgroundWorkForTests.WaitForKindIdleAsync(BackgroundWorkKind.MediaScan, TimeSpan.FromSeconds(5)));
					Assert.False(firstWasCancelled);
					Assert.True(System.Threading.Volatile.Read(ref jobsStarted) >= 2,
						$"App1-A5 regression: expected AddPathsAsync folder walk to run through BackgroundWorkCoordinator (jobsStarted={jobsStarted}).");
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void SeekBar_KeyboardScrollEvent_SeeksPlaybackBackendAndUpdatesAccessibleDescription()
		{
			// App1-A2: Keyboard navigation (PageUp/PageDown/Home/End) raises Scroll without dragging;
			// verify SeekBar_Scroll seeks the backend and updates AccessibleDescription with formatted time.
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_scroll_a2_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 120_000, HasMedia = true, IsPlaying = true };
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);

					form.SeekBarForTests.Value = Constants.SeekBarMaxValue / 2;
					form.InvokeSeekBarScrollForTests();
					StaTestHelper.WaitPumping(Task.Delay(60));

					Assert.InRange(backend.Position, 0.49f, 0.51f);
					Assert.Contains("01:00", form.SeekBarForTests.AccessibleDescription ?? string.Empty, StringComparison.Ordinal);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}
	}
}
