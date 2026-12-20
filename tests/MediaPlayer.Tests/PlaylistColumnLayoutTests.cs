using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaylistColumnLayoutTests
	{
		[Fact]
		public void Reset_DefaultOrderMatchesSpecCount()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);
			var visible = layout.GetVisibleSpecs(extended: false);
			Assert.Equal(PlaylistColumns.GetSpecs(false).Count, visible.Count);
		}

		[Fact]
		public void HideColumn_ExcludesFromVisibleSpecs()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);
			layout.HideColumn("comment");
			var visible = layout.GetVisibleSpecs(extended: false);
			Assert.DoesNotContain(visible, s => s.Key == "comment");
		}

		[Fact]
		public void MoveDisplayIndex_ReordersVisibleColumns()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);
			var before = layout.GetVisibleSpecs(extended: false).Select(s => s.Key).ToList();
			layout.MoveDisplayIndex(0, 2, extended: false);
			var after = layout.GetVisibleSpecs(extended: false).Select(s => s.Key).ToList();
			Assert.NotEqual(before[0], after[0]);
			Assert.Equal(before[0], after[2]);
		}

		[Fact]
		public void SanitizeAndLoadColumnWidths_RejectsInvalidAndUnknownEntries()
		{
			var input = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
			{
				["DISPLAYNAME"] = 340,
				["duration"] = PlaylistColumnLayout.MinColumnWidth,
				["comment"] = PlaylistColumnLayout.MaxColumnWidth,
				["artist"] = PlaylistColumnLayout.MinColumnWidth - 1,
				["album"] = PlaylistColumnLayout.MaxColumnWidth + 1,
				["unknownCol"] = 180
			};

			var layout = new PlaylistColumnLayout();
			layout.Load(extended: false, orderKeys: null, hiddenKeys: null, columnWidths: input);

			var specs = PlaylistColumns.GetSpecs(false);
			var displaySpec = specs.First(s => s.Key == "displayName");
			var artistSpec = specs.First(s => s.Key == "artist");
			var albumSpec = specs.First(s => s.Key == "album");

			Assert.Equal(340, layout.GetColumnWidth(displaySpec));
			Assert.Equal(artistSpec.Width, layout.GetColumnWidth(artistSpec));
			Assert.Equal(albumSpec.Width, layout.GetColumnWidth(albumSpec));

			var saved = layout.GetColumnWidthsForSave();
			Assert.Equal(3, saved.Count);
			Assert.Contains("displayName", saved.Keys, StringComparer.Ordinal);
			Assert.False(saved.ContainsKey("unknownCol"));
		}

		[Fact]
		public void SetColumnWidth_AndReset_BehaveAsExpected()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);

			Assert.True(layout.SetColumnWidth("displayName", 280));
			Assert.False(layout.SetColumnWidth("displayName", 280)); // unchanged
			Assert.False(layout.SetColumnWidth("displayName", 5)); // too narrow
			Assert.False(layout.SetColumnWidth("displayName", 5000)); // too wide
			Assert.False(layout.SetColumnWidth("notARealColumn", 200)); // unknown

			Assert.Equal(280, layout.GetColumnWidthsForSave()["displayName"]);

			layout.Reset(extended: true, preserveWidths: true);
			Assert.Equal(280, layout.GetColumnWidthsForSave()["displayName"]);

			layout.Reset(extended: false);
			Assert.Empty(layout.GetColumnWidthsForSave());
		}

		[Fact]
		public void MainForm_AppliesSavedOrderAndValidWidths_AndPersistsWidthChanges()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_col_widths_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					var settings = new UserSettings
					{
						SettingsVersion = "5",
						PlaylistColumnOrderKeys = new List<string> { "duration", "displayName" },
						PlaylistColumnWidths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
						{
							["duration"] = 140,
							["displayName"] = 330,
							["title"] = 10, // invalid (< 24) -> ignored
							["unknown"] = 250 // unknown -> ignored
						}
					};

					form.ApplyUserSettingsForTests(settings);

					var cols = form.PlaylistViewForTests.Columns;
					Assert.Equal("Duration", cols[0].Text);
					Assert.Equal("Display Name", cols[1].Text);
					Assert.Equal(form.LogicalToDeviceUnits(140), cols[0].Width);
					Assert.Equal(form.LogicalToDeviceUnits(330), cols[1].Width);

					var titleDefault = PlaylistColumns.GetSpecs(false).First(s => s.Key == "title").Width;
					var titleCol = cols.Cast<System.Windows.Forms.ColumnHeader>().First(c => c.Text == "Title");
					Assert.Equal(form.LogicalToDeviceUnits(titleDefault), titleCol.Width);

					// Simulate user resizing column 0 via ColumnWidthChanged, and resizing column 1 directly via header sync.
					cols[0].Width = form.LogicalToDeviceUnits(175);
					form.SimulateColumnWidthChangedForTests(0);
					cols[1].Width = form.LogicalToDeviceUnits(290);
					var snap = form.BuildUserSettingsSnapshotForTests();
					Assert.Equal("10", snap.SettingsVersion);
					Assert.Equal("duration", snap.PlaylistColumnOrderKeys[0]);
					Assert.Equal(175, snap.PlaylistColumnWidths["duration"]);
					Assert.Equal(290, snap.PlaylistColumnWidths["displayName"]);
					Assert.False(snap.PlaylistColumnWidths.ContainsKey("title"));
					Assert.False(snap.PlaylistColumnWidths.ContainsKey("unknown"));
				});
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
