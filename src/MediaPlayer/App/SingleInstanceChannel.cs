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

		private readonly CancellationTokenSource _cts = new();
		private readonly Task _listener;

		private SingleInstanceChannel(string pipeName, Action<IReadOnlyList<string>> onPaths)
		{
			_listener = Task.Run(() => ListenAsync(pipeName, onPaths, _cts.Token));
		}

		/// <summary>Starts listening; <paramref name="onPaths"/> runs on a worker thread for every launch
		/// that is forwarded here (with an empty list when the launch had no arguments).</summary>
		public static SingleInstanceChannel Listen(string pipeName, Action<IReadOnlyList<string>> onPaths) =>
			new(pipeName, onPaths);

		/// <summary>Sends <paramref name="paths"/> (made absolute against this process's working directory)
		/// to the running instance. Returns false when no instance answered within <paramref name="timeout"/>.</summary>
		public static bool TrySend(string pipeName, IReadOnlyList<string> paths, TimeSpan timeout)
		{
			try
			{
				using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
				client.Connect((int)timeout.TotalMilliseconds);
				using var writer = new StreamWriter(client, new UTF8Encoding(false));
				foreach (var path in paths)
				{
					if (TryGetFullPath(path, out var fullPath))
					{
						writer.WriteLine(fullPath);
					}
				}
				writer.Flush();
				return true;
			}
			catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Warning, $"Could not reach the running instance: {ex.Message}");
				return false;
			}
		}

		private static async Task ListenAsync(string pipeName, Action<IReadOnlyList<string>> onPaths, CancellationToken ct)
		{
			while (!ct.IsCancellationRequested)
			{
				try
				{
					await using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
						PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
					await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

					using var reader = new StreamReader(server, Encoding.UTF8);
					var paths = new List<string>();
					string? line;
					while (paths.Count < MaxPaths && (line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
					{
						if (line.Length > 0 && line.Length <= MaxPathLength)
						{
							paths.Add(line);
						}
					}
					onPaths(paths);
				}
				catch (OperationCanceledException)
				{
					return;
				}
				catch (IOException ex)
				{
					Logger.Log(Logger.Level.Warning, $"Single-instance pipe error: {ex.Message}");
				}
			}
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
