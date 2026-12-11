using System;
using System.ComponentModel;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>
	/// Seek slider that preserves WinForms' native <see cref="TrackBar"/> UI Automation
	/// <c>Slider</c> role and <c>RangeValuePattern</c> while exposing a formatted elapsed/duration
	/// time string (for example <c>01:25 / 05:00</c>) through <see cref="Control.AccessibleDescription"/>
	/// (UIA <c>HelpText</c>) so screen readers announce time instead of only raw 0–10000 ticks.
	/// </summary>
	internal sealed class SeekTrackBar : TrackBar
	{
		private string _accessibleTimeValue = "00:00 / 00:00";
		private ThemeColors? _theme;

		public SeekTrackBar()
		{
			AccessibleDescription = _accessibleTimeValue;
		}

		internal ThemeColors? AppliedThemeForTests => _theme;

		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			WindowTheming.ApplyTrackBar(this, theme);
		}

		protected override void OnHandleCreated(EventArgs e)
		{
			base.OnHandleCreated(e);
			if (_theme is { } theme)
			{
				WindowTheming.ApplyTrackBar(this, theme);
			}
		}

		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public string AccessibleTimeValue
		{
			get => _accessibleTimeValue;
			set
			{
				var next = string.IsNullOrWhiteSpace(value) ? "00:00 / 00:00" : value;
				if (string.Equals(_accessibleTimeValue, next, StringComparison.Ordinal))
				{
					return;
				}
				_accessibleTimeValue = next;
				AccessibleDescription = next;
			}
		}
	}
}
