using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	/// <summary>Lets a second launch (for example "Open with" from Explorer) hand its file paths to the
	/// running instance instead of starting another player. The pipe accepts only the current user.</summary>
	internal sealed class SingleInstanceChannel : IDisposable
	{
		private const int MaxPaths = 10_000;
		private const int MaxPathLength = 32_767;
		internal const int MaxTotalCharacters = 2 * 1024 * 1024; // ~4 MB UTF-16 worst-case cap (App1-B12)
		internal static readonly TimeSpan DefaultConnectionReadTimeout = TimeSpan.FromSeconds(10);

		private readonly CancellationTokenSource _cts = new();
		private readonly Task _listener;

		private SingleInstanceChannel(string pipeName, Action<IReadOnlyList<string>> onPaths, TimeSpan? readTimeout = null)
		{
			// Create the first server pipe and arm WaitForConnectionAsync synchronously before Listen()
			// returns so immediate TrySend() calls never race against Task.Run startup.
			var initialServer = CreateServer(pipeName);
			var initialWaitTask = initialServer.WaitForConnectionAsync(_cts.Token);
			var effectiveTimeout = readTimeout ?? DefaultConnectionReadTimeout;
			_listener = Task.Run(() => ListenAsync(pipeName, initialServer, initialWaitTask, onPaths, effectiveTimeout, _cts.Token));
		}

		/// <summary>Starts listening; <paramref name="onPaths"/> runs on a worker thread for every launch
		/// that is forwarded here (with an empty list when the launch had no arguments).</summary>
		public static SingleInstanceChannel Listen(string pipeName, Action<IReadOnlyList<string>> onPaths) =>
			new(pipeName, onPaths);

		internal static SingleInstanceChannel ListenForTests(
			string pipeName,
			Action<IReadOnlyList<string>> onPaths,
			TimeSpan readTimeout) =>
			new(pipeName, onPaths, readTimeout);

		private static NamedPipeServerStream CreateServer(string pipeName) =>
			new(pipeName, PipeDirection.In, 1,
				PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

		/// <summary>Sends <paramref name="paths"/> (made absolute against this process's working directory)
		/// to the running instance. Returns false when no instance answered within <paramref name="timeout"/>.</summary>
		public static bool TrySend(string pipeName, IReadOnlyList<string> paths, TimeSpan timeout)
		{
			try
			{
				using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
				client.Connect((int)timeout.TotalMilliseconds);
				using var writer = new StreamWriter(client, new UTF8Encoding(false));
				int written = 0;
				foreach (var path in paths)
				{
					if (TryGetFullPath(path, out var fullPath))
					{
						writer.WriteLine(fullPath);
						written++;
					}
				}
				if (written == 0)
				{
					// Always send a single empty-line wake frame so an argument-less launch never triggers a
					// 0-byte disconnect race (ERROR_PIPE_NOT_CONNECTED) on Windows named pipes.
					writer.WriteLine();
				}
				writer.Flush();
				client.WaitForPipeDrain();
				return true;
			}
			catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Warning, $"Could not reach the running instance: {ex.Message}");
				return false;
			}
		}

		private static async Task ListenAsync(
			string pipeName,
			NamedPipeServerStream? initialServer,
			Task? initialWaitTask,
			Action<IReadOnlyList<string>> onPaths,
			TimeSpan connectionReadTimeout,
			CancellationToken ct)
		{
			NamedPipeServerStream? nextServer = initialServer;
			Task? nextWaitTask = initialWaitTask;
			while (!ct.IsCancellationRequested)
			{
				NamedPipeServerStream? server = null;
				try
				{
					server = nextServer ?? CreateServer(pipeName);
					var waitTask = nextWaitTask ?? server.WaitForConnectionAsync(ct);
					nextServer = null;
					nextWaitTask = null;
					await waitTask.ConfigureAwait(false);

					using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
					readTimeoutCts.CancelAfter(connectionReadTimeout);

					using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
					List<string> paths;
					try
					{
						paths = await ReadBoundedLinesAsync(reader, MaxPaths, MaxPathLength, MaxTotalCharacters, readTimeoutCts.Token).ConfigureAwait(false);
					}
					catch (OperationCanceledException) when (!ct.IsCancellationRequested)
					{
						Logger.Log(Logger.Level.Warning, $"Single-instance pipe read timed out after {connectionReadTimeout.TotalSeconds:F1}s; closing stalled client.");
						continue;
					}

					try
					{
						onPaths(paths);
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						Logger.Log(Logger.Level.Warning, $"Single-instance callback error: {ex.Message}");
					}
				}
				catch (OperationCanceledException)
				{
					return;
				}
				catch (IOException ex)
				{
					Logger.Log(Logger.Level.Warning, $"Single-instance pipe error: {ex.Message}");
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Warning, $"Single-instance listener unexpected error: {ex.Message}");
				}
				finally
				{
					if (server != null)
					{
						await server.DisposeAsync().ConfigureAwait(false);
					}
				}
			}

			if (nextServer != null)
			{
				await nextServer.DisposeAsync().ConfigureAwait(false);
			}
		}

		/// <summary>
		/// Reads newline-delimited strings using a fixed character buffer with per-line, line-count, and
		/// total-character bounds so a malicious sender cannot force unbounded memory allocation.
		/// Overlong lines are discarded and reading stops once <paramref name="maxTotalCharacters"/> is reached.
		/// </summary>
		internal static async Task<List<string>> ReadBoundedLinesAsync(
			TextReader reader,
			int maxLines,
			int maxLineLength,
			CancellationToken ct) =>
			await ReadBoundedLinesAsync(reader, maxLines, maxLineLength, MaxTotalCharacters, ct).ConfigureAwait(false);

		internal static async Task<List<string>> ReadBoundedLinesAsync(
			TextReader reader,
			int maxLines,
			int maxLineLength,
			int maxTotalCharacters,
			CancellationToken ct)
		{
			var results = new List<string>();
			var chunk = new char[4096];
			var current = new StringBuilder(256);
			bool discardingLine = false;
			int totalRead = 0;
			int retainedChars = 0;

			int read;
			while ((read = await reader.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false)) > 0)
			{
				for (int i = 0; i < read; i++)
				{
					if (++totalRead > maxTotalCharacters)
					{
						return results;
					}

					char ch = chunk[i];
					if (ch == '\r') continue;
					if (ch == '\n')
					{
						if (!discardingLine && current.Length > 0 && results.Count < maxLines && retainedChars + current.Length <= maxTotalCharacters)
						{
							results.Add(current.ToString());
							retainedChars += current.Length;
						}
						current.Clear();
						discardingLine = false;
						if (results.Count >= maxLines || retainedChars >= maxTotalCharacters) return results;
						continue;
					}

					if (discardingLine) continue;
					if (current.Length >= maxLineLength)
					{
						current.Clear();
						discardingLine = true;
					}
					else
					{
						current.Append(ch);
					}
				}
			}

			if (!discardingLine && current.Length > 0 && results.Count < maxLines && retainedChars + current.Length <= maxTotalCharacters)
			{
				results.Add(current.ToString());
			}
			return results;
		}

		private static bool TryGetFullPath(string path, out string fullPath)
		{
			try
			{
				fullPath = Path.GetFullPath(path);
				return true;
			}
			catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
			{
				fullPath = string.Empty;
				return false;
			}
		}

		public void Dispose()
		{
			_cts.Cancel();
			try { _listener.Wait(TimeSpan.FromSeconds(1)); }
			catch (AggregateException) { }
			_cts.Dispose();
		}
	}
}
