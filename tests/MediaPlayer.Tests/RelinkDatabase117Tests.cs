using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>Moving the rows of a folder in the database, without the program around it.</summary>
	[Collection("DiskDatabase")]
	public sealed class RelinkDatabase117Tests : IDisposable
	{
		private readonly string _root = Path.Combine(Path.GetTempPath(), $"mp_relinkdb_{Guid.NewGuid():N}");
		private readonly string _path;

		public RelinkDatabase117Tests()
		{
			Directory.CreateDirectory(Path.Combine(_root, "new"));
			_path = Path.Combine(_root, "playlist.db");
		}

		public void Dispose()
		{
			try { Directory.Delete(_root, true); } catch (IOException) { }
		}

		[Fact]
		public async Task EveryKindOfRow_MovesToTheNewPath()
		{
			File.WriteAllText(Path.Combine(_root, "new", "a.srt"), "1");
			using var db = new PlaylistDatabase(_path);
			AddFile("old/a"); AddFile("old/b"); AddFile("old/c");
			AddBookmark("old/a", "One", 1); AddBookmark("old/a", "Two", 2); AddBookmark("old/b", "One", 1);
			AddPosition("old/a", 10, "2026-01-01"); AddPosition("old/b", 20, "2026-01-01");
			AddTracks("old/a", "old/a.srt", "2026-01-01"); AddTracks("old/b", "old/b.srt", "2026-01-01"); AddTracks("old/c", "", "2026-01-01");
			AddFace("old/a", 1); AddFace("old/a", 2); AddFace("old/b", 1);

			var result = await db.RelinkPathsAsync(Map("a", "b"), Path.Combine(_root, "old"), Path.Combine(_root, "new"));

			Assert.Equal(new FolderRelinkResult(2, 3, 2, 2, 3), result);
			Assert.Equal(new[] { "new/a in new, 1", "new/b in new, 1", "old/c in old, 1" }, Files());
			Assert.Equal(new[] { "new/a One 1", "new/a Two 2", "new/b One 1" }, Read("SELECT FilePath || ' ' || Name || ' ' || PositionMs FROM Bookmarks ORDER BY Id;"));
			Assert.Equal(new[] { "new/a 10", "new/b 20" }, Positions());
			// The subtitle of b is not at its new place, so its old path stays.
			Assert.Equal(new[] { "new/a new/a.srt", "new/b old/b.srt", "old/c " }, Tracks());
			Assert.Equal(new[] { "new/a 1", "new/a 2", "new/b 1" }, Faces());
			Assert.Equal(new[] { "new/a", "new/b", "old/c" }, (await db.GetAllTrackedFilePathsAsync()).Select(Short).Order(StringComparer.Ordinal));
		}

		[Fact]
		public async Task WhenBothPathsHaveRows_OneOfEachKindIsKept()
		{
			using var db = new PlaylistDatabase(_path);
			// a: the old entry is the first one. b: the new one is. c: the new row is no entry. d: the old one is none. e: neither is one, and it must not come back.
			AddFile("old/a"); AddFile("new/a");
			AddFile("new/b"); AddFile("old/b");
			AddFile("new/c", inPlaylist: 0); AddFile("old/c");
			AddFile("old/d", inPlaylist: 0); AddFile("new/d");
			AddFile("old/e", inPlaylist: 0); AddFile("new/e", inPlaylist: 0);
			AddBookmark("old/a", "One", 1); AddBookmark("old/a", "One", 2); AddBookmark("old/a", "Two", 1); AddBookmark("new/a", "One", 1);
			AddPosition("old/a", 10, "2026-01-02"); AddPosition("new/a", 11, "2026-01-01");
			AddPosition("old/b", 20, "2026-01-01"); AddPosition("new/b", 21, "2026-01-02");
			AddPosition("old/c", 30, "2026-01-01"); AddPosition("new/c", 31, "2026-01-01");
			AddTracks("old/a", "x", "2026-01-02"); AddTracks("new/a", "y", "2026-01-01");
			AddTracks("old/b", "x", "2026-01-01"); AddTracks("new/b", "y", "2026-01-02");
			AddTracks("old/c", "x", "2026-01-01"); AddTracks("new/c", "y", "2026-01-01");
			AddFace("old/a", 1); AddFace("old/a", 2); AddFace("new/a", 7); AddFace("old/b", 3);

			var result = await db.RelinkPathsAsync(Map("a", "b", "c", "d", "e"));

			Assert.Equal(new FolderRelinkResult(5, 2, 1, 1, 1), result);
			Assert.Equal(new[] { "new/a in new, 1", "new/b in new, 1", "new/c in new, 1", "new/d in new, 1", "new/e in new, 0" }, Files());
			Assert.Equal(new[] { "1", "3", "6", "8", "10" }, Read("SELECT DurationMs FROM MediaFiles ORDER BY rowid;"));
			Assert.Equal(new[] { "new/a One 2", "new/a Two 1", "new/a One 1" }, Read("SELECT FilePath || ' ' || Name || ' ' || PositionMs FROM Bookmarks ORDER BY Id;"));
			Assert.Equal(new[] { "new/a 10", "new/b 21", "new/c 31" }, Positions());
			Assert.Equal(new[] { "new/a x", "new/b y", "new/c y" }, Tracks());
			Assert.Equal(new[] { "new/a 7", "new/b 3" }, Faces());
		}

		[Fact]
		public async Task EverySpellingOfAPath_IsFoundAndMoved()
		{
			File.WriteAllText(Full("new/a"), "1");
			using var db = new PlaylistDatabase(_path);
			AddFile("old/a"); AddBookmark("old/a", "One", 1);
			// As another program may have written it.
			AddBookmark("OLD/A", "Two", 2); AddPosition("OLD/A", 10, "2026-01-01");

			var tracked = await db.GetAllTrackedFilePathsAsync();
			Assert.Equal(new[] { "OLD/A", "old/a" }, tracked.Select(Short).Order(StringComparer.Ordinal));
			var mappings = FolderRelinkPlanner.BuildRelinkMappings(tracked, Path.Combine(_root, "old"), Path.Combine(_root, "new"));
			Assert.Equal(new FolderRelinkResult(1, 2, 1, 0, 0), await db.RelinkPathsAsync(mappings));

			// One spelling is left, so that both bookmarks belong to the file.
			var moved = Assert.Single(await db.GetAllTrackedFilePathsAsync());
			Assert.Equal(Full("new/a"), moved, ignoreCase: true);
			Assert.Equal(new[] { "One", "Two" }, (await db.GetBookmarksAsync(moved)).Select(bookmark => bookmark.Name));
		}

		[Fact]
		public async Task MappingsThatMoveNothing_AreSkipped()
		{
			using var db = new PlaylistDatabase(_path);
			AddFile("old/a"); AddBookmark("old/a", "One", 1); AddPosition("old/a", 10, "2026-01-01"); AddTracks("old/a", "", "2026-01-01"); AddFace("old/a", 1);
			var before = await db.GetAllTrackedFilePathsAsync();

			Assert.Equal(default, await db.RelinkPathsAsync(null));
			Assert.Equal(default, await db.RelinkPathsAsync(Array.Empty<(string, string)>()));
			Assert.Equal(default, await db.RelinkPathsAsync(new[] { (Full("old/a"), " "), (" ", Full("new/a")), (Full("old/a"), Full("OLD/A")), (Full("old/z"), Full("new/z")) }));

			Assert.Equal(before, await db.GetAllTrackedFilePathsAsync());
			Assert.Equal(new[] { "old/a in old, 1" }, Files());
			// The ones that do nothing do not end the others.
			Assert.Equal(new FolderRelinkResult(1, 1, 1, 1, 1), await db.RelinkPathsAsync(new[] { (" ", Full("new/a")), (Full("old/a"), Full("new/a")) }));
		}

		[Fact]
		public async Task AFailure_IsThrownAndChangesNothing()
		{
			using var db = new PlaylistDatabase(_path);
			AddFile("old/a"); AddFace("old/a", 1);
			Run("CREATE TRIGGER no_faces BEFORE UPDATE ON VideoFaceSubjects BEGIN SELECT RAISE(ABORT, 'not now'); END;");
			await Assert.ThrowsAsync<SqliteException>(() => db.RelinkPathsAsync(Map("a")));
			Assert.Equal(new[] { "old/a in old, 1" }, Files());
			Run("DROP TRIGGER no_faces;");
			Assert.Equal(new FolderRelinkResult(1, 0, 0, 0, 1), await db.RelinkPathsAsync(Map("a")));
		}

		[Fact]
		public async Task TrackedPaths_ComeFromEveryTable_WithoutFingerprintsAndBlanks()
		{
			using var db = new PlaylistDatabase(_path);
			AddFile("old/a"); AddBookmark("old/b", "One", 1); AddBookmark("old/a", "One", 1);
			AddPosition("old/c", 1, "2026-01-01"); AddTracks("old/d", "", "2026-01-01"); AddFace("old/e", 1);
			Run("INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc) VALUES ('fingerprint:12', 'x', 1, ''), ('  ', 'x', 1, ''), ('', 'x', 1, '');");
			Assert.Equal(new[] { "old/a", "old/b", "old/c", "old/d", "old/e" }, (await db.GetAllTrackedFilePathsAsync()).Select(Short).Order(StringComparer.Ordinal));
		}

		private string Full(string name) => Path.Combine(_root, name.Replace('/', '\\') + ".mp4");

		private string Short(string text) => text.Replace(_root + "\\", "", StringComparison.Ordinal).Replace(".mp4", "", StringComparison.Ordinal).Replace('\\', '/');

		private (string, string)[] Map(params string[] names) => names.Select(name => (Full("old/" + name), Full("new/" + name))).ToArray();

		private int _files;

		private void AddFile(string name, int inPlaylist = 1) => Run(
			"INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES (@0, @1, @2, @3, @4);",
			Full(name), Path.GetFileName(Full(name)), Path.GetDirectoryName(Full(name))!, ++_files, inPlaylist);

		private void AddBookmark(string name, string text, long ms) => Run("INSERT INTO Bookmarks (FilePath, Name, PositionMs, CreatedUtc) VALUES (@0, @1, @2, '');", Full(name), text, ms);

		private void AddPosition(string name, long ms, string date) => Run("INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc) VALUES (@0, @1, 100, @2);", Full(name), ms, date);

		private void AddTracks(string name, string subtitle, string date) => Run(
			"INSERT INTO MediaTrackPreferences (FilePath, ExternalSubtitlePath, UpdatedUtc) VALUES (@0, @1, @2);",
			Full(name), subtitle.Contains('/') ? Path.Combine(_root, subtitle.Replace('/', '\\')) : subtitle, date);

		private void AddFace(string name, int id) => Run("INSERT INTO VideoFaceSubjects (FilePath, LocalSubjectId, SubjectKey) VALUES (@0, @1, 'someone');", Full(name), id);

		private List<string> Files() => Read("SELECT FilePath || ' in ' || Directory || ', ' || InPlaylist FROM MediaFiles ORDER BY rowid;");

		private List<string> Positions() => Read("SELECT FilePath || ' ' || PositionMs FROM PlaybackPositions ORDER BY FilePath;");

		private List<string> Tracks() => Read("SELECT FilePath || ' ' || ExternalSubtitlePath FROM MediaTrackPreferences ORDER BY FilePath;");

		private List<string> Faces() => Read("SELECT FilePath || ' ' || LocalSubjectId FROM VideoFaceSubjects ORDER BY FilePath, LocalSubjectId;");

		private void Run(string sql, params object[] values)
		{
			using var connection = Open();
			using var command = Command(connection, sql, values);
			command.ExecuteNonQuery();
		}

		private List<string> Read(string sql)
		{
			using var connection = Open();
			using var command = Command(connection, sql);
			using var reader = command.ExecuteReader();
			var rows = new List<string>();
			while (reader.Read()) rows.Add(Short(reader.GetString(0)));
			return rows;
		}

		private SqliteConnection Open()
		{
			var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
			connection.Open();
			return connection;
		}

		private static SqliteCommand Command(SqliteConnection connection, string sql, params object[] values)
		{
			var command = new SqliteCommand(sql, connection);
			for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("@" + i, values[i]);
			return command;
		}
	}
}
