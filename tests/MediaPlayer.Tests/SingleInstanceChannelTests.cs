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
	}
}
