using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using MediaPlayer;

namespace MediaPlayer.Tests
{
	[Collection("Logger")]
	public class NegativeTests : IDisposable
	{
		private readonly string _testLogPath;

		public NegativeTests()
		{
			_testLogPath = Path.Combine(Path.GetTempPath(), $"TestLog_{Guid.NewGuid()}.log");
			Logger.Initialize(_testLogPath);
		}

		public void Dispose()
		{
			Logger.Shutdown();
			if (File.Exists(_testLogPath))
			{
				try { File.Delete(_testLogPath); } catch { }
			}
			GC.SuppressFinalize(this);
		}

		[Fact]
		public async Task MediaScannerGetQuickFileInfoReturnsNullForInvalidFile()
		{
			// Arrange
			var nonExistentPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString() + ".mp4");

			// Act
			// Invoking ScanFilesAsync with non-existent file should gracefully handle and report Error or skip
			// Use a synchronous IProgress<T> so assertions never race ThreadPool callbacks.
			var progressReported = false;
			var progress = new SynchronousProgress<ScanProgress>(p =>
			{
				if (p.Status == ScanStatus.Error || p.Status == ScanStatus.Completed)
				{
					progressReported = true;
				}
			});

			using var scanner = new MediaScanner();
			var results = await scanner.ScanFilesAsync(new[] { nonExistentPath }, progress, CancellationToken.None);

			// Assert
			Assert.Empty(results); // Should safely return empty because file is invalid
			Assert.True(progressReported);
		}

		private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
		{
			public void Report(T value) => onReport(value);
		}

		[Fact]
		public void CsvUtilsEscapeCsvFieldHandlesInjectionAttempts()
		{
			// Arrange
			string maliciousInput = "=cmd|' /C calc'!A0";
			
			// Act
			string escaped = CsvUtils.EscapeCsvField(maliciousInput);
			
			// Assert
			Assert.StartsWith("\"'", escaped);
			Assert.EndsWith("\"", escaped);
		}

		[Fact]
		public void PathValidatorIsDirectorySafeToScanReturnsFalseForSystemDirs()
		{
			// Arrange
			var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
			
			// Act
			var isSafe = PathValidator.IsDirectorySafeToScan(windowsDir);
			
			// Assert
			Assert.False(isSafe);
		}
	}
}
