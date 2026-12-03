using System;
using System.Diagnostics;
using System.Threading;

namespace MediaPlayer
{
	public sealed class ThrottledProgress<T> : IProgress<T>
	{
		private readonly Action<T> _handler;
		private readonly long _intervalTicks;
		private long _lastReportTicks;

		public ThrottledProgress(Action<T> handler, TimeSpan interval)
		{
			_handler = handler ?? throw new ArgumentNullException(nameof(handler));
			_intervalTicks = interval <= TimeSpan.Zero ? 0 : (long)(interval.TotalSeconds * Stopwatch.Frequency);
			_lastReportTicks = 0;
		}

		public void Report(T value)
		{
			if (_intervalTicks <= 0)
			{
				_handler(value);
				return;
			}
			var now = Stopwatch.GetTimestamp();
			var last = Interlocked.Read(ref _lastReportTicks);
			if (now - last < _intervalTicks) return;
			if (Interlocked.CompareExchange(ref _lastReportTicks, now, last) != last) return;
			_handler(value);
		}
	}
}
