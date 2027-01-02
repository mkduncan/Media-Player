using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>
	/// The first jump while paused in a video that was just opened. On a very busy computer FFmpeg can run out of time
	/// while it reads the pictures that VLC's own is compared with. Then the right one comes a moment later.
	/// </summary>
	[Collection("DiskDatabase")]
	[Trait("Category", "Pictures")]
	public sealed class FirstJump122Tests(ITestOutputHelper output) : PausedVideoTests
	{
		private const int FramesPerSecond = 5;

		// VLC lands on the wanted picture by itself when each is a key frame, as in the first file, but not in the second.
		[Theory]
		[InlineData("first.mkv", 1, 6_000)]
		[InlineData("first.mp4", FramesPerSecond, 6_400)]
		public void TheFirstJump_EndsAtTheRightPicture(string name, int gop, long targetMs)
		{
			// A job of its own asks for hundreds of rounds on a busy computer.
			int rounds = int.Parse(Environment.GetEnvironmentVariable("MEDIAPLAYER_FIRST_JUMP_ROUNDS") ?? "2", CultureInfo.InvariantCulture);
			int minutes = int.Parse(Environment.GetEnvironmentVariable("MEDIAPLAYER_FIRST_JUMP_MINUTES") ?? "4", CultureInfo.InvariantCulture);
			Jump(name, gop, targetMs, rounds, minutes);
		}

		[Fact]
		public void WhenFfmpegRunsOutOfTime_ItIsAskedAgain()
		{
			var limits = MainForm.ReferenceLimits;
			MainForm.ReferenceLimits = new[] { TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(60) };
			try
			{
				Jump("slow.mp4", FramesPerSecond, 6_400, rounds: 1, minutes: 4);
			}
			finally
			{
				MainForm.ReferenceLimits = limits;
			}
		}

		private void Jump(string name, int gop, long targetMs, int rounds, int minutes)
		{
			var clip = Path.Combine(_dir, name);
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath()!;
			PlaybackTools170Tests.GenerateFrameIndexedClip(ffmpeg, clip, 160, 120, FramesPerSecond, 50, gop);
			var references = PlaybackTools170Tests.ExtractReferenceFrameLuma(ffmpeg, clip, Path.Combine(_dir, "refs"), 160, 120);
			int targetFrame = (int)(targetMs * FramesPerSecond / 1000);
			var times = new List<long>();
			var wrong = new List<string>();
			var all = Stopwatch.StartNew();
			for (int round = 1; round <= rounds && all.Elapsed.TotalMinutes < minutes; round++)
			{
				WithPausedVideo(clip, (form, _) =>
				{
					Pump(200);
					var clock = Stopwatch.StartNew();
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(targetMs, null, form.ActiveMediaGenerationForTests), TimeSpan.FromMinutes(2));
					times.Add(clock.ElapsedMilliseconds);
					bool isFound = form.IsPausedPictureAlignedForTests;
					int frame = ShownFrameOf(form, references);
					if (!isFound || frame != targetFrame) wrong.Add($"round {round}: picture {frame} instead of {targetFrame} after {times[^1]} ms, found={isFound}");
				});
			}
			var sorted = times.Order().ToList();
			output.WriteLine($"FIRST_JUMPS file={name} rounds={times.Count} wrong={wrong.Count} median_ms={sorted[sorted.Count / 2]} p95_ms={sorted[sorted.Count * 95 / 100]} over_5s={times.Count(ms => ms > 5_000)} over_10s={times.Count(ms => ms > 10_000)} slowest_ms={sorted[^1]}");
			foreach (var line in wrong) output.WriteLine($"FIRST_JUMP_WRONG {line}");
			Assert.Empty(wrong);
		}

		private static int ShownFrameOf(MainForm form, IReadOnlyList<byte[]> references)
		{
			form.SnapshotDirectoryForTests = Path.GetTempPath();
			var still = StaTestHelper.WaitPumping(form.SaveStillFrameForTestsAsync(), TimeSpan.FromMinutes(2));
			if (still == null) return -1;
			try
			{
				return PlaybackTools170Tests.FindBestMatchingFrame(PlaybackTools170Tests.ReadPngLuma(still, 160, 120), references).Index;
			}
			finally
			{
				File.Delete(still);
			}
		}
	}
}
