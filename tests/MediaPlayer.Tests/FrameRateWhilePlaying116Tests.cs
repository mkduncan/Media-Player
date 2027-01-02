using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	[Trait("Category", "Ffmpeg")]
	public sealed class FrameRateWhilePlaying116Tests
	{
		// VLC 3 counts the references to a media object in a plain int. Its own thread changes that count at every
		// change of state, so a call that changes it too, such as libvlc_media_player_get_fps, can lose a count. VLC
		// then frees the media while it plays, and the process dies. Frame stepping pauses and reads the frame rate
		// at once, which is exactly such a moment.
		[Fact]
		public async Task Fps_ReadWhileTheStateChanges_DoesNotFreeTheMedia()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrEmpty(ffmpeg), "ffmpeg.exe must be available on PATH.");
			var dir = Path.Combine(Path.GetTempPath(), "mp_fps_race_" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(dir);
			try
			{
				var clip = Path.Combine(dir, "clip.mkv");
				await FfmpegProcessRunner.RunFfmpegAsync(
					new[]
					{
						"-y", "-hide_banner", "-loglevel", "error",
						"-f", "lavfi", "-i", "testsrc=size=160x120:rate=24000/1001:duration=60",
						"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", clip
					},
					TimeSpan.FromSeconds(60),
					CancellationToken.None);

				Core.Initialize();
				using var engine = new LibVLC("--no-audio", "--vout=dummy", "--quiet");
				using var backend = new LibVlcPlaybackBackend(engine);
				Assert.Equal(0f, backend.Fps);
				Assert.True(backend.OpenAndPlay(clip, Array.Empty<string>(), 1f, 0));
				Assert.True(SpinWait.SpinUntil(() => backend.IsPlaying && backend.Fps > 0f, 15_000));

				using var stop = new CancellationTokenSource();
				int wrong = 0;
				var readers = new Task[2];
				for (int i = 0; i < readers.Length; i++)
				{
					readers[i] = Task.Run(() =>
					{
						while (!stop.IsCancellationRequested)
						{
							if (Math.Abs(backend.Fps - 23.976f) > 0.01f) Interlocked.Increment(ref wrong);
						}
					});
				}
				for (int i = 0; i < 100; i++)
				{
					backend.Pause();
					Assert.True(SpinWait.SpinUntil(() => !backend.IsPlaying, 5_000), $"Pause {i} had no effect.");
					// LibVLCSharp's Play also takes a reference; let VLC's thread finish with this change of state first.
					Thread.Sleep(2);
					Assert.True(backend.Play());
					Assert.True(SpinWait.SpinUntil(() => backend.IsPlaying, 5_000), $"Play {i} had no effect.");
				}
				stop.Cancel();
				await Task.WhenAll(readers);

				Assert.Equal(0, wrong);
				backend.DetachAndDisposeMedia();
				Assert.Equal(0f, backend.Fps);
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
			}
		}
	}
}
