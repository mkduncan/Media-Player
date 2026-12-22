using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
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
		private const int WM_KEYDOWN = 0x0100;
		private const int WM_HSCROLL = 0x0114;
		private const int WM_MOUSEHWHEEL = 0x020E;
		private const int SB_LINERIGHT = 1;
		private const int SB_PAGERIGHT = 3;

		[DllImport("user32.dll")]
		[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

		private static int CountForegroundPixelsInRightViewport(ListBox lb, Color bg)
		{
			using var bmp = new Bitmap(lb.ClientSize.Width, lb.ClientSize.Height);
			lb.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
			int count = 0;
			int yEnd = Math.Min(bmp.Height, lb.ItemHeight - 3);
			int xEnd = Math.Max(0, bmp.Width - 6);
			for (int y = 3; y < yEnd; y++)
			{
				for (int x = 200; x < xEnd; x++)
				{
					var px = bmp.GetPixel(x, y);
					int diff = Math.Abs(px.R - bg.R) + Math.Abs(px.G - bg.G) + Math.Abs(px.B - bg.B);
					if (diff > 60)
					{
						count++;
					}
				}
			}
			return count;
		}

		[Fact]
		public void ManageBookmarksForm_Long200CharBookmarkName_ScrollsToEndWithKeyboardAndMouseAndPreservesFullText()
		{
			const string headMarker = "I ";
			const string tailMarker = "END-OF-200-CHAR";
			var spacer = new string(' ', 200 - headMarker.Length - tailMarker.Length);
			var longName = headMarker + spacer + tailMarker;
			Assert.Equal(200, longName.Length);
			Assert.Equal(longName, BookmarkHelper.SanitizeOptionalName(longName));

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_bm_long_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
				const string vid = @"C:\v\long_bookmark.mkv";

				StaTestHelper.Run(() =>
				{
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(vid, longName, 12_000));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(vid, "Second bookmark", 25_000));

					var theme = ThemeManager.GetThemeColors(UITheme.ModernDark);
					using var dlg = new ManageBookmarksForm(db, vid, theme, _ => Task.CompletedTask);
					dlg.Size = dlg.MinimumSize;
					dlg.Show();
					try
					{
						var list = dlg.BookmarksListBoxForTests;
						Assert.True(WaitUntil(() => list.Items.Count == 2, 5_000));
						Application.DoEvents();

						var expectedDisplay = $"00:12 - {longName}";
						Assert.Equal(256, dlg.RenameTextBoxForTests.MaxLength);
						Assert.Equal(longName, dlg.RenameTextBoxForTests.Text);
						Assert.Equal(200, dlg.RenameTextBoxForTests.Text.Length);
						Assert.Equal(expectedDisplay, list.AccessibilityObject.GetChild(0)?.Name);

						var measuredFullWidth = TextRenderer.MeasureText(
							expectedDisplay,
							list.Font,
							new Size(int.MaxValue, int.MaxValue),
							TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;

						Assert.True(list.HorizontalScrollbar);
						Assert.True(list.HorizontalExtent > list.ClientSize.Width, $"Expected HorizontalExtent ({list.HorizontalExtent}) > ClientSize.Width ({list.ClientSize.Width}).");
						Assert.True(list.HorizontalExtent >= measuredFullWidth, $"Expected HorizontalExtent ({list.HorizontalExtent}) >= measured text width ({measuredFullWidth}).");

						int maxOffset = dlg.GetListMaxHorizontalScrollOffsetForTests();
						Assert.True(maxOffset > 0, $"Expected positive max horizontal scroll offset, got {maxOffset}.");
						Assert.Equal(0, dlg.GetListHorizontalScrollOffsetForTests());

						// At scroll offset 0, the right side of the viewport has only spaces (tail is off-screen).
						list.SelectedIndex = 0;
						list.Refresh();
						Application.DoEvents();
						var bg = theme.Highlight;
						Assert.Equal(0, CountForegroundPixelsInRightViewport(list, bg));

						// Keyboard scrolling: Right arrow steps right without changing SelectedIndex.
						list.Focus();
						for (int i = 0; i < 40 && dlg.GetListHorizontalScrollOffsetForTests() < maxOffset; i++)
						{
							SendMessage(list.Handle, WM_KEYDOWN, (IntPtr)Keys.Right, IntPtr.Zero);
						}
						Application.DoEvents();
						Assert.Equal(0, list.SelectedIndex);
						Assert.Equal(maxOffset, dlg.GetListHorizontalScrollOffsetForTests());

						list.Refresh();
						Application.DoEvents();
						int tailPixelsKb = CountForegroundPixelsInRightViewport(list, bg);
						Assert.True(
							tailPixelsKb >= 40,
							$"Expected >= 40 visible tail foreground pixels in right viewport after keyboard scroll to end, got {tailPixelsKb}.");

						// Vertical arrow navigation still moves selection to the second bookmark.
						SendMessage(list.Handle, WM_KEYDOWN, (IntPtr)Keys.Down, IntPtr.Zero);
						Application.DoEvents();
						Assert.Equal(1, list.SelectedIndex);
						list.SelectedIndex = 0;
						Application.DoEvents();

						// Left arrow steps back toward 0.
						SendMessage(list.Handle, WM_KEYDOWN, (IntPtr)Keys.Left, IntPtr.Zero);
						Application.DoEvents();
						Assert.True(dlg.GetListHorizontalScrollOffsetForTests() < maxOffset);

						// Mouse scrolling: scroll to 0, step right via scrollbar arrow (SB_LINERIGHT) and track click (SB_PAGERIGHT),
						// then drag thumb to end via WM_HSCROLL, verify pixels, and scroll left via WM_MOUSEHWHEEL.
						dlg.SetListHorizontalScrollOffsetForTests(0);
						list.Refresh();
						Application.DoEvents();
						Assert.Equal(0, dlg.GetListHorizontalScrollOffsetForTests());
						Assert.Equal(0, CountForegroundPixelsInRightViewport(list, bg));

						SendMessage(list.Handle, WM_HSCROLL, (IntPtr)SB_LINERIGHT, IntPtr.Zero);
						Application.DoEvents();
						int afterLineRight = dlg.GetListHorizontalScrollOffsetForTests();
						Assert.True(afterLineRight > 0, $"Expected SB_LINERIGHT to increase horizontal scroll offset from 0, got {afterLineRight}.");

						SendMessage(list.Handle, WM_HSCROLL, (IntPtr)SB_PAGERIGHT, IntPtr.Zero);
						Application.DoEvents();
						int afterPageRight = dlg.GetListHorizontalScrollOffsetForTests();
						Assert.True(afterPageRight > afterLineRight, $"Expected SB_PAGERIGHT to advance horizontal scroll offset beyond {afterLineRight}, got {afterPageRight}.");

						dlg.SetListHorizontalScrollOffsetForTests(maxOffset);
						list.Refresh();
						Application.DoEvents();
						Assert.Equal(maxOffset, dlg.GetListHorizontalScrollOffsetForTests());
						int tailPixelsMouse = CountForegroundPixelsInRightViewport(list, bg);
						Assert.True(
							tailPixelsMouse >= 40,
							$"Expected >= 40 visible tail foreground pixels in right viewport after mouse scroll to end, got {tailPixelsMouse}.");

						var leftWheelWParam = (IntPtr)(((int)(short)-240) << 16);
						SendMessage(list.Handle, WM_MOUSEHWHEEL, leftWheelWParam, IntPtr.Zero);
						Application.DoEvents();
						Assert.True(dlg.GetListHorizontalScrollOffsetForTests() < maxOffset);

						// Increasing font size updates HorizontalExtent proportionally.
						int originalExtent = list.HorizontalExtent;
						using var largerFont = new Font(dlg.Font.FontFamily, dlg.Font.Size * 1.5f, dlg.Font.Style);
						dlg.Font = largerFont;
						Application.DoEvents();
						Assert.True(list.HorizontalExtent > originalExtent, $"Expected HorizontalExtent ({list.HorizontalExtent}) > original ({originalExtent}) after font resize.");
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

		[Fact]
		public void MainForm_KeyboardShortcuts_IncludesManageBookmarksHorizontalScrolling()
		{
			var shortcuts = MainForm.KeyboardShortcuts;
			Assert.Contains(shortcuts, s =>
				string.Equals(s.Keys, "Ctrl+Left / Ctrl+Right", StringComparison.Ordinal) &&
				string.Equals(s.Action, MediaPlayer.Resources.UiStrings.Get("Shortcut_BookmarksScrollHoriz"), StringComparison.Ordinal));
			Assert.Contains(shortcuts, s =>
				string.Equals(s.Keys, "Shift+Home / Shift+End", StringComparison.Ordinal) &&
				string.Equals(s.Action, MediaPlayer.Resources.UiStrings.Get("Shortcut_BookmarksScrollEnds"), StringComparison.Ordinal));
		}
	}
}
