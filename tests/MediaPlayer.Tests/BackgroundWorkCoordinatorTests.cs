using System;
using System.Collections.Generic;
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
			var order = new List<int>();
			var gate = new ManualResetEventSlim(false);

			coordinator.Enqueue(BackgroundWorkKind.CacheCleanup, async (_, ct) =>
			{
				order.Add(1);
				await Task.Delay(20, ct).ConfigureAwait(false);
			});

			coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, ct) =>
			{
				order.Add(2);
				gate.Set();
				await Task.CompletedTask.ConfigureAwait(false);
			});

			Assert.True(gate.Wait(TimeSpan.FromSeconds(5)));
			await Task.Delay(50);
			Assert.Equal(new[] { 1, 2 }, order);
		}

		[Fact]
		public async Task CancelActive_AllowsNextJobToRun()
		{
			using var coordinator = new BackgroundWorkCoordinator();
			var secondStarted = new ManualResetEventSlim(false);
			BackgroundWorkHandle? firstHandle = null;

			firstHandle = coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, ct) =>
			{
				try
				{
					await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					// expected
				}
			});

			await Task.Delay(50);
			coordinator.Cancel(firstHandle!.Id);

			coordinator.Enqueue(BackgroundWorkKind.ThumbnailGeneration, async (_, _) =>
			{
				secondStarted.Set();
				await Task.CompletedTask.ConfigureAwait(false);
			});

			Assert.True(secondStarted.Wait(TimeSpan.FromSeconds(5)));
		}

		[Fact]
		public async Task CancelByKind_RemovesQueuedSameKindJob()
		{
			using var coordinator = new BackgroundWorkCoordinator();
			var ran = 0;
			var holdFirst = new ManualResetEventSlim(false);

			coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, ct) =>
			{
				holdFirst.Wait(TimeSpan.FromSeconds(2));
				ct.ThrowIfCancellationRequested();
				await Task.Delay(10, ct);
			});

			await Task.Delay(50);
			coordinator.Enqueue(BackgroundWorkKind.MediaScan, async (_, _) =>
			{
				Interlocked.Increment(ref ran);
				await Task.CompletedTask;
			}, cancelSameKindQueued: false);

			coordinator.Cancel(BackgroundWorkKind.MediaScan);
			holdFirst.Set();
			await Task.Delay(200);
			Assert.Equal(0, ran);
		}

		[Fact]
		public async Task Progress_ReportsMonotonicValues()
		{
			using var coordinator = new BackgroundWorkCoordinator();
			var seen = new List<BackgroundWorkProgress>();
			var seenLock = new object();
			var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			coordinator.ProgressChanged += (_, progress) =>
			{
				lock (seenLock) { seen.Add(progress); }
			};
			coordinator.WorkCompleted += (_, __) => completed.TrySetResult(true);

			coordinator.Enqueue(BackgroundWorkKind.CacheCleanup, async (progress, ct) =>
			{
				progress.Report(new BackgroundWorkProgress(0, 3, "start"));
				progress.Report(new BackgroundWorkProgress(2, 3, "mid"));
				progress.Report(new BackgroundWorkProgress(3, 3, "done"));
				await Task.CompletedTask;
			});

			await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
			var deadline = Environment.TickCount64 + 2000;
			int count;
			do
			{
				lock (seenLock) { count = seen.Count; }
				if (count >= 3) break;
				await Task.Delay(10);
			}
			while (Environment.TickCount64 < deadline);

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
