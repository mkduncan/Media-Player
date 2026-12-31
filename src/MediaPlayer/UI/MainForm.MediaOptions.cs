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

		private SubtitleLook _subtitleLook = new();
		private SubtitleLook _runningSubtitleLook = new();
		private int _subtitleLookVersion;

		internal SubtitleLook RunningSubtitleLookForTests => _runningSubtitleLook;
		internal void SetSubtitleLookForTests(SubtitleLook look) => SetSubtitleLook(look);

		private void SetSubtitleLook(SubtitleLook look)
		{
			_subtitleLook = look.Sanitized();
			RequestSaveUserSettings();
			_ = ApplySubtitleLookAsync(++_subtitleLookVersion);
		}

		/// <summary>VLC reads the look only when it starts, so this waits until the slider rests.</summary>
		private async Task ApplySubtitleLookAsync(int version)
		{
			try
			{
				await Task.Delay(500, _formCts.Token).ConfigureAwait(true);
			}
			catch (OperationCanceledException)
			{
				return;
			}
			if (version != _subtitleLookVersion) return;
			await RunPlaybackActionAsync(async () =>
			{
				if (_isClosing || _subtitleLook == _runningSubtitleLook) return;
				await RestartEngineKeepingPlaceAsync().ConfigureAwait(true);
			}).ConfigureAwait(true);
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
