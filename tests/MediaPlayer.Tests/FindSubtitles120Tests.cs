using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>The lines of a video's subtitles: read from every place where they can be, searched, and jumped to.</summary>
	[Collection("DiskDatabase")]
	public sealed class FindSubtitles120Tests : PausedVideoTests
	{
		private static readonly string[] Tidy = { "Where is the key?", "In the drawer. Look again, slowly.", "42", "Größe & Maß", "Good night <3" };

		private static string Time(int ms, char fraction) => $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00}{fraction}{ms % 1000:000}";

		private static string Srt(IEnumerable<string> texts, int firstMs = 1_100, int stepMs = 2_500) => string.Concat(texts.Select((text, i) =>
			$"{i + 1}\n{Time(firstMs + i * stepMs, ',')} --> {Time(firstMs + i * stepMs + 900, ',')}\n{text}\n\n"));

		private static SubtitleLineList Parse(string text, SubtitleTextFormat format) => SubtitleLineParser.Parse(text, format);

		private static string Show(SubtitleLineList list) => string.Join('\n', list.Lines.Select(l => $"{l.StartMs}|{l.Text}"));

		[Fact]
		public void SubRip_NumbersTagsAndGaps()
		{
			const string file = "1\r\n00:00:01,000 --> 00:00:02,000 X1:0 X2:10\r\n<i>First</i> row\r\n<font color=\"#ff0000\">second</font> row\r\n\r\n" +
				"2\r\n00:00:03,5 --> 00:00:04,000\r\n1984\r\n\r\n" + // the text is a number
				"3\r\n0:00:05.250 --> 0:00:06.000\r\nBefore the gap\r\n\r\nafter the gap\r\n\r\n" +
				"00:00:07,000 --> 00:00:08,000\r\nNo number, {\\an8}and a < b\r\n" +
				"5\r\n00:00:09,000 --> 00:00:10,000\r\n\r\n" + // nothing to read
				"6\r\n00:00:11,000 --> 00:00:12,000\r\nEnds <b\r\n\r\n7\r\n\r\n";
			var list = Parse(file, SubtitleTextFormat.SubRip);
			Assert.Equal("1000|First row second row\n3005|1984\n5250|Before the gap after the gap\n7000|No number, and a < b\n11000|Ends <b", Show(list));
			Assert.False(list.IsCut);
			Assert.Equal("0|42", Show(Parse("00:00:00,000 --> 00:00:01,000\n42", SubtitleTextFormat.SubRip)));
			Assert.Empty(Parse("no subtitles at all\n12\n", SubtitleTextFormat.SubRip).Lines);
		}

		[Fact]
		public void WebVtt_NotesStylesCueNamesAndVoices()
		{
			const string file = "WEBVTT - a title\nX-TIMESTAMP: 0\n\nNOTE\n00:01 is not a time here\n\nSTYLE\n::cue { color: red }\n\n" +
				"intro\n00:01.000 --> 00:02.000 line:0 align:start\n<v Anna>Hello &amp; <c.loud>welcome</c>&nbsp;back\n\n" +
				"01:00:02.500 --> 01:00:03.000\n<00:00:02.700>one &lt;two&gt;\nthree\n\n" +
				"NOTE 00:04.000 --> 00:05.000 is no cue\n\n3\n00:03.000 --> 00:04.000\nEarlier than the last\n";
			Assert.Equal(SubtitleTextFormat.WebVtt, SubtitleLineParser.DetectFormat(file));
			Assert.Equal("1000|Hello & welcome back\n3000|Earlier than the last\n3602500|one <two> three", Show(Parse(file, SubtitleTextFormat.WebVtt)));
		}

		[Fact]
		public void SubStationAlpha_FieldsOverridesAndDrawings()
		{
			const string file = "[Script Info]\nScriptType: v4.00+\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
				"Comment: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,not shown\n" +
				"Dialogue: 0,0:00:01.50,0:00:02.00,Default,,0,0,0,,{\\i1}One{\\i0}, two\\Nthree\\hfour\n" +
				"Dialogue: 0,0:00:03.00,0:00:04.00,Default,,0,0,0,,{\\p1}m 0 0 l 100 0 100 100{\\p0}\n" +
				"Dialogue: 0,0:00:05.00,0:00:06.00,Default,,0,0,0,,{\\an8\\p1}m 0 0{\\p0}seen {not closed\n" +
				"Dialogue: 0,broken,0:00:06.00,Default,,0,0,0,,no time\nDialogue: 0,0:00:07.00\n";
			Assert.Equal(SubtitleTextFormat.SubStationAlpha, SubtitleLineParser.DetectFormat("\n" + file));
			Assert.Equal("1500|One, two three four\n5000|seen {not closed", Show(Parse(file, SubtitleTextFormat.SubStationAlpha)));

			const string other = "[Script Info]\n[Events]\nFormat: Marked, Start, End, Text\nDialogue: Marked=0,0:00:01.00,0:00:02.00,a, b &amp; c\n";
			Assert.Equal("1000|a, b &amp; c", Show(Parse(other, SubtitleTextFormat.SubStationAlpha)));
		}

		[Fact]
		public void Decode_ByteOrderMarksUtf8AndOldFiles()
		{
			const string text = "Größe\nжук\n";
			foreach (var encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode })
			{
				Assert.Equal(text, SubtitleLineParser.Decode(encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray()));
			}
			Assert.Equal(text, SubtitleLineParser.Decode(Encoding.UTF8.GetBytes(text)));
			// A row that is not UTF-8 is Windows-1252, and the others stay what they are.
			var mixed = Encoding.UTF8.GetBytes("жук\n").Concat(new byte[] { (byte)'G', (byte)'r', 0xF6, 0xDF, (byte)'e', 0x80, (byte)'\n' }).Concat(Encoding.UTF8.GetBytes("Größe")).ToArray();
			Assert.Equal("жук\nGröße€\nGröße", SubtitleLineParser.Decode(mixed));
			Assert.Equal(string.Empty, SubtitleLineParser.Decode(default));
		}

		[Fact]
		public void Limits_AreSaidAndKept()
		{
			var many = new StringBuilder();
			for (int i = 0; i <= SubtitleLineParser.MaxLines; i++) many.Append(Time(i * 100, ',')).Append(" --> ").Append(Time(i * 100 + 90, ',')).Append("\nLine ").Append(i).Append("\n\n");
			var clock = Stopwatch.StartNew();
			var list = Parse(many.ToString(), SubtitleTextFormat.SubRip);
			Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed} for {SubtitleLineParser.MaxLines} lines");
			Assert.Equal(SubtitleLineParser.MaxLines, list.Lines.Count);
			Assert.True(list.IsCut);

			var full = Parse(Srt(new[] { new string('x', SubtitleLineParser.MaxTextLength) }), SubtitleTextFormat.SubRip);
			Assert.False(full.IsCut);
			Assert.Equal(SubtitleLineParser.MaxTextLength, full.Lines[0].Text.Length);
			// The last character that fits is half of a pair.
			var pair = Parse(Srt(new[] { new string('x', SubtitleLineParser.MaxTextLength - 1) + "\U0001F600" }), SubtitleTextFormat.SubRip);
			Assert.True(pair.IsCut);
			Assert.Equal(new string('x', SubtitleLineParser.MaxTextLength - 1), pair.Lines[0].Text);
			var tagged = Parse(Srt(new[] { string.Concat(Enumerable.Repeat("<b></b>", 10_000)) + "x" }), SubtitleTextFormat.SubRip);
			Assert.True(tagged.IsCut);
		}

		[Theory]
		[InlineData((int)SubtitleTextFormat.SubRip)]
		[InlineData((int)SubtitleTextFormat.WebVtt)]
		[InlineData((int)SubtitleTextFormat.SubStationAlpha)]
		public void DamagedFiles_AreReadInTime(int kind)
		{
			var format = (SubtitleTextFormat)kind;
			var texts = Enumerable.Range(0, 300).Select(i => $"<i>Line</i> {i} {{\\i1}}&amp; ü {new string('y', i % 90)}").ToArray();
			string whole = format switch
			{
				SubtitleTextFormat.WebVtt => "WEBVTT\n\n" + Srt(texts).Replace(',', '.'),
				SubtitleTextFormat.SubStationAlpha => "[Script Info]\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
					string.Concat(texts.Select((text, i) => $"Dialogue: 0,0:{i / 60:00}:{i % 60:00}.00,0:{i / 60:00}:{i % 60:00}.90,Default,,0,0,0,,{text}\n")),
				_ => Srt(texts)
			};
			var bytes = Encoding.UTF8.GetBytes(whole);
			Assert.Equal(texts.Length, SubtitleLineParser.Parse(SubtitleLineParser.Decode(bytes), format).Lines.Count);
			var random = new Random(120);
			var slowest = TimeSpan.Zero;
			for (int n = 0; n < 1_000; n++)
			{
				var damaged = bytes.ToArray();
				for (int k = random.Next(1, 60); k > 0; k--)
				{
					int at = random.Next(damaged.Length);
					switch (random.Next(4))
					{
						case 0: damaged[at] = (byte)random.Next(256); break;
						case 1: damaged[at] = "<>{}\\\r\n,:-0 &\0"u8[random.Next(14)]; break;
						case 2: damaged.AsSpan(at, Math.Min(200, damaged.Length - at)).Fill((byte)"<{\n0"[random.Next(4)]); break;
						default: damaged.AsSpan(random.Next(damaged.Length / 2), Math.Min(500, damaged.Length - at)).CopyTo(damaged.AsSpan(at)); break;
					}
				}
				if (n % 5 == 0) damaged = damaged[..random.Next(damaged.Length)];
				var clock = Stopwatch.StartNew();
				var list = SubtitleLineParser.Parse(SubtitleLineParser.Decode(damaged), format);
				if (clock.Elapsed > slowest) slowest = clock.Elapsed;
				Assert.True(list.Lines.Count <= texts.Length + 200, $"{list.Lines.Count} lines in file {n}");
				Assert.All(list.Lines, line => Assert.InRange(line.Text.Length, 1, SubtitleLineParser.MaxTextLength));
				Assert.Equal(list.Lines.Select(l => l.StartMs).Order(), list.Lines.Select(l => l.StartMs));
			}
			Assert.True(slowest < TimeSpan.FromSeconds(2), $"{slowest} for one file");
		}

		[Fact]
		public void FromTracks_FindsTheStreamOrTheFileOfEachTrack()
		{
			var inside = new[] { new MediaStreamInfo(2, "subtitle", "subrip", false, "", ""), new MediaStreamInfo(4, "subtitle", "hdmv_pgs_subtitle", false, "", "") };
			var tracks = new[] { new MediaTrackInfo(5, "Track 1 - [English]"), new MediaTrackInfo(6, "Track 2"), new MediaTrackInfo(9, "Track 3"), new MediaTrackInfo(10, "Track 4"), new MediaTrackInfo(12, "Closed captions 1") };
			var files = new[] { @"C:\v\film.de.srt", @"C:\v\film.sub" };

			var sources = SubtitleSource.FromTracks(tracks, inside, files);
			Assert.Equal(new[] { "Track 1 - [English]", "Track 2", "film.de.srt", "film.sub", "Closed captions 1" }, sources.Select(s => s.Name));
			Assert.Equal(new[] { 2, 4, -1, -1, -1 }, sources.Select(s => s.StreamIndex));
			Assert.Equal(new[] { null, null, files[0], files[1], null }, sources.Select(s => s.FilePath));
			Assert.Equal(new[] { true, false, true, false, false }, sources.Select(s => s.IsText));

			// Nobody could ask FFmpeg: the files are still the last ones.
			sources = SubtitleSource.FromTracks(tracks, null, files);
			Assert.Equal(new[] { null, null, files[0], files[1], null }, sources.Select(s => s.FilePath));
			Assert.All(sources, s => Assert.Equal(-1, s.StreamIndex));
			// VLC did not list a file yet.
			sources = SubtitleSource.FromTracks(tracks.Take(2).ToArray(), inside, files);
			Assert.All(sources, s => Assert.Null(s.FilePath));
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task Files_HaveTheTimesOfFfprobe()
		{
			var srt = Path.Combine(_dir, "a.srt");
			File.WriteAllText(srt, Srt(Tidy));
			foreach (var name in new[] { "a.srt", "b.vtt", "c.ass", "d.ssa" })
			{
				var path = Path.Combine(_dir, name);
				if (path != srt) Ffmpeg("-i", srt, path);
				var source = Assert.Single(SubtitleSource.FromTracks(new[] { new MediaTrackInfo(3, "Track 1") }, Array.Empty<MediaStreamInfo>(), new[] { path }));
				// Without FFmpeg.
				var reading = await source.ReadAsync(Path.Combine(_dir, "film.mp4"), null, CancellationToken.None);
				Assert.Equal(SubtitleProblem.None, reading.Problem);
				Assert.Equal(Tidy, reading.List!.Lines.Select(l => l.Text));
				Assert.Equal(ClipChecks.ReadPackets(path, "s:0").Select(p => (long)Math.Round(p.Pts * 1000)), reading.List.Lines.Select(l => l.StartMs));
			}
			var none = new SubtitleSource("x", Path.Combine(_dir, "gone.srt"), -1, "");
			Assert.Equal(SubtitleProblem.Unreadable, (await none.ReadAsync("film.mp4", null, CancellationToken.None)).Problem);
			Assert.Equal(SubtitleProblem.UnknownKind, (await (none with { FilePath = srt + ".idx" }).ReadAsync("film.mp4", null, CancellationToken.None)).Problem);
		}

		[Theory]
		[InlineData("mkv", "subrip", "ass")]
		[InlineData("mkv", "webvtt", "ssa")]
		[InlineData("mp4", "mov_text", "mov_text")]
		[Trait("Category", "Ffmpeg")]
		public async Task Streams_HaveTheTimesOfFfprobe(string extension, string first, string second)
		{
			var clip = MakeClipWithTwoTracks(extension, first, second);
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			var streams = (await FfmpegProcessRunner.AnalyseMediaAsync(clip, CancellationToken.None)).Streams.Where(s => s.Type == "subtitle").ToList();
			var tracks = new[] { new MediaTrackInfo(3, "Track 1 - [English]"), new MediaTrackInfo(4, "Track 2 - [German]") };
			var sources = SubtitleSource.FromTracks(tracks, streams, Array.Empty<string>());
			for (int i = 0; i < 2; i++)
			{
				var reading = await sources[i].ReadAsync(clip, ffmpeg, CancellationToken.None);
				Assert.Equal(SubtitleProblem.None, reading.Problem);
				Assert.Equal(i == 0 ? Tidy : Tidy.Select(text => "DE " + text), reading.List!.Lines.Select(l => l.Text));
				// An MP4 file has empty packets where nothing is shown.
				var times = ClipChecks.ReadPackets(clip, $"s:{i}").Where(p => extension != "mp4" || p.Size > 2).Select(p => p.Pts * 1000).ToList();
				Assert.Equal(times.Count, reading.List.Lines.Count);
				Assert.All(times.Zip(reading.List.Lines), pair => Assert.InRange(pair.Second.StartMs, pair.First - 11, pair.First + 11));
				Assert.Equal(SubtitleProblem.NeedsFfmpeg, (await sources[i].ReadAsync(clip, null, CancellationToken.None)).Problem);
			}
			Assert.Equal(SubtitleProblem.Unreadable, (await (sources[0] with { StreamIndex = 9 }).ReadAsync(clip, ffmpeg, CancellationToken.None)).Problem);
			Assert.Equal(SubtitleProblem.IsPicture, (await (sources[0] with { Codec = "dvd_subtitle" }).ReadAsync(clip, null, CancellationToken.None)).Problem);
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();
			await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sources[0].ReadAsync(clip, ffmpeg, cancelled.Token));
		}

		private string MakeClipWithTwoTracks(string extension, string first, string second)
		{
			var english = Path.Combine(_dir, "eng.srt");
			var german = Path.Combine(_dir, "deu.srt");
			File.WriteAllText(english, Srt(Tidy));
			File.WriteAllText(german, Srt(Tidy.Select(text => "DE " + text), firstMs: 1_700));
			var video = MakeNumberedClip("numbers.mkv", "-c:v", "libx264", "-bf", "2", "-g", "60");
			var clip = Path.Combine(_dir, "film." + extension);
			Ffmpeg("-i", video, "-i", english, "-i", german, "-map", "0:v", "-map", "1:s", "-map", "2:s", "-c:v", "copy", "-c:s:0", first, "-c:s:1", second,
				"-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=deu", clip);
			return clip;
		}

		[Fact]
		public void Dialog_FindsMovesAndSays()
		{
			var lines = Enumerable.Range(0, 2_000).Select(i => new SubtitleLine(i * 3_000L, i % 100 == 7 ? $"The Café is open, {i}" : $"Something else {i}")).ToList();
			StaTestHelper.Run(() =>
			{
				var jumps = new List<long>();
				var sources = new[] { new SubtitleSource("First", null, 2, "subrip"), new SubtitleSource("Second", null, 3, "dvd_subtitle") };
				using var form = new FindSubtitlesForm(
					_ => Task.FromResult(new FindSubtitlesForm.Choice(sources, 0)),
					(source, _) => Task.FromResult(source == sources[0] ? new SubtitleReading(new SubtitleLineList(lines, false), SubtitleProblem.None) : new SubtitleReading(null, SubtitleProblem.IsPicture)),
					() => 61_000,
					jumps.Add,
					delayMs: 500,
					ThemeManager.GetThemeColors(UITheme.ModernDark));
				form.Show();
				Assert.True(WaitUntil(() => !form.IsReadingForTests, 10_000));
				var list = form.ResultsListBoxForTests;
				Assert.Equal(2_000, list.Items.Count);
				// The line that is on the screen, with the delay in its time.
				Assert.Equal(20, list.SelectedIndex);
				Assert.Equal("01:00  Something else 20", list.Items[20]!.ToString());
				Assert.Equal(UiStrings.Format("FindSubtitles_CountAll", 2_000) + " 01:00  Something else 20", form.LastAnnouncementForTests);

				var clock = Stopwatch.StartNew();
				form.SearchTextBoxForTests.Text = "cafe";
				var time = clock.Elapsed;
				Assert.Equal(20, list.Items.Count);
				Assert.True(time < TimeSpan.FromMilliseconds(100), $"{time} to filter 2,000 lines");
				Assert.Equal(UiStrings.Format("FindSubtitles_CountFiltered", 20, 2_000) + " 00:21  The Café is open, 7", form.LastAnnouncementForTests);

				Press(form, Keys.Down);
				Press(form, Keys.Down);
				Press(form, Keys.Up);
				Assert.Equal(1, list.SelectedIndex);
				Assert.Equal("05:21  The Café is open, 107", form.LastAnnouncementForTests);
				Press(form, Keys.Enter);
				Assert.True(WaitUntil(() => jumps.Count == 1, 5_000));
				Assert.Equal(321_500, jumps[0]);
				Assert.True(form.Visible);
				// What is around it.
				form.SearchTextBoxForTests.Text = "";
				Assert.Equal(107, list.SelectedIndex);
				form.SetDelay(-1_000);
				Assert.Equal(107, list.SelectedIndex);
				Assert.Equal("05:20  The Café is open, 107", list.SelectedItem!.ToString());
				Assert.Equal("00:00  Something else 0", list.Items[0]!.ToString());

				form.SearchTextBoxForTests.Text = "nowhere";
				Assert.Empty(list.Items);
				Assert.False(form.OpenButtonForTests.Enabled);
				Assert.Equal(UiStrings.Get("FindSubtitles_NoMatches"), form.StatusLabelForTests.Text);
				Assert.True(form.TrackComboBoxForTests.Visible);
				form.TrackComboBoxForTests.SelectedIndex = 1;
				Assert.True(WaitUntil(() => !form.IsReadingForTests, 5_000));
				Assert.Equal(UiStrings.Get("FindSubtitles_IsPicture"), form.LastAnnouncementForTests);

				foreach (var control in new Control[] { form, form.SearchTextBoxForTests, list, form.TrackComboBoxForTests, form.OpenButtonForTests, form.CloseButtonForTests })
				{
					Assert.False(string.IsNullOrWhiteSpace(control.AccessibleName));
				}
				var themes = Enum.GetValues<UITheme>().Select(ThemeManager.GetThemeColors)
					.Append(ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, ThemeManager.GetCurrentSystemColors()));
				foreach (var theme in themes)
				{
					form.ApplyTheme(theme);
					foreach (var control in new Control[] { form.SearchTextBoxForTests, list, form.TrackComboBoxForTests, form.OpenButtonForTests, form.CloseButtonForTests, form.StatusLabelForTests })
					{
						Assert.True(ThemeManager.ContrastRatio(control.ForeColor, control.BackColor) >= 4.5, $"{control.GetType().Name}: {control.ForeColor} on {control.BackColor}");
					}
				}
				Press(form, Keys.Escape);
				Assert.False(form.Visible);
			}, TimeSpan.FromMinutes(2));
		}

		private static void Press(FindSubtitlesForm form, Keys key)
		{
			var search = form.SearchTextBoxForTests;
			search.Focus();
			const int keyDown = 0x100;
			var message = Message.Create(search.Handle, keyDown, (nint)key, 0);
			if (!search.PreProcessMessage(ref message)) SendMessage(search.Handle, keyDown, (nint)key, 0);
			Application.DoEvents();
		}

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

		[Fact]
		public void ManyLines_AreFilteredWhenTheTypingPauses()
		{
			var lines = Enumerable.Range(0, SubtitleLineParser.MaxLines).Select(i => new SubtitleLine(i * 10L, $"Line {i}")).ToList();
			StaTestHelper.Run(() =>
			{
				var jumps = new List<long>();
				using var form = new FindSubtitlesForm(
					_ => Task.FromResult(new FindSubtitlesForm.Choice(new[] { new SubtitleSource("First", null, 2, "subrip") }, 0)),
					(_, _) => Task.FromResult(new SubtitleReading(new SubtitleLineList(lines, true), SubtitleProblem.None)),
					() => 0,
					jumps.Add,
					delayMs: 0,
					ThemeManager.GetThemeColors(UITheme.ModernDark));
				form.Show();
				Assert.True(WaitUntil(() => !form.IsReadingForTests, 60_000));
				Assert.False(form.TrackComboBoxForTests.Visible);
				Assert.EndsWith(UiStrings.Get("FindSubtitles_IsCut"), form.StatusLabelForTests.Text);
				form.SearchTextBoxForTests.Text = "Line 12345";
				Assert.Equal(lines.Count, form.ResultsListBoxForTests.Items.Count);
				Assert.True(WaitUntil(() => form.ResultsListBoxForTests.Items.Count == 11, 10_000), $"{form.ResultsListBoxForTests.Items.Count} lines");

				// Enter and the arrow keys do not wait for the pause.
				form.SearchTextBoxForTests.Text = "Line 54321";
				Press(form, Keys.Enter);
				Assert.Equal(new[] { 543_210L }, jumps);
				form.SearchTextBoxForTests.Text = "Line 6543";
				Press(form, Keys.Down);
				Press(form, Keys.Enter);
				Assert.Equal(654_300L, jumps[1]);
			}, TimeSpan.FromMinutes(3));
		}

		[Theory]
		[InlineData("mkv", "subrip")]
		[InlineData("mp4", "mov_text")]
		[Trait("Category", "Ffmpeg")]
		public void Jump_ShowsTheFirstPictureOfTheLine(string extension, string codec)
		{
			var clip = MakeClipWithTwoTracks(extension, codec, codec);
			// A third track, from a file next to the video.
			File.WriteAllText(Path.Combine(_dir, "film.fr.srt"), Srt(Tidy.Select(text => "FR " + text), firstMs: 2_150));
			var numbers = FrameNumbers(clip);
			WithPausedVideo(clip, (form, backend) =>
			{
				// As in the program, code goes on in the window's thread after an await. DoEvents ends that otherwise.
				WindowsFormsSynchronizationContext.AutoInstall = false;
				using var context = new WindowsFormsSynchronizationContext();
				SynchronizationContext.SetSynchronizationContext(context);
				form.ShowFindSubtitlesDialogForTests();
				var dialog = form.FindSubtitlesFormForTests!;
				Assert.True(WaitUntil(() => !dialog.IsReadingForTests, 30_000));
				Assert.Equal(backend.GetSubtitleTracks().Count(t => t.Id >= 0), dialog.TrackComboBoxForTests.Items.Count);
				Assert.Equal(3, dialog.TrackComboBoxForTests.Items.Count);
				var firstTexts = new List<string>();
				for (int track = 0; track < 3; track++)
				{
					Select(track);
					Assert.Equal(Tidy.Length, dialog.ResultsListBoxForTests.Items.Count);
					firstTexts.Add(dialog.ResultsListBoxForTests.Items[0]!.ToString()!);
				}
				Assert.Equal(new[] { "00:01  Where is the key?", "00:01  DE Where is the key?", "00:02  FR Where is the key?" }, firstTexts);

				foreach (var (track, line, delaySteps, wantedMs) in new[] { (1, 3, 0, 9_200L), (1, 0, 0, 1_700L), (0, 4, 3, 11_250L), (2, 1, 0, 4_650L) })
				{
					Jump(track, line, delaySteps, wantedMs);
				}

				// A rotation starts VLC again with the same video, and the list stays.
				StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(VideoRotation.Rotate90));
				StaTestHelper.WaitPumping(form.ApplyRotationForTestsAsync(VideoRotation.Rotate0));
				Assert.NotSame(backend, form.PlaybackBackendForTests);
				backend = form.PlaybackBackendForTests!;
				Assert.Same(dialog, form.FindSubtitlesFormForTests);
				Assert.True(WaitUntil(() => form.IsPausedPictureAlignedForTests, 20_000));
				Jump(1, 3, 0, 9_200);

				// The list goes with its video.
				StaTestHelper.WaitPumping(form.StopPlaybackForTestsAsync());
				Assert.True(WaitUntil(() => form.FindSubtitlesFormForTests == null, 5_000));

				void Jump(int track, int line, int delaySteps, long wantedMs)
				{
					Select(track);
					form.AdjustSubtitleDelayForTests(delaySteps);
					dialog.SearchTextBoxForTests.Text = Tidy[line];
					Assert.Single(dialog.ResultsListBoxForTests.Items);
					Assert.StartsWith(VideoFileInfo.FormatTime(wantedMs) + "  ", dialog.ResultsListBoxForTests.SelectedItem!.ToString());
					Assert.True(StaTestHelper.WaitPumping(dialog.OpenSelectedAsync()));
					int wanted = numbers[PlaceAt(numbers, wantedMs)];
					Assert.True(WaitUntil(() => form.IsPausedPictureAlignedForTests && ShownFrame(backend) == wanted, 20_000), $"picture {ShownFrame(backend)} instead of {wanted} for {wantedMs} ms");
					form.AdjustSubtitleDelayForTests(-delaySteps);
					dialog.SearchTextBoxForTests.Text = string.Empty;
				}

				void Select(int track)
				{
					if (dialog.TrackComboBoxForTests.SelectedIndex == track) return;
					dialog.TrackComboBoxForTests.SelectedIndex = track;
					Assert.True(WaitUntil(() => !dialog.IsReadingForTests, 30_000));
				}
			});
		}
	}
}
