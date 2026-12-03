using System;
using System.Drawing;

namespace MediaPlayer.FaceAnalysis
{
	public static class VideoFaceLayoutMapper
	{
		public static RectangleF ComputeVideoDisplayRectangle(
			float videoWidth,
			float videoHeight,
			Rectangle viewClient,
			VideoDisplayMode displayMode,
			bool isFullscreen)
		{
			_ = isFullscreen;
			float vw = videoWidth;
			float vh = videoHeight;
			float cw = viewClient.Width;
			float ch = viewClient.Height;

			if (vw <= 0 || vh <= 0 || cw <= 0 || ch <= 0)
			{
				return Rectangle.Empty;
			}

			if (displayMode == VideoDisplayMode.Stretch)
			{
				return new RectangleF(viewClient.Left, viewClient.Top, cw, ch);
			}

			if (displayMode == VideoDisplayMode.Native)
			{
				float x = viewClient.Left + (cw - vw) / 2f;
				float y = viewClient.Top + (ch - vh) / 2f;
				return new RectangleF(x, y, vw, vh);
			}

			float scale = Math.Min(cw / vw, ch / vh);
			float dw = vw * scale;
			float dh = vh * scale;
			float ox = viewClient.Left + (cw - dw) / 2f;
			float oy = viewClient.Top + (ch - dh) / 2f;
			return new RectangleF(ox, oy, dw, dh);
		}

		public static RectangleF MapVideoRectToOverlay(
			RectangleF rectInVideoPixels,
			float videoWidth,
			float videoHeight,
			Rectangle viewClient,
			VideoDisplayMode displayMode,
			bool isFullscreen)
		{
			if (videoWidth <= 0 || videoHeight <= 0 || viewClient.Width <= 0 || viewClient.Height <= 0)
			{
				return Rectangle.Empty;
			}

			var vr = ComputeVideoDisplayRectangle(videoWidth, videoHeight, viewClient, displayMode, isFullscreen);
			float sx = vr.Width / videoWidth;
			float sy = vr.Height / videoHeight;
			return new RectangleF(
				vr.X + rectInVideoPixels.X * sx,
				vr.Y + rectInVideoPixels.Y * sy,
				rectInVideoPixels.Width * sx,
				rectInVideoPixels.Height * sy);
		}

		/// <summary>Maps a box in normalized frame units (0..1) onto the overlay client area.</summary>
		public static RectangleF MapNormalizedRectToOverlay(
			RectangleF normalized,
			SizeF videoDisplaySize,
			Rectangle viewClient,
			VideoDisplayMode displayMode)
		{
			var vr = ComputeVideoDisplayRectangle(videoDisplaySize.Width, videoDisplaySize.Height, viewClient, displayMode, isFullscreen: false);
			if (vr.Width <= 0 || vr.Height <= 0) return RectangleF.Empty;
			return new RectangleF(
				vr.X + normalized.X * vr.Width,
				vr.Y + normalized.Y * vr.Height,
				normalized.Width * vr.Width,
				normalized.Height * vr.Height);
		}
	}
}
