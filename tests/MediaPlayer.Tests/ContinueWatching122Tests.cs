using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Tests
{
	/// <summary>One key goes on with the video that was played last, at its place, or with the next one after one that was seen.</summary>
	[Collection("DiskDatabase")]
	public sealed class ContinueWatching122Tests(ITestOutputHelper output) : PausedVideoTests
	{
		private const int FilmMs = 60_000;

		private static string At(string name) => $@"C:\videos\{name}.mp4";

		/// <summary>
		/// The list is a, b, c, d. Each entry is a name, what is known of it (n: played for a moment, h: half seen, s: seen),
		/// and the day it was played.
		/// </summary>
		[Theory]
		[InlineData("", "", "", null, null, null)]
		[InlineData("a:h:1 b:h:2", "", "", "b", null, null)]
		[InlineData("b:h:2 a:h:1", "", "", "b", null, null)]
		[InlineData("b:n:2 a:h:1", "", "", "b", null, null)]
		// A video that was seen is followed by the next one, whatever is known about that.
		[InlineData("b:s:2 a:h:1", "", "", "c", null, null)]
		[InlineData("b:s:3 c:s:2 a:h:1", "", "", "c", null, null)]
		[InlineData("b:s:2", "c", "", "d", null, null)]
		[InlineData("d:s:2 a:h:1", "", "", null, null, "d")]
		// A file that is gone: the one that was played before it.
		[InlineData("b:h:2 a:h:1", "b", "", "a", "b", null)]
		[InlineData("b:h:3 c:h:2 a:h:1", "b c", "", "a", "b", null)]
		[InlineData("b:h:2", "b", "", null, "b", null)]
		[InlineData("b:h:2 c:s:1", "b", "", "d", "b", null)]
		[InlineData("b:h:2 a:s:1", "b", "", null, "b", null)]
		[InlineData("c:h:3 a:s:2 b:h:1", "c", "", "b", "c", null)]
		[InlineData("b:h:2 d:s:1", "b", "", null, "b", null)]
		// Taken out of the list by the user, so it is not meant.
		[InlineData("x:h:3 a:h:1", "", "", "a", null, null)]
		// Not shown, because its drive is not there.
		[InlineData("x:h:3 a:h:1", "", "x>b", "a", "x", null)]
		[InlineData("x:s:3 a:h:1", "", "x>b", "c", null, null)]
		[InlineData("x:h:3 b:s:2 a:h:1", "", "x>b", "a", "x", null)]
		[InlineData("x:s:3", "", "x>", "a", null, null)]
		public void TheVideoToGoOnWith(string played, string missing, string notShown, string? expected, string? gone, string? lastSeen)
		{
			var list = new[] { "a", "b", "c", "d" }.Select(name => new VideoFileInfo { FilePath = At(name) }).ToList();
			var entries = played.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(text => text.Split(':')).ToDictionary(
				part => At(part[0]),
				part => new WatchEntry(part[1] == "h" ? 30_000 : 0, 100_000, part[1] == "s", new DateTime(2027, 1, int.Parse(part[2]), 20, 0, 0, DateTimeKind.Utc)),
				StringComparer.OrdinalIgnoreCase);
			// A video that was marked, but never played, does not count.
			entries[At("c")] = entries.TryGetValue(At("c"), out var known) ? known : new WatchEntry(0, 0, true, null);
			var hidden = notShown.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(text => text.Split('>')).ToDictionary(
				part => At(part[0]), part => part[1].Length > 0 ? At(part[1]) : string.Empty, StringComparer.OrdinalIgnoreCase);
			var notThere = missing.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(At).ToHashSet();

			var found = ContinueWatching.Find(list, entries, hidden, path => !notThere.Contains(path));

			Assert.Equal((Full(expected), Full(gone), Full(lastSeen)), (found.FilePath, found.GoneFilePath, found.LastSeenFilePath));

			static string? Full(string? name) => name == null ? null : At(name);
		}

		/// <summary>The program with a made-up player, a playlist of three files, and the keys of its menu.</summary>
		private void WithFakePlayer(Action<MainForm, FakePlaybackBackend, PlaylistDatabase> check) => StaTestHelper.Run(() =>
		{
			using var data = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
			StaTestHelper.WaitPumping(db.UpsertFilesAsync(Files()));
			using var backend = new FakePlaybackBackend { Length = FilmMs };
			using var form = new MainForm();
			form.InitializeForTestsWithBackend(backend);
			form.Show();
			StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
			check(form, backend, db);
		});

		private string FileAt(int number) => Path.Combine(_dir, "videos", $"{number}.mp4");

		private List<VideoFileInfo> Files()
		{
			Directory.CreateDirectory(Path.Combine(_dir, "videos"));
			return Enumerable.Range(1, 3).Select(number =>
			{
				if (!File.Exists(FileAt(number))) File.WriteAllText(FileAt(number), "a video");
				return new VideoFileInfo { FilePath = FileAt(number), Filename = $"{number}.mp4", Directory = Path.GetDirectoryName(FileAt(number))!, DurationMs = FilmMs };
			}).ToList();
		}

		private static void Save(MainForm form, PlaylistDatabase db, string path, long positionMs, bool isSeen = false)
		{
			StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(path, positionMs, FilmMs, reachedEnd: isSeen));
			StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
		}

		private static void PressKey(MainForm form)
		{
			const int keyDown = 0x100;
			Assert.True(form.SimulateProcessCmdKeyForTests(Keys.Control | Keys.R, Message.Create(form.Handle, keyDown, (IntPtr)Keys.R, IntPtr.Zero)));
		}

		[Fact]
		public void TheKey_GoesOnAtThePlace_AlsoWhenVideosUsuallyBeginAtTheirStart() => WithFakePlayer((form, backend, db) =>
		{
			form.ApplyUserSettingsForTests(new UserSettings { ResumePlayback = false });
			Save(form, db, FileAt(2), 30_000);
			PressKey(form);
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Resuming 2.mp4 at 00:30", 5_000), form.StatusLabelForTests.Text);
			Assert.Equal(new[] { FileAt(2) }, backend.PlayedFiles);

			// It plays already, so there is nothing to do. While paused, it goes on.
			backend.IsPlaying = true;
			PressKey(form);
			Pump(200);
			Assert.Equal((0, true), (backend.PauseCalls, backend.IsPlaying));
			StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
			Assert.False(backend.IsPlaying);
			PressKey(form);
			Assert.True(WaitUntil(() => backend.IsPlaying, 5_000));
			Assert.Single(backend.PlayedFiles);
		});

		[Fact]
		public void AfterAVideoThatWasSeen_TheNextOneBegins_AndAfterTheLastOneTheProgramSaysSo() => WithFakePlayer((form, backend, db) =>
		{
			PressKey(form);
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == UiStrings.Get("Status_ContinueNothing"), 5_000), form.StatusLabelForTests.Text);
			Assert.Empty(backend.PlayedFiles);

			Save(form, db, FileAt(1), 0, isSeen: true);
			PressKey(form);
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Playing: 2.mp4", 5_000), form.StatusLabelForTests.Text);
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());

			Save(form, db, FileAt(3), 0, isSeen: true);
			PressKey(form);
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "3.mp4 was the last video of the list, and you have seen it to its end", 5_000), form.StatusLabelForTests.Text);
			Assert.Equal(new[] { FileAt(2) }, backend.PlayedFiles);
		});

		/// <summary>The saved rows are in another order than the list, and the drive of the seen one is not there.</summary>
		[Theory]
		[InlineData(PlaylistSortStack.OwnOrderKey, SortOrder.Ascending, 3, 1)]
		[InlineData("displayName", SortOrder.Descending, 3, 1)]
		[InlineData("lastPlayed", SortOrder.Descending, 1, 3)]
		public void AfterASeenVideoThatIsNotThere_TheNextOneOfTheSortedListBegins(string key, SortOrder order, params int[] shown) => WithFakePlayer((form, backend, db) =>
		{
			StaTestHelper.WaitPumping(db.SaveOwnOrderAsync(Enumerable.Range(1, 3).Select(number => new PlaylistDatabase.OwnOrderRow(FileAt(number), 3 - number)).ToList(), Array.Empty<string>()));
			StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
			form.SortPlaylistByKeyForTests(key, order);
			File.Delete(FileAt(2));
			Save(form, db, FileAt(2), 0, isSeen: true);
			Assert.Equal(shown.Select(FileAt), form.GetPlaylistSnapshotForTests().Select(file => file.FilePath));
			PressKey(form);
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Playing: 1.mp4", 5_000), form.StatusLabelForTests.Text);
			Assert.Equal(new[] { FileAt(1) }, backend.PlayedFiles);
		});

		[Theory]
		[InlineData(true)]
		[InlineData(false)]
		public void AFileThatIsGone_IsSaid_AndTheOneBeforeItOffered(bool isAccepted) => WithFakePlayer((form, backend, db) =>
		{
			Save(form, db, FileAt(1), 20_000);
			Save(form, db, FileAt(2), 30_000);
			File.Delete(FileAt(2));
			TaskDialogPage? asked = null;
			form.ContinueWatchingAnswerForTests = page =>
			{
				asked = page;
				return isAccepted;
			};
			PressKey(form);
			Assert.True(WaitUntil(() => asked != null, 5_000));
			Assert.Equal("2.mp4 is not there", asked!.Heading);
			Assert.Contains("1.mp4", asked.Text, StringComparison.Ordinal);
			Assert.Equal(isAccepted, WaitUntil(() => backend.PlayedFiles.Count > 0, isAccepted ? 5_000 : 300));
			if (!isAccepted) return;
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == "Resuming 1.mp4 at 00:20", 5_000), form.StatusLabelForTests.Text);
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());

			File.Delete(FileAt(1));
			PressKey(form);
			Assert.True(WaitUntil(() => form.StatusLabelForTests.Text!.Contains("there is no other video to go on with", StringComparison.Ordinal), 5_000), form.StatusLabelForTests.Text);
			Assert.Single(backend.PlayedFiles);
		});

		/// <summary>The same with the real player, and a start of the program in between.</summary>
		[Theory]
		[Trait("Category", "Ffmpeg")]
		[Trait("Category", "Pictures")]
		[InlineData("as it was")]
		[InlineData("relinked")]
		[InlineData("gone")]
		[InlineData("seen")]
		[InlineData("nothing played")]
		public void AfterARestart_TheKeyOpensTheRightVideoAtItsPlace(string what)
		{
			MakeVideos();
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			if (what != "nothing played")
			{
				InProgram(form =>
				{
					PlayFrom(form, 0, 10_000);
					PlayFrom(form, 1, what == "seen" ? FilmMs - 1_500 : 25_000);
					if (what == "seen") Assert.True(WaitUntil(() => form.CurrentIndexForTests == 2 && Plays(form), 20_000));
					if (what == "seen") StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
				});
			}
			if (what == "gone") File.Delete(FileAt(2));

			InProgram(form =>
			{
				if (what == "relinked")
				{
					var to = Path.Combine(_dir, "moved");
					Directory.Move(Path.Combine(_dir, "videos"), to);
					StaTestHelper.WaitPumping(form.RelinkMovedFolderAsync(Path.Combine(_dir, "videos"), to));
				}
				string? asked = null;
				form.ContinueWatchingAnswerForTests = page =>
				{
					asked = page.Heading;
					return true;
				};
				var backend = (LibVlcPlaybackBackend)form.PlaybackBackendForTests!;
				var times = new List<long>();
				backend.TimeChanged += (_, timeMs) =>
				{
					lock (times) times.Add(timeMs);
				};
				ScreenInput.BringToFront(form);
				Assert.True(WaitUntil(() => ScreenInput.IsForeground(form), 5_000), "The window did not come to the front.");

				PressKey(form);
				if (what == "nothing played")
				{
					Assert.True(WaitUntil(() => form.StatusLabelForTests.Text == UiStrings.Get("Status_ContinueNothing"), 5_000), form.StatusLabelForTests.Text);
					Assert.False(backend.HasMedia);
					return;
				}
				int firstFrame = 0;
				Assert.True(WaitUntil(() =>
				{
					if (firstFrame == 0) firstFrame = FrameOnScreen(form);
					lock (times) return firstFrame != 0 && times.Count > 0;
				}, 20_000), $"{form.StatusLabelForTests.Text} frame={firstFrame}");
				long firstTimeMs;
				lock (times) firstTimeMs = times[0];
				long firstFrameMs = firstFrame * 1000L / 30;
				// Both can only be late: VLC tells its time four times a second, and on a busy computer the picture is seen later.
				long firstMs = Math.Min(firstTimeMs, firstFrameMs);
				var opened = form.GetPlaylistSnapshotForTests()[form.CurrentIndexForTests].FilePath;
				Assert.Equal(what switch
				{
					"relinked" => Path.Combine(_dir, "moved", "2.mp4"),
					"gone" => FileAt(1),
					"seen" => FileAt(3),
					_ => FileAt(2)
				}, opened);
				Assert.Equal(what == "gone" ? "2.mp4 is not there" : null, asked);
				long placeMs = what == "seen" ? 0 : _leftAt[opened == FileAt(1) ? 0 : 1];
				output.WriteLine($"CONTINUE_WATCHING case={what} left_at={placeMs} first_frame={firstFrameMs} first_time={firstTimeMs} off_by={firstMs - placeMs}");
				Assert.InRange(firstMs - placeMs, -200, 200);
			});
		}

		/// <summary>The number of the frame that is on the screen. 0 while there is none.</summary>
		private static int FrameOnScreen(MainForm form)
		{
			var area = form.VideoViewForTests.RectangleToScreen(form.VideoViewForTests.ClientRectangle);
			int width = Math.Min(area.Width, area.Height * 16 / 9);
			using var row = new Bitmap(width, 1);
			using (var g = Graphics.FromImage(row)) g.CopyFromScreen(area.X + (area.Width - width) / 2, area.Y + area.Height / 2, 0, 0, row.Size);
			var levels = Enumerable.Range(0, 10).Select(bit => (int)row.GetPixel((int)((bit * 16 + 8) / 160.0 * width), 0).G).ToList();
			if (levels.Max() - levels.Min() < 100) return 0;
			return Enumerable.Range(0, 10).Sum(bit => levels[bit] > (levels.Max() + levels.Min()) / 2 ? 1 << bit : 0);
		}

		private readonly long[] _leftAt = new long[3];

		private void PlayFrom(MainForm form, int index, long fromMs)
		{
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(index, allowResume: false));
			Assert.True(WaitUntil(() => Plays(form), 15_000));
			StaTestHelper.WaitPumping(form.GoToTimeMsForTestsAsync(fromMs, null, form.ActiveMediaGenerationForTests));
			Assert.True(WaitUntil(() => form.ReportedPlaybackTimeMsForTests > fromMs + 500, 10_000));
			if (form.PlaybackBackendForTests!.Length - fromMs < 5_000) return;
			StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
			Assert.True(WaitUntil(() => !form.PlaybackBackendForTests!.IsPlaying, 5_000));
			_leftAt[index] = form.ReportedPlaybackTimeMsForTests;
		}

		private static bool Plays(MainForm form) => form.PlaybackBackendForTests is { IsPlaying: true, Time: > 100 };

		private void InProgram(Action<MainForm> use) => StaTestHelper.Run(() =>
		{
			using var form = new MainForm();
			form.Show();
			try
			{
				Assert.True(WaitUntil(() => form.IsReady, 60_000));
				Assert.NotEmpty(form.GetPlaylistSnapshotForTests());
				use(form);
			}
			finally
			{
				form.Close();
				Application.DoEvents();
			}
		}, TimeSpan.FromMinutes(3));

		private void MakeVideos()
		{
			Directory.CreateDirectory(Path.Combine(_dir, "videos"));
			Ffmpeg("-f", "lavfi", "-i", $"color=c=black:s=160x90:r=30:d={FilmMs / 1000}", "-f", "lavfi", "-i", $"sine=frequency=440:duration={FilmMs / 1000}",
				"-vf", NumberBars, "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", FileAt(1));
			for (int number = 2; number <= 3; number++)
			{
				File.Copy(FileAt(1), FileAt(number));
				// Otherwise all three have the same contents, and a moved one could be taken for another.
				File.AppendAllText(FileAt(number), new string((char)('0' + number), 100));
			}
			using var db = new PlaylistDatabase(Path.Combine(_dir, "data", "playlist.db"));
			StaTestHelper.WaitPumping(db.UpsertFilesAsync(Files()));
		}
	}
}
