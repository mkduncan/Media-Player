using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;
using static MediaPlayer.Tests.ClipChecks;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class SaveClip120Tests
	{
		private const string NumberedBars = "geq=lum='if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16)':cb=128:cr=128";
		private const double Frame = 1.0 / 30.0;

		private sealed record Line(double Start, double End, string Text);

		private static readonly Line[] Lines =
		{
			new(0.5, 5.0, "from before the clip"),
			new(5.5, 6.5, "in the clip"),
			new(7.0, 11.0, "until after the clip"),
			new(11.2, 11.8, "after the clip")
		};

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_clip120_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void DeleteDir(string dir)
		{
			try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
		}

		private static void RunFfmpeg(params string[] args)
		{
			var full = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostdin", "-xerror" };
			full.AddRange(args);
			FfmpegProcessRunner.RunFfmpegAsync(full, TimeSpan.FromMinutes(2), CancellationToken.None).GetAwaiter().GetResult();
		}

		private static void RunOnUiThread(Action action) => StaTestHelper.Run(() =>
		{
			WindowsFormsSynchronizationContext.AutoInstall = false;
			using var context = new WindowsFormsSynchronizationContext();
			SynchronizationContext.SetSynchronizationContext(context);
			action();
		});

		private static async Task<ClipToSave> PlanAsync(string source, long startMs, long endMs, bool exact = false)
		{
			var (plan, error) = await ClipExporter.PlanClipAsync(source, startMs, endMs, CancellationToken.None);
			Assert.True(plan != null, error);
			return new ClipToSave(plan!, exact);
		}

		/// <summary>
		/// 12 seconds with a number in each picture, a key frame every 2 seconds, B-frames, a cover picture, the subtitles of
		/// <see cref="Lines"/>, and two sound tracks of which the second is the one to be played.
		/// </summary>
		private static async Task<string> CreateSourceAsync(string dir, string extension, string videoCodec = "libx264", string subtitleCodec = "srt", int lines = 4)
		{
			static string Time(double seconds) => TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);
			var subtitles = Path.Combine(dir, "lines.srt");
			await File.WriteAllTextAsync(subtitles, string.Concat(Lines.Take(lines).Select((l, i) => $"{i + 1}\n{Time(l.Start)} --> {Time(l.End)}\n{l.Text}\n\n")));
			var cover = Path.Combine(dir, "front.jpg");
			RunFfmpeg("-f", "lavfi", "-i", "color=c=red:s=64x64:d=1", "-frames:v", "1", "-c:v", "mjpeg", "-pix_fmt", "yuvj420p", cover);
			var source = Path.Combine(dir, "film" + extension);
			var args = new List<string>
			{
				"-f", "lavfi", "-i", "color=c=black:s=160x120:r=30:d=12",
				"-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12",
				"-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=12",
				"-i", subtitles
			};
			if (extension == ".mp4") args.AddRange(new[] { "-i", cover });
			args.AddRange(new[] { "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-filter:v:0", NumberedBars, "-c:v:0", videoCodec, "-preset", "veryfast", "-g", "60", "-pix_fmt:v:0", "yuv420p" });
			args.AddRange(videoCodec == "libx265"
				? new[] { "-x265-params", "log-level=none:open-gop=0:bframes=3:scenecut=0:keyint=60:min-keyint=60" }
				: new[] { "-bf", "2", "-sc_threshold", "0" });
			args.AddRange(new[] { "-c:a", "aac", "-c:s", subtitleCodec, "-disposition:a:0", "0", "-disposition:a:1", "default" });
			args.AddRange(extension == ".mp4"
				? new[] { "-map", "4:v", "-c:v:1", "copy", "-disposition:v:1", "attached_pic" }
				: new[] { "-attach", cover, "-metadata:s:t", "mimetype=image/jpeg", "-metadata:s:t", "filename=cover.jpg" });
			args.Add(source);
			RunFfmpeg(args.ToArray());
			return source;
		}

		/// <summary>The packets of a source with the times that the program shows. Sound can begin before the first picture.</summary>
		private static async Task<List<Packet>> ReadSourceAsync(string source, string track)
		{
			double origin = (await FfmpegProcessRunner.AnalyseMediaAsync(source, CancellationToken.None)).StartTimeSeconds;
			return ReadPackets(source, track).ConvertAll(p => p with { Pts = p.Pts - origin, Dts = p.Dts - origin });
		}

		/// <summary>
		/// The lines that are on the screen from <paramref name="start"/> to <paramref name="end"/>, moved by <paramref name="by"/>.
		/// The first picture of the source is at <paramref name="sourceBegins"/>, and its lines are as much later.
		/// </summary>
		private static IEnumerable<Line> LinesOf(double sourceBegins, double start, double end, double by) => Lines
			.Select(l => new Line(l.Start + sourceBegins, l.End + sourceBegins, l.Text))
			.Where(l => l.End > start + 0.001 && l.Start < end - 0.001)
			.Select(l => new Line(Math.Max(l.Start, start) + by, Math.Min(l.End, end) + by, l.Text));

		private static async Task AssertLinesAsync(string label, IReadOnlyList<Line> wanted, string file)
		{
			// An MP4 file has an empty subtitle of two bytes wherever there is none.
			var got = ReadPackets(file, "s:0").Where(p => Path.GetExtension(file) != ".mp4" || p.Size > 2).ToList();
			var all = string.Join(", ", got.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Pts:F3}+{p.Duration:F3}")));
			Assert.True(got.Count == wanted.Count, $"{label}: {got.Count} subtitles instead of {wanted.Count}: {all}");
			for (int i = 0; i < wanted.Count; i++)
			{
				Assert.True(
					Math.Abs(got[i].Pts - wanted[i].Start) <= 0.04 && Math.Abs(got[i].Pts + got[i].Duration - wanted[i].End) <= 0.05,
					string.Create(CultureInfo.InvariantCulture, $"{label}: subtitle {i + 1} is not at {wanted[i].Start:F3} to {wanted[i].End:F3}: {all}"));
			}
			var text = file + ".srt";
			RunFfmpeg("-i", file, "-map", "0:s:0", text);
			var lines = await File.ReadAllTextAsync(text);
			int at = 0;
			foreach (var line in wanted)
			{
				at = lines.IndexOf(line.Text, at, StringComparison.Ordinal);
				Assert.True(at >= 0, $"{label}: \"{line.Text}\" is missing or not in its place:\n{lines}");
				at++;
			}
		}

		[Theory]
		[InlineData(".mp4", "mov_text", ".mp4")]
		[InlineData(".mp4", "mov_text", ".mkv")]
		[InlineData(".mkv", "srt", ".mkv")]
		[InlineData(".mkv", "ass", ".mkv")]
		[Trait("Category", "Ffmpeg")]
		public async Task ASubtitleOnTheScreenAtA_BeginsWithTheClip(string sourceExtension, string subtitleCodec, string clipExtension)
		{
			var dir = CreateTempDir("screen");
			try
			{
				var source = await CreateSourceAsync(dir, sourceExtension, subtitleCodec: subtitleCodec);
				double sourceBegins = (await ReadSourceAsync(source, "V:0")).Min(p => p.Pts);
				foreach (var exact in new[] { false, true })
				{
					var label = $"{subtitleCodec} to {clipExtension}, {(exact ? "exact" : "copied")}";
					var clip = Path.Combine(dir, (exact ? "exact" : "copied") + clipExtension);
					var result = await ClipExporter.ExportAsync(source, clip, 3_200, 8_000, exact, CancellationToken.None);
					Assert.True(result.Succeeded, $"{label}: {result.Message} ({ClipExporter.LastVerifyDetailsForTests})");

					double start = exact ? 3.2 : 2.0 + sourceBegins;
					double begins = ReadPackets(clip, "V:0").Min(p => p.Pts);
					await AssertLinesAsync(label, LinesOf(sourceBegins, start, 8.0, begins - start).ToList(), clip);
				}
				Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "mp-subtitles-*"));
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Theory]
		[InlineData(".mp4", "mov_text", ".mp4")]
		[InlineData(".mp4", "mov_text", ".mkv")]
		[InlineData(".mkv", "srt", ".mkv")]
		[InlineData(".mkv", "ass", ".mkv")]
		[Trait("Category", "Ffmpeg")]
		public async Task AClipWithoutSubtitles_IsSavedAndKeepsTheirTrack(string sourceExtension, string subtitleCodec, string clipExtension)
		{
			var dir = CreateTempDir("silent");
			try
			{
				var source = await CreateSourceAsync(dir, sourceExtension, subtitleCodec: subtitleCodec, lines: 2);
				var label = $"{subtitleCodec} to {clipExtension}";
				var clip = Path.Combine(dir, "clip" + clipExtension);
				var saved = await ClipExporter.ExportAsync(source, clip, 8_100, 9_900, false, CancellationToken.None);
				Assert.True(saved.Succeeded, $"{label}: {saved.Message} ({ClipExporter.LastVerifyDetailsForTests})");
				await AssertLinesAsync(label, Array.Empty<Line>(), clip);

				var clips = new[] { await PlanAsync(source, 8_100, 9_900), await PlanAsync(source, 6_100, 7_900) };
				var file = Path.Combine(dir, "joined" + clipExtension);
				var joined = await ClipJoiner.ExportAsync(clips, file, null, CancellationToken.None);
				Assert.True(joined.Succeeded, $"{label}, joined: {joined.Message} ({ClipExporter.LastVerifyDetailsForTests})");
				var got = Assert.Single(ReadPackets(file, "s:0"), p => clipExtension != ".mp4" || p.Size > 2);
				Assert.InRange(got.Duration, 0.45, 0.55);
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		/// <summary>The number that <see cref="NumberedBars"/> has drawn into each picture, in the order in which they are shown.</summary>
		private static List<int> ReadPictureNumbers(string file)
		{
			var gray = file + ".gray";
			RunFfmpeg("-i", file, "-map", "0:V:0", "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", "gray", gray);
			var bytes = File.ReadAllBytes(gray);
			var numbers = new List<int>();
			for (int row = 160 * 60; row < bytes.Length; row += 160 * 120)
			{
				int number = 0;
				for (int bit = 0; bit < 10; bit++)
				{
					if (bytes[row + (bit * 16) + 8] > 128) number |= 1 << bit;
				}
				numbers.Add(number);
			}
			return numbers;
		}

		private static List<(double Start, double End, string Title)> ReadChapters(string file)
		{
			var result = FfmpegProcessRunner.RunAsync(
				FfmpegBinaryResolver.GetFfprobePath()!,
				new[] { "-v", "error", "-show_chapters", "-of", "json", file },
				TimeSpan.FromMinutes(1),
				CancellationToken.None).GetAwaiter().GetResult();
			using var doc = JsonDocument.Parse(result.StandardOutput);
			return doc.RootElement.GetProperty("chapters").EnumerateArray().Select(c => (
				double.Parse(c.GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture),
				double.Parse(c.GetProperty("end_time").GetString()!, CultureInfo.InvariantCulture),
				c.GetProperty("tags").GetProperty("title").GetString()!)).ToList();
		}

		private static async Task AssertJoinedAsync(string label, string source, IReadOnlyList<ClipToSave> clips, string file)
		{
			RunFfmpeg("-i", file, "-map", "0:V", "-map", "0:a", "-f", "null", "-");
			bool encoded = ClipJoiner.ModeFor(clips) != ClipJoinMode.Copied;
			var times = ReadPackets(file, "V:0").Select(p => p.Pts).Order().ToList();
			var numbers = ReadPictureNumbers(file);
			Assert.True(times.Count == numbers.Count, $"{label}: {times.Count} packets and {numbers.Count} pictures");
			var original = await ReadSourceAsync(source, "V:0");
			double sourceBegins = original.Min(p => p.Pts);
			double latest = original.Max(p => p.Pts - p.Dts);

			// The pictures of each range, all of them and in their order.
			var ranges = new List<(int First, int Count, double Start, double End, double By)>();
			int at = 0;
			foreach (var clip in clips)
			{
				double start = (encoded ? clip.Plan.RequestedStartMs : clip.Plan.ActualStartMs) / 1000.0, end = clip.Plan.RequestedEndMs / 1000.0;
				int first = (int)Math.Ceiling(((start - sourceBegins) / Frame) - 0.1), last = (int)Math.Ceiling(((end - sourceBegins) / Frame) - 0.1) - 1;
				int count = 0;
				while (at + count < numbers.Count && numbers[at + count] == first + count) count++;
				var seen = string.Join(' ', numbers.Skip(Math.Max(0, at - 3)).Take(count + 6));
				Assert.True(first + count - 1 >= last, $"{label}: the range from picture {first} to {last} is not whole: {seen}");
				Assert.True(first + count - 1 <= last + (encoded ? 0 : Math.Ceiling(latest / Frame)), $"{label}: the range from picture {first} to {last} is too long: {seen}");
				start = sourceBegins + (first * Frame);
				ranges.Add((at, count, start, start + (count * Frame), times[at] - start));
				at += count;
			}
			Assert.True(at == numbers.Count, $"{label}: {numbers.Count - at} pictures too many: {string.Join(' ', numbers.Skip(at))}");
			for (int i = 1; i < times.Count; i++)
			{
				double step = times[i] - times[i - 1];
				bool seam = ranges.Any(r => r.First == i);
				Assert.True(step > Frame - 0.002 && step < (seam ? 0.1 : Frame + 0.002), $"{label}: picture {i} comes {step * 1000.0:F0} ms after the one before{(seam ? " at a seam" : string.Empty)}");
			}

			// Each sound packet is one of the original's that belongs to these pictures, at the same distance from them.
			foreach (var track in new[] { "a:0", "a:1" })
			{
				var sound = await ReadSourceAsync(source, track);
				var joined = ReadPackets(file, track);
				double length = sound.Max(p => p.Duration);
				int packet = 0;
				double worst = 0.0;
				for (int i = 0; i < ranges.Count; i++)
				{
					var (_, _, start, end, by) = ranges[i];
					double next = i + 1 < ranges.Count ? times[ranges[i + 1].First] : double.PositiveInfinity;
					int before = packet;
					for (; packet < joined.Count && joined[packet].Pts < next - (length / 2.0); packet++)
					{
						double wanted = joined[packet].Pts - by;
						var same = sound.Where(p => p.Hash == joined[packet].Hash).Select(p => Math.Abs(p.Pts - wanted)).DefaultIfEmpty(double.PositiveInfinity).Min();
						worst = Math.Max(worst, same);
						Assert.True(same <= 0.04, $"{label}, {track}: packet {packet} at {joined[packet].Pts:F3} s is {same * 1000.0:F0} ms away from its pictures (range {i + 1})");
					}
					int least = (int)((Math.Min(end, clips[i].Plan.RequestedEndMs / 1000.0) - start) / length) - 2;
					Assert.True(packet - before >= least, $"{label}, {track}: {packet - before} sound packets instead of {least} in range {i + 1}");
				}
				Assert.True(packet == joined.Count, $"{label}, {track}: sound without pictures");
			}

			await AssertLinesAsync(
				label,
				clips.SelectMany((clip, i) => LinesOf(sourceBegins, ranges[i].Start, encoded ? clip.Plan.RequestedEndMs / 1000.0 : ranges[i].End, ranges[i].By)).ToList(),
				file);

			var chapters = ReadChapters(file);
			Assert.Equal(
				clips.Select(c => UiStrings.Format("SaveClip_ChapterTitle", GoToTimeHelper.FormatTime(encoded ? c.Plan.RequestedStartMs : c.Plan.ActualStartMs), GoToTimeHelper.FormatTime(c.Plan.RequestedEndMs))),
				chapters.Select(c => c.Title));
			for (int i = 0; i < ranges.Count; i++) Assert.InRange(chapters[i].Start - times[ranges[i].First], -0.05, 0.05);

			var streams = (await FfmpegProcessRunner.AnalyseMediaAsync(file, CancellationToken.None)).Streams;
			Assert.Equal(1, streams.Count(s => s.IsAttachedPicture));
			Assert.Equal(new[] { false, true }, streams.Where(s => s.Type == "audio").Select(s => s.Disposition.Split('+').Contains("default")));
		}

		[Theory]
		[InlineData(".mp4", "libx264", "mov_text", ".mp4", false)]
		[InlineData(".mp4", "libx264", "mov_text", ".mkv", true)]
		[InlineData(".mkv", "libx264", "ass", ".mkv", false)]
		[InlineData(".mkv", "libx265", "srt", ".mkv", false)]
		[InlineData(".mp4", "libx265", "mov_text", ".mp4", false)]
		[InlineData(".mp4", "libx265", "mov_text", ".mp4", true)]
		[Trait("Category", "Ffmpeg")]
		public async Task ThreeRanges_BecomeOneFile(string sourceExtension, string videoCodec, string subtitleCodec, string extension, bool exact)
		{
			var dir = CreateTempDir("join");
			try
			{
				var source = await CreateSourceAsync(dir, sourceExtension, videoCodec, subtitleCodec);
				var clips = new List<ClipToSave>
				{
					await PlanAsync(source, 2_300, 3_700),
					await PlanAsync(source, 8_100, 9_900, exact),
					await PlanAsync(source, 4_500, 7_500)
				};
				var wanted = clips.ToList();
				Assert.Equal(exact ? ClipJoinMode.EncodedForExactStart : ClipJoinMode.Copied, ClipJoiner.ModeFor(clips));

				var saved = Path.Combine(dir, "it's saved");
				Directory.CreateDirectory(saved);
				var file = Path.Combine(saved, "film's clips" + extension);
				var steps = new List<int>();
				RunOnUiThread(() =>
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(dir, "data"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					var result = StaTestHelper.WaitPumping(form.JoinClipsForTestsAsync(clips, file, new Progress<ClipListProgress>(p => steps.Add(p.Number))), TimeSpan.FromMinutes(2));
					Application.DoEvents();
					Assert.True(result.Succeeded, $"{result.Message} ({ClipExporter.LastVerifyDetailsForTests})");
					Assert.Equal(UiStrings.Format("Status_SaveClipJoined", 3, Path.GetFileName(file)), form.StatusLabelForTests.Text);
				});
				Assert.Empty(clips);
				Assert.Equal(new[] { 1, 2, 3, 4 }, steps.Distinct());
				Assert.Equal(new[] { file }, Directory.GetFiles(saved));
				await AssertJoinedAsync($"{videoCodec} in {sourceExtension} to {extension}, {(exact ? "exact" : "copied")}", source, wanted, file);
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task JoiningCanceled_LeavesTheOldFileAndNothingElse()
		{
			var dir = CreateTempDir("cancel");
			try
			{
				var source = Path.Combine(dir, "long.mp4");
				RunFfmpeg("-f", "lavfi", "-i", "testsrc=size=640x360:rate=30:duration=40", "-c:v", "libx264", "-preset", "ultrafast", "-g", "60", "-pix_fmt", "yuv420p", source);
				var clips = new List<ClipToSave>
				{
					await PlanAsync(source, 1_000, 3_000, exact: true),
					await PlanAsync(source, 1_000, 39_000)
				};
				var left = clips.ToList();
				var saved = Path.Combine(dir, "saved");
				Directory.CreateDirectory(saved);
				var file = Path.Combine(saved, "long_clips.mp4");
				File.WriteAllText(file, "old");
				RunOnUiThread(() =>
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(dir, "data"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					var save = form.JoinClipsForTestsAsync(clips, file, new Progress<ClipListProgress>());
					while (!save.IsCompleted && Directory.GetFiles(saved, "*.2.mkv").Length == 0)
					{
						Application.DoEvents();
						Thread.Sleep(5);
					}
					Assert.False(save.IsCompleted, "The second part was finished before it could be canceled.");
					form.CancelClipExportForTests();
					var result = StaTestHelper.WaitPumping(save, TimeSpan.FromMinutes(1));
					Assert.False(result.Succeeded);
					Assert.Equal(UiStrings.Get("Status_SaveClipCanceled"), result.Message);
				});
				Assert.Equal(new[] { file }, Directory.GetFiles(saved));
				Assert.Equal("old", File.ReadAllText(file));
				Assert.Equal(left, clips);
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task Joining_RefusesTheSourceItselfAndAFileThatWasNotLookedAt()
		{
			var dir = CreateTempDir("refused");
			try
			{
				var source = Path.Combine(dir, "short.mp4");
				RunFfmpeg("-f", "lavfi", "-i", "testsrc=size=160x120:rate=30:duration=4", "-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-pix_fmt", "yuv420p", source);
				var clip = await PlanAsync(source, 1_000, 2_000);
				var before = File.ReadAllBytes(source);

				var same = await ClipJoiner.ExportAsync(new[] { clip, clip }, source, null, CancellationToken.None);
				Assert.Equal(new ClipListResult(false, 0, UiStrings.Get("Status_SaveClipSameFile")), same);
				var unknown = clip with { Plan = clip.Plan with { Probe = null } };
				var refused = await ClipJoiner.ExportAsync(new[] { unknown, unknown }, Path.Combine(dir, "out.mp4"), null, CancellationToken.None);
				Assert.Equal(new ClipListResult(false, 0, UiStrings.Get("Status_SaveClipJoinNeedsFfprobe")), refused);
				Assert.Equal(new[] { source }, Directory.GetFiles(dir));
				Assert.Equal(before, File.ReadAllBytes(source));
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Theory]
		[InlineData(0.5, 1.0)]
		[InlineData(3.0, 4.0)] // Picture 3 is decoded before 1 and 2.
		[InlineData(4.0, 4.0)]
		[InlineData(4.5, 7.0)]
		[InlineData(9.0, 9.0)]
		public void FindEndOfCopy_CutsWhereNoPictureIsMissingOrTooMany(double end, double wanted) =>
			Assert.Equal(wanted, ClipExporter.FindEndOfCopy(new[] { 0.0, 3.0, 1.0, 2.0, 6.0, 4.0, 5.0 }, end, 1.0), 6);

		private static ClipToSave Sample(long startMs, bool exact = false, bool canFollow = true) => new(
			new ClipKeyframePlan(
				SourceFilePath: @"C:\Videos\sample.avi",
				RequestedStartMs: startMs,
				RequestedEndMs: startMs + 5_000,
				ActualStartMs: startMs - 500,
				ActualStartSeconds: (startMs - 500) / 1000.0,
				FrameDurationMs: 40.0,
				HasExactKeyframeInfo: true,
				OutputExtension: ".mkv",
				ContainerChanged: true,
				Probe: null,
				CanFollowAnotherCopy: canFollow),
			exact);

		[Fact]
		public void SaveClipDialog_OrdersTheListAndSavesItAsOneFile()
		{
			Assert.Equal(@"C:\Videos\sample_clips.mkv", ClipJoiner.BuildDefaultOutputPath(@"C:\Videos\sample.avi"));
			RunOnUiThread(() =>
			{
				var clips = new List<ClipToSave> { Sample(10_000) };
				var (first, second, third) = (clips[0], Sample(20_000), Sample(30_000, exact: true));
				bool? asOneFile = null;
				IProgress<ClipListProgress>? progress = null;
				var done = new TaskCompletionSource<ClipListResult?>();
				using var dialog = new SaveClipForm(
					second.Plan,
					clips,
					ThemeManager.GetThemeColors(UITheme.ModernDark),
					(_, _) => Task.FromResult<ClipExportResult?>(null),
					(joins, p) => { asOneFile = joins; progress = p; return done.Task; },
					() => { });
				dialog.Show();
				Application.DoEvents();
				var join = dialog.JoinCheckBoxForTests;
				var list = dialog.ClipListForTests;
				void Press(Keys keys) => typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(list, new object[] { new KeyEventArgs(keys) });
				Assert.False(join.Enabled);
				Assert.False(dialog.MoveUpButtonForTests.Enabled);
				Assert.False(dialog.MoveDownButtonForTests.Enabled);

				dialog.AddButtonForTests.PerformClick();
				Assert.True(join.Enabled);
				Assert.Equal(UiStrings.Get("SaveClip_EachItsFile"), dialog.JoinInfoLabelForTests.Text);
				join.Checked = true;
				Assert.Equal(UiStrings.Get("SaveClip_JoinCopied"), dialog.JoinInfoLabelForTests.Text);

				list.SelectedIndex = 1;
				Assert.False(dialog.MoveDownButtonForTests.Enabled);
				dialog.MoveUpButtonForTests.Focus();
				dialog.MoveUpButtonForTests.PerformClick();
				Assert.Equal(new[] { second, first }, clips);
				Assert.Equal(clips.Select(SaveClipForm.FormatListItem), list.Items.Cast<string>());
				Assert.Equal(0, list.SelectedIndex);
				Assert.Equal(UiStrings.Format("SaveClip_MovedUp", 1, 2), dialog.StatusLabelForTests.Text);
				Assert.Same(list, dialog.ActiveControl);
				Press(Keys.Alt | Keys.Up);
				Assert.Equal(new[] { second, first }, clips);
				Press(Keys.Alt | Keys.Down);
				Assert.Equal(new[] { first, second }, clips);
				Assert.Equal(UiStrings.Format("SaveClip_MovedDown", 2, 2), dialog.StatusLabelForTests.Text);

				dialog.ExactStartCheckBoxForTests.Checked = true;
				dialog.AddButtonForTests.PerformClick();
				Assert.Equal(UiStrings.Get("SaveClip_JoinEncodedExact"), dialog.JoinInfoLabelForTests.Text);
				Press(Keys.Delete);
				Assert.Equal(UiStrings.Get("SaveClip_JoinCopied"), dialog.JoinInfoLabelForTests.Text);

				var save = dialog.StartSaveAllAsync();
				Assert.True(asOneFile);
				Assert.False(join.Enabled);
				progress!.Report(new ClipListProgress(3, 2, 50));
				Application.DoEvents();
				Assert.Equal(83, dialog.ProgressBarForTests.Value);
				Assert.Equal(UiStrings.Format("Status_SaveClipJoinProgress", 50), dialog.StatusLabelForTests.Text);
				clips.Clear();
				done.SetResult(new ClipListResult(true, 2, "one file"));
				StaTestHelper.WaitPumping(save);

				Assert.Equal(ClipJoinMode.Copied, ClipJoiner.ModeFor(new[] { first, second }));
				Assert.Equal(ClipJoinMode.EncodedForExactStart, ClipJoiner.ModeFor(new[] { first, third, Sample(40_000, canFollow: false) }));
				Assert.Equal(ClipJoinMode.EncodedForVideo, ClipJoiner.ModeFor(new[] { first, Sample(40_000, canFollow: false) }));
			});
		}
	}
}
