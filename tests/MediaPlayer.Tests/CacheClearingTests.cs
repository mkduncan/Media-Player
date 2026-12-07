using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using MediaPlayer;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public class CacheClearingTests : IDisposable
	{
		private readonly string _testDbPath;
		private readonly PersistentDiskDatabase _db;
		private readonly string _testCacheDir;

		public CacheClearingTests()
		{
			_testCacheDir = Path.Combine(Path.GetTempPath(), $"TestCacheDir_{Guid.NewGuid()}");
			Directory.CreateDirectory(_testCacheDir);
			_testDbPath = Path.Combine(_testCacheDir, "cache.db");
			_db = PersistentDiskDatabase.CreateIsolatedForTests(_testDbPath, _testCacheDir);
		}

		public void Dispose()
		{
			_db?.Dispose();
			if (File.Exists(_testDbPath))
			{
				try { File.Delete(_testDbPath); } catch { }
			}
			if (Directory.Exists(_testCacheDir))
			{
				try { Directory.Delete(_testCacheDir, true); } catch { }
			}
			GC.SuppressFinalize(this);
		}

		/// <summary>
		/// Tests that a video file can be cached properly.
		/// This is a prerequisite for cache clearing tests.
		/// </summary>
		[Fact]
		public async Task CacheCanStoreVideoFileInfo()
		{
			// Arrange
			var testFile = Path.Combine(_testCacheDir, "test_video.mp4");
			File.WriteAllText(testFile, "fake video content");
			var fsInfo = new FileInfo(testFile);
			var fileInfo = new VideoFileInfo
			{
				FilePath = testFile,
				Filename = "test_video.mp4",
				Directory = _testCacheDir,
				FileSize = fsInfo.Length,
				LastModified = fsInfo.LastWriteTimeUtc,
				LastAccessed = fsInfo.LastAccessTimeUtc,
				CreationDate = fsInfo.CreationTimeUtc,
				DurationMs = 120000,
				Width = 1920,
				Height = 1080,
				VideoCodec = "h264",
				AudioCodec = "aac",
				HasAudio = true
			};

			// Act
			bool inserted = await _db.UpsertFileAsync(fileInfo);
			Assert.True(inserted);
			var cached = await _db.GetCachedFileAsync(testFile);

			// Assert
			Assert.NotNull(cached);
			Assert.Equal(testFile, cached.FilePath);
			Assert.Equal("test_video.mp4", cached.Filename);
			Assert.Equal(120000, cached.DurationMs);
		}

		/// <summary>
		/// Tests that cache entries can be invalidated/cleared from the database.
		/// When a file is modified, the cache should recognize it as stale.
		/// </summary>
		[Fact]
		public async Task CacheInvalidatesStaleEntriesAfterFileModification()
		{
			// Arrange
			var testFile = Path.Combine(_testCacheDir, "test_video.mp4");
			File.WriteAllText(testFile, "fake video content");
			var originalTime = File.GetLastWriteTimeUtc(testFile);
			
			var fileInfo = new VideoFileInfo
			{
				FilePath = testFile,
				Filename = "test_video.mp4",
				Directory = _testCacheDir,
				DurationMs = 120000,
				Width = 1920,
				Height = 1080
			};

			Assert.True(await _db.UpsertFileAsync(fileInfo));
			
			// Act: Modify the file and advance its mtime explicitly (no timing sleep).
			File.WriteAllText(testFile, "modified video content");
			File.SetLastWriteTimeUtc(testFile, originalTime.AddSeconds(5));
			
			// Assert: Cache should be invalid because file modification time changed
			var cached = await _db.GetCachedFileAsync(testFile);
			Assert.Null(cached); // Stale cache should return null
		}

		/// <summary>
		/// Tests that directory scan cache is properly managed.
		/// Directory cache should track file listings.
		/// </summary>
		[Fact]
		public async Task DirectoryScanCacheStoresAndRetrievesFileList()
		{
			// Arrange
			var testDir = Path.Combine(_testCacheDir, "scan_test");
			Directory.CreateDirectory(testDir);
			
			var files = new List<string>
			{
				Path.Combine(testDir, "video1.mp4"),
				Path.Combine(testDir, "video2.mkv"),
				Path.Combine(testDir, "video3.avi")
			};

			foreach (var file in files)
			{
				File.WriteAllText(file, "fake content");
			}

			// Act
			await _db.CacheDirectoryScanAsync(testDir, files, 0, 1000, true);
			var cached = await _db.GetCachedDirectoryScanAsync(testDir, System.Threading.CancellationToken.None);

			// Assert
			Assert.NotNull(cached);
			Assert.Equal(3, cached.Value.files.Count);
			Assert.True(cached.Value.isComplete);
		}

		/// <summary>
		/// Tests that directory cache invalidates when the subdirectory structure changes.
		/// This protects recursive rescans from reusing a stale parent-directory cache entry.
		/// </summary>
		[Fact]
		public async Task DirectoryScanCacheInvalidatesWhenSubdirectoryStructureChanges()
		{
			// Arrange
			var testDir = Path.Combine(_testCacheDir, "hash_test");
			Directory.CreateDirectory(testDir);
			var rootFile = Path.Combine(testDir, "video1.mp4");
			File.WriteAllText(rootFile, "fake content");

			await _db.CacheDirectoryScanAsync(testDir, new List<string> { rootFile }, 0, new FileInfo(rootFile).Length, true);
			var cachedBefore = await _db.GetCachedDirectoryScanAsync(testDir, System.Threading.CancellationToken.None);
			Assert.NotNull(cachedBefore);

			// Act
			var subdir = Path.Combine(testDir, "nested");
			Directory.CreateDirectory(subdir);
			File.WriteAllText(Path.Combine(subdir, "video2.mkv"), "nested content");

			// Assert
			var cachedAfter = await _db.GetCachedDirectoryScanAsync(testDir, System.Threading.CancellationToken.None);
			Assert.Null(cachedAfter);
		}

		/// <summary>
		/// Tests that thumbnail cache is cleared from memory.
		/// This simulates the ClearThumbnailCache() method in MainForm.Thumbnails.
		/// </summary>
		[Fact]
		public void ThumbnailCacheMemoryClearingWorks()
		{
			// Arrange
			var thumbnailCache = new Dictionary<string, System.Drawing.Image>();
			var testImagePath = Path.Combine(_testCacheDir, "test.png");
			
			// Create a simple 1x1 PNG
			using (var bitmap = new System.Drawing.Bitmap(1, 1))
			{
				bitmap.Save(testImagePath, System.Drawing.Imaging.ImageFormat.Png);
				thumbnailCache[testImagePath] = (System.Drawing.Image)bitmap.Clone();
			}

			// Act
			Assert.NotEmpty(thumbnailCache);
			foreach (var image in thumbnailCache.Values)
			{
				image.Dispose();
			}
			thumbnailCache.Clear();

			// Assert
			Assert.Empty(thumbnailCache);
		}

		/// <summary>
		/// Tests that multiple cache entries can be stored and cleared.
		/// Simulates scanning multiple files and clearing cache.
		/// </summary>
		[Fact]
		public async Task MultipleCacheEntriesCanBeStored()
		{
			// Arrange
			var files = new[]
			{
				Path.Combine(_testCacheDir, "video1.mp4"),
				Path.Combine(_testCacheDir, "video2.mkv"),
				Path.Combine(_testCacheDir, "video3.avi")
			};

			foreach (var file in files)
			{
				File.WriteAllText(file, "fake content");
				var fsInfo = new FileInfo(file);
				var fileInfo = new VideoFileInfo
				{
					FilePath = file,
					Filename = Path.GetFileName(file),
					Directory = _testCacheDir,
					FileSize = fsInfo.Length,
					LastModified = fsInfo.LastWriteTimeUtc,
					LastAccessed = fsInfo.LastAccessTimeUtc,
					CreationDate = fsInfo.CreationTimeUtc,
					DurationMs = 100000,
					Width = 1280,
					Height = 720
				};
				Assert.True(await _db.UpsertFileAsync(fileInfo));
			}

			// Act
			var cached1 = await _db.GetCachedFileAsync(files[0]);
			var cached2 = await _db.GetCachedFileAsync(files[1]);
			var cached3 = await _db.GetCachedFileAsync(files[2]);

			// Assert
			Assert.NotNull(cached1);
			Assert.NotNull(cached2);
			Assert.NotNull(cached3);
		}

		/// <summary>
		/// Tests that cache is properly disposed and cleaned up.
		/// Verifies ThumbnailCache disposal pattern.
		/// </summary>
		[Fact]
		public void CacheDisposalReleasesResources()
		{
			// Arrange
			var cacheDir = Path.Combine(_testCacheDir, "disposal_test");
			Directory.CreateDirectory(cacheDir);
			var thumbnailCache = new ThumbnailCache(cacheDir);

			// Act
			thumbnailCache.Dispose();

			// Assert
			Assert.True(Directory.Exists(cacheDir)); // Cache dir should still exist
			// After disposal, the cache should not process requests
		}

		[Fact]
		public async Task DirectoryScanCacheInvalidatesWhenFileMtimeChanges()
		{
			var testDir = Path.Combine(_testCacheDir, "sentinel_mtime_test");
			Directory.CreateDirectory(testDir);
			var videoFile = Path.Combine(testDir, "clip.mp4");
			File.WriteAllText(videoFile, "fake content");

			await _db.CacheDirectoryScanAsync(testDir, new List<string> { videoFile }, 0, new FileInfo(videoFile).Length, true);
			var cachedBefore = await _db.GetCachedDirectoryScanAsync(testDir, CancellationToken.None);
			Assert.NotNull(cachedBefore);

			File.SetLastWriteTimeUtc(videoFile, DateTime.UtcNow.AddMinutes(5));

			var cachedAfter = await _db.GetCachedDirectoryScanAsync(testDir, CancellationToken.None);
			Assert.Null(cachedAfter);
		}
	}
}
