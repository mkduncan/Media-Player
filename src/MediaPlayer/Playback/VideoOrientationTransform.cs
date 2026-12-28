using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	/// <summary>
	/// The eight dihedral (<c>D4</c>) symmetries of a rectangular video frame, matching the eight
	/// values accepted by LibVLC 3.0.24's <c>transform</c> video filter (identity plus seven filter modes).
	/// </summary>
	internal enum VideoTransform
	{
		/// <summary>Identity: <c>(x, y) -&gt; (x, y)</c>.</summary>
		None = 0,
		/// <summary>90 degrees clockwise: <c>(x, y) -&gt; (-y, x)</c> (LibVLC <c>90</c>).</summary>
		Rotate90 = 1,
		/// <summary>180 degrees: <c>(x, y) -&gt; (-x, -y)</c> (LibVLC <c>180</c>).</summary>
		Rotate180 = 2,
		/// <summary>270 degrees clockwise (90 degrees counter-clockwise): <c>(x, y) -&gt; (y, -x)</c> (LibVLC <c>270</c>).</summary>
		Rotate270 = 3,
		/// <summary>Horizontal mirror: <c>(x, y) -&gt; (-x, y)</c> (LibVLC <c>hflip</c>).</summary>
		HFlip = 4,
		/// <summary>Vertical mirror: <c>(x, y) -&gt; (x, -y)</c> (LibVLC <c>vflip</c>).</summary>
		VFlip = 5,
		/// <summary>Transpose across the main diagonal: <c>(x, y) -&gt; (y, x)</c> (LibVLC <c>transpose</c>).</summary>
		Transpose = 6,
		/// <summary>Transpose across the anti-diagonal: <c>(x, y) -&gt; (-y, -x)</c> (LibVLC <c>antitranspose</c>).</summary>
		AntiTranspose = 7
	}

	/// <summary>
	/// Parses QuickTime/ISO-BMFF <c>displaymatrix</c> metadata from <c>ffprobe</c> and computes the
	/// single LibVLC <c>transform</c> filter required so mirrored and rotated front-camera videos stand
	/// upright with any user-selected <see cref="VideoRotation"/> applied on top.
	/// </summary>
	internal static class VideoOrientationTransform
	{
		private static readonly HashSet<string> DisplayMatrixContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			".mp4",
			".mov",
			".m4v",
			".3gp"
		};

		internal static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(500);

		/// <summary>
		/// True for QuickTime/ISO-BMFF containers whose <c>tkhd</c> display matrix is partially applied
		/// by LibVLC 3.0.24's MP4 demuxer (rotation only, dropping reflections).
		/// </summary>
		public static bool SupportsContainerDisplayMatrix(string? filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath)) return false;
			var ext = Path.GetExtension(filePath);
			return !string.IsNullOrEmpty(ext) && DisplayMatrixContainerExtensions.Contains(ext);
		}

		public static VideoTransform FromUserRotation(VideoRotation rotation) => rotation switch
		{
			VideoRotation.Rotate90 => VideoTransform.Rotate90,
			VideoRotation.Rotate180 => VideoTransform.Rotate180,
			VideoRotation.Rotate270 => VideoTransform.Rotate270,
			_ => VideoTransform.None
		};

		public static bool SwapsAxes(VideoTransform transform) => transform is
			VideoTransform.Rotate90 or
			VideoTransform.Rotate270 or
			VideoTransform.Transpose or
			VideoTransform.AntiTranspose;

		public static string? ToVlcTransformType(VideoTransform transform) => transform switch
		{
			VideoTransform.Rotate90 => "90",
			VideoTransform.Rotate180 => "180",
			VideoTransform.Rotate270 => "270",
			VideoTransform.HFlip => "hflip",
			VideoTransform.VFlip => "vflip",
			VideoTransform.Transpose => "transpose",
			VideoTransform.AntiTranspose => "antitranspose",
			_ => null
		};

		/// <summary>
		/// Returns the FFmpeg <c>-vf</c> expression that reproduces <paramref name="transform"/> on
		/// unrotated (<c>-noautorotate</c>) stored pixels, matching LibVLC's <c>TakeSnapshot</c> output.
		/// </summary>
		public static string? ToFfmpegFilter(VideoTransform transform) => transform switch
		{
			VideoTransform.Rotate90 => "transpose=clock",
			VideoTransform.Rotate180 => "hflip,vflip",
			VideoTransform.Rotate270 => "transpose=cclock",
			VideoTransform.HFlip => "hflip",
			VideoTransform.VFlip => "vflip",
			VideoTransform.Transpose => "transpose=cclock_flip",
			VideoTransform.AntiTranspose => "transpose=clock_flip",
			_ => null
		};

		public static RotateFlipType ToRotateFlipType(VideoTransform transform) => transform switch
		{
			VideoTransform.Rotate90 => RotateFlipType.Rotate90FlipNone,
			VideoTransform.Rotate180 => RotateFlipType.Rotate180FlipNone,
			VideoTransform.Rotate270 => RotateFlipType.Rotate270FlipNone,
			VideoTransform.HFlip => RotateFlipType.RotateNoneFlipX,
			VideoTransform.VFlip => RotateFlipType.RotateNoneFlipY,
			VideoTransform.Transpose => RotateFlipType.Rotate90FlipX,
			VideoTransform.AntiTranspose => RotateFlipType.Rotate270FlipX,
			_ => RotateFlipType.RotateNoneFlipNone
		};

		/// <summary>
		/// Returns what LibVLC 3.0.24's MP4 demuxer applies to the video output for a file whose true
		/// ISO-BMFF display matrix is <paramref name="trueOrientation"/>. Measured in CI against LibVLC
		/// 3.0.24: LibVLC computes only the rotation angle from row 0 <c>(a, b)</c> of the display
		/// matrix and discards the reflection sign.
		/// </summary>
		public static VideoTransform GetVlcMp4DisplayOrientation(VideoTransform trueOrientation) => trueOrientation switch
		{
			VideoTransform.None => VideoTransform.None,
			VideoTransform.Rotate90 => VideoTransform.Rotate90,
			VideoTransform.Rotate180 => VideoTransform.Rotate180,
			VideoTransform.Rotate270 => VideoTransform.Rotate270,
			VideoTransform.HFlip => VideoTransform.Rotate180,
			VideoTransform.VFlip => VideoTransform.None,
			VideoTransform.Transpose => VideoTransform.Rotate90,
			VideoTransform.AntiTranspose => VideoTransform.Rotate270,
			_ => VideoTransform.None
		};

		/// <summary>
		/// Computes the LibVLC <c>--transform-type</c> filter <c>F</c> such that LibVLC's rendered
		/// screen picture <c>vlcApplied o F</c> equals <c>userRotation o trueOrientation</c>.
		/// LibVLC applies the transform filter to stored pixels before applying its own display
		/// orientation, so <c>F = vlcApplied^-1 o userRotation o trueOrientation</c>.
		/// </summary>
		public static VideoTransform ComputeVlcFilter(VideoTransform trueOrientation, VideoRotation userRotation)
		{
			var vlcApplied = GetVlcMp4DisplayOrientation(trueOrientation);
			var user = FromUserRotation(userRotation);
			return Compose(Invert(vlcApplied), Compose(user, trueOrientation));
		}

		/// <summary>
		/// Returns <c>after o before</c> (applies <paramref name="before"/> first, then <paramref name="after"/>).
		/// </summary>
		public static VideoTransform Compose(VideoTransform after, VideoTransform before)
		{
			var (a00, a01, a10, a11) = ToActionMatrix(after);
			var (b00, b01, b10, b11) = ToActionMatrix(before);
			int c00 = (a00 * b00) + (a01 * b10);
			int c01 = (a00 * b01) + (a01 * b11);
			int c10 = (a10 * b00) + (a11 * b10);
			int c11 = (a10 * b01) + (a11 * b11);
			return FromActionMatrix(c00, c01, c10, c11);
		}

		public static VideoTransform Invert(VideoTransform transform) => transform switch
		{
			VideoTransform.Rotate90 => VideoTransform.Rotate270,
			VideoTransform.Rotate270 => VideoTransform.Rotate90,
			_ => transform
		};

		/// <summary>
		/// Parses the 3x3 <c>displaymatrix</c> string emitted by <c>ffprobe</c> into a <see cref="VideoTransform"/>.
		/// QuickTime/ISO-BMFF matrices multiply row vectors <c>(x', y', 1) = (x, y, 1) * [[a, b, u], [c, d, v], [tx, ty, w]]</c>,
		/// giving linear pixel action <c>x' = a*x + c*y</c>, <c>y' = b*x + d*y</c>.
		/// </summary>
		public static VideoTransform? TryParseDisplayMatrix(string? displayMatrixText)
		{
			if (string.IsNullOrWhiteSpace(displayMatrixText)) return null;

			double a = 0, b = 0, c = 0, d = 0;
			int rowsParsed = 0;
			using var reader = new StringReader(displayMatrixText);
			while (reader.ReadLine() is { } rawLine && rowsParsed < 2)
			{
				var line = rawLine.Trim();
				if (line.Length == 0) continue;

				int colon = line.IndexOf(':');
				if (colon >= 0)
				{
					line = line[(colon + 1)..].Trim();
				}

				var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
				if (parts.Length < 2) continue;
				if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var v0) ||
					!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v1) ||
					!double.IsFinite(v0) || !double.IsFinite(v1))
				{
					return null;
				}

				if (rowsParsed == 0)
				{
					a = v0;
					b = v1;
				}
				else
				{
					c = v0;
					d = v1;
				}
				rowsParsed++;
			}

			if (rowsParsed < 2) return null;

			double norm0 = Math.Sqrt((a * a) + (b * b));
			double norm1 = Math.Sqrt((c * c) + (d * d));
			if (norm0 < 1e-6 || norm1 < 1e-6) return null;

			double a0 = a / norm0;
			double b0 = b / norm0;
			double c0 = c / norm1;
			double d0 = d / norm1;

			// Require near-orthogonal, axis-aligned basis vectors.
			if (Math.Abs((a0 * c0) + (b0 * d0)) > 0.1) return null;
			if (!TrySnapUnitAxis(a0, out int ia) ||
				!TrySnapUnitAxis(b0, out int ib) ||
				!TrySnapUnitAxis(c0, out int ic) ||
				!TrySnapUnitAxis(d0, out int id))
			{
				return null;
			}

			int det = (ia * id) - (ib * ic);
			if (det != 1 && det != -1) return null;

			// Action matrix for x' = ia*x + ic*y, y' = ib*x + id*y is [[ia, ic], [ib, id]].
			return FromActionMatrix(ia, ic, ib, id);
		}

		/// <summary>
		/// Extracts the display orientation from an <c>ffprobe</c> JSON video stream object,
		/// preferring the full <c>displaymatrix</c> over the scalar <c>rotation</c> field.
		/// </summary>
		public static VideoTransform ParseStreamOrientation(JsonElement stream)
		{
			int? fallbackRotation = null;

			if (stream.TryGetProperty("side_data_list", out var sideDataList) &&
				sideDataList.ValueKind == JsonValueKind.Array)
			{
				foreach (var item in sideDataList.EnumerateArray())
				{
					if (item.ValueKind != JsonValueKind.Object) continue;
					if (item.TryGetProperty("displaymatrix", out var dmProp) &&
						dmProp.ValueKind == JsonValueKind.String &&
						TryParseDisplayMatrix(dmProp.GetString()) is { } parsed)
					{
						return parsed;
					}

					if (!fallbackRotation.HasValue && item.TryGetProperty("rotation", out var rotProp))
					{
						var text = rotProp.ValueKind == JsonValueKind.String
							? rotProp.GetString()
							: rotProp.GetRawText();
						if (!string.IsNullOrWhiteSpace(text) &&
							double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var deg) &&
							double.IsFinite(deg))
						{
							fallbackRotation = (int)Math.Round(deg);
						}
					}
				}
			}

			if (!fallbackRotation.HasValue &&
				stream.TryGetProperty("tags", out var tags) &&
				tags.ValueKind == JsonValueKind.Object)
			{
				foreach (var prop in tags.EnumerateObject())
				{
					if (!string.Equals(prop.Name, "rotate", StringComparison.OrdinalIgnoreCase)) continue;
					var text = prop.Value.ValueKind == JsonValueKind.String
						? prop.Value.GetString()
						: prop.Value.GetRawText();
					if (!string.IsNullOrWhiteSpace(text) &&
						double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var deg) &&
						double.IsFinite(deg))
					{
						// Container "rotate" tag is clockwise degrees (opposite sign of ffprobe side_data rotation).
						fallbackRotation = -(int)Math.Round(deg);
						break;
					}
				}
			}

			return fallbackRotation.HasValue ? FromFfprobeCounterClockwiseDegrees(fallbackRotation.Value) : VideoTransform.None;
		}

		public static VideoTransform ParseFfprobeJson(string json)
		{
			if (string.IsNullOrWhiteSpace(json)) return VideoTransform.None;
			using var doc = JsonDocument.Parse(json);
			var root = doc.RootElement;
			if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
			{
				return VideoTransform.None;
			}

			foreach (var stream in streams.EnumerateArray())
			{
				if (stream.ValueKind != JsonValueKind.Object) continue;
				if (stream.TryGetProperty("codec_type", out var typeProp) &&
					typeProp.ValueKind == JsonValueKind.String &&
					!string.Equals(typeProp.GetString(), "video", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				return ParseStreamOrientation(stream);
			}

			return VideoTransform.None;
		}

		/// <summary>
		/// Reads the QuickTime/ISO-BMFF display matrix of an MP4, MOV, M4V, or 3GP file with
		/// <c>ffprobe</c> up to <paramref name="timeout"/> (default 0.5 s). Returns
		/// <see cref="VideoTransform.None"/> for other containers, when <c>ffprobe</c> is absent,
		/// or on timeout/error so playback proceeds as in 1.17.0.
		/// </summary>
		public static Task<VideoTransform> ProbeContainerOrientationAsync(
			string? filePath,
			TimeSpan? timeout = null,
			CancellationToken cancellationToken = default) =>
			ProbeContainerOrientationCoreAsync(filePath, FfmpegBinaryResolver.GetFfprobePath(), timeout, cancellationToken);

		internal static async Task<VideoTransform> ProbeContainerOrientationCoreAsync(
			string? filePath,
			string? ffprobePath,
			TimeSpan? timeout = null,
			CancellationToken cancellationToken = default)
		{
			if (!SupportsContainerDisplayMatrix(filePath)) return VideoTransform.None;
			if (!PathValidator.TryGetLocalFilePath(filePath!, out var localPath)) return VideoTransform.None;

			if (string.IsNullOrWhiteSpace(ffprobePath) || !File.Exists(ffprobePath))
			{
				return VideoTransform.None;
			}

			var effectiveTimeout = timeout ?? DefaultProbeTimeout;
			try
			{
				var result = await FfmpegProcessRunner.RunAsync(
					ffprobePath,
					new[]
					{
						"-v", "error",
						"-select_streams", "v:0",
						"-show_entries", "stream=index:stream_side_data=side_data_type,displaymatrix,rotation",
						"-of", "json",
						localPath
					},
					effectiveTimeout,
					cancellationToken).ConfigureAwait(false);

				if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
				{
					return VideoTransform.None;
				}

				return ParseFfprobeJson(result.StandardOutput);
			}
			catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
			{
				Logger.Log(Logger.Level.Debug, $"Display matrix probe skipped for '{Path.GetFileName(localPath)}': {ex.Message}");
				return VideoTransform.None;
			}
		}

		private static VideoTransform FromFfprobeCounterClockwiseDegrees(int ccwDegrees)
		{
			int mod = ((ccwDegrees % 360) + 360) % 360;
			return mod switch
			{
				90 => VideoTransform.Rotate270,
				180 => VideoTransform.Rotate180,
				270 => VideoTransform.Rotate90,
				_ => VideoTransform.None
			};
		}

		private static bool TrySnapUnitAxis(double value, out int snapped)
		{
			if (Math.Abs(value) <= 0.1)
			{
				snapped = 0;
				return true;
			}
			if (Math.Abs(value - 1.0) <= 0.1)
			{
				snapped = 1;
				return true;
			}
			if (Math.Abs(value + 1.0) <= 0.1)
			{
				snapped = -1;
				return true;
			}
			snapped = 0;
			return false;
		}

		private static (int M00, int M01, int M10, int M11) ToActionMatrix(VideoTransform transform) => transform switch
		{
			VideoTransform.Rotate90 => (0, -1, 1, 0),
			VideoTransform.Rotate180 => (-1, 0, 0, -1),
			VideoTransform.Rotate270 => (0, 1, -1, 0),
			VideoTransform.HFlip => (-1, 0, 0, 1),
			VideoTransform.VFlip => (1, 0, 0, -1),
			VideoTransform.Transpose => (0, 1, 1, 0),
			VideoTransform.AntiTranspose => (0, -1, -1, 0),
			_ => (1, 0, 0, 1)
		};

		private static VideoTransform FromActionMatrix(int m00, int m01, int m10, int m11) => (m00, m01, m10, m11) switch
		{
			(1, 0, 0, 1) => VideoTransform.None,
			(0, -1, 1, 0) => VideoTransform.Rotate90,
			(-1, 0, 0, -1) => VideoTransform.Rotate180,
			(0, 1, -1, 0) => VideoTransform.Rotate270,
			(-1, 0, 0, 1) => VideoTransform.HFlip,
			(1, 0, 0, -1) => VideoTransform.VFlip,
			(0, 1, 1, 0) => VideoTransform.Transpose,
			(0, -1, -1, 0) => VideoTransform.AntiTranspose,
			_ => VideoTransform.None
		};
	}
}
