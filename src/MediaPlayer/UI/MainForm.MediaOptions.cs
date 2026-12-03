using System;
using System.Threading.Tasks;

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

				var wasPlaying = _mediaPlayer?.IsPlaying == true;
				var position = _mediaPlayer?.Position ?? 0f;
				int index;
				bool hadMedia;
				lock (_stateLock)
				{
					index = _currentIndex;
					hadMedia = _currentMedia != null;
				}

				_audioNormalization = mode;
				await ReinitializeLibVlcEngineAsync().ConfigureAwait(true);

				if (index >= 0 && hadMedia)
				{
					await PlayCurrentInternalAsync(index).ConfigureAwait(true);
					if (_mediaPlayer != null)
					{
						_mediaPlayer.Position = position;
						if (!wasPlaying) _mediaPlayer.Pause();
					}
				}

				SetStatus($"Audio normalization: {mode}");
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
				SetStatus($"Rotation: {DescribeRotation(rotation)}");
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
				hasMedia = _currentMedia != null;
			}
			if (index < 0 || !hasMedia) return;
			if (_mediaPlayer == null) return;
			var wasPlaying = _mediaPlayer.IsPlaying;
			var position = _mediaPlayer.Position;
			await PlayCurrentInternalAsync(index);
			if (_mediaPlayer != null)
			{
				_mediaPlayer.Position = position;
				if (!wasPlaying) _mediaPlayer.Pause();
			}
		}
	}
}
