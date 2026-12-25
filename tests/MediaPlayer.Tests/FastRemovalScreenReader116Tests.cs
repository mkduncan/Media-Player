using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class FastRemovalScreenReader116Tests
	{
		private readonly ITestOutputHelper _output;

		public FastRemovalScreenReader116Tests(ITestOutputHelper output)
		{
			_output = output;
		}

		private const uint EVENT_OBJECT_CREATE = 0x8000;
		private const uint EVENT_OBJECT_DESTROY = 0x8001;
		private const uint EVENT_OBJECT_REORDER = 0x8004;
		private const uint EVENT_OBJECT_SELECTION = 0x8006;
		private const uint EVENT_OBJECT_SELECTIONREMOVE = 0x8008;
		private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
		private const int OBJID_CLIENT = unchecked((int)0xFFFFFFFC);

		private delegate void WinEventDelegate(
			IntPtr hWinEventHook,
			uint eventType,
			IntPtr hwnd,
			int idObject,
			int idChild,
			uint dwEventThread,
			uint dwmsEventTime);

		[DllImport("user32.dll")]
		private static extern IntPtr SetWinEventHook(
			uint eventMin,
			uint eventMax,
			IntPtr hmodWinEventProc,
			WinEventDelegate lpfnWinEventProc,
			uint idProcess,
			uint idThread,
			uint dwFlags);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

		[DllImport("kernel32.dll")]
		private static extern uint GetCurrentThreadId();

		private const int WM_CHAR = 0x0102;

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

		private static List<VideoFileInfo> MakePlaylist(string dir, int count)
		{
			var list = new List<VideoFileInfo>(count);
			for (int i = 0; i < count; i++)
			{
				var name = $"entry_{i:D4}.mp4";
				list.Add(new VideoFileInfo
				{
					FilePath = Path.Combine(dir, name),
					Filename = name,
					Extension = ".mp4",
					Directory = dir,
					DurationMs = 10_000,
					FileSize = 1_024
				});
			}
			return list;
		}

		[Fact]
		public void PlaylistListView_VirtualMode_BulkRemoval_RaisesSingleReorderEventAndZeroPerRowDestroyEvents()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_fast_rm_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					var items = MakePlaylist(tempDir, 1000);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					Assert.True(form.PlaylistViewForTests.VirtualMode);
					form.SetPlaylistForTests(items);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true));
					Assert.Equal(1000, form.PlaylistViewForTests.Items.Count);

					// Touch every row's AccessibleObject like an attached screen reader / UIA client.
					int touched = 0;
					for (int i = 0; i < 1000; i++)
					{
						var lvi = form.PlaylistViewForTests.Items[i];
						_ = lvi.Text;
						if (lvi.SubItems.Count > 0)
						{
							touched += lvi.SubItems.Count;
						}
					}
					_ = form.PlaylistViewForTests.AccessibilityObject.GetChildCount();
					Assert.True(touched >= 1000);

					using (form.PlaylistViewForTests.BeginBulkUpdate(announceReorderOnEnd: false))
					{
						for (int i = 100; i < 600; i++)
						{
							form.PlaylistViewForTests.Items[i].Selected = true;
						}
						form.PlaylistViewForTests.Items[250].Focused = true;
					}
					Assert.Equal(500, form.PlaylistViewForTests.SelectedIndices.Count);
					Application.DoEvents();

					int createCount = 0;
					var createChildren = new List<int>();
					int createDuringRemove = 0;
					bool inRemoveCall = false;
					int destroyCount = 0;
					int reorderCount = 0;
					int selectionRemoveCount = 0;
					IntPtr targetHwnd = form.PlaylistViewForTests.Handle;

					WinEventDelegate handler = (_, evt, hwnd, idObject, idChild, _, _) =>
					{
						if (hwnd != targetHwnd) return;
						switch (evt)
						{
							case EVENT_OBJECT_CREATE when idObject == OBJID_CLIENT && idChild > 0:
								createCount++;
								if (inRemoveCall) createDuringRemove++;
								if (createChildren.Count < 45) createChildren.Add(idChild);
								break;
							case EVENT_OBJECT_DESTROY when idObject == OBJID_CLIENT && idChild > 0:
								destroyCount++;
								break;
							case EVENT_OBJECT_REORDER when idObject == OBJID_CLIENT && idChild == 0:
								reorderCount++;
								break;
							case EVENT_OBJECT_SELECTIONREMOVE when idObject == OBJID_CLIENT && idChild > 0:
								selectionRemoveCount++;
								break;
						}
					};

					uint pid = (uint)Process.GetCurrentProcess().Id;
					uint tid = GetCurrentThreadId();
					IntPtr hook = SetWinEventHook(
						EVENT_OBJECT_CREATE,
						EVENT_OBJECT_SELECTIONREMOVE,
						IntPtr.Zero,
						handler,
						pid,
						tid,
						WINEVENT_OUTOFCONTEXT);
					Assert.NotEqual(IntPtr.Zero, hook);
					try
					{
						int beforeBulkReorder = form.PlaylistViewForTests.BulkReorderEventCountForTests;
						var sw = Stopwatch.StartNew();
						inRemoveCall = true;
						StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
						inRemoveCall = false;
						Application.DoEvents();
						sw.Stop();

						_output.WriteLine(
							$"FAST_RM_MS={sw.Elapsed.TotalMilliseconds:F1} REORDER={reorderCount} CREATE={createCount} (DURING_REMOVE={createDuringRemove} CHILDREN=[{string.Join(",", createChildren)}]) DESTROY={destroyCount} SEL_REMOVE={selectionRemoveCount} BULK_DELTA={form.PlaylistViewForTests.BulkReorderEventCountForTests - beforeBulkReorder}");

						Assert.True(sw.Elapsed <= TimeSpan.FromSeconds(2),
							$"Bulk removal took {sw.Elapsed.TotalMilliseconds:F1} ms (limit 2000 ms).");
						Assert.Equal(1, form.PlaylistViewForTests.BulkReorderEventCountForTests - beforeBulkReorder);
						Assert.Equal(1, reorderCount);
						Assert.Equal(0, destroyCount);
						Assert.Equal(0, selectionRemoveCount);
						Assert.True(createCount < 100,
							$"Expected only viewport-slot CREATE events (no per-row events for 500 removed/remaining rows), got {createCount}.");
					}
					finally
					{
						UnhookWinEvent(hook);
						GC.KeepAlive(handler);
					}

					var expectedPaths = items.Take(100).Concat(items.Skip(600)).Select(x => x.FilePath).ToList();
					Assert.Equal(500, form.PlaylistViewForTests.Items.Count);
					Assert.Equal(expectedPaths, form.GetPlaylistSnapshotForTests().Select(x => x.FilePath).ToList());
					Assert.Equal(expectedPaths, Enumerable.Range(0, 500).Select(i => ((VideoFileInfo)form.PlaylistViewForTests.Items[i].Tag!).FilePath).ToList());
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void PlaylistListView_VirtualMode_SelectionFocusHighlightThumbnailsAndCloseCleanly()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_virt_compat_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					Application.DoEvents();

					var items = MakePlaylist(tempDir, 20);
					form.SetPlaylistForTests(items);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true));

					var list = form.PlaylistViewForTests;
					list.Items[2].Selected = true;
					list.Items[5].Selected = true;
					list.Items[5].Focused = true;

					// Compatibility SelectedItems wrapper checks.
					Assert.Equal(2, list.SelectedItems.Count);
					Assert.Equal(items[2].FilePath, ((VideoFileInfo)list.SelectedItems[0].Tag!).FilePath);
					Assert.Equal(
						new[] { items[2].FilePath, items[5].FilePath },
						list.SelectedItems.Select(lvi => ((VideoFileInfo)lvi.Tag!).FilePath).ToArray());

					// Fast direct helpers avoid materializing ListViewItems.
					Assert.Equal(
						new[] { items[2].FilePath, items[5].FilePath },
						list.GetSelectedFiles().Select(f => f.FilePath).ToArray());
					Assert.Equal(items[5].FilePath, list.GetFocusedFile()?.FilePath);

					// Playing item receives bold highlight in virtual mode.
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(3, allowResume: false));
					Application.DoEvents();
					Assert.True(list.Items[3].Font.Bold);
					Assert.False(list.Items[2].Font.Bold);

					// Thumbnails mode resolves ImageIndex from ImageList and survives eviction.
					form.SetPlaylistViewModeForTests(PlaylistViewMode.Thumbnails);
					Application.DoEvents();
					Assert.Equal(View.LargeIcon, list.View);
					Assert.Equal("default", form.GetThumbnailImageKeyForTests(items[0].FilePath));

					using var bmp1 = new Bitmap(16, 16);
					form.AddThumbnailToLruCacheForTests(items[0].FilePath, (Image)bmp1.Clone());
					Assert.Equal(items[0].FilePath, form.GetThumbnailImageKeyForTests(items[0].FilePath));
					Assert.True(list.Items[0].ImageIndex >= 0);

					form.ClearThumbnailCacheForTests();
					form.ApplyPlaceholderToAllThumbnailItemsForTests();
					Assert.Equal("default", form.GetThumbnailImageKeyForTests(items[0].FilePath));

					// Clean close resets VirtualListSize to 0 before WM_DESTROY finishes.
					var sw = Stopwatch.StartNew();
					form.Close();
					Application.DoEvents();
					sw.Stop();
					Assert.Equal(0, list.VirtualListSize);
					Assert.True(sw.Elapsed <= TimeSpan.FromSeconds(5),
						$"Closing virtual MainForm took {sw.Elapsed.TotalMilliseconds:F1} ms.");
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void PlaylistListView_VirtualMode_UndoRedoAndFilterPreserveOrderAndSelection()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_virt_undo_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					var items = MakePlaylist(tempDir, 1000);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					form.SetPlaylistForTests(items);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true));
					Assert.Equal(1000, form.PlaylistViewForTests.Items.Count);

					var expectedSelected = items.Skip(100).Take(500).Select(i => i.FilePath).ToList();
					using (form.PlaylistViewForTests.BeginBulkUpdate(announceReorderOnEnd: false))
					{
						for (int i = 100; i < 600; i++)
						{
							form.PlaylistViewForTests.Items[i].Selected = true;
						}
						form.PlaylistViewForTests.Items[250].Focused = true;
					}

					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.Equal(500, form.PlaylistViewForTests.Items.Count);

					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(1000, form.PlaylistViewForTests.Items.Count);
					Assert.Equal(500, form.PlaylistViewForTests.SelectedIndices.Count);
					Assert.Equal(expectedSelected, form.PlaylistViewForTests.GetSelectedFiles().Select(f => f.FilePath).ToList());
					Assert.Equal(items[250].FilePath, form.PlaylistViewForTests.GetFocusedFile()?.FilePath);

					StaTestHelper.WaitPumping(form.SearchPlaylistForTestsAsync("entry_0250.mp4"));
					Assert.Single(form.PlaylistViewForTests.Items);
					Assert.Equal("entry_0250.mp4", ((VideoFileInfo)form.PlaylistViewForTests.Items[0].Tag!).Filename);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void PlaylistListView_VirtualMode_TypingANameSelectsTheNextEntryThatStartsWithIt()
		{
			StaTestHelper.Run(() =>
			{
				string[] names = { "Alpha.mp4", "Beta.mp4", "Bravo.mp4", "Übung.mp4", "beta 2.mp4" };

				// A new list each time: Windows joins letters that are typed in quick succession in one list.
				int TypeFrom(int focused, string text)
				{
					using var form = new Form();
					using var list = new PlaylistListView { Dock = DockStyle.Fill, View = View.Details, VirtualMode = true };
					list.Columns.Add("Name", 200);
					form.Controls.Add(list);
					form.Show();
					list.SetVirtualRows(names.Select(n => new PlaylistVirtualRow
					{
						File = new VideoFileInfo { FilePath = @"C:\media\" + n, Filename = n },
						Columns = new[] { n }
					}).ToArray());
					list.Items[focused].Focused = true;
					foreach (char c in text) SendMessage(list.Handle, WM_CHAR, (IntPtr)c, IntPtr.Zero);
					return Assert.Single(list.SelectedIndices.Cast<int>());
				}

				Assert.Equal(2, TypeFrom(0, "br"));
				Assert.Equal(3, TypeFrom(0, "ü"));
				Assert.Equal(4, TypeFrom(2, "be")); // the next one after the focus, in any case
				Assert.Equal(0, TypeFrom(4, "a")); // from the end on to the start
			});
		}

		[Fact]
		public void PlaylistListView_VirtualMode_RemovingOneEntryKeepsTheKeyboardFocusInPlace()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_virt_focus_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					var items = MakePlaylist(tempDir, 5);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();
					form.SetPlaylistForTests(items);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true));
					var list = form.PlaylistViewForTests;

					void RemoveRow(int selected, int focused)
					{
						list.Items[selected].Selected = true;
						list.Items[focused].Focused = true;
						StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
						Assert.Empty(list.SelectedIndices.Cast<int>());
					}

					RemoveRow(selected: 1, focused: 1); // the next row takes the place of the removed one
					Assert.Equal(items[2].FilePath, list.GetFocusedFile()?.FilePath);
					RemoveRow(selected: 0, focused: 2); // a row above the focus is removed: left 2, 3, 4
					Assert.Equal(items[3].FilePath, list.GetFocusedFile()?.FilePath);
					RemoveRow(selected: 2, focused: 2); // the last row is removed: left 2, 3
					Assert.Equal(items[3].FilePath, list.GetFocusedFile()?.FilePath);
					RemoveRow(selected: 0, focused: 0);
					RemoveRow(selected: 0, focused: 0);
					Assert.Null(list.GetFocusedFile());
					Assert.Empty(list.Items);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}
	}
}
