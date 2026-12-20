using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class KeyboardColumnReorderTests
	{
		[Fact]
		public void PlaylistColumnLayout_MoveColumnByKey_CoversValidBoundariesHiddenUnknownAndExtended()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);

			Assert.False(layout.MoveColumnByKey("", 1, extended: false));
			Assert.False(layout.MoveColumnByKey("   ", 1, extended: false));
			Assert.False(layout.MoveColumnByKey("duration", 0, extended: false));
			Assert.False(layout.MoveColumnByKey("doesNotExist", 1, extended: false));
			Assert.False(layout.MoveColumnByKey("displayName", -1, extended: false));
			Assert.False(layout.MoveColumnByKey("probeError", 1, extended: false));

			// Move Duration right two places: displayName, resolution, hasAudio, duration
			Assert.True(layout.MoveColumnByKey("duration", 1, extended: false));
			Assert.True(layout.MoveColumnByKey("duration", 1, extended: false));
			Assert.Equal(
				new[] { "displayName", "resolution", "hasAudio", "duration" },
				layout.GetOrderedVisibleKeys(extended: false).Take(4));

			// Move back left one place
			Assert.True(layout.MoveColumnByKey("duration", -1, extended: false));
			Assert.Equal(
				new[] { "displayName", "resolution", "duration", "hasAudio" },
				layout.GetOrderedVisibleKeys(extended: false).Take(4));

			// Hidden column cannot be moved; moving across a hidden column skips it cleanly
			layout.HideColumn("duration");
			Assert.False(layout.MoveColumnByKey("duration", 1, extended: false));
			Assert.True(layout.MoveColumnByKey("resolution", 1, extended: false));
			Assert.Equal(
				new[] { "displayName", "hasAudio", "resolution" },
				layout.GetOrderedVisibleKeys(extended: false).Take(3));

			// Extended column set support
			layout.Reset(extended: true);
			Assert.True(layout.MoveColumnByKey("durationMs", -1, extended: true));
			var extKeys = layout.GetOrderedVisibleKeys(extended: true);
			var idxDurMs = extKeys.ToList().IndexOf("durationMs");
			Assert.True(idxDurMs >= 0);
			Assert.False(layout.MoveColumnByKey("fileMetadata", 1, extended: true));
		}

		[Fact]
		public void MainForm_ColumnsMenu_ExposesMoveLeftAndMoveRightSubmenus_AndReordersColumnsAndPersists()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_col_reorder_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					Assert.Equal(
						new[] { "displayName", "duration", "resolution", "hasAudio" },
						form.VisibleColumnKeysForTests.Take(4));

					form.PopulateColumnsMenuForTests();
					var topItems = form.ColumnsMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().ToList();
					Assert.True(topItems.Count >= 2);
					var moveLeft = topItems[0];
					var moveRight = topItems[1];
					Assert.Equal("Move Column Left", moveLeft.Text);
					Assert.Equal("Move Column Right", moveRight.Text);
					Assert.True(moveLeft.Enabled);
					Assert.True(moveRight.Enabled);

					var leftChildren = moveLeft.DropDownItems.OfType<ToolStripMenuItem>().ToList();
					var rightChildren = moveRight.DropDownItems.OfType<ToolStripMenuItem>().ToList();
					Assert.Equal(form.VisibleColumnKeysForTests.Count, leftChildren.Count);
					Assert.Equal(form.VisibleColumnKeysForTests.Count, rightChildren.Count);
					Assert.False(leftChildren[0].Enabled);
					Assert.True(leftChildren[1].Enabled);
					Assert.True(rightChildren[0].Enabled);
					Assert.False(rightChildren[^1].Enabled);

					// Click Move Column Right > Duration (index 1 -> 2)
					rightChildren.Single(i => i.Text == "Duration").PerformClick();
					Assert.Equal(
						new[] { "displayName", "resolution", "duration", "hasAudio" },
						form.VisibleColumnKeysForTests.Take(4));
					Assert.Equal("duration", form.ActiveReorderColumnKeyForTests);

					// Press Ctrl+Shift+Right to move Duration a second place (index 2 -> 3)
					Assert.True(form.SimulateProcessCmdKeyForTests(Keys.Control | Keys.Shift | Keys.Right));
					Assert.Equal(
						new[] { "displayName", "resolution", "hasAudio", "duration" },
						form.VisibleColumnKeysForTests.Take(4));

					var snapshot = form.BuildUserSettingsSnapshotForTests();
					Assert.Equal(
						new[] { "displayName", "resolution", "hasAudio", "duration" },
						snapshot.PlaylistColumnOrderKeys.Take(4));

					// Simulate restart into a fresh MainForm instance
					using var backend2 = new FakePlaybackBackend();
					using var form2 = new MainForm();
					form2.InitializeForTestsWithBackend(backend2);
					form2.ApplyUserSettingsForTests(snapshot);
					Assert.Equal(
						new[] { "displayName", "resolution", "hasAudio", "duration" },
						form2.VisibleColumnKeysForTests.Take(4));

					// Reset Columns to Default restores order and clears active reorder column key
					form.PopulateColumnsMenuForTests();
					var resetItem = form.ColumnsMenuForTests.DropDownItems
						.OfType<ToolStripMenuItem>()
						.Single(i => i.Text == "Reset Columns to Default");
					resetItem.PerformClick();
					Assert.Equal(
						new[] { "displayName", "duration", "resolution", "hasAudio" },
						form.VisibleColumnKeysForTests.Take(4));
					Assert.Null(form.ActiveReorderColumnKeyForTests);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_KeyboardColumnReorder_WorksFromButtonAndPlaylist_DefersInFilterBox_AndHandlesHeaderContextMenuAndThumbnails()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_col_reorder_edge_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					Application.DoEvents();

					// Works when a transport Button has focus (ProcessCmdKey intercepts before Button consumes arrows)
					var playButton = FindControls<Button>(form).FirstOrDefault(b => b.AccessibleName == "Play");
					Assert.NotNull(playButton);
					playButton!.Focus();
					Assert.True(form.SimulateProcessCmdKeyForTests(Keys.Control | Keys.Shift | Keys.Right));
					Assert.Equal(
						new[] { "duration", "displayName", "resolution", "hasAudio" },
						form.VisibleColumnKeysForTests.Take(4));

					// Works when PlaylistListView has focus
					var playlist = FindControls<PlaylistListView>(form).First();
					playlist.Focus();
					Assert.True(form.SimulateProcessCmdKeyForTests(Keys.Control | Keys.Shift | Keys.Right));
					Assert.Equal(
						new[] { "duration", "resolution", "displayName", "hasAudio" },
						form.VisibleColumnKeysForTests.Take(4));

					// Defers when filter TextBox has focus
					var filterBox = FindControls<TextBox>(form).FirstOrDefault();
					Assert.NotNull(filterBox);
					filterBox!.Focus();
					Assert.False(form.SimulateProcessCmdKeyForTests(Keys.Control | Keys.Shift | Keys.Left));
					Assert.Equal(
						new[] { "duration", "resolution", "displayName", "hasAudio" },
						form.VisibleColumnKeysForTests.Take(4));

					// Column header context menu includes Move Column Left / Right with proper Enabled states
					using var firstHeaderMenu = form.BuildColumnHeaderContextMenuForTests(0);
					Assert.NotNull(firstHeaderMenu);
					var firstLeft = firstHeaderMenu!.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Move Column Left");
					var firstRight = firstHeaderMenu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Move Column Right");
					Assert.False(firstLeft.Enabled);
					Assert.True(firstRight.Enabled);

					int lastIdx = form.VisibleColumnKeysForTests.Count - 1;
					using var lastHeaderMenu = form.BuildColumnHeaderContextMenuForTests(lastIdx);
					Assert.NotNull(lastHeaderMenu);
					var lastLeft = lastHeaderMenu!.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Move Column Left");
					var lastRight = lastHeaderMenu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Move Column Right");
					Assert.True(lastLeft.Enabled);
					Assert.False(lastRight.Enabled);

					// Switching to Thumbnails disables View > Columns reorder items and keeps order unchanged
					var snap = form.BuildUserSettingsSnapshotForTests();
					snap.PlaylistViewMode = PlaylistViewMode.Thumbnails;
					form.ApplyUserSettingsForTests(snap);
					form.PopulateColumnsMenuForTests();
					var colsItems = form.ColumnsMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().ToList();
					Assert.False(colsItems.Single(i => i.Text == "Move Column Left").Enabled);
					Assert.False(colsItems.Single(i => i.Text == "Move Column Right").Enabled);
					playlist.Focus();
					Assert.True(form.SimulateProcessCmdKeyForTests(Keys.Control | Keys.Shift | Keys.Left));
					Assert.Equal(
						new[] { "duration", "resolution", "displayName", "hasAudio" },
						form.VisibleColumnKeysForTests.Take(4));

					form.Close();
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		private static IEnumerable<T> FindControls<T>(Control root) where T : Control
		{
			foreach (Control child in root.Controls)
			{
				if (child is T match) yield return match;
				foreach (var nested in FindControls<T>(child)) yield return nested;
			}
		}
	}
}
