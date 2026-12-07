using System.ComponentModel;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>
	/// Seek slider that exposes a formatted elapsed/duration time string (for example
	/// <c>01:25 / 05:00</c>) to screen readers and UI Automation instead of the raw 0-10000 tick integer.
	/// </summary>
	internal sealed class SeekTrackBar : TrackBar
	{
		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public string AccessibleTimeValue { get; set; } = "00:00 / 00:00";

		protected override AccessibleObject CreateAccessibilityInstance() => new SeekTrackBarAccessibleObject(this);

		private sealed class SeekTrackBarAccessibleObject : ControlAccessibleObject
		{
			private readonly SeekTrackBar _owner;

			public SeekTrackBarAccessibleObject(SeekTrackBar owner) : base(owner) => _owner = owner;

			public override string? Value
			{
				get => _owner.AccessibleTimeValue;
				set => base.Value = value;
			}
		}
	}
}
