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

		public SeekTrackBar()
		{
			AccessibleDescription = _accessibleTimeValue;
		}

		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public string AccessibleTimeValue
		{
			get => _accessibleTimeValue;
			set
			{
				var next = string.IsNullOrWhiteSpace(value) ? "00:00 / 00:00" : value;
				if (string.Equals(_accessibleTimeValue, next, System.StringComparison.Ordinal))
				{
					return;
				}
				_accessibleTimeValue = next;
				AccessibleDescription = next;
			}
		}
	}
}
