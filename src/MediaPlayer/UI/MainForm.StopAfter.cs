using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	// Playback that stops by itself: at the end of the video, or after a time that ends softly.
	public sealed partial class MainForm
	{
		private const int AfterThisVideo = 0;
		private static readonly int[] StopAfterMinutes = { 30, 60, 90 };
		private static readonly TimeSpan StopAfterFade = TimeSpan.FromSeconds(10);

		private ToolStripMenuItem _stopAfterMenu = null!;
		private System.Windows.Forms.Timer _stopAfterTimer = null!;
		/// <summary>The minutes, or <see cref="AfterThisVideo"/>. Null while nothing is set.</summary>
		private int? _stopAfter;
		private long _stopAfterSetAt;
		private bool _isFadingOut;

		internal TimeProvider StopAfterClock = TimeProvider.System;
		internal int? StopAfterForTests => _stopAfter;
		internal ToolStripMenuItem StopAfterMenuForTests => _stopAfterMenu;
		internal System.Windows.Forms.Timer StopAfterTimerForTests => _stopAfterTimer;
		internal void PopulateStopAfterMenuForTests() => PopulateStopAfterMenu(_stopAfterMenu);

		private void SetupStopAfter()
		{
			_stopAfterMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_StopAfter"));
			_stopAfterMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("Common_Off")));
			_stopAfterMenu.DropDownOpening += (_, __) => PopulateStopAfterMenu(_stopAfterMenu);
			_stopAfterTimer = new System.Windows.Forms.Timer { Interval = 250 };
			_stopAfterTimer.Tick += async (_, __) => await OnStopAfterTimerAsync();
			Disposed += (_, __) => _stopAfterTimer.Dispose();
		}

		private void PopulateStopAfterMenu(ToolStripMenuItem menu)
		{
			menu.DropDownItems.Clear();
			Add(UiStrings.Get("Common_Off"), null);
			Add(UiStrings.Get("StopAfter_ThisVideo"), AfterThisVideo);
			foreach (int minutes in StopAfterMinutes) Add(UiStrings.Format("StopAfter_Minutes", minutes), minutes);

			void Add(string text, int? choice) =>
				menu.DropDownItems.Add(new ToolStripMenuItem(text, null, (_, __) => SetStopAfter(choice)) { Checked = _stopAfter == choice });
		}

		private void SetStopAfter(int? choice)
		{
			EndStopAfter();
			_stopAfter = choice;
			_stopAfterSetAt = StopAfterClock.GetTimestamp();
			_stopAfterTimer.Enabled = choice > AfterThisVideo;
			UpdatePlaybackToolsStatusIndicator();
			SetStatusAndAnnounce(choice switch
			{
				null => UiStrings.Get("Status_StopAfterOff"),
				AfterThisVideo => UiStrings.Get("Status_StopAfterThisVideo"),
				_ => UiStrings.Format("Status_StopAfterMinutes", choice)
			});
		}

		/// <summary>Nothing is set any more, and the sound is as loud as the volume bar says.</summary>
		private void EndStopAfter()
		{
			_stopAfter = null;
			_stopAfterTimer.Stop();
			if (_isFadingOut)
			{
				_isFadingOut = false;
				SendVolume();
			}
			UpdatePlaybackToolsStatusIndicator();
		}

		/// <summary>As loud as the volume bar says, or less in the last seconds before playback stops by itself. The bar does not move then.</summary>
		private int VolumeToSend =>
			_isMuted ? 0 : _isFadingOut ? (int)Math.Round(_volumeBar.Value * Math.Clamp(StopAfterTimeLeft / StopAfterFade, 0, 1)) : _volumeBar.Value;

		/// <summary>
		/// Not while a video is taken down: VLC could then hold a lock that this call waits for, and itself wait for the window.
		/// Nothing is lost, because the next video starts with the volume of that moment.
		/// </summary>
		private void SendVolume()
		{
			if (!_isStoppingMedia && _playbackBackend is { } backend) backend.Volume = VolumeToSend;
		}

		private TimeSpan StopAfterTimeLeft => TimeSpan.FromMinutes(_stopAfter ?? 0) - StopAfterClock.GetElapsedTime(_stopAfterSetAt);

		private string DescribeStopAfter() => _stopAfter switch
		{
			null => string.Empty,
			AfterThisVideo => UiStrings.Get("StopAfter_IndicatorVideo"),
			_ => UiStrings.Format("StopAfter_IndicatorMinutes", Math.Max(1, (int)Math.Ceiling(StopAfterTimeLeft.TotalMinutes)))
		};

		private async Task OnStopAfterTimerAsync()
		{
			if (_stopAfter is not > AfterThisVideo) return;
			var left = StopAfterTimeLeft;
			if (left <= TimeSpan.Zero)
			{
				_stopAfterTimer.Stop();
				// In turn with what else starts and stops: between two videos none is open for a moment, and the next one has to stop
				// too. Until its turn comes the user may have chosen something else.
				await RunPlaybackActionAsync(async () =>
				{
					if (_stopAfter is not > AfterThisVideo || StopAfterTimeLeft > TimeSpan.Zero) return;
					if (_playbackBackend is { HasMedia: true }) await StopPlaybackInternalAsync(UiStrings.Format("Status_StoppedAfterMinutes", _stopAfter.Value));
					else EndStopAfter();
				}).ConfigureAwait(true);
				return;
			}
			UpdatePlaybackToolsStatusIndicator();
			if (left > StopAfterFade) return;
			if (!_isFadingOut)
			{
				_isFadingOut = true;
				SetStatusAndAnnounce(UiStrings.Get("Status_StopAfterSoon"));
			}
			SendVolume();
		}
	}
}
