using System;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using MediaPlayer;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public class DatabaseValidationTests : IDisposable
	{
		private readonly string _testRootDir;
		private readonly string _testDbPath;
		private readonly PersistentDiskDatabase _db;

		public DatabaseValidationTests()
		{
			_testRootDir = Path.Combine(Path.GetTempPath(), $"TestDbRoot_{Guid.NewGuid()}");
			Directory.CreateDirectory(_testRootDir);
			_testDbPath = Path.Combine(_testRootDir, "cache.db");
			_db = PersistentDiskDatabase.CreateIsolatedForTests(_testDbPath, _testRootDir);
		}

		public void Dispose()
		{
			_db?.Dispose();
			if (File.Exists(_testDbPath))
			{
				try { File.Delete(_testDbPath); } catch { }
			}
			if (Directory.Exists(_testRootDir))
			{
				try { Directory.Delete(_testRootDir, true); } catch { }
			}
			GC.SuppressFinalize(this);
		}

		[Fact]
		public async Task QueryTableAsyncWithValidTableNameSucceeds()
		{
			// Act
			var result = await _db.QueryTableAsync("MediaCache", "", 10);

			// Assert
			Assert.NotNull(result);
			Assert.IsType<DataTable>(result);
			Assert.True(result.Columns.Count > 0);
		}

		[Fact]
		public async Task QueryTableAsyncWithInvalidTableNameThrowsArgumentException()
		{
			// Arrange
			var invalidTableName = "MediaCache; DROP TABLE MediaCache;";

			// Act & Assert
			var exception = await Assert.ThrowsAsync<ArgumentException>(() => _db.QueryTableAsync(invalidTableName));
			Assert.Contains("Invalid table name", exception.Message);
		}

		[Fact]
		public async Task ExportTableAsyncWithInvalidTableNameThrowsArgumentException()
		{
			// Arrange
			var invalidTableName = "MediaCache UNION SELECT * FROM sqlite_master";
			var tempExportPath = Path.Combine(Path.GetTempPath(), "export.csv");

			// Act & Assert
			var exception = await Assert.ThrowsAsync<ArgumentException>(() => 
				_db.ExportTableAsync(invalidTableName, "", tempExportPath, CancellationToken.None));
			
			Assert.Contains("Invalid table name", exception.Message);
		}
		
		[Fact]
		public async Task GetTableStatsAsyncWithInvalidTableNameThrowsArgumentException()
		{
			// Arrange
			var invalidTableName = "NonExistentTable";

			// Act & Assert
			var exception = await Assert.ThrowsAsync<ArgumentException>(() => 
				_db.GetTableStatsAsync(invalidTableName));
			
			Assert.Contains("Invalid table name", exception.Message);
		}

		[Fact]
		public async Task UpsertFileAsync_WhenDisposed_ReturnsFalse()
		{
			var root = Path.Combine(Path.GetTempPath(), $"DisposedDiskRoot_{Guid.NewGuid()}");
			Directory.CreateDirectory(root);
			var dbPath = Path.Combine(root, "cache.db");
			var db = PersistentDiskDatabase.CreateIsolatedForTests(dbPath, root);
			var info = new VideoFileInfo
			{
				FilePath = Path.Combine(root, "disposed.mp4"),
				Filename = "disposed.mp4",
				Directory = root,
				DurationMs = 1000
			};
			db.Dispose();
			bool result = await db.UpsertFileAsync(info);
			Assert.False(result);
			try { Directory.Delete(root, true); } catch { }
		}

		[Fact]
		public async Task PersistentDiskDatabase_CorruptFile_RecoversAutomatically()
		{
			var root = Path.Combine(Path.GetTempPath(), $"CorruptDiskRoot_{Guid.NewGuid():N}");
			Directory.CreateDirectory(root);
			var dbPath = Path.Combine(root, "corrupt_cache.db");
			try
			{
				await File.WriteAllTextAsync(dbPath, "corrupted non-sqlite contents");
				using var db = PersistentDiskDatabase.CreateIsolatedForTests(dbPath, root);
				var media = Path.Combine(root, "clip.mp4");
				await File.WriteAllTextAsync(media, "demo");
				var info = new VideoFileInfo
				{
					FilePath = media,
					Filename = "clip.mp4",
					Directory = root,
					DurationMs = 4200,
					LastModified = File.GetLastWriteTimeUtc(media)
				};
				Assert.True(await db.UpsertFileAsync(info));
				var cached = await db.GetCachedFileAsync(media);
				Assert.NotNull(cached);
				Assert.Equal(4200, cached.DurationMs);
				Assert.Contains(Directory.GetFiles(root), f => Path.GetFileName(f).StartsWith("corrupt_cache.db.corrupt.", StringComparison.OrdinalIgnoreCase));
			}
			finally
			{
				try { Directory.Delete(root, true); } catch { }
			}
		}
	}
}
