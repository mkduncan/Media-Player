using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	internal enum ClipVideoEncoderChoice
	{
		None,
		Libx264,
		Libx265,
		H264Mf
	}

	internal sealed record ClipKeyframePlan(
		string SourceFilePath,
		long RequestedStartMs,
		long RequestedEndMs,
		long ActualStartMs,
		double ActualStartSeconds,
		double FrameDurationMs,
		bool HasExactKeyframeInfo,
		string OutputExtension,
		bool ContainerChanged,
		MediaProbeResult? Probe,
		double? ActualStartDtsSeconds = null,
		bool CanFollowAnotherCopy = false);

	internal sealed record ClipExportResult(
		bool Succeeded,
		string? OutputPath,
		long ActualStartMs,
		long EndMs,
		bool Reencoded,
		string Message);

	/// <summary>A range that waits in the dialog of Save Clip to be saved together with others.</summary>
	internal sealed record ClipToSave(ClipKeyframePlan Plan, bool ExactStart);

	/// <summary>How far saving several clips has come: this percentage of clip <c>Number</c> of <c>Count</c>.</summary>
	internal readonly record struct ClipListProgress(int Number, int Count, int Percent);

	internal sealed record ClipListResult(bool Succeeded, int Saved, string Message);

	/// <summary>
	/// Saves the marked A-B portion of a video as its own file via FFmpeg stream copy (default)
	/// or video re-encoding with exact start while copying audio and subtitle streams.
	/// Never modifies the original file and leaves no partial output on cancel or failure.
	/// </summary>
	internal static class ClipExporter
	{
		private static readonly HashSet<string> PreservedContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			".mp4", ".m4v", ".mov", ".mkv"
		};

		private static readonly HashSet<string> RefusedExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			// Raw elementary video streams
			".yuv", ".y4m", ".mjpeg", ".h264", ".h265", ".hevc", ".265", ".264",
			".vc1", ".av1", ".vp8", ".vp9", ".m1v", ".m2v", ".raw", ".ivf",
			// Picture and animated-image formats
			".webp", ".gif", ".apng", ".heif", ".heic", ".avif",
			".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"
		};

		private static readonly HashSet<string> RefusedFormatTokens = new(StringComparer.OrdinalIgnoreCase)
		{
			"gif", "webp_pipe", "png_pipe", "jpeg_pipe", "bmp_pipe", "tiff_pipe",
			"image2", "image2pipe", "apng", "mjpeg", "rawvideo", "yuv4mpegpipe",
			"h264", "hevc", "vc1", "ivf", "mpegvideo", "m4v"
		};

		private static readonly HashSet<string> RefusedVideoCodecs = new(StringComparer.OrdinalIgnoreCase)
		{
			"gif", "webp", "apng", "png", "bmp", "tiff"
		};

		private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
		private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);
		private static readonly ConcurrentDictionary<string, IReadOnlySet<string>> EncoderCache = new(StringComparer.OrdinalIgnoreCase);

		/// <summary>Optional test hook to supply available FFmpeg video encoders without invoking ffmpeg.exe.</summary>
		internal static Func<string, CancellationToken, Task<IReadOnlySet<string>>>? EncoderProbeOverrideForTests { get; set; }

		/// <summary>Diagnostic summary of the most recent first-picture verification, for test assertions.</summary>
		internal static string? LastVerifyDetailsForTests { get; private set; }

		internal static bool IsPreservedContainer(string filePath) =>
			PreservedContainerExtensions.Contains(Path.GetExtension(filePath));

		internal static bool IsUnsupportedExtension(string filePath)
		{
			var ext = Path.GetExtension(filePath);
			return string.IsNullOrWhiteSpace(ext) || RefusedExtensions.Contains(ext);
		}

		internal static bool IsUnsupportedProbe(MediaProbeResult? probe)
		{
			if (probe == null) return false;
			if (!string.IsNullOrWhiteSpace(probe.VideoCodec) && RefusedVideoCodecs.Contains(probe.VideoCodec.Trim()))
			{
				return true;
			}
			if (!string.IsNullOrWhiteSpace(probe.FormatName))
			{
				var tokens = probe.FormatName
					.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				if (tokens.Length > 0 && tokens.All(t => RefusedFormatTokens.Contains(t)))
				{
					return true;
				}
			}
			return false;
		}

		internal static string ResolveOutputExtension(string sourceFilePath)
		{
			var ext = Path.GetExtension(sourceFilePath);
			return PreservedContainerExtensions.Contains(ext) ? ext.ToLowerInvariant() : ".mkv";
		}

		internal static string BuildDefaultOutputPath(string sourceFilePath)
		{
			var dir = Path.GetDirectoryName(sourceFilePath) ?? string.Empty;
			var stem = Path.GetFileNameWithoutExtension(sourceFilePath);
			var outputExt = ResolveOutputExtension(sourceFilePath);
			return Path.Combine(dir, $"{stem}_clip{outputExt}");
		}

		/// <summary>
		/// The files for <paramref name="count"/> clips in <paramref name="folder"/>, numbered from 1. With
		/// <paramref name="skipExisting"/>, numbers whose file exists are left out.
		/// </summary>
		internal static IReadOnlyList<string> BuildNumberedOutputPaths(string sourceFilePath, string folder, int count, bool skipExisting)
		{
			var stem = Path.GetFileNameWithoutExtension(sourceFilePath);
			var extension = ResolveOutputExtension(sourceFilePath);
			var paths = new List<string>(count);
			for (int number = 1; paths.Count < count; number++)
			{
				var path = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{stem}_clip{number}{extension}"));
				if (!skipExisting || !Path.Exists(path)) paths.Add(path);
			}
			return paths;
		}

		internal static string BuildSaveDialogFilter(string outputExtension)
		{
			return outputExtension.ToLowerInvariant() switch
			{
				".mp4" => UiStrings.Get("SaveClip_FilterMp4"),
				".m4v" => UiStrings.Get("SaveClip_FilterM4v"),
				".mov" => UiStrings.Get("SaveClip_FilterMov"),
				_ => UiStrings.Get("SaveClip_FilterMkv")
			};
		}

		internal static bool IsTenBitVideo(MediaProbeResult? probe)
		{
			if (probe == null) return false;
			if (probe.IsHdr) return true;
			var pixFmt = probe.PixelFormat;
			if (string.IsNullOrWhiteSpace(pixFmt)) return false;
			return pixFmt.Contains("10le", StringComparison.OrdinalIgnoreCase) ||
				pixFmt.Contains("10be", StringComparison.OrdinalIgnoreCase) ||
				pixFmt.Contains("p010", StringComparison.OrdinalIgnoreCase) ||
				pixFmt.Contains("12le", StringComparison.OrdinalIgnoreCase) ||
				pixFmt.Contains("12be", StringComparison.OrdinalIgnoreCase) ||
				pixFmt.Contains("16le", StringComparison.OrdinalIgnoreCase) ||
				pixFmt.Contains("16be", StringComparison.OrdinalIgnoreCase);
		}

		internal static ClipVideoEncoderChoice SelectVideoEncoder(
			MediaProbeResult? probe,
			IReadOnlySet<string> availableEncoders)
		{
			ArgumentNullException.ThrowIfNull(availableEncoders);
			if (IsTenBitVideo(probe))
			{
				if (availableEncoders.Contains("libx265")) return ClipVideoEncoderChoice.Libx265;
				if (availableEncoders.Contains("libx264")) return ClipVideoEncoderChoice.Libx264;
				if (availableEncoders.Contains("h264_mf")) return ClipVideoEncoderChoice.H264Mf;
				return ClipVideoEncoderChoice.None;
			}

			if (availableEncoders.Contains("libx264")) return ClipVideoEncoderChoice.Libx264;
			if (availableEncoders.Contains("h264_mf")) return ClipVideoEncoderChoice.H264Mf;
			return ClipVideoEncoderChoice.None;
		}

		internal static IReadOnlySet<string> ParseAvailableVideoEncoders(string ffmpegEncodersOutput)
		{
			var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (string.IsNullOrWhiteSpace(ffmpegEncodersOutput)) return set;

			using var reader = new StringReader(ffmpegEncodersOutput);
			while (reader.ReadLine() is { } line)
			{
				var trimmed = line.TrimStart();
				// FFmpeg encoder rows start with 6 flags beginning with 'V' for video, followed by whitespace and name.
				if (trimmed.Length < 8 || trimmed[0] != 'V') continue;
				int spaceIdx = trimmed.IndexOf(' ');
				if (spaceIdx < 6) continue;
				var rest = trimmed.AsSpan(spaceIdx).TrimStart();
				int nameEnd = rest.IndexOf(' ');
				var name = (nameEnd > 0 ? rest[..nameEnd] : rest).ToString();
				if (!string.IsNullOrEmpty(name))
				{
					set.Add(name);
				}
			}
			return set;
		}

		internal static async Task<IReadOnlySet<string>> GetAvailableVideoEncodersAsync(
			string ffmpegPath,
			CancellationToken cancellationToken)
		{
			if (EncoderProbeOverrideForTests is { } hook)
			{
				return await hook(ffmpegPath, cancellationToken).ConfigureAwait(false);
			}

			if (EncoderCache.TryGetValue(ffmpegPath, out var cached))
			{
				return cached;
			}

			var result = await FfmpegProcessRunner.RunAsync(
				ffmpegPath,
				new[] { "-hide_banner", "-encoders" },
				ProbeTimeout,
				cancellationToken).ConfigureAwait(false);

			if (result.ExitCode != 0)
			{
				return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			}

			var parsed = ParseAvailableVideoEncoders(result.StandardOutput);
			EncoderCache[ffmpegPath] = parsed;
			return parsed;
		}

		/// <summary>
		/// Probes the source file and locates the video keyframe at or before <paramref name="pointAMs"/>
		/// so the user is shown where a stream-copied clip will actually begin before saving.
		/// </summary>
		internal static async Task<(ClipKeyframePlan? Plan, string? ErrorMessage)> PlanClipAsync(
			string sourceFilePath,
			long pointAMs,
			long pointBMs,
			CancellationToken cancellationToken)
		{
			if (pointAMs < 0 || pointBMs <= pointAMs)
			{
				return (null, UiStrings.Get("Status_SaveClipRequiresAbRange"));
			}
			if (!PathValidator.TryGetLocalFilePath(sourceFilePath, out var normSource) || !File.Exists(normSource))
			{
				return (null, UiStrings.Get("Status_SaveClipSourceMissing"));
			}
			if (IsUnsupportedExtension(normSource))
			{
				return (null, UiStrings.Get("Status_SaveClipUnsupportedFormat"));
			}

			var ffmpegPath = FfmpegBinaryResolver.GetFfmpegPath();
			if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
			{
				return (null, UiStrings.Get("Status_SaveClipMissingFfmpeg"));
			}

			MediaProbeResult? probe = null;
			var ffprobePath = FfmpegBinaryResolver.GetFfprobePath();
			if (!string.IsNullOrWhiteSpace(ffprobePath) && File.Exists(ffprobePath))
			{
				try
				{
					probe = await FfmpegProcessRunner.AnalyseMediaAsync(normSource, cancellationToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Clip probe failed for {normSource}: {ex.Message}");
				}
			}

			if (IsUnsupportedProbe(probe))
			{
				return (null, UiStrings.Get("Status_SaveClipUnsupportedFormat"));
			}

			double frameDurationMs = probe is { FrameRate: > 0.1 and <= 240.0 }
				? 1000.0 / probe.FrameRate
				: 40.0;

			double requestedStartSec = pointAMs / 1000.0;
			double actualStartSec = requestedStartSec;
			double? actualStartDtsSec = null;
			bool hasExactKeyframeInfo = false;
			double formatStartSec = probe?.StartTimeSeconds ?? 0.0;

			if (!string.IsNullOrWhiteSpace(ffprobePath) && File.Exists(ffprobePath))
			{
				var keyframe = await FindPrecedingKeyframePacketAsync(
					ffprobePath,
					normSource,
					requestedStartSec,
					formatStartSec,
					cancellationToken).ConfigureAwait(false);
				if (keyframe.HasValue)
				{
					actualStartSec = Math.Max(0.0, keyframe.Value.PtsSeconds);
					actualStartDtsSec = keyframe.Value.DtsSeconds;
					hasExactKeyframeInfo = true;
				}
			}

			var outputExt = ResolveOutputExtension(normSource);
			var sourceExt = Path.GetExtension(normSource);
			bool containerChanged = !string.Equals(sourceExt, outputExt, StringComparison.OrdinalIgnoreCase);

			var plan = new ClipKeyframePlan(
				SourceFilePath: normSource,
				RequestedStartMs: pointAMs,
				RequestedEndMs: pointBMs,
				ActualStartMs: (long)Math.Round(actualStartSec * 1000.0),
				ActualStartSeconds: actualStartSec,
				FrameDurationMs: frameDurationMs,
				HasExactKeyframeInfo: hasExactKeyframeInfo,
				OutputExtension: outputExt,
				ContainerChanged: containerChanged,
				Probe: probe,
				ActualStartDtsSeconds: actualStartDtsSec);
			return (plan with { CanFollowAnotherCopy = await CanFollowAnotherCopyAsync(ffmpegPath, plan, cancellationToken).ConfigureAwait(false) }, null);
		}

		/// <summary>
		/// Whether a copy from the key frame on can stand behind another one in the same file. A decoder has to forget the
		/// pictures before the key frame there, or it sorts the new ones among them. With H.264 and HEVC only some key frames
		/// (IDR pictures) do that.
		/// </summary>
		private static async Task<bool> CanFollowAnotherCopyAsync(string ffmpegPath, ClipKeyframePlan plan, CancellationToken cancellationToken)
		{
			if (plan.Probe is not { } probe) return false;
			var videos = probe.Streams.Where(s => s.Type == "video" && !s.IsAttachedPicture).ToList();
			if (videos.Count == 0) return true;
			if (videos.Count > 1 || !plan.HasExactKeyframeInfo || probe.DisplayOrientation != VideoTransform.None) return false;
			var idrUnits = videos[0].Codec switch
			{
				"h264" => "5",
				"hevc" => "19-20",
				_ => null
			};
			if (idrUnits == null) return videos[0].Codec is "mpeg1video" or "mpeg2video" or "mpeg4" or "vp8" or "vp9" or "av1" or "mjpeg" or "prores";

			var (inputSeekSec, outputSeekSec) = SeekToKeyframe(plan);
			var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
			if (inputSeekSec > 0.0) args.AddRange(new[] { "-ss", Seconds(inputSeekSec) });
			args.AddRange(new[] { "-i", plan.SourceFilePath });
			if (outputSeekSec > 0.0) args.AddRange(new[] { "-ss", Seconds(outputSeekSec) });
			args.AddRange(new[]
			{
				"-t", Seconds(KeyframeMarginSeconds(plan) + (plan.FrameDurationMs / 2000.0)),
				"-map", "0:V:0", "-c", "copy", "-frames:v", "1",
				"-bsf:v", $"filter_units=pass_types={idrUnits}",
				"-f", videos[0].Codec, "pipe:1"
			});
			try
			{
				var result = await FfmpegProcessRunner.RunForBytesAsync(ffmpegPath, args, maxOutputBytes: 1024, ProbeTimeout, cancellationToken, keepsBeginning: true).ConfigureAwait(false);
				return result.StandardOutput.Length > 0;
			}
			catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
			{
				Logger.Log(Logger.Level.Warning, $"Could not look at the key frame of {plan.SourceFilePath}: {ex.Message}");
				return false;
			}
		}

		private static string Seconds(double seconds) => seconds.ToString("F6", CultureInfo.InvariantCulture);

		private static double KeyframeMarginSeconds(ClipKeyframePlan plan) =>
			Math.Min(0.002, Math.Max(0.0005, (plan.FrameDurationMs / 1000.0) * 0.25));

		/// <summary>
		/// The options <c>-ss</c> before and after the source with which a copy begins at the key frame of the plan.
		/// For stream copy, FFmpeg's output -ss filters by packet DTS (which for B-frame video leads PTS by 1-3 frames),
		/// Matroska cue points may sit seconds before a mid-cluster keyframe, and unindexed containers (such as MPEG-TS) seek
		/// by byte estimate and can overshoot if input -ss is right next to the keyframe. Using a 2-second input lead plus
		/// exact output -ss anchored 2 ms before min(PTS, DTS) seeks fast while guaranteeing the clip starts on the exact
		/// promised keyframe across all containers.
		/// </summary>
		private static (double Input, double Output) SeekToKeyframe(ClipKeyframePlan plan)
		{
			double anchorSec = plan.ActualStartDtsSeconds.HasValue
				? Math.Min(plan.ActualStartSeconds, plan.ActualStartDtsSeconds.Value)
				: plan.ActualStartSeconds;
			double marginSec = KeyframeMarginSeconds(plan);
			double cutStartSec = anchorSec > marginSec ? anchorSec - marginSec : 0.0;
			double inputSeekSec = cutStartSec > 2.0 ? cutStartSec - 2.0 : 0.0;
			return (inputSeekSec, cutStartSec - inputSeekSec);
		}

		/// <summary>
		/// The first time from B on at which a copied video can end: all pictures before it, and no others, are decoded by
		/// then. Behind the last picture it is the time at which that ends.
		/// </summary>
		internal static async Task<double> FindEndOfCopyAsync(string ffprobePath, ClipKeyframePlan plan, CancellationToken cancellationToken)
		{
			double endSec = plan.RequestedEndMs / 1000.0;
			double formatStartSec = plan.Probe?.StartTimeSeconds ?? 0.0;
			double from = Math.Max(0.0, formatStartSec + endSec - 3.0);
			var result = await FfmpegProcessRunner.RunAsync(
				ffprobePath,
				new[]
				{
					"-v", "error",
					"-select_streams", "v:0",
					"-read_intervals", string.Create(CultureInfo.InvariantCulture, $"{from:F3}%{formatStartSec + endSec + 5.0:F3}"),
					"-show_entries", "packet=pts_time,dts_time",
					"-of", "json",
					plan.SourceFilePath
				},
				ProbeTimeout,
				cancellationToken).ConfigureAwait(false);
			if (result.ExitCode != 0) throw new InvalidOperationException($"ffprobe could not read the pictures around B (exit {result.ExitCode}).");
			using var doc = JsonDocument.Parse(result.StandardOutput);
			var times = new List<double>();
			foreach (var packet in doc.RootElement.GetProperty("packets").EnumerateArray())
			{
				if (TryReadPacketTimestampsSeconds(packet, out var pts, out _)) times.Add(pts - formatStartSec);
			}
			return FindEndOfCopy(times, endSec, plan.FrameDurationMs / 1000.0);
		}

		/// <param name="times">The times at which pictures are shown, in the order in which they are decoded.</param>
		/// <param name="endSeconds">B.</param>
		/// <param name="frameSeconds">How long a picture is shown.</param>
		internal static double FindEndOfCopy(IReadOnlyList<double> times, double endSeconds, double frameSeconds)
		{
			const double toleranceSec = 0.0005;
			var earliestAfter = new double[times.Count + 1];
			earliestAfter[times.Count] = double.PositiveInfinity;
			for (int i = times.Count - 1; i >= 0; i--) earliestAfter[i] = Math.Min(times[i], earliestAfter[i + 1]);
			double latest = double.NegativeInfinity;
			for (int i = 0; i < times.Count; i++)
			{
				if (earliestAfter[i] >= endSeconds - toleranceSec && latest < earliestAfter[i]) return earliestAfter[i];
				latest = Math.Max(latest, times[i]);
			}
			return Math.Max(endSeconds, latest + frameSeconds);
		}

		internal static async Task<double?> FindPrecedingKeyframeSecondsAsync(
			string ffprobePath,
			string normSource,
			double targetSeconds,
			CancellationToken cancellationToken)
		{
			var packet = await FindPrecedingKeyframePacketAsync(
				ffprobePath,
				normSource,
				targetSeconds,
				formatStartTimeSeconds: 0.0,
				cancellationToken).ConfigureAwait(false);
			return packet?.PtsSeconds;
		}

		internal static string BuildKeyframeReadInterval(
			double formatStartTimeSeconds,
			double windowStartSeconds,
			double targetSeconds)
		{
			// ffprobe -read_intervals takes absolute stream timestamps and adds relative '+dur' offsets to
			// the actual seek point rather than the requested start. Always pass an explicit absolute end
			// past targetSeconds so an early seek never truncates the window before the nearest keyframe.
			double absStart = Math.Max(0.0, formatStartTimeSeconds + windowStartSeconds);
			double absEnd = Math.Max(absStart + 1.0, formatStartTimeSeconds + targetSeconds + 1.0);
			return string.Create(CultureInfo.InvariantCulture, $"{absStart:F3}%{absEnd:F3}");
		}

		private static async Task<(double PtsSeconds, double? DtsSeconds)?> FindPrecedingKeyframePacketAsync(
			string ffprobePath,
			string normSource,
			double targetSeconds,
			double formatStartTimeSeconds,
			CancellationToken cancellationToken)
		{
			double windowStart = Math.Max(0.0, targetSeconds - 30.0);
			var found = await QueryPrecedingKeyframeInWindowAsync(
				ffprobePath,
				normSource,
				windowStart,
				targetSeconds,
				formatStartTimeSeconds,
				cancellationToken).ConfigureAwait(false);
			if (found.HasValue || windowStart <= 0.0)
			{
				return found;
			}

			// Fallback for unusually long GOPs (> 30 s): inspect from 0 through target.
			return await QueryPrecedingKeyframeInWindowAsync(
				ffprobePath,
				normSource,
				0.0,
				targetSeconds,
				formatStartTimeSeconds,
				cancellationToken).ConfigureAwait(false);
		}

		private static async Task<(double PtsSeconds, double? DtsSeconds)?> QueryPrecedingKeyframeInWindowAsync(
			string ffprobePath,
			string normSource,
			double windowStartSeconds,
			double targetSeconds,
			double formatStartTimeSeconds,
			CancellationToken cancellationToken)
		{
			var interval = BuildKeyframeReadInterval(formatStartTimeSeconds, windowStartSeconds, targetSeconds);

			var args = new[]
			{
				"-v", "error",
				"-select_streams", "v:0",
				"-read_intervals", interval,
				"-show_entries", "format=start_time:packet=pts_time,dts_time,flags",
				"-of", "json",
				normSource
			};

			try
			{
				var result = await FfmpegProcessRunner.RunAsync(
					ffprobePath,
					args,
					ProbeTimeout,
					cancellationToken).ConfigureAwait(false);
				if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
				{
					return null;
				}

				return ParsePrecedingKeyframePacketFromJson(result.StandardOutput, targetSeconds, formatStartTimeSeconds);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException)
			{
				Logger.Log(Logger.Level.Warning, $"Keyframe probe failed for {normSource}: {ex.Message}");
				return null;
			}
		}

		internal static double? ParsePrecedingKeyframeFromJson(string json, double targetSeconds, double formatStartTimeSeconds = 0.0) =>
			ParsePrecedingKeyframePacketFromJson(json, targetSeconds, formatStartTimeSeconds)?.PtsSeconds;

		private static (double PtsSeconds, double? DtsSeconds)? ParsePrecedingKeyframePacketFromJson(
			string json,
			double targetSeconds,
			double fallbackFormatStartSeconds = 0.0)
		{
			using var doc = JsonDocument.Parse(json);
			if (!doc.RootElement.TryGetProperty("packets", out var packets) || packets.ValueKind != JsonValueKind.Array)
			{
				return null;
			}

			double startOffsetSec = fallbackFormatStartSeconds;
			if (doc.RootElement.TryGetProperty("format", out var formatEl) &&
				formatEl.ValueKind == JsonValueKind.Object &&
				TryReadNumericProperty(formatEl, "start_time", out var parsedStartSec))
			{
				startOffsetSec = parsedStartSec;
			}

			(double PtsSeconds, double? DtsSeconds)? bestAtOrBefore = null;
			(double PtsSeconds, double? DtsSeconds)? earliestKeyframe = null;
			const double toleranceSec = 0.0005;

			foreach (var pkt in packets.EnumerateArray())
			{
				if (pkt.ValueKind != JsonValueKind.Object) continue;
				if (!pkt.TryGetProperty("flags", out var flagsProp)) continue;
				var flags = flagsProp.GetString();
				if (string.IsNullOrEmpty(flags) || !flags.Contains('K', StringComparison.Ordinal)) continue;

				if (!TryReadPacketTimestampsSeconds(pkt, out var rawPtsSec, out var rawDtsSec)) continue;
				double ptsSec = rawPtsSec - startOffsetSec;
				double? dtsSec = rawDtsSec.HasValue ? rawDtsSec.Value - startOffsetSec : null;

				if (!earliestKeyframe.HasValue || ptsSec < earliestKeyframe.Value.PtsSeconds)
				{
					earliestKeyframe = (ptsSec, dtsSec);
				}
				if (ptsSec <= targetSeconds + toleranceSec &&
					(!bestAtOrBefore.HasValue || ptsSec > bestAtOrBefore.Value.PtsSeconds))
				{
					bestAtOrBefore = (ptsSec, dtsSec);
				}
			}

			return bestAtOrBefore ?? earliestKeyframe;
		}

		private static bool TryReadPacketTimestampsSeconds(JsonElement packet, out double ptsSeconds, out double? dtsSeconds)
		{
			bool hasPts = TryReadNumericProperty(packet, "pts_time", out var pts);
			bool hasDts = TryReadNumericProperty(packet, "dts_time", out var dts);
			dtsSeconds = hasDts ? dts : null;
			if (hasPts)
			{
				ptsSeconds = pts;
				return true;
			}
			if (hasDts)
			{
				ptsSeconds = dts;
				return true;
			}
			ptsSeconds = 0;
			return false;
		}

		private static bool TryReadNumericProperty(JsonElement packet, string propName, out double seconds)
		{
			if (packet.TryGetProperty(propName, out var prop))
			{
				var text = prop.ValueKind == JsonValueKind.String ? prop.GetString() : prop.GetRawText();
				if (!string.IsNullOrWhiteSpace(text) &&
					double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
					double.IsFinite(parsed))
				{
					seconds = parsed;
					return true;
				}
			}
			seconds = 0;
			return false;
		}

		internal static IReadOnlyList<string> BuildStreamCopyArguments(
			ClipKeyframePlan plan,
			string tempOutPath,
			CopiedStreams streams,
			double? videoEndSeconds = null)
		{
			var args = new List<string>
			{
				"-y",
				"-hide_banner",
				"-loglevel", "error",
				"-nostdin",
				"-nostats",
				"-progress", "pipe:1"
			};

			double endSec = videoEndSeconds ?? plan.RequestedEndMs / 1000.0;
			string? keptPictures = null, keptSound = null;
			if (!plan.HasExactKeyframeInfo)
			{
				// Without an exact keyframe timestamp from ffprobe, rely on demuxer backward keyframe seeking
				// with -noaccurate_seek (never output -ss, which would discard the preceding keyframe).
				double requestedSec = Math.Max(0.0, plan.RequestedStartMs / 1000.0);
				double fallbackDurationSec = Math.Max(0.05, endSec - requestedSec);
				if (requestedSec > 0.0)
				{
					args.Add("-noaccurate_seek");
					args.Add("-ss");
					args.Add(requestedSec.ToString("F6", CultureInfo.InvariantCulture));
				}
				args.Add("-i");
				args.Add(plan.SourceFilePath);
				streams.AddInputs(args, requestedSec, cutSeconds: 0.0);
				args.Add("-t");
				args.Add(fallbackDurationSec.ToString("F6", CultureInfo.InvariantCulture));
			}
			else
			{
				var (inputSeekSec, outputSeekSec) = SeekToKeyframe(plan);
				double cutStartSec = inputSeekSec + outputSeekSec;
				double durationSec = Math.Max(0.05, endSec - cutStartSec);
				if (videoEndSeconds.HasValue)
				{
					// Pictures that are decoded after the key frame but shown before it would step back behind another part.
					double quarter = plan.FrameDurationMs / 4000.0;
					keptPictures = $"noise=drop='lt(pts,{Seconds(plan.ActualStartSeconds - cutStartSec - quarter)}/tb)+gte(pts,{Seconds(endSec - cutStartSec - quarter)}/tb)'";
					// The key frame is decoded before it is shown. Sound from that time would hold the last picture of the part before.
					keptSound = $"noise=drop='lt(pts+duration/2,{Seconds(plan.ActualStartSeconds - cutStartSec)}/tb)'";
				}

				if (inputSeekSec > 0.0)
				{
					args.Add("-ss");
					args.Add(inputSeekSec.ToString("F6", CultureInfo.InvariantCulture));
				}
				args.Add("-i");
				args.Add(plan.SourceFilePath);
				streams.AddInputs(args, inputSeekSec, cutStartSec > 0.0 ? outputSeekSec : 0.0);
				if (cutStartSec > 0.0)
				{
					args.Add("-ss");
					args.Add(outputSeekSec.ToString("F6", CultureInfo.InvariantCulture));
				}
				args.Add("-t");
				args.Add(durationSec.ToString("F6", CultureInfo.InvariantCulture));
			}

			streams.AddStreams(args);
			if (keptPictures != null) args.AddRange(new[] { "-bsf:v", keptPictures });
			if (keptSound != null) args.AddRange(new[] { "-bsf:a", keptSound });
			args.Add("-map_metadata");
			args.Add("0");
			args.Add("-avoid_negative_ts");
			args.Add("make_zero");
			args.Add(tempOutPath);
			return args;
		}

		internal static IReadOnlyList<string> BuildExactStartArguments(
			ClipKeyframePlan plan,
			ClipVideoEncoderChoice encoder,
			string tempOutPath,
			CopiedStreams streams)
		{
			double startSec = plan.RequestedStartMs / 1000.0;
			double durationSec = Math.Max(0.05, (plan.RequestedEndMs - plan.RequestedStartMs) / 1000.0);
			bool isQuickTime = BookmarkChapterExporter.IsQuickTimeContainer(tempOutPath);

			var args = new List<string>
			{
				"-y",
				"-hide_banner",
				"-loglevel", "error",
				"-nostdin",
				"-nostats",
				"-progress", "pipe:1",
				"-ss", startSec.ToString("F6", CultureInfo.InvariantCulture),
				"-i", plan.SourceFilePath
			};
			streams.AddInputs(args, startSec, cutSeconds: 0.0);
			args.Add("-t");
			args.Add(durationSec.ToString("F6", CultureInfo.InvariantCulture));
			streams.AddStreams(args, encodesVideo: true);
			// Without these, the sound from the key frame before A on is copied too, and the clip begins with it.
			args.AddRange(new[] { "-copypriorss:a", "0", "-copypriorss:s", "0" });
			args.AddRange(new[] { "-map_metadata", "0", "-fps_mode", "passthrough" });
			foreach (var video in streams.VideoSpecifiers)
			{
				args.Add($"-c:{video}");
				args.Add(encoder switch
				{
					ClipVideoEncoderChoice.Libx264 => "libx264",
					ClipVideoEncoderChoice.Libx265 => "libx265",
					ClipVideoEncoderChoice.H264Mf => "h264_mf",
					_ => throw new InvalidOperationException($"Unsupported encoder choice: {encoder}")
				});
				if (encoder == ClipVideoEncoderChoice.Libx265 && isQuickTime)
				{
					args.Add($"-tag:{video}");
					args.Add("hvc1");
				}
			}

			switch (encoder)
			{
				case ClipVideoEncoderChoice.Libx264:
					args.Add("-crf");
					args.Add("18");
					args.Add("-preset");
					args.Add("fast");
					args.Add("-pix_fmt");
					args.Add("yuv420p");
					AppendColorTags(args, plan.Probe);
					break;

				case ClipVideoEncoderChoice.Libx265:
					args.Add("-crf");
					args.Add("18");
					args.Add("-preset");
					args.Add("fast");
					args.Add("-x265-params");
					args.Add("log-level=error");
					args.Add("-pix_fmt");
					args.Add(string.IsNullOrWhiteSpace(plan.Probe?.PixelFormat) ? "yuv420p10le" : plan.Probe.PixelFormat);
					AppendColorTags(args, plan.Probe);
					break;

				default:
					args.Add("-pix_fmt");
					args.Add("yuv420p");
					AppendColorTags(args, plan.Probe);
					break;
			}

			args.Add("-avoid_negative_ts");
			args.Add("make_zero");
			args.Add(tempOutPath);
			return args;
		}

		private static void AppendColorTags(List<string> args, MediaProbeResult? probe)
		{
			if (probe == null) return;
			if (!string.IsNullOrWhiteSpace(probe.ColorPrimaries) &&
				!string.Equals(probe.ColorPrimaries, "unknown", StringComparison.OrdinalIgnoreCase))
			{
				args.Add("-color_primaries");
				args.Add(probe.ColorPrimaries);
			}
			if (!string.IsNullOrWhiteSpace(probe.ColorTransfer) &&
				!string.Equals(probe.ColorTransfer, "unknown", StringComparison.OrdinalIgnoreCase))
			{
				args.Add("-color_trc");
				args.Add(probe.ColorTransfer);
			}
			if (!string.IsNullOrWhiteSpace(probe.ColorSpace) &&
				!string.Equals(probe.ColorSpace, "unknown", StringComparison.OrdinalIgnoreCase))
			{
				args.Add("-colorspace");
				args.Add(probe.ColorSpace);
			}
			if (!string.IsNullOrWhiteSpace(probe.ColorRange) &&
				!string.Equals(probe.ColorRange, "unknown", StringComparison.OrdinalIgnoreCase))
			{
				args.Add("-color_range");
				args.Add(probe.ColorRange);
			}
		}

		internal static async Task<ClipExportResult> ExportAsync(
			string sourceFilePath,
			string destinationFilePath,
			long pointAMs,
			long pointBMs,
			bool exactStart,
			CancellationToken cancellationToken,
			IProgress<int>? percentProgress = null,
			ClipKeyframePlan? existingPlan = null)
		{
			if (pointAMs < 0 || pointBMs <= pointAMs)
			{
				return new ClipExportResult(false, null, 0, 0, exactStart, UiStrings.Get("Status_SaveClipRequiresAbRange"));
			}
			if (!PathValidator.TryGetLocalFilePath(sourceFilePath, out var normSource) || !File.Exists(normSource))
			{
				return new ClipExportResult(false, null, 0, 0, exactStart, UiStrings.Get("Status_SaveClipSourceMissing"));
			}
			if (IsUnsupportedExtension(normSource))
			{
				return new ClipExportResult(false, null, 0, 0, exactStart, UiStrings.Get("Status_SaveClipUnsupportedFormat"));
			}
			if (!PathValidator.TryGetLocalFilePath(destinationFilePath, out var normDest))
			{
				return new ClipExportResult(false, null, 0, 0, exactStart, UiStrings.Get("Status_SaveClipInvalidPath"));
			}
			if (BookmarkChapterExporter.PathsReferToSameFile(normSource, normDest))
			{
				return new ClipExportResult(false, null, 0, 0, exactStart, UiStrings.Get("Status_SaveClipSameFile"));
			}

			var destDir = Path.GetDirectoryName(normDest);
			if (string.IsNullOrWhiteSpace(destDir) || !Directory.Exists(destDir))
			{
				return new ClipExportResult(false, null, 0, 0, exactStart, UiStrings.Get("Status_SaveClipInvalidPath"));
			}

			var ffmpegPath = FfmpegBinaryResolver.GetFfmpegPath();
			if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
			{
				return new ClipExportResult(false, null, 0, 0, exactStart, UiStrings.Get("Status_SaveClipMissingFfmpeg"));
			}

			string? tempOutPath = null;
			long expectedStartMs = pointAMs;
			long expectedEndMs = pointBMs;

			try
			{
				ClipKeyframePlan plan;
				if (existingPlan != null &&
					string.Equals(existingPlan.SourceFilePath, normSource, StringComparison.OrdinalIgnoreCase) &&
					existingPlan.RequestedStartMs == pointAMs &&
					existingPlan.RequestedEndMs == pointBMs)
				{
					plan = existingPlan;
				}
				else
				{
					var (computedPlan, planError) = await PlanClipAsync(normSource, pointAMs, pointBMs, cancellationToken).ConfigureAwait(false);
					if (computedPlan == null)
					{
						return new ClipExportResult(false, null, 0, 0, exactStart, planError ?? UiStrings.Get("Status_SaveClipFailed"));
					}
					plan = computedPlan;
				}

				if (IsUnsupportedProbe(plan.Probe))
				{
					return new ClipExportResult(false, null, 0, 0, exactStart, UiStrings.Get("Status_SaveClipUnsupportedFormat"));
				}

				expectedStartMs = exactStart ? plan.RequestedStartMs : plan.ActualStartMs;
				expectedEndMs = plan.RequestedEndMs;

				ClipVideoEncoderChoice encoderChoice = ClipVideoEncoderChoice.None;
				if (exactStart)
				{
					var encoders = await GetAvailableVideoEncodersAsync(ffmpegPath, cancellationToken).ConfigureAwait(false);
					encoderChoice = SelectVideoEncoder(plan.Probe, encoders);
					if (encoderChoice == ClipVideoEncoderChoice.None)
					{
						return new ClipExportResult(false, null, 0, 0, true, UiStrings.Get("Status_SaveClipNoEncoder"));
					}
				}

				var destStem = Path.GetFileNameWithoutExtension(normDest);
				var destExt = Path.GetExtension(normDest);
				if (string.IsNullOrWhiteSpace(destExt))
				{
					destExt = plan.OutputExtension;
					normDest += destExt;
				}
				tempOutPath = Path.Combine(destDir, $"{destStem}.tmp.{Guid.NewGuid():N}{destExt}");
				long expectedDurationMs = Math.Max(50L, expectedEndMs - expectedStartMs);

				var range = RangeOf(plan, exactStart, expectedEndMs / 1000.0);
				using var streams = await CopiedStreams.CreateAsync(ffmpegPath, normSource, plan.Probe, tempOutPath, cancellationToken, range).ConfigureAwait(false);
				var args = exactStart
					? BuildExactStartArguments(plan, encoderChoice, tempOutPath, streams)
					: BuildStreamCopyArguments(plan, tempOutPath, streams);
				if (!await RunToFileAsync(ffmpegPath, args, tempOutPath, expectedDurationMs, percentProgress, cancellationToken).ConfigureAwait(false))
				{
					return new ClipExportResult(false, null, expectedStartMs, expectedEndMs, exactStart, UiStrings.Get("Status_SaveClipFailed"));
				}
				if (!await BeginsAsPromisedAsync(ffmpegPath, plan, exactStart, tempOutPath, cancellationToken).ConfigureAwait(false))
				{
					return new ClipExportResult(false, null, expectedStartMs, expectedEndMs, exactStart, UiStrings.Get("Status_SaveClipStartMismatch"));
				}

				File.Move(tempOutPath, normDest, overwrite: true);
				var message = UiStrings.Format("Status_SaveClipSaved", Path.GetFileName(normDest));
				return new ClipExportResult(true, normDest, expectedStartMs, expectedEndMs, exactStart, message);
			}
			catch (OperationCanceledException)
			{
				return new ClipExportResult(false, null, expectedStartMs, expectedEndMs, exactStart, UiStrings.Get("Status_SaveClipCanceled"));
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
			{
				Logger.Log(Logger.Level.Warning, $"Clip export failed for {normDest}: {ex.Message}");
				return new ClipExportResult(false, null, expectedStartMs, expectedEndMs, exactStart, UiStrings.Get("Status_SaveClipFailed"));
			}
			finally
			{
				if (!string.IsNullOrEmpty(tempOutPath))
				{
					TryDeleteFile(tempOutPath);
				}
			}
		}

		internal static CopiedStreams.Range RangeOf(ClipKeyframePlan plan, bool exactStart, double endSeconds) => new(
			exactStart || !plan.HasExactKeyframeInfo ? plan.RequestedStartMs / 1000.0 : plan.ActualStartSeconds,
			endSeconds);

		/// <summary>Runs FFmpeg. False when it failed or left no file.</summary>
		internal static async Task<bool> RunToFileAsync(
			string ffmpegPath,
			IReadOnlyList<string> args,
			string outputFilePath,
			long durationMs,
			IProgress<int>? percentProgress,
			CancellationToken cancellationToken)
		{
			var progress = new FfmpegProgressReader(durationMs, percentProgress);
			var result = await FfmpegProcessRunner.RunWithProgressAsync(
				ffmpegPath,
				args,
				StallTimeout,
				progress.ReadLine,
				cancellationToken).ConfigureAwait(false);
			if (result.ExitCode != 0)
			{
				var stderr = string.IsNullOrWhiteSpace(result.StandardError)
					? "(no stderr)"
					: result.StandardError.Trim();
				Logger.Log(Logger.Level.Warning, $"Clip export failed for {outputFilePath} (ffmpeg exit {result.ExitCode}): {stderr}");
				return false;
			}
			if (!File.Exists(outputFilePath) || new FileInfo(outputFilePath).Length == 0)
			{
				Logger.Log(Logger.Level.Warning, $"Clip export produced no output file for {outputFilePath}.");
				return false;
			}
			return true;
		}

		/// <summary>Whether the finished clip's first picture matches the source within one frame of what was promised.</summary>
		internal static async Task<bool> BeginsAsPromisedAsync(
			string ffmpegPath,
			ClipKeyframePlan plan,
			bool exactStart,
			string clipPath,
			CancellationToken cancellationToken)
		{
			bool hasVideo = plan.Probe == null || !string.IsNullOrWhiteSpace(plan.Probe.VideoCodec);
			if (!hasVideo || !(exactStart || plan.HasExactKeyframeInfo)) return true;
			var (verified, verifyReason) = await VerifyFirstPictureAsync(
				ffmpegPath,
				plan.SourceFilePath,
				clipPath,
				exactStart ? plan.RequestedStartMs : plan.ActualStartMs,
				plan.FrameDurationMs,
				cancellationToken,
				formatStartTimeSeconds: plan.Probe?.StartTimeSeconds ?? 0.0).ConfigureAwait(false);
			LastVerifyDetailsForTests = verifyReason;
			if (!verified) Logger.Log(Logger.Level.Warning, $"Clip start verification failed for {clipPath}: {verifyReason}");
			return verified;
		}

		/// <summary>
		/// Decodes the first picture of the exported clip and compares it against the source's pictures around
		/// <paramref name="expectedStartMs"/> (auto-rotated identically on both inputs). It has to match one within a frame
		/// of that place at least as well as those farther away. In a still scene they are all alike, and nothing can be told.
		/// </summary>
		internal static async Task<(bool Matched, string Details)> VerifyFirstPictureAsync(
			string ffmpegPath,
			string normSource,
			string clipPath,
			long expectedStartMs,
			double frameDurationMs,
			CancellationToken cancellationToken,
			double formatStartTimeSeconds = 0.0)
		{
			const int size = 64;
			const int frameBytes = size * size;
			const double maxAllowedMad = 18.0;

			var clipRes = await FfmpegProcessRunner.RunForBytesAsync(
				ffmpegPath,
				new[]
				{
					"-hide_banner", "-nostdin", "-loglevel", "error",
					"-i", clipPath,
					"-map", "0:V:0", "-an", "-sn", "-dn",
					"-frames:v", "1",
					"-vf", $"scale={size}:{size}:flags=area,format=gray",
					"-f", "rawvideo", "pipe:1"
				},
				maxOutputBytes: frameBytes * 4L,
				ProbeTimeout,
				cancellationToken).ConfigureAwait(false);

			if (clipRes.ExitCode != 0 || clipRes.StandardOutput.Length < frameBytes)
			{
				return (false, $"Could not decode first picture of clip (exit {clipRes.ExitCode}, bytes={clipRes.StandardOutput.Length}).");
			}

			double safeFrameMs = Math.Clamp(frameDurationMs, 4.0, 250.0);
			long padBeforeMs = Math.Max(500L, (long)Math.Ceiling(safeFrameMs * 12.0));
			long padAfterMs = padBeforeMs;
			long windowStartMs = Math.Max(0L, expectedStartMs - padBeforeMs);
			long windowLenMs = (expectedStartMs - windowStartMs) + padAfterMs;
			int maxFrames = ComputeVerifyReferenceFrameCap(windowLenMs, safeFrameMs);

			var srcRes = await FfmpegProcessRunner.RunForBytesAsync(
				ffmpegPath,
				new[]
				{
					"-hide_banner", "-nostdin", "-nostats", "-loglevel", "info",
					"-ss", (windowStartMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture),
					"-i", normSource,
					"-t", (windowLenMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture),
					"-map", "0:V:0", "-an", "-sn", "-dn",
					"-fps_mode", "passthrough",
					"-frames:v", maxFrames.ToString(CultureInfo.InvariantCulture),
					"-vf", $"scale={size}:{size}:flags=area,format=gray,showinfo=checksum=0",
					"-f", "rawvideo", "pipe:1"
				},
				maxOutputBytes: (long)frameBytes * (maxFrames + 4),
				ProbeTimeout,
				cancellationToken).ConfigureAwait(false);

			var primary = EvaluateReferenceWindow(
				clipRes.StandardOutput,
				srcRes,
				frameBytes,
				expectedStartMs,
				timeOffsetMs: windowStartMs,
				maxAllowedMad);
			if (primary.Matched)
			{
				return primary;
			}

			// Fallback for unindexed containers (such as MPEG-TS) where fast input -ss can overshoot the keyframe:
			// seek 4 seconds earlier with -copyts and trim accurately by absolute container PTS.
			double fallbackInputSeekSec = Math.Max(0.0, (windowStartMs / 1000.0) - 4.0);
			double trimStartAbsSec = Math.Max(0.0, formatStartTimeSeconds + (windowStartMs / 1000.0));
			double trimDurSec = windowLenMs / 1000.0;
			var fallbackArgs = new List<string>
			{
				"-hide_banner", "-nostdin", "-nostats", "-loglevel", "info",
				"-copyts"
			};
			if (fallbackInputSeekSec > 0.0)
			{
				fallbackArgs.Add("-ss");
				fallbackArgs.Add(fallbackInputSeekSec.ToString("F3", CultureInfo.InvariantCulture));
			}
			fallbackArgs.Add("-i");
			fallbackArgs.Add(normSource);
			fallbackArgs.Add("-map");
			fallbackArgs.Add("0:V:0");
			fallbackArgs.Add("-an");
			fallbackArgs.Add("-sn");
			fallbackArgs.Add("-dn");
			fallbackArgs.Add("-fps_mode");
			fallbackArgs.Add("passthrough");
			fallbackArgs.Add("-frames:v");
			fallbackArgs.Add(maxFrames.ToString(CultureInfo.InvariantCulture));
			fallbackArgs.Add("-vf");
			fallbackArgs.Add(string.Create(
				CultureInfo.InvariantCulture,
				$"trim=start={trimStartAbsSec:F3}:duration={trimDurSec:F3},scale={size}:{size}:flags=area,format=gray,showinfo=checksum=0"));
			fallbackArgs.Add("-f");
			fallbackArgs.Add("rawvideo");
			fallbackArgs.Add("pipe:1");

			var fallbackRes = await FfmpegProcessRunner.RunForBytesAsync(
				ffmpegPath,
				fallbackArgs,
				maxOutputBytes: (long)frameBytes * (maxFrames + 4),
				ProbeTimeout,
				cancellationToken).ConfigureAwait(false);

			var fallback = EvaluateReferenceWindow(
				clipRes.StandardOutput,
				fallbackRes,
				frameBytes,
				expectedStartMs,
				timeOffsetMs: -(formatStartTimeSeconds * 1000.0),
				maxAllowedMad);
			if (fallback.Matched)
			{
				return fallback;
			}

			return (false, $"{primary.Details} | fallback: {fallback.Details}");
		}

		private static (bool Matched, string Details) EvaluateReferenceWindow(
			byte[] clipOutput,
			FfmpegProcessRunner.ProcessBytesResult srcRes,
			int frameBytes,
			long expectedStartMs,
			double timeOffsetMs,
			double maxAllowedMad)
		{
			if (srcRes.ExitCode != 0)
			{
				return (false, $"Could not decode source reference window around {expectedStartMs} ms (exit {srcRes.ExitCode}).");
			}

			var clipFirst = clipOutput.AsSpan(0, frameBytes);
			var timesMs = FfmpegProcessRunner.ParseShowInfoTimesMs(srcRes.StandardError);
			int count = Math.Min(timesMs.Count, srcRes.StandardOutput.Length / frameBytes);
			if (count == 0)
			{
				return (false, $"No reference video frames decoded around {expectedStartMs} ms.");
			}

			int closestIdx = 0;
			double closestDelta = double.MaxValue;
			int firstAtOrAfterIdx = count - 1;
			for (int i = 0; i < count; i++)
			{
				double absTimeMs = timeOffsetMs + timesMs[i];
				double delta = Math.Abs(absTimeMs - expectedStartMs);
				if (delta < closestDelta)
				{
					closestDelta = delta;
					closestIdx = i;
				}
				if (absTimeMs >= expectedStartMs - 0.5 && firstAtOrAfterIdx == count - 1)
				{
					firstAtOrAfterIdx = i;
				}
			}

			int minIdx = Math.Max(0, Math.Min(closestIdx, firstAtOrAfterIdx) - 1);
			int maxIdx = Math.Min(count - 1, Math.Max(closestIdx, firstAtOrAfterIdx) + 1);
			double bestAllowedMad = double.MaxValue;
			double bestOtherMad = double.MaxValue;
			int bestOtherIdx = -1;

			for (int i = 0; i < count; i++)
			{
				var candidate = srcRes.StandardOutput.AsSpan(i * frameBytes, frameBytes);
				double mad = MeanAbsoluteDifference(clipFirst, candidate);
				if (i >= minIdx && i <= maxIdx)
				{
					bestAllowedMad = Math.Min(bestAllowedMad, mad);
				}
				else if (mad < bestOtherMad)
				{
					bestOtherMad = mad;
					bestOtherIdx = i;
				}
			}

			// Encoding changes a picture by less than this margin. When another picture fits better by more, the clip begins there.
			if (bestAllowedMad <= maxAllowedMad && bestAllowedMad <= bestOtherMad + 0.5 + 0.1 * bestAllowedMad)
			{
				return (true, $"Matched within 1 frame of {expectedStartMs} ms (MAD={bestAllowedMad:G4}, others {bestOtherMad:G4}).");
			}

			double bestTimeMs = bestOtherIdx >= 0 ? timeOffsetMs + timesMs[bestOtherIdx] : -1;
			double firstFrameMs = timeOffsetMs + timesMs[0];
			double lastFrameMs = timeOffsetMs + timesMs[count - 1];
			return (false, $"First frame did not match within 1 frame of {expectedStartMs} ms (allowedMAD={bestAllowedMad:G4}, bestOtherMAD={bestOtherMad:G4} at {bestTimeMs:F1} ms, window=[{firstFrameMs:F1}..{lastFrameMs:F1}] ms, n={count}).");
		}

		internal static int ComputeVerifyReferenceFrameCap(long windowLenMs, double frameDurationMs)
		{
			double safeFrameMs = Math.Clamp(frameDurationMs, 4.0, 250.0);
			int needed = (int)Math.Ceiling(Math.Max(1L, windowLenMs) / safeFrameMs) + 32;
			return Math.Clamp(needed, 60, 400);
		}

		private static double MeanAbsoluteDifference(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
		{
			long sum = 0;
			for (int i = 0; i < a.Length; i++)
			{
				sum += Math.Abs(a[i] - b[i]);
			}
			return sum / (double)a.Length;
		}

		internal static void TryDeleteFile(string path)
		{
			for (int attemptsLeft = 10; ; attemptsLeft--)
			{
				try
				{
					File.Delete(path);
					return;
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					if (attemptsLeft == 1)
					{
						Logger.Log(Logger.Level.Warning, $"Could not delete temporary clip file {path}: {ex.Message}");
						return;
					}
					Thread.Sleep(50);
				}
			}
		}
	}
}
