using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	/// <summary>
	/// Resolves absolute <c>ffprobe.exe</c> and <c>ffmpeg.exe</c> paths explicitly from absolute local
	/// directories on <c>PATH</c> (or an explicitly configured local directory). Never searches the
	/// current working directory and never reads <c>ffmpeg.config.json</c>.
	/// </summary>
	internal static class FfmpegBinaryResolver
	{
		private static readonly object Sync = new();
		private static bool _initialized;
		private static string? _explicitDirectory;
		private static string? _ffprobePath;
		private static string? _ffmpegPath;

		public static void Initialize(string? explicitDirectory = null)
		{
			lock (Sync)
			{
				if (!string.IsNullOrWhiteSpace(explicitDirectory))
				{
					var fullDir = PathValidator.TryNormalizePath(explicitDirectory, out var norm) &&
						PathValidator.IsLocalAbsolutePath(norm) &&
						Directory.Exists(norm)
						? norm
						: null;
					_explicitDirectory = fullDir;
					_ffprobePath = ResolveBinary("ffprobe.exe", fullDir, Environment.GetEnvironmentVariable("PATH"));
					_ffmpegPath = ResolveBinary("ffmpeg.exe", fullDir, Environment.GetEnvironmentVariable("PATH"));
					_initialized = true;
					return;
				}

				if (_initialized) return;
				var pathEnv = Environment.GetEnvironmentVariable("PATH");
				_ffprobePath = ResolveFromPath("ffprobe.exe", pathEnv);
				_ffmpegPath = ResolveFromPath("ffmpeg.exe", pathEnv);
				_initialized = true;
			}
		}

		public static string? GetFfprobePath()
		{
			Initialize();
			lock (Sync)
			{
				return _ffprobePath;
			}
		}

		public static string? GetFfmpegPath()
		{
			Initialize();
			lock (Sync)
			{
				return _ffmpegPath;
			}
		}

		internal static void ResetForTests()
		{
			lock (Sync)
			{
				_initialized = false;
				_explicitDirectory = null;
				_ffprobePath = null;
				_ffmpegPath = null;
			}
		}

		internal static string? ResolveBinary(string executableName, string? explicitDirectory, string? pathEnvironmentValue)
		{
			if (!string.IsNullOrWhiteSpace(explicitDirectory) &&
				PathValidator.TryNormalizePath(explicitDirectory, out var normDir) &&
				PathValidator.IsLocalAbsolutePath(normDir))
			{
				var explicitCandidate = Path.Combine(normDir, executableName);
				if (File.Exists(explicitCandidate))
				{
					return Path.GetFullPath(explicitCandidate);
				}
			}

			return ResolveFromPath(executableName, pathEnvironmentValue);
		}

		/// <summary>
		/// Searches only absolute local directory entries in <paramref name="pathEnvironmentValue"/> for
		/// <paramref name="executableName"/>. Relative entries (including <c>.</c>) and UNC paths are ignored,
		/// and the current working directory is never consulted.
		/// </summary>
		public static string? ResolveFromPath(string executableName, string? pathEnvironmentValue = null)
		{
			if (string.IsNullOrWhiteSpace(executableName)) return null;
			var pathValue = pathEnvironmentValue ?? Environment.GetEnvironmentVariable("PATH");
			if (string.IsNullOrWhiteSpace(pathValue)) return null;

			foreach (var rawSegment in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
			{
				var segment = rawSegment.Trim().Trim('"').Trim();
				if (segment.Length == 0) continue;
				if (!Path.IsPathFullyQualified(segment)) continue;
				if (!PathValidator.IsLocalAbsolutePath(segment)) continue;

				try
				{
					var candidate = Path.Combine(segment, executableName);
					if (File.Exists(candidate))
					{
						return Path.GetFullPath(candidate);
					}
				}
				catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
				{
					// Skip malformed or inaccessible PATH segments.
				}
			}

			return null;
		}
	}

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
			IEnumerable<string> arguments,
			TimeSpan timeout,
			CancellationToken cancellationToken,
			string? workingDirectory = null) =>
			RunAsync(executablePath, arguments, timeout, cancellationToken, workingDirectory, onProcessStarted: null);

		internal static Task<ProcessRunResult> RunAsync(
			string executablePath,
			IEnumerable<string> arguments,
			TimeSpan timeout,
			CancellationToken cancellationToken,
			string? workingDirectory,
			Action<int>? onProcessStarted)
		{
			var startInfo = CreateStartInfo(executablePath, workingDirectory);
			foreach (var argument in arguments)
			{
				startInfo.ArgumentList.Add(argument);
			}
			return RunCoreAsync(startInfo, timeout, cancellationToken, onProcessStarted);
		}

		/// <summary>
		/// Runs a process that writes its progress to standard output. <paramref name="onOutputLine"/> gets each line
		/// and returns true when the line shows progress, which restarts <paramref name="stallTimeout"/>.
		/// </summary>
		internal static Task<ProcessRunResult> RunWithProgressAsync(
			string executablePath,
			IEnumerable<string> arguments,
			TimeSpan stallTimeout,
			Func<string, bool> onOutputLine,
			CancellationToken cancellationToken)
		{
			var startInfo = CreateStartInfo(executablePath, workingDirectory: null);
			foreach (var argument in arguments)
			{
				startInfo.ArgumentList.Add(argument);
			}
			return RunCoreAsync(startInfo, stallTimeout, cancellationToken, onOutputLine: onOutputLine);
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
			CancellationToken cancellationToken,
			Action<int>? onProcessStarted = null,
			Func<string, bool>? onOutputLine = null)
		{
			cancellationToken.ThrowIfCancellationRequested();
			using var process = new Process { StartInfo = startInfo };

			if (!process.Start())
			{
				throw new InvalidOperationException($"Failed to start process: {startInfo.FileName}");
			}

			int pid = process.Id;
			onProcessStarted?.Invoke(pid);
			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(timeout);
			var stdoutTask = onOutputLine == null
				? process.StandardOutput.ReadToEndAsync(cancellationToken)
				: ReadLinesAsync();
			var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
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

			async Task<string> ReadLinesAsync()
			{
				while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
				{
					if (onOutputLine(line) && !timeoutCts.IsCancellationRequested)
					{
						timeoutCts.CancelAfter(timeout);
					}
				}
				return string.Empty;
			}
		}

		public readonly record struct ProcessBytesResult(int ExitCode, byte[] StandardOutput, string StandardError);

		/// <summary>
		/// Runs a process that writes binary data to standard output. When it writes more than <paramref name="maxOutputBytes"/>,
		/// that is an error, or, with <paramref name="keepsBeginning"/>, the process is ended and so much of it is returned.
		/// </summary>
		internal static async Task<ProcessBytesResult> RunForBytesAsync(
			string executablePath,
			IEnumerable<string> arguments,
			long maxOutputBytes,
			TimeSpan timeout,
			CancellationToken cancellationToken,
			ProcessPriorityClass? priorityClass = null,
			Action<int>? onProcessStarted = null,
			bool keepsBeginning = false)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var startInfo = CreateStartInfo(executablePath, workingDirectory: null);
			startInfo.StandardOutputEncoding = null;
			foreach (var argument in arguments)
			{
				startInfo.ArgumentList.Add(argument);
			}
			using var process = new Process { StartInfo = startInfo };
			if (!process.Start())
			{
				throw new InvalidOperationException($"Failed to start process: {executablePath}");
			}

			if (priorityClass.HasValue)
			{
				try
				{
					process.PriorityClass = priorityClass.Value;
				}
				catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
				{
					// Process may already have exited before priority could be lowered.
				}
			}

			int pid = process.Id;
			onProcessStarted?.Invoke(pid);
			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(timeout);
			try
			{
				var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
				using var output = new MemoryStream();
				var buffer = new byte[81_920];
				int read;
				while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false)) > 0)
				{
					if (output.Length + read > maxOutputBytes)
					{
						if (keepsBeginning)
						{
							output.Write(buffer, 0, (int)(maxOutputBytes - output.Length));
							TryKillProcess(pid);
							break;
						}
						throw new InvalidDataException($"{Path.GetFileName(executablePath)} wrote more than {maxOutputBytes} bytes.");
					}
					output.Write(buffer, 0, read);
				}
				await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
				return new ProcessBytesResult(process.ExitCode, output.ToArray(), await stderrTask.ConfigureAwait(false));
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				TryKillProcess(pid);
				throw new TimeoutException($"Process timed out after {timeout.TotalSeconds:F0}s: {Path.GetFileName(executablePath)}");
			}
			catch
			{
				TryKillProcess(pid);
				throw;
			}
		}

		/// <summary>Reads the frame times that FFmpeg's <c>showinfo</c> filter logs, in milliseconds with their fractions.</summary>
		internal static IReadOnlyList<double> ParseShowInfoTimesMs(string log)
		{
			var result = new List<double>();
			using var reader = new StringReader(log);
			while (reader.ReadLine() is { } line)
			{
				if (!line.StartsWith("[Parsed_showinfo", StringComparison.Ordinal)) continue;
				int idx = line.IndexOf(" pts_time:", StringComparison.Ordinal);
				if (idx < 0) continue;
				var span = line.AsSpan(idx + " pts_time:".Length).TrimStart();
				int end = span.IndexOf(' ');
				if (end > 0) span = span[..end];
				if (double.TryParse(span, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds))
				{
					result.Add(seconds * 1000.0);
				}
			}
			return result;
		}

		public static async Task<MediaProbeResult> AnalyseMediaAsync(string filePath, CancellationToken cancellationToken)
		{
			var binary = FfmpegBinaryResolver.GetFfprobePath();
			if (string.IsNullOrWhiteSpace(binary) || !File.Exists(binary))
			{
				throw new FileNotFoundException("ffprobe.exe was not found on PATH.", "ffprobe.exe");
			}

			var arguments = new[]
			{
				"-loglevel", "error",
				"-print_format", "json",
				"-show_format",
				"-show_streams",
				filePath
			};
			var result = await RunAsync(
				binary,
				arguments,
				TimeSpan.FromSeconds(Constants.FFmpegTimeoutSeconds),
				cancellationToken,
				workingDirectory: null).ConfigureAwait(false);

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
			var binary = FfmpegBinaryResolver.GetFfmpegPath();
			if (string.IsNullOrWhiteSpace(binary) || !File.Exists(binary))
			{
				throw new FileNotFoundException("ffmpeg.exe was not found on PATH.", "ffmpeg.exe");
			}

			var result = await RunAsync(
				binary,
				arguments,
				timeout,
				cancellationToken,
				workingDirectory).ConfigureAwait(false);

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
		/// Computes a duration-scaled target frame budget so long videos (30 min, 3 h) are sampled across
		/// their entire duration rather than starving after a fixed short-clip cap.
		/// </summary>
		internal static int ComputeTargetFrameBudget(long durationMs, int baseMaxFrames)
		{
			int floor = Math.Clamp(baseMaxFrames, 4, 300);
			if (durationMs <= 0)
			{
				return floor;
			}

			double durationSec = durationMs / 1000.0;
			int durationScaled = durationSec <= 120.0
				? floor
				: (int)Math.Ceiling(durationSec / 10.0);
			return Math.Clamp(Math.Max(floor, durationScaled), floor, 300);
		}

		/// <summary>
		/// Computes burst-grouped anchor timestamps across the full video duration so the last requested
		/// timestamp reaches at least 95% of <paramref name="durationMs"/> and each anchor yields a short
		/// consecutive burst of frames for within-shot IoU tracklet building.
		/// </summary>
		internal static IReadOnlyList<long> ComputeBurstAnchorTimestampsMs(
			long durationMs,
			int targetFrames,
			int burstLength = 3,
			long burstStepMs = 350)
		{
			if (durationMs <= 0 || targetFrames <= 0)
			{
				return Array.Empty<long>();
			}

			int effectiveBurst = Math.Clamp(burstLength, 1, 5);
			int anchorCount = Math.Max(2, (int)Math.Ceiling(targetFrames / (double)effectiveBurst));
			long burstSpanMs = Math.Max(0, (effectiveBurst - 1) * burstStepMs);

			long startMs = durationMs >= 4000 ? 500 : 0;
			long maxTailMargin = Math.Max(burstSpanMs + 250, (long)Math.Floor(durationMs * 0.02));
			long endMs = Math.Max(startMs, durationMs - maxTailMargin);
			long minEndMs = (long)Math.Ceiling(durationMs * 0.96);
			if (durationMs >= 10_000 && endMs < minEndMs)
			{
				endMs = Math.Min(Math.Max(0, durationMs - 200), minEndMs);
			}

			if (endMs <= startMs)
			{
				return new[] { startMs };
			}

			var anchors = new List<long>(anchorCount);
			for (int i = 0; i < anchorCount; i++)
			{
				double frac = anchorCount == 1 ? 0.0 : i / (double)(anchorCount - 1);
				long ts = startMs + (long)Math.Round(frac * (endMs - startMs));
				if (anchors.Count == 0 || ts > anchors[^1])
				{
					anchors.Add(ts);
				}
			}

			return anchors;
		}

		/// <summary>
		/// Builds fast input-seeking FFmpeg arguments to extract a short consecutive burst of
		/// <paramref name="burstFrames"/> distinct frames starting at <paramref name="seekTimestampMs"/>.
		/// Uses <c>-copyts</c> with <c>select='eq(n,0)+gte(t-prev_selected_t,...)'</c> and <c>-fps_mode vfr</c>
		/// so low-FPS videos are never frame-duplicated and exact source <c>pts_time</c> values can be logged
		/// when <paramref name="metadataFileName"/> is supplied.
		/// </summary>
		internal static IReadOnlyList<string> BuildSeekBurstArguments(
			string videoPath,
			long seekTimestampMs,
			int burstFrames,
			double burstStepSeconds,
			int maxWidth,
			string outputPattern,
			MediaProbeResult? probe = null,
			bool disableHdrToneMap = false,
			string? metadataFileName = null)
		{
			int clampedBurst = Math.Clamp(burstFrames, 1, 5);
			double clampedStep = Math.Clamp(burstStepSeconds, 0.15, 1.0);
			double seekSec = Math.Max(0.0, seekTimestampMs / 1000.0);
			int clampedWidth = Math.Clamp(maxWidth, 64, 1920);
			string stepText = clampedStep.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

			string selectAndMeta = string.IsNullOrWhiteSpace(metadataFileName)
				? $"select='eq(n,0)+gte(t-prev_selected_t,{stepText})'"
				: $"select='eq(n,0)+gte(t-prev_selected_t,{stepText})',metadata=mode=add:key=mp_burst:value=1,metadata=mode=print:file={metadataFileName}";

			string geometryPrefix = $"{selectAndMeta},scale=trunc(iw*sar/2)*2:ih,setsar=1,scale='min({clampedWidth},iw)':-2";
			string filter;
			if (!disableHdrToneMap && probe is { IsHdr: true })
			{
				var transferIn = string.Equals(probe.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase)
					? "arib-std-b67"
					: "smpte2084";
				var rangeIn = string.Equals(probe.ColorRange, "pc", StringComparison.OrdinalIgnoreCase)
					? "pc"
					: "tv";
				filter = $"{geometryPrefix}," +
					$"zscale=tin={transferIn}:pin=bt2020:min=bt2020nc:rin={rangeIn}:t=linear:npl=100," +
					"format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0," +
					"zscale=t=bt709:m=bt709:r=pc,format=rgb24";
			}
			else
			{
				filter = $"{geometryPrefix},scale=in_range=auto:out_range=full,format=rgb24";
			}

			return new[]
			{
				"-hide_banner",
				"-loglevel", "error",
				"-nostdin",
				"-ss", seekSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
				"-i", videoPath,
				"-copyts",
				"-an", "-sn", "-dn",
				"-vf", filter,
				"-fps_mode", "vfr",
				"-frames:v", clampedBurst.ToString(System.Globalization.CultureInfo.InvariantCulture),
				outputPattern
			};
		}

		/// <summary>
		/// Builds a whole-video seek-and-burst extraction plan spanning the full duration of
		/// <paramref name="videoPath"/> with duration-scaled frame budgets and guaranteed >=95% coverage.
		/// </summary>
		internal static IReadOnlyList<(long AnchorTimestampMs, IReadOnlyList<string> Arguments)> BuildSeekBurstPlanArguments(
			string videoPath,
			long durationMs,
			int baseMaxFrames,
			int maxWidth,
			string outputDirectory,
			int burstLength = 3,
			long burstStepMs = 350,
			MediaProbeResult? probe = null,
			bool disableHdrToneMap = false)
		{
			int targetFrames = ComputeTargetFrameBudget(durationMs, baseMaxFrames);
			var anchors = ComputeBurstAnchorTimestampsMs(durationMs, targetFrames, burstLength, burstStepMs);
			var plan = new List<(long AnchorTimestampMs, IReadOnlyList<string> Arguments)>(anchors.Count);
			double stepSec = burstStepMs / 1000.0;

			for (int i = 0; i < anchors.Count; i++)
			{
				var pattern = Path.Combine(outputDirectory, $"burst_{i:D4}_%02d.bmp");
				var metaFile = $"burst_{i:D4}_pts.txt";
				var args = BuildSeekBurstArguments(
					videoPath,
					anchors[i],
					burstLength,
					stepSec,
					maxWidth,
					pattern,
					probe,
					disableHdrToneMap,
					metadataFileName: metaFile);
				plan.Add((anchors[i], args));
			}

			return plan;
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
			var intervalText = Math.Clamp(baseIntervalSeconds, 0.5, 3600.0)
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
		/// Builds safe <c>ArgumentList</c> tokens for adaptive scene-change + sparse-static frame sampling
		/// scaled to the full duration without a 12 s interval cap.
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
			var targetBudget = durationMs > 0
				? ComputeTargetFrameBudget(durationMs, maxCandidateFrames)
				: Math.Clamp(maxCandidateFrames, 1, 300);
			var clampedFrames = Math.Clamp(Math.Max(maxCandidateFrames, targetBudget), 1, 360);
			double durationSec = durationMs > 0 ? durationMs / 1000.0 : 0.0;
			double baseInterval = durationSec > 0
				? Math.Max(0.75, durationSec / Math.Max(4.0, clampedFrames * 0.55))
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
			var clampedFrames = Math.Clamp(maxFrames, 1, 300);
			int targetFrames;
			double fps;

			if (durationMs > 0)
			{
				var durationSeconds = durationMs / 1000.0;
				targetFrames = durationSeconds <= 2.0
					? Math.Min(clampedFrames, 4)
					: Math.Clamp(ComputeTargetFrameBudget(durationMs, clampedFrames), 4, clampedFrames);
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
