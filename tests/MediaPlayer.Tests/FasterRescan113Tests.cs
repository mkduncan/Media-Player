using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class FasterRescan113Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try
			{
				if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
			}
			catch
			{
				// Best-effort cleanup for Windows handle latency.
			}
		}

		[Fact]
		public async Task GetCachedFilesBatchAsync_ReturnsValidHits_SkipsModifiedAndMissingFiles()
		{
			var dir = CreateTempDir("batch_cache");
			var dbPath = Path.Combine(dir, "cache.db");
			try
			{
				var hitPath = Path.Combine(dir, "hit.mp4");
				var stalePath = Path.Combine(dir, "stale.mp4");
				var missingPath = Path.Combine(dir, "missing.mp4");
				File.WriteAllBytes(hitPath, new byte[64]);
				File.WriteAllBytes(stalePath, new byte[64]);

				var hitInfo = new FileInfo(hitPath);
				var staleInfo = new FileInfo(stalePath);

				using var db = PersistentDiskDatabase.CreateIsolatedForTests(dbPath, dir);
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = hitPath,
					Filename = hitInfo.Name,
					Extension = hitInfo.Extension,
					Directory = dir,
					FileSize = hitInfo.Length,
					LastModified = hitInfo.LastWriteTimeUtc,
					DurationMs = 15_000,
					VideoCodec = "h264"
				}));
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = stalePath,
					Filename = staleInfo.Name,
					Extension = staleInfo.Extension,
					Directory = dir,
					FileSize = staleInfo.Length,
					LastModified = staleInfo.LastWriteTimeUtc.AddMinutes(-5),
					DurationMs = 20_000,
					VideoCodec = "hevc"
				}));
				Assert.True(await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = missingPath,
					Filename = "missing.mp4",
					Extension = ".mp4",
					Directory = dir,
					FileSize = 64,
					LastModified = DateTime.UtcNow,
					DurationMs = 10_000
				}));

				var knownTimes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
				{
					[hitPath] = hitInfo.LastWriteTimeUtc,
					[stalePath] = staleInfo.LastWriteTimeUtc
				};

				var batch = await db.GetCachedFilesBatchAsync(new[] { hitPath, stalePath, missingPath }, knownTimes);
				Assert.Single(batch);
				Assert.True(batch.ContainsKey(hitPath));
				Assert.Equal(15_000L, batch[hitPath].DurationMs);
				Assert.Equal("h264", batch[hitPath].VideoCodec);
				Assert.False(batch.ContainsKey(stalePath));
				Assert.False(batch.ContainsKey(missingPath));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task ComputeDirectorySentinel_HitsWhenUnchanged_InvalidatesOnFileModification()
		{
			var dir = CreateTempDir("dir_sentinel");
			var dbPath = Path.Combine(dir, "cache.db");
			var mediaDir = Path.Combine(dir, "media");
			Directory.CreateDirectory(mediaDir);
			try
			{
				var f1 = Path.Combine(mediaDir, "a.mp4");
				var f2 = Path.Combine(mediaDir, "b.mp4");
				File.WriteAllBytes(f1, new byte[32]);
				File.WriteAllBytes(f2, new byte[64]);

				using var db = PersistentDiskDatabase.CreateIsolatedForTests(dbPath, mediaDir);
				await db.CacheDirectoryScanAsync(mediaDir, new List<string> { f1, f2 }, 0, 96, isComplete: true);

				var hit = await db.GetCachedDirectoryScanAsync(mediaDir, CancellationToken.None);
				Assert.NotNull(hit);
				Assert.True(hit!.Value.isComplete);
				Assert.Equal(2, hit.Value.files.Count);

				// Modify f2 size and timestamp -> sentinel and hash must invalidate.
				File.WriteAllBytes(f2, new byte[128]);
				File.SetLastWriteTimeUtc(f2, DateTime.UtcNow.AddSeconds(10));

				var miss = await db.GetCachedDirectoryScanAsync(mediaDir, CancellationToken.None);
				Assert.Null(miss);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public async Task ScanFilesAsync_WarmCache_Reuses500CachedFilesWithZeroProbes_AndReprobesModifiedFile()
		{
			var dataDir = CreateTempDir("scan500_data");
			var mediaDir = CreateTempDir("scan500_media");
			using var _ = AppPaths.OverrideDataDirectoryForTests(dataDir);
			try
			{
				const int count = 500;
				var paths = new List<string>(count);
				var seedContent = new byte[32];
				for (int i = 0; i < count; i++)
				{
					var fp = Path.Combine(mediaDir, $"clip_{i:D4}.mp4");
					File.WriteAllBytes(fp, seedContent);
					paths.Add(fp);
				}

				int probeCount = 0;
				var scanner = new MediaScanner(null, (path, ct) =>
				{
					Interlocked.Increment(ref probeCount);
					return Task.FromResult(new MediaProbeResult
					{
						DurationMs = 5_000,
						VideoCodec = "h264",
						Width = 320,
						Height = 240
					});
				});

				// Cold scan probes all 500 files and populates disk cache.
				var cold = await scanner.ScanFilesAsync(paths, progress: null, CancellationToken.None);
				Assert.Equal(count, cold.Count);
				Assert.Equal(count, probeCount);

				// Warm rescan hits all 500 cached rows with ZERO probes.
				probeCount = 0;
				var stats = MediaScanner.EnumerateDirectoryFileStats(new[] { mediaDir });
				var batchMerged = 0;
				var warm = await scanner.ScanFilesAsync(
					paths,
					progress: null,
					CancellationToken.None,
					onFileScanned: null,
					precomputedStats: stats,
					onBatchScanned: batch => batchMerged += batch.Count);
				Assert.Equal(count, warm.Count);
				Assert.Equal(0, probeCount);
				Assert.Equal(count, batchMerged);

				// Modify one file's timestamp -> rescan re-probes exactly that 1 file.
				var modified = paths[250];
				File.SetLastWriteTimeUtc(modified, DateTime.UtcNow.AddSeconds(15));
				probeCount = 0;
				var statsAfter = MediaScanner.EnumerateDirectoryFileStats(new[] { mediaDir });
				var after = await scanner.ScanFilesAsync(
					paths,
					progress: null,
					CancellationToken.None,
					onFileScanned: null,
					precomputedStats: statsAfter,
					onBatchScanned: _ => { });
				Assert.Equal(count, after.Count);
				Assert.Equal(1, probeCount);
			}
			finally
			{
				PersistentDiskDatabase.CloseAllForCacheDirectory(AppPaths.DiskCacheDirectory);
				SafeDeleteDir(dataDir);
				SafeDeleteDir(mediaDir);
			}
		}
	}
}
