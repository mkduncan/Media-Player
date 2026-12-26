using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>Taking back "Clear Playlist" while some of the saved files are on a drive that is not there.</summary>
	[Collection("DiskDatabase")]
	public sealed class ClearUndo117Tests : IDisposable
	{
		private const string Order = "x0.mp4 a.mp4 x1.mp4 x2.mp4 b.mp4 x3.mp4";
		private readonly string _root = Path.Combine(Path.GetTempPath(), $"mp_clear_{Guid.NewGuid():N}");
		// A drive letter that stands for a folder disappears like the letter of a drive that is unplugged.
		private readonly string _letter = "PQRSTUVWXY".First(c => !Directory.Exists($"{c}:\\")) + ":";
		private readonly string _stick;

		public ClearUndo117Tests()
		{
			_stick = Path.Combine(_root, "stick");
			Directory.CreateDirectory(_stick);
			foreach (var name in Order.Split(' ')) File.WriteAllBytes(Path.Combine(name[0] == 'x' ? _stick : _root, name), new byte[] { 0, 0, 0, 1 });
		}

		public void Dispose()
		{
			Unplug();
			try { Directory.Delete(_root, true); } catch (IOException) { }
		}

		[Fact]
		public void UndoOfClear_BringsBackTheHiddenEntriesWithTheirPlaceAndBookmarks()
		{
			SaveSixEntries();
			WithProgram((form, db) =>
			{
				Assert.Equal("a.mp4 b.mp4", Shown(form));
				for (int round = 0; round < 2; round++)
				{
					// The second round takes back what "Redo" has cleared.
					if (round == 0) StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
					else StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());
					Assert.Equal(string.Empty, Saved(db));
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal("a.mp4 b.mp4", Shown(form));
					Assert.Equal(Order, Saved(db));
				}
			});

			// After a restart with the drive.
			PlugIn();
			WithProgram((form, db) =>
			{
				Assert.Equal(Order, Shown(form));
				var x1 = Path.Combine(_letter + "\\", "x1.mp4");
				Assert.Equal(1_234, Assert.Single(StaTestHelper.WaitPumping(db.GetBookmarksAsync(x1))).PositionMs);
				Assert.Equal(60_000, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(x1)));
				var saved = StaTestHelper.WaitPumping(db.GetFileAsync(x1))!;
				Assert.Equal(7_001, saved.DurationMs);
				Assert.Equal("Title of x1", saved.Metadata["title"]);
			});
		}

		[Fact]
		public void UndoOfClear_ShowsTheHiddenEntriesAtOnceWhenTheDriveIsBack()
		{
			SaveSixEntries();
			WithProgram((form, db) =>
			{
				StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
				PlugIn();
				StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
				Assert.Equal(Order, Shown(form));
				Assert.Equal(Order, Saved(db));
			});
		}

		[Fact]
		public void Clear_WithOnlyHiddenEntries_CanBeTakenBack()
		{
			SaveSixEntries("x0.mp4", "x1.mp4");
			WithProgram((form, db) =>
			{
				Assert.Equal(string.Empty, Shown(form));
				StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
				Assert.Equal(string.Empty, Saved(db));
				Assert.True(form.CanUndoPlaylistEditForTests);
				StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
				Assert.Equal("x0.mp4 x1.mp4", Saved(db));

				StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
				StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
				Assert.False(form.CanUndoPlaylistEditForTests);
			});
			SaveSixEntries();
			WithProgram((form, db) =>
			{
				StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
				StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
				// The second clearing had nothing to clear.
				StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
				Assert.Equal(Order, Saved(db));
				Assert.False(form.CanUndoPlaylistEditForTests);
			});
		}

		[Fact]
		public async Task HiddenRows_ComeBackWholeAndBehindTheFileTheyFollowed()
		{
			var path = Path.Combine(_root, "rows.db");
			VideoFileInfo Make(string name) => new() { FilePath = @"C:\v\" + name, Filename = name, Directory = @"C:\v", DurationMs = 1_000 };
			using var db = new PlaylistDatabase(path);
			await db.ReplaceAllMediaFilesAsync("x1 a x2 x3 b x4".Split(' ').Select(Make).ToList());
			// A row that older versions left behind for its data, and one without any.
			Execute(path, "UPDATE MediaFiles SET InPlaylist = 0, LastPlayed = 'then', FaceScanHash = 'hash', FaceSubjectsSummary = 'faces', Metadata = '{\"k\":\"v\"}' WHERE Filename = 'x2';");
			Execute(path, "UPDATE MediaFiles SET LastPlayed = NULL, FaceScanHash = NULL, FaceSubjectsSummary = NULL, Metadata = NULL, DurationMs = NULL WHERE Filename = 'x3';");
			var before = Rows(path);

			var hidden = await db.GetHiddenRowsAsync(new[] { @"C:\V\A", @"C:\v\b" });
			Assert.Equal("x1< x2<a x3<a x4<b", string.Join(' ', hidden.Select(row => $"{row.File.Filename}<{row.After[(row.After.LastIndexOf('\\') + 1)..]}")).Replace("A", "a", StringComparison.Ordinal));
			Assert.Equal(new[] { true, false, true, true }, hidden.Select(row => row.InPlaylist));

			await db.ClearAllMediaFilesAsync();
			// n is new, b comes first now, and x4 has been added again in the meantime.
			Assert.Equal(4, await db.ReplaceAllMediaFilesAsync("b a n X4".Split(' ').Select(Make).ToList(), Array.Empty<string>(), hidden));
			Assert.Equal("x1 b a x2 x3 n X4", string.Join(' ', Rows(path).Select(row => row.Split('|')[1])));
			foreach (var name in new[] { "x1", "x2", "x3" })
			{
				Assert.Equal(before.Single(row => row.Contains($"|{name}|")), Rows(path).Single(row => row.Contains($"|{name}|")));
			}

			// Some of them are there again, so the others follow those.
			await db.ClearAllMediaFilesAsync();
			await db.ReplaceAllMediaFilesAsync("x1 a x2 b".Split(' ').Select(Make).ToList(), Array.Empty<string>(), hidden);
			Assert.Equal("x1 a x2 x3 b x4", string.Join(' ', Rows(path).Select(row => row.Split('|')[1])));

			// Without the file that they followed they go first, and are not lost.
			await db.ClearAllMediaFilesAsync();
			await db.ReplaceAllMediaFilesAsync(new[] { Make("n") }, Array.Empty<string>(), hidden);
			Assert.Equal("x1 x2 x3 x4 n", string.Join(' ', Rows(path).Select(row => row.Split('|')[1])));
		}

		private static void Execute(string database, string sql)
		{
			using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
			connection.Open();
			using var command = new SqliteCommand(sql, connection);
			Assert.Equal(1, command.ExecuteNonQuery());
		}

		private static List<string> Rows(string database)
		{
			using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
			connection.Open();
			using var command = new SqliteCommand("SELECT * FROM MediaFiles ORDER BY rowid;", connection);
			using var reader = command.ExecuteReader();
			var rows = new List<string>();
			while (reader.Read()) rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i))));
			return rows;
		}

		/// <summary>Saves the entries, some of them on the drive, and takes the drive away.</summary>
		private void SaveSixEntries(params string[] names)
		{
			if (names.Length == 0) names = Order.Split(' ');
			Directory.CreateDirectory(Path.Combine(_root, "data"));
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_root, "data"));
			using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
			var files = names.Select((name, i) =>
			{
				var folder = name[0] == 'x' ? _letter + "\\" : _root;
				var stem = Path.GetFileNameWithoutExtension(name);
				return new VideoFileInfo
				{
					FilePath = Path.Combine(folder, name), Filename = name, Directory = folder, DurationMs = 7_000 + (stem[^1] - '0'),
					Metadata = new Dictionary<string, string> { ["title"] = "Title of " + stem }
				};
			}).ToList();
			db.ReplaceAllMediaFilesAsync(files).GetAwaiter().GetResult();
			var x1 = Path.Combine(_letter + "\\", "x1.mp4");
			if (db.GetBookmarksAsync(x1).GetAwaiter().GetResult().Count == 0) db.AddBookmarkAsync(x1, "Mark", 1_234).GetAwaiter().GetResult();
			db.SavePlaybackPositionAsync(x1, 60_000, 600_000).GetAwaiter().GetResult();
			Unplug();
		}

		private void WithProgram(Action<MainForm, PlaylistDatabase> check)
		{
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_root, "data"));
			StaTestHelper.Run(() =>
			{
				using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
				using var backend = new FakePlaybackBackend();
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				form.AttachPlaylistDatabaseForTests(db);
				form.Show();
				StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
				check(form, db);
			});
		}

		private static string Shown(MainForm form) => string.Join(' ', form.GetPlaylistSnapshotForTests().Select(f => f.Filename));

		private static string Saved(PlaylistDatabase db) => string.Join(' ', StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Select(f => f.Filename));

		private void PlugIn() => Subst(_letter, _stick);
		private void Unplug() => Subst(_letter, "/D");

		private static void Subst(string letter, string target)
		{
			using var process = Process.Start(new ProcessStartInfo("subst.exe") { ArgumentList = { letter, target }, CreateNoWindow = true, UseShellExecute = false })!;
			process.WaitForExit();
		}
	}
}
