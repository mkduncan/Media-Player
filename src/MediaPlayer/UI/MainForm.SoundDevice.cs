using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	// The device that the sound comes from: Windows' default device, or one that the user picked for this program.
	public sealed partial class MainForm
	{
		private ToolStripMenuItem _soundDeviceMenu = null!;
		private System.Windows.Forms.Timer _soundDeviceTimer = null!;
		private SoundDevice _soundDevice = SoundDevice.Default;
		private bool _isSoundDeviceGone;
		private bool _isLookingForSoundDevice;

		internal Func<IReadOnlyList<SoundDevice>> ListSoundDevices = SoundDevices.List;
		internal ToolStripMenuItem SoundDeviceMenuForTests => _soundDeviceMenu;
		internal void PopulateSoundDeviceMenuForTests() => PopulateSoundDeviceMenu(_soundDeviceMenu);
		internal System.Windows.Forms.Timer SoundDeviceTimerForTests => _soundDeviceTimer;

		private void SetupSoundDevice()
		{
			_soundDeviceMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Playback_SoundDevice"));
			_soundDeviceMenu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("SoundDevice_Default")));
			_soundDeviceMenu.DropDownOpening += (_, __) => PopulateSoundDeviceMenu(_soundDeviceMenu);
			_soundDeviceTimer = new System.Windows.Forms.Timer { Interval = 1_500 };
			_soundDeviceTimer.Tick += async (_, __) => await FollowSoundDeviceAsync();
			Disposed += (_, __) => _soundDeviceTimer.Dispose();
		}

		private void LoadSoundDevice(UserSettings settings)
		{
			_soundDevice = string.IsNullOrWhiteSpace(settings.SoundDeviceId)
				? SoundDevice.Default
				: new SoundDevice(settings.SoundDeviceId, settings.SoundDeviceName ?? string.Empty);
			_soundDeviceTimer.Enabled = !_soundDevice.IsDefault;
		}

		private void PopulateSoundDeviceMenu(ToolStripMenuItem menu)
		{
			menu.DropDownItems.Clear();
			menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("SoundDevice_Default"), null, (_, __) => SelectSoundDevice(SoundDevice.Default))
			{
				Checked = _soundDevice.IsDefault
			});
			menu.DropDownItems.Add(new ToolStripSeparator());
			var devices = ListSoundDevices();
			var picked = _soundDevice.IsDefault ? _soundDevice : SoundDevice.Find(devices, _soundDevice);
			foreach (var device in devices)
			{
				menu.DropDownItems.Add(new ToolStripMenuItem(device.Name.Replace("&", "&&", StringComparison.Ordinal), null, (_, __) => SelectSoundDevice(device))
				{
					Checked = device == picked
				});
			}
			if (picked == null)
			{
				menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Format("SoundDevice_NotConnected", _soundDevice.Name.Replace("&", "&&", StringComparison.Ordinal)))
				{
					Checked = true,
					Enabled = false
				});
			}
			else if (devices.Count == 0)
			{
				menu.DropDownItems.Add(new ToolStripMenuItem(UiStrings.Get("SoundDevice_None")) { Enabled = false });
			}
		}

		internal void SelectSoundDevice(SoundDevice device)
		{
			_soundDevice = device;
			_isSoundDeviceGone = false;
			_soundDeviceTimer.Enabled = !device.IsDefault;
			SetStatusAndAnnounce(UiStrings.Format("Status_SoundDeviceSelected", device.IsDefault ? UiStrings.Get("SoundDevice_Default") : device.Name));
			RequestSaveUserSettings();
			_ = SendSoundDeviceAsync();
		}

		/// <summary>VLC falls silent when its device goes away, and does not come back to it, so the program looks for it now and then.</summary>
		private async Task FollowSoundDeviceAsync()
		{
			if (_isLookingForSoundDevice || _playbackBackend is not { HasMedia: true }) return;
			_isLookingForSoundDevice = true;
			try
			{
				if (!await LookForSoundDeviceAsync().ConfigureAwait(true)) return;
				await SendSoundDeviceAsync().ConfigureAwait(true);
				TellAboutSoundDevice();
			}
			finally
			{
				_isLookingForSoundDevice = false;
			}
		}

		/// <returns>Whether the picked device went away or came back since the last look.</returns>
		private async Task<bool> LookForSoundDeviceAsync()
		{
			var wanted = _soundDevice;
			if (wanted.IsDefault) return false;
			var found = SoundDevice.Find(await Task.Run(ListSoundDevices).ConfigureAwait(true), wanted);
			if (_soundDevice != wanted) return false;
			if (found is { } device && device != wanted)
			{
				_soundDevice = device;
				RequestSaveUserSettings();
			}
			bool isGone = found == null;
			// Between two looks it can also go and come back, at another port with another id.
			if (isGone == _isSoundDeviceGone && _soundDevice.Id == wanted.Id) return false;
			_isSoundDeviceGone = isGone;
			return true;
		}

		private void TellAboutSoundDevice() =>
			SetStatusAndAnnounce(UiStrings.Format(_isSoundDeviceGone ? "Status_SoundDeviceGone" : "Status_SoundDeviceBack", _soundDevice.Name));

		private string SoundDeviceIdToUse => _isSoundDeviceGone ? SoundDevice.Default.Id : _soundDevice.Id;

		private Task SendSoundDeviceAsync() =>
			RunPlaybackActionAsync(async () =>
			{
				var backend = _playbackBackend;
				var id = SoundDeviceIdToUse;
				if (backend == null || backend.SoundDeviceId == id) return;
				await Task.Run(() => backend.SoundDeviceId = id).ConfigureAwait(true);
			});
	}
}
