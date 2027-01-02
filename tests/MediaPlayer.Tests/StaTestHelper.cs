using System;
using System.Threading;
using System.Windows.Forms;

namespace MediaPlayer.Tests
{
	internal static class StaTestHelper
	{
		private static readonly object StaGate = new();
		private static bool _winFormsInitialized;

		public static void Run(Action action, TimeSpan? timeout = null)
		{
			lock (StaGate)
			{
				Exception? caught = null;
				Exception? inHandler = null;
				var thread = new Thread(() =>
				{
					// Windows Forms would show a dialog for it, which nobody closes here.
					Application.ThreadException += (_, e) => inHandler ??= e.Exception;
					try
					{
						if (!_winFormsInitialized)
						{
							Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
							Application.EnableVisualStyles();
							Application.SetCompatibleTextRenderingDefault(false);
							_winFormsInitialized = true;
						}
						action();
					}
					catch (Exception ex)
					{
						caught = ex;
					}
				});
				thread.SetApartmentState(ApartmentState.STA);
				thread.IsBackground = true;
				thread.Start();
				if (!thread.Join(timeout ?? TimeSpan.FromMinutes(50)))
				{
					throw new TimeoutException("STA test thread did not complete in time.");
				}

				if (inHandler != null) throw new AggregateException("The window had an exception outside of the test's own calls.", caught == null ? new[] { inHandler } : new[] { inHandler, caught });
				if (caught != null)
				{
					System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(caught).Throw();
				}
			}
		}

		/// <summary>Pumps WinForms messages on the current STA thread until <paramref name="task"/> finishes,
		/// preventing SynchronizationContext deadlocks when awaiting UI-thread methods inside STA tests.</summary>
		public static void WaitPumping(System.Threading.Tasks.Task task, TimeSpan? timeout = null)
		{
			var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(15)).TotalMilliseconds;
			while (!task.IsCompleted)
			{
				if (Environment.TickCount64 > deadline)
				{
					throw new TimeoutException("STA task did not complete in time.");
				}
				Application.DoEvents();
				Thread.Sleep(5);
			}
			task.GetAwaiter().GetResult();
		}

		/// <summary>Pumps WinForms messages on the current STA thread until <paramref name="task"/> finishes and returns its result.</summary>
		public static T WaitPumping<T>(System.Threading.Tasks.Task<T> task, TimeSpan? timeout = null)
		{
			WaitPumping((System.Threading.Tasks.Task)task, timeout);
			return task.GetAwaiter().GetResult();
		}
	}
}
