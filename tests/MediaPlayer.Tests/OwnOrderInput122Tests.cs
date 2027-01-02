using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>Rows are dragged with the real mouse and moved with the real keyboard, and a long list is moved quickly.</summary>
	[Collection("DiskDatabase")]
	public sealed class OwnOrderInput122Tests(ITestOutputHelper output) : PausedVideoTests
	{
		private static string Letters(MainForm form) =>
			string.Concat(form.GetPlaylistSnapshotForTests().Select(file => file.Filename[0]));

		private void WithList(int count, Func<int, string> name, Action<MainForm, PlaylistDatabase> check) => StaTestHelper.Run(() =>
		{
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
			var files = Enumerable.Range(0, count).Select(i => new VideoFileInfo
			{
				FilePath = Path.Combine(_dir, $"folder {i % 200}", name(i)),
				Filename = name(i),
				Directory = Path.Combine(_dir, $"folder {i % 200}"),
				Extension = ".mp4",
				DurationMs = 60_000
			}).ToList();
			Assert.Equal((count, 0), db.UpsertFilesAsync(files).GetAwaiter().GetResult());
			using var backend = new FakePlaybackBackend();
			using var form = new MainForm { SkipFileExistenceCheckForTests = true };
			form.InitializeForTestsWithBackend(backend);
			form.Show();
			// The saved list is empty for this window: it holds only files that are there.
			StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
			form.SetPlaylistForTests(files.ToArray());
			StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(files, clearFirst: true));
			check(form, db);
			StaTestHelper.WaitPumping(form.OwnOrderSavingForTests);
			form.Close();
		}, TimeSpan.FromMinutes(3));

		private static Point OnRow(MainForm form, int row, double down = 0.5)
		{
			var view = form.PlaylistViewForTests;
			var bounds = view.GetItemRect(row);
			return view.PointToScreen(new Point(bounds.Left + 30, bounds.Top + (int)(bounds.Height * down)));
		}

		[Fact]
		[Trait("Category", "Pictures")]
		public void TheMouseAndTheKeys_MoveRows() => WithList(8, i => $"{(char)('a' + i)}.mp4", (form, _) =>
		{
			var view = form.PlaylistViewForTests;
			ScreenInput.BringToFront(form);
			Assert.True(WaitUntil(() => ScreenInput.IsForeground(form), 5_000), "The window did not come to the front.");

			void Drag(int from, int to, double down, bool isCancelled = false)
			{
				ScreenInput.MoveTo(OnRow(form, from));
				Pump(100);
				// Windows Forms drags in a loop of its own, so the movements come from another thread.
				var mouse = System.Threading.Tasks.Task.Run(() =>
				{
					var start = (Point)form.Invoke(() => OnRow(form, from));
					var end = (Point)form.Invoke(() => OnRow(form, to, down));
					ScreenInput.LeftButton(isDown: true);
					for (int step = 1; step <= 10; step++)
					{
						System.Threading.Thread.Sleep(40);
						ScreenInput.MoveTo(new Point(start.X + ((end.X - start.X) * step / 10), start.Y + ((end.Y - start.Y) * step / 10)));
					}
					System.Threading.Thread.Sleep(150);
					int mark = (int)form.Invoke(() => view.InsertMark);
					if (isCancelled) ScreenInput.Press(Keys.Escape);
					System.Threading.Thread.Sleep(50);
					ScreenInput.LeftButton(isDown: false);
					return mark;
				});
				int expectedMark = down < 0.5 ? to : to + 1;
				Assert.Equal(expectedMark, StaTestHelper.WaitPumping(mouse));
				Pump(200);
				Assert.Equal(-1, view.InsertMark);
			}

			view.Focus();
			Drag(1, 4, 0.9);
			Assert.Equal("acdebfgh", Letters(form));
			Drag(6, 0, 0.1);
			Assert.Equal("gacdebfh", Letters(form));
			Assert.Equal("g.mp4 is now number 1 of 8.", form.StatusLabelForTests.Text);
			Drag(2, 5, 0.9, isCancelled: true);
			Assert.Equal("gacdebfh", Letters(form));
			// Several rows: one is pressed with the others selected.
			foreach (int row in new[] { 1, 2, 4 }) view.Items[row].Selected = true;
			view.Items[0].Selected = false;
			foreach (int row in new[] { 3, 5, 6, 7 }) view.Items[row].Selected = false;
			Drag(2, 7, 0.9);
			Assert.Equal("gdbfhace", Letters(form));

			view.Items[6].Focused = true;
			ScreenInput.Press(Keys.Menu, Keys.Up);
			Assert.True(WaitUntil(() => Letters(form) == "gdbfaceh", 5_000), Letters(form));
			ScreenInput.Press(Keys.Menu, Keys.Down);
			Assert.True(WaitUntil(() => Letters(form) == "gdbfhace", 5_000), Letters(form));
			ScreenInput.Press(Keys.Menu, Keys.Down);
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Already at the end.", 5_000), form.StatusLabelForTests.Text);
			// Alt opens no menu, and the next key still goes to the list.
			Assert.Same(view, form.FocusedControlForTests);
			ScreenInput.Press(Keys.Home);
			Assert.True(WaitUntil(() => view.GetFocusedFile()?.Filename == "g.mp4", 5_000), $"{view.GetFocusedFile()?.Filename}");
			ScreenInput.Press(Keys.ControlKey, Keys.Z);
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Took back the move of 3 videos.", 5_000), form.StatusLabelForTests.Text);
		});

		[Fact]
		[Trait("Category", "Scale")]
		public void AMoveAmong25000Rows_IsQuick() => WithList(25_000, i => $"film {(i * 7_919) % 25_000:D5}.mp4", (form, db) =>
		{
			var view = form.PlaylistViewForTests;
			form.SortPlaylistByKeyForTests("displayName", SortOrder.Ascending);
			StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));
			var shown = new List<double>();
			var saved = new List<double>();
			void Move(int direction)
			{
				var clock = Stopwatch.StartNew();
				MainForm.Marks.Clear();
				MainForm.MarkClock.Restart();
				StaTestHelper.WaitPumping(form.MoveSelectedForTestsAsync(direction));
				MainForm.Marks.Add($"pumped={clock.Elapsed.TotalMilliseconds:F1}");
				view.Update();
				MainForm.Marks.Add($"painted={clock.Elapsed.TotalMilliseconds:F1}");
				if (shown.Count < 2) output.WriteLine($"MOVE_{shown.Count} " + string.Join(" ", MainForm.Marks));
				shown.Add(clock.Elapsed.TotalMilliseconds);
				StaTestHelper.WaitPumping(form.OwnOrderSavingForTests);
				saved.Add(clock.Elapsed.TotalMilliseconds);
			}

			view.Items[12_000].Selected = true;
			for (int i = 0; i < 41; i++) Move(i % 4 == 3 ? -1 : 1);
			Assert.Equal("film 12000.mp4", form.GetPlaylistSnapshotForTests()[12_021].Filename);
			Assert.Equal(25_000, db.GetOwnOrderAsync().GetAwaiter().GetResult().Count);

			double Median(List<double> values) => values.Skip(1).Order().ElementAt((values.Count - 1) / 2);
			output.WriteLine(FormattableString.Invariant(
				$"OWN_ORDER_MOVES rows=25000 first_shown_ms={shown[0]:F0} first_saved_ms={saved[0]:F0} shown_median_ms={Median(shown):F0} shown_max_ms={shown.Skip(1).Max():F0} saved_median_ms={Median(saved):F0} saved_max_ms={saved.Skip(1).Max():F0}"));
			Assert.True(Median(saved) <= 100, $"{Median(saved):F0} ms");
			Assert.True(shown[0] <= 500, $"{shown[0]:F0} ms");
		});
	}
}
