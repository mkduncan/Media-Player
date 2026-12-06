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
	public sealed class RobustnessAndAccessibilityTests
	{
		[Fact]
		public async Task PlaylistDatabase_CorruptFile_RecoversAutomatically()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"CorruptPlaylistDb_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			var dbPath = Path.Combine(dir, "playlist.db");
			try
			{
				await File.WriteAllTextAsync(dbPath, "not a valid sqlite database header!!!");

				using var db = new PlaylistDatabase(dbPath);
				var clip = new VideoFileInfo
				{
					FilePath = @"C:\Videos\recovered.mp4",
					Filename = "recovered.mp4",
					Directory = @"C:\Videos",
					DurationMs = 5000
				};
				Assert.True(await db.UpsertFileAsync(clip));
				var loaded = await db.GetFileAsync(clip.FilePath);
				Assert.NotNull(loaded);
				Assert.Equal(5000, loaded.DurationMs);
				Assert.Contains(Directory.GetFiles(dir), f => Path.GetFileName(f).StartsWith("playlist.db.corrupt.", StringComparison.OrdinalIgnoreCase));
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void DatabaseViewerForm_AllInteractiveControlsHaveAccessibleNames()
		{
			var isolatedProfile = Path.Combine(Path.GetTempPath(), $"DbViewerA11y_{Guid.NewGuid():N}");
			Directory.CreateDirectory(isolatedProfile);
			try
			{
				using var _ = AppPaths.OverrideDataDirectoryForTests(isolatedProfile);
				StaTestHelper.Run(() =>
				{
					using var form = new DatabaseViewerForm(ThemeManager.GetThemeColors(UITheme.ModernDark));
					var interactive = EnumerateControls(form)
						.Where(c => c is Button or TextBox or ComboBox or DataGridView)
						.ToList();

					Assert.NotEmpty(interactive);
					Assert.All(interactive, ctrl =>
						Assert.False(string.IsNullOrWhiteSpace(ctrl.AccessibleName),
							$"Control {ctrl.GetType().Name} ('{ctrl.Text}') is missing AccessibleName."));
				});
			}
			finally
			{
				PersistentDiskDatabase.CloseAllForCacheDirectory(Path.Combine(isolatedProfile, "DiskCache"));
				try { Directory.Delete(isolatedProfile, recursive: true); } catch { }
			}
		}

		[Fact]
		public void KeyboardShortcuts_ListsAllDocumentedShortcutsWithoutDuplicates()
		{
			var shortcuts = MainForm.KeyboardShortcuts;
			Assert.Equal(19, shortcuts.Count);
			Assert.All(shortcuts, s =>
			{
				Assert.False(string.IsNullOrWhiteSpace(s.Group));
				Assert.False(string.IsNullOrWhiteSpace(s.Keys));
				Assert.False(string.IsNullOrWhiteSpace(s.Action));
			});
			Assert.Contains(shortcuts, s => s.Keys == "Ctrl+F");
			Assert.Contains(shortcuts, s => s.Keys.Contains("F11", StringComparison.Ordinal));
			Assert.Contains(shortcuts, s => s.Keys == "Esc");
			Assert.Contains(shortcuts, s => s.Keys == "F1");
		}

		[Fact]
		public void CorruptPlaylists_ThrowCleanExpectedExceptionsWithoutCrash()
		{
			var dir = Path.Combine(Path.GetTempPath(), $"CorruptPlaylists_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			try
			{
				var badJson = Path.Combine(dir, "broken.json");
				File.WriteAllText(badJson, "{ not valid json");
				Assert.ThrowsAny<Newtonsoft.Json.JsonException>(() => PlaylistFiles.Load(badJson));

				var badXml = Path.Combine(dir, "broken.xspf");
				File.WriteAllText(badXml, "<playlist><broken");
				Assert.Throws<System.Xml.XmlException>(() => PlaylistFiles.Load(badXml));

				var garbageM3u = Path.Combine(dir, "garbage.m3u");
				File.WriteAllBytes(garbageM3u, new byte[] { 0x00, 0x01, 0xFF, 0xFE, 0x00 });
				var entries = PlaylistFiles.Load(garbageM3u);
				Assert.Empty(entries);
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void AppPaths_ResolveDataDirectory_HonorsOverrideAndFallsBack()
		{
			var localAppData = Path.Combine(Path.GetTempPath(), "FakeLocalAppData");
			var customDir = Path.Combine(Path.GetTempPath(), "CustomMediaPlayerData");

			Assert.Equal(Path.Combine(localAppData, AppPaths.DataFolderName), AppPaths.ResolveDataDirectory(null, localAppData));
			Assert.Equal(Path.Combine(localAppData, AppPaths.DataFolderName), AppPaths.ResolveDataDirectory("   ", localAppData));
			Assert.Equal(Path.GetFullPath(customDir), AppPaths.ResolveDataDirectory($" {customDir} ", localAppData));
		}

		[Fact]
		public async Task AppPaths_OverrideDataDirectoryForTests_IsolatesExecutionContextAndRestores()
		{
			var defaultDir = AppPaths.DataDirectory;
			var customDir = Path.Combine(Path.GetTempPath(), $"MediaPlayerOverride_{Guid.NewGuid():N}");

			using (AppPaths.OverrideDataDirectoryForTests(customDir))
			{
				Assert.Equal(Path.GetFullPath(customDir), AppPaths.DataDirectory);
				Assert.StartsWith(Path.GetFullPath(customDir), AppPaths.PlaylistDatabasePath, StringComparison.OrdinalIgnoreCase);
				Assert.StartsWith(Path.GetFullPath(customDir), AppPaths.DiskCacheDirectory, StringComparison.OrdinalIgnoreCase);
				var fromWorker = await Task.Run(() => AppPaths.SettingsFilePath);
				Assert.StartsWith(Path.GetFullPath(customDir), fromWorker, StringComparison.OrdinalIgnoreCase);
			}

			Assert.Equal(defaultDir, AppPaths.DataDirectory);
		}

		[Fact]
		public void Program_BuildSingleInstanceName_ScopesToCustomDataDirectory()
		{
			Assert.Equal("MediaPlayer_SID1", Program.BuildSingleInstanceName("SID1", null));
			Assert.Equal("MediaPlayer_SID1", Program.BuildSingleInstanceName("SID1", "   "));

			var dirA = Path.Combine(Path.GetTempPath(), "ProfileA");
			var dirATrailing = dirA + Path.DirectorySeparatorChar;
			var dirB = Path.Combine(Path.GetTempPath(), "ProfileB");

			var nameA = Program.BuildSingleInstanceName("SID1", dirA);
			var nameATrailing = Program.BuildSingleInstanceName("SID1", dirATrailing.ToLowerInvariant());
			var nameB = Program.BuildSingleInstanceName("SID1", dirB);

			Assert.StartsWith("MediaPlayer_SID1_", nameA, StringComparison.Ordinal);
			Assert.Equal(nameA, nameATrailing);
			Assert.NotEqual(nameA, nameB);
			Assert.NotEqual("MediaPlayer_SID1", nameA);
		}

		private static IEnumerable<Control> EnumerateControls(Control root)
		{
			foreach (Control child in root.Controls)
			{
				yield return child;
				foreach (var nested in EnumerateControls(child))
				{
					yield return nested;
				}
			}
		}
	}
}
