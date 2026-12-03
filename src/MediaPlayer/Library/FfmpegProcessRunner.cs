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

		public static async Task RunFfmpegAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
		{
			var options = GlobalFFOptions.Current;
			var binary = GlobalFFOptions.GetFFMpegBinaryPath(options);
			var result = await RunAsync(
				binary,
				arguments,
				TimeSpan.FromSeconds(Constants.FFmpegTimeoutSeconds),
				cancellationToken,
				options.WorkingDirectory).ConfigureAwait(false);

			if (result.ExitCode != 0)
			{
				var message = string.IsNullOrWhiteSpace(result.StandardError)
					? $"ffmpeg exited with code {result.ExitCode}"
					: result.StandardError.Trim();
				throw new InvalidOperationException(message);
			}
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
