using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	/// <summary>A small RGB copy of one picture.</summary>
	internal sealed record FramePixels(int Width, int Height, byte[] Rgb)
	{
		public bool SameAs(FramePixels other) =>
			Width == other.Width && Height == other.Height && Rgb.AsSpan().SequenceEqual(other.Rgb);

		public static FramePixels FromBitmap(Bitmap bitmap)
		{
			int width = bitmap.Width;
			int height = bitmap.Height;
			var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
			try
			{
				var rgb = new byte[width * height * 3];
				var row = new byte[width * 3];
				for (int y = 0; y < height; y++)
				{
					Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
					int target = y * row.Length;
					for (int x = 0; x < row.Length; x += 3)
					{
						rgb[target + x] = row[x + 2];
						rgb[target + x + 1] = row[x + 1];
						rgb[target + x + 2] = row[x];
					}
				}
				return new FramePixels(width, height, rgb);
			}
			finally
			{
				bitmap.UnlockBits(data);
			}
		}
	}

	internal readonly record struct ReferenceFrame(double TimeMs, byte[] Rgb);

	/// <summary>
	/// The frames of a file around a wanted time, decoded by FFmpeg. LibVLC 3 does not tell which frame it shows
	/// after a seek while paused (in MP4 files it is often a few frames early), so its picture is compared with these.
	/// </summary>
	internal sealed class ExactFrameReferences
	{
		private const int MaxFrames = 240;
		// Differences above this are something that only one of the two pictures has, such as a subtitle.
		private const int MaxPixelDifference = 48;
		// A decoder that lacks the pictures a frame is built on starts from this grey: a luma and chroma of 128, as RGB.
		private const int DecoderGrey = 130;

		public ExactFrameReferences(int width, int height, IReadOnlyList<ReferenceFrame> frames)
		{
			Width = width;
			Height = height;
			Frames = frames;
		}

		public int Width { get; }
		public int Height { get; }
		public IReadOnlyList<ReferenceFrame> Frames { get; }

		/// <summary>Where FFmpeg began to read. At 0 there is no frame before the first one.</summary>
		public long StartMs { get; init; }

		/// <summary>
		/// Whether there are enough frames before this one to recognize where VLC lands after a seek to it, which is up to
		/// five frames too early, and earlier still when the search has to start again.
		/// </summary>
		public bool HasLeadFor(int index) => index >= 10 || StartMs == 0;

		/// <summary>The first frame at or after <paramref name="targetMs"/>, which is the one <c>ffmpeg -ss</c> gives, or the last frame.</summary>
		public int IndexFor(long targetMs)
		{
			for (int i = 0; i < Frames.Count; i++)
			{
				if (Frames[i].TimeMs >= targetMs - 0.01) return i;
			}
			return Frames.Count - 1;
		}

		/// <summary>
		/// Finds the frame that <paramref name="shown"/> is a picture of. When it looks the same as
		/// <paramref name="wanted"/>, that index is returned, also when other frames look the same. A damaged picture is
		/// none of them, although one is always the most similar.
		/// </summary>
		public int FindShown(FramePixels shown, int wanted)
		{
			if (shown.Width != Width || shown.Height != Height) return -1;
			int best = -1;
			double bestDistance = double.MaxValue;
			double wantedDistance = double.MaxValue;
			for (int i = 0; i < Frames.Count; i++)
			{
				double distance = Distance(shown.Rgb, Frames[i].Rgb);
				if (i == wanted) wantedDistance = distance;
				if (distance < bestDistance)
				{
					bestDistance = distance;
					best = i;
				}
			}
			int found = wantedDistance <= bestDistance ? wanted : best;
			return found >= 0 && IsDamaged(shown.Rgb, Frames[found].Rgb) ? -1 : found;
		}

		/// <summary>Whether more than an eighth of the picture is the decoder's grey where the frame has something else.</summary>
		private static bool IsDamaged(byte[] shown, byte[] frame)
		{
			int grey = 0;
			for (int i = 0; i < shown.Length; i += 3)
			{
				bool isGrey = true;
				bool belongs = true;
				for (int c = i; c < i + 3; c++)
				{
					isGrey &= Math.Abs(shown[c] - DecoderGrey) <= 4;
					belongs &= Math.Abs(shown[c] - frame[c]) <= 16;
				}
				if (isGrey && !belongs) grey++;
			}
			return grey * 8 > shown.Length / 3;
		}

		/// <summary>
		/// Whether more than a twentieth of the picture is something else than this frame. VLC sometimes leaves blocks of
		/// the picture before a seek in the new one. A large subtitle looks the same here.
		/// </summary>
		public bool HasOtherContent(FramePixels shown, int index)
		{
			if (index < 0) return false;
			byte[] frame = Frames[index].Rgb;
			int other = 0;
			for (int i = 0; i < shown.Rgb.Length; i += 3)
			{
				if (Math.Abs(shown.Rgb[i] - frame[i]) > MaxPixelDifference
					|| Math.Abs(shown.Rgb[i + 1] - frame[i + 1]) > MaxPixelDifference
					|| Math.Abs(shown.Rgb[i + 2] - frame[i + 2]) > MaxPixelDifference) other++;
			}
			return other * 20 > shown.Rgb.Length / 3;
		}

		private static double Distance(byte[] a, byte[] b)
		{
			double sum = 0;
			for (int i = 0; i < a.Length; i++)
			{
				double difference = Math.Min(MaxPixelDifference, Math.Abs(a[i] - b[i]));
				sum += difference * difference;
			}
			return sum;
		}

		/// <summary>How much of the file before the wanted time is decoded: more than VLC is ever early.</summary>
		internal static long GetLeadMs(float framesPerSecond) =>
			framesPerSecond > 0.1f ? Math.Clamp((long)(16_000 / framesPerSecond), 500L, 4_000L) : 1_000L;

		internal static IReadOnlyList<string> BuildArguments(
			string filePath, long startMs, long lengthMs, int width, int height, VideoRotation rotation, string? cropRatio) =>
			BuildArguments(filePath, startMs, lengthMs, width, height, VideoOrientationTransform.FromUserRotation(rotation), cropRatio);

		internal static IReadOnlyList<string> BuildArguments(
			string filePath, long startMs, long lengthMs, int width, int height, VideoTransform transform, string? cropRatio)
		{
			var filters = new List<string>();
			if (VideoOrientationTransform.ToFfmpegFilter(transform) is { } transformFilter)
			{
				filters.Add(transformFilter);
			}
			if (cropRatio != null)
			{
				string ratio = cropRatio.Replace(':', '/');
				filters.Add($"crop=w='min(iw,ih*({ratio})/sar)':h='min(ih,iw*sar/({ratio}))'");
			}
			filters.Add($"scale={width}:{height}:flags=bicubic");
			filters.Add("format=rgb24");
			filters.Add("showinfo=checksum=0");
			return new[]
			{
				"-hide_banner", "-nostdin", "-nostats", "-loglevel", "info",
				// VLC's own picture leaves out the rotation that a phone writes into the file.
				"-noautorotate",
				"-ss", (startMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture),
				"-i", filePath,
				"-t", (lengthMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture),
				"-map", "0:V:0", "-an", "-sn", "-dn",
				"-fps_mode", "passthrough",
				"-frames:v", MaxFrames.ToString(CultureInfo.InvariantCulture),
				"-vf", string.Join(",", filters),
				"-f", "rawvideo", "pipe:1"
			};
		}

		/// <summary>Returns null when FFmpeg is missing or cannot decode this part of the file.</summary>
		public static Task<ExactFrameReferences?> LoadAsync(
			string filePath, long targetMs, float framesPerSecond, int width, int height,
			VideoRotation rotation, string? cropRatio, CancellationToken cancellationToken, long? leadMs = null, long? aheadMs = null) =>
			LoadAsync(filePath, targetMs, framesPerSecond, width, height, VideoOrientationTransform.FromUserRotation(rotation), cropRatio, cancellationToken, leadMs, aheadMs);

		/// <summary>Returns null when FFmpeg is missing or cannot decode this part of the file.</summary>
		public static async Task<ExactFrameReferences?> LoadAsync(
			string filePath, long targetMs, float framesPerSecond, int width, int height,
			VideoTransform transform, string? cropRatio, CancellationToken cancellationToken, long? leadMs = null, long? aheadMs = null, TimeSpan? limit = null)
		{
			var ffmpegPath = FfmpegBinaryResolver.GetFfmpegPath();
			if (string.IsNullOrWhiteSpace(ffmpegPath) || !PathValidator.TryGetLocalFilePath(filePath, out var localPath)) return null;

			long lead = leadMs ?? GetLeadMs(framesPerSecond);
			long ahead = aheadMs ?? GetLeadMs(framesPerSecond) / 2;
			long startMs = Math.Max(0L, targetMs - lead);
			int frameBytes = width * height * 3;
			var result = await FfmpegProcessRunner.RunForBytesAsync(
				ffmpegPath,
				BuildArguments(localPath, startMs, targetMs - startMs + ahead, width, height, transform, cropRatio),
				maxOutputBytes: (long)frameBytes * MaxFrames,
				limit ?? TimeSpan.FromSeconds(10),
				cancellationToken).ConfigureAwait(false);
			if (result.ExitCode != 0)
			{
				Logger.Log(Logger.Level.Warning, $"FFmpeg could not decode the frames around {targetMs} ms (exit {result.ExitCode}).");
				return null;
			}

			var times = FfmpegProcessRunner.ParseShowInfoTimesMs(result.StandardError);
			int count = Math.Min(times.Count, result.StandardOutput.Length / frameBytes);
			if (count == 0) return null;
			var frames = new ReferenceFrame[count];
			for (int i = 0; i < count; i++)
			{
				frames[i] = new ReferenceFrame(startMs + times[i], result.StandardOutput.AsSpan(i * frameBytes, frameBytes).ToArray());
			}
			return new ExactFrameReferences(width, height, frames) { StartMs = startMs };
		}
	}
}
