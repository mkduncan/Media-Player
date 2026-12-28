
namespace MediaPlayer
{
	public static class Constants
	{
		public const string AppName = "Media Player";
		public const long DefaultMaxLogFileSize = 50L * 1024 * 1024;
		public const int MaxLogEntriesPerSecond = 100;
		public const int UIUpdateIntervalMs = 100;
		public const int SeekDragApplyIntervalMs = 33;
		public const int BackgroundWorkProgressThrottleMs = 150;
		public const int SeekBarMaxValue = 10000;
		public const int DefaultVolumePercent = 100;
		public const float MinPlaybackRate = 0.25f;
		public const float MaxPlaybackRate = 4.0f;
		public const int ThumbnailWidth = 160;
		public const int ThumbnailHeight = 90;
		public const int MaxThumbnailCacheEntries = 200;
		public const int MaxThumbnailDiskCacheMegabytes = 2048;
		public const int MaxSeekThumbnailDiskCacheMegabytes = 200;
		public const int SeekPreviewMaxWidth = 192;
		public const int SeekPreviewMaxHeight = 160;
		public const int SeekPreviewHoverDwellMs = 55;
		public const int FaceAnalysisMaxDetectWidth = 1280;
		public const int MaxConcurrentScans = 4;
		public const int FFmpegRetryAttempts = 3;
		public const int FFmpegTimeoutSeconds = 30;
		public const int DirectoryScanTimeoutSeconds = 30;
		public const int MaxRecursionDepth = 20;
		public const int MaxPlaybackRetries = 10;
		public const int FaceAnalysisLoopIntervalMs = 350;
		public const float FaceTrackMatchIoU = 0.28f;
		public const int FaceTrackMaxMissedFrames = 10;
		public const int FaceStaticIgnoreAfterSeconds = 10;
		public const float FaceStaticMovementTolerancePx = 4f;
		public const float FaceSubjectMatchCosineThreshold = 0.40f;
		public const float FaceSubjectMergeCosineThreshold = 0.48f;
		public const float FaceScanMinDetectionScore = 0.65f;
		public const float FaceLiveMinDetectionScore = 0.65f;
		public const float FaceScanMinFaceSizePx = 18f;
		public const int FaceScanDefaultMaxFramesPerVideo = 24;
		public const int FaceScanFfmpegTimeoutSeconds = 90;
		public const int DatabaseCommandTimeoutSeconds = 30;
		public const int PlaylistUiBatchSize = 75;

		// UI Font Configuration
		public const string DefaultFontFamily = "Segoe UI";
	}
}
