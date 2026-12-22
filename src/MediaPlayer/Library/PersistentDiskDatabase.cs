using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.Sqlite;
using MediaPlayer.Resources;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace MediaPlayer
{
	public sealed class PersistentDiskDatabase : IDisposable
	{
		private static readonly HashSet<string> SupportedTableNames = new(StringComparer.Ordinal)
		{
			"MediaCache",
			"DirectoryCache"
		};
		private readonly string _dbPath;
		private readonly string _diskRoot;
		private readonly string _cacheKey;
		private readonly bool _isNetwork;
		private SqliteConnection? _connection;
		// One SqliteConnection is not thread-safe, and the work inside spans awaits, so every use of the
		// connection is serialized through an async gate (a ReaderWriterLockSlim must be released on the
		// thread that took it and cannot be held across awaits).
		private readonly SemaphoreSlim _dbGate = new(1, 1);
		private readonly CancellationTokenSource _disposeCts = new();
		private volatile bool _disposed;

		/// <summary>Raised whenever any volume cache database is quarantined and recreated.</summary>
		public static event Action<string>? AnyDatabaseQuarantined;
		/// <summary>Raised when this volume cache database is quarantined and recreated.</summary>
		public event Action<string>? DatabaseQuarantined;
		/// <summary>Non-null when this cache database was quarantined during initial open (D-17).</summary>
		public string? StartupQuarantineNotice { get; private set; }

		private static readonly ConcurrentDictionary<string, Lazy<PersistentDiskDatabase>> DiskDatabases =
			new(StringComparer.OrdinalIgnoreCase);
		private static string CacheDirectory => AppPaths.DiskCacheDirectory;

		private PersistentDiskDatabase(string dbPath, string diskRoot, bool isNetwork, string? cacheKey = null)
		{
			_dbPath = dbPath;
			_diskRoot = diskRoot;
			_cacheKey = cacheKey ?? diskRoot;
			_isNetwork = isNetwork;
			InitializeDatabase(isNetwork);
		}

		internal static PersistentDiskDatabase CreateIsolatedForTests(string dbPath, string diskRoot, bool isNetwork = false)
		{
			return new PersistentDiskDatabase(dbPath, diskRoot, isNetwork);
		}

		internal Task<string> GetJournalModeAsync() =>
			WithReadLockAsync(async () =>
			{
				using var cmd = new SqliteCommand("PRAGMA journal_mode;", _connection);
				var val = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
				return val?.ToString() ?? string.Empty;
			}, string.Empty);

		public static PersistentDiskDatabase GetForDisk(string filePath)
		{
			var diskRoot = GetDiskRoot(filePath);
			var cacheDir = CacheDirectory;
			var key = $"{cacheDir}|{diskRoot}";
			// Lazy guarantees a single instance per (cache directory, volume) even when scan workers race here.
			return DiskDatabases.GetOrAdd(key, _ => new Lazy<PersistentDiskDatabase>(() =>
			{
				Directory.CreateDirectory(cacheDir);
				var volumeId = GetVolumeIdentifier(diskRoot);
				var dbPath = Path.Combine(cacheDir, $"{volumeId}_cache.db");

				var legacyVolumeId = GetLegacyVolumeIdentifier(diskRoot);
				var legacyDbPath = Path.Combine(cacheDir, $"{legacyVolumeId}_cache.db");
				if (File.Exists(legacyDbPath) && !File.Exists(dbPath))
				{
					dbPath = legacyDbPath;
				}

				var isNetwork = IsNetworkPath(diskRoot);
				return new PersistentDiskDatabase(dbPath, diskRoot, isNetwork, key);
			}, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
		}

		internal static void CloseAllForCacheDirectory(string cacheDirectory)
		{
			var prefix = Path.GetFullPath(cacheDirectory) + "|";
			foreach (var pair in DiskDatabases.ToArray())
			{
				if (!pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
				if (DiskDatabases.TryRemove(pair.Key, out var lazy) && lazy.IsValueCreated)
				{
					lazy.Value.Dispose();
				}
			}
			SqliteConnection.ClearAllPools();
		}

		public static bool DatabaseExistsForDisk(string diskRoot)
		{
			var volumeId = GetVolumeIdentifier(diskRoot);
			var dbPath = Path.Combine(CacheDirectory, $"{volumeId}_cache.db");
			if (File.Exists(dbPath)) return true;

			var legacyVolumeId = GetLegacyVolumeIdentifier(diskRoot);
			var legacyDbPath = Path.Combine(CacheDirectory, $"{legacyVolumeId}_cache.db");
			return File.Exists(legacyDbPath);
		}

		/// <summary>Total size of the scan-cache folder (every volume's database and its journal files).</summary>
		public static long GetStorageBytes()
		{
			if (!Directory.Exists(CacheDirectory)) return 0;
			return new DirectoryInfo(CacheDirectory).GetFiles().Sum(f => f.Length);
		}

		/// <summary>Deletes the scan cache for every volume, including drives that are not connected.
		/// Returns how many files could not be removed.</summary>
		public static Task<int> DeleteAllCachesAsync(CancellationToken cancellationToken)
		{
			var cacheDir = CacheDirectory;
			var prefix = cacheDir + "|";
			var openForDir = DiskDatabases
				.Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && kv.Value.IsValueCreated)
				.Select(kv => kv.Value.Value)
				.Where(db => !db._disposed)
				.ToList();
			return DeleteAllCachesAsync(cacheDir, openForDir, cancellationToken);
		}

		/// <summary>Empties the databases this session has open (their connections stay usable) and deletes
		/// every other file in <paramref name="directory"/>.</summary>
		internal static async Task<int> DeleteAllCachesAsync(string directory, IReadOnlyCollection<PersistentDiskDatabase> openDatabases, CancellationToken cancellationToken)
		{
			var failed = 0;
			var openPaths = new List<string>();
			foreach (var db in openDatabases)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (!await db.DeleteAllEntriesAsync().ConfigureAwait(false)) failed++;
				openPaths.Add(Path.GetFullPath(db._dbPath));
			}
			if (!Directory.Exists(directory)) return failed;

			// The -wal/-shm files of an open database start with its path. The others go before their
			// database, so a database recreated mid-wipe can never pick up a stale journal.
			var files = Directory.GetFiles(directory)
				.Where(file => !openPaths.Any(open => file.StartsWith(open, StringComparison.OrdinalIgnoreCase)))
				.OrderBy(file => file.EndsWith(".db", StringComparison.OrdinalIgnoreCase));
			foreach (var file in files)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					File.Delete(file);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					failed++;
					Logger.Log(Logger.Level.Warning, $"Couldn't delete cache file {Path.GetFileName(file)}: {ex.Message}");
				}
			}
			return failed;
		}

		/// <summary>Deletes every file and folder entry, then compacts the database so none of the old data
		/// stays on disk. Returns false if the database could not be emptied.</summary>
		public async Task<bool> DeleteAllEntriesAsync()
		{
			if (_disposed) return false;
			return await WithWriteLockAsync(async () =>
			{
				using (var txn = _connection!.BeginTransaction())
				{
					using (var files = new SqliteCommand("DELETE FROM MediaCache", _connection, txn)) files.ExecuteNonQuery();
					using (var directories = new SqliteCommand("DELETE FROM DirectoryCache", _connection, txn)) directories.ExecuteNonQuery();
					txn.Commit();
				}
				using (var vacuum = new SqliteCommand("VACUUM;", _connection))
				{
					await vacuum.ExecuteNonQueryAsync().ConfigureAwait(false);
				}
				PlaylistDatabase.CheckpointWalTruncateOrThrow(_connection);
				return true;
			}).ConfigureAwait(false);
		}

		/// <summary>
		/// Strips all <c>face_*</c> metadata tags from cached entries in this volume database while
		/// keeping non-face media metadata and thumbnails intact. Overwrites freed pages with
		/// <c>secure_delete</c>, compacts via <c>VACUUM</c>, and truncates the WAL file.
		/// </summary>
		public async Task<int> ClearFaceMetadataAsync()
		{
			if (_disposed || _connection == null) throw new ObjectDisposedException(nameof(PersistentDiskDatabase));
			return await WithWriteLockAsync(() =>
			{
				using (var sec = new SqliteCommand("PRAGMA secure_delete = ON;", _connection))
				{
					sec.ExecuteNonQuery();
				}

				int count;
				using (var txn = _connection.BeginTransaction())
				{
					var cleaned = new List<(string FilePath, string Json)>();
					using (var sel = new SqliteCommand(
						"SELECT FilePath, Metadata FROM MediaCache WHERE Metadata LIKE '%face_%';",
						_connection, txn))
					using (var reader = sel.ExecuteReader())
					{
						while (reader.Read())
						{
							var path = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
							var raw = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
							var updatedJson = string.Empty;
							if (!string.IsNullOrWhiteSpace(raw))
							{
								try
								{
									var dict = JsonConvert.DeserializeObject<Dictionary<string, string>>(raw);
									if (dict != null)
									{
										FaceAnalysis.FaceScanMetadata.RemoveFaceTags(dict);
										updatedJson = dict.Count > 0 ? JsonConvert.SerializeObject(dict) : string.Empty;
									}
								}
								catch (JsonException)
								{
									updatedJson = string.Empty;
								}
							}
							cleaned.Add((path, updatedJson));
						}
					}

					using (var upd = new SqliteCommand(
						"UPDATE MediaCache SET Metadata = @Json WHERE FilePath = @FilePath;",
						_connection, txn))
					{
						var pJson = upd.Parameters.Add("@Json", SqliteType.Text);
						var pPath = upd.Parameters.Add("@FilePath", SqliteType.Text);
						foreach (var (path, json) in cleaned)
						{
							pJson.Value = json;
							pPath.Value = path;
							upd.ExecuteNonQuery();
						}
					}

					count = cleaned.Count;
					txn.Commit();
				}

				using (var vacuum = new SqliteCommand("VACUUM;", _connection))
				{
					vacuum.ExecuteNonQuery();
				}
				PlaylistDatabase.CheckpointWalTruncateOrThrow(_connection);

				return Task.FromResult(count);
			}).ConfigureAwait(false);
		}

		/// <summary>
		/// Strips all <c>face_*</c> tags across every volume cache database (both open and closed on disk)
		/// and deletes any quarantined <c>*.corrupt.*</c> copies in the cache directory.
		/// Throws if any volume cache or quarantined copy fails to clear.
		/// </summary>
		public static async Task<int> ClearAllFaceMetadataAsync(CancellationToken cancellationToken = default)
		{
			var cacheDir = CacheDirectory;
			var prefix = cacheDir + "|";
			var openForDir = DiskDatabases
				.Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && kv.Value.IsValueCreated)
				.Select(kv => kv.Value.Value)
				.Where(db => !db._disposed)
				.ToList();

			int totalCleaned = 0;
			var errors = new List<Exception>();
			var openPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var db in openForDir)
			{
				cancellationToken.ThrowIfCancellationRequested();
				openPaths.Add(Path.GetFullPath(db._dbPath));
				try
				{
					totalCleaned += await db.ClearFaceMetadataAsync().ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Error, $"Failed to clear face metadata from open cache {Path.GetFileName(db._dbPath)}: {ex.Message}");
					errors.Add(ex);
				}
			}

			if (Directory.Exists(cacheDir))
			{
				foreach (var dbFile in Directory.EnumerateFiles(cacheDir, "*_cache.db"))
				{
					cancellationToken.ThrowIfCancellationRequested();
					var full = Path.GetFullPath(dbFile);
					if (openPaths.Contains(full)) continue;
					try
					{
						using var temp = CreateIsolatedForTests(full, cacheDir);
						totalCleaned += await temp.ClearFaceMetadataAsync().ConfigureAwait(false);
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Error, $"Failed to clear face metadata from {Path.GetFileName(dbFile)}: {ex.Message}");
						errors.Add(ex);
					}
				}

				foreach (var corruptFile in Directory.EnumerateFiles(cacheDir, "*.corrupt.*"))
				{
					cancellationToken.ThrowIfCancellationRequested();
					try
					{
						File.Delete(corruptFile);
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						Logger.Log(Logger.Level.Error, $"Failed to delete quarantined cache file {Path.GetFileName(corruptFile)}: {ex.Message}");
						errors.Add(ex);
					}
				}
			}

			if (errors.Count > 0)
			{
				throw new AggregateException($"Failed to clear face metadata from {errors.Count} cache file(s).", errors);
			}

			return totalCleaned;
		}

		public void Dispose()
		{
			Dispose(true);
			GC.SuppressFinalize(this);
		}

		private void Dispose(bool disposing)
		{
			if (_disposed) return;
			_disposed = true;
			if (disposing)
			{
				try { _disposeCts.Cancel(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to cancel dispose token: {ex.Message}"); }
				// Let an in-flight operation finish with the connection before closing it.
				var gateHeld = _dbGate.Wait(TimeSpan.FromSeconds(2));
				try { _connection?.Close(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to close database connection: {ex.Message}"); }
				try { _connection?.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose database connection: {ex.Message}"); }
				_connection = null;
				try { _disposeCts.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose token source: {ex.Message}"); }
				if (gateHeld) _dbGate.Release();
			}
			DiskDatabases.TryRemove(_cacheKey, out _);
		}

		private static bool IsNetworkPath(string root)
		{
			if (root.StartsWith(@"\\") || root.StartsWith("//")) return true;
			try
			{
				var driveInfo = new DriveInfo(root);
				return driveInfo.DriveType == DriveType.Network;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Failed to check if path is network: {ex.Message}");
				return false;
			}
		}

		private static string GetDiskRoot(string filePath)
		{
			try
			{
				var root = Path.GetPathRoot(filePath);
				if (!string.IsNullOrWhiteSpace(root)) return root;
				if (filePath.StartsWith(@"\\"))
				{
					var parts = filePath.TrimStart('\\').Split('\\');
					if (parts.Length >= 2)
					{
						return $@"\\{parts[0]}\{parts[1]}\";
					}
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Failed to get disk root for {filePath}: {ex.Message}");
			}
			return "LOCAL";
		}

		private static string GetLegacyVolumeIdentifier(string rootPath)
		{
			try
			{
				if (rootPath.StartsWith(@"\\"))
				{
					using var sha256 = SHA256.Create();
					var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(rootPath.ToLowerInvariant()));
					return $"NET_{Convert.ToHexString(hashBytes)[..16]}";
				}
				var driveInfo = new DriveInfo(rootPath);
				if (driveInfo.IsReady)
				{
					var label = string.IsNullOrEmpty(driveInfo.VolumeLabel) ? "NoLabel" : driveInfo.VolumeLabel;
					var sizeHash = driveInfo.TotalSize.GetHashCode();
					return $"{driveInfo.DriveType}_{SanitizeFileName(label)}_{rootPath[0]}_{sizeHash:X8}";
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Failed to get legacy volume identifier for {rootPath}: {ex.Message}");
			}
			using var shaDefault = SHA256.Create();
			var bytes = shaDefault.ComputeHash(Encoding.UTF8.GetBytes(rootPath.ToLowerInvariant()));
			return $"UNK_{Convert.ToHexString(bytes)[..16]}";
		}

		private static string GetVolumeIdentifier(string rootPath)
		{
			try
			{
				if (rootPath.StartsWith(@"\\"))
				{
					using var sha256 = SHA256.Create();
					var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(rootPath.ToLowerInvariant()));
					return $"NET_{Convert.ToHexString(hashBytes)[..16]}";
				}
				var driveInfo = new DriveInfo(rootPath);
				if (driveInfo.IsReady)
				{
					var label = string.IsNullOrEmpty(driveInfo.VolumeLabel) ? "NoLabel" : driveInfo.VolumeLabel;
					var sizeHex = driveInfo.TotalSize.ToString("X16");
					return $"{driveInfo.DriveType}_{SanitizeFileName(label)}_{rootPath[0]}_{sizeHex}";
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Failed to get volume identifier for {rootPath}: {ex.Message}");
			}
			using var sha = SHA256.Create();
			var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(rootPath.ToLowerInvariant()));
			return $"UNK_{Convert.ToHexString(bytes)[..16]}";
		}

		private static string SanitizeFileName(string name)
		{
			var invalid = Path.GetInvalidFileNameChars();
			return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c));
		}

		private void InitializeDatabase(bool isNetwork)
		{
			try
			{
				OpenAndInitializeDatabase(isNetwork);
			}
			catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
			{
				Logger.Log(Logger.Level.Warning, $"Disk cache database is corrupt ({ex.Message}); recreating {_dbPath}");
				try { _connection?.Close(); } catch { }
				try { _connection?.Dispose(); } catch { }
				_connection = null;
				QuarantineCorruptFiles(_dbPath);
				OpenAndInitializeDatabase(isNetwork);
				var notice = UiStrings.Format("Db_DiskCacheQuarantined", Path.GetFileName(_dbPath));
				StartupQuarantineNotice = notice;
				DatabaseQuarantined?.Invoke(notice);
				AnyDatabaseQuarantined?.Invoke(notice);
			}
		}

		private static void QuarantineCorruptFiles(string dbPath)
		{
			var suffix = $".corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
			foreach (var candidate in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
			{
				if (!File.Exists(candidate)) continue;
				try
				{
					File.Move(candidate, candidate + suffix, overwrite: true);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					try { File.Delete(candidate); } catch { }
					Logger.Log(Logger.Level.Debug, $"Corrupt disk cache cleanup for {Path.GetFileName(candidate)}: {ex.Message}");
				}
			}
		}

		private void OpenAndInitializeDatabase(bool isNetwork)
		{
			var journalMode = isNetwork ? "TRUNCATE" : "WAL";
			// Each database keeps one connection for its lifetime; without pooling, disposing releases the file.
			var csb = new SqliteConnectionStringBuilder($"Data Source={_dbPath}")
			{
				Mode = SqliteOpenMode.ReadWriteCreate,
				Pooling = false
			};
			_connection = new SqliteConnection(csb.ConnectionString);
			_connection.Open();
			using (var initCmd = new SqliteCommand($"PRAGMA journal_mode={journalMode}; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA busy_timeout={Constants.DatabaseCommandTimeoutSeconds * 1000};", _connection))
			{
				initCmd.ExecuteNonQuery();
			}
			using var txn = _connection.BeginTransaction();
			try
			{
				string createTable = @"
					CREATE TABLE IF NOT EXISTS MediaCache (
						FilePath TEXT PRIMARY KEY,
						Filename TEXT,
						Extension TEXT,
						Directory TEXT,
						FileSize INTEGER,
						LastModified TEXT,
						LastAccessed TEXT,
						CreationDate TEXT,
						LastScanned TEXT,
						FileHash TEXT,
						DurationMs INTEGER,
						Width INTEGER,
						Height INTEGER,
						FrameRate REAL,
						VideoBitrate INTEGER,
						VideoCodec TEXT,
						FormatName TEXT,
						PixelFormat TEXT,
						AspectRatio TEXT,
						HasAudio INTEGER,
						AudioChannels INTEGER,
						AudioSampleRate INTEGER,
						AudioBitrate INTEGER,
						AudioCodec TEXT,
						Title TEXT,
						Artist TEXT,
						Album TEXT,
						Genre TEXT,
						Comment TEXT,
						ThumbnailPath TEXT,
						Metadata TEXT,
						ProbingError INTEGER DEFAULT 0,
						ProbeErrorMessage TEXT,
						IsValid INTEGER DEFAULT 1,
						ScanCount INTEGER DEFAULT 1
					);";
				using var cmd = new SqliteCommand(createTable, _connection, txn);
				cmd.ExecuteNonQuery();
				using (var cmd1 = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_cache_filepath ON MediaCache(FilePath)", _connection, txn)) cmd1.ExecuteNonQuery();
				using (var cmd2 = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_cache_lastmodified ON MediaCache(LastModified)", _connection, txn)) cmd2.ExecuteNonQuery();
				using (var cmd3 = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_cache_directory ON MediaCache(Directory)", _connection, txn)) cmd3.ExecuteNonQuery();
				using (var cmd4 = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_cache_valid ON MediaCache(IsValid)", _connection, txn)) cmd4.ExecuteNonQuery();
				using (var cmd5 = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_cache_hash ON MediaCache(FileHash)", _connection, txn)) cmd5.ExecuteNonQuery();
				EnsureColumnExists("MediaCache", "ThumbnailPath", "TEXT", txn);
				EnsureColumnExists("MediaCache", "LastAccessed", "TEXT", txn);
				EnsureColumnExists("MediaCache", "CreationDate", "TEXT", txn);
				EnsureColumnExists("MediaCache", "ProbingError", "INTEGER", txn);
				EnsureColumnExists("MediaCache", "ProbeErrorMessage", "TEXT", txn);

				string createDirCacheTable = @"
					CREATE TABLE IF NOT EXISTS DirectoryCache (
						DirectoryPath TEXT PRIMARY KEY,
						LastScanned TEXT,
						FileCount INTEGER,
						SubdirCount INTEGER,
						TotalSize INTEGER,
						DirectoryHash TEXT,
						FileList TEXT,
						IsComplete INTEGER DEFAULT 1
					);";
				using (var cmd1 = new SqliteCommand(createDirCacheTable, _connection, txn)) cmd1.ExecuteNonQuery();
				using (var cmd2 = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_dir_path ON DirectoryCache(DirectoryPath)", _connection, txn)) cmd2.ExecuteNonQuery();
				using (var cmd3 = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_dir_hash ON DirectoryCache(DirectoryHash)", _connection, txn)) cmd3.ExecuteNonQuery();
				EnsureColumnExists("DirectoryCache", "DirectorySentinel", "TEXT", txn);
				ApplyDataMigrations(txn);

				txn.Commit();
				Logger.Log(Logger.Level.Info, $"Persistent disk database initialized at: {_dbPath}");
			}
			catch (Exception ex)
			{
				try { txn.Rollback(); } catch { }
				Logger.Log(Logger.Level.Error, $"Database initialization failed: {ex.Message}");
				throw;
			}
		}

		private const int CurrentSchemaVersion = 2;

		/// <summary>Versioned data fixes, tracked with <c>PRAGMA user_version</c>.</summary>
		private void ApplyDataMigrations(SqliteTransaction txn)
		{
			long version;
			using (var get = new SqliteCommand("PRAGMA user_version;", _connection, txn))
			{
				version = Convert.ToInt64(get.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
			}
			if (version >= CurrentSchemaVersion) return;

			if (version < 2)
			{
				// v1 probed with -sexagesimal, which the parser could not read, so every duration was stored as 0;
				// probe failures (including cancellations) were also cached as valid. Re-probe those rows.
				using var invalidate = new SqliteCommand(
					"UPDATE MediaCache SET IsValid = 0 WHERE DurationMs IS NULL OR DurationMs = 0 OR ProbingError = 1;",
					_connection, txn);
				var count = invalidate.ExecuteNonQuery();
				Logger.Log(Logger.Level.Info, $"Disk cache migration v2: {count} entries queued for re-probe.");
			}

			using var set = new SqliteCommand($"PRAGMA user_version = {CurrentSchemaVersion};", _connection, txn);
			set.ExecuteNonQuery();
		}

		private void EnsureColumnExists(string tableName, string columnName, string columnType, SqliteTransaction txn)
		{
			using var cmd = new SqliteCommand($"PRAGMA table_info({tableName});", _connection, txn);
			using var reader = cmd.ExecuteReader();
			var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			while (reader.Read())
			{
				var name = reader["name"]?.ToString();
				if (!string.IsNullOrWhiteSpace(name)) columns.Add(name);
			}
			if (columns.Contains(columnName)) return;
			using var alter = new SqliteCommand($"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnType};", _connection, txn);
			alter.ExecuteNonQuery();
			if (tableName == "MediaCache" && columnName == "ThumbnailPath" && columns.Contains("ThumbnailBase64"))
			{
				using var migrate = new SqliteCommand("UPDATE MediaCache SET ThumbnailPath = ThumbnailBase64 WHERE ThumbnailPath IS NULL OR ThumbnailPath = ''", _connection, txn);
				migrate.ExecuteNonQuery();
			}
		}

		private const string MediaCacheSelectColumns =
			"FilePath, Filename, Extension, Directory, FileSize, LastModified, LastAccessed, CreationDate, LastScanned, FileHash, " +
			"DurationMs, Width, Height, FrameRate, VideoBitrate, VideoCodec, FormatName, PixelFormat, AspectRatio, HasAudio, " +
			"AudioChannels, AudioSampleRate, AudioBitrate, AudioCodec, Title, Artist, Album, Genre, Comment, ThumbnailPath, " +
			"Metadata, ProbingError, ProbeErrorMessage, ScanCount";

		/// <summary>
		/// Retrieves a cached video file info from disk cache if available and valid.
		/// </summary>
		/// <param name="filePath">Path to the video file</param>
		/// <returns>
		/// The cached VideoFileInfo if found and the file hasn't been modified since caching,
		/// or null if not cached, file doesn't exist, disposed, or cache entry is invalid.
		/// </returns>
		public async Task<VideoFileInfo?> GetCachedFileAsync(string filePath)
		{
			if (_disposed) return null;
			return await WithReadLockAsync(async () =>
			{
				var fileInfo = new FileInfo(filePath);
				if (!fileInfo.Exists) return null;
				const string sql = $"SELECT {MediaCacheSelectColumns} FROM MediaCache WHERE FilePath = @FilePath AND IsValid = 1";
				using var cmd = new SqliteCommand(sql, _connection);
				cmd.Parameters.AddWithValue("@FilePath", filePath);
				using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
				if (await reader.ReadAsync().ConfigureAwait(false))
				{
					var info = ReadFileFromKnownColumns(reader);
					if (Math.Abs((fileInfo.LastWriteTimeUtc - info.LastModified).TotalSeconds) < 1)
					{
						return info;
					}
				}
				return null;
			}).ConfigureAwait(false);
		}

		/// <summary>
		/// Retrieves cached entries for a batch of file paths in a single read lock, using directory-scoped
		/// queries first and falling back to chunked exact-path lookups for any unmatched entries.
		/// </summary>
		internal async Task<Dictionary<string, VideoFileInfo>> GetCachedFilesBatchAsync(
			IReadOnlyList<string> filePaths,
			IReadOnlyDictionary<string, DateTime>? knownLastWriteUtc = null)
		{
			var results = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
			if (_disposed || filePaths.Count == 0) return results;

			var requested = new HashSet<string>(filePaths, StringComparer.OrdinalIgnoreCase);
			var directories = new List<string>();
			var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var path in requested)
			{
				var dir = Path.GetDirectoryName(path);
				if (!string.IsNullOrEmpty(dir) && seenDirs.Add(dir))
				{
					directories.Add(dir);
				}
			}

			return await WithReadLockAsync(async () =>
			{
				const int dirChunkSize = 200;
				for (int offset = 0; offset < directories.Count; offset += dirChunkSize)
				{
					int count = Math.Min(dirChunkSize, directories.Count - offset);
					var sql = new StringBuilder($"SELECT {MediaCacheSelectColumns} FROM MediaCache WHERE IsValid = 1 AND Directory IN (");
					using var cmd = new SqliteCommand { Connection = _connection };
					for (int i = 0; i < count; i++)
					{
						if (i > 0) sql.Append(',');
						var pName = $"@d{i}";
						sql.Append(pName);
						cmd.Parameters.AddWithValue(pName, directories[offset + i]);
					}
					sql.Append(')');
					cmd.CommandText = sql.ToString();

					using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
					while (await reader.ReadAsync().ConfigureAwait(false))
					{
						var path = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
						if (!requested.Contains(path) || results.ContainsKey(path)) continue;
						var info = ReadFileFromKnownColumns(reader);
						if (TryMatchLastWriteTime(path, info.LastModified, knownLastWriteUtc))
						{
							results[info.FilePath] = info;
						}
					}
				}

				if (results.Count < requested.Count)
				{
					var missing = new List<string>(requested.Count - results.Count);
					foreach (var path in requested)
					{
						if (!results.ContainsKey(path)) missing.Add(path);
					}

					const int pathChunkSize = 400;
					for (int offset = 0; offset < missing.Count; offset += pathChunkSize)
					{
						int count = Math.Min(pathChunkSize, missing.Count - offset);
						var sql = new StringBuilder($"SELECT {MediaCacheSelectColumns} FROM MediaCache WHERE IsValid = 1 AND FilePath IN (");
						using var cmd = new SqliteCommand { Connection = _connection };
						for (int i = 0; i < count; i++)
						{
							if (i > 0) sql.Append(',');
							var pName = $"@p{i}";
							sql.Append(pName);
							cmd.Parameters.AddWithValue(pName, missing[offset + i]);
						}
						sql.Append(')');
						cmd.CommandText = sql.ToString();

						using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
						while (await reader.ReadAsync().ConfigureAwait(false))
						{
							var path = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
							if (results.ContainsKey(path)) continue;
							var info = ReadFileFromKnownColumns(reader);
							if (TryMatchLastWriteTime(path, info.LastModified, knownLastWriteUtc))
							{
								results[info.FilePath] = info;
							}
						}
					}
				}

				return results;
			}, results).ConfigureAwait(false);
		}

		private static bool TryMatchLastWriteTime(
			string path,
			DateTime cachedLastModifiedUtc,
			IReadOnlyDictionary<string, DateTime>? knownLastWriteUtc)
		{
			DateTime lastWriteUtc;
			if (knownLastWriteUtc != null && knownLastWriteUtc.TryGetValue(path, out var known))
			{
				lastWriteUtc = known;
			}
			else
			{
				var fi = new FileInfo(path);
				if (!fi.Exists) return false;
				lastWriteUtc = fi.LastWriteTimeUtc;
			}

			return Math.Abs((lastWriteUtc - cachedLastModifiedUtc).TotalSeconds) < 1;
		}

		/// <summary>
		/// Looks up a cached entry for face-scan hash verification by <paramref name="filePath"/> or by
		/// partial content <paramref name="fileHash"/>, independent of file timestamp or path renames.
		/// Callers validate the returned entry with <see cref="FaceAnalysis.FaceScanMetadata.NeedsScan"/>.
		/// </summary>
		public async Task<VideoFileInfo?> GetCachedFileForFaceScanAsync(string filePath, string? fileHash)
		{
			if (_disposed) return null;
			return await WithReadLockAsync(async () =>
			{
				if (!string.IsNullOrWhiteSpace(fileHash))
				{
					const string byHashSql = $"SELECT {MediaCacheSelectColumns} FROM MediaCache WHERE FileHash = @FileHash AND IsValid = 1 ORDER BY LastScanned DESC LIMIT 1";
					using var hashCmd = new SqliteCommand(byHashSql, _connection);
					hashCmd.Parameters.AddWithValue("@FileHash", fileHash);
					using var hashReader = await hashCmd.ExecuteReaderAsync().ConfigureAwait(false);
					if (await hashReader.ReadAsync().ConfigureAwait(false))
					{
						return ReadFileFromKnownColumns(hashReader);
					}
				}

				const string byPathSql = $"SELECT {MediaCacheSelectColumns} FROM MediaCache WHERE FilePath = @FilePath AND IsValid = 1 LIMIT 1";
				using var pathCmd = new SqliteCommand(byPathSql, _connection);
				pathCmd.Parameters.AddWithValue("@FilePath", filePath);
				using var pathReader = await pathCmd.ExecuteReaderAsync().ConfigureAwait(false);
				if (await pathReader.ReadAsync().ConfigureAwait(false))
				{
					return ReadFileFromKnownColumns(pathReader);
				}

				return null;
			}).ConfigureAwait(false);
		}

		public async Task<bool> UpsertFileAsync(VideoFileInfo info)
		{
			if (_disposed) return false;
			try
			{
				return await WithWriteLockAsync(async () =>
			{
				using var txn = _connection!.BeginTransaction();
				const string sql = @"
					INSERT OR REPLACE INTO MediaCache
					(FilePath, Filename, Extension, Directory, FileSize, LastModified, LastAccessed, CreationDate, LastScanned, FileHash,
					 DurationMs, Width, Height, FrameRate, VideoBitrate, VideoCodec, FormatName, PixelFormat,
					 AspectRatio, HasAudio, AudioChannels, AudioSampleRate, AudioBitrate, AudioCodec, Title, Artist, Album, Genre, Comment,
					 ThumbnailPath, Metadata, ProbingError, ProbeErrorMessage, IsValid, ScanCount)
					VALUES (@FilePath, @Filename, @Extension, @Directory, @FileSize, @LastModified, @LastAccessed, @CreationDate, @LastScanned, @FileHash,
					 @DurationMs, @Width, @Height, @FrameRate, @VideoBitrate, @VideoCodec, @FormatName, @PixelFormat,
					 @AspectRatio, @HasAudio, @AudioChannels, @AudioSampleRate, @AudioBitrate, @AudioCodec, @Title, @Artist, @Album, @Genre, @Comment,
					 @ThumbnailPath, @Metadata, @ProbingError, @ProbeErrorMessage, 1, COALESCE((SELECT ScanCount FROM MediaCache WHERE FilePath = @FilePath), 0) + 1);";
				using var cmd = new SqliteCommand(sql, _connection, txn);
				cmd.Parameters.AddWithValue("@FilePath", info.FilePath);
				cmd.Parameters.AddWithValue("@Filename", info.Filename);
				cmd.Parameters.AddWithValue("@Extension", info.Extension);
				cmd.Parameters.AddWithValue("@Directory", info.Directory);
				cmd.Parameters.AddWithValue("@FileSize", info.FileSize);
				cmd.Parameters.AddWithValue("@LastModified", info.LastModified.ToUniversalTime().ToString("O"));
				cmd.Parameters.AddWithValue("@LastAccessed", info.LastAccessed == DateTime.MinValue ? string.Empty : info.LastAccessed.ToUniversalTime().ToString("O"));
				cmd.Parameters.AddWithValue("@CreationDate", info.CreationDate == DateTime.MinValue ? string.Empty : info.CreationDate.ToUniversalTime().ToString("O"));
				cmd.Parameters.AddWithValue("@LastScanned", DateTime.UtcNow.ToString("O"));
				cmd.Parameters.AddWithValue("@FileHash", info.FileHash ?? string.Empty);
				cmd.Parameters.AddWithValue("@DurationMs", info.DurationMs);
				cmd.Parameters.AddWithValue("@Width", info.Width);
				cmd.Parameters.AddWithValue("@Height", info.Height);
				cmd.Parameters.AddWithValue("@FrameRate", info.FrameRate);
				cmd.Parameters.AddWithValue("@VideoBitrate", info.VideoBitrate);
				cmd.Parameters.AddWithValue("@VideoCodec", info.VideoCodec ?? string.Empty);
				cmd.Parameters.AddWithValue("@FormatName", info.FormatName ?? string.Empty);
				cmd.Parameters.AddWithValue("@PixelFormat", info.PixelFormat ?? string.Empty);
				cmd.Parameters.AddWithValue("@AspectRatio", info.AspectRatio ?? string.Empty);
				cmd.Parameters.AddWithValue("@HasAudio", info.HasAudio ? 1 : 0);
				cmd.Parameters.AddWithValue("@AudioChannels", info.AudioChannels);
				cmd.Parameters.AddWithValue("@AudioSampleRate", info.AudioSampleRate);
				cmd.Parameters.AddWithValue("@AudioBitrate", info.AudioBitrate);
				cmd.Parameters.AddWithValue("@AudioCodec", info.AudioCodec ?? string.Empty);
				cmd.Parameters.AddWithValue("@Title", info.Title ?? string.Empty);
				cmd.Parameters.AddWithValue("@Artist", info.Artist ?? string.Empty);
				cmd.Parameters.AddWithValue("@Album", info.Album ?? string.Empty);
				cmd.Parameters.AddWithValue("@Genre", info.Genre ?? string.Empty);
				cmd.Parameters.AddWithValue("@Comment", info.Comment ?? string.Empty);
				cmd.Parameters.AddWithValue("@ThumbnailPath", info.ThumbnailPath ?? string.Empty);
				var metadataJson = info.Metadata.Count > 0
					? JsonConvert.SerializeObject(info.Metadata)
					: string.Empty;
				cmd.Parameters.AddWithValue("@Metadata", metadataJson);
				cmd.Parameters.AddWithValue("@ProbingError", info.ProbingError ? 1 : 0);
				cmd.Parameters.AddWithValue("@ProbeErrorMessage", info.ProbeErrorMessage ?? string.Empty);
				cmd.ExecuteNonQuery();
				txn.Commit();
				return true;
				}).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Upsert cache failed: {ex.Message}");
				return false;
			}
		}

		/// <summary>
		/// Retrieves cached directory scan results if available and still valid.
		/// </summary>
		/// <param name="directoryPath">Path to the directory</param>
		/// <param name="cancellationToken">Cancellation token</param>
		/// <returns>
		/// A tuple containing the list of files and a flag indicating if the scan was complete,
		/// or null if not cached, disposed, hash mismatch, or an error occurs.
		/// </returns>
		public async Task<(List<string> files, bool isComplete)?> GetCachedDirectoryScanAsync(string directoryPath, CancellationToken cancellationToken)
		{
			if (_disposed) return null;
			var currentSentinel = await ComputeDirectorySentinelAsync(directoryPath, cancellationToken).ConfigureAwait(false);
			var sentinelText = SerializeSentinel(currentSentinel);

			var cachedRow = await WithReadLockAsync(async () =>
			{
				const string sql = "SELECT DirectoryHash, DirectorySentinel, FileList, IsComplete FROM DirectoryCache WHERE DirectoryPath = @DirectoryPath";
				using var cmd = new SqliteCommand(sql, _connection);
				cmd.Parameters.AddWithValue("@DirectoryPath", directoryPath);
				using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
				if (!await reader.ReadAsync().ConfigureAwait(false)) return ((string hash, string sentinel, string fileList, bool isComplete)?)null;
				var hash = reader["DirectoryHash"].ToString() ?? string.Empty;
				var storedSentinel = GetSafeString(reader, "DirectorySentinel");
				var fileList = reader["FileList"].ToString() ?? string.Empty;
				var isComplete = Convert.ToInt32(reader["IsComplete"]) == 1;
				return (hash, storedSentinel, fileList, isComplete);
			}).ConfigureAwait(false);

			if (cachedRow == null) return null;

			if (!string.IsNullOrEmpty(cachedRow.Value.sentinel) &&
				string.Equals(cachedRow.Value.sentinel, sentinelText, StringComparison.Ordinal))
			{
				var files = cachedRow.Value.fileList.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
				return (files, cachedRow.Value.isComplete);
			}

			var currentHash = await ComputeDirectoryHashAsync(directoryPath, cancellationToken).ConfigureAwait(false);
			if (string.Equals(cachedRow.Value.hash, currentHash, StringComparison.OrdinalIgnoreCase))
			{
				var files = cachedRow.Value.fileList.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
				return (files, cachedRow.Value.isComplete);
			}

			return null;
		}

		public async Task CacheDirectoryScanAsync(string directoryPath, List<string> files, int subdirCount, long totalSize, bool isComplete, string? precomputedHash = null)
		{
			if (_disposed) return;
			var hash = precomputedHash ?? await ComputeDirectoryHashAsync(directoryPath, _disposeCts.Token).ConfigureAwait(false);
			var sentinel = SerializeSentinel(await ComputeDirectorySentinelAsync(directoryPath, _disposeCts.Token).ConfigureAwait(false));
			await WithWriteLockAsync(async () =>
			{
				const string sql = @"
					INSERT OR REPLACE INTO DirectoryCache
					(DirectoryPath, LastScanned, FileCount, SubdirCount, TotalSize, DirectoryHash, DirectorySentinel, FileList, IsComplete)
					VALUES (@DirectoryPath, @LastScanned, @FileCount, @SubdirCount, @TotalSize, @DirectoryHash, @DirectorySentinel, @FileList, @IsComplete);";
				using var cmd = new SqliteCommand(sql, _connection);
				cmd.Parameters.AddWithValue("@DirectoryPath", directoryPath);
				cmd.Parameters.AddWithValue("@LastScanned", DateTime.UtcNow.ToString("O"));
				cmd.Parameters.AddWithValue("@FileCount", files.Count);
				cmd.Parameters.AddWithValue("@SubdirCount", subdirCount);
				cmd.Parameters.AddWithValue("@TotalSize", totalSize);
				cmd.Parameters.AddWithValue("@DirectoryHash", hash);
				cmd.Parameters.AddWithValue("@DirectorySentinel", sentinel);
				cmd.Parameters.AddWithValue("@FileList", string.Join("\n", files));
				cmd.Parameters.AddWithValue("@IsComplete", isComplete ? 1 : 0);
				cmd.ExecuteNonQuery();
				return true;
			}).ConfigureAwait(false);
		}

		public async Task<int> CleanupInvalidEntriesAsync()
		{
			if (_disposed) return 0;
			if (!IsDriveReady(_diskRoot))
			{
				Logger.Log(Logger.Level.Info, $"Skipping cache cleanup for offline drive: {_diskRoot}");
				return 0;
			}
			return await WithWriteLockAsync(async () =>
			{
				var invalidPaths = new List<string>();
				using (var cmd = new SqliteCommand("SELECT FilePath FROM MediaCache", _connection))
				using (var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
				{
					while (await reader.ReadAsync().ConfigureAwait(false))
					{
						var path = reader["FilePath"].ToString();
						if (!string.IsNullOrWhiteSpace(path) && !File.Exists(path))
						{
							invalidPaths.Add(path);
						}
					}
				}
				if (invalidPaths.Count == 0) return 0;
				using var txn = _connection!.BeginTransaction();
				const int chunkSize = 100;
				for (int offset = 0; offset < invalidPaths.Count; offset += chunkSize)
				{
					var chunk = invalidPaths.Skip(offset).Take(chunkSize).ToList();
					var placeholders = new StringBuilder();
					using var del = new SqliteCommand { Connection = _connection, Transaction = txn };
					for (int i = 0; i < chunk.Count; i++)
					{
						if (i > 0) placeholders.Append(',');
						var paramName = $"@p{i}";
						placeholders.Append(paramName);
						del.Parameters.AddWithValue(paramName, chunk[i]);
					}
					del.CommandText = $"DELETE FROM MediaCache WHERE FilePath IN ({placeholders})";
					del.ExecuteNonQuery();
				}
				txn.Commit();
				return invalidPaths.Count;
			}).ConfigureAwait(false);
		}

		public async Task<(int totalFiles, int validFiles, int directories, long totalSize)> GetCacheStatsAsync()
		{
			if (_disposed) return (0, 0, 0, 0);
			return await WithReadLockAsync(async () =>
			{
				int totalFiles = ExecuteScalarInt("SELECT COUNT(*) FROM MediaCache");
				int validFiles = ExecuteScalarInt("SELECT COUNT(*) FROM MediaCache WHERE IsValid = 1");
				int directories = ExecuteScalarInt("SELECT COUNT(*) FROM DirectoryCache");
				long totalSize = ExecuteScalarLong("SELECT COALESCE(SUM(FileSize), 0) FROM MediaCache");
				return (totalFiles, validFiles, directories, totalSize);
			}).ConfigureAwait(false);
		}

		public async Task<(int rows, string label)> GetTableStatsAsync(string tableName)
		{
			if (_disposed) return (0, string.Empty);
			var validatedTableName = ValidateTableName(tableName);
			return await WithReadLockAsync(async () =>
			{
				int rows = ExecuteScalarInt($"SELECT COUNT(*) FROM {validatedTableName}");
				return (rows, validatedTableName);
			}).ConfigureAwait(false);
		}

		public async Task<DataTable> QueryTableAsync(string tableName, string searchTerm = "", int? limit = null)
		{
			if (_disposed) return new DataTable();
			var validatedTableName = ValidateTableName(tableName);
			return await WithReadLockAsync(async () =>
			{
				var orderBy = GetDefaultOrder(validatedTableName);
				var hasSearch = !string.IsNullOrWhiteSpace(searchTerm);
				var searchClause = GetSearchClause(validatedTableName);
				if (hasSearch && string.IsNullOrWhiteSpace(searchClause))
				{
					hasSearch = false;
				}
				var safeLimit = limit ?? (hasSearch ? 1000 : 5000);
				var sql = new StringBuilder($"SELECT * FROM {validatedTableName}");
				if (hasSearch)
				{
					sql.Append(" WHERE ");
					sql.Append(searchClause);
				}
				if (!string.IsNullOrWhiteSpace(orderBy))
				{
					sql.Append(" ORDER BY ");
					sql.Append(orderBy);
				}
				sql.Append(" LIMIT ");
				sql.Append(safeLimit);
				using var cmd = new SqliteCommand(sql.ToString(), _connection);
				if (hasSearch) cmd.Parameters.AddWithValue("@search", "%" + searchTerm + "%");
				using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
				var table = new DataTable();
				table.Load(reader);
				return table;
			}, new DataTable()).ConfigureAwait(false);
		}

		public async Task ExportTableAsync(string tableName, string searchTerm, string filePath, CancellationToken cancellationToken)
		{
			if (_disposed) return;
			var validatedTableName = ValidateTableName(tableName);
			await WithConnectionAsync(async () =>
			{
				var hasSearch = !string.IsNullOrWhiteSpace(searchTerm);
				var searchClause = GetSearchClause(validatedTableName);
				if (hasSearch && string.IsNullOrWhiteSpace(searchClause))
				{
					hasSearch = false;
				}
				var sql = new StringBuilder($"SELECT * FROM {validatedTableName}");
				if (hasSearch)
				{
					sql.Append(" WHERE ");
					sql.Append(searchClause);
				}
				var orderBy = GetDefaultOrder(validatedTableName);
				if (!string.IsNullOrWhiteSpace(orderBy))
				{
					sql.Append(" ORDER BY ");
					sql.Append(orderBy);
				}
				using var cmd = new SqliteCommand(sql.ToString(), _connection);
				if (hasSearch) cmd.Parameters.AddWithValue("@search", "%" + searchTerm + "%");
				using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
				using var writer = new StreamWriter(filePath, false, Encoding.UTF8);
				var headerWritten = false;
				while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
				{
					if (!headerWritten)
					{
						var headers = new string[reader.FieldCount];
						for (int i = 0; i < reader.FieldCount; i++)
						{
							headers[i] = CsvUtils.EscapeCsvField(reader.GetName(i));
						}
						await writer.WriteLineAsync(string.Join(",", headers)).ConfigureAwait(false);
						headerWritten = true;
					}
					var values = new string[reader.FieldCount];
					for (int i = 0; i < reader.FieldCount; i++)
					{
						var value = reader.IsDBNull(i) ? "" : reader.GetValue(i)?.ToString() ?? "";
						values[i] = CsvUtils.EscapeCsvField(value);
					}
					await writer.WriteLineAsync(string.Join(",", values)).ConfigureAwait(false);
				}
				return true;
			}, defaultValue: false, rethrow: true).ConfigureAwait(false);
		}

		private string GetDefaultOrder(string tableName)
		{
			return tableName switch
			{
				"MediaCache" => "LastScanned DESC",
				"DirectoryCache" => "LastScanned DESC",
				_ => ""
			};
		}

		private string GetSearchClause(string tableName)
		{
			return tableName switch
			{
				"MediaCache" => "Filename LIKE @search OR Directory LIKE @search OR VideoCodec LIKE @search OR AudioCodec LIKE @search OR Title LIKE @search OR Artist LIKE @search OR Genre LIKE @search OR Metadata LIKE @search",
				"DirectoryCache" => "DirectoryPath LIKE @search",
				_ => ""
			};
		}

		private static string ValidateTableName(string tableName)
		{
			if (string.IsNullOrWhiteSpace(tableName) || !SupportedTableNames.Contains(tableName))
			{
				throw new ArgumentException("Invalid table name", nameof(tableName));
			}

			return tableName;
		}

		private int ExecuteScalarInt(string sql)
		{
			using var cmd = new SqliteCommand(sql, _connection);

			return Convert.ToInt32(cmd.ExecuteScalar());
		}

		private long ExecuteScalarLong(string sql)
		{
			using var cmd = new SqliteCommand(sql, _connection);

			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		private static VideoFileInfo ReadFileFromKnownColumns(SqliteDataReader reader)
		{
			var metadataJson = ReadKnownString(reader, 30);
			var metadata = new Dictionary<string, string>();
			if (!string.IsNullOrWhiteSpace(metadataJson))
			{
				try
				{
					metadata = JsonConvert.DeserializeObject<Dictionary<string, string>>(metadataJson) ?? new Dictionary<string, string>();
				}
				catch
				{
					metadata = new Dictionary<string, string>();
				}
			}

			return new VideoFileInfo
			{
				FilePath = ReadKnownString(reader, 0),
				Filename = ReadKnownString(reader, 1),
				Extension = ReadKnownString(reader, 2),
				Directory = ReadKnownString(reader, 3),
				FileSize = ReadKnownLong(reader, 4),
				LastModified = ReadKnownDateTime(reader, 5),
				LastAccessed = ReadKnownDateTime(reader, 6),
				CreationDate = ReadKnownDateTime(reader, 7),
				LastScanned = ReadKnownDateTime(reader, 8),
				FileHash = ReadKnownString(reader, 9),
				DurationMs = ReadKnownLong(reader, 10),
				Width = (int)ReadKnownLong(reader, 11),
				Height = (int)ReadKnownLong(reader, 12),
				FrameRate = ReadKnownDouble(reader, 13),
				VideoBitrate = ReadKnownLong(reader, 14),
				VideoCodec = ReadKnownString(reader, 15),
				FormatName = ReadKnownString(reader, 16),
				PixelFormat = ReadKnownString(reader, 17),
				AspectRatio = ReadKnownString(reader, 18),
				HasAudio = ReadKnownLong(reader, 19) == 1,
				AudioChannels = (int)ReadKnownLong(reader, 20),
				AudioSampleRate = (int)ReadKnownLong(reader, 21),
				AudioBitrate = ReadKnownLong(reader, 22),
				AudioCodec = ReadKnownString(reader, 23),
				Title = ReadKnownString(reader, 24),
				Artist = ReadKnownString(reader, 25),
				Album = ReadKnownString(reader, 26),
				Genre = ReadKnownString(reader, 27),
				Comment = ReadKnownString(reader, 28),
				ThumbnailPath = ReadKnownString(reader, 29),
				Metadata = metadata,
				ProbingError = ReadKnownLong(reader, 31) == 1,
				ProbeErrorMessage = ReadKnownString(reader, 32),
				ScanCount = (int)ReadKnownLong(reader, 33)
			};
		}

		private static string ReadKnownString(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);

		private static long ReadKnownLong(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? 0L : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

		private static double ReadKnownDouble(SqliteDataReader reader, int ordinal) =>
			reader.IsDBNull(ordinal) ? 0d : Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

		private static DateTime ReadKnownDateTime(SqliteDataReader reader, int ordinal)
		{
			if (reader.IsDBNull(ordinal)) return DateTime.MinValue;
			var value = reader.GetValue(ordinal)?.ToString();
			if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed))
			{
				return parsed;
			}
			return DateTime.MinValue;
		}

		private static int GetOrdinalSafe(IDataRecord reader, string column)
		{
			try
			{
				return reader.GetOrdinal(column);
			}
			catch
			{
				return -1;
			}
		}

		private static string GetSafeString(IDataRecord reader, string column)
		{
			var ordinal = GetOrdinalSafe(reader, column);
			if (ordinal < 0 || reader.IsDBNull(ordinal)) return string.Empty;
			return reader.GetString(ordinal);
		}

		private static (List<(string Name, long Length, long LastWriteTicks)> Files, List<(string Name, long LastWriteTicks)> Directories) EnumerateTopLevelEntries(
			string directoryPath,
			CancellationToken cancellationToken)
		{
			var files = new List<(string Name, long Length, long LastWriteTicks)>();
			var directories = new List<(string Name, long LastWriteTicks)>();
			if (!Directory.Exists(directoryPath)) return (files, directories);

			var enumerable = new FileSystemEnumerable<(string Name, long Length, long LastWriteTicks, bool IsDirectory)>(
				directoryPath,
				static (ref FileSystemEntry entry) => (
					entry.FileName.ToString(),
					entry.IsDirectory ? 0L : entry.Length,
					entry.LastWriteTimeUtc.UtcTicks,
					entry.IsDirectory),
				TopLevelEnumerationOptions);

			foreach (var item in enumerable)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (item.IsDirectory)
				{
					directories.Add((item.Name, item.LastWriteTicks));
				}
				else
				{
					files.Add((item.Name, item.Length, item.LastWriteTicks));
				}
			}

			files.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
			directories.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
			return (files, directories);
		}

		private static Task<string> ComputeDirectoryHashAsync(string directoryPath, CancellationToken cancellationToken)
		{
			if (!Directory.Exists(directoryPath)) return Task.FromResult(string.Empty);

			using var sha = SHA256.Create();
			var buffer = new List<byte>();
			using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(Constants.DirectoryScanTimeoutSeconds));
			using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
			var (files, directories) = EnumerateTopLevelEntries(directoryPath, linked.Token);
			foreach (var file in files)
			{
				linked.Token.ThrowIfCancellationRequested();
				buffer.AddRange(Encoding.UTF8.GetBytes(file.Name));
				buffer.AddRange(BitConverter.GetBytes(file.Length));
				buffer.AddRange(BitConverter.GetBytes(file.LastWriteTicks));
				if (buffer.Count > 8192)
				{
					sha.TransformBlock(buffer.ToArray(), 0, buffer.Count, null, 0);
					buffer.Clear();
				}
			}
			foreach (var directory in directories)
			{
				linked.Token.ThrowIfCancellationRequested();
				buffer.AddRange(Encoding.UTF8.GetBytes(directory.Name));
				buffer.AddRange(BitConverter.GetBytes(directory.LastWriteTicks));
				if (buffer.Count > 8192)
				{
					sha.TransformBlock(buffer.ToArray(), 0, buffer.Count, null, 0);
					buffer.Clear();
				}
			}
			if (buffer.Count > 0)
			{
				sha.TransformBlock(buffer.ToArray(), 0, buffer.Count, null, 0);
			}
			sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
			return Task.FromResult(Convert.ToHexString(sha.Hash ?? Array.Empty<byte>()));
		}

		private static bool IsDriveReady(string root)
		{
			try
			{
				if (root.StartsWith(@"\\"))
				{
					return Directory.Exists(root);
				}
				var drive = new DriveInfo(root);
				return drive.IsReady;
			}
			catch
			{
				return false;
			}
		}

		private readonly record struct DirectorySentinel(int FileCount, long MaxWriteUtcTicks, string TopLevelFingerprint);

		private static string SerializeSentinel(DirectorySentinel sentinel) =>
			$"{sentinel.FileCount}|{sentinel.MaxWriteUtcTicks}|{sentinel.TopLevelFingerprint}";

		private static Task<DirectorySentinel> ComputeDirectorySentinelAsync(string directoryPath, CancellationToken cancellationToken)
		{
			if (!Directory.Exists(directoryPath)) return Task.FromResult(new DirectorySentinel(0, 0, string.Empty));

			var (files, directories) = EnumerateTopLevelEntries(directoryPath, cancellationToken);
			int fileCount = 0;
			long maxTicks = 0;
			var fingerprint = new StringBuilder();
			foreach (var file in files)
			{
				cancellationToken.ThrowIfCancellationRequested();
				fileCount++;
				if (file.LastWriteTicks > maxTicks) maxTicks = file.LastWriteTicks;
				fingerprint.Append(file.Name).Append('|').Append(file.Length).Append(';');
			}
			foreach (var directory in directories)
			{
				cancellationToken.ThrowIfCancellationRequested();
				fingerprint.Append('[').Append(directory.Name).Append('|').Append(directory.LastWriteTicks).Append(']');
			}
			return Task.FromResult(new DirectorySentinel(fileCount, maxTicks, fingerprint.ToString()));
		}

		private static EnumerationOptions TopLevelEnumerationOptions => new()
		{
			RecurseSubdirectories = false,
			IgnoreInaccessible = true,
			AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
		};

		private Task<T> WithReadLockAsync<T>(Func<Task<T>> action, T defaultValue = default!) =>
			WithConnectionAsync(action, defaultValue);

		private Task<T> WithWriteLockAsync<T>(Func<Task<T>> action, T defaultValue = default!) =>
			WithConnectionAsync(action, defaultValue);

		/// <summary>Runs <paramref name="action"/> with exclusive use of the connection. Failures are logged and
		/// mapped to <paramref name="defaultValue"/> unless <paramref name="rethrow"/> is set.</summary>
		private async Task<T> WithConnectionAsync<T>(Func<Task<T>> action, T defaultValue = default!, bool rethrow = false)
		{
			if (_disposed) return defaultValue;
			try
			{
				await _dbGate.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
			{
				return defaultValue;
			}

			try
			{
				for (int attempt = 0; attempt < 2; attempt++)
				{
					if (_disposed || _connection == null) return defaultValue;
					try
					{
						return await action().ConfigureAwait(false);
					}
					catch (SqliteException ex) when (attempt == 0 && ex.SqliteErrorCode is 11 or 26)
					{
						Logger.Log(Logger.Level.Warning, $"Disk cache corruption detected after open ({ex.Message}); quarantining and recreating {_dbPath}");
						try { _connection?.Close(); } catch { }
						try { _connection?.Dispose(); } catch { }
						_connection = null;
						QuarantineCorruptFiles(_dbPath);
						OpenAndInitializeDatabase(_isNetwork);
						var notice = UiStrings.Format("Db_DiskCacheQuarantined", Path.GetFileName(_dbPath));
						DatabaseQuarantined?.Invoke(notice);
						AnyDatabaseQuarantined?.Invoke(notice);
					}
				}
				return defaultValue;
			}
			catch (Exception ex) when (!rethrow)
			{
				Logger.Log(Logger.Level.Warning, $"Disk cache operation failed: {ex.Message}");
				return defaultValue;
			}
			finally
			{
				_dbGate.Release();
			}
		}
	}
}


