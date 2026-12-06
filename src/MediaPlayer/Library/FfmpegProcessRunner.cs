using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FFMpegCore;

namespace MediaPlayer
{
	internal static class FfmpegProcessRunner
	{
		public sealed class ProcessRunResult
		{
			public int ExitCode { get; init; }
			public string StandardOutput { get; init; } = string.Empty;
			public string StandardError { get; init; } = string.Empty;
			public int ProcessId { get; init; }
		}

		public static Task<ProcessRunResult> RunAsync(
			string executablePath,
			string arguments,
			TimeSpan timeout,
			CancellationToken cancellationToken,
			string? workingDirectory = null)
		{
			var startInfo = CreateStartInfo(executablePath, workingDirectory);
			startInfo.Arguments = arguments;
			return RunCoreAsync(startInfo, timeout, cancellationToken);
		}

		public static Task<ProcessRunResult> RunAsync(
			string executablePath,
			IEnumerable<string> arguments,
			TimeSpan timeout,
			CancellationToken cancellationToken,
			string? workingDirectory = null)
		{
			var startInfo = CreateStartInfo(executablePath, workingDirectory);
			foreach (var argument in arguments)
			{
				startInfo.ArgumentList.Add(argument);
			}
			return RunCoreAsync(startInfo, timeout, cancellationToken);
		}

		private static ProcessStartInfo CreateStartInfo(string executablePath, string? workingDirectory) => new()
		{
			FileName = executablePath,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
			WorkingDirectory = workingDirectory ?? string.Empty
		};

		private static async Task<ProcessRunResult> RunCoreAsync(
			ProcessStartInfo startInfo,
			TimeSpan timeout,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			using var process = new Process { StartInfo = startInfo };

			if (!process.Start())
			{
				throw new InvalidOperationException($"Failed to start process: {startInfo.FileName}");
			}

			int pid = process.Id;
			var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
			var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(timeout);
			try
			{
				await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				TryKillProcess(pid);
				throw new TimeoutException($"Process timed out after {timeout.TotalSeconds:F0}s: {Path.GetFileName(startInfo.FileName)}");
			}
			catch (OperationCanceledException)
			{
				TryKillProcess(pid);
				throw;
			}

			return new ProcessRunResult
			{
				ExitCode = process.ExitCode,
				StandardOutput = await stdoutTask.ConfigureAwait(false),
				StandardError = await stderrTask.ConfigureAwait(false),
				ProcessId = pid
			};
		}

		public static async Task<MediaProbeResult> AnalyseMediaAsync(string filePath, CancellationToken cancellationToken)
		{
			var options = GlobalFFOptions.Current;
			var binary = GlobalFFOptions.GetFFProbeBinaryPath(options);
			var arguments = new[]
			{
				"-loglevel", "error",
				"-print_format", "json",
				"-show_format",
				"-show_streams",
				"-show_chapters",
				filePath
			};
			var result = await RunAsync(
				binary,
				arguments,
				TimeSpan.FromSeconds(Constants.FFmpegTimeoutSeconds),
				cancellationToken,
				options.WorkingDirectory).ConfigureAwait(false);

			if (result.ExitCode != 0)
			{
				var message = string.IsNullOrWhiteSpace(result.StandardError)
					? $"ffprobe exited with code {result.ExitCode}"
					: result.StandardError.Trim();
				throw new InvalidOperationException(message);
			}

			return MediaProbeParser.ParseFfprobeJson(result.StandardOutput);
		}

		public static Task RunFfmpegAsync(IEnumerable<string> arguments, CancellationToken cancellationToken) =>
			RunFfmpegAsync(arguments, TimeSpan.FromSeconds(Constants.FFmpegTimeoutSeconds), cancellationToken, workingDirectory: null);

		public static async Task RunFfmpegAsync(
			IEnumerable<string> arguments,
			TimeSpan timeout,
			CancellationToken cancellationToken,
			string? workingDirectory = null)
		{
			var options = GlobalFFOptions.Current;
			var binary = GlobalFFOptions.GetFFMpegBinaryPath(options);
			var result = await RunAsync(
				binary,
				arguments,
				timeout,
				cancellationToken,
				workingDirectory ?? options.WorkingDirectory).ConfigureAwait(false);

			if (result.ExitCode != 0)
			{
				var message = string.IsNullOrWhiteSpace(result.StandardError)
					? $"ffmpeg exited with code {result.ExitCode}"
					: result.StandardError.Trim();
				throw new InvalidOperationException(message);
			}
		}

		/// <summary>
		/// Builds the FFmpeg <c>-vf</c> filter chain for face-scan frame extraction:
		/// handles frame-rate sampling, anamorphic SAR normalization (<c>setsar=1</c>), width clamping,
		/// 10-bit/HDR PQ/HLG tone-mapping to BT.709 SDR via <c>zscale</c> + <c>tonemap=hable</c>, and
		/// limited/full-range YUV to full-range <c>rgb24</c> conversion.
		/// Note: FFmpeg auto-rotates Display Matrix rotation metadata by default before <c>-vf</c>.
		/// </summary>
		internal static string BuildSampleFramesFilter(
			double fps,
			int maxWidth,
			MediaProbeResult? probe = null,
			bool disableHdrToneMap = false)
		{
			var clampedWidth = Math.Clamp(maxWidth, 64, 1920);
			var fpsText = fps.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

			// Normalize anamorphic pixel aspect ratios to square pixels before clamping width.
			var geometryPrefix = $"fps={fpsText},scale=trunc(iw*sar/2)*2:ih,setsar=1,scale='min({clampedWidth},iw)':-2";

			if (!disableHdrToneMap && probe is { IsHdr: true })
			{
				var transferIn = string.Equals(probe.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase)
					? "arib-std-b67"
					: "smpte2084";
				var rangeIn = string.Equals(probe.ColorRange, "pc", StringComparison.OrdinalIgnoreCase)
					? "pc"
					: "tv";
				return $"{geometryPrefix}," +
					$"zscale=tin={transferIn}:pin=bt2020:min=bt2020nc:rin={rangeIn}:t=linear:npl=100," +
					"format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0," +
					"zscale=t=bt709:m=bt709:r=pc,format=rgb24";
			}

			// Preserve full dynamic range for both limited (tv) and full-range (pc / yuvj*) SDR inputs.
			return $"{geometryPrefix},scale=in_range=auto:out_range=full,format=rgb24";
		}

		/// <summary>
		/// Builds an adaptive FFmpeg <c>-vf</c> filter chain that samples around scene changes
		/// (<c>scene &gt; 0.22</c>, spaced at least 0.35s apart) and at a sparse periodic floor in static scenes,
		/// recording exact frame presentation timestamps (<c>pts_time</c>) to <paramref name="metadataFileName"/>.
		/// </summary>
		internal static string BuildAdaptiveSampleFramesFilter(
			double baseIntervalSeconds,
			int maxWidth,
			string metadataFileName,
			MediaProbeResult? probe = null,
			bool disableHdrToneMap = false)
		{
			var clampedWidth = Math.Clamp(maxWidth, 64, 1920);
			var intervalText = Math.Clamp(baseIntervalSeconds, 0.5, 30.0)
				.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

			var geometryAndSelect =
				$"scale=trunc(iw*sar/2)*2:ih,setsar=1,scale='min({clampedWidth},iw)':-2," +
				$"select='eq(n,0)+gt(scene,0.22)*gte(t-prev_selected_t,0.35)+gte(t-prev_selected_t,{intervalText})'," +
				$"metadata=print:file={metadataFileName}";

			if (!disableHdrToneMap && probe is { IsHdr: true })
			{
				var transferIn = string.Equals(probe.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase)
					? "arib-std-b67"
					: "smpte2084";
				var rangeIn = string.Equals(probe.ColorRange, "pc", StringComparison.OrdinalIgnoreCase)
					? "pc"
					: "tv";
				return $"{geometryAndSelect}," +
					$"zscale=tin={transferIn}:pin=bt2020:min=bt2020nc:rin={rangeIn}:t=linear:npl=100," +
					"format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0," +
					"zscale=t=bt709:m=bt709:r=pc,format=rgb24";
			}

			return $"{geometryAndSelect},scale=in_range=auto:out_range=full,format=rgb24";
		}

		/// <summary>
		/// Builds safe <c>ArgumentList</c> tokens for adaptive scene-change + sparse-static frame sampling.
		/// Run with the working directory set to the temp folder so <paramref name="metadataFileName"/> needs no escaping.
		/// </summary>
		internal static IReadOnlyList<string> BuildAdaptiveSampleFramesArguments(
			string videoPath,
			long durationMs,
			int maxCandidateFrames,
			int maxWidth,
			string outputPattern,
			string metadataFileName,
			MediaProbeResult? probe = null,
			bool disableHdrToneMap = false)
		{
			var clampedFrames = Math.Clamp(maxCandidateFrames, 1, 160);
			double baseInterval = durationMs > 0
				? Math.Clamp((durationMs / 1000.0) / Math.Max(4.0, clampedFrames * 0.55), 0.75, 12.0)
				: 3.0;

			var filter = BuildAdaptiveSampleFramesFilter(baseInterval, maxWidth, metadataFileName, probe, disableHdrToneMap);
			return new[]
			{
				"-hide_banner",
				"-loglevel", "error",
				"-nostdin",
				"-i", videoPath,
				"-an", "-sn", "-dn",
				"-vf", filter,
				"-fps_mode", "vfr",
				"-frames:v", clampedFrames.ToString(System.Globalization.CultureInfo.InvariantCulture),
				outputPattern
			};
		}

		/// <summary>Parses <c>pts_time:&lt;seconds&gt;</c> lines emitted by FFmpeg's <c>metadata=print</c> filter into milliseconds.</summary>
		internal static IReadOnlyList<long> ParseMetadataPtsTimesMs(string metadataContent)
		{
			if (string.IsNullOrWhiteSpace(metadataContent))
			{
				return Array.Empty<long>();
			}

			var result = new List<long>();
			using var reader = new StringReader(metadataContent);
			string? line;
			while ((line = reader.ReadLine()) != null)
			{
				int idx = line.IndexOf("pts_time:", StringComparison.OrdinalIgnoreCase);
				if (idx < 0) continue;
				var span = line.AsSpan(idx + "pts_time:".Length).Trim();
				int space = span.IndexOfAny(' ', '\t');
				if (space > 0) span = span[..space];
				if (double.TryParse(span, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
					double.IsFinite(seconds) && seconds >= 0)
				{
					result.Add((long)Math.Round(seconds * 1000.0));
				}
			}

			return result;
		}

		/// <summary>
		/// Builds safe <c>ArgumentList</c> tokens for sampling evenly spaced video frames across a file's duration
		/// without shell interpolation.
		/// </summary>
		public static IReadOnlyList<string> BuildSampleFramesArguments(
			string videoPath,
			long durationMs,
			int maxFrames,
			int maxWidth,
			string outputPattern,
			MediaProbeResult? probe = null,
			bool disableHdrToneMap = false)
		{
			var clampedFrames = Math.Clamp(maxFrames, 1, 120);
			int targetFrames;
			double fps;

			if (durationMs > 0)
			{
				var durationSeconds = durationMs / 1000.0;
				targetFrames = durationSeconds <= 2.0
					? Math.Min(clampedFrames, 4)
					: Math.Clamp((int)Math.Ceiling(durationSeconds / 3.0), 4, clampedFrames);
				fps = targetFrames / Math.Max(0.5, durationSeconds);
			}
			else
			{
				targetFrames = clampedFrames;
				fps = 0.5;
			}

			var filter = BuildSampleFramesFilter(fps, maxWidth, probe, disableHdrToneMap);
			var args = new List<string>(16)
			{
				"-hide_banner",
				"-loglevel", "error",
				"-nostdin",
				"-i", videoPath,
				"-an", "-sn", "-dn",
				"-vf", filter,
				"-frames:v", targetFrames.ToString(System.Globalization.CultureInfo.InvariantCulture)
			};

			if (outputPattern.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
				outputPattern.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
			{
				args.Add("-q:v");
				args.Add("3");
			}

			args.Add(outputPattern);
			return args;
		}

		private static void TryKillProcess(int processId)
		{
			try
			{
				using var process = Process.GetProcessById(processId);
				if (!process.HasExited)
				{
					process.Kill(entireProcessTree: true);
					process.WaitForExit(2000);
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Failed to kill process {processId}: {ex.Message}");
			}
		}
	}
}
