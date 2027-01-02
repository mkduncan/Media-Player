using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using MediaPlayer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>A fault while the playlist database empties its log or closes can lose a playlist.</summary>
	[Collection("DiskDatabase")]
	public sealed class PlaylistDatabaseClosing122Tests : IDisposable
	{
		private const string Film = @"C:\media\film.mp4";
		private readonly string _dir = Directory.CreateTempSubdirectory("mp_closing_").FullName;
		private string DbPath => Path.Combine(_dir, "playlist.db");

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			Directory.Delete(_dir, recursive: true);
		}

		private static SqliteConnection Open(string path)
		{
			var connection = new SqliteConnection($"Data Source={path};Pooling=False");
			connection.Open();
			return connection;
		}

		private static void Execute(SqliteConnection connection, string sql)
		{
			using var command = new SqliteCommand(sql, connection);
			command.ExecuteNonQuery();
		}

		private static long Read(SqliteConnection connection, string sql)
		{
			using var command = new SqliteCommand(sql, connection);
			return Convert.ToInt64(command.ExecuteScalar());
		}

		/// <summary>Starts a write that cannot go on while <paramref name="blocker"/> writes, and a read that waits for its turn.</summary>
		private static (Task<VideoBookmark?> Running, Task<VideoFileInfo?> Waiting) StartBlockedWrite(PlaylistDatabase db, SqliteConnection blocker)
		{
			Execute(blocker, "BEGIN IMMEDIATE;");
			var running = Task.Run(() => db.AddBookmarkAsync(Film, "kept", 1234));
			var clock = Stopwatch.StartNew();
			Task<VideoFileInfo?> waiting;
			do
			{
				Assert.True(clock.ElapsedMilliseconds < 20_000, "The write never began.");
				waiting = db.GetFileAsync(Film);
			}
			while (waiting.IsCompleted);
			Assert.False(running.IsCompleted);
			return (running, waiting);
		}

		[Fact]
		public async Task Closing_LetsTheRunningWriteFinish_AndEndsWhatWaits()
		{
			var db = new PlaylistDatabase(DbPath);
			Task closing;
			Task<VideoBookmark?> running;
			using (var blocker = Open(DbPath))
			{
				(running, var waiting) = StartBlockedWrite(db, blocker);
				closing = Task.Run(db.Dispose);

				Assert.Null(await waiting.WaitAsync(TimeSpan.FromSeconds(4)));
				await Assert.ThrowsAsync<ObjectDisposedException>(() => db.GetAllTrackedFilePathsAsync());
				Assert.False(running.IsCompleted);
				Assert.False(closing.IsCompleted);
				Execute(blocker, "COMMIT;");
				Assert.NotNull(await running.WaitAsync(TimeSpan.FromSeconds(20)));
				await closing.WaitAsync(TimeSpan.FromSeconds(20));
			}

			// Nothing holds the file any more, and the last write is in it.
			var moved = Path.Combine(_dir, "moved.db");
			File.Move(DbPath, moved);
			Assert.False(File.Exists(DbPath + "-wal"));
			using var reopened = new PlaylistDatabase(moved);
			Assert.Equal(1234, Assert.Single(await reopened.GetBookmarksAsync(Film)).PositionMs);
		}

		[Fact]
		public async Task Closing_DoesNotWaitForever_AndLeavesTheFileToTheWriteThatIsStuck()
		{
			var logPath = Path.Combine(_dir, "player.log");
			var db = new PlaylistDatabase(DbPath);
			using (var blocker = Open(DbPath))
			{
				var (running, _) = StartBlockedWrite(db, blocker);
				Logger.Initialize(logPath);
				var clock = Stopwatch.StartNew();
				try
				{
					await Task.Run(db.Dispose).WaitAsync(TimeSpan.FromSeconds(20));
				}
				finally
				{
					Logger.Shutdown();
				}
				Assert.InRange(clock.ElapsedMilliseconds, 4_500, 20_000);
				Assert.Contains("The playlist database is still at work and was not closed.", File.ReadAllText(logPath, Encoding.UTF8));
				Assert.False(running.IsCompleted);
				Execute(blocker, "COMMIT;");
				Assert.NotNull(await running.WaitAsync(TimeSpan.FromSeconds(20)));
			}
			// In the program its end closes the file.
			((SqliteConnection)typeof(PlaylistDatabase).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(db)!).Dispose();
			using var reopened = new PlaylistDatabase(DbPath);
			Assert.Single(await reopened.GetBookmarksAsync(Film));
		}

		[Theory]
		[InlineData(1, 0)]
		[InlineData(3, 2)]
		public void EmptyingTheLog_AsksAgainAfterEachPause_ThenGivesUp(int attempts, int expectedPauses)
		{
			using var writer = Open(DbPath);
			using var reader = Open(DbPath);
			BlockLog(writer, reader);

			int pauses = 0;
			var error = Assert.Throws<IOException>(() => PlaylistDatabase.CheckpointWalTruncateOrThrow(writer, attempts, () => pauses++));
			Assert.Equal(expectedPauses, pauses);
			Assert.Contains("busy=1, log=", error.Message, StringComparison.Ordinal);
			Assert.Equal(4321, Read(writer, "PRAGMA busy_timeout;"));
			Assert.True(new FileInfo(DbPath + "-wal").Length > 0);
		}

		[Fact]
		public void EmptyingTheLog_StopsAsSoonAsItWorked()
		{
			using var writer = Open(DbPath);
			using var reader = Open(DbPath);
			BlockLog(writer, reader);

			int pauses = 0;
			PlaylistDatabase.CheckpointWalTruncateOrThrow(writer, 5, () =>
			{
				if (++pauses == 2) Execute(reader, "COMMIT;");
			});
			Assert.Equal(2, pauses);
			Assert.Equal(0, new FileInfo(DbPath + "-wal").Length);
			Assert.Equal(4321, Read(writer, "PRAGMA busy_timeout;"));
			Assert.Equal(2, Read(writer, "SELECT COUNT(*) FROM T;"));
		}

		[Fact]
		public void EmptyingTheLog_InsideATransaction_FailsSoon()
		{
			using var writer = Open(DbPath);
			using var reader = Open(DbPath);
			BlockLog(writer, reader);
			Execute(reader, "COMMIT;");

			Execute(writer, "BEGIN IMMEDIATE;");
			var clock = Stopwatch.StartNew();
			Assert.Throws<SqliteException>(() => PlaylistDatabase.CheckpointWalTruncateOrThrow(writer));
			Assert.InRange(clock.ElapsedMilliseconds, 0, 15_000);
			Assert.Equal(4321, Read(writer, "PRAGMA busy_timeout;"));
		}

		/// <summary>A read that began before the last write keeps the log from being emptied.</summary>
		private static void BlockLog(SqliteConnection writer, SqliteConnection reader)
		{
			Execute(writer, "PRAGMA journal_mode=WAL;");
			Execute(writer, "PRAGMA busy_timeout=4321;");
			Execute(writer, "CREATE TABLE T(Id INTEGER PRIMARY KEY); INSERT INTO T VALUES (1);");
			Execute(reader, "BEGIN;");
			Assert.Equal(1, Read(reader, "SELECT COUNT(*) FROM T;"));
			Execute(writer, "INSERT INTO T VALUES (2);");
		}
	}
}
