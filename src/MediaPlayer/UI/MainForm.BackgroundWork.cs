using System;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private BackgroundWorkCoordinator _backgroundWork = null!;
		private ToolStripMenuItem _cancelBackgroundWorkMenuItem = null!;
		private long _lastBackgroundProgressTick;
		private string _lastBackgroundProgressMessage = string.Empty;
		private int _lastBackgroundProgressCurrent = -1;

		private void InitializeBackgroundWork()
		{
			_backgroundWork = new BackgroundWorkCoordinator();
			_backgroundWork.ProgressChanged += OnBackgroundWorkProgress;
			_backgroundWork.WorkStarted += OnBackgroundWorkStarted;
			_backgroundWork.WorkCompleted += OnBackgroundWorkCompleted;
		}

		private void OnBackgroundWorkStarted(BackgroundWorkHandle handle)
		{
			UiHelpers.SafeInvoke(this, () =>
			{
				if (_cancelBackgroundWorkMenuItem != null)
				{
					_cancelBackgroundWorkMenuItem.Enabled = true;
				}
			}, "BackgroundWorkStarted");
		}

		private void OnBackgroundWorkProgress(BackgroundWorkHandle handle, BackgroundWorkProgress progress)
		{
			var now = Environment.TickCount64;
			var throttleStatus = now - _lastBackgroundProgressTick < Constants.BackgroundWorkProgressThrottleMs &&
				progress.Current == _lastBackgroundProgressCurrent &&
				string.Equals(progress.Message, _lastBackgroundProgressMessage, StringComparison.Ordinal);

			_lastBackgroundProgressTick = now;
			_lastBackgroundProgressCurrent = progress.Current;
			_lastBackgroundProgressMessage = progress.Message ?? string.Empty;

			UiHelpers.SafeInvoke(this, () =>
			{
				if (progress.Total > 0)
				{
					SetScanProgressVisible(true);
					_progressBar.Maximum = Math.Max(1, progress.Total);
					_progressBar.Value = Math.Min(_progressBar.Maximum, Math.Max(0, progress.Current));
				}

				if (!throttleStatus && !string.IsNullOrEmpty(progress.Message))
				{
					_statusLabel.Text = progress.Message;
				}
			}, "BackgroundWorkProgress");
		}

		private void OnBackgroundWorkCompleted(BackgroundWorkHandle handle, Exception? error)
		{
			if (handle.Kind == BackgroundWorkKind.MediaScan)
			{
				ReleaseScanGateIfOpen();
				UiHelpers.SafeInvoke(this, () => _ = DrainPendingPlaylistAddsAsync(), "DrainPendingAdds");
			}
			UiHelpers.SafeInvoke(this, () =>
			{
				var busy = _backgroundWork.HasActiveOrQueuedWork;
				if (!busy)
				{
					SetScanProgressVisible(false);
				}
				if (_cancelBackgroundWorkMenuItem != null)
				{
					_cancelBackgroundWorkMenuItem.Enabled = busy;
				}

				if (error != null && error is not OperationCanceledException)
				{
					Logger.Log(Logger.Level.Warning, $"Background {handle.Kind} ended with error: {error.Message}");
				}
			}, "BackgroundWorkCompleted");
		}

		private void CancelBackgroundWork()
		{
			_backgroundWork.CancelAll();
			SetStatus(UiStrings.Get("MainForm_BackgroundTaskCancelled"));
		}
	}
}
