using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public class CacheWipeTests : IDisposable
	{
		private readonly string _root;
		private readonly List<IDisposable> _disposables = new();

		public CacheWipeTests()
		{
			_root = Path.Combine(Path.GetTempPath(), $"CacheWipe_{Guid.NewGuid()}");
			Directory.CreateDirectory(_root);
		}

		public void Dispose()
		{
			foreach (var item in _disposables) item.Dispose();
			try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
			GC.SuppressFinalize(this);
		}

		private PersistentDiskDatabase OpenDatabase(string name)
		{
			var db = PersistentDiskDatabase.CreateIsolatedForTests(Path.Combine(_root, name), _root);
			_disposables.Add(db);
			return db;
		}

		private async Task FillAsync(PersistentDiskDatabase db, string tag)
		{
			var media = Path.Combine(_root, "media");
			Directory.CreateDirectory(media);
			var files = new List<string>();
			for (var i = 0; i < 3; i++)
			{
				var path = Path.Combine(media, $"{tag}{i}.mp4");
				File.WriteAllText(path, "fake");
				files.Add(path);
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = path,
					Filename = Path.GetFileName(path),
					Directory = media,
					LastModified = File.GetLastWriteTimeUtc(path)
				}));
			}
			await db.CacheDirectoryScanAsync(media, files, 0, 12, isComplete: true);
		}

		[Fact]
		public async Task DeleteAllEntries_EmptiesTheDatabaseAndKeepsItUsable()
		{
			var db = OpenDatabase("volume_cache.db");
			await FillAsync(db, "a");
			Assert.Equal((3, 1), Counts(await db.GetCacheStatsAsync()));

			Assert.True(await db.DeleteAllEntriesAsync());

			Assert.Equal((0, 0), Counts(await db.GetCacheStatsAsync()));
			await FillAsync(db, "b");
			Assert.Equal(3, (await db.GetCacheStatsAsync()).totalFiles);
		}

		[Fact]
		public async Task DeleteAllCaches_EmptiesOpenDatabasesAndDeletesEverythingElse()
		{
			var open = OpenDatabase("Fixed_Open_C_cache.db");
			await FillAsync(open, "open");

			// A volume that is not connected this session: its database is closed.
			var closedPath = Path.Combine(_root, "Removable_Closed_E_cache.db");
			using (var closed = PersistentDiskDatabase.CreateIsolatedForTests(closedPath, _root))
			{
				await FillAsync(closed, "closed");
			}
			var orphanJournal = Path.Combine(_root, "Legacy_cache.db-wal");
			File.WriteAllText(orphanJournal, "stale");

			var failed = await PersistentDiskDatabase.DeleteAllCachesAsync(_root, new[] { open }, CancellationToken.None);

			Assert.Equal(0, failed);
			Assert.False(File.Exists(closedPath));
			Assert.False(File.Exists(orphanJournal));
			Assert.All(Directory.GetFiles(_root), file => Assert.StartsWith(Path.Combine(_root, "Fixed_Open_C_cache.db"), file));
			Assert.Equal((0, 0), Counts(await open.GetCacheStatsAsync()));
		}

		[Fact]
		public async Task ThumbnailDeleteAll_RemovesEveryFile()
		{
			var dir = Path.Combine(_root, "thumbnails");
			using var cache = new ThumbnailCache(dir);
			foreach (var name in new[] { "a.png", "b.png", "c.png.partial.png" })
			{
				await File.WriteAllBytesAsync(Path.Combine(dir, name), new byte[64]);
			}
			Assert.Equal((3, 192L), await cache.GetDiskUsageAsync());

			Assert.Equal(0, await cache.DeleteAllAsync());

			Assert.Empty(Directory.GetFiles(dir));
			Assert.Equal((0, 0L), await cache.GetDiskUsageAsync());
		}

		[Fact]
		public async Task ThumbnailDeleteAll_CountsFilesInUseAndDeletesTheRest()
		{
			var dir = Path.Combine(_root, "thumbnails");
			using var cache = new ThumbnailCache(dir);
			var locked = Path.Combine(dir, "locked.png");
			await File.WriteAllBytesAsync(locked, new byte[8]);
			await File.WriteAllBytesAsync(Path.Combine(dir, "free.png"), new byte[8]);

			int failed;
			using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
			{
				failed = await cache.DeleteAllAsync();
			}

			Assert.Equal(1, failed);
			Assert.Equal(new[] { locked }, Directory.GetFiles(dir));
		}

		private static (int files, int directories) Counts((int totalFiles, int validFiles, int directories, long totalSize) stats) =>
			(stats.totalFiles, stats.directories);
	}
}
