using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class ManageBookmarksUia113Tests
	{
		private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				if (predicate()) return true;
				System.Threading.Thread.Sleep(15);
			}
			Application.DoEvents();
			return predicate();
		}

		[Fact]
		public void ManageBookmarksForm_ExposesOneAccessibleListItemPerBookmark_NamedWithTimeAndLabel_InTimeOrder()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_bm_uia_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
				const string vid = @"C:\v\chaptered.mkv";

				// Insert intentionally out of time order to prove ascending sort order.
				StaTestHelper.Run(() =>
				{
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(vid, "Third", 45_000));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(vid, "First", 5_000));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(vid, "Second", 20_000));

					using var dlg = new ManageBookmarksForm(db, vid, ThemeManager.GetThemeColors(UITheme.ModernDark), _ => Task.CompletedTask);
					dlg.Show();
					try
					{
						var list = dlg.BookmarksListBoxForTests;
						Assert.True(WaitUntil(() => list.Items.Count == 3, 5_000));

						var listAcc = list.AccessibilityObject;
						Assert.Equal(3, listAcc.GetChildCount());

						var expectedInitial = new[] { "00:05 - First", "00:20 - Second", "00:45 - Third" };
						for (int i = 0; i < expectedInitial.Length; i++)
						{
							var child = listAcc.GetChild(i);
							Assert.NotNull(child);
							Assert.Equal(AccessibleRole.ListItem, child!.Role);
							Assert.True(child.GetChildCount() <= 0, $"Expected leaf bookmark ListItem with no children, got {child.GetChildCount()}.");
							Assert.Equal(expectedInitial[i], child.Name);
						}

						// Rename middle bookmark -> name updates and time order stays intact.
						list.SelectedIndex = 1;
						dlg.RenameTextBoxForTests.Text = "Middle Scene";
						StaTestHelper.WaitPumping(dlg.RenameSelectedAsync());
						Assert.True(WaitUntil(() => list.Items.Count == 3 && listAcc.GetChild(1)?.Name == "00:20 - Middle Scene", 5_000));
						Assert.Equal(3, listAcc.GetChildCount());
						Assert.Equal("00:05 - First", listAcc.GetChild(0)?.Name);
						Assert.Equal("00:20 - Middle Scene", listAcc.GetChild(1)?.Name);
						Assert.Equal("00:45 - Third", listAcc.GetChild(2)?.Name);

						// Delete middle bookmark -> 2 elements remain in time order.
						list.SelectedIndex = 1;
						StaTestHelper.WaitPumping(dlg.DeleteSelectedAsync());
						Assert.True(WaitUntil(() => list.Items.Count == 2, 5_000));
						Assert.Equal(2, listAcc.GetChildCount());
						Assert.Equal("00:05 - First", listAcc.GetChild(0)?.Name);
						Assert.Equal("00:45 - Third", listAcc.GetChild(1)?.Name);
					}
					finally
					{
						if (!dlg.IsDisposed) dlg.Close();
					}
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
