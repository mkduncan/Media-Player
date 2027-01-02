using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LibVLCSharp.Shared;
using Xunit;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	[Trait("Category", "Pictures")]
	public sealed class FrameStepReliabilityTests
	{
		/// <summary>
		/// Wraps <see cref="FakePlaybackBackend"/> to emulate LibVLC 3.0.x quirks during frame stepping:
		/// frozen raw <see cref="Time"/> on <see cref="NextFrame"/>, optional async <see cref="IsPlaying"/> lag
		/// after <see cref="Pause"/>, and optional transient <see cref="Fps"/> returning 0.
		/// </summary>
		private sealed class QuirkyPausedClockBackend : IPlaybackBackend
		{
			private readonly FakePlaybackBackend _inner = new();
			public bool KeepPlayingAfterPause { get; set; }
			public int PauseCalls => _inner.PauseCalls;
			public int NextFrameCalls { get; private set; }
			public long RawTime { get; set; }
			public float RawFps { get; set; } = 5f;
			public long MediaLength { get; set; } = 24_000;

			public VlcMediaPlayer? NativePlayer => _inner.NativePlayer;
			public bool HasMedia => _inner.HasMedia;
			public bool IsPlaying { get => _inner.IsPlaying; set => _inner.IsPlaying = value; }
			public bool IsPaused => _inner.IsPaused;
			public bool IsActive => _inner.IsActive;
			public bool IsSeekable => true;
			public long Length => MediaLength;
			public long CurrentMediaDuration => MediaLength;
			public long Time { get => RawTime; set { RawTime = value; _inner.Time = value; } }
			public float Position
			{
				get => MediaLength > 0 ? Math.Clamp((float)RawTime / MediaLength, 0f, 1f) : 0f;
				set { RawTime = (long)(Math.Clamp(value, 0f, 1f) * MediaLength); _inner.Position = value; }
			}
			public int Volume { get => _inner.Volume; set => _inner.Volume = value; }
			public string SoundDeviceId { get => _inner.SoundDeviceId; set => _inner.SoundDeviceId = value; }
			public int AudioTrackId { get => _inner.AudioTrackId; set => _inner.AudioTrackId = value; }
			public int SubtitleTrackId { get => _inner.SubtitleTrackId; set => _inner.SubtitleTrackId = value; }
			public long AudioDelayUs { get => _inner.AudioDelayUs; set => _inner.AudioDelayUs = value; }
			public long SubtitleDelayUs { get => _inner.SubtitleDelayUs; set => _inner.SubtitleDelayUs = value; }
			public List<MediaChapterInfo> Chapters => _inner.Chapters;
			public int Chapter { get => _inner.Chapter; set => _inner.Chapter = value; }
			public int ChapterCount => _inner.ChapterCount;
			public float Fps => RawFps;
			public string? AspectRatio { get => _inner.AspectRatio; set => _inner.AspectRatio = value; }
			public string? CropGeometry { get => _inner.CropGeometry; set => _inner.CropGeometry = value; }
			public float Scale { get => _inner.Scale; set => _inner.Scale = value; }

			public event EventHandler? EndReached { add => _inner.EndReached += value; remove => _inner.EndReached -= value; }
			public event EventHandler? Playing { add => _inner.Playing += value; remove => _inner.Playing -= value; }
			public event EventHandler? Paused { add => _inner.Paused += value; remove => _inner.Paused -= value; }
			public event EventHandler? Stopped { add => _inner.Stopped += value; remove => _inner.Stopped -= value; }
			public event EventHandler? EncounteredError { add => _inner.EncounteredError += value; remove => _inner.EncounteredError -= value; }
			public event EventHandler? Buffering { add => _inner.Buffering += value; remove => _inner.Buffering -= value; }
			public event EventHandler? LengthChanged { add => _inner.LengthChanged += value; remove => _inner.LengthChanged -= value; }
			public event EventHandler<long>? TimeChanged { add => _inner.TimeChanged += value; remove => _inner.TimeChanged -= value; }
			public event EventHandler<int>? ChapterChanged { add => _inner.ChapterChanged += value; remove => _inner.ChapterChanged -= value; }

			public bool TryGetVideoSize(out uint width, out uint height) => _inner.TryGetVideoSize(out width, out height);
			public IReadOnlyList<MediaChapterInfo> GetChapters() => _inner.GetChapters();
			public IReadOnlyList<MediaTrackInfo> GetSubtitleTracks() => _inner.GetSubtitleTracks();
			public IReadOnlyList<MediaTrackInfo> GetAudioTracks() => _inner.GetAudioTracks();
			public bool Play() => _inner.Play();
			public void Pause()
			{
				_inner.Pause();
				if (KeepPlayingAfterPause) _inner.IsPlaying = true;
			}
			public void Stop() => _inner.Stop();
			public void NextFrame() => NextFrameCalls++;
			public bool AddSubtitleFile(string filePath, bool select = true) => _inner.AddSubtitleFile(filePath, select);
			public int SetRate(float rate) => _inner.SetRate(rate);
			public bool OpenAndPlay(string filePath, IEnumerable<string> mediaOptions, float rate, int volume)
			{
				_inner.IsPlaying = true;
				return _inner.OpenAndPlay(filePath, mediaOptions, rate, volume);
			}
			public void DetachAndDisposeMedia() => _inner.DetachAndDisposeMedia();
			public bool TakeSnapshot(string filePath, uint width, uint height) => _inner.TakeSnapshot(filePath, width, height);
			public System.Drawing.RotateFlipType PictureTurn => _inner.PictureTurn;
			public System.Drawing.Bitmap? CaptureFrameInMemory() => _inner.CaptureFrameInMemory();
			public bool NextChapter() => _inner.NextChapter();
			public bool PreviousChapter() => _inner.PreviousChapter();
			public void ApplyPictureAdjustments(PictureAdjustments adjustments) => _inner.ApplyPictureAdjustments(adjustments);
			public void ApplyEqualizer(EqualizerSettings settings) => _inner.ApplyEqualizer(settings);
			public IReadOnlyList<EqualizerPresetInfo> GetEqualizerPresets() => _inner.GetEqualizerPresets();
			public void Dispose() => _inner.Dispose();
		}

		[Fact]
		public void StepFrame_SmallRawClockTick_PreservesMonotonicAccumulatedTime()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_fsmono_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new QuirkyPausedClockBackend { RawTime = 11_006, RawFps = 5f };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = true;
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = Path.Combine(tempDir, "clip.mkv"), Filename = "clip.mkv", Directory = tempDir, DurationMs = 24_000, FrameRate = 5.0 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						Assert.True(backend.HasMedia);
						backend.IsPlaying = false;
						backend.RawTime = 11_006;

						for (int i = 1; i <= 5; i++)
						{
							StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
							Assert.Equal(11_006 + (i * 200), form.ReportedPlaybackTimeMsForTests);
						}

						// Emulate LibVLC 3.0.24 ticking raw Time +17 ms on a keyframe boundary during step 6.
						backend.RawTime = 11_023;
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(12_206, form.ReportedPlaybackTimeMsForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				try { Directory.Delete(tempDir, true); } catch { }
			}
		}

		[Fact]
		public void StepFrame_TransientIsPlayingLag_DoesNotWipeSteppedTarget()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_fslag_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new QuirkyPausedClockBackend { RawTime = 10_000, RawFps = 5f, KeepPlayingAfterPause = true };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = true;
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = Path.Combine(tempDir, "clip.mkv"), Filename = "clip.mkv", Directory = tempDir, DurationMs = 24_000, FrameRate = 5.0 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						Assert.True(backend.HasMedia);
						backend.RawTime = 10_000;

						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(10_200, form.ReportedPlaybackTimeMsForTests);

						// Even while IsPlaying transiently lags true, subsequent steps remain monotonic.
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(10_400, form.ReportedPlaybackTimeMsForTests);

						// Once paused is observed, a real resume clears the stepped target.
						backend.IsPlaying = false;
						Assert.Equal(10_400, form.ReportedPlaybackTimeMsForTests);
						backend.IsPlaying = true;
						Assert.Equal(10_000, form.ReportedPlaybackTimeMsForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				try { Directory.Delete(tempDir, true); } catch { }
			}
		}

		[Fact]
		public void StepFrame_ZeroBackendFps_FallsBackToCachedAndProbedFrameRate()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_fsfps_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new QuirkyPausedClockBackend { RawTime = 5_000, RawFps = 0f };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = true;
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = Path.Combine(tempDir, "clip.mkv"), Filename = "clip.mkv", Directory = tempDir, DurationMs = 24_000, FrameRate = 5.0 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						Assert.True(backend.HasMedia);
						backend.IsPlaying = false;
						backend.RawTime = 5_000;

						// Falls back to probed FrameRate = 5.0 when backend.Fps is 0.
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(5_200, form.ReportedPlaybackTimeMsForTests);

						// Once backend reports valid FPS (10 fps -> 100 ms), it caches and reuses it if Fps drops back to 0.
						backend.RawFps = 10f;
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(5_300, form.ReportedPlaybackTimeMsForTests);

						backend.RawFps = 0f;
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(5_400, form.ReportedPlaybackTimeMsForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				try { Directory.Delete(tempDir, true); } catch { }
			}
		}

		[Fact]
		public void StepFrame_ExplicitPlaySeekAndStop_ClearSteppedTarget()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_fsclr_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new QuirkyPausedClockBackend { RawTime = 10_000, RawFps = 5f };
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = true;
					form.Show();
					try
					{
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = Path.Combine(tempDir, "clip.mkv"), Filename = "clip.mkv", Directory = tempDir, DurationMs = 24_000, FrameRate = 5.0 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						Assert.True(backend.HasMedia);
						backend.IsPlaying = false;
						backend.RawTime = 10_000;

						// A relative seek starts from the shown frame, 10,400 ms, not from VLC's stale 10,000 ms.
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(10_400, form.ReportedPlaybackTimeMsForTests);
						StaTestHelper.WaitPumping(form.SeekRelativeForTestsAsync(-2));
						Assert.Equal(8_400, form.ReportedPlaybackTimeMsForTests);

						// Playback goes on from the shown frame, and then VLC's time counts again.
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(8_600, form.ReportedPlaybackTimeMsForTests);
						StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
						Assert.Equal(8_600, backend.RawTime);
						backend.RawTime = 8_400;
						Assert.Equal(8_400, form.ReportedPlaybackTimeMsForTests);

						// The next chapter after the shown frame starts at 12,000 ms.
						backend.IsPlaying = false;
						backend.Chapters.Add(new MediaChapterInfo(0, "One", 0, 12_000));
						backend.Chapters.Add(new MediaChapterInfo(1, "Two", 12_000, 12_000));
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(8_600, form.ReportedPlaybackTimeMsForTests);
						StaTestHelper.WaitPumping(form.NextChapterForTestsAsync());
						Assert.Equal(12_000, form.ReportedPlaybackTimeMsForTests);

						// Stop clears stepped target (FakePlaybackBackend.Stop keeps RawTime=12000 unchanged).
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Assert.Equal(12_200, form.ReportedPlaybackTimeMsForTests);
						StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
						Assert.Equal(12_000, form.ReportedPlaybackTimeMsForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				try { Directory.Delete(tempDir, true); } catch { }
			}
		}

		[Fact]
		public async Task LibVlcPlayback_FrameStep_50ConsecutiveRuns_AdvanceAtLeastOneSecond()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrEmpty(ffmpeg), "ffmpeg.exe must be available on PATH.");

			var dir = Path.Combine(Path.GetTempPath(), $"mp_fs50_{Guid.NewGuid():N}");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			var metaPath = Path.Combine(dir, "meta.txt");
			var clipPath = Path.Combine(dir, "uia_three_chapters.mkv");
			File.WriteAllText(
				metaPath,
				";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=8000\ntitle=Intro\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=8000\nEND=16000\ntitle=Middle\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=16000\nEND=24000\ntitle=Finale\n",
				new UTF8Encoding(false));

			try
			{
				await FfmpegProcessRunner.RunFfmpegAsync(
					new[]
					{
						"-y", "-hide_banner", "-loglevel", "error",
						"-f", "lavfi", "-i", "testsrc=size=160x120:rate=5:duration=24",
						"-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
						"-f", "ffmetadata", "-i", metaPath,
						"-map", "0:v", "-map", "1:a", "-map_metadata", "2",
						"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-g", "5", "-keyint_min", "5",
						"-c:a", "aac", "-shortest", clipPath
					},
					TimeSpan.FromSeconds(60),
					CancellationToken.None);

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clipPath, Filename = Path.GetFileName(clipPath), Directory = dir, DurationMs = 24_000, FrameRate = 5.0 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;
						Assert.True(WaitUntil(() => backend.IsPlaying && backend.Length > 0, 15_000));

						for (int iter = 1; iter <= 50; iter++)
						{
							if (!backend.IsPlaying)
							{
								StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
							}
							Assert.True(WaitUntil(() => backend.IsPlaying, 5_000), $"iter={iter}: failed to resume playback.");
							// Clear paused frame-step state and seek to 10s via the app path, then wait until raw time settles near 10s.
							backend.Time = 10_000;
							Assert.True(WaitUntil(() => backend.Time >= 9_800 && backend.Time <= 10_800, 5_000), $"iter={iter}: seek to 10s did not settle (time={backend.Time}).");
							Thread.Sleep(50);
							Application.DoEvents();

							// First step pauses while playing, matching Session 4.
							StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
							Thread.Sleep(250);
							Application.DoEvents();
							long beforeMs = form.ReportedPlaybackTimeMsForTests;
							long beforeSec = beforeMs / 1000;
							long prevMs = beforeMs;

							for (int s = 1; s <= 6; s++)
							{
								StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
								Thread.Sleep(120);
								Application.DoEvents();
								long curMs = form.ReportedPlaybackTimeMsForTests;
								Assert.True(curMs >= prevMs, $"iter={iter} step={s}: displayed playback time jumped backwards ({prevMs} -> {curMs}).");
								prevMs = curMs;
							}

							long afterMs = form.ReportedPlaybackTimeMsForTests;
							long afterSec = afterMs / 1000;
							Assert.True(
								afterSec >= beforeSec + 1,
								$"iter={iter}: expected elapsed seconds to advance by >= 1s after 6 steps at 5 fps (before={beforeMs}ms, after={afterMs}ms).");
						}
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				try { Directory.Delete(dir, true); } catch { }
			}
		}

		private static bool WaitUntil(Func<bool> pred, int timeoutMs)
		{
			var dl = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < dl)
			{
				Application.DoEvents();
				if (pred()) return true;
				Thread.Sleep(25);
			}
			return pred();
		}
	}
}
