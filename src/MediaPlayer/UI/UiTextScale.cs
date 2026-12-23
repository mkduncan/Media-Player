using System;
using System.Drawing;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>
	/// Central helper for scaling playlist and dialog typography between 100% and 150%.
	/// </summary>
	internal static class UiTextScale
	{
		internal const int DefaultPercent = 100;
		internal const int MinPercent = 100;
		internal const int MaxPercent = 150;

		internal static readonly int[] Presets = { 100, 115, 125, 135, 150 };

		private static int _currentPercent = DefaultPercent;

		internal static int CurrentPercent => _currentPercent;
		internal static float ScaleFactor => _currentPercent / 100f;

		internal static int ClampPercent(int percent) =>
			Math.Clamp(percent, MinPercent, MaxPercent);

		internal static void SetCurrentPercent(int percent) =>
			_currentPercent = ClampPercent(percent);

		internal static Font CreateScaledFont(Font baseFont, int percent)
		{
			int pct = ClampPercent(percent);
			return new Font(baseFont.FontFamily, baseFont.Size * (pct / 100f), baseFont.Style, baseFont.Unit);
		}

		internal static void ApplyToDialog(Form dialog, int? percentOverride = null)
		{
			int pct = ClampPercent(percentOverride ?? _currentPercent);
			if (pct == DefaultPercent) return;
			var scaled = CreateScaledFont(dialog.Font, pct);
			dialog.Font = scaled;
			dialog.Disposed += (_, __) => scaled.Dispose();
		}

		internal static IDisposable OverrideForTests(int percent)
		{
			int previous = _currentPercent;
			_currentPercent = ClampPercent(percent);
			return new RestoreScope(previous);
		}

		private sealed class RestoreScope : IDisposable
		{
			private readonly int _previous;
			private bool _disposed;

			public RestoreScope(int previous)
			{
				_previous = previous;
			}

			public void Dispose()
			{
				if (_disposed) return;
				_disposed = true;
				_currentPercent = _previous;
			}
		}
	}
}
