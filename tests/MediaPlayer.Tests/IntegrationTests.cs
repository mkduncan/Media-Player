using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using MediaPlayer;

namespace MediaPlayer.Tests
{
	public class IntegrationTests : IDisposable
	{
		private readonly string _testDbPath;
		private readonly PlaylistDatabase _playlistDb;

		public IntegrationTests()
		{
			_testDbPath = Path.Combine(Path.GetTempPath(), $"TestPlaylist_{Guid.NewGuid()}.db");
			_playlistDb = new PlaylistDatabase(_testDbPath);
		}

		public void Dispose()
		{
			_playlistDb?.Dispose();
			if (File.Exists(_testDbPath))
			{
				try { File.Delete(_testDbPath); } catch { }
			}
			GC.SuppressFinalize(this);
		}

		[Fact]
		public async Task PlaylistDatabaseHappyPathE2E()
		{
			// Arrange
			var fileInfo = new VideoFileInfo
			{
				FilePath = @"C:\Videos\test_video.mp4",
				Filename = "test_video.mp4",
				Directory = @"C:\Videos",
				DurationMs = 120000
			};

			// Act: Insert
			bool inserted = await _playlistDb.UpsertFileAsync(fileInfo);
			Assert.True(inserted);

			// Act: Retrieve
			var retrieved = await _playlistDb.GetFileAsync(fileInfo.FilePath);

			// Assert
			Assert.NotNull(retrieved);
			Assert.Equal(fileInfo.FilePath, retrieved.FilePath);
			Assert.Equal(fileInfo.Filename, retrieved.Filename);
			Assert.Equal(fileInfo.DurationMs, retrieved.DurationMs);

			// Act: Search
			var searchResults = await _playlistDb.SearchFilesAsync("test_video");
			
			// Assert
			Assert.Single(searchResults);
			Assert.Equal(fileInfo.FilePath, searchResults[0].FilePath);

			// Act: Delete
			await _playlistDb.DeleteFileAsync(fileInfo.FilePath);
			
			// Assert: Verify Deletion
			var deleted = await _playlistDb.GetFileAsync(fileInfo.FilePath);
			Assert.Null(deleted);
		}

		[Fact]
		public async Task UpsertFileAsync_WhenDisposed_ReturnsFalse()
		{
			var path = Path.Combine(Path.GetTempPath(), $"DisposedPlaylist_{Guid.NewGuid()}.db");
			var db = new PlaylistDatabase(path);
			var info = new VideoFileInfo
			{
				FilePath = @"C:\Videos\disposed_test.mp4",
				Filename = "disposed_test.mp4",
				Directory = @"C:\Videos",
				DurationMs = 1000
			};
			db.Dispose();
			bool result = await db.UpsertFileAsync(info);
			Assert.False(result);
			try { File.Delete(path); } catch { }
		}

		[Fact]
		public async Task UpsertFilesAsync_BatchOfThree_AllSucceed()
		{
			var files = new List<VideoFileInfo>
			{
				new() { FilePath = @"C:\Videos\batch1.mp4", Filename = "batch1.mp4", Directory = @"C:\Videos", DurationMs = 1000 },
				new() { FilePath = @"C:\Videos\batch2.mp4", Filename = "batch2.mp4", Directory = @"C:\Videos", DurationMs = 2000 },
				new() { FilePath = @"C:\Videos\batch3.mp4", Filename = "batch3.mp4", Directory = @"C:\Videos", DurationMs = 3000 }
			};

			var (succeeded, failed) = await _playlistDb.UpsertFilesAsync(files);

			Assert.Equal(3, succeeded);
			Assert.Equal(0, failed);
			foreach (var file in files)
			{
				var retrieved = await _playlistDb.GetFileAsync(file.FilePath);
				Assert.NotNull(retrieved);
				Assert.Equal(file.DurationMs, retrieved.DurationMs);
			}
		}

		[Fact]
		public async Task UpsertFilesAsync_WhenDisposed_AllFail()
		{
			var path = Path.Combine(Path.GetTempPath(), $"DisposedBatchPlaylist_{Guid.NewGuid()}.db");
			var db = new PlaylistDatabase(path);
			db.Dispose();
			var files = new List<VideoFileInfo>
			{
				new() { FilePath = @"C:\Videos\disposed_batch.mp4", Filename = "disposed_batch.mp4", Directory = @"C:\Videos", DurationMs = 1000 }
			};
			var (succeeded, failed) = await db.UpsertFilesAsync(files);
			Assert.Equal(0, succeeded);
			Assert.Equal(1, failed);
			try { File.Delete(path); } catch { }
		}
	}
}
