using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;
using MediaPlayer.Resources;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public class PlaylistUndo114Tests
	{
		private readonly ITestOutputHelper _output;

		public PlaylistUndo114Tests(ITestOutputHelper output)
		{
			_output = output;
		}
		private static VideoFileInfo MakeVideo(string directory, int index, long durationMs = 24_000, Dictionary<string, string>? metadata = null)
		{
			int mixed = (index * 37 + 13) % 1000;
			var name = $"entry_{index:D4}_r{mixed:D4}.mp4";
			var path = Path.Combine(directory, name);
			return new VideoFileInfo
			{
				FilePath = path,
				Filename = name,
				Directory = directory,
				DurationMs = durationMs,
				Metadata = metadata ?? new Dictionary<string, string>()
			};
		}

		private static List<VideoFileInfo> MakeOrderedPlaylist(string directory, int count, bool createFilesOnDisk = false)
		{
			var list = new List<VideoFileInfo>(count);
			for (int i = 0; i < count; i++)
			{
				var info = MakeVideo(directory, i, 10_000 + i * 10);
				if (createFilesOnDisk)
				{
					File.WriteAllBytes(info.FilePath, Array.Empty<byte>());
				}
				list.Add(info);
			}
			return list;
		}

		[Fact]
		public void PlaylistUndoHistory_EnforcesLifoBoundsNullAndClear()
		{
			var history = new PlaylistUndoHistory(maxEntries: 2);
			Assert.False(history.CanUndo);
			Assert.Equal(0, history.Count);
			Assert.False(history.TryPop(out var empty));
			Assert.Null(empty);

			history.Push(null);
			Assert.False(history.CanUndo);

			var e1 = new PlaylistUndoEntry(PlaylistUndoKind.RemoveEntries, new[] { MakeVideo(@"C:\m", 1) }, new[] { @"C:\m\1" }, null, null, 1);
			var e2 = new PlaylistUndoEntry(PlaylistUndoKind.RemoveEntries, new[] { MakeVideo(@"C:\m", 2) }, new[] { @"C:\m\2" }, null, null, 1);
			var e3 = new PlaylistUndoEntry(PlaylistUndoKind.ClearPlaylist, new[] { MakeVideo(@"C:\m", 3) }, Array.Empty<string>(), null, null, 1);

			history.Push(e1);
			history.Push(e2);
			history.Push(e3);
			Assert.Equal(2, history.Count);
			Assert.True(history.CanUndo);

			Assert.True(history.TryPop(out var popped1));
			Assert.Same(e3, popped1);
			Assert.True(history.TryPop(out var popped2));
			Assert.Same(e2, popped2);
			Assert.False(history.CanUndo);

			history.Push(e1);
			history.Clear();
			Assert.Equal(0, history.Count);
			Assert.False(history.CanUndo);

			// Zero/negative max clamps cleanly to 1.
			var single = new PlaylistUndoHistory(maxEntries: 0);
			single.Push(e1);
			single.Push(e2);
			Assert.Equal(1, single.Count);
			Assert.True(single.TryPop(out var only));
			Assert.Same(e2, only);
		}

		[Fact]
		public async Task ReplaceAllMediaFiles_KeepsRowsThatWereNotLoaded_BehindTheEntryTheyFollowed()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), "MpKeepRows_" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(tempDir);
			try
			{
				VideoFileInfo Make(string name) => new() { FilePath = @"C:\v\" + name, Filename = name, Directory = @"C:\v", DurationMs = 1000 };
				using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
				async Task<string> Saved() => string.Join(" ", (await db.GetAllFilesAsync()).Select(f => f.Filename));

				await db.ReplaceAllMediaFilesAsync("x1 a x2 x3 b c x4".Split(' ').Select(Make).ToList());
				var loaded = new[] { @"C:\V\A", @"C:\v\b", @"C:\v\c" };

				// c is taken away, d comes in, and a and b change places.
				Assert.Equal(3, await db.ReplaceAllMediaFilesAsync("b d a".Split(' ').Select(Make).ToList(), loaded));
				Assert.Equal("x1 b x4 d a x2 x3", await Saved());

				Assert.Equal(0, await db.ReplaceAllMediaFilesAsync(Array.Empty<VideoFileInfo>(), new[] { @"C:\v\a", @"C:\v\b", @"C:\v\d" }));
				Assert.Equal("x1 x4 x2 x3", await Saved());

				Assert.Equal(1, await db.ReplaceAllMediaFilesAsync(new[] { Make("a") }));
				Assert.Equal("a", await Saved());
			}
			finally
			{
				Directory.Delete(tempDir, recursive: true);
			}
		}

		[Fact]
		public async Task PlaylistDatabase_DeleteMediaFilesAndReplaceAll_PreserveOrderBookmarksPositionsAndFaces()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_undo_db_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var dbPath = Path.Combine(tempDir, "playlist.db");
				var items = MakeOrderedPlaylist(tempDir, 1000);
				items[5] = MakeVideo(tempDir, 5, 55_000, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
				{
					["title"] = "Custom Title",
					["face_scan_hash"] = "hash123",
					["face_subjects"] = "Subject 1"
				});

				using (var db = new PlaylistDatabase(dbPath))
				{
					Assert.Equal(0, await db.DeleteMediaFilesAsync(Array.Empty<string>()));
					Assert.Equal(0, await db.DeleteMediaFilesAsync(null!));

					var (ok, fail) = await db.UpsertFilesAsync(items);
					Assert.Equal(1000, ok);
					Assert.Equal(0, fail);

					await db.AddBookmarkAsync(items[100].FilePath, "Removed Mark", 2500);
					await db.AddBookmarkAsync(items[750].FilePath, "Kept Mark", 6000);
					await db.SavePlaybackPositionAsync(items[250].FilePath, 9123, 24000);
					var savedSubjects = await db.ResolveAndSaveVideoSubjectsAsync(
						items[250].FilePath,
						new[]
						{
							new ClassifiedFaceSubject
							{
								SubjectId = 1,
								AppearanceCount = 2,
								ScreenTimeMs = 2000,
								CentroidEmbedding = new float[] { 1f, 0f, 0f, 0f }
							}
						},
						linkAcrossVideos: false);
					string savedSubjectKey = savedSubjects[0].SubjectKey!;
					await db.RenameFaceSubjectAsync(savedSubjectKey, "Preserved Person");

					var toDelete = new List<string> { "   ", "" };
					toDelete.AddRange(items.Skip(100).Take(500).Select(i => i.FilePath));
					int deleted = await db.DeleteMediaFilesAsync(toDelete);
					Assert.Equal(500, deleted);

					var afterDelete = await db.GetAllFilesAsync();
					Assert.Equal(500, afterDelete.Count);
					var expectedRemaining = items.Take(100).Concat(items.Skip(600)).Select(i => i.FilePath).ToList();
					Assert.Equal(expectedRemaining, afterDelete.Select(i => i.FilePath).ToList());

					// Bookmarks, positions, and face subjects survive batch removal.
					Assert.Single(await db.GetBookmarksAsync(items[100].FilePath));
					Assert.Single(await db.GetBookmarksAsync(items[750].FilePath));
					Assert.Equal(9123L, (await db.GetPlaybackPositionAsync(items[250].FilePath)));
					Assert.Contains(await db.GetAllFaceSubjectsAsync(), s => s.SubjectKey == savedSubjectKey && s.DisplayName == "Preserved Person");

					// ReplaceAll restores exact non-alphabetical order (including metadata) and clears on empty list.
					int inserted = await db.ReplaceAllMediaFilesAsync(items);
					Assert.Equal(1000, inserted);

					var restored = await db.GetAllFilesAsync();
					Assert.Equal(items.Select(i => i.FilePath).ToList(), restored.Select(i => i.FilePath).ToList());
					Assert.Equal("entry_0005_r0198.mp4", restored[5].Filename);
					Assert.Equal(tempDir, restored[5].Directory);
					Assert.Equal(55_000, restored[5].DurationMs);
					Assert.Equal("Custom Title", restored[5].Metadata["title"]);
					Assert.Equal("hash123", restored[5].Metadata["face_scan_hash"]);
					Assert.Empty(restored[0].Metadata);

					Assert.Single(await db.GetBookmarksAsync(items[100].FilePath));
					Assert.Single(await db.GetBookmarksAsync(items[750].FilePath));
					Assert.Equal(9123L, (await db.GetPlaybackPositionAsync(items[250].FilePath)));
					Assert.Contains(await db.GetAllFaceSubjectsAsync(), s => s.SubjectKey == savedSubjectKey && s.DisplayName == "Preserved Person");

					Assert.Equal(0, await db.ReplaceAllMediaFilesAsync(Array.Empty<VideoFileInfo>()));
					Assert.Empty(await db.GetAllFilesAsync());
					Assert.Equal(0, await db.ReplaceAllMediaFilesAsync(null!));

					// Restore again before disposing to confirm rowid order persists across reopen.
					Assert.Equal(1000, await db.ReplaceAllMediaFilesAsync(items));
				}

				using (var reopened = new PlaylistDatabase(dbPath))
				{
					var persisted = await reopened.GetAllFilesAsync();
					Assert.Equal(items.Select(i => i.FilePath).ToList(), persisted.Select(i => i.FilePath).ToList());
					Assert.Equal(2500L, (await reopened.GetBookmarksAsync(items[100].FilePath))[0].PositionMs);
				}

				var disposedDb = new PlaylistDatabase(dbPath);
				disposedDb.Dispose();
				Assert.Equal(0, await disposedDb.DeleteMediaFilesAsync(new[] { items[0].FilePath }));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void MainForm_Remove500Of1000_UndoRestoresExactOrderSelectionFocusAndBookmarks()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_undo_sta_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var dbPath = Path.Combine(tempDir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					var items = MakeOrderedPlaylist(tempDir, 1000, createFilesOnDisk: true);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(items[100].FilePath, "Removed A", 2500));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(items[250].FilePath, "Removed B", 12000));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(items[750].FilePath, "Kept C", 6000));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					Assert.False(form.CanUndoPlaylistEditForTests);
					Assert.False(form.UndoPlaylistEditMenuItemForTests.Enabled);
					Assert.False(form.UndoPlaylistContextMenuItemForTests.Enabled);

					StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));
					Assert.Equal(1000, form.PlaylistViewForTests.Items.Count);
					Assert.True(form.PlaylistViewForTests.MultiSelect);

					// Select indices 100..599 with focus on 250.
					var expectedSelectedPaths = items.Skip(100).Take(500).Select(i => i.FilePath).ToList();
					form.PlaylistViewForTests.BeginUpdate();
					for (int i = 100; i < 600; i++)
					{
						form.PlaylistViewForTests.Items[i].Selected = true;
					}
					form.PlaylistViewForTests.Items[250].Focused = true;
					form.PlaylistViewForTests.EndUpdate();
					Assert.Equal(500, form.PlaylistViewForTests.SelectedItems.Count);

					// Remove all 500 selected items in one atomic undoable edit.
					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.Equal(500, form.GetPlaylistSnapshotForTests().Count);
					Assert.Equal(500, form.PlaylistViewForTests.Items.Count);
					Assert.Equal(500, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Count);
					Assert.True(form.CanUndoPlaylistEditForTests);
					Assert.True(form.UndoPlaylistEditMenuItemForTests.Enabled);
					Assert.True(form.UndoPlaylistContextMenuItemForTests.Enabled);
					Assert.Equal(UiStrings.Format("Status_RemovedMultipleFromPlaylist", 500), form.StatusLabelForTests.Text);

					// Undo restores exact order, selection, focus, DB order, and bookmarks.
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.False(form.CanUndoPlaylistEditForTests);
					Assert.False(form.UndoPlaylistEditMenuItemForTests.Enabled);
					Assert.False(form.UndoPlaylistContextMenuItemForTests.Enabled);
					Assert.Equal(UiStrings.Format("Status_UndidPlaylistRemove", 500), form.StatusLabelForTests.Text);

					var expectedOrder = items.Select(i => i.FilePath).ToList();
					Assert.Equal(expectedOrder, form.GetPlaylistSnapshotForTests().Select(i => i.FilePath).ToList());
					var uiOrder = new List<string>(1000);
					foreach (ListViewItem lvi in form.PlaylistViewForTests.Items)
					{
						uiOrder.Add(((VideoFileInfo)lvi.Tag!).FilePath);
					}
					Assert.Equal(expectedOrder, uiOrder);
					Assert.Equal(expectedOrder, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Select(i => i.FilePath).ToList());

					var restoredSelectedPaths = new List<string>(500);
					foreach (ListViewItem lvi in form.PlaylistViewForTests.SelectedItems)
					{
						restoredSelectedPaths.Add(((VideoFileInfo)lvi.Tag!).FilePath);
					}
					Assert.Equal(expectedSelectedPaths, restoredSelectedPaths);
					Assert.Equal(items[250].FilePath, ((VideoFileInfo)form.PlaylistViewForTests.FocusedItem!.Tag!).FilePath);

					Assert.Equal(2500L, StaTestHelper.WaitPumping(db.GetBookmarksAsync(items[100].FilePath))[0].PositionMs);
					Assert.Equal(12000L, StaTestHelper.WaitPumping(db.GetBookmarksAsync(items[250].FilePath))[0].PositionMs);
					Assert.Equal(6000L, StaTestHelper.WaitPumping(db.GetBookmarksAsync(items[750].FilePath))[0].PositionMs);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_ClearUndoSequentialUndoEditorDeferralAndPrivacyClear_WorkCleanly()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_undo_ops_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var dbPath = Path.Combine(tempDir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					var items = MakeOrderedPlaylist(tempDir, 5, createFilesOnDisk: true);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(items[2].FilePath, "Mid Mark", 4000));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));

					// Sequential removal 1: remove index 0 (single item).
					form.PlaylistViewForTests.Items[0].Selected = true;
					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.Equal(4, form.GetPlaylistSnapshotForTests().Count);
					Assert.Equal(UiStrings.Get("Status_RemovedFromPlaylist"), form.StatusLabelForTests.Text);

					// Sequential removal 2: clear playlist (4 remaining items, index 1 selected).
					form.PlaylistViewForTests.Items[1].Selected = true;
					var selectedBeforeClear = ((VideoFileInfo)form.PlaylistViewForTests.Items[1].Tag!).FilePath;
					StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
					Assert.Empty(form.GetPlaylistSnapshotForTests());
					Assert.Empty(StaTestHelper.WaitPumping(db.GetAllFilesAsync()));

					// Ctrl+Z inside filter TextBox must NOT hijack text undo or trigger playlist undo.
					form.FilterSearchTextBoxForTests.Focus();
					Application.DoEvents();
					var ctrlZInEditor = new KeyEventArgs(Keys.Control | Keys.Z);
					form.InvokeKeyDownForTests(ctrlZInEditor);
					Assert.False(ctrlZInEditor.Handled);
					Assert.Empty(form.GetPlaylistSnapshotForTests());
					Assert.True(form.CanUndoPlaylistEditForTests);

					// Undo 1 restores the clear (4 items) and selection + bookmark.
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(4, form.GetPlaylistSnapshotForTests().Count);
					Assert.Equal(UiStrings.Format("Status_UndidPlaylistClear", 4), form.StatusLabelForTests.Text);
					Assert.Single(form.PlaylistViewForTests.SelectedItems);
					Assert.Equal(selectedBeforeClear, ((VideoFileInfo)form.PlaylistViewForTests.SelectedItems[0].Tag!).FilePath);
					Assert.Single(StaTestHelper.WaitPumping(db.GetBookmarksAsync(items[2].FilePath)));

					// Undo 2 restores the single removed item (5 items total, original order).
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(5, form.GetPlaylistSnapshotForTests().Count);
					Assert.Equal(UiStrings.Get("Status_UndidPlaylistRemoveOne"), form.StatusLabelForTests.Text);
					Assert.Equal(items.Select(i => i.FilePath).ToList(), form.GetPlaylistSnapshotForTests().Select(i => i.FilePath).ToList());

					// Empty undo is a safe no-op.
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(UiStrings.Get("Status_NothingToUndo"), form.StatusLabelForTests.Text);

					// Privacy invariant: ClearAllFaceDataAsync wipes undo history so erased metadata cannot resurrect.
					form.PlaylistViewForTests.Items[0].Selected = true;
					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.True(form.CanUndoPlaylistEditForTests);
					StaTestHelper.WaitPumping(form.ClearAllFaceDataAsync(confirmPrompt: false));
					Assert.False(form.CanUndoPlaylistEditForTests);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_RemoveThenAddNewFile_UndoRestoresRemovedAndKeepsAddedFile()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_undo_merge_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var dbPath = Path.Combine(tempDir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					var items = MakeOrderedPlaylist(tempDir, 3, createFilesOnDisk: true);
					var addedLater = MakeVideo(tempDir, 99);
					File.WriteAllBytes(addedLater.FilePath, Array.Empty<byte>());

					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));

					// Remove middle entry (index 1).
					form.PlaylistViewForTests.Items[1].Selected = true;
					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.Equal(2, form.GetPlaylistSnapshotForTests().Count);

					// Add a new file after the removal (via SetPlaylistForTests to keep deterministic without ffprobe).
					var withAddition = form.GetPlaylistSnapshotForTests();
					withAddition.Add(addedLater);
					form.SetPlaylistForTests(withAddition);
					StaTestHelper.WaitPumping(db.UpsertFileAsync(addedLater));

					// Undo must restore index 1 in its original slot AND keep the newly added file in memory & DB.
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					var expectedOrder = new[]
					{
						items[0].FilePath,
						items[1].FilePath,
						items[2].FilePath,
						addedLater.FilePath
					};
					Assert.Equal(expectedOrder, form.GetPlaylistSnapshotForTests().Select(i => i.FilePath).ToArray());
					Assert.Equal(expectedOrder, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Select(i => i.FilePath).ToArray());
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_Remove500Of1000_WithoutUia_CompletesWithin2SecondsAndRaisesSingleBulkEvent()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_undo_perf_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var dbPath = Path.Combine(tempDir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					var items = MakeOrderedPlaylist(tempDir, 1000, createFilesOnDisk: true);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));
					Assert.Equal(1000, form.PlaylistViewForTests.Items.Count);

					var expectedSelectedPaths = items.Skip(100).Take(500).Select(i => i.FilePath).ToList();
					using (form.PlaylistViewForTests.BeginBulkUpdate(announceReorderOnEnd: false))
					{
						for (int i = 100; i < 600; i++)
						{
							form.PlaylistViewForTests.Items[i].Selected = true;
						}
						form.PlaylistViewForTests.Items[250].Focused = true;
					}
					Assert.Equal(500, form.PlaylistViewForTests.SelectedItems.Count);

					int beforeRemoveEvents = form.PlaylistViewForTests.BulkReorderEventCountForTests;
					var removeSw = Stopwatch.StartNew();
					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					removeSw.Stop();
					_output.WriteLine($"REMOVE_500_OF_1000_NO_UIA_MS={removeSw.Elapsed.TotalMilliseconds:F1}");

					Assert.True(removeSw.Elapsed <= TimeSpan.FromSeconds(2),
						$"Removing 500 of 1,000 entries without UIA took {removeSw.Elapsed.TotalMilliseconds:F1} ms (limit 2000 ms).");
					Assert.Equal(1, form.PlaylistViewForTests.BulkReorderEventCountForTests - beforeRemoveEvents);
					Assert.Equal(500, form.GetPlaylistSnapshotForTests().Count);
					Assert.Equal(500, form.PlaylistViewForTests.Items.Count);
					Assert.Equal(500, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Count);

					int beforeUndoEvents = form.PlaylistViewForTests.BulkReorderEventCountForTests;
					var undoSw = Stopwatch.StartNew();
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					undoSw.Stop();
					_output.WriteLine($"UNDO_500_OF_1000_NO_UIA_MS={undoSw.Elapsed.TotalMilliseconds:F1}");

					Assert.True(undoSw.Elapsed <= TimeSpan.FromSeconds(2),
						$"Undoing removal of 500 of 1,000 entries without UIA took {undoSw.Elapsed.TotalMilliseconds:F1} ms (limit 2000 ms).");
					Assert.Equal(1, form.PlaylistViewForTests.BulkReorderEventCountForTests - beforeUndoEvents);
					Assert.Equal(1000, form.PlaylistViewForTests.Items.Count);
					Assert.Equal(500, form.PlaylistViewForTests.SelectedItems.Count);
					Assert.Equal(items[250].FilePath, ((VideoFileInfo)form.PlaylistViewForTests.FocusedItem!.Tag!).FilePath);

					var expectedOrder = items.Select(i => i.FilePath).ToList();
					Assert.Equal(expectedOrder, form.GetPlaylistSnapshotForTests().Select(i => i.FilePath).ToList());
					var uiOrder = new List<string>(1000);
					foreach (ListViewItem lvi in form.PlaylistViewForTests.Items)
					{
						uiOrder.Add(((VideoFileInfo)lvi.Tag!).FilePath);
					}
					Assert.Equal(expectedOrder, uiOrder);
					Assert.Equal(expectedOrder, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Select(i => i.FilePath).ToList());

					var restoredSelectedPaths = new List<string>(500);
					foreach (ListViewItem lvi in form.PlaylistViewForTests.SelectedItems)
					{
						restoredSelectedPaths.Add(((VideoFileInfo)lvi.Tag!).FilePath);
					}
					Assert.Equal(expectedSelectedPaths, restoredSelectedPaths);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_UndoMoreThan2000Entries_PreservesFocusedRowFromEarlierBatch()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_undo_multibatch_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var dbPath = Path.Combine(tempDir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					const int total = 2200;
					var items = MakeOrderedPlaylist(tempDir, total, createFilesOnDisk: false);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					form.SetPlaylistForTests(items);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true));
					Assert.Equal(total, form.PlaylistViewForTests.Items.Count);

					// Select one item in batch 0 (index 100, focused) and one in batch 2 (index 2100).
					using (form.PlaylistViewForTests.BeginBulkUpdate(announceReorderOnEnd: false))
					{
						form.PlaylistViewForTests.Items[100].Selected = true;
						form.PlaylistViewForTests.Items[2100].Selected = true;
						form.PlaylistViewForTests.Items[100].Focused = true;
					}

					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.Equal(total - 2, form.PlaylistViewForTests.Items.Count);

					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(total, form.PlaylistViewForTests.Items.Count);
					Assert.Equal(2, form.PlaylistViewForTests.SelectedItems.Count);
					Assert.NotNull(form.PlaylistViewForTests.FocusedItem);
					Assert.Equal(items[100].FilePath, ((VideoFileInfo)form.PlaylistViewForTests.FocusedItem!.Tag!).FilePath);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void PlaylistUndoHistory_RedoStackBoundsPushClearsRedoAndClear()
		{
			var history = new PlaylistUndoHistory(maxEntries: 2);
			var sample = new VideoFileInfo { FilePath = @"C:\v\r.mp4", Filename = "r.mp4" };
			PlaylistUndoEntry MakeEntry(int count) =>
				new(PlaylistUndoKind.RemoveEntries, new[] { sample }, new[] { sample.FilePath }, sample.FilePath, null, count);

			Assert.False(history.CanRedo);
			Assert.Equal(0, history.RedoCount);
			Assert.False(history.TryPopRedo(out var emptyRedo));
			Assert.Null(emptyRedo);

			history.PushRedo(null);
			history.PushUndoFromRedo(null);
			Assert.False(history.CanRedo);
			Assert.False(history.CanUndo);

			history.PushRedo(MakeEntry(1));
			history.PushRedo(MakeEntry(2));
			history.PushRedo(MakeEntry(3));
			Assert.Equal(2, history.RedoCount);
			Assert.True(history.CanRedo);

			Assert.True(history.TryPopRedo(out var r1));
			Assert.Equal(3, r1!.AffectedCount);
			Assert.Equal(1, history.RedoCount);

			history.PushUndoFromRedo(MakeEntry(10));
			Assert.Equal(1, history.Count);
			Assert.Equal(1, history.RedoCount);

			// New undoable edit clears redo stack.
			history.Push(MakeEntry(11));
			Assert.Equal(2, history.Count);
			Assert.False(history.CanRedo);
			Assert.Equal(0, history.RedoCount);

			history.PushRedo(MakeEntry(4));
			Assert.True(history.CanRedo);
			history.ClearRedo();
			Assert.False(history.CanRedo);
			Assert.Equal(2, history.Count);

			history.PushRedo(MakeEntry(5));
			history.Clear();
			Assert.False(history.CanUndo);
			Assert.False(history.CanRedo);
			Assert.Equal(0, history.Count);
			Assert.Equal(0, history.RedoCount);
		}

		[Fact]
		public void MainForm_Remove500Of1000_UndoThenRedo_RestoresExactPostRemoveListAndDb()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_redo_500_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var dbPath = Path.Combine(tempDir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					var items = MakeOrderedPlaylist(tempDir, 1000, createFilesOnDisk: false);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(items[250].FilePath, "Keep Me", 4000));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					Assert.False(form.RedoPlaylistEditMenuItemForTests.Enabled);
					Assert.False(form.RedoPlaylistContextMenuItemForTests.Enabled);

					form.SetPlaylistForTests(items);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true));
					using (form.PlaylistViewForTests.BeginBulkUpdate(announceReorderOnEnd: false))
					{
						for (int i = 100; i < 600; i++)
						{
							form.PlaylistViewForTests.Items[i].Selected = true;
						}
						form.PlaylistViewForTests.Items[250].Focused = true;
					}

					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					var expectedAfterRemove = form.GetPlaylistSnapshotForTests().Select(f => f.FilePath).ToList();
					Assert.Equal(500, expectedAfterRemove.Count);
					Assert.False(form.CanRedoPlaylistEditForTests);
					Assert.False(form.RedoPlaylistEditMenuItemForTests.Enabled);

					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(1000, form.GetPlaylistSnapshotForTests().Count);
					Assert.True(form.CanRedoPlaylistEditForTests);
					Assert.True(form.RedoPlaylistEditMenuItemForTests.Enabled);
					Assert.True(form.RedoPlaylistContextMenuItemForTests.Enabled);

					StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());
					Assert.Equal(expectedAfterRemove, form.GetPlaylistSnapshotForTests().Select(f => f.FilePath).ToList());
					Assert.Equal(expectedAfterRemove, form.PlaylistViewForTests.Items.Cast<ListViewItem>().Select(l => ((VideoFileInfo)l.Tag!).FilePath).ToList());
					Assert.Equal(expectedAfterRemove, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Select(f => f.FilePath).ToList());
					Assert.Single(StaTestHelper.WaitPumping(db.GetBookmarksAsync(items[250].FilePath)));
					Assert.Equal(UiStrings.Format("Status_RedidPlaylistRemove", 500), form.StatusLabelForTests.Text);
					Assert.False(form.CanRedoPlaylistEditForTests);
					Assert.False(form.RedoPlaylistEditMenuItemForTests.Enabled);
					Assert.True(form.CanUndoPlaylistEditForTests);
					Assert.True(form.UndoPlaylistEditMenuItemForTests.Enabled);

					// Undo again restores exact 1,000-item order.
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(items.Select(f => f.FilePath).ToList(), form.GetPlaylistSnapshotForTests().Select(f => f.FilePath).ToList());
					Assert.True(form.CanRedoPlaylistEditForTests);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_ClearUndoRedo_SequentialUndoRedo_NewEditClearsRedo_AndEditorDeferral()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_redo_seq_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var dbPath = Path.Combine(tempDir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					var items = MakeOrderedPlaylist(tempDir, 5, createFilesOnDisk: false);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					form.SetPlaylistForTests(items);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true));

					// Remove1 (item 0) -> Remove2 (item 1) -> Undo -> Undo -> Redo -> Redo.
					form.PlaylistViewForTests.Items[0].Selected = true;
					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.Equal(4, form.GetPlaylistSnapshotForTests().Count);

					form.PlaylistViewForTests.Items[0].Selected = true;
					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.Equal(3, form.GetPlaylistSnapshotForTests().Count);

					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(4, form.GetPlaylistSnapshotForTests().Count);
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(5, form.GetPlaylistSnapshotForTests().Count);

					StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());
					Assert.Equal(4, form.GetPlaylistSnapshotForTests().Count);
					Assert.Equal(UiStrings.Get("Status_RedidPlaylistRemoveOne"), form.StatusLabelForTests.Text);

					// Ctrl+Y inside filter TextBox must NOT hijack editor redo or trigger playlist redo.
					form.FilterSearchTextBoxForTests.Focus();
					Application.DoEvents();
					var ctrlYInEditor = new KeyEventArgs(Keys.Control | Keys.Y);
					form.InvokeKeyDownForTests(ctrlYInEditor);
					Assert.False(ctrlYInEditor.Handled);
					Assert.Equal(4, form.GetPlaylistSnapshotForTests().Count);
					Assert.True(form.CanRedoPlaylistEditForTests);

					StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());
					Assert.Equal(3, form.GetPlaylistSnapshotForTests().Count);
					Assert.False(form.CanRedoPlaylistEditForTests);

					// Undo then new removal clears redo stack.
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.True(form.CanRedoPlaylistEditForTests);
					form.PlaylistViewForTests.Items[0].Selected = true;
					StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
					Assert.False(form.CanRedoPlaylistEditForTests);
					StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());
					Assert.Equal(UiStrings.Get("Status_NothingToRedo"), form.StatusLabelForTests.Text);

					// Clear -> Undo -> Redo empties playlist and DB.
					StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
					Assert.Empty(form.GetPlaylistSnapshotForTests());
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(3, form.GetPlaylistSnapshotForTests().Count);
					StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());
					Assert.Empty(form.GetPlaylistSnapshotForTests());
					Assert.Empty(StaTestHelper.WaitPumping(db.GetAllFilesAsync()));
					Assert.Equal(UiStrings.Format("Status_RedidPlaylistClear", 3), form.StatusLabelForTests.Text);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_RedoClear_CancelsAndDrainsActiveFaceScanBeforeClearingDatabase()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_redo_facescan_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var dbPath = Path.Combine(tempDir, "playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					var items = MakeOrderedPlaylist(tempDir, 3, createFilesOnDisk: false);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(items));

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.Show();
					Application.DoEvents();

					form.SetPlaylistForTests(items);
					StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(items, clearFirst: true));
					StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
					StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
					Assert.Equal(3, form.GetPlaylistSnapshotForTests().Count);
					Assert.True(form.CanRedoPlaylistEditForTests);

					var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
					bool cancelled = false;
					form.BackgroundWorkForTests.Enqueue(
						BackgroundWorkKind.FaceScan,
						async (_, ct) =>
						{
							started.TrySetResult();
							while (!ct.IsCancellationRequested)
							{
								await Task.Delay(10).ConfigureAwait(false);
							}
							cancelled = true;
							// Simulate an in-flight face metadata save completing right before exit.
							await db.UpsertFileAsync(items[0]).ConfigureAwait(false);
						});

					StaTestHelper.WaitPumping(started.Task, TimeSpan.FromSeconds(5));
					StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync(), TimeSpan.FromSeconds(15));

					Assert.True(cancelled);
					Assert.False(form.BackgroundWorkForTests.IsBusy(BackgroundWorkKind.FaceScan));
					Assert.Empty(form.GetPlaylistSnapshotForTests());
					Assert.Empty(StaTestHelper.WaitPumping(db.GetAllFilesAsync()));
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}
	}
}
