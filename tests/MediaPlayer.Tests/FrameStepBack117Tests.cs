using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>Frame Step and Frame Step Back in the real LibVLC, with clips whose frames carry their number.</summary>
	[Collection("DiskDatabase")]
	[Trait("Category", "Pictures")]
	public sealed class FrameStepBack117Tests : PausedVideoTests
	{
		private readonly ITestOutputHelper _output;

		public FrameStepBack117Tests(ITestOutputHelper output) => _output = output;

		[Fact]
		public void TenStepsForwardAndTenBack_ConstantFrameRate() =>
			CheckStepsBothWays("cfr.mp4", "-c:v", "libx264", "-bf", "0", "-g", "250");

		[Fact]
		public void TenStepsForwardAndTenBack_BFrames() =>
			CheckStepsBothWays("bframes.mp4", "-c:v", "libx264", "-bf", "3", "-g", "120");

		[Fact]
		public void TenStepsForwardAndTenBack_VariableFrameRate() =>
			CheckStepsBothWays("vfr.mp4", "-vf", NumberBars + ",select='if(lt(mod(t,4),2),1,not(mod(n,5)))'", "-fps_mode", "vfr", "-c:v", "libx264", "-bf", "2", "-g", "90");

		// After 18 seconds there are more frames before the wanted one than are read at once.
		[Theory]
		[InlineData(4)]
		[InlineData(18)]
		public void JumpAndStepBack_OverAPictureThatStaysForSeconds(int seconds)
		{
			int after = 360 + 30 * seconds;
			var clip = Path.Combine(_dir, "slides.mp4");
			Ffmpeg("-f", "lavfi", "-i", "color=c=black:s=160x120:r=30000/1001:d=33", "-vf", NumberBars + $",select='not(between(n,360,{after - 1}))'",
				"-fps_mode", "vfr", "-c:v", "libx264", "-bf", "2", "-g", "90", "-pix_fmt", "yuv420p", clip);
			WithPausedVideo(clip, (form, backend) =>
			{
				Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync((after + 1) * 1001 / 30, null, form.ActiveMediaGenerationForTests)));
				Assert.Equal(after + 1, ShownFrame(backend));
				foreach (int frame in new[] { after, 359, 358 })
				{
					StaTestHelper.WaitPumping(form.StepFrameBackForTestsAsync());
					Assert.Equal(frame, ShownFrame(backend));
					Assert.InRange(form.ReportedPlaybackTimeMsForTests, frame * 1001 / 30 - 1, frame * 1001 / 30 + 1);
				}
			});
		}

		private void CheckStepsBothWays(string name, params string[] encoder)
		{
			var clip = MakeNumberedClip(name, encoder);
			var frames = FrameNumbers(clip);
			WithPausedVideo(clip, (form, backend) =>
			{
				var wrong = new List<string>();
				void Check(string what, int place)
				{
					int shown = ShownFrame(backend);
					if (shown != frames[place]) wrong.Add($"{what}: frame {shown} instead of {frames[place]}");
					int atClock = frames[PlaceAt(frames, form.ReportedPlaybackTimeMsForTests)];
					if (atClock != frames[place]) wrong.Add($"{what}: the clock ({form.ReportedPlaybackTimeMsForTests} ms) belongs to frame {atClock}, not {frames[place]}");
				}

				foreach (long start in new long[] { 5_800, 9_333 })
				{
					Assert.True(StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(start, null, form.ActiveMediaGenerationForTests)));
					int place = PlaceAt(frames, start);
					Check($"{start} ms", place);
					for (int i = 1; i <= 10; i++)
					{
						StaTestHelper.WaitPumping(form.StepFrameForTestsAsync());
						Check($"{start} ms and {i} forward", place + i);
					}
					var watch = System.Diagnostics.Stopwatch.StartNew();
					for (int i = 9; i >= 0; i--)
					{
						StaTestHelper.WaitPumping(form.StepFrameBackForTestsAsync());
						if (!WaitUntil(() => form.StatusLabelForTests.Text == UiStrings.Get("Status_SteppedFrameBack"), 1_000)) wrong.Add($"{10 - i} back: '{form.StatusLabelForTests.Text}'");
						Check($"{start} ms, 10 forward and {10 - i} back", place + i);
					}
					_output.WriteLine($"{name}: ten steps back took {watch.ElapsedMilliseconds} ms with the checks");
				}
				Assert.True(wrong.Count == 0, string.Join("\n", wrong));
			});
		}
	}
}
