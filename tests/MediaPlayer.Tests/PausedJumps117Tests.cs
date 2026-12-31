using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>What comes with the picture after a jump while paused, in the real LibVLC: the subtitle, the colours, and how playback goes on.</summary>
	[Collection("DiskDatabase")]
	public sealed class PausedJumps117Tests : PausedVideoTests
	{
		private const int FramesPerSecond = 30;
		// The number of the frame in bars above, and black below, where the subtitles are.
		private const string Picture = "geq=lum='if(gt(Y,H*0.6),16,if(gt(mod(floor(N/pow(2,floor(X/32))),2),0),235,16))':cb=128:cr=128";

		[Fact]
		public void Jump_ShowsTheTextSubtitleOfThatMoment()
		{
			var srt = Path.Combine(_dir, "texts.srt");
			// From x.2 to x.8 of every even second, each one longer than the one before.
			File.WriteAllText(srt, string.Concat(Enumerable.Range(0, 5).Select(i => $"{i + 1}\n00:00:0{2 * i},200 --> 00:00:0{2 * i},800\n{new string('W', 2 * i + 2)}\n\n")));
			WithPausedVideo(MakeClip("-i", srt, "-c:s", "srt"), (form, backend) =>
			{
				Assert.True(backend.SubtitleTrackId >= 0);
				var widths = new Dictionary<long, int>();
				// Twice, because the first jump after playback is the easy one.
				for (int round = 0; round < 2; round++)
				{
					foreach (long target in new long[] { 4_500, 2_500, 6_300, 5_500, 8_400, 400, 7_100 })
					{
						StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(target, null, form.ActiveMediaGenerationForTests));
						Assert.True(form.IsPausedPictureAlignedForTests);
						int width = -1;
						bool wanted = target / 1000 % 2 == 0;
						Assert.True(WaitUntil(() => ((width = SubtitleWidth(backend)) > 0) == wanted, 1_500), $"{target} ms: the subtitle is {width} pixels wide");
						Assert.Equal(FrameAt(target), Frame(backend));
						if (!wanted) continue;
						Assert.Equal(width, widths.GetValueOrDefault(target, width));
						widths[target] = width;
					}
				}
				Assert.Equal(new long[] { 400, 2_500, 4_500, 6_300, 8_400 }, widths.OrderBy(pair => pair.Value).Select(pair => pair.Key));
			});
		}

		[Fact]
		public void Jump_WithAPictureSubtitle_ShowsTheExactFrame()
		{
			var sup = Path.Combine(_dir, "pictures.sup");
			File.WriteAllBytes(sup, BluRaySubtitles(Enumerable.Range(0, 5).Select(i => (2 * i + 0.2, 2 * i + 0.8))));
			WithPausedVideo(MakeClip("-i", sup, "-c:s", "copy"), (form, backend) =>
			{
				Assert.True(backend.SubtitleTrackId >= 0);
				// Some versions of FFmpeg begin such a file with 21 ms of sound, so these times give the same frame with and without them.
				foreach (long target in new long[] { 4_500, 2_500, 5_500, 6_160 })
				{
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(target, null, form.ActiveMediaGenerationForTests));
					Assert.True(form.IsPausedPictureAlignedForTests);
					Assert.Equal(FrameAt(target), Frame(backend));
				}
			});
		}

		[Fact]
		public void Play_GoesOnFromTheShownFrame()
		{
			WithPausedVideo(MakeClip(), (form, backend) =>
			{
				void CheckPlay(string after)
				{
					long shownMs = Frame(backend) * 1000L / FramesPerSecond;
					var clock = Stopwatch.StartNew();
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					// The first new picture. A slow computer may show it late, but it never belongs to a later moment than the clock allows.
					long nextMs = shownMs;
					Assert.True(WaitUntil(() => (nextMs = Frame(backend) * 1000L / FramesPerSecond) != shownMs, 3_000));
					Assert.InRange(nextMs, shownMs - 200, shownMs + clock.ElapsedMilliseconds + 200);
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(WaitUntil(() => !backend.IsPlaying, 5_000), after);
				}

				for (int i = 0; i < 10; i++) StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
				CheckPlay("ten steps");
				foreach (long target in new long[] { 5_800, 2_500 })
				{
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(target, null, form.ActiveMediaGenerationForTests));
					CheckPlay($"a jump to {target} ms");
				}
				StaTestHelper.WaitPumping(form.StepFrameBackForTestsAsync());
				CheckPlay("a step back");
			});
		}

		[Fact]
		public void Jump_InAnHdrVideo_KeepsTheColoursOfPlayback()
		{
			var clip = Path.Combine(_dir, "hdr.mkv");
			Ffmpeg("-f", "lavfi", "-i", $"color=c=black:s=320x240:r={FramesPerSecond}:d=10",
				"-vf", "geq=lum='if(gt(Y,H*0.6),100+floor(X/80)*30,if(gt(mod(floor(N/pow(2,floor(X/32))),2),0),180,16))':cb='if(gt(Y,H*0.6/2),90+floor(X/40)*20,128)':cr='if(gt(Y,H*0.6/2),180-floor(X/40)*20,128)',format=yuv420p10le",
				"-c:v", "libx265", "-x265-params", "log-level=error:keyint=60:hdr10=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400",
				"-color_primaries", "bt2020", "-color_trc", "smpte2084", "-colorspace", "bt2020nc", clip);
			WithPausedVideo(clip, (form, backend) =>
			{
				int[] Colours()
				{
					using var picture = Snapshot(backend);
					return Enumerable.Range(0, 4).Select(i => picture.GetPixel(picture.Width * (2 * i + 1) / 8, picture.Height * 4 / 5)).SelectMany(c => new int[] { c.R, c.G, c.B }).ToArray();
				}

				// WithPausedVideo pauses a picture that came from playback.
				var playback = Colours();
				Assert.True(playback.Distinct().Count() > 6, string.Join(' ', playback));
				foreach (long target in new long[] { 5_500, 2_500, 8_210 })
				{
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(target, null, form.ActiveMediaGenerationForTests));
					Assert.True(form.IsPausedPictureAlignedForTests);
					Assert.Equal(FrameAt(target), Frame(backend));
					Assert.All(Colours().Zip(playback), pair => Assert.InRange(pair.First, pair.Second - 6, pair.Second + 6));
				}
			});
		}

		[Fact]
		public void Jump_WhenVlcTakesLongToPlayForTheRepair_StaysPausedAtTheFrameWithTheSound()
		{
			var srt = Path.Combine(_dir, "texts.srt");
			File.WriteAllText(srt, "1\n00:00:00,100 --> 00:00:09,900\nWWWW\n\n");
			WithPausedVideo(MakeClip("-i", srt, "-c:s", "srt"), (form, backend) =>
			{
				var player = (LibVlcPlaybackBackend)backend;
				var vlc = player.NativePlayer!;
				backend.Volume = 30;
				int playing = 0, late = 0;
				backend.Playing += (_, _) => Interlocked.Increment(ref playing);
				backend.TimingRepairPlays += (_, _) => Interlocked.Increment(ref late);
				LibVlcPlaybackBackend.TimingRepairLimitMs = 0;
				try
				{
					int volume = 30;
					foreach (long target in new long[] { 4_500, 2_500, 6_300, 5_500 })
					{
						backend.NextFrame();
						Pump(100);
						int before = Volatile.Read(ref late);
						backend.Time = target;
						Assert.False(backend.IsPlaying);
						// Nothing is pumped here, so the repair still waits. A change of the volume counts, and is not heard yet.
						Assert.Equal(0, player.SentVolume);
						backend.Volume = ++volume;
						Assert.Equal(volume, backend.Volume);
						Assert.Equal(0, player.SentVolume);
						StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(target, null, form.ActiveMediaGenerationForTests));
						Assert.True(WaitUntil(() => vlc.State == LibVLCSharp.Shared.VLCState.Paused && player.SentVolume == volume && form.IsPausedPictureAlignedForTests, 5_000), $"{target} ms: {vlc.State}, volume {player.SentVolume}");
						Assert.True(Volatile.Read(ref late) > before);
						Pump(700);
						Assert.Equal(LibVLCSharp.Shared.VLCState.Paused, vlc.State);
						Assert.Equal(FrameAt(target), Frame(backend));
					}
					Assert.Equal(0, Volatile.Read(ref playing));

					// Playing comes first, also while the repair still waits.
					backend.NextFrame();
					Pump(100);
					backend.Time = 3_000;
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(WaitUntil(() => backend.IsPlaying && backend.Time > 3_500 && player.SentVolume == volume && Volatile.Read(ref playing) > 0, 5_000), $"{vlc.State} {backend.Time} {player.SentVolume} {playing}");
				}
				finally
				{
					LibVlcPlaybackBackend.TimingRepairLimitMs = 500;
				}
			});
		}

		[Fact]
		public void Jump_RightAfterAnother_KeepsTheVolume()
		{
			var srt = Path.Combine(_dir, "texts.srt");
			File.WriteAllText(srt, "1\n00:00:00,100 --> 00:00:09,900\nWWWW\n\n");
			WithPausedVideo(MakeClip("-i", srt, "-c:s", "srt"), (_, backend) =>
			{
				var player = (LibVlcPlaybackBackend)backend;
				backend.Volume = 30;
				// VLC reports a new volume a little later, so here it can still report the silence of the jump before.
				foreach (long target in new long[] { 4_500, 2_500, 6_300, 5_500, 8_400, 1_500 })
				{
					backend.NextFrame();
					backend.Time = target;
				}
				Assert.Equal(30, player.SentVolume);
			});
		}

		[Fact]
		public void Play_WhileARepairWaits_IsToldOnce()
		{
			var srt = Path.Combine(_dir, "texts.srt");
			File.WriteAllText(srt, "1\n00:00:00,100 --> 00:00:09,900\nWWWW\n\n");
			WithPausedVideo(MakeClip("-i", srt, "-c:s", "srt"), (_, backend) =>
			{
				int playing = 0;
				backend.Playing += (_, _) => Interlocked.Increment(ref playing);
				LibVlcPlaybackBackend.TimingRepairLimitMs = 0;
				try
				{
					var told = new List<int>();
					// The call stays close to the moment when VLC begins to play for the repair: later when it came before that
					// moment, earlier when it came after it.
					double afterMs = 1, stepMs = 0.5;
					bool? wasEarly = null;
					for (int round = 0; round < 100; round++)
					{
						backend.NextFrame();
						Pump(30);
						Volatile.Write(ref playing, 0);
						backend.Time = 1_000 + round % 8 * 1_000;
						var clock = Stopwatch.StartNew();
						while (clock.Elapsed.TotalMilliseconds < afterMs) { }
						Assert.True(backend.Play());
						bool isEarly = Volatile.Read(ref playing) == 0;
						stepMs = isEarly == wasEarly ? Math.Min(1, stepMs * 1.5) : 0.03;
						afterMs = Math.Max(0, afterMs + (isEarly ? stepMs : -stepMs));
						wasEarly = isEarly;
						WaitUntil(() => Volatile.Read(ref playing) > 0, 500);
						Pump(20);
						told.Add(Volatile.Read(ref playing));
						backend.Pause();
						Assert.True(WaitUntil(() => backend.IsPaused, 3_000));
					}
					Assert.True(told.TrueForAll(count => count == 1), $"{string.Join(' ', told)}, at the end {afterMs:F2} ms after the jump");
				}
				finally
				{
					LibVlcPlaybackBackend.TimingRepairLimitMs = 500;
				}
			});
		}

		private static int FrameAt(long timeMs) => (int)Math.Ceiling(timeMs * FramesPerSecond / 1000.0 - 0.001);

		private string MakeClip(params string[] subtitles)
		{
			var video = Path.Combine(_dir, "video.mkv");
			Ffmpeg("-f", "lavfi", "-i", $"color=c=black:s=320x240:r={FramesPerSecond}:d=10", "-vf", Picture, "-c:v", "libx264", "-bf", "3", "-g", "60", "-pix_fmt", "yuv420p", video);
			var clip = Path.Combine(_dir, "clip.mkv");
			var arguments = new List<string> { "-i", video, "-f", "lavfi", "-i", "sine=r=48000:d=10" };
			arguments.AddRange(subtitles.Take(2));
			arguments.AddRange(new[] { "-map", "0:v", "-map", "1:a", "-c:v", "copy", "-c:a", "aac" });
			if (subtitles.Length > 0) arguments.AddRange(new[] { "-map", "2:s", "-disposition:s:0", "default" }.Concat(subtitles.Skip(2)));
			arguments.Add(clip);
			Ffmpeg(arguments.ToArray());
			return clip;
		}

		private static int Frame(IPlaybackBackend backend)
		{
			using var picture = Snapshot(backend);
			return Enumerable.Range(0, 10).Sum(bit => picture.GetPixel(picture.Width * (2 * bit + 1) / 20, picture.Height / 5).G > 100 ? 1 << bit : 0);
		}

		private static int SubtitleWidth(IPlaybackBackend backend)
		{
			using var picture = Snapshot(backend);
			var bright = new List<int>();
			for (int x = 0; x < picture.Width; x++)
			{
				for (int y = picture.Height * 13 / 20; y < picture.Height; y++)
				{
					if (picture.GetPixel(x, y).G > 100) { bright.Add(x); break; }
				}
			}
			return bright.Count == 0 ? 0 : bright[^1] - bright[0] + 1;
		}

		/// <summary>White rectangles of 120 by 40 pixels in the format of Blu-ray discs (PGS), because FFmpeg cannot make such pictures from a text.</summary>
		private static byte[] BluRaySubtitles(IEnumerable<(double From, double To)> times)
		{
			var file = new List<byte>();
			void Segment(double seconds, byte type, params int[] content)
			{
				uint clock = (uint)Math.Round(seconds * 90_000);
				file.AddRange(new[] { (byte)'P', (byte)'G', (byte)(clock >> 24), (byte)(clock >> 16 & 255), (byte)(clock >> 8 & 255), (byte)(clock & 255), (byte)0, (byte)0, (byte)0, (byte)0, type, (byte)(content.Length >> 8), (byte)(content.Length & 255) });
				file.AddRange(content.Select(value => (byte)value));
			}

			int number = 0;
			void Show(double seconds, bool picture)
			{
				var header = new[] { 1, 64, 0, 240, 0x10, 0, number++, picture ? 0x80 : 0, 0, 0, picture ? 1 : 0 };
				// Object 0 in window 0, at 100, 180.
				Segment(seconds, 0x16, picture ? header.Concat(new[] { 0, 0, 0, 0, 0, 100, 0, 180 }).ToArray() : header);
				Segment(seconds, 0x17, 1, 0, 0, 100, 0, 180, 0, 120, 0, 40);
				if (picture)
				{
					Segment(seconds, 0x14, 0, 0, 1, 235, 128, 128, 255);
					// Forty rows of 120 pixels in colour 1.
					var rows = Enumerable.Repeat(new[] { 0, 0xC0, 120, 1, 0, 0 }, 40).SelectMany(row => row).ToArray();
					Segment(seconds, 0x15, new[] { 0, 0, 0, 0xC0, 0, (rows.Length + 4) >> 8, (rows.Length + 4) & 255, 0, 120, 0, 40 }.Concat(rows).ToArray());
				}
				Segment(seconds, 0x80);
			}

			// FFmpeg moves a file to start at 0, so there has to be something at 0.
			Show(0, picture: false);
			foreach (var (from, to) in times)
			{
				Show(from, picture: true);
				Show(to, picture: false);
			}
			return file.ToArray();
		}
	}
}
