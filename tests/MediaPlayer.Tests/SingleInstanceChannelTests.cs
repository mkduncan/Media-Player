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
			var firstReceived = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
			var secondReceived = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var channel = SingleInstanceChannel.Listen(pipeName, paths =>
			{
				int n = System.Threading.Interlocked.Increment(ref callCount);
				if (n == 1)
				{
					firstReceived.TrySetResult(paths);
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

			// Assert on the test thread (outside the swallowed callback) that the 1 MB line was discarded.
			var firstPaths = await firstReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
			Assert.Empty(firstPaths);

			// Listener must still accept a following normal send cleanly even after both the 1 MB line and the callback throw.
			var sent = SingleInstanceChannel.TrySend(pipeName, new[] { @"C:\Videos\after_large.mp4" }, TimeSpan.FromSeconds(5));
			var received = await secondReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

			Assert.True(sent);
			Assert.Equal(new[] { @"C:\Videos\after_large.mp4" }, received);
		}

		[Fact]
		public async Task ReadBoundedLinesAsync_EnforcesTotalCharacterCapAcrossManyLines()
		{
			// App1-B12: 500 lines x 100 chars = 50,000 chars, capped at maxTotalCharacters = 10,000.
			var payload = string.Join("\n", System.Linq.Enumerable.Range(0, 500).Select(i => $"C:\\Videos\\{i:D4}_" + new string('x', 85)));
			using var reader = new StringReader(payload);
			var lines = await SingleInstanceChannel.ReadBoundedLinesAsync(
				reader,
				maxLines: 10_000,
				maxLineLength: 32_767,
				maxTotalCharacters: 10_000,
				System.Threading.CancellationToken.None);

			int totalChars = 0;
			foreach (var l in lines) totalChars += l.Length;
			Assert.True(lines.Count > 0 && lines.Count < 500, $"Expected early truncation under 10k char cap, got {lines.Count} lines.");
			Assert.True(totalChars <= 10_000, $"Retained chars {totalChars} exceeded 10,000 cap.");
		}

		[Fact]
		public async Task Listener_TimesOutStalledClientAndAcceptsSubsequentSend()
		{
			// App1-B12: A client that connects and never closes/sends must time out so subsequent launches aren't blocked forever.
			var pipeName = $"MediaPlayerTests_{Guid.NewGuid():N}";
			var received = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
			using var channel = SingleInstanceChannel.ListenForTests(
				pipeName,
				paths => received.TrySetResult(paths),
				readTimeout: TimeSpan.FromMilliseconds(250));

			using var stalledClient = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.Out, System.IO.Pipes.PipeOptions.CurrentUserOnly);
			await stalledClient.ConnectAsync(5000);
			// Hold stalledClient open past the 250ms read timeout without writing EOF.
			await Task.Delay(500);

			var sent = SingleInstanceChannel.TrySend(pipeName, new[] { @"C:\Videos\after_timeout.mp4" }, TimeSpan.FromSeconds(5));
			var paths = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));

			Assert.True(sent);
			Assert.Equal(new[] { @"C:\Videos\after_timeout.mp4" }, paths);
		}
	}
}
