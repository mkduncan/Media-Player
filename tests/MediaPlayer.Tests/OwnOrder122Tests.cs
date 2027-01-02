using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>The order that the user gives the list: how places are given, kept by the database, and moved in the window.</summary>
	[Collection("DiskDatabase")]
	public sealed class OwnOrder122Tests
	{
		private static OwnOrder Order(string names) => OwnOrder.None.WithAtEnd(names.Select(name => name.ToString()));

		private static string Names(OwnOrder order, string all) =>
			string.Concat(order.Sort(all.Select(name => new VideoFileInfo { FilePath = name.ToString() }).ToList()).Files.Select(file => file.FilePath));

		[Theory]
		[InlineData("b", "c", "d", "acbde")]
		[InlineData("d", "a", "b", "adbce")]
		[InlineData("ce", "a", "b", "acebd")]
		[InlineData("ce", null, "a", "ceabd")]
		[InlineData("ab", "e", null, "cdeab")]
		[InlineData("c", "b", "d", "abcde")]
		[InlineData("abcde", null, null, "abcde")]
		public void Moved_PutsThemTogetherBetweenTheTwo(string moved, string? after, string? before, string expected)
		{
			var order = Order("abcde");
			Assert.Equal(expected, Names(order.Moved(moved.Select(name => name.ToString()).ToList(), after, before), "abcde"));
			Assert.Equal("abcde", Names(order, "edcba"));
		}

		[Theory]
		[InlineData(0)]
		[InlineData(2)]
		public void ManyMovesToTheSameSpot_KeepTheOrder(int spot)
		{
			var order = Order("abcdef");
			var expected = "abcdef";
			// Each time, the last one goes right behind the one at the spot. The space between two numbers would be used up.
			for (int i = 0; i < 300; i++)
			{
				string last = expected[^1].ToString();
				order = order.Moved(new[] { last }, expected[spot].ToString(), expected[spot + 1].ToString());
				expected = expected[..(spot + 1)] + last + expected[(spot + 1)..^1];
				Assert.Equal(expected, Names(order, "fedcba"));
			}
		}

		[Fact]
		public void AMove_LeavesTheOtherPlacesAlone()
		{
			var first = Order("abcde").Moved(new[] { "e" }, "a", "b");
			var second = first.Moved(new[] { "d" }, "a", "e");
			Assert.Equal(new double?[] { 0, 1, 2, 0.25, 0.5 }, "abcde".Select(name => second.PlaceOf(name.ToString())));
			Assert.Equal(new[] { new PlaylistDatabase.OwnOrderRow("d", 0.25) }, second.ChangesSince(first).Changed);
		}

		[Fact]
		public void VideosComeAndGo_AndThePlacesOfTheOthersStay()
		{
			var order = Order("abc");
			Assert.Same(order, order.WithAtEnd(new[] { "C", "a" }));
			Assert.Equal("abcxy", Names(order.WithAtEnd(new[] { "x", "b", "y", "X" }), "yxcba"));
			// Without a place they come last, in the order in which they are.
			Assert.Equal("abczx", Names(order, "zxcba"));
			Assert.Equal((2, null), (order.Without(new[] { "B" }).Count, order.Without(new[] { "B" }).PlaceOf("b")));
			Assert.Equal((1, 2.0), (order.Only(new[] { "C", "q" }).Count, order.Only(new[] { "C", "q" }).PlaceOf("c")));
			Assert.Same(OwnOrder.None, OwnOrder.None.Without(new[] { "a" }));
			Assert.Same(OwnOrder.None, OwnOrder.None.Only(new[] { "a" }));
			Assert.Null(order.PlaceOf(null));
		}

		[Fact]
		public void ARelink_TakesThePlacesAlong()
		{
			var order = Order("abcd");
			Assert.Equal("xbcd", Names(order.Relinked(new Dictionary<string, string> { ["a"] = "x" }), "dcbx"));
			// Two that change their names with each other, and two that become one: the first place stays.
			Assert.Equal("bacd", Names(order.Relinked(new Dictionary<string, string> { ["a"] = "b", ["b"] = "a" }), "abcd"));
			Assert.Equal("abd", Names(order.Relinked(new Dictionary<string, string> { ["c"] = "a" }), "dba"));
			Assert.Equal("dbc", Names(order.Relinked(new Dictionary<string, string> { ["a"] = "d" }), "bcd"));
			Assert.Same(OwnOrder.None, OwnOrder.None.Relinked(new Dictionary<string, string> { ["a"] = "x" }));
		}

		[Fact]
		public void OnlyWhatChanged_IsSaved()
		{
			var order = Order("abcd");
			var (changed, removed) = order.ChangesSince(OwnOrder.None);
			Assert.Equal(new[] { ("a", 0.0), ("b", 1.0), ("c", 2.0), ("d", 3.0) }, changed.Select(row => (row.FilePath, row.Place)));
			Assert.Empty(removed);

			(changed, removed) = order.Moved(new[] { "d" }, "a", "b").Without(new[] { "c" }).ChangesSince(order);
			Assert.Equal(new[] { new PlaylistDatabase.OwnOrderRow("d", 0.5) }, changed);
			Assert.Equal(new[] { "c" }, removed);
			(changed, removed) = order.ChangesSince(order);
			Assert.Equal((0, 0), (changed.Count, removed.Count));

			// One goes and one comes: there are as many places as before.
			(changed, removed) = Order("b").ChangesSince(Order("a"));
			Assert.Equal(new[] { "b" }, changed.Select(row => row.FilePath));
			Assert.Equal(new[] { "a" }, removed);
		}

		private static void InFolder(Action<string> test)
		{
			var folder = Path.Combine(Path.GetTempPath(), $"mp_order_{Guid.NewGuid():N}");
			Directory.CreateDirectory(folder);
			try
			{
				test(folder);
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(folder, true); } catch { }
			}
		}

		private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

		private static VideoFileInfo Video(string path) =>
			new() { FilePath = path, Filename = Path.GetFileName(path), Directory = Path.GetDirectoryName(path)!, Extension = ".mp4", DurationMs = 60_000 };

		private static object? Sql(string file, string sql)
		{
			using var conn = new SqliteConnection($"Data Source={file};Pooling=False");
			conn.Open();
			using var cmd = new SqliteCommand(sql, conn);
			return cmd.ExecuteScalar();
		}

		private static string MediaPath(int i) => $@"C:\media\film_{i:D4}.mp4";

		/// <summary>A list with its rows in one order, and the places in the opposite one.</summary>
		private static void Fill(PlaylistDatabase db, int count)
		{
			Assert.Equal((count, 0), Wait(db.UpsertFilesAsync(Enumerable.Range(0, count).Select(i => Video(MediaPath(i))).ToList())));
			Assert.True(Wait(db.SaveOwnOrderAsync(Enumerable.Range(0, count).Select(i => new PlaylistDatabase.OwnOrderRow(MediaPath(i), (count - i) / 2.0)).ToList(), Array.Empty<string>())));
		}

		[Fact]
		public void TheDatabase_KeepsThePlaces_AlsoWhenVersion121WorksOnIt() => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using (new PlaylistDatabase(file)) { }
			// The file as 1.21.0 leaves it.
			Sql(file, "DROP TRIGGER OwnOrderFollowsPath; DROP TABLE OwnOrder; PRAGMA user_version = 10;");
			using (var db = new PlaylistDatabase(file))
			{
				Assert.Null(db.StartupQuarantineNotice);
				Assert.Empty(Wait(db.GetOwnOrderAsync()));
				Fill(db, 6);
				Assert.True(Wait(db.SaveOwnOrderAsync(new[] { new PlaylistDatabase.OwnOrderRow(MediaPath(0), -3.25) }, new[] { MediaPath(5) })));
			}
			Assert.Equal(11L, Sql(file, "PRAGMA user_version;"));

			// What 1.21.0 does: it writes a row anew, takes one out of the list, clears and fills the list, and relinks a folder.
			Sql(file, $@"
				INSERT OR REPLACE INTO MediaFiles (FilePath, Filename, Directory, DurationMs, InPlaylist) VALUES ('{MediaPath(1)}', 'a', 'b', 1, 1);
				DELETE FROM MediaFiles WHERE FilePath = '{MediaPath(4)}';
				UPDATE MediaFiles SET rowid = (SELECT MAX(rowid) FROM MediaFiles) + 1 WHERE FilePath = '{MediaPath(0)}';
				UPDATE MediaFiles SET FilePath = 'D:\films\two.mp4', Directory = 'D:\films' WHERE FilePath = '{MediaPath(2)}';
				DELETE FROM MediaFiles WHERE FilePath = '{MediaPath(3)}';
				UPDATE MediaFiles SET FilePath = '{MediaPath(3)}' WHERE FilePath = '{MediaPath(1)}';");
			using (var db = new PlaylistDatabase(file))
			{
				var places = Wait(db.GetOwnOrderAsync());
				Assert.Equal(
					new[] { (MediaPath(0), -3.25), (MediaPath(3), 2.5), (MediaPath(4), 1.0), (@"D:\films\two.mp4", 2.0) },
					places.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => (pair.Key, pair.Value)));
				Assert.True(places.ContainsKey(@"d:\FILMS\two.mp4"));
			}
		});

		[Theory]
		[InlineData("table")]
		[InlineData("header")]
		[InlineData("crash")]
		[InlineData("page")]
		public void ThePlaces_AreRecovered(string damaged) => InFolder(folder =>
		{
			const int count = 1_200;
			var file = Path.Combine(folder, "playlist.db");
			var after = Path.Combine(folder, "after.db");
			using (var db = new PlaylistDatabase(file))
			{
				Fill(db, count);
				if (damaged == "crash")
				{
					// The list and the log beside it, never closed, and the first page of the list is gone.
					CopyShared(file, after);
					CopyShared(file + "-wal", after + "-wal");
				}
			}
			if (damaged != "crash") File.Copy(file, after);
			int page = (int)(long)Sql(file, "PRAGMA page_size;")!;
			int lost = 0;
			switch (damaged)
			{
				case "table":
					Sql(after, "PRAGMA writable_schema = ON; DELETE FROM sqlite_master WHERE tbl_name = 'OwnOrder';");
					Overwrite(after, 0, Encoding.ASCII.GetBytes("CORRUPT_HEADER!!"));
					break;
				case "page":
					var bytes = File.ReadAllBytes(after);
					// 0x0D is a page with rows of a table. The list itself has each name twice in a row.
					int start = Enumerable.Range(1, (bytes.Length / page) - 1).Select(i => i * page)
						.Single(i => bytes[i] == 0x0D && Regex.Matches(Encoding.Latin1.GetString(bytes, i, page), "film_0300").Count == 1);
					lost = Regex.Matches(Encoding.Latin1.GetString(bytes, start, page), "film_").Count;
					Assert.InRange(lost, 2, 300);
					Overwrite(after, start, Enumerable.Repeat((byte)0xFF, page).ToArray());
					break;
				default:
					Overwrite(after, 0, Encoding.ASCII.GetBytes("CORRUPT_HEADER!!"));
					break;
			}

			using (var db = new PlaylistDatabase(after))
			{
				_ = Wait(db.GetOwnOrderAsync());
				var places = Wait(db.GetOwnOrderAsync());
				Assert.Equal(count - lost, places.Count);
				// After a crash, the log beside the list still holds its first page, and nothing has to be recovered.
				Assert.Equal(damaged == "crash" ? 0 : count - lost, db.LastRecoveredOwnOrderCountForTests);
				Assert.All(places, pair => Assert.Equal((count - int.Parse(Path.GetFileNameWithoutExtension(pair.Key)[5..])) / 2.0, pair.Value));
				Assert.Equal(count, Wait(db.GetAllFilesAsync()).Count);
			}
		});

		[Fact]
		public void ThePlaces_AreRecovered_WhenTheFileHoldsNothingElse() => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using (var db = new PlaylistDatabase(file)) Assert.True(Wait(db.SaveOwnOrderAsync(new[] { new PlaylistDatabase.OwnOrderRow(MediaPath(0), 2.5) }, Array.Empty<string>())));
			Overwrite(file, 0, Encoding.ASCII.GetBytes("CORRUPT_HEADER!!"));
			using (var db = new PlaylistDatabase(file))
			{
				_ = Wait(db.GetOwnOrderAsync());
				Assert.Equal(2.5, Assert.Single(Wait(db.GetOwnOrderAsync())).Value);
				Assert.Equal(1, db.LastRecoveredOwnOrderCountForTests);
			}
		});

		[Fact]
		public void TheOlderPlaces_AreRecovered_WhenTheNewestStateLostThem() => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			var damaged = Path.Combine(folder, "damaged.db");
			using (var db = new PlaylistDatabase(file))
			{
				Fill(db, 3);
				db.SaveTrackPreferenceAsync(Track).GetAwaiter().GetResult();
			}
			using (var writer = new SqliteConnection($"Data Source={file};Pooling=False"))
			{
				writer.Open();
				using var change = new SqliteCommand("DROP TABLE OwnOrder; DROP TABLE MediaTrackPreferences;", writer);
				change.ExecuteNonQuery();
				CopyShared(file, damaged);
				CopyShared(file + "-wal", damaged + "-wal");
			}
			using var repaired = new PlaylistDatabase(Path.Combine(folder, "repaired.db"));
			repaired.RecoverAllFromQuarantinedCopy(damaged, damaged + "-wal");
			var places = Wait(repaired.GetOwnOrderAsync());
			Assert.Equal(new[] { 1.5, 1.0, 0.5 }, Enumerable.Range(0, 3).Select(i => places[MediaPath(i)]));
			Assert.Equal("Commentary", Wait(repaired.GetTrackPreferenceAsync(MediaPath(0)))?.AudioTrackName);
		});

		private static readonly MediaTrackPreference Track = new(MediaPath(0), 2, 1, "Commentary", null, null, "", "", 0, 0, "");

		[Fact]
		public void WhatTheDatabaseRefuses_IsReported() => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using var db = new PlaylistDatabase(file);
			Fill(db, 1);
			var bookmark = Wait(db.AddBookmarkAsync(MediaPath(0), "Here", 1_000))!;
			Assert.True(Wait(db.RenameBookmarkAsync(bookmark.Id, "There")));
			Sql(file, string.Concat(new[] { "INSERT ON OwnOrder", "UPDATE ON Bookmarks", "DELETE ON Bookmarks" }.Select((when, i) =>
				$"CREATE TRIGGER Refused{i} BEFORE {when} BEGIN SELECT RAISE(ABORT, 'refused'); END;")));
			Assert.False(Wait(db.SaveOwnOrderAsync(new[] { new PlaylistDatabase.OwnOrderRow(MediaPath(0), 7) }, Array.Empty<string>())));
			Assert.False(Wait(db.RenameBookmarkAsync(bookmark.Id, "Elsewhere")));
			Assert.False(Wait(db.DeleteBookmarkAsync(bookmark.Id)));
			Assert.Equal(0.5, Wait(db.GetOwnOrderAsync())[MediaPath(0)]);
		});

		private static void CopyShared(string from, string to)
		{
			using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var target = new FileStream(to, FileMode.Create);
			source.CopyTo(target);
		}

		private static void Overwrite(string file, long offset, byte[] bytes)
		{
			using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			stream.Seek(offset, SeekOrigin.Begin);
			stream.Write(bytes);
		}

		// --- The window ---

		private sealed class Window(MainForm form, PlaylistDatabase db, string media)
		{
			public MainForm Form => form;
			public PlaylistDatabase Db => db;
			public string Media => media;

			/// <summary>The names of the rows that the list shows, and the playlist itself when nothing is filtered.</summary>
			public string Rows
			{
				get
				{
					var view = form.PlaylistViewForTests;
					return string.Concat(Enumerable.Range(0, view.Items.Count).Select(i => Path.GetFileNameWithoutExtension(((VideoFileInfo)view.Items[i].Tag!).FilePath)));
				}
			}

			public string List => string.Concat(form.GetPlaylistSnapshotForTests().Select(file => Path.GetFileNameWithoutExtension(file.FilePath)));
			public string Selected => string.Concat(form.PlaylistViewForTests.GetSelectedFiles().Select(file => Path.GetFileNameWithoutExtension(file.FilePath)));
			public string Saved
			{
				get
				{
					StaTestHelper.WaitPumping(form.OwnOrderSavingForTests);
					return string.Concat(Wait(db.GetOwnOrderAsync()).OrderBy(pair => pair.Value).Select(pair => Path.GetFileNameWithoutExtension(pair.Key)));
				}
			}

			public void Select(string names)
			{
				string rows = Rows;
				for (int i = 0; i < rows.Length; i++) form.PlaylistViewForTests.Items[i].Selected = names.Contains(rows[i]);
				form.PlaylistViewForTests.Items[rows.IndexOf(names[0])].Focused = true;
			}

			public void Move(string names, int direction)
			{
				Select(names);
				StaTestHelper.WaitPumping(form.MoveSelectedForTestsAsync(direction));
				Assert.Equal(new string(Rows.Where(names.Contains).ToArray()), Selected);
				Assert.Equal(names[0].ToString(), Path.GetFileNameWithoutExtension(form.PlaylistViewForTests.GetFocusedFile()!.FilePath));
			}

			public void Undo() => StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
			public void Redo() => StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());

			public void SortBy(string key)
			{
				form.SortPlaylistByKeyForTests(key, SortOrder.Ascending);
				StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));
			}

			public void Add(params string[] names)
			{
				foreach (var name in names) File.WriteAllText(Path.Combine(media, name + ".mp4"), name);
				StaTestHelper.WaitPumping(form.ProcessPlaylistEntriesForTestsAsync(names.Select(name => new PlaylistEntry { FilePath = Path.Combine(media, name + ".mp4") }).ToList(), replace: false));
				Settle(() => names.All(name => Rows.Contains(name, StringComparison.Ordinal)));
			}

			public void PickOwnOrder()
			{
				form.PopulateSortByMenuForTests();
				form.SortByMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "Own Order").PerformClick();
				Settle(() => Rows == List);
			}

			public void Settle(Func<bool> condition)
			{
				var end = Environment.TickCount64 + 5_000;
				while (!condition() && Environment.TickCount64 < end)
				{
					Application.DoEvents();
					System.Threading.Thread.Sleep(5);
				}
				Assert.True(condition(), $"Rows {Rows}, list {List}");
			}

			public string Status => form.StatusLabelForTests.Text ?? "";
		}

		private static void InWindow(string names, Action<Window> test, Action<Window>? afterRestart = null) => StaTestHelper.Run(() => InFolder(folder =>
		{
			var media = Path.Combine(folder, "media");
			Directory.CreateDirectory(media);
			foreach (char name in names) File.WriteAllText(Path.Combine(media, name + ".mp4"), name.ToString());
			using var data = AppPaths.OverrideDataDirectoryForTests(folder);
			using (var db = new PlaylistDatabase(Path.Combine(folder, "playlist.db")))
			{
				Assert.Equal((names.Length, 0), Wait(db.UpsertFilesAsync(names.Select(name => Video(Path.Combine(media, name + ".mp4"))).ToList())));
			}
			foreach (var step in new[] { test, afterRestart })
			{
				if (step == null) continue;
				using var db = new PlaylistDatabase(Path.Combine(folder, "playlist.db"));
				using var backend = new FakePlaybackBackend { Length = 60_000 };
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				using var scanner = new MediaScanner();
				form.AttachScannerForTests(scanner);
				form.Show();
				if (step == afterRestart) form.SortPlaylistByKeyForTests(PlaylistSortStack.OwnOrderKey, SortOrder.Ascending);
				StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
				step(new Window(form, db, media));
				StaTestHelper.WaitPumping(form.OwnOrderSavingForTests);
				form.Close();
			}
		}));

		[Fact]
		public void AnOrderThatCouldNotBeSaved_IsSavedWithTheNextMove_OrWhenTheWindowCloses() => InWindow("abcd", w =>
		{
			void Refuse(bool refused)
			{
				using var other = OpenAgain(w);
				Run(other, refused ? "CREATE TRIGGER Refused BEFORE INSERT ON OwnOrder BEGIN SELECT RAISE(ABORT, 'refused'); END;" : "DROP TRIGGER Refused;");
			}

			Refuse(true);
			w.Move("d", -1);
			Assert.Equal(("abdc", ""), (w.Rows, w.Saved));
			Refuse(false);
			w.Move("d", -1);
			Assert.Equal(("adbc", "adbc"), (w.Rows, w.Saved));
			Refuse(true);
			w.Move("d", -1);
			Assert.Equal(("dabc", "adbc"), (w.Rows, w.Saved));
			Refuse(false);
		}, w => Assert.Equal(("dabc", "dabc"), (w.Rows, w.Saved)));

		[Fact]
		public void AMoveThatIsUndone_WhileItIsStillBeingSaved_IsNotKept() => InWindow("abcd", w =>
		{
			w.Move("d", -1);
			Assert.Equal("abdc", w.Saved);
			using (var other = OpenAgain(w))
			{
				// The saving has to wait until the other program is done.
				Run(other, "BEGIN IMMEDIATE;");
				w.Move("d", -1);
				Assert.False(w.Form.OwnOrderSavingForTests.IsCompleted);
				w.Undo();
				Run(other, "ROLLBACK;");
			}
			Assert.Equal(("abdc", "abdc"), (w.Rows, w.Saved));
		}, w => Assert.Equal("abdc", w.Rows));

		private static SqliteConnection OpenAgain(Window w)
		{
			var connection = new SqliteConnection($"Data Source={Path.Combine(Path.GetDirectoryName(w.Media)!, "playlist.db")};Pooling=False");
			connection.Open();
			return connection;
		}

		private static void Run(SqliteConnection connection, string sql)
		{
			using var command = connection.CreateCommand();
			command.CommandText = sql;
			command.ExecuteNonQuery();
		}

		[Fact]
		public void RowsAreMoved_Undone_AndAreThereAfterARestart() => InWindow("bdac", w =>
		{
			Assert.Equal("bdac", w.Rows);
			w.Move("d", 1);
			Assert.Equal(("badc", "badc", "badc"), (w.Rows, w.List, w.Saved));
			Assert.Equal("d.mp4 is now number 3 of 4.", w.Status);
			w.Move("dc", -1);
			Assert.Equal(("bdca", "bdca"), (w.Rows, w.Saved));
			Assert.Equal("2 videos are now numbers 2 to 3 of 4.", w.Status);
			w.Move("dc", -1);
			Assert.Equal("dcba", w.Rows);
			w.Move("dc", -1);
			Assert.Equal(("dcba", "Already at the top."), (w.Rows, w.Status));
			w.Move("a", 1);
			Assert.Equal(("dcba", "Already at the end."), (w.Rows, w.Status));
			// Rows that are apart come together.
			w.Move("da", -1);
			Assert.Equal(("dacb", "dacb"), (w.Rows, w.Saved));

			foreach (var rows in new[] { "dcba", "bdca", "badc", "bdac" })
			{
				w.Undo();
				Assert.Equal((rows, rows, rows), (w.Rows, w.List, w.Saved));
			}
			Assert.Equal("Took back the move of 1 video.", w.Status);
			Assert.False(w.Form.CanUndoPlaylistEditForTests);
			w.Redo();
			w.Redo();
			Assert.Equal(("bdca", "bdca", "dc", "Moved 2 videos again."), (w.Rows, w.Saved, w.Selected, w.Status));
			w.Undo();
			Assert.Equal(("badc", "Took back the move of 2 videos."), (w.Rows, w.Status));
			w.Redo();
		}, w => Assert.Equal(("bdca", "bdca"), (w.Rows, w.List)));

		[Fact]
		public void TheFirstMove_StartsFromTheSortingOfThatMoment_AndUndoGoesBackToIt() => InWindow("bdac", w =>
		{
			w.SortBy("displayName");
			Assert.Equal("abcd", w.Rows);
			w.Move("a", 1);
			Assert.Equal(("bacd", "bacd", PlaylistSortStack.OwnOrderKey), (w.Rows, w.Saved, w.Form.PrimarySortColumnKeyForTests));
			w.Undo();
			Assert.Equal(("abcd", "", "displayName"), (w.Rows, w.Saved, w.Form.PrimarySortColumnKeyForTests));
			w.Redo();
			Assert.Equal(("bacd", "bacd", PlaylistSortStack.OwnOrderKey), (w.Rows, w.Saved, w.Form.PrimarySortColumnKeyForTests));

			// A sorting by a column leaves the own order alone, and a move there would throw it away.
			w.SortBy("displayName");
			w.Move("a", 1);
			Assert.Equal(("abcd", "bacd"), (w.Rows, w.Saved));
			Assert.Equal("The list is not in your own order now. To move videos, choose View > Sort By > Own Order.", w.Status);
			w.PickOwnOrder();
			Assert.Equal(("bacd", "The list is in your own order."), (w.Rows, w.Status));
			w.Form.PopulateSortByMenuForTests();
			Assert.Equal(new[] { "Own Order" }, w.Form.SortByMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().Where(item => item.Checked).Select(item => item.Text));
		});

		[Fact]
		public void NewVideosGoToTheEnd_AndUndoBringsARemovedOneBackToItsPlace() => InWindow("bdac", w =>
		{
			w.Move("c", -1);
			Assert.Equal("bdca", w.Rows);
			w.Add("e", "0");
			Assert.Equal(("bdcae0", "bdcae0"), (w.Rows, w.Saved));
			w.Select("dc");
			StaTestHelper.WaitPumping(w.Form.RemoveSelectedFromPlaylistForTestsAsync());
			Assert.Equal(("bae0", "bae0"), (w.Rows, w.Saved));
			w.Undo();
			Assert.Equal(("bdcae0", "bdcae0"), (w.Rows, w.Saved));
			w.Redo();
			Assert.Equal(("bae0", "bae0"), (w.Rows, w.Saved));
			w.Add("d");
			Assert.Equal(("bae0d", "bae0d"), (w.Rows, w.Saved));

			StaTestHelper.WaitPumping(w.Form.ClearPlaylistForTestsAsync());
			Assert.Equal("", w.Saved);
			w.Undo();
			Assert.Equal(("bae0d", "bae0d"), (w.Rows, w.Saved));
			w.Move("0", -1);
			Assert.Equal("ba0ed", w.Rows);
		}, w => Assert.Equal("ba0ed", w.Rows));

		[Fact]
		public void AfterARemovalIsUndone_TheListIsInItsOwnOrder_AndEveryVideoHasAPlace()
		{
			void Remove(Window w, string names)
			{
				w.Select(names);
				StaTestHelper.WaitPumping(w.Form.RemoveSelectedFromPlaylistForTestsAsync());
			}

			InWindow("bdac", w =>
			{
				w.Move("c", -1);
				Remove(w, "d");
				w.Add("e", "0");
				w.Undo();
				Assert.Equal(("bdcae0", "bdcae0"), (w.Rows, w.Saved));
				w.Move("e", 1);
				Assert.Equal(("bdca0e", "bdca0e"), (w.Rows, w.Saved));

				// The list was sorted by a column when the video was removed.
				w.SortBy("displayName");
				Remove(w, "c");
				w.PickOwnOrder();
				w.Undo();
				Assert.Equal(("bdca0e", "bdca0e", "bdca0e"), (w.Rows, w.List, w.Saved));
				w.Redo();
				Assert.Equal(("bda0e", "bda0e", "bda0e"), (w.Rows, w.List, w.Saved));
				w.Undo();
				w.Move("c", -1);
				Assert.Equal(("bcda0e", "bcda0e"), (w.Rows, w.Saved));
			}, w => Assert.Equal("bcda0e", w.Rows));

			// There was no own order yet when the video was removed.
			InWindow("bdac", w =>
			{
				Remove(w, "a");
				w.PickOwnOrder();
				w.Undo();
				Assert.Equal(("bdac", "bdac"), (w.Rows, w.Saved));
				w.Move("a", -1);
				Assert.Equal(("badc", "badc"), (w.Rows, w.Saved));
			}, w => Assert.Equal("badc", w.Rows));
		}

		[Fact]
		public void TheOrder_StaysAfterARelink_AndWithVideosThatAreNotThere() => InWindow("bdac", w =>
		{
			w.Move("c", -1);
			w.Move("c", -1);
			var moved = Path.Combine(Path.GetDirectoryName(w.Media)!, "moved");
			Directory.Move(w.Media, moved);
			StaTestHelper.WaitPumping(w.Form.RelinkMovedFolderAsync(w.Media, moved));
			Assert.Equal(("bcda", "bcda"), (w.Rows, w.Saved));
			w.Move("a", -1);
			Assert.Equal(("bcad", "bcad"), (w.Rows, w.Saved));
			// The next start finds one file less, and a place that belongs to no video.
			File.Delete(Path.Combine(moved, "c.mp4"));
			Assert.True(Wait(w.Db.SaveOwnOrderAsync(new[] { new PlaylistDatabase.OwnOrderRow(@"C:\gone\x.mp4", 1.25) }, Array.Empty<string>())));
		}, w =>
		{
			Assert.Equal(("bad", "bcad"), (w.Rows, w.Saved));
			w.Move("d", -1);
			w.Move("d", -1);
			Assert.Equal("dba", w.Rows);
			Assert.Equal("dbca", w.Saved);
		});

		[Fact]
		public void UnderASearch_RowsMoveAmongTheShownOnes() => InWindow("abcdef", w =>
		{
			w.Select("bde");
			StaTestHelper.WaitPumping(w.Form.MarkSelectedForTestsAsync(isSeen: true));
			w.Form.FilterSearchTextBoxForTests.Text = "seen:new";
			StaTestHelper.WaitPumping(w.Form.SearchPlaylistForTestsAsync("seen:new"));
			Assert.Equal("acf", w.Rows);
			w.Move("f", -1);
			Assert.Equal(("afc", "abfcde"), (w.Rows, w.List));
			Assert.Equal("f.mp4 is now number 2 of 3.", w.Status);
			w.Move("a", 1);
			Assert.Equal(("fac", "bfacde"), (w.Rows, w.List));
			w.Move("a", 1);
			Assert.Equal(("fca", "bfcade", "bfcade"), (w.Rows, w.List, w.Saved));
			w.Undo();
			Assert.Equal(("fac", "bfacde"), (w.Rows, w.List));
		});

		/// <summary>A move changes only the rows between the two places. That has to give what a sorting of the whole list gives.</summary>
		[Fact]
		public void ManyMoves_AreTheSameAsASortingOfTheWholeList() => InWindow("abcdefghijkl", w =>
		{
			var random = new Random(122);
			var view = w.Form.PlaylistViewForTests;
			w.Select("bdgk");
			StaTestHelper.WaitPumping(w.Form.MarkSelectedForTestsAsync(isSeen: true));
			StaTestHelper.WaitPumping(w.Form.PlayIndexForTestsAsync(4, allowResume: false));
			for (int i = 0; i < 60; i++)
			{
				if (i % 20 == 0)
				{
					string search = i == 20 ? "seen:new" : "";
					w.Form.FilterSearchTextBoxForTests.Text = search;
					StaTestHelper.WaitPumping(w.Form.SearchPlaylistForTestsAsync(search));
					Assert.Equal(i == 20 ? 8 : 12, w.Rows.Length);
				}
				var moved = Enumerable.Range(0, w.Rows.Length).OrderBy(_ => random.Next()).Take(random.Next(1, 4)).ToList();
				for (int row = 0; row < w.Rows.Length; row++) view.Items[row].Selected = moved.Contains(row);
				StaTestHelper.WaitPumping(w.Form.MoveSelectedBeforeForTestsAsync(random.Next(0, w.Rows.Length + 1)));

				var files = w.Form.GetPlaylistSnapshotForTests();
				var shown = Enumerable.Range(0, view.Items.Count).Select(row => (VideoFileInfo)view.Items[row].Tag!).ToList();
				Assert.Equal(w.Form.OwnOrderForTests.Sort(files.OrderBy(_ => random.Next()).ToList()).Files, files);
				Assert.Equal(files.Where(shown.Contains), shown);
				Assert.Equal("e.mp4", files[w.Form.CurrentPlaylistIndexForTests].Filename);
				for (int row = 0; row < shown.Count; row++)
				{
					Assert.True(view.UpdateVirtualRow(shown[row].FilePath, shown[row], Enumerable.Repeat($"{i} {shown[row].Filename}", view.Columns.Count).ToArray()));
					Assert.Equal($"{i} {shown[row].Filename}", view.Items[row].Text);
				}
			}
			Assert.Equal(w.List, w.Saved);
		});

		[Fact]
		public void TheMenuOfTheList_MovesRows() => InWindow("abcd", w =>
		{
			var menu = w.Form.PlaylistViewForTests.ContextMenuStrip!.Items.OfType<ToolStripMenuItem>().ToList();
			Assert.Equal(new[] { ("Move Up", "Alt+Up"), ("Move Down", "Alt+Down") }, menu.Where(item => item.Text!.StartsWith("Move", StringComparison.Ordinal)).Select(item => (item.Text!, item.ShortcutKeyDisplayString!)));
			w.Select("b");
			menu.Single(item => item.Text == "Move Down").PerformClick();
			w.Settle(() => w.Rows == "acbd");
			menu.Single(item => item.Text == "Move Up").PerformClick();
			w.Settle(() => w.Rows == "abcd");
		});

		[Fact]
		public void TheKeys_MoveRows_OnlyInTheList_AlsoWhenTheyAreSentAtOnce() => InWindow("abcd", w =>
		{
			var view = w.Form.PlaylistViewForTests;
			bool Press(Keys keyData, bool withAlt) => w.Form.SimulateProcessCmdKeyForTests(keyData,
				Message.Create(view.Handle, withAlt ? 0x104 : 0x100, (IntPtr)(int)(keyData & Keys.KeyCode), (IntPtr)(withAlt ? 1L << 29 : 0)));
			w.Select("b");
			w.Form.FilterSearchTextBoxForTests.Focus();
			Assert.False(Press(Keys.Alt | Keys.Down, withAlt: true));
			view.Focus();
			Assert.True(view.Focused);
			Assert.False(Press(Keys.Down, withAlt: false));
			Assert.False(Press(Keys.Alt | Keys.Shift | Keys.Down, withAlt: true));
			Assert.True(Press(Keys.Alt | Keys.Down, withAlt: true));
			w.Settle(() => w.Rows == "acbd");
			// A program that sends both at once has let Alt go by now.
			Assert.True(Press(Keys.Down, withAlt: true));
			w.Settle(() => w.Rows == "acdb");
			Assert.True(Press(Keys.Alt | Keys.Up, withAlt: true));
			w.Settle(() => w.Rows == "acbd");
		});

		[Theory]
		[InlineData(0, "cdabef")]
		[InlineData(1, "acdbef")]
		[InlineData(2, "abcdef")]
		[InlineData(3, "abcdef")]
		[InlineData(4, "abcdef")]
		[InlineData(5, "abecdf")]
		[InlineData(6, "abefcd")]
		public void RowsThatAreDropped_GoBeforeTheRowBelowTheMark(int row, string expected) => InWindow("abcdef", w =>
		{
			w.Select("cd");
			StaTestHelper.WaitPumping(w.Form.MoveSelectedBeforeForTestsAsync(row));
			Assert.Equal((expected, expected, "cd"), (w.Rows, w.List, w.Selected));
			Assert.Equal(expected != "abcdef", w.Form.CanUndoPlaylistEditForTests);
			w.Select("bf");
			StaTestHelper.WaitPumping(w.Form.MoveSelectedBeforeForTestsAsync(w.Rows.IndexOf('b')));
			Assert.Contains("bf", w.Rows, StringComparison.Ordinal);
			Assert.Equal(w.Rows, w.List);
		});
	}
}
