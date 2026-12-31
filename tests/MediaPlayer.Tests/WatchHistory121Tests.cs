using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>What was seen: kept by the database through everything that happens to it, and shown by the list.</summary>
	[Collection("DiskDatabase")]
	public sealed class WatchHistory121Tests
	{
		private const long Film = 7_200_000;
		private static string s_media = @"C:\media";
		private static string New => Path.Combine(s_media, "new.mp4");
		private static string Half => Path.Combine(s_media, "half.mp4");
		private static string Seen => Path.Combine(s_media, "seen.mp4");
		private static string Again => Path.Combine(s_media, "again.mp4");

		private static void InFolder(Action<string> test)
		{
			var folder = Path.Combine(Path.GetTempPath(), $"mp_watch_{Guid.NewGuid():N}");
			Directory.CreateDirectory(folder);
			try
			{
				test(folder);
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(folder, true); } catch { }
			}
		}

		private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

		private static VideoFileInfo Video(string path) =>
			new() { FilePath = path, Filename = Path.GetFileName(path), Directory = Path.GetDirectoryName(path)!, Extension = ".mp4", DurationMs = Film };

		private static object? Sql(string file, string sql)
		{
			using var conn = new SqliteConnection($"Data Source={file};Pooling=False");
			conn.Open();
			using var cmd = new SqliteCommand(sql, conn);
			return cmd.ExecuteScalar();
		}

		private static IEnumerable<string> AllPaths() =>
			new[] { New, Half, Seen, Again }.Concat(Enumerable.Range(0, 60).Select(i => Path.Combine(s_media, $"other_{i:D2}.mp4")));

		/// <summary>New, half seen, seen, and one that was seen and is half seen again. Many others make the tables several pages long.</summary>
		private static void Fill(PlaylistDatabase db)
		{
			Assert.Equal((64, 0), Wait(db.UpsertFilesAsync(AllPaths().Select(Video).ToList())));
			Assert.NotNull(Wait(db.AddBookmarkAsync(Half, "Here", 60_000)));
			Assert.Equal(new WatchEntry(Film / 2, Film, false, null), Wait(db.SavePlaybackPositionAsync(Half, Film / 2, Film, "v2:1:half"))!.Value with { LastPlayedUtc = null });
			Assert.Equal(new WatchEntry(0, 0, true, null), Wait(db.SavePlaybackPositionAsync(Seen, 0, Film, "v2:1:seen", reachedEnd: true))!.Value with { LastPlayedUtc = null });
			Assert.Equal(WatchState.Seen, Wait(db.SavePlaybackPositionAsync(Again, Film - 1_000, Film, "v2:1:again"))!.Value.State);
			Assert.Equal(WatchState.HalfSeen, Wait(db.SavePlaybackPositionAsync(Again, Film / 4, Film, "v2:1:again"))!.Value.State);
			// Ten seconds of the credits are not half of the film, and three seconds of it are nothing.
			Assert.Equal(default(WatchEntry), Wait(db.SavePlaybackPositionAsync(New, 3_000, Film)));
		}

		private static void AssertStates(PlaylistDatabase db)
		{
			var entries = Wait(db.GetWatchEntriesAsync());
			Assert.False(entries.ContainsKey(New));
			Assert.Equal((WatchState.HalfSeen, 0.5, false), (entries[Half].State, entries[Half].Fraction, entries[Half].WasSeen));
			Assert.Equal((WatchState.Seen, 1.0), (entries[Seen].State, entries[Seen].Fraction));
			Assert.Equal((WatchState.HalfSeen, 0.25, true), (entries[Again].State, entries[Again].Fraction, entries[Again].WasSeen));
			Assert.All(new[] { Half, Seen, Again }, path => Assert.InRange(entries[path].LastPlayedUtc!.Value, DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow));
		}

		private static void CopyShared(string from, string to)
		{
			using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var target = new FileStream(to, FileMode.Create);
			source.CopyTo(target);
		}

		private static void Overwrite(string file, long offset, byte[] bytes)
		{
			using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
			stream.Seek(offset, SeekOrigin.Begin);
			stream.Write(bytes);
		}

		/// <summary>Asks another file with the same tables for the page, because a look into this one would end its log.</summary>
		private static void WipeRootPage(string file, string table, string same)
		{
			long page = (long)Sql(same, "PRAGMA page_size;")!;
			long root = (long)Sql(same, $"SELECT rootpage FROM sqlite_master WHERE name = '{table}';")!;
			Overwrite(file, (root - 1) * page, Enumerable.Repeat((byte)0xFF, (int)page).ToArray());
		}

		[Theory]
		[InlineData("restart")]
		[InlineData("crash")]
		[InlineData("file_list")]
		[InlineData("bookmarks")]
		[InlineData("header")]
		[InlineData("crash_and_file_list")]
		[InlineData("version_9")]
		public void TheStates_SurviveWhateverHappensToTheFile(string what) => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			var after = Path.Combine(folder, "after.db");
			using (var db = new PlaylistDatabase(file))
			{
				Fill(db);
				Wait(db.SavePlaybackPositionAsync(Half, Film / 4, Film));
				Wait(db.MarkWatchedAsync(new[] { Seen }, isSeen: false));
			}
			using (var db = new PlaylistDatabase(file))
			{
				Wait(db.SavePlaybackPositionAsync(Half, Film / 2, Film));
				Wait(db.SavePlaybackPositionAsync(Seen, 0, Film, reachedEnd: true));
				if (what.StartsWith("crash", StringComparison.Ordinal))
				{
					// What a computer without power leaves: the file and the log beside it, never closed.
					CopyShared(file, after);
					CopyShared(file + "-wal", after + "-wal");
					Assert.True(new FileInfo(after + "-wal").Length > 32);
				}
			}
			if (!File.Exists(after)) File.Copy(file, after);
			switch (what)
			{
				case "file_list" or "crash_and_file_list": WipeRootPage(after, "MediaFiles", file); break;
				case "bookmarks": WipeRootPage(after, "Bookmarks", file); break;
				case "header": Overwrite(after, 0, Encoding.ASCII.GetBytes("CORRUPT_HEADER!!")); break;
				case "version_9": Sql(after, "PRAGMA user_version = 9;"); break;
			}

			bool isDamaged = what is not ("restart" or "crash" or "version_9");
			using (var db = new PlaylistDatabase(after))
			{
				string? notice = db.StartupQuarantineNotice;
				db.DatabaseQuarantined += text => notice = text;
				_ = Wait(db.GetAllFilesAsync());
				_ = Wait(db.GetBookmarksAsync(Half));
				Assert.Equal(isDamaged, notice != null);
				Assert.Equal(isDamaged ? 3 : 0, db.LastRecoveredWatchHistoryCountForTests);
				Assert.Equal(PlaylistDatabase.CurrentSchemaVersion, db.GetSchemaVersion());
				AssertStates(db);
			}
			Assert.Equal("v2:1:seen", Sql(after, $"SELECT ContentFingerprint FROM WatchHistory WHERE FilePath = '{Seen}';"));
		});

		[Fact]
		public void WhenItsOwnTableIsDamaged_ThePlacesAreKept() => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using (var db = new PlaylistDatabase(file)) Fill(db);
			WipeRootPage(file, "WatchHistory", file);
			using (var db = new PlaylistDatabase(file))
			{
				string? notice = db.StartupQuarantineNotice;
				db.DatabaseQuarantined += text => notice = text;
				var entries = Wait(db.GetWatchEntriesAsync());
				Assert.NotNull(notice);
				Assert.Equal(0, db.LastRecoveredWatchHistoryCountForTests);
				Assert.Equal((WatchState.HalfSeen, WatchState.HalfSeen), (entries[Half].State, entries[Again].State));
				Assert.False(entries.ContainsKey(Seen));
				Assert.Equal(64, Wait(db.GetAllFilesAsync()).Count);
				Assert.Equal(WatchState.Seen, Wait(db.SavePlaybackPositionAsync(Seen, 0, Film, reachedEnd: true))!.Value.State);
			}
		});

		[Fact]
		public void AFileOfTheVersionBefore_IsOpened_AndThatVersionKeepsWhatWasSeen() => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using (new PlaylistDatabase(file)) { }
			// The file as 1.20.0 leaves it: without the table, with a place.
			Sql(file, $"DROP TABLE WatchHistory; PRAGMA user_version = 9; INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc) VALUES ('{Half}', {Film / 2}, {Film}, '2026-12-01T20:00:00.0000000Z');");
			using (var db = new PlaylistDatabase(file))
			{
				Assert.Null(db.StartupQuarantineNotice);
				var entry = Assert.Single(Wait(db.GetWatchEntriesAsync()));
				Assert.Equal((Half, new WatchEntry(Film / 2, Film, false, new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc))), (entry.Key, entry.Value));
				Fill(db);
			}

			// What 1.20.0 does to the file: it keeps a place for one video and takes the one of another away at its end.
			Sql(file, $@"
				INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc) VALUES ('C:\media\other_01.mp4', {Film / 10}, {Film}, '2099-01-01T00:00:00.0000000Z');
				UPDATE PlaybackPositions SET UpdatedUtc = '2099-01-01T00:00:00.0000000Z' WHERE FilePath = '{Half}';
				DELETE FROM PlaybackPositions WHERE FilePath = '{Again}';");
			using (var db = new PlaylistDatabase(file))
			{
				var entries = Wait(db.GetWatchEntriesAsync());
				Assert.Equal(WatchState.HalfSeen, entries[@"C:\media\other_01.mp4"].State);
				Assert.Equal((WatchState.HalfSeen, 2099), (entries[Half].State, entries[Half].LastPlayedUtc!.Value.Year));
				Assert.Equal((WatchState.Seen, WatchState.Seen), (entries[Seen].State, entries[Again].State));
				Assert.False(entries.ContainsKey(New));
			}
		});

		[Fact]
		public void ARelink_MovesWhatWasSeen_AndTheNewerOfTwoStays() => InFolder(folder =>
		{
			using var db = new PlaylistDatabase(Path.Combine(folder, "playlist.db"));
			Fill(db);
			string Moved(string path) => path.Replace(@"C:\media", @"D:\films", StringComparison.Ordinal);
			// Seen already at its new place, before the old one was; and seen there after the old one was marked as new.
			Wait(db.SavePlaybackPositionAsync(Moved(Seen), 0, Film, reachedEnd: true));
			Sql(Path.Combine(folder, "playlist.db"), $"UPDATE WatchHistory SET UpdatedUtc = '2020-01-01T00:00:00.0000000Z', Seen = 0 WHERE FilePath = '{Moved(Seen)}';");
			Wait(db.MarkWatchedAsync(new[] { New }, isSeen: false));
			Wait(db.SavePlaybackPositionAsync(Moved(New), 0, Film, reachedEnd: true));

			var result = Wait(db.RelinkPathsAsync(new[] { New, Half, Seen, Again }.Select(path => (path, Moved(path))).ToList(), @"C:\media", @"D:\films"));
			Assert.Equal((false, 3), (result.Failed, result.RelinkedWatchHistory));
			var entries = Wait(db.GetWatchEntriesAsync());
			Assert.DoesNotContain(entries.Keys, path => path.StartsWith(@"C:\", StringComparison.Ordinal));
			Assert.Equal(
				new[] { WatchState.Seen, WatchState.HalfSeen, WatchState.Seen, WatchState.HalfSeen },
				new[] { New, Half, Seen, Again }.Select(path => entries[Moved(path)].State));
			Assert.True(entries[Moved(Again)].WasSeen);
		});

		[Fact]
		public void AFileThatWasMoved_IsKnownByItsContents() => InFolder(folder =>
		{
			using var db = new PlaylistDatabase(Path.Combine(folder, "playlist.db"));
			Fill(db);
			Assert.True(Wait(db.ReattachByFingerprintAsync(@"D:\seen.mp4", "v2:1:seen")));
			Assert.True(Wait(db.ReattachByFingerprintAsync(@"D:\half.mp4", "v2:1:half")));
			var entries = Wait(db.GetWatchEntriesAsync());
			Assert.Equal((WatchState.Seen, WatchState.HalfSeen), (entries[@"D:\seen.mp4"].State, entries[@"D:\half.mp4"].State));
			Assert.False(entries.ContainsKey(Seen) || entries.ContainsKey(Half));
		});

		[Fact]
		public void AMark_TakesThePlaceAway_AndIsTakenBackExceptWhereAVideoWasPlayedSince() => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using var db = new PlaylistDatabase(file);
			Fill(db);
			string Rows() => string.Join("\n", new[] { "SELECT group_concat(FilePath || Seen || LastPlayedUtc || UpdatedUtc || ContentFingerprint, x'0A') FROM (SELECT * FROM WatchHistory ORDER BY FilePath);", "SELECT group_concat(FilePath || PositionMs || DurationMs || UpdatedUtc || ContentFingerprint, x'0A') FROM (SELECT * FROM PlaybackPositions ORDER BY FilePath);" }.Select(sql => Sql(file, sql)));
			var rows = Rows();
			var all = new[] { New, Half, Seen, Again };

			var (markedUtc, before) = Wait(db.MarkWatchedAsync(all, isSeen: true));
			var entries = Wait(db.GetWatchEntriesAsync());
			Assert.All(all, path => Assert.Equal((WatchState.Seen, 0L), (entries[path].State, entries[path].PositionMs)));
			Assert.Null(entries[New].LastPlayedUtc);
			Assert.NotNull(entries[Half].LastPlayedUtc);
			Assert.Equal(4, Wait(db.TakeBackWatchMarkAsync(markedUtc, before)));
			Assert.Equal(rows, Rows());

			(markedUtc, before) = Wait(db.MarkWatchedAsync(all, isSeen: false));
			Assert.All(Wait(db.GetWatchEntriesAsync()).Values, entry => Assert.Equal(WatchState.New, entry.State));
			Wait(db.SavePlaybackPositionAsync(Half, Film / 10, Film));
			Assert.Equal(3, Wait(db.TakeBackWatchMarkAsync(markedUtc, before)));
			entries = Wait(db.GetWatchEntriesAsync());
			Assert.Equal((0.1, 0.25, WatchState.Seen), (entries[Half].Fraction, entries[Again].Fraction, entries[Seen].State));

			// A video that was open when it was marked as seen stays seen until its end or until it is opened again.
			(markedUtc, _) = Wait(db.MarkWatchedAsync(all, isSeen: true));
			var marked = DateTime.Parse(markedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
			WatchEntry Play(long positionMs, int openedMinutesLater) =>
				Wait(db.SavePlaybackPositionAsync(Half, positionMs, Film, openedUtc: marked.AddMinutes(openedMinutesLater)))!.Value;
			Assert.Equal((WatchState.Seen, 0L), (Play(Film / 2, -1).State, Play(Film / 2, -1).PositionMs));
			db.SavePlaybackPositionSync(Half, Film / 2, Film, openedUtc: marked.AddMinutes(-1));
			Assert.Equal(WatchState.Seen, Wait(db.GetWatchEntriesAsync())[Half].State);
			Assert.Equal((WatchState.HalfSeen, 0.5), (Play(Film / 2, 1).State, Play(Film / 2, 1).Fraction));
			Assert.Equal(0.25, Play(Film / 4, -1).Fraction);
			Wait(db.MarkWatchedAsync(new[] { Half }, isSeen: false));
			Assert.Equal(0.75, Play(Film * 3 / 4, -1).Fraction);

			Wait(db.ClearAllPlaybackPositionsAsync());
			Assert.Empty(Wait(db.GetWatchEntriesAsync()));
		});

		[Theory]
		[InlineData("two pages of it")]
		[InlineData("its line in the list of tables")]
		public void WhatIsLeftOfItsOwnTable_IsRecovered(string damaged) => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using (var db = new PlaylistDatabase(file)) Fill(db);
			const string day = "2026-12-01T20:00:00.0000000Z";
			Sql(file, $@"
				WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 999)
				INSERT INTO WatchHistory (FilePath, Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint)
				SELECT printf('C:\media\row_%04d.mp4', i), 1, '{day}', '{day}', printf('v2:1:%04d', i) FROM n;
				INSERT INTO WatchHistory (FilePath, Seen, LastPlayedUtc, UpdatedUtc) VALUES (' ', 1, '{day}', '{day}');
				UPDATE WatchHistory SET LastPlayedUtc = '' WHERE ContentFingerprint = 'v2:1:0500';
				UPDATE WatchHistory SET Seen = 0 WHERE ContentFingerprint = 'v2:1:0501';");
			var lost = new HashSet<string>();
			if (damaged == "two pages of it")
			{
				var bytes = File.ReadAllBytes(file);
				int size = (int)(long)Sql(file, "PRAGMA page_size;")!;
				foreach (var row in new[] { "row_0300.mp4", "row_0700.mp4" })
				{
					// 0x0D is a page with rows of a table. The indexes hold the same names.
					int start = Enumerable.Range(1, (bytes.Length / size) - 1).Select(i => i * size)
						.Single(i => bytes[i] == 0x0D && Encoding.Latin1.GetString(bytes, i, size).Contains(row, StringComparison.Ordinal));
					foreach (Match name in Regex.Matches(Encoding.Latin1.GetString(bytes, start, size), @"row_\d{4}\.mp4")) lost.Add(Path.Combine(s_media, name.Value));
					Overwrite(file, start, Enumerable.Repeat((byte)0xFF, size).ToArray());
				}
				Assert.InRange(lost.Count, 2, 200);
			}
			else
			{
				Sql(file, "PRAGMA writable_schema = ON; DELETE FROM sqlite_master WHERE tbl_name = 'WatchHistory';");
				Overwrite(file, 0, Encoding.ASCII.GetBytes("CORRUPT_HEADER!!"));
			}

			using (var db = new PlaylistDatabase(file))
			{
				_ = Wait(db.GetWatchEntriesAsync());
				var entries = Wait(db.GetWatchEntriesAsync());
				var missing = Enumerable.Range(0, 1_000).Select(i => Path.Combine(s_media, $"row_{i:D4}.mp4")).Where(path => !entries.ContainsKey(path)).ToList();
				Assert.Equal(lost.Order(), missing);
				Assert.Equal(1_003 - lost.Count, db.LastRecoveredWatchHistoryCountForTests);
				var played = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);
				Assert.Equal(new WatchEntry(0, 0, true, played), entries[Path.Combine(s_media, "row_0499.mp4")]);
				Assert.Equal(new WatchEntry(0, 0, true, null), entries[Path.Combine(s_media, "row_0500.mp4")]);
				Assert.Equal(new WatchEntry(0, 0, false, played), entries[Path.Combine(s_media, "row_0501.mp4")]);
				Assert.Equal((WatchState.Seen, WatchState.HalfSeen), (entries[Seen].State, entries[Again].State));
			}
			Assert.Equal("v2:1:0500", Sql(file, @"SELECT ContentFingerprint FROM WatchHistory WHERE FilePath = 'C:\media\row_0500.mp4';"));
		});

		[Fact]
		public void WhatWasSeen_IsRecovered_WhenTheFileHoldsNothingElse() => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using (var db = new PlaylistDatabase(file)) Wait(db.MarkWatchedAsync(new[] { Seen }, isSeen: true));
			Overwrite(file, 0, Encoding.ASCII.GetBytes("CORRUPT_HEADER!!"));
			using (var db = new PlaylistDatabase(file))
			{
				Assert.Equal(WatchState.Seen, Assert.Single(Wait(db.GetWatchEntriesAsync())).Value.State);
				Assert.Equal(1, db.LastRecoveredWatchHistoryCountForTests);
			}
		});

		[Theory]
		[InlineData("2026-12-01", "2026-12-20", "2026-12-20", "history")]
		[InlineData("2026-12-20", "2026-12-01", "2026-12-20", "history")]
		[InlineData("2026-12-20", null, "2026-12-20", "history")]
		[InlineData(null, "2026-12-20", "2026-12-20", "place")]
		[InlineData(null, null, null, "")]
		public void AMark_KeepsTheLastDay_AndHowTheFileIsKnown(string? played, string? left, string? day, string known) => InFolder(folder =>
		{
			var file = Path.Combine(folder, "playlist.db");
			using var db = new PlaylistDatabase(file);
			string Time(string? d) => d == null ? string.Empty : d + "T20:00:00.0000000Z";
			if (played != null) Sql(file, $"INSERT INTO WatchHistory (FilePath, Seen, LastPlayedUtc, UpdatedUtc, ContentFingerprint) VALUES ('{Half}', 0, '{Time(played)}', '{Time(played)}', 'history');");
			if (left != null) Sql(file, $"INSERT INTO PlaybackPositions (FilePath, PositionMs, DurationMs, UpdatedUtc, ContentFingerprint) VALUES ('{Half}', {Film / 2}, {Film}, '{Time(left)}', 'place');");

			Wait(db.MarkWatchedAsync(new[] { Half }, isSeen: true));
			Assert.Equal(Time(day), Sql(file, "SELECT LastPlayedUtc FROM WatchHistory;"));
			Assert.Equal(known, Sql(file, "SELECT ContentFingerprint FROM WatchHistory;"));
			Assert.Equal(0L, Sql(file, "SELECT COUNT(*) FROM PlaybackPositions;"));
		});

		[Fact]
		public void TheOrderOfTheList_IsNewThenHalfSeenByHowFarThenSeen()
		{
			var videos = new[] { new WatchEntry(0, 0, false, null), new WatchEntry(Film / 10, Film, true, null), new WatchEntry(Film / 2, Film, false, null), new WatchEntry(0, 0, true, null) }
				.Select(entry => { var video = Video(New); video.Watch = entry; return video; }).ToList();
			for (int a = 0; a < videos.Count; a++)
			{
				for (int b = 0; b < videos.Count; b++) Assert.Equal(Math.Sign(a - b), Math.Sign(PlaylistWatchColumns.CompareState(videos[a], videos[b])));
			}
		}

		[Theory]
		[InlineData("half seen", WatchState.HalfSeen)]
		[InlineData("Started", WatchState.HalfSeen)]
		[InlineData("halb gesehen, 5", WatchState.HalfSeen)]
		[InlineData("see", WatchState.Seen)]
		[InlineData("watched", WatchState.Seen)]
		[InlineData("gesehen", WatchState.Seen)]
		[InlineData("new", WatchState.New)]
		[InlineData("unseen", WatchState.New)]
		[InlineData("unwatched", WatchState.New)]
		[InlineData("neu", WatchState.New)]
		public void TheState_CanBeFiltered_InTheLanguageOfTheListAndInEnglish(string term, WatchState shown)
		{
			using var german = UiStrings.OverrideResolverForTests(key => key switch { "Watch_HalfSeen" => "Halb gesehen, {0} %", "Watch_Seen" => "Gesehen", _ => "Neu" });
			foreach (var entry in new[] { new WatchEntry(0, 0, false, null), new WatchEntry(Film / 2, Film, false, null), new WatchEntry(0, 0, true, null) })
			{
				var video = Video(New);
				video.Watch = entry;
				Assert.Equal(entry.State == shown, PlaylistWatchColumns.MatchesState(video, term));
				// The state that the filter saw first counts, so that a video does not go from the list while it plays.
				video.WatchInFilter = entry;
				video.Watch = new WatchEntry(entry.PositionMs > 0 ? 0 : Film / 2, Film, false, null);
				Assert.Equal(entry.State == shown, PlaylistWatchColumns.MatchesState(video, term));
			}
		}

		[Theory]
		[InlineData(0, false, "New", 0)]
		[InlineData(1, false, "Half seen, 1%", 0)]
		[InlineData(3_600_000, true, "Half seen, 50%", 0.5)]
		[InlineData(7_199_000, false, "Half seen, 99%", 1)]
		[InlineData(0, true, "Seen", 1)]
		public void TheWordsOfTheList(long position, bool wasSeen, string words, double fraction)
		{
			var video = Video(New);
			video.Watch = new WatchEntry(position, Film, wasSeen, null);
			Assert.Equal(words, PlaylistWatchColumns.DescribeState(video));
			Assert.Equal(fraction, video.Watch.Fraction, 2);
			Assert.Equal(string.Empty, PlaylistWatchColumns.DescribeLastPlayed(video));
			// Without a length nothing can be said about how far.
			video.Watch = new WatchEntry(5_000, 0, false, null);
			Assert.Equal((WatchState.HalfSeen, 0.0), (video.Watch.State, video.Watch.Fraction));
		}

		[Theory]
		[InlineData("2026-12", true)]
		[InlineData("2026-12-30", true)]
		[InlineData("2026-12-31", false)]
		[InlineData("today", false)]
		[InlineData("Yesterday", true)]
		[InlineData("never", false)]
		[InlineData(">2026-12-29", true)]
		[InlineData(">2026-12-30", false)]
		[InlineData(">=2026-12-30", true)]
		[InlineData("> 2026-11", true)]
		[InlineData("<2026-12", false)]
		[InlineData("<=2026-12", true)]
		[InlineData("<2027", true)]
		[InlineData("<", true)]
		public void TheDayLastPlayed_CanBeFiltered(string term, bool isShown)
		{
			var video = Video(New);
			Assert.Equal(term == "never", PlaylistWatchColumns.MatchesLastPlayed(video, term, DateTime.Today));
			video.Watch = new WatchEntry(0, 0, true, new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Local).ToUniversalTime());
			Assert.Equal("2026-12-30", PlaylistWatchColumns.DescribeLastPlayed(video));
			Assert.Equal(isShown, PlaylistWatchColumns.MatchesLastPlayed(video, term, new DateTime(2026, 12, 31)));
			video.WatchInFilter = video.Watch;
			video.Watch = default;
			Assert.Equal(isShown, PlaylistWatchColumns.MatchesLastPlayed(video, term, new DateTime(2026, 12, 31)));
		}

		[Fact]
		public void ASavedOrderOfColumns_GetsTheNewOnesWhereTheyBelong()
		{
			foreach (bool extended in new[] { false, true })
			{
				var layout = new PlaylistColumnLayout();
				layout.Reset(extended);
				var usual = layout.GetColumnOrderKeysForSave(extended).ToList();
				var before = usual[usual.IndexOf("watched") - 1];
				Assert.Equal("lastPlayed", usual[usual.IndexOf("watched") + 1]);
				// The order that 1.20.0 saved, with another column at the beginning.
				var saved = usual.Where(key => key is not ("watched" or "lastPlayed")).ToList();
				saved.Remove(before);
				saved.Insert(0, before);
				layout.Load(extended, saved, null);
				Assert.Equal(saved.Take(1).Concat(new[] { "watched", "lastPlayed" }).Concat(saved.Skip(1)), layout.GetColumnOrderKeysForSave(extended));
			}
		}

		private static void InWindow(Action<MainForm, FakePlaybackBackend, PlaylistDatabase, string> test) => StaTestHelper.Run(() => InFolder(folder =>
		{
			var before = s_media;
			s_media = Path.Combine(folder, "media");
			try
			{
				Directory.CreateDirectory(s_media);
				foreach (var path in AllPaths()) File.WriteAllText(path, path);
				using var data = AppPaths.OverrideDataDirectoryForTests(folder);
				using var db = new PlaylistDatabase(Path.Combine(folder, "playlist.db"));
				Fill(db);
				using var backend = new FakePlaybackBackend { Length = Film };
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				form.Show();
				StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
				Assert.Equal(64, form.GetPlaylistSnapshotForTests().Count);
				test(form, backend, db, folder);
			}
			finally
			{
				s_media = before;
			}
		}));

		private static string State(MainForm form, string path) =>
			PlaylistWatchColumns.DescribeState(form.GetPlaylistSnapshotForTests().Single(file => file.FilePath == path));

		private static List<string> Shown(MainForm form) =>
			Enumerable.Range(0, form.PlaylistViewForTests.Items.Count).Select(i => ((VideoFileInfo)form.PlaylistViewForTests.Items[i].Tag!).FilePath).ToList();

		private static void Filter(MainForm form, string text)
		{
			form.FilterSearchTextBoxForTests.Text = text;
			StaTestHelper.WaitPumping(form.SearchPlaylistForTestsAsync(text));
		}

		[Fact]
		public void TheList_ShowsSortsAndFiltersByIt() => InWindow((form, _, _, _) =>
		{
			var view = form.PlaylistViewForTests;
			int column = Enumerable.Range(0, view.Columns.Count).Single(i => view.Columns[i].Text.StartsWith(UiStrings.Get("Col_watched"), StringComparison.Ordinal));
			string Cell(string path) => view.Items[Shown(form).IndexOf(path)].SubItems[column].Text;
			Assert.Equal(new[] { "New", "Half seen, 50%", "Seen", "Half seen, 25%" }, new[] { New, Half, Seen, Again }.Select(Cell));

			Filter(form, "seen:half");
			Assert.Equal(new[] { Again, Half }, Shown(form).Order());
			Filter(form, "seen:seen");
			Assert.Equal(new[] { Seen }, Shown(form));
			Filter(form, "seen:new; other_0");
			Assert.Equal(10, Shown(form).Count);
			Filter(form, "played:today");
			Assert.Equal(new[] { Again, Half, Seen }, Shown(form).Order());
			Filter(form, "played:never");
			Assert.Equal(61, Shown(form).Count);
			Filter(form, "");

			form.SortPlaylistByKeyForTests("watched", SortOrder.Descending);
			StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));
			Assert.Equal(new[] { Seen, Half, Again }, Shown(form).Take(3));
			form.SortPlaylistByKeyForTests("lastPlayed", SortOrder.Descending);
			StaTestHelper.WaitPumping(form.RefreshPlaylistViewForTestsAsync(form.GetPlaylistSnapshotForTests(), clearFirst: true));
			Assert.Equal(new[] { Again, Seen, Half }, Shown(form).Take(3));
		});

		[Fact]
		public void UnderAFilter_NextAndPreviousFollowTheRowsThatAreShown() => InWindow((form, backend, _, _) =>
		{
			Filter(form, "seen:new; other_0");
			var shown = Shown(form);
			Assert.Equal(10, shown.Count);
			string Playing() => form.GetPlaylistSnapshotForTests()[form.CurrentPlaylistIndexForTests].FilePath;

			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(form.GetPlaylistSnapshotForTests().ToList().FindIndex(file => file.FilePath == shown[4])));
			backend.IsPlaying = true;
			backend.Time = Film / 2;
			StaTestHelper.WaitPumping(form.PlayNextForTestsAsync());
			Assert.Equal(shown[5], Playing());
			Assert.Equal("Half seen, 50%", State(form, shown[4]));
			Assert.Equal(shown, Shown(form));
			StaTestHelper.WaitPumping(form.PlayPreviousForTestsAsync());
			Assert.Equal(shown[4], Playing());

			Filter(form, string.Empty);
			Filter(form, "seen:new; other_0");
			Assert.Equal(shown.Where(path => path != shown[4]), Shown(form));
		});

		[Fact]
		public void UnderAFilter_ARelinkedFolderShowsTheSameVideos() => InWindow((form, _, _, folder) =>
		{
			var from = Path.GetDirectoryName(New)!;
			foreach (var filter in new[] { "seen:seen", "seen:half", "seen:new; other_0" })
			{
				Filter(form, filter);
				var shown = Shown(form).Select(Path.GetFileName).ToList();
				Assert.NotEmpty(shown);
				var to = Path.Combine(folder, $"moved{Guid.NewGuid():N}");
				Directory.Move(from, to);
				StaTestHelper.WaitPumping(form.RelinkMovedFolderAsync(from, to));
				Assert.Equal(shown, Shown(form).Select(Path.GetFileName));
				from = to;
			}
		});

		[Fact]
		public void SeveralVideos_AreMarkedAtOnce_AndTheMarkIsUndoneAndDoneAgain() => InWindow((form, _, db, _) =>
		{
			void Select(params string[] paths)
			{
				var rows = Shown(form);
				for (int i = 0; i < rows.Count; i++) form.PlaylistViewForTests.Items[i].Selected = paths.Contains(rows[i]);
			}
			string[] States() => new[] { New, Half, Seen, Again }.Select(path => State(form, path)).ToArray();
			var before = States();
			var menu = form.PlaylistViewForTests.ContextMenuStrip!.Items.OfType<ToolStripMenuItem>().Select(item => item.Text).ToList();
			Assert.Equal(menu.IndexOf("Mark as Seen") + 1, menu.IndexOf("Mark as New"));
			Assert.True(menu.IndexOf("Mark as Seen") > 0);

			Select(New, Half);
			StaTestHelper.WaitPumping(form.MarkSelectedForTestsAsync(isSeen: true));
			Assert.Equal(new[] { "Seen", "Seen", "Seen", before[3] }, States());
			Assert.Equal("Marked 2 videos as seen.", form.StatusLabelForTests.Text);
			Select(Seen);
			StaTestHelper.WaitPumping(form.MarkSelectedForTestsAsync(isSeen: false));
			Assert.Equal("Marked 1 video as new.", form.StatusLabelForTests.Text);
			Assert.Equal(new[] { "Seen", "Seen", "New", before[3] }, States());

			StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
			Assert.Equal("Took back the mark of 1 video.", form.StatusLabelForTests.Text);
			StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
			Assert.Equal("Took back the marks of 2 videos.", form.StatusLabelForTests.Text);
			Assert.Equal(before, States());
			Assert.False(form.CanUndoPlaylistEditForTests);
			Assert.Equal(64, form.GetPlaylistSnapshotForTests().Count);

			StaTestHelper.WaitPumping(form.RedoPlaylistEditForTestsAsync());
			Assert.Equal(new[] { "Seen", "Seen", "Seen", before[3] }, States());
			Assert.True(form.CanUndoPlaylistEditForTests && form.CanRedoPlaylistEditForTests);
			Assert.Equal(WatchState.Seen, StaTestHelper.WaitPumping(db.GetWatchEntriesAsync())[New].State);

			// A mark and a removal are undone in their order.
			Select(New);
			StaTestHelper.WaitPumping(form.RemoveSelectedFromPlaylistForTestsAsync());
			Assert.False(form.CanRedoPlaylistEditForTests);
			StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
			Assert.Equal((64, "Seen"), (form.GetPlaylistSnapshotForTests().Count, State(form, New)));
			StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
			Assert.Equal(before, States());
		});

		[Fact]
		public void PlayingToTheEnd_IsSeen_AndAMarkWhilePlayingHolds() => InWindow((form, backend, db, _) =>
		{
			int Index(string path) => form.GetPlaylistSnapshotForTests().ToList().FindIndex(file => file.FilePath == path);
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(Index(New), allowResume: true));
			backend.IsPlaying = true;
			backend.Time = Film / 3;
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
			Assert.Equal("Half seen, 33%", State(form, New));

			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(Index(New), allowResume: true));
			backend.IsPlaying = true;
			backend.Time = Film / 2;
			form.PlaylistViewForTests.SelectedIndices.Clear();
			form.PlaylistViewForTests.Items[Shown(form).IndexOf(New)].Selected = true;
			StaTestHelper.WaitPumping(form.MarkSelectedForTestsAsync(isSeen: true));
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
			Assert.Equal("Seen", State(form, New));
			Assert.Equal(WatchState.Seen, StaTestHelper.WaitPumping(db.GetWatchEntriesAsync())[New].State);

			// The other mark does not hold, because the video goes on.
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(Index(New), allowResume: true));
			backend.IsPlaying = true;
			backend.Time = Film / 4;
			StaTestHelper.WaitPumping(form.MarkSelectedForTestsAsync(isSeen: false));
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
			Assert.Equal("Half seen, 25%", State(form, New));

			// The next time it is a video like any other.
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(Index(New), allowResume: true));
			backend.IsPlaying = true;
			backend.Time = Film / 2;
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
			Assert.Equal("Half seen, 50%", State(form, New));

			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(Index(Half), allowResume: true));
			StaTestHelper.WaitPumping(form.TriggerEndReachedForTestsAsync());
			Assert.Equal("Seen", State(form, Half));
		});

		[Theory]
		[InlineData("another video", "Seen")]
		[InlineData("its mark as new", "Seen")]
		[InlineData("its mark as seen", "Half seen, 50%")]
		[InlineData("its mark as new, after it was played on", "Half seen, 50%")]
		[InlineData("all of it, by cleaning up", "Half seen, 50%")]
		[InlineData("nothing, but the folder moved", "Seen")]
		[InlineData("nothing, but VLC started again", "Seen")]
		public void UndoWhilePlaying_TakesBackOnlyTheMarkThatIsUndone(string undone, string state) => InWindow((form, backend, db, folder) =>
		{
			void Mark(string path, bool isSeen)
			{
				form.PlaylistViewForTests.SelectedIndices.Clear();
				form.PlaylistViewForTests.Items[Shown(form).IndexOf(path)].Selected = true;
				StaTestHelper.WaitPumping(form.MarkSelectedForTestsAsync(isSeen));
			}
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(form.GetPlaylistSnapshotForTests().ToList().FindIndex(file => file.FilePath == New)));
			backend.IsPlaying = true;
			backend.Time = Film / 2;
			Mark(New, isSeen: true);
			if (undone == "another video") Mark(Half, isSeen: true);
			if (undone.StartsWith("its mark as new", StringComparison.Ordinal)) Mark(New, isSeen: false);
			if (undone == "its mark as new, after it was played on") StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(New, Film / 3, Film));

			var path = New;
			if (undone == "nothing, but the folder moved")
			{
				var moved = Path.Combine(folder, "moved");
				Directory.Move(Path.GetDirectoryName(New)!, moved);
				StaTestHelper.WaitPumping(form.RelinkMovedFolderAsync(Path.GetDirectoryName(New)!, moved));
				path = Path.Combine(moved, Path.GetFileName(New));
			}
			else if (undone == "all of it, by cleaning up")
			{
				StaTestHelper.WaitPumping(form.ClearStoredPlaybackPositionsForTestsAsync());
				Assert.Equal("New", State(form, New));
			}
			else if (undone == "nothing, but VLC started again")
			{
				form.SetSubtitleLookForTests(new SubtitleLook { SizePercent = 200 });
				for (int i = 0; i < 200 && backend.PlayedFiles.Count < 2; i++) StaTestHelper.WaitPumping(System.Threading.Tasks.Task.Delay(50));
				Assert.Equal(new[] { New, New }, backend.PlayedFiles);
				StaTestHelper.WaitPumping(System.Threading.Tasks.Task.Delay(200));
				backend.Time = Film / 2;
			}
			else
			{
				StaTestHelper.WaitPumping(form.UndoPlaylistEditForTestsAsync());
			}
			StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
			Assert.Equal(state, State(form, path));
		});

		[Theory]
		[InlineData(UITheme.ModernDark)]
		[InlineData(UITheme.LightMinimal)]
		public void TheBar_IsAsLongAsWhatWasSeen(UITheme theme) => InWindow((form, _, _, _) =>
		{
			form.PlaylistViewForTests.ApplyTheme(ThemeManager.GetThemeColors(theme));
			ScreenInput.BringToFront(form);
			var view = form.PlaylistViewForTests;
			foreach (var style in new[] { PlaylistViewMode.Details, PlaylistViewMode.Thumbnails })
			{
				form.SetPlaylistViewModeForTests(style);
				StaTestHelper.WaitPumping(System.Threading.Tasks.Task.Delay(500));
				var seenColor = Color.Empty;
				foreach (var (path, seen) in new[] { (Half, 0.5), (Again, 0.25), (Seen, 1.0), (New, 0.0) })
				{
					int row = Shown(form).IndexOf(path);
					view.EnsureVisible(row);
					view.Update();
					Application.DoEvents();
					var bar = view.GetWatchBarBounds(row);
					Assert.True(bar.Width > 40 && bar.Height >= 2, $"{style} {path} {bar}");
					var onScreen = view.RectangleToScreen(bar);
					var line = Enumerable.Range(0, bar.Width).Select(x => ScreenInput.PixelAt(onScreen.Left + x, onScreen.Top + (bar.Height / 2))).ToList();
					if (seen == 0)
					{
						Assert.DoesNotContain(seenColor, line);
						continue;
					}
					seenColor = line[0];
					Assert.Equal(seen, line.TakeWhile(color => color == line[0]).Count() / (double)bar.Width, 1);
					Assert.Equal(seen == 1 ? 1 : 2, line.Distinct().Count());
				}
			}
			// There are no columns beside a thumbnail, so its name says it.
			Assert.Equal("half.mp4 (Half seen, 50%)", view.Items[Shown(form).IndexOf(Half)].Text);
		});
	}
}
