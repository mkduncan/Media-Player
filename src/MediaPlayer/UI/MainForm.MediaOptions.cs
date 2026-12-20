using System;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private async Task ApplyAudioNormalizationAsync(AudioNormalizationMode mode)
		{
			await RunPlaybackActionAsync(async () =>
			{
				if (_audioNormalization == mode)
				{
					SyncMenuCheckedStates();
					return;
				}

				var wasPlaying = _playbackBackend?.IsPlaying == true;
				var position = _playbackBackend?.Position ?? 0f;
				int index;
				bool hadMedia;
				lock (_stateLock)
				{
					index = _currentIndex;
					hadMedia = _playbackBackend?.HasMedia == true;
				}

				_audioNormalization = mode;
				await ReinitializeLibVlcEngineAsync().ConfigureAwait(true);

				if (index >= 0 && hadMedia)
				{
					await PlayCurrentInternalAsync(index, allowResume: false).ConfigureAwait(true);
					if (_playbackBackend != null)
					{
						_playbackBackend.Position = position;
						if (!wasPlaying) _playbackBackend.Pause();
					}
				}

				SetStatus(UiStrings.Format("Status_AudioNorm", VlcMediaOptions.DescribeAudioNormalization(mode)));
				SyncMenuCheckedStates();
				RequestSaveUserSettings();
			});
		}

		private async Task ApplyRotationAsync(VideoRotation rotation)
		{
			await RunPlaybackActionAsync(async () =>
			{
				if (_videoRotation == rotation)
				{
					SyncMenuCheckedStates();
					return;
				}

				_videoRotation = rotation;
				await ReloadCurrentMediaAsync();
				SetStatus(UiStrings.Format("Status_Rotation", DescribeRotation(rotation)));
				SyncMenuCheckedStates();
				RequestSaveUserSettings();
			});
		}

		internal static string DescribeRotation(VideoRotation rotation) => rotation switch
		{
			VideoRotation.Rotate90 => "90°",
			VideoRotation.Rotate180 => "180°",
			VideoRotation.Rotate270 => "270°",
			_ => "0°"
		};

		private async Task ReloadCurrentMediaAsync()
		{
			int index;
			bool hasMedia;
			lock (_stateLock)
			{
				index = _currentIndex;
				hasMedia = _playbackBackend?.HasMedia == true;
			}
			if (index < 0 || !hasMedia) return;
			if (_playbackBackend == null) return;
			var wasPlaying = _playbackBackend.IsPlaying;
			var position = _playbackBackend.Position;
			await PlayCurrentInternalAsync(index, allowResume: false);
			if (_playbackBackend != null)
			{
				_playbackBackend.Position = position;
				if (!wasPlaying) _playbackBackend.Pause();
			}
		}
	}
}
