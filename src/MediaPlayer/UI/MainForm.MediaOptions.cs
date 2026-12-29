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

				_audioNormalization = mode;
				await RestartEngineKeepingPlaceAsync().ConfigureAwait(true);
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
				HideSeekPreview();
				ReloadThumbnailsForRotation();
				await RestartEngineKeepingPlaceAsync().ConfigureAwait(true);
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
	}
}
