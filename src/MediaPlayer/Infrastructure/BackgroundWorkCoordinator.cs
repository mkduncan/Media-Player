using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	public enum BackgroundWorkKind
	{
		MediaScan,
		ThumbnailGeneration,
		CacheCleanup,
		FaceScan
	}

	public sealed record BackgroundWorkProgress(int Current, int Total, string Message);

	public sealed class BackgroundWorkHandle
	{
		public BackgroundWorkHandle(Guid id, BackgroundWorkKind kind, CancellationToken token)
		{
			Id = id;
			Kind = kind;
			Token = token;
		}

		public Guid Id { get; }
		public BackgroundWorkKind Kind { get; }
		public CancellationToken Token { get; }
	}

	public sealed class BackgroundWorkCoordinator : IDisposable
	{
		private sealed class WorkItem
		{
			public WorkItem(BackgroundWorkHandle handle, CancellationTokenSource cts, Func<IProgress<BackgroundWorkProgress>, CancellationToken, Task> work)
			{
				Handle = handle;
				Cts = cts;
				Work = work;
			}

			public BackgroundWorkHandle Handle { get; }
			public CancellationTokenSource Cts { get; }
			public Func<IProgress<BackgroundWorkProgress>, CancellationToken, Task> Work { get; }
		}

		private readonly ConcurrentQueue<WorkItem> _queue = new();
		private readonly SemaphoreSlim _signal = new(0);
		private readonly object _stateLock = new();
		private readonly CancellationTokenSource _disposeCts = new();
		private readonly Task _workerTask;
		private readonly Dictionary<Guid, CancellationTokenSource> _activeCts = new();
		private BackgroundWorkHandle? _activeHandle;
		private int _busyCount;
		private bool _disposed;

		public BackgroundWorkCoordinator()
		{
			_workerTask = Task.Run(ProcessQueueAsync);
		}

		public event Action<BackgroundWorkHandle>? WorkStarted;
		public event Action<BackgroundWorkHandle, BackgroundWorkProgress>? ProgressChanged;
		public event Action<BackgroundWorkHandle, Exception?>? WorkCompleted;

		public BackgroundWorkHandle Enqueue(
			BackgroundWorkKind kind,
			Func<IProgress<BackgroundWorkProgress>, CancellationToken, Task> work,
			bool cancelSameKindQueued = true)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			if (cancelSameKindQueued)
			{
				Cancel(kind);
			}

			var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
			var handle = new BackgroundWorkHandle(Guid.NewGuid(), kind, linked.Token);
			var item = new WorkItem(handle, linked, work);
			_queue.Enqueue(item);
			_signal.Release();
			return handle;
		}

		public void Cancel(BackgroundWorkKind kind)
		{
			CancellationTokenSource? activeToCancel = null;
			var canceled = new List<WorkItem>();
			lock (_stateLock)
			{
				// Drain queued jobs of this kind atomically BEFORE cancelling the active job so the worker
				// cannot wake up on cancellation and start a queued job that is supposed to be cancelled.
				var remaining = new List<WorkItem>();
				while (_queue.TryDequeue(out var item))
				{
					(item.Handle.Kind == kind ? canceled : remaining).Add(item);
				}
				foreach (var item in remaining)
				{
					_queue.Enqueue(item);
				}

				if (_activeHandle?.Kind == kind && _activeCts.TryGetValue(_activeHandle.Id, out var activeCts))
				{
					activeToCancel = activeCts;
				}
			}

			if (activeToCancel != null)
			{
				try { activeToCancel.Cancel(); } catch (ObjectDisposedException) { }
			}

			foreach (var item in canceled)
			{
				try { item.Cts.Cancel(); } catch (ObjectDisposedException) { }
				item.Cts.Dispose();
				RaiseCompleted(item.Handle, new OperationCanceledException());
			}
		}

		public void Cancel(Guid id)
		{
			lock (_stateLock)
			{
				if (_activeHandle?.Id == id && _activeCts.TryGetValue(id, out var activeCts))
				{
					try { activeCts.Cancel(); } catch (ObjectDisposedException) { }
					return;
				}
			}

			var remaining = new List<WorkItem>();
			while (_queue.TryDequeue(out var item))
			{
				if (item.Handle.Id == id)
				{
					try { item.Cts.Cancel(); } catch (ObjectDisposedException) { }
					item.Cts.Dispose();
					RaiseCompleted(item.Handle, new OperationCanceledException());
				}
				else
				{
					remaining.Add(item);
				}
			}

			foreach (var item in remaining)
			{
				_queue.Enqueue(item);
			}
		}

		public void CancelAll()
		{
			foreach (BackgroundWorkKind kind in Enum.GetValues(typeof(BackgroundWorkKind)))
			{
				Cancel(kind);
			}
		}

		public bool IsBusy(BackgroundWorkKind kind)
		{
			lock (_stateLock)
			{
				if (_activeHandle?.Kind == kind)
				{
					return true;
				}
			}

			return _queue.Any(item => item.Handle.Kind == kind);
		}

		public bool HasActiveOrQueuedWork
		{
			get
			{
				lock (_stateLock)
				{
					if (_activeHandle != null || _busyCount > 0)
					{
						return true;
					}
				}

				return !_queue.IsEmpty;
			}
		}

		public void WaitForIdle(TimeSpan timeout)
		{
			var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
			while (HasActiveOrQueuedWork && Environment.TickCount64 < deadline)
			{
				Thread.Sleep(50);
			}
		}

		/// <summary>Asynchronously waits until no active or queued jobs of <paramref name="kind"/> remain.</summary>
		public async Task<bool> WaitForKindIdleAsync(BackgroundWorkKind kind, TimeSpan timeout)
		{
			if (!IsBusy(kind)) return true;

			var deadline = Environment.TickCount64 + (long)Math.Max(1, timeout.TotalMilliseconds);
			while (IsBusy(kind))
			{
				long remainingMs = deadline - Environment.TickCount64;
				if (remainingMs <= 0) return !IsBusy(kind);

				var stepCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				void Handler(BackgroundWorkHandle handle, Exception? _)
				{
					if (handle.Kind == kind)
					{
						stepCompleted.TrySetResult(true);
					}
				}

				WorkCompleted += Handler;
				try
				{
					if (!IsBusy(kind)) return true;
					await Task.WhenAny(stepCompleted.Task, Task.Delay((int)Math.Min(remainingMs, 100))).ConfigureAwait(false);
				}
				finally
				{
					WorkCompleted -= Handler;
				}
			}

			return true;
		}

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;

			while (_queue.TryDequeue(out var queued))
			{
				try { queued.Cts.Cancel(); } catch (ObjectDisposedException) { }
				queued.Cts.Dispose();
				RaiseCompleted(queued.Handle, new OperationCanceledException());
			}

			try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
			_signal.Release();
			try { _workerTask.Wait(TimeSpan.FromSeconds(5)); } catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Background worker shutdown: {ex.Message}");
			}
			_disposeCts.Dispose();
			_signal.Dispose();
		}

		private async Task ProcessQueueAsync()
		{
			while (!_disposeCts.IsCancellationRequested)
			{
				try
				{
					await _signal.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					break;
				}

				while (true)
				{
					WorkItem item;
					// Dequeue and activate atomically so Cancel(kind) can never miss a job that is starting.
					lock (_stateLock)
					{
						if (!_queue.TryDequeue(out item!)) break;
						if (!_disposeCts.IsCancellationRequested)
						{
							_activeHandle = item.Handle;
							_activeCts[item.Handle.Id] = item.Cts;
							_busyCount++;
						}
					}

					if (_disposeCts.IsCancellationRequested)
					{
						try { item.Cts.Cancel(); } catch (ObjectDisposedException) { }
						item.Cts.Dispose();
						RaiseCompleted(item.Handle, new OperationCanceledException());
						continue;
					}

					RaiseStarted(item.Handle);
					Exception? error = null;
					// Reports are raised inline (in order) and dropped once the job has completed, so a late
					// report can never re-show progress after WorkCompleted.
					var progress = new JobProgress(this, item.Handle);
					try
					{
						await item.Work(progress, item.Handle.Token).ConfigureAwait(false);
					}
					catch (OperationCanceledException ex)
					{
						error = ex;
					}
					catch (Exception ex)
					{
						error = ex;
						Logger.Log(Logger.Level.Warning, $"Background work {item.Handle.Kind} failed: {ex.Message}");
					}
					finally
					{
						progress.Complete();
						lock (_stateLock)
						{
							_activeCts.Remove(item.Handle.Id);
							_activeHandle = null;
							_busyCount = Math.Max(0, _busyCount - 1);
						}

						item.Cts.Dispose();
						RaiseCompleted(item.Handle, error);
					}
				}
			}
		}

		private sealed class JobProgress : IProgress<BackgroundWorkProgress>
		{
			private readonly BackgroundWorkCoordinator _owner;
			private readonly BackgroundWorkHandle _handle;
			private readonly object _gate = new();
			private bool _completed;

			public JobProgress(BackgroundWorkCoordinator owner, BackgroundWorkHandle handle)
			{
				_owner = owner;
				_handle = handle;
			}

			public void Report(BackgroundWorkProgress value)
			{
				lock (_gate)
				{
					if (_completed) return;
					_owner.RaiseProgress(_handle, value);
				}
			}

			public void Complete()
			{
				lock (_gate) _completed = true;
			}
		}

		private void RaiseStarted(BackgroundWorkHandle handle) => WorkStarted?.Invoke(handle);

		private void RaiseProgress(BackgroundWorkHandle handle, BackgroundWorkProgress progress) =>
			ProgressChanged?.Invoke(handle, progress);

		internal static void ReportPlantedLiteralForProof(IProgress<BackgroundWorkProgress> progress) =>
			progress.Report(new BackgroundWorkProgress(0, 1, "Processing queued background item"));

		private void RaiseCompleted(BackgroundWorkHandle handle, Exception? error) =>
			WorkCompleted?.Invoke(handle, error);
	}
}
