using System;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MediaPlayer
{
	public static class UiHelpers
	{
		public static bool SafeInvoke(Control control, Action action, string? context = null)
		{
			try
			{
				if (control.IsDisposed) return false;
				if (!control.IsHandleCreated)
				{
					EventHandler? handler = null;
					handler = (_, __) => { control.HandleCreated -= handler; SafeInvoke(control, action, context); };
					control.HandleCreated += handler;
					return false;
				}
				if (control.InvokeRequired)
				{
					control.BeginInvoke((Action)(() => SafeInvoke(control, action, context)));
					return true;
				}
				action();
				return true;
			}
			catch (ObjectDisposedException ex)
			{
				Logger.Log(Logger.Level.Debug, $"SafeInvoke disposed{FormatContext(context)}: {ex.Message}");
				return false;
			}
			catch (InvalidOperationException ex)
			{
				Logger.Log(Logger.Level.Debug, $"SafeInvoke failed{FormatContext(context)}: {ex.Message}");
				return false;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"SafeInvoke error{FormatContext(context)}: {ex.Message}");
				return false;
			}
		}

		public static Task RunOnUiThreadAsync(Control control, Action action, string? context = null)
		{
			var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			if (control.IsDisposed)
			{
				tcs.TrySetCanceled();
				return tcs.Task;
			}

			try
			{
				var scheduled = SafeInvoke(control, () =>
				{
					try
					{
						action();
						tcs.TrySetResult(true);
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Error, $"RunOnUiThreadAsync error{FormatContext(context)}: {ex.Message}");
						tcs.TrySetException(ex);
					}
				}, context);

				// SafeInvoke returns false when the control has no handle yet (HandleCreated will retry) or on failure.
				// If nothing was scheduled and the control is gone, complete so awaiters do not hang forever.
				if (!scheduled && !tcs.Task.IsCompleted)
				{
					if (control.IsDisposed)
					{
						tcs.TrySetCanceled();
					}
				}
			}
			catch (Exception ex)
			{
				tcs.TrySetException(ex);
			}

			return tcs.Task;
		}

		private static string FormatContext(string? context) => string.IsNullOrWhiteSpace(context) ? string.Empty : $" [{context}]";
	}
}
