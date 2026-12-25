using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public class PlayNextQueue114Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_playnext_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
		}

		[Fact]
		public void PlayNextQueue_FifoDedupDequeueSkipRemovePruneAndClear()
		{
			var q = new PlayNextQueue();
			Assert.Equal(0, q.Count);
			Assert.False(q.Contains(null));
			Assert.False(q.Contains("   "));
			Assert.False(q.Enqueue(null));
			Assert.False(q.Enqueue("   "));
			Assert.Equal(0, q.EnqueueRange(null));

			Assert.True(q.Enqueue(@"C:\v\one.mkv"));
			Assert.False(q.Enqueue(@"c:\v\ONE.MKV")); // case-insensitive dedup
			Assert.True(q.Contains(@"C:\V\one.mkv"));
			Assert.Equal(2, q.EnqueueRange(new[] { @"C:\v\two.mkv", "  ", @"C:\v\one.mkv", @"C:\v\three.mkv" }));
			Assert.Equal(3, q.Count);

			var pathIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
			{
				[@"C:\v\two.mkv"] = 5,
				[@"C:\v\three.mkv"] = 2
			};
			// First entry (one.mkv) is missing -> skipped automatically, returns two.mkv (5).
			Assert.True(q.TryDequeueNextIndex(pathIndex, out var idx));
			Assert.Equal(5, idx);
			Assert.Equal(1, q.Count);

			Assert.False(q.TryRemoveAt(-1, out _));
			Assert.False(q.TryRemoveAt(5, out _));
			Assert.True(q.Enqueue(@"C:\v\gone.mkv"));
			Assert.Equal(1, q.RemoveAllExcept(new HashSet<string>(pathIndex.Keys, StringComparer.OrdinalIgnoreCase)));
			Assert.Equal(new[] { @"C:\v\three.mkv" }, q.Snapshot());

			Assert.True(q.TryRemoveAt(0, out var removed));
			Assert.Equal(@"C:\v\three.mkv", removed);
			Assert.False(q.TryDequeueNextIndex(pathIndex, out var none));
			Assert.Equal(-1, none);

			q.Enqueue(@"C:\v\a.mkv");
			q.Enqueue(@"C:\v\b.mkv");
			Assert.Equal(2, q.Clear());
			Assert.Equal(0, q.Count);
		}

		[Fact]
		public void MainForm_PlayNextQueue_PlaysInFifoOrderWithoutChangingSortOrFilter()
		{
			var dir = CreateTempDir("fifo_sort_filter");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SkipFileExistenceCheckForTests = true;
					form.Show();
					try
					{
						var files = new[]
						{
							new VideoFileInfo { FilePath = Path.Combine(dir, "alpha_match.mkv"), Filename = "alpha_match.mkv", Directory = dir, DurationMs = 60_000 },
							new VideoFileInfo { FilePath = Path.Combine(dir, "beta_match.mkv"), Filename = "beta_match.mkv", Directory = dir, DurationMs = 60_000 },
							new VideoFileInfo { FilePath = Path.Combine(dir, "delta_match.mkv"), Filename = "delta_match.mkv", Directory = dir, DurationMs = 60_000 },
							new VideoFileInfo { FilePath = Path.Combine(dir, "gamma_match.mkv"), Filename = "gamma_match.mkv", Directory = dir, DurationMs = 60_000 },
							new VideoFileInfo { FilePath = Path.Combine(dir, "other_skip.mkv"), Filename = "other_skip.mkv", Directory = dir, DurationMs = 60_000 }
						};
						form.SetPlaylistForTests(files);
						form.SortPlaylistByKeyForTests("displayName", SortOrder.Descending);
						var sortedAll = form.GetPlaylistSnapshotForTests().Select(f => f.Filename).ToList();
						Assert.Equal(new[] { "other_skip.mkv", "gamma_match.mkv", "delta_match.mkv", "beta_match.mkv", "alpha_match.mkv" }, sortedAll);

						// Apply filter "match" (4 visible items in descending order).
						form.FilterSearchTextBoxForTests.Text = "match";
						StaTestHelper.WaitPumping(form.SearchPlaylistForTestsAsync("match"));
						var expectedVisible = new[] { "gamma_match.mkv", "delta_match.mkv", "beta_match.mkv", "alpha_match.mkv" };
						Assert.Equal(expectedVisible, GetVisibleNames(form));

						// Empty queue menu state.
						form.PopulatePlayNextQueueMenuForTests();
						Assert.Equal(4, form.PlayNextQueueMenuForTests.DropDownItems.Count);
						Assert.False(form.PlayNextQueueMenuForTests.DropDownItems[1].Enabled);

						// Queue with no selection leaves queue empty and announces status.
						Assert.Equal(0, form.QueueSelectedToPlayNextForTests());
						Assert.Empty(form.PlayNextQueueSnapshotForTests);

						// Start playing first visible item (gamma_match.mkv).
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1, allowResume: false));
						Assert.Equal("gamma_match.mkv", Path.GetFileName(backend.PlayedFiles.Last()));

						// Select alpha_match.mkv (row 3) and press Q via MainForm key handler.
						SelectOnlyRow(form.PlaylistViewForTests, 3);
						var q1 = new KeyEventArgs(Keys.Q);
						form.InvokeKeyDownForTests(q1);
						Assert.True(q1.Handled);
						Assert.Single(form.PlayNextQueueSnapshotForTests);

						// Select beta_match.mkv (row 2) and press Q.
						SelectOnlyRow(form.PlaylistViewForTests, 2);
						var q2 = new KeyEventArgs(Keys.Q);
						form.InvokeKeyDownForTests(q2);
						Assert.True(q2.Handled);
						Assert.Equal(2, form.PlayNextQueueSnapshotForTests.Count);

						// Duplicate enqueue does not add a third entry.
						Assert.Equal(0, form.QueueSelectedToPlayNextForTests());
						Assert.Equal(2, form.PlayNextQueueSnapshotForTests.Count);

						// Typing 'q' while filter textbox has focus must NOT queue.
						form.FilterSearchTextBoxForTests.Focus();
						SelectOnlyRow(form.PlaylistViewForTests, 1);
						var qInFilter = new KeyEventArgs(Keys.Q);
						form.InvokeKeyDownForTests(qInFilter);
						Assert.False(qInFilter.Handled);
						Assert.Equal(2, form.PlayNextQueueSnapshotForTests.Count);
						form.PlaylistViewForTests.Focus();

						// Populated menu shows 2 numbered entries.
						form.PopulatePlayNextQueueMenuForTests();
						Assert.Equal(5, form.PlayNextQueueMenuForTests.DropDownItems.Count);
						Assert.Equal("1. alpha_match.mkv", form.PlayNextQueueMenuForTests.DropDownItems[3].Text);
						Assert.Equal("2. beta_match.mkv", form.PlayNextQueueMenuForTests.DropDownItems[4].Text);

						// Next #1 -> alpha_match.mkv (queued). Sort & filter unchanged.
						StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
						Assert.Equal("alpha_match.mkv", Path.GetFileName(backend.PlayedFiles.Last()));
						Assert.Equal("match", form.FilterSearchTextBoxForTests.Text);
						Assert.Equal(expectedVisible, GetVisibleNames(form));
						Assert.Equal(sortedAll, form.GetPlaylistSnapshotForTests().Select(f => f.Filename).ToList());

						// Next #2 -> beta_match.mkv (queued). Sort & filter unchanged.
						StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
						Assert.Equal("beta_match.mkv", Path.GetFileName(backend.PlayedFiles.Last()));
						Assert.Equal("match", form.FilterSearchTextBoxForTests.Text);
						Assert.Equal(expectedVisible, GetVisibleNames(form));
						Assert.Equal(sortedAll, form.GetPlaylistSnapshotForTests().Select(f => f.Filename).ToList());
						Assert.Empty(form.PlayNextQueueSnapshotForTests);

						// Next #3 (queue empty) -> normal filtered descending order after beta_match.mkv = alpha_match.mkv.
						StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
						Assert.Equal("alpha_match.mkv", Path.GetFileName(backend.PlayedFiles.Last()));

						// Queue delta_match.mkv and verify EndReached consumes queue, except Loop One replays current.
						SelectOnlyRow(form.PlaylistViewForTests, 1);
						Assert.Equal(1, form.QueueSelectedToPlayNextForTests());
						form.SetLoopModeForTests(LoopMode.One);
						StaTestHelper.WaitPumping(form.TriggerEndReachedForTestsAsync());
						Assert.Equal("alpha_match.mkv", Path.GetFileName(backend.PlayedFiles.Last()));
						Assert.Single(form.PlayNextQueueSnapshotForTests);

						form.SetLoopModeForTests(LoopMode.None);
						StaTestHelper.WaitPumping(form.TriggerEndReachedForTestsAsync());
						Assert.Equal("delta_match.mkv", Path.GetFileName(backend.PlayedFiles.Last()));
						Assert.Empty(form.PlayNextQueueSnapshotForTests);

						// Queue two entries, click 2nd in menu directly (PlayQueuedEntryForTestsAsync), clear remaining.
						SelectOnlyRow(form.PlaylistViewForTests, 2);
						Assert.Equal(1, form.QueueSelectedToPlayNextForTests());
						SelectOnlyRow(form.PlaylistViewForTests, 3);
						Assert.Equal(1, form.QueueSelectedToPlayNextForTests());
						StaTestHelper.WaitPumping(form.PlayQueuedEntryForTestsAsync(1));
						Assert.Equal("alpha_match.mkv", Path.GetFileName(backend.PlayedFiles.Last()));
						Assert.Single(form.PlayNextQueueSnapshotForTests);
						form.ClearPlayNextQueueForTests();
						Assert.Empty(form.PlayNextQueueSnapshotForTests);

						// Removing a queued entry from playlist prunes it from the queue.
						SelectOnlyRow(form.PlaylistViewForTests, 2);
						Assert.Equal(1, form.QueueSelectedToPlayNextForTests());
						Assert.Single(form.PlayNextQueueSnapshotForTests);
						StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
						Assert.Empty(form.PlayNextQueueSnapshotForTests);

						// Unplayable first queued entry falls through to the next queued entry before normal playlist order.
						var unplayablePath = ((VideoFileInfo)form.PlaylistViewForTests.Items[0].Tag!).FilePath;
						var fallbackQueuedPath = ((VideoFileInfo)form.PlaylistViewForTests.Items[2].Tag!).FilePath;
						backend.OpenShouldSucceed = p => !string.Equals(p, unplayablePath, StringComparison.OrdinalIgnoreCase);
						form.PlaylistViewForTests.SelectedIndices.Clear();
						form.PlaylistViewForTests.Items[0].Selected = true;
						Assert.Equal(1, form.QueueSelectedToPlayNextForTests());
						form.PlaylistViewForTests.SelectedIndices.Clear();
						form.PlaylistViewForTests.Items[2].Selected = true;
						Assert.Equal(1, form.QueueSelectedToPlayNextForTests());
						StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
						Assert.Equal(fallbackQueuedPath, backend.PlayedFiles.Last());
						Assert.Empty(form.PlayNextQueueSnapshotForTests);
						backend.OpenShouldSucceed = null;

						// Clicking a stale menu entry whose file was already consumed does not play or remove another item.
						var firstQueued = ((VideoFileInfo)form.PlaylistViewForTests.Items[0].Tag!).FilePath;
						var secondQueued = ((VideoFileInfo)form.PlaylistViewForTests.Items[1].Tag!).FilePath;
						form.PlaylistViewForTests.SelectedIndices.Clear();
						form.PlaylistViewForTests.Items[0].Selected = true;
						Assert.Equal(1, form.QueueSelectedToPlayNextForTests());
						form.PlaylistViewForTests.SelectedIndices.Clear();
						form.PlaylistViewForTests.Items[1].Selected = true;
						Assert.Equal(1, form.QueueSelectedToPlayNextForTests());
						form.PopulatePlayNextQueueMenuForTests();
						var staleMenuItem = form.PlayNextQueueMenuForTests.DropDownItems[3];
						// Simulate EndReached consuming firstQueued while menu was open.
						StaTestHelper.WaitPumping(form.TriggerEndReachedForTestsAsync());
						Assert.Equal(new[] { secondQueued }, form.PlayNextQueueSnapshotForTests);
						// Invoking stale item for firstQueued must NOT remove/play secondQueued.
						staleMenuItem.PerformClick();
						Application.DoEvents();
						Assert.Equal(firstQueued, backend.PlayedFiles.Last());
						Assert.Equal(new[] { secondQueued }, form.PlayNextQueueSnapshotForTests);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		private static List<string> GetVisibleNames(MainForm form)
		{
			var list = new List<string>();
			foreach (ListViewItem item in form.PlaylistViewForTests.Items)
			{
				list.Add(item.Text);
			}
			return list;
		}

		private static void SelectOnlyRow(ListView lv, int index)
		{
			lv.SelectedIndices.Clear();
			lv.Items[index].Selected = true;
			lv.Items[index].Focused = true;
		}
	}
}
