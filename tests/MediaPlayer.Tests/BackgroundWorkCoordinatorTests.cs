using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class BackgroundWorkCoordinatorTests
	{
		[Fact]
		public async Task Enqueue_RunsJobsInFifoOrder()
		{
			using var coordinator = new BackgroundWorkCoordinator();
			var order = new ConcurrentQueue<int>();
			var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var secondCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			Guid secondId = Guid.Empty;
			coordinator.WorkCompleted += (handle, _) =>
			{
				if (handle.Id == secondId) secondCompleted.TrySetResult(true);
			};

			coordinator.Enqueue(BackgroundWorkKind.CacheCleanup, async (_, ct) =>
			{
				order.Enqueue(1);
				firstStarted.TrySetResult(true);
				await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
			});

			await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

			var second = coordinator.Enqueue(BackgroundWorkKind.MediaScan, (_, _) =>
			{
				order.Enqueue(2);
				return Task.CompletedTask;
			});
			secondId = second.Id;

			releaseFirst.TrySetResult(true);
			await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			Assert.Equal(new[] { 1, 2 }, order.ToArray());
		}

		[Fact]
		public async Task Enqueue_NeverOverlapsConcurrentJobs()
		{
			using var coordinator = new BackgroundWorkCoordinator();
			var events = new ConcurrentQueue<string>();
			var active = 0;
			var maxActive = 0;
			var completedCount = 0;
			var allDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			coordinator.WorkCompleted += (_, _) =>
			{
				if (Interlocked.Increment(ref completedCount) == 3) allDone.TrySetResult(true);
			};

			coordinator.Enqueue(BackgroundWorkKind.CacheCleanup, async (_, ct) =>
			{
				var cur = Interlocked.Increment(ref active);
				maxActive = Math.Max(maxActive, cur);
				events.Enqueue("enter:1");
				firstEntered.TrySetResult(true);
				await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
				events.Enqueue("exit:1");
				Interlocked.Decrement(ref active);
			});

			await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

			for (int i = 2; i <= 3; i++)
			{
				int jobNum = i;
				coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, _) =>
				{
					var cur = Interlocked.Increment(ref active);
					maxActive = Math.Max(maxActive, cur);
					events.Enqueue($"enter:{jobNum}");
					await Task.Yield();
					events.Enqueue($"exit:{jobNum}");
					Interlocked.Decrement(ref active);
				}, cancelSameKindQueued: false);
			}

			releaseFirst.TrySetResult(true);
			await allDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

			Assert.Equal(1, maxActive);
			Assert.Equal(new[] { "enter:1", "exit:1", "enter:2", "exit:2", "enter:3", "exit:3" }, events.ToArray());
		}

		[Fact]
		public async Task CancelActive_AllowsNextJobToRun()
		{
			using var coordinator = new BackgroundWorkCoordinator();
			var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var secondCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var secondRan = 0;

			var firstHandle = coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, ct) =>
			{
				firstStarted.TrySetResult(true);
				try
				{
					await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					// expected
				}
			});

			await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			coordinator.Cancel(firstHandle.Id);

			Guid secondId = Guid.Empty;
			coordinator.WorkCompleted += (handle, _) =>
			{
				if (handle.Id == secondId) secondCompleted.TrySetResult(true);
			};

			var second = coordinator.Enqueue(BackgroundWorkKind.ThumbnailGeneration, (_, _) =>
			{
				Interlocked.Increment(ref secondRan);
				return Task.CompletedTask;
			});
			secondId = second.Id;

			await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			Assert.Equal(1, Volatile.Read(ref secondRan));
		}

		[Fact]
		public async Task CancelByKind_RemovesQueuedSameKindJob()
		{
			using var coordinator = new BackgroundWorkCoordinator();
			var ran = 0;
			var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var firstCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var queuedCompleted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

			Guid firstId = Guid.Empty;
			Guid queuedId = Guid.Empty;
			coordinator.WorkStarted += handle =>
			{
				if (handle.Id == firstId) firstStarted.TrySetResult(true);
			};
			coordinator.WorkCompleted += (handle, error) =>
			{
				if (handle.Id == firstId) firstCompleted.TrySetResult(true);
				if (handle.Id == queuedId) queuedCompleted.TrySetResult(error);
			};

			var first = coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, ct) =>
			{
				firstStarted.TrySetResult(true);
				await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
				ct.ThrowIfCancellationRequested();
			});
			firstId = first.Id;

			await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

			var queued = coordinator.Enqueue(BackgroundWorkKind.MediaScan, (_, _) =>
			{
				Interlocked.Increment(ref ran);
				return Task.CompletedTask;
			}, cancelSameKindQueued: false);
			queuedId = queued.Id;

			coordinator.Cancel(BackgroundWorkKind.MediaScan);
			releaseFirst.TrySetResult(true);

			await firstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			var queuedErr = await queuedCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
			Assert.IsAssignableFrom<OperationCanceledException>(queuedErr);
			Assert.Equal(0, Volatile.Read(ref ran));
		}

		[Fact]
		public async Task Progress_ReportsMonotonicValues()
		{
			using var coordinator = new BackgroundWorkCoordinator();
			var seen = new List<BackgroundWorkProgress>();
			var seenLock = new object();
			var allThreeSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			coordinator.ProgressChanged += (_, progress) =>
			{
				lock (seenLock)
				{
					seen.Add(progress);
					if (seen.Count >= 3) allThreeSeen.TrySetResult(true);
				}
			};
			coordinator.WorkCompleted += (_, _) => completed.TrySetResult(true);

			coordinator.Enqueue(BackgroundWorkKind.CacheCleanup, (progress, _) =>
			{
				progress.Report(new BackgroundWorkProgress(0, 3, "start"));
				progress.Report(new BackgroundWorkProgress(2, 3, "mid"));
				progress.Report(new BackgroundWorkProgress(3, 3, "done"));
				return Task.CompletedTask;
			});

			await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
			await allThreeSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

			lock (seenLock)
			{
				Assert.Equal(3, seen.Count);
				Assert.True(seen[0].Current <= seen[1].Current);
				Assert.True(seen[1].Current <= seen[2].Current);
				Assert.All(seen, p => Assert.True(p.Current <= p.Total));
			}
		}
	}
}
