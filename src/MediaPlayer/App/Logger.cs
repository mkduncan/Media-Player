using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	public readonly struct LoggerOptions
	{
		public LoggerOptions(string logFilePath, long maxFileSizeBytes, int maxEntriesPerSecond)
		{
			LogFilePath = logFilePath;
			MaxFileSizeBytes = maxFileSizeBytes;
			MaxEntriesPerSecond = maxEntriesPerSecond;
		}

		public string LogFilePath { get; }
		public long MaxFileSizeBytes { get; }
		public int MaxEntriesPerSecond { get; }
	}

	public static class Logger
	{
		public enum Level { Trace, Debug, Info, Warning, Error, Critical }

		private static readonly object SyncLock = new();
		private static StreamWriter? _logWriter;
		private static string _logFilePath = "app.log";
		private static long _maxFileSize = Constants.DefaultMaxLogFileSize;
		private static int _maxEntriesPerSecond = Constants.MaxLogEntriesPerSecond;
		private static bool _initialized;
		private static bool _fileLoggingEnabled;
		private static Mutex? _processMutex;
		private static bool _isRotating;
		private static Task? _rotationTask;
		private static long _windowStartSeconds;
		private static int _windowCount;
		private static int _suppressedCount;

		public static void Initialize(string logFilePath = "app.log", long maxFileSize = Constants.DefaultMaxLogFileSize, int maxEntriesPerSecond = Constants.MaxLogEntriesPerSecond)
		{
			Initialize(new LoggerOptions(logFilePath, maxFileSize, maxEntriesPerSecond));
		}

		public static void Initialize(LoggerOptions options)
		{
			lock (SyncLock)
			{
				_logFilePath = string.IsNullOrWhiteSpace(options.LogFilePath) ? "app.log" : options.LogFilePath;
				_maxFileSize = Math.Max(1, options.MaxFileSizeBytes);
				_maxEntriesPerSecond = Math.Max(1, options.MaxEntriesPerSecond);
				_windowStartSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
				_windowCount = 0;
				_suppressedCount = 0;
				_initialized = true;
				_fileLoggingEnabled = false;
				DisposeWriterNoLock();
				DisposeMutexNoLock();

				try
				{
					var mutexName = BuildStableMutexName(_logFilePath);
					try
					{
						_processMutex = new Mutex(false, $"Global\\{mutexName}");
					}
					catch
					{
						_processMutex = new Mutex(false, $"Local\\{mutexName}");
					}
					_logWriter = new StreamWriter(_logFilePath, append: true, Encoding.UTF8) { AutoFlush = true };
					_fileLoggingEnabled = true;
				}
				catch (Exception ex)
				{
					_fileLoggingEnabled = false;
					Console.Error.WriteLine($"Logger initialization failed, falling back to console-only: {ex.Message}");
				}
			}
			Log(Level.Info, "Logger initialized");
		}

		public static void Log(Level level, string message,
			[System.Runtime.CompilerServices.CallerFilePath] string filePath = "",
			[System.Runtime.CompilerServices.CallerLineNumber] int lineNumber = 0,
			[System.Runtime.CompilerServices.CallerMemberName] string memberName = "")
		{
			if (!_initialized) return;
			var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
			var fileName = Path.GetFileName(filePath);
			var logEntry = $"{timestamp} [{level}] {fileName}:{lineNumber} ({memberName}) {message}";

			bool suppressed = false;
			lock (SyncLock)
			{
				var currentSecond = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
				if (currentSecond != _windowStartSeconds)
				{
					if (_suppressedCount > 0)
					{
						WriteConsole($"{timestamp} [Warning] Logger suppressed {_suppressedCount} messages in the previous second");
						WriteFile($"{timestamp} [Warning] Logger suppressed {_suppressedCount} messages in the previous second");
					}
					_windowStartSeconds = currentSecond;
					_windowCount = 0;
					_suppressedCount = 0;
				}
				// Errors are always written: the rate limit exists to stop chatty debug output, not failures.
				if (_windowCount >= _maxEntriesPerSecond && level < Level.Error)
				{
					_suppressedCount++;
					suppressed = true;
				}
				else
				{
					_windowCount++;
				}

				if (!suppressed)
				{
					WriteConsole(logEntry, level);
					WriteFile(logEntry);
				}
			}
		}

		private static void WriteConsole(string logEntry, Level level = Level.Info)
		{
			Console.WriteLine(logEntry);
			if (level >= Level.Warning)
			{
				Console.Error.WriteLine(logEntry);
			}
		}

		private static void WriteFile(string logEntry)
		{
			if (!_fileLoggingEnabled) return;
			try
			{
				if (_isRotating) return;
				if (_logWriter == null)
				{
					_logWriter = new StreamWriter(_logFilePath, append: true, Encoding.UTF8) { AutoFlush = true };
				}
				_logWriter.WriteLine(logEntry);
				if (_logWriter.BaseStream.Length > _maxFileSize)
				{
					QueueRotation();
				}
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"Failed to write log: {ex.Message}");
			}
		}

		private static void QueueRotation()
		{
			if (_isRotating) return;
			_isRotating = true;
			var writerToClose = _logWriter;
			_logWriter = null;
			_rotationTask = Task.Run(() => RotateLogFile(writerToClose));
		}

		private static void RotateLogFile(StreamWriter? writerToClose)
		{
			bool mutexAcquired = false;
			try
			{
				if (_processMutex != null)
				{
					try
					{
						mutexAcquired = _processMutex.WaitOne(TimeSpan.FromSeconds(5), exitContext: false);
					}
					catch (AbandonedMutexException)
					{
						mutexAcquired = true;
					}
				}

				try { writerToClose?.Flush(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to flush log writer: {ex.Message}"); }
				try { writerToClose?.Close(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to close log writer: {ex.Message}"); }
				try { writerToClose?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to dispose log writer: {ex.Message}"); }

				var backupPath = _logFilePath + ".old";
				for (int attempt = 0; attempt < 3; attempt++)
				{
					try
					{
						if (File.Exists(backupPath)) File.Delete(backupPath);
						if (File.Exists(_logFilePath)) File.Move(_logFilePath, backupPath);
						break;
					}
					catch (IOException) when (attempt < 2)
					{
						Thread.Sleep(100);
					}
				}
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"Failed to rotate log: {ex.Message}");
			}
			finally
			{
				try
				{
					lock (SyncLock)
					{
						if (_fileLoggingEnabled)
						{
							_logWriter = new StreamWriter(_logFilePath, append: true, Encoding.UTF8) { AutoFlush = true };
						}
						_isRotating = false;
					}
				}
				catch (Exception ex)
				{
					Console.Error.WriteLine($"Failed to reopen log file: {ex.Message}");
				}
				if (mutexAcquired && _processMutex != null)
				{
					try { _processMutex.ReleaseMutex(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to release mutex: {ex.Message}"); }
				}
			}
		}

		internal static Task WaitForRotationForTestsAsync() => _rotationTask ?? Task.CompletedTask;

		public static void Shutdown()
		{
			StreamWriter? writer;
			Mutex? mutex;
			Task? localRotationTask = null;
			lock (SyncLock)
			{
				if (!_initialized)
				{
					return;
				}
				_initialized = false;
				writer = _logWriter;
				mutex = _processMutex;
				localRotationTask = _rotationTask;
				_rotationTask = null;
				_logWriter = null;
				_processMutex = null;
				_fileLoggingEnabled = false;
			}
			localRotationTask?.Wait(TimeSpan.FromSeconds(5));

			try { writer?.Flush(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to flush log writer during shutdown: {ex.Message}"); }
			try { writer?.Close(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to close log writer during shutdown: {ex.Message}"); }
			try { writer?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to dispose log writer during shutdown: {ex.Message}"); }
			try { mutex?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to dispose mutex during shutdown: {ex.Message}"); }
		}

		private static void DisposeWriterNoLock()
		{
			try { _logWriter?.Close(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to close log writer: {ex.Message}"); }
			try { _logWriter?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to dispose log writer: {ex.Message}"); }
			_logWriter = null;
		}

		private static void DisposeMutexNoLock()
		{
			try { _processMutex?.Dispose(); } catch (Exception ex) { Console.Error.WriteLine($"Failed to dispose mutex: {ex.Message}"); }
			_processMutex = null;
		}

		private static string BuildStableMutexName(string logFilePath)
		{
			try
			{
				var normalized = Path.GetFullPath(logFilePath).ToLowerInvariant();
				using var sha = SHA256.Create();
				var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
				return "MediaPlayer_LogRotation_" + Convert.ToHexString(hash);
			}
			catch
			{
				return "MediaPlayer_LogRotation_Fallback";
			}
		}
	}
}
