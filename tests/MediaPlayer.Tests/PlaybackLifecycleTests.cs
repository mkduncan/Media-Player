using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaybackLifecycleTests
	{
		[Fact]
		public async Task Dispose_CancelsQueuedWorkAndRaisesCompletion()
		{
			var coordinator = new BackgroundWorkCoordinator();
			var completed = new ConcurrentBag<Guid>();
			var activeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseActive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var queuedCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			Guid queuedId = Guid.Empty;
			coordinator.WorkCompleted += (handle, _) =>
			{
				completed.Add(handle.Id);
				if (handle.Id == queuedId) queuedCompleted.TrySetResult(true);
			};

			coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, ct) =>
			{
				activeStarted.TrySetResult(true);
				await releaseActive.Task.WaitAsync(ct).ConfigureAwait(false);
				ct.ThrowIfCancellationRequested();
			});

			await activeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			var queued = coordinator.Enqueue(BackgroundWorkKind.CacheCleanup, (_, _) => Task.CompletedTask);
			queuedId = queued.Id;

			coordinator.Dispose();
			releaseActive.TrySetResult(true);

			await queuedCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			Assert.Contains(queued.Id, completed);
		}
	}
}
