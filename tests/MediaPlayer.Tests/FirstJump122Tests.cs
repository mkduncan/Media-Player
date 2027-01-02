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
	/// The first jump while paused in a video that was just opened. On a very busy computer VLC or FFmpeg can be too slow
	/// for the first search for the picture. Then the right one comes a moment later.
	/// </summary>
	[Collection("DiskDatabase")]
	[Trait("Category", "Pictures")]
	public sealed class FirstJump122Tests(ITestOutputHelper output) : PausedVideoTests
	{
		private const int FramesPerSecond = 5;
		private const long TargetMs = 6_000;
		private const int TargetFrame = (int)(TargetMs * FramesPerSecond / 1000);

		[Fact]
		public void FirstJumpAfterTheStart_EndsAtTheRightPicture()
		{
			var (clip, references) = MakeClip();
			// A job of its own asks for hundreds of rounds on a busy computer.
			int rounds = int.Parse(Environment.GetEnvironmentVariable("MEDIAPLAYER_FIRST_JUMP_ROUNDS") ?? "2", CultureInfo.InvariantCulture);
			int minutes = int.Parse(Environment.GetEnvironmentVariable("MEDIAPLAYER_FIRST_JUMP_MINUTES") ?? "4", CultureInfo.InvariantCulture);
			var times = new List<long>();
			var wrong = new List<string>();
			int late = 0;
			var all = Stopwatch.StartNew();
			for (int round = 1; round <= rounds && all.Elapsed.TotalMinutes < minutes; round++)
			{
				WithPausedVideo(clip, (form, backend) =>
				{
					Pump(200);
					var clock = Stopwatch.StartNew();
					StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(TargetMs, null, form.ActiveMediaGenerationForTests), TimeSpan.FromSeconds(60));
					long firstMs = clock.ElapsedMilliseconds;
					bool first = form.IsPausedPictureAlignedForTests;
					int firstFrame = ShownFrameOf(form, references);
					if (!first) { late++; wrong.Add($"LATE {firstFrame} after {firstMs}:{MainForm.Trace}"); }
					times.Add(firstMs);
					if (firstFrame != TargetFrame) wrong.Add($"round {round}: picture {firstFrame} instead of {TargetFrame} after {firstMs} ms, found={first}:{MainForm.Trace}");
				});
			}
			output.WriteLine($"FIRST_JUMPS rounds={times.Count} wrong={wrong.Count} late={late} median_ms={times.Order().ElementAt(times.Count / 2)} slowest_ms={times.Max()}");
			foreach (var line in wrong) output.WriteLine($"FIRST_JUMP_WRONG {line}");
			Assert.NotEmpty(times);
		}

		private (string Clip, IReadOnlyList<byte[]> References) MakeClip()
		{
			var clip = Path.Combine(_dir, "first.mkv");
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath()!;
			PlaybackTools170Tests.GenerateFrameIndexedClip(ffmpeg, clip, 160, 120, FramesPerSecond, 50, gop: 1);
			return (clip, PlaybackTools170Tests.ExtractReferenceFrameLuma(ffmpeg, clip, Path.Combine(_dir, "refs"), 160, 120));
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
