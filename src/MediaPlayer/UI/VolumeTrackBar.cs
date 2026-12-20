using System;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>
	/// Volume slider that preserves WinForms' native <see cref="TrackBar"/> UI Automation
	/// <c>Slider</c> role and <c>ValuePattern</c>/<c>RangeValuePattern</c> while publishing
	/// a readable state string (for example <c>Volume 45%</c> or <c>Muted</c>) through both
	/// <see cref="Control.AccessibleDescription"/> and <see cref="Control.QueryAccessibilityHelp"/>
	/// (UIA <c>HelpText</c>) without adding child UIA controls.
	/// </summary>
	internal sealed class VolumeTrackBar : TrackBar
	{
		private bool _isMuted;

		public VolumeTrackBar()
		{
			QueryAccessibilityHelp += (_, e) => e.HelpString = AccessibleDescription ?? FormatAccessibleState(Value, _isMuted);
			UpdateAccessibleVolumeDescription();
		}

		public static string FormatAccessibleState(int volumePercent, bool isMuted) =>
			isMuted ? UiStrings.Get("Transport_Muted") : UiStrings.Format("Volume_AccessibleState", Math.Clamp(volumePercent, 0, 100));

		protected override void OnValueChanged(EventArgs e)
		{
			base.OnValueChanged(e);
			UpdateAccessibleVolumeDescription();
		}

		public void SetAccessibleVolumeState(int volumePercent, bool isMuted)
		{
			_isMuted = isMuted;
			UpdateAccessibleVolumeDescription(volumePercent);
		}

		private void UpdateAccessibleVolumeDescription(int? volumeOverride = null)
		{
			var next = FormatAccessibleState(volumeOverride ?? Value, _isMuted);
			if (!string.Equals(AccessibleDescription, next, StringComparison.Ordinal))
			{
				AccessibleDescription = next;
			}
		}
	}
}
