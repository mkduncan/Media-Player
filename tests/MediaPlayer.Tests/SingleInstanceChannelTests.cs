using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class SingleInstanceChannelTests
	{
		[Fact]
		public async Task TrySend_DeliversAbsolutePathsToTheListener()
		{
			var pipeName = $"MediaPlayerTests_{Guid.NewGuid():N}";
			var received = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var channel = SingleInstanceChannel.Listen(pipeName, paths => received.TrySetResult(paths));

			var sent = SingleInstanceChannel.TrySend(pipeName, new[] { "clip.mp4", @"C:\Videos\b.mkv" }, TimeSpan.FromSeconds(5));
			var paths = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));

			Assert.True(sent);
			Assert.Equal(new[] { Path.GetFullPath("clip.mp4"), @"C:\Videos\b.mkv" }, paths);
		}

		[Fact]
		public async Task TrySend_WithNoArguments_StillReachesTheListener()
		{
			var pipeName = $"MediaPlayerTests_{Guid.NewGuid():N}";
			var received = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var channel = SingleInstanceChannel.Listen(pipeName, paths => received.TrySetResult(paths));

			Assert.True(SingleInstanceChannel.TrySend(pipeName, Array.Empty<string>(), TimeSpan.FromSeconds(5)));
			Assert.Empty(await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
		}

		[Fact]
		public void TrySend_WithoutListener_ReturnsFalse()
		{
			Assert.False(SingleInstanceChannel.TrySend($"MediaPlayerTests_{Guid.NewGuid():N}", new[] { "a.mp4" }, TimeSpan.FromMilliseconds(200)));
		}

		[Fact]
		public async Task Listener_DiscardsOneMegabyteLineAndStillAcceptsSubsequentSendAndSurvivesCallbackException()
		{
			var pipeName = $"MediaPlayerTests_{Guid.NewGuid():N}";
			int callCount = 0;
			var secondReceived = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var channel = SingleInstanceChannel.Listen(pipeName, paths =>
			{
				int n = System.Threading.Interlocked.Increment(ref callCount);
				if (n == 1)
				{
					Assert.Empty(paths);
					throw new InvalidOperationException("Simulated callback failure");
				}
				secondReceived.TrySetResult(paths);
			});

			// Send a 1 MB single line directly over the pipe without newlines until the end.
			using (var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.Out, System.IO.Pipes.PipeOptions.CurrentUserOnly))
			{
				await client.ConnectAsync(5000);
				var oversized = new byte[1024 * 1024];
				Array.Fill(oversized, (byte)'A');
				oversized[^1] = (byte)'\n';
				await client.WriteAsync(oversized);
				await client.FlushAsync();
			}

			// Listener must still accept a following normal send cleanly even after both the 1 MB line and the callback throw.
			var sent = SingleInstanceChannel.TrySend(pipeName, new[] { @"C:\Videos\after_large.mp4" }, TimeSpan.FromSeconds(5));
			var received = await secondReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

			Assert.True(sent);
			Assert.Equal(new[] { @"C:\Videos\after_large.mp4" }, received);
		}
	}
}
