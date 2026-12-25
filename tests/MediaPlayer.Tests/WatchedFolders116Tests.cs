using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>A watched folder keeps the playlist up to date, and never takes anything out of it.</summary>
	[Collection("DiskDatabase")]
	public sealed class WatchedFolders116Tests : IDisposable
	{
		private readonly string _root = Path.Combine(Path.GetTempPath(), $"mp_watched_{Guid.NewGuid():N}");
		private readonly string _watched;

		public WatchedFolders116Tests()
		{
			_watched = Path.Combine(_root, "watched");
			Directory.CreateDirectory(_watched);
		}

		public void Dispose()
		{
			try
			{
				Directory.Delete(_root, recursive: true);
			}
			catch (IOException)
			{
				// The temporary folder is cleaned up by Windows.
			}
		}

		[Fact]
		public void FolderMovedIn_AddsItsFiles_AndDeletedFolderWithDotInItsName_MarksThem()
		{
			var staging = Path.Combine(_root, "staging", "Season 1.5");
			Directory.CreateDirectory(Path.Combine(staging, "extras"));
			MakeVideo(Path.Combine(staging, "one.mp4"));
			MakeVideo(Path.Combine(staging, "extras", "two.mkv"));
			File.WriteAllText(Path.Combine(staging, "readme.txt"), "not a video");
			MakeVideo(Path.Combine(_watched, "first.mp4"));
			WithProgram(form =>
			{
				WaitUntil(() => Names(form).Count == 1, "the file that was there");
				WaitUntil(() => form.WatchedFolderServiceForTests.IsWatchingForTests(_watched), "watching");

				// Windows reports one event for the folder and none for its files.
				var movedIn = Path.Combine(_watched, "Season 1.5");
				Directory.Move(staging, movedIn);
				WaitUntil(() => Names(form).Count == 3, "the files of the folder that was moved in");
				Assert.Equal(new[] { "first.mp4", "one.mp4", "two.mkv" }, Names(form));
				WaitUntil(() => !form.IsAddingToPlaylistForTests, "the scan");

				Directory.Delete(movedIn, recursive: true);
				WaitUntil(() => Missing(form).Count == 2, "the marks of the deleted files");
				Assert.Equal(new[] { "one.mp4", "two.mkv" }, Missing(form));
				Assert.Equal(3, Names(form).Count);
				WaitUntil(() => RowTexts(form).Contains(UiStrings.Format("Playlist_MissingDisplayName", "one.mp4")), "the text of the marked row");

				Directory.CreateDirectory(movedIn);
				MakeVideo(Path.Combine(movedIn, "one.mp4"));
				WaitUntil(() => Missing(form).Count == 1, "the file that is back");
				WaitUntil(() => RowTexts(form).Contains("one.mp4"), "the text of the row without the mark");
			});
		}

		[Fact]
		public void ChangesWhileTheProgramWasClosed_AreFoundAtTheNextStart()
		{
			foreach (var name in new[] { "kept.mp4", "deleted.mp4", "removed.mp4" }) MakeVideo(Path.Combine(_watched, name));
			WithProgram(form =>
			{
				Compare(form);
				Assert.Equal(3, Names(form).Count);
				Select(form, "removed.mp4");
				StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
				Compare(form);
				Assert.Equal(new[] { "deleted.mp4", "kept.mp4" }, Names(form));
			});

			File.Delete(Path.Combine(_watched, "deleted.mp4"));
			MakeVideo(Path.Combine(_watched, "new.mp4"));
			WithProgram(form =>
			{
				Compare(form);
				Assert.Equal(new[] { "deleted.mp4", "kept.mp4", "new.mp4" }, Names(form));
				Assert.Equal(new[] { "deleted.mp4" }, Missing(form));
			});

			// A later file with the name of one that is gone is a new file, also when the user had removed the old one.
			File.Delete(Path.Combine(_watched, "removed.mp4"));
			WithProgram(form =>
			{
				Compare(form);
				MakeVideo(Path.Combine(_watched, "removed.mp4"));
				Compare(form);
				Assert.Contains("removed.mp4", Names(form));
			});
		}

		[Fact]
		public void ClearedPlaylist_StaysEmpty_AndTakesNewFilesOnly()
		{
			MakeVideo(Path.Combine(_watched, "old.mp4"));
			WithProgram(form =>
			{
				Compare(form);
				StaTestHelper.WaitPumping(form.ClearPlaylistForTestsAsync());
				Compare(form);
				Assert.Empty(Names(form));
			});
			WithProgram(form =>
			{
				Compare(form);
				Assert.Empty(Names(form));
				MakeVideo(Path.Combine(_watched, "new.mp4"));
				Compare(form);
				Assert.Equal(new[] { "new.mp4" }, Names(form));
			});
		}

		[Fact]
		public void FolderThatIsWatchedAgain_BringsItsFilesBack()
		{
			MakeVideo(Path.Combine(_watched, "one.mp4"));
			WithProgram(form =>
			{
				Compare(form);
				Select(form, "one.mp4");
				StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
				Compare(form);
				Assert.Empty(Names(form));

				form.SetWatchedFoldersForTests();
				form.SetWatchedFoldersForTests(_watched);
				Compare(form);
				Assert.Equal(new[] { "one.mp4" }, Names(form));
			});
		}

		[Fact]
		public void DriveThatGoesAwayWhileItsNewFileIsAdded_BringsTheFileLater()
		{
			var away = Path.Combine(_root, "away");
			WithProgram(form =>
			{
				Compare(form);
				MakeVideo(Path.Combine(_watched, "one.mp4"));
				Assert.True(form.PlaylistEditGateForTests.Wait(0));
				Task compare;
				try
				{
					// The folder is read before the comparison waits for its turn.
					compare = form.CompareWatchedFolderForTestsAsync(_watched);
					var end = Environment.TickCount64 + 700;
					while (Environment.TickCount64 < end) { Application.DoEvents(); Thread.Sleep(10); }
					Directory.Move(_watched, away);
				}
				finally
				{
					form.PlaylistEditGateForTests.Release();
				}
				StaTestHelper.WaitPumping(compare);
				Assert.Empty(Names(form));

				Directory.Move(away, _watched);
				Compare(form);
				Assert.Equal(new[] { "one.mp4" }, Names(form));
			});
		}

		[Fact]
		public void LostEvents_LeadToAnotherLookAtTheWholeFolder()
		{
			using var changed = new BlockingFolders();
			using var service = new WatchedFolderService(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));
			service.FoldersChanged += changed.Add;
			service.SetFolders(new[] { _watched });
			WaitUntil(() => service.IsWatchingForTests(_watched), "watching");
			changed.WaitForQuiet();

			service.LoseEventsForTests(_watched);
			Assert.True(changed.WaitForNext(5_000), "The folder was not reported after its events were lost.");
			WaitUntil(() => service.IsWatchingForTests(_watched), "watching again");
			changed.WaitForQuiet();
			MakeVideo(Path.Combine(_watched, "later.mp4"));
			Assert.True(changed.WaitForNext(5_000), "There are no events after the restart.");
		}

		[Fact]
		public void ManyFilesAtOnce_AreReportedAndAllFound()
		{
			using var changed = new BlockingFolders();
			using var service = new WatchedFolderService(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400), TimeSpan.FromMinutes(5));
			service.FoldersChanged += changed.Add;
			service.SetFolders(new[] { _watched });
			WaitUntil(() => service.IsWatchingForTests(_watched), "watching");
			changed.WaitForQuiet();

			var name = new string('n', 90);
			var before = DateTime.UtcNow;
			Parallel.For(0, 3_000, i => File.Create(Path.Combine(_watched, $"{name}{i}.mp4")).Dispose());
			WaitUntil(() => WatchedFolderContents.Read(_watched, default).Files.Count == 3_000, "all files");
			Assert.True(changed.WaitForNext(5_000), "Nothing was reported.");
			// Changes that go on must not put off the report without end.
			Assert.True(DateTime.UtcNow - before < TimeSpan.FromSeconds(30));
		}

		[Fact]
		public void UnpluggedDrive_LosesNoEntryBookmarkOrPosition()
		{
			// A drive letter that stands for a folder disappears like the letter of a drive that is unplugged.
			var letter = "PQRSTUVWXY".First(c => !Directory.Exists($"{c}:\\"));
			var drive = $"{letter}:\\";
			var onDrive = Path.Combine(drive, "films");
			Directory.CreateDirectory(Path.Combine(_watched, "films"));
			MakeVideo(Path.Combine(_watched, "films", "a.mp4"));
			MakeVideo(Path.Combine(_watched, "films", "b.mp4"));
			var a = Path.Combine(onDrive, "a.mp4");
			Subst($"{letter}:", _watched);
			try
			{
				WithProgram(form =>
				{
					var db = form.PlaylistDatabaseForTests!;
					WaitUntil(() => Names(form).Count == 2 && !form.IsAddingToPlaylistForTests, "the files on the drive");
					StaTestHelper.WaitPumping(db.AddBookmarkAsync(a, "Mark", 1_234));
					StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(a, 60_000, 600_000));

					for (int round = 0; round < 2; round++)
					{
						Subst($"{letter}:", "/D");
						for (int look = 0; look < 5; look++)
						{
							form.WatchedFolderServiceForTests.PollForTests();
							Compare(form, onDrive);
						}
						Assert.Equal(new[] { "a.mp4", "b.mp4" }, Missing(form));
						Assert.Equal(2, StaTestHelper.WaitPumping(db.GetAllFilesAsync()).Count);

						Subst($"{letter}:", _watched);
						form.WatchedFolderServiceForTests.PollForTests();
						WaitUntil(() => Missing(form).Count == 0, "the drive that is back");
						Assert.Equal(new[] { "a.mp4", "b.mp4" }, Names(form));
					}
					Assert.Single(StaTestHelper.WaitPumping(db.GetBookmarksAsync(a)));
					Assert.Equal(60_000, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(a)));
					Subst($"{letter}:", "/D");
				}, new[] { onDrive });

				// The program starts while the drive is away.
				WithProgram(form =>
				{
					Compare(form, onDrive);
					Assert.Equal(new[] { "a.mp4", "b.mp4" }, Missing(form));
					Assert.Equal(new[] { onDrive }, form.WatchedFoldersForTests);
					Subst($"{letter}:", _watched);
					form.WatchedFolderServiceForTests.PollForTests();
					WaitUntil(() => Missing(form).Count == 0 && !form.IsAddingToPlaylistForTests, "the drive that is back");
					Assert.Equal(2, Names(form).Count);
					var db = form.PlaylistDatabaseForTests!;
					Assert.Single(StaTestHelper.WaitPumping(db.GetBookmarksAsync(a)));
					Assert.Equal(60_000, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(a)));
				}, new[] { onDrive });
			}
			finally
			{
				Subst($"{letter}:", "/D");
			}
		}

		[Fact]
		public void Next_GoesPastMoreMissingFilesThanItWouldTry()
		{
			var gone = Enumerable.Range(10, Constants.MaxPlaybackRetries + 5).Select(i => Path.Combine(_watched, $"m{i}.mp4")).ToList();
			foreach (var path in gone.Append(Path.Combine(_watched, "a.mp4")).Append(Path.Combine(_watched, "z.mp4"))) MakeVideo(path);
			WithProgram(form =>
			{
				Compare(form);
				gone.ForEach(File.Delete);
				Compare(form);
				Assert.Equal(gone.Count, Missing(form).Count);
				var names = form.GetPlaylistSnapshotForTests().Select(f => f.Filename).ToList();
				StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(names.IndexOf("a.mp4"), allowResume: false));
				StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
				Assert.Equal(names.IndexOf("z.mp4"), form.CurrentIndexForTests);
				StaTestHelper.WaitPumping(form.PlayPreviousForTestsAsync());
				Assert.Equal(names.IndexOf("a.mp4"), form.CurrentIndexForTests);
			});
		}

		[Fact]
		public void FileThatIsStillBeingWritten_IsAddedWhenItIsComplete()
		{
			WithProgram(form =>
			{
				var path = Path.Combine(_watched, "copying.mp4");
				using (var writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
				{
					writer.Write(new byte[1_000]);
					writer.Flush();
					Compare(form);
					Assert.Empty(Names(form));
				}
				Compare(form);
				Assert.Equal(new[] { "copying.mp4" }, Names(form));
			});
		}

		[Fact]
		public void FolderThatIsAddedToThePlaylist_IsWatchedOnlyWhenTheUserWantsThat()
		{
			MakeVideo(Path.Combine(_watched, "one.mp4"));
			var other = Path.Combine(_root, "other");
			Directory.CreateDirectory(other);
			MakeVideo(Path.Combine(other, "two.mp4"));
			WithProgram(form =>
			{
				StaTestHelper.WaitPumping(form.ScanDirectoryForTestsAsync(_watched));
				WaitUntil(() => Names(form).Count == 1 && !form.IsAddingToPlaylistForTests, "the first folder");
				Assert.Empty(form.WatchedFoldersForTests);

				form.SetWatchAddedFoldersForTests(true);
				StaTestHelper.WaitPumping(form.ScanDirectoryForTestsAsync(other));
				WaitUntil(() => Names(form).Count == 2 && form.WatchedFoldersForTests.Count == 1, "the second folder");
				Assert.Equal(new[] { other }, form.WatchedFoldersForTests);
			}, Array.Empty<string>());
		}

		[Fact]
		public void Eject_ClosesTheFolderUntilTheDriveStaysOrIsGone()
		{
			using var service = new WatchedFolderService(TimeSpan.FromMilliseconds(50), null, TimeSpan.FromMilliseconds(100));
			service.SetFolders(new[] { _watched });
			WaitUntil(() => service.IsWatchingForTests(_watched), "watching");

			service.EjectForTests(_watched, DriveEjectStep.Asked);
			Assert.False(service.IsWatchingForTests(_watched));
			Thread.Sleep(500);
			Assert.False(service.IsWatchingForTests(_watched), "The folder was opened again while its drive is ejected.");

			service.EjectForTests(_watched, DriveEjectStep.Refused);
			WaitUntil(() => service.IsWatchingForTests(_watched), "watching again");
			using var notice = DriveEjectNotice.Create(_watched, _ => { });
			Assert.NotNull(notice);
		}

		[Fact]
		public void Settings_KeepAFolderWhoseDriveIsAway_AndRefuseSystemFolders()
		{
			var away = $"{"PQRSTUVWXY".First(c => !Directory.Exists($"{c}:\\"))}:\\films";
			var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
			var saved = Path.Combine(_root, "settings.json");
			StaTestHelper.Run(() =>
			{
				StaTestHelper.WaitPumping(new UserSettings
				{
					WatchAddedFolders = true,
					WatchedFolders = new List<string> { away, _watched + "\\", _watched.ToUpperInvariant(), windows, @"\\server\share", "relative" }
				}.SaveToPathAsync(saved));
				var loaded = UserSettings.LoadFromPath(saved);
				Assert.True(loaded.WatchAddedFolders);
				Assert.Equal(new[] { away, _watched }, loaded.WatchedFolders);
				Assert.False(new UserSettings().WatchAddedFolders);

				using var dialog = new WatchedFoldersForm(loaded.WatchedFolders, watchAddedFolders: true, ThemeManager.GetThemeColors(UITheme.ModernDark));
				Assert.Equal(2, dialog.Folders.Count);
				Assert.True(dialog.WatchAddedFolders);
				Assert.False(dialog.TryAddFolderForTests(windows));
				Assert.Equal(UiStrings.Get("WatchedFolders_UnsafeDir"), dialog.StatusLabelForTests.Text);
				Assert.True(dialog.TryAddFolderForTests(_root));
				Assert.True(dialog.RemoveSelectedForTests());
				Assert.Equal(2, dialog.Folders.Count);
				Assert.All(
					new Control[] { dialog, dialog.FoldersListForTests, dialog.WatchAddedForTests, dialog.AddButtonForTests, dialog.RemoveButtonForTests, dialog.OkButtonForTests },
					control => Assert.False(string.IsNullOrWhiteSpace(control.AccessibleName)));
			});
		}

		private static void MakeVideo(string path) => File.WriteAllBytes(path, new byte[] { 0, 0, 0, 1 });

		private static void Subst(string letter, string target)
		{
			using var process = Process.Start(new ProcessStartInfo("subst.exe") { ArgumentList = { letter, target }, CreateNoWindow = true, UseShellExecute = false })!;
			process.WaitForExit();
		}

		/// <summary>Runs the program once, with the settings and the saved playlist of the run before.</summary>
		private void WithProgram(Action<MainForm> check, string[]? folders = null)
		{
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_root, "data"));
			Directory.CreateDirectory(AppPaths.DataDirectory);
			StaTestHelper.Run(() =>
			{
				using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
				using var scanner = new MediaScanner();
				using var backend = new FakePlaybackBackend();
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				form.SetScannerForTests(scanner);
				form.Show();
				form.SetWatchedFoldersForTests(folders ?? new[] { _watched });
				StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
				form.StartWatchingFoldersForTests();
				check(form);
				WaitUntil(() => !form.IsAddingToPlaylistForTests, "the end of the scan");
			});
		}

		/// <summary>Compares until nothing is left to do: files are remembered by the comparison after the one that adds them.</summary>
		private void Compare(MainForm form, string? folder = null)
		{
			for (int i = 0; i < 2; i++)
			{
				WaitUntil(() => !form.IsAddingToPlaylistForTests, "the end of the scan");
				StaTestHelper.WaitPumping(form.CompareWatchedFolderForTestsAsync(folder ?? _watched));
			}
			WaitUntil(() => !form.IsAddingToPlaylistForTests, "the end of the scan");
		}

		private static List<string> Names(MainForm form) =>
			form.GetPlaylistSnapshotForTests().Select(f => f.Filename).OrderBy(n => n, StringComparer.Ordinal).ToList();

		private static List<string> Missing(MainForm form) =>
			form.GetPlaylistSnapshotForTests().Where(f => f.IsMissing).Select(f => f.Filename).OrderBy(n => n, StringComparer.Ordinal).ToList();

		private static List<string> RowTexts(MainForm form)
		{
			var view = form.PlaylistViewForTests;
			return Enumerable.Range(0, view.Items.Count).Select(i => view.Items[i].Text).ToList();
		}

		private static void Select(MainForm form, string name)
		{
			var view = form.PlaylistViewForTests;
			view.SelectedIndices.Clear();
			view.SelectedIndices.Add(RowTexts(form).IndexOf(name));
			Application.DoEvents();
		}

		private static void WaitUntil(Func<bool> condition, string what)
		{
			var deadline = Environment.TickCount64 + 15_000;
			while (!condition())
			{
				Assert.True(Environment.TickCount64 < deadline, $"Not in time: {what}.");
				Application.DoEvents();
				Thread.Sleep(20);
			}
		}

		private sealed class BlockingFolders : IDisposable
		{
			private readonly SemaphoreSlim _reports = new(0);

			public void Add(IReadOnlyList<string> folders) => _reports.Release();

			public bool WaitForNext(int milliseconds) => _reports.Wait(milliseconds);

			public void WaitForQuiet()
			{
				while (_reports.Wait(700))
				{
				}
			}

			public void Dispose() => _reports.Dispose();
		}
	}
}
