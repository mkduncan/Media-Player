using System;
using System.Collections.Generic;
using System.Threading;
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
			var completed = new List<Guid>();
			var holdActive = new ManualResetEventSlim(false);
			coordinator.WorkCompleted += (handle, _) => completed.Add(handle.Id);

			coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, ct) =>
			{
				holdActive.Wait(TimeSpan.FromSeconds(2));
				ct.ThrowIfCancellationRequested();
				await Task.CompletedTask;
			});

			await Task.Delay(50);
			var queued = coordinator.Enqueue(BackgroundWorkKind.CacheCleanup, async (_, _) => await Task.CompletedTask);

			coordinator.Dispose();
			holdActive.Set();

			await Task.Delay(100);
			Assert.Contains(queued.Id, completed);
		}
	}
}
