using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class SaveClip119Tests
	{
		private const string NumberedBars = "geq=lum='if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16)':cb=128:cr=128";

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_clip119_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void DeleteDir(string dir)
		{
			try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
		}

		private static void RunFfmpeg(params string[] args)
		{
			var full = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostdin" };
			full.AddRange(args);
			FfmpegProcessRunner.RunFfmpegAsync(full, TimeSpan.FromMinutes(2), CancellationToken.None).GetAwaiter().GetResult();
		}

		/// <summary>10 seconds with a key frame every 2, B-frames, two sound tracks, four subtitles and a cover picture.</summary>
		private static async Task<(string Mp4, string Cover)> CreateSourceAsync(string dir)
		{
			var subtitles = Path.Combine(dir, "lines.srt");
			await File.WriteAllTextAsync(subtitles, string.Join("\n",
				"1\n00:00:00,500 --> 00:00:01,500\nbefore the clip\n",
				"2\n00:00:03,500 --> 00:00:04,500\nfirst in the clip\n",
				"3\n00:00:05,000 --> 00:00:06,000\nsecond in the clip\n",
				"4\n00:00:08,000 --> 00:00:09,000\nafter the clip\n",
				string.Empty));
			var cover = Path.Combine(dir, "front.jpg");
			RunFfmpeg("-f", "lavfi", "-i", "color=c=red:s=64x64:d=1", "-frames:v", "1", "-c:v", "mjpeg", "-pix_fmt", "yuvj420p", cover);
			var source = Path.Combine(dir, "film.mp4");
			RunFfmpeg(
				"-f", "lavfi", "-i", "color=c=black:s=160x120:r=30:d=10",
				"-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=10",
				"-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=10",
				"-i", subtitles, "-i", cover,
				"-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:v",
				"-filter:v:0", NumberedBars,
				"-c:v:0", "libx264", "-preset", "veryfast", "-g", "60", "-bf", "2", "-sc_threshold", "0", "-pix_fmt:v:0", "yuv420p",
				"-c:a", "aac", "-c:s", "mov_text", "-c:v:1", "copy", "-disposition:v:1", "attached_pic",
				"-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=fra", "-metadata:s:s:0", "language=eng",
				source);
			return (source, cover);
		}

		private static async Task AssertHasAllStreamsAsync(string file, string coverHash, string label)
		{
			// The chapters of an MP4 file are a data track.
			var streams = (await FfmpegProcessRunner.AnalyseMediaAsync(file, CancellationToken.None)).Streams.Where(s => s.Type != "data").ToList();
			string Listed() => $"{label}: {string.Join(", ", streams.Select(s => $"{s.Type} {s.Codec}{(s.IsAttachedPicture ? " cover" : string.Empty)}"))}";
			Assert.True(streams.Count(s => s.Type == "video" && !s.IsAttachedPicture) == 1, Listed());
			Assert.True(streams.Count(s => s.IsAttachedPicture) == 1, Listed());
			Assert.True(streams.Count(s => s.Type == "audio") == 2, Listed());
			Assert.True(streams.Count(s => s.Type == "subtitle") == 1, Listed());
			Assert.True(streams.Count == 5, Listed());
			Assert.Equal(Path.GetExtension(file) == ".mkv" ? "subrip" : "mov_text", streams.Single(s => s.Type == "subtitle").Codec);
			Assert.Equal(coverHash, ClipChecks.ReadPackets(file, streams.Single(s => s.IsAttachedPicture).Index.ToString(CultureInfo.InvariantCulture)).Single().Hash);
		}

		private static async Task<string> ReadSubtitlesAsync(string dir, string file)
		{
			var text = Path.Combine(dir, "text.srt");
			RunFfmpeg("-i", file, "-map", "0:s:0", text);
			return await File.ReadAllTextAsync(text);
		}

		private static async Task AssertKeepsEverythingAsync(string dir, string source, string coverHash, string extension, bool exact)
		{
			const long aMs = 3_200, bMs = 7_500;
			var label = $"{Path.GetExtension(source)} to {extension}, {(exact ? "exact" : "copied")}";
			var clip = Path.Combine(dir, $"{Path.GetExtension(source)[1..]}_{(exact ? "exact" : "copied")}{extension}");
			var result = await ClipExporter.ExportAsync(source, clip, aMs, bMs, exact, CancellationToken.None);
			Assert.True(result.Succeeded, $"{label}: {result.Message} ({ClipExporter.LastVerifyDetailsForTests})");
			RunFfmpeg("-i", clip, "-map", "0:V", "-map", "0:a", "-f", "null", "-");

			await AssertHasAllStreamsAsync(clip, coverHash, label);

			// A key frame is every 60 pictures. FFmpeg 7 writes a Matroska file 21 ms late when its sound begins before 0.
			var original = ClipChecks.ReadPackets(source, "V:0");
			double start = exact ? aMs / 1000.0 : original[60].Pts, end = bMs / 1000.0;
			var pictures = ClipChecks.ReadPackets(clip, "V:0");
			var video = exact ? ClipChecks.ExactVideo(original, pictures, start, end) : ClipChecks.CopiedVideo(original, pictures, start, end);
			Assert.True(video is null, $"{label}: {video}");
			double offset = original.Where(p => p.Pts >= start - 0.002).Min(p => p.Pts) - pictures.Min(p => p.Pts);
			foreach (var track in new[] { "a:0", "a:1" })
			{
				var wrong = ClipChecks.CopiedSound(ClipChecks.ReadPackets(source, track), ClipChecks.ReadPackets(clip, track), start, end, offset);
				Assert.True(wrong is null, $"{label}, {track}: {wrong}");
			}
			var missing = ClipChecks.Subtitles(ClipChecks.ReadPackets(source, "s:0"), ClipChecks.ReadPackets(clip, "s:0"), start, end, offset);
			Assert.True(missing is null, $"{label}: {missing}");
			var lines = await ReadSubtitlesAsync(dir, clip);
			Assert.Contains("first in the clip", lines, StringComparison.Ordinal);
			Assert.Contains("second in the clip", lines, StringComparison.Ordinal);
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportAsync_TwoSoundTracksTextSubtitlesAndCover_AreKeptInMp4AndMatroska()
		{
			var dir = CreateTempDir("everything");
			try
			{
				var (mp4, cover) = await CreateSourceAsync(dir);
				var coverHash = ClipChecks.ReadPackets(cover, "v:0").Single().Hash;
				await AssertKeepsEverythingAsync(dir, mp4, coverHash, ".mp4", exact: false);
				await AssertKeepsEverythingAsync(dir, mp4, coverHash, ".mp4", exact: true);
				await AssertKeepsEverythingAsync(dir, mp4, coverHash, ".mkv", exact: false);
				await AssertKeepsEverythingAsync(dir, mp4, coverHash, ".mkv", exact: true);

				// A Matroska file has its cover as an attachment with a name, which stays.
				var mkv = Path.Combine(dir, "film.mkv");
				RunFfmpeg(
					"-i", mp4, "-map", "0:V", "-map", "0:a", "-map", "0:s", "-c", "copy", "-c:s", "srt",
					"-attach", cover, "-metadata:s:t", "mimetype=image/jpeg", "-metadata:s:t", "filename=front of the box.jpg",
					mkv);
				await AssertKeepsEverythingAsync(dir, mkv, coverHash, ".mkv", exact: false);
				await AssertKeepsEverythingAsync(dir, mkv, coverHash, ".mkv", exact: true);
				var clip = await FfmpegProcessRunner.AnalyseMediaAsync(Path.Combine(dir, "mkv_copied.mkv"), CancellationToken.None);
				Assert.Equal("front of the box.jpg", clip.Streams.Single(s => s.IsAttachedPicture).FileName);
				Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "mp-cover-*"));
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportAsync_ExactStartWithoutFfprobe_EncodesEveryVideoTrackAndNoCover()
		{
			var dir = CreateTempDir("noprobe");
			try
			{
				var (mp4, cover) = await CreateSourceAsync(dir);
				var source = Path.Combine(dir, "two angles.mp4");
				RunFfmpeg("-i", mp4, "-i", cover, "-map", "0:V", "-map", "0:V", "-map", "0:a:0", "-map", "1:v", "-c", "copy", "-disposition:v:2", "attached_pic", source);
				const long aMs = 3_200, bMs = 7_500;
				var (plan, error) = await ClipExporter.PlanClipAsync(source, aMs, bMs, CancellationToken.None);
				Assert.True(plan != null, error);
				var clip = Path.Combine(dir, "clip.mp4");
				var result = await ClipExporter.ExportAsync(source, clip, aMs, bMs, exactStart: true, CancellationToken.None, existingPlan: plan with { Probe = null });
				Assert.True(result.Succeeded, $"{result.Message} ({ClipExporter.LastVerifyDetailsForTests})");

				var streams = (await FfmpegProcessRunner.AnalyseMediaAsync(clip, CancellationToken.None)).Streams;
				Assert.Equal(new[] { "video", "video", "audio" }, streams.Select(s => s.Type));
				foreach (var track in new[] { "v:0", "v:1" })
				{
					var wrong = ClipChecks.ExactVideo(ClipChecks.ReadPackets(source, track), ClipChecks.ReadPackets(clip, track), aMs / 1000.0, bMs / 1000.0);
					Assert.True(wrong is null, $"{track}: {wrong}");
				}
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task BookmarkChapterExport_TwoSoundTracksTextSubtitlesAndCover_AreKeptInMp4AndMatroska()
		{
			var dir = CreateTempDir("chapters");
			try
			{
				var (mp4, cover) = await CreateSourceAsync(dir);
				var coverHash = ClipChecks.ReadPackets(cover, "v:0").Single().Hash;
				var original = ClipChecks.ReadPackets(mp4, "V:0");
				var bookmarks = new[]
				{
					new VideoBookmark(1, mp4, "One", 2_000, string.Empty),
					new VideoBookmark(2, mp4, "Two", 5_000, string.Empty)
				};
				foreach (var extension in new[] { ".mp4", ".mkv" })
				{
					var copy = Path.Combine(dir, "with chapters" + extension);
					var result = await BookmarkChapterExporter.ExportAsync(mp4, copy, bookmarks, 10_000, CancellationToken.None);
					Assert.True(result.Succeeded, $"{extension}: {result.Message}");
					await AssertHasAllStreamsAsync(copy, coverHash, extension);
					var pictures = ClipChecks.ReadPackets(copy, "V:0");
					Assert.Equal(original.Select(p => p.Hash), pictures.Select(p => p.Hash));
					var chapters = (await FfmpegProcessRunner.RunAsync(
						FfmpegBinaryResolver.GetFfprobePath()!,
						new[] { "-v", "error", "-show_entries", "chapter_tags=title", "-of", "csv=p=0", copy },
						TimeSpan.FromMinutes(1),
						CancellationToken.None)).StandardOutput;
					Assert.Contains("One", chapters, StringComparison.Ordinal);
					Assert.Contains("Two", chapters, StringComparison.Ordinal);
					var missing = ClipChecks.Subtitles(
						ClipChecks.ReadPackets(mp4, "s:0"), ClipChecks.ReadPackets(copy, "s:0"), 0.0, 10.0, original.Min(p => p.Pts) - pictures.Min(p => p.Pts));
					Assert.True(missing is null, $"{extension}: {missing}");
					var lines = await ReadSubtitlesAsync(dir, copy);
					Assert.Contains("before the clip", lines, StringComparison.Ordinal);
					Assert.Contains("after the clip", lines, StringComparison.Ordinal);
				}
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task VerifyFirstPicture_RefusesAClipThatBeginsTenFramesLate_ButNotAStillScene()
		{
			var dir = CreateTempDir("verify");
			try
			{
				// A slow wave: ten frames apart, the pictures differ by about 8 of 255, less than the fixed limit of 18.
				var slow = Path.Combine(dir, "slow.mp4");
				RunFfmpeg(
					"-f", "lavfi", "-i", "color=c=black:s=160x120:r=30:d=6",
					"-vf", "geq=lum='120+20*sin((X+N)/16)':cb=128:cr=128",
					"-c:v", "libx264", "-preset", "veryfast", "-g", "30", "-pix_fmt", "yuv420p", slow);
				var still = Path.Combine(dir, "still.mp4");
				RunFfmpeg(
					"-f", "lavfi", "-i", "color=c=gray:s=160x120:r=30:d=6",
					"-c:v", "libx264", "-preset", "veryfast", "-g", "30", "-pix_fmt", "yuv420p", still);

				async Task<(bool Matched, string Details)> CheckAsync(string source, double clipBegins)
				{
					var clip = Path.Combine(dir, "clip.mp4");
					RunFfmpeg(
						"-ss", clipBegins.ToString("F6", CultureInfo.InvariantCulture), "-i", source, "-t", "1",
						"-c:v", "libx264", "-crf", "18", "-preset", "fast", clip);
					return await ClipExporter.VerifyFirstPictureAsync(
						FfmpegBinaryResolver.GetFfmpegPath()!, source, clip, expectedStartMs: 2_000, frameDurationMs: 1000.0 / 30.0, CancellationToken.None);
				}

				var right = await CheckAsync(slow, 2.0);
				Assert.True(right.Matched, right.Details);
				foreach (var frames in new[] { -10, 10 })
				{
					var wrong = await CheckAsync(slow, 2.0 + frames / 30.0);
					Assert.False(wrong.Matched, $"{frames} frames: {wrong.Details}");
				}
				var alike = await CheckAsync(still, 2.0 + 10.0 / 30.0);
				Assert.True(alike.Matched, alike.Details);
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		/// <summary>As in the program, code goes on in the window's thread after an <c>await</c>. DoEvents ends that otherwise.</summary>
		private static void RunOnUiThread(Action action) => StaTestHelper.Run(() =>
		{
			WindowsFormsSynchronizationContext.AutoInstall = false;
			using var context = new WindowsFormsSynchronizationContext();
			SynchronizationContext.SetSynchronizationContext(context);
			action();
		});

		private static async Task<ClipToSave> PlanAsync(string source, long startMs, long endMs, bool exact)
		{
			var (plan, error) = await ClipExporter.PlanClipAsync(source, startMs, endMs, CancellationToken.None);
			Assert.True(plan != null, error);
			return new ClipToSave(plan!, exact);
		}

		/// <summary>The number that <see cref="NumberedBars"/> has drawn into the first picture.</summary>
		private static int ReadFirstPictureNumber(string file)
		{
			var gray = file + ".gray";
			RunFfmpeg("-i", file, "-map", "0:V:0", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", gray);
			var row = File.ReadAllBytes(gray).AsSpan(160 * 60, 160);
			int number = 0;
			for (int bit = 0; bit < 10; bit++)
			{
				if (row[(bit * 16) + 8] > 128) number |= 1 << bit;
			}
			return number;
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task SaveClips_FiveRanges_GiveFiveFilesThatBeginWhereTheListSays()
		{
			var dir = CreateTempDir("five");
			try
			{
				var (source, _) = await CreateSourceAsync(dir);
				var clips = new List<ClipToSave>
				{
					await PlanAsync(source, 500, 1_500, exact: false),
					await PlanAsync(source, 2_000, 3_000, exact: false),
					await PlanAsync(source, 3_200, 5_200, exact: true),
					await PlanAsync(source, 5_500, 7_500, exact: false),
					await PlanAsync(source, 8_100, 9_900, exact: true)
				};
				var wanted = clips.ToList();
				var paths = ClipExporter.BuildNumberedOutputPaths(source, dir, clips.Count, skipExisting: false);
				var reported = new List<ClipListProgress>();
				RunOnUiThread(() =>
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(dir, "data"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					var result = StaTestHelper.WaitPumping(form.SaveClipsForTestsAsync(clips, paths, new Progress<ClipListProgress>(reported.Add)), TimeSpan.FromMinutes(2));
					Application.DoEvents();
					Assert.True(result.Succeeded, result.Message);
					Assert.Equal(UiStrings.Format("Status_SaveClipListSaved", 5, dir), form.StatusLabelForTests.Text);
				});

				Assert.Empty(clips);
				Assert.Equal(new[] { 1, 2, 3, 4, 5 }, reported.Select(p => p.Number).Distinct());
				Assert.All(reported, p => Assert.Equal(5, p.Count));
				Assert.Equal(paths.Order(), Directory.GetFiles(dir, "film_clip*").Order());
				var original = ClipChecks.ReadPackets(source, "V:0");
				for (int i = 0; i < wanted.Count; i++)
				{
					var plan = wanted[i].Plan;
					var item = SaveClipForm.FormatListItem(wanted[i]);
					double start = (wanted[i].ExactStart ? plan.RequestedStartMs : plan.ActualStartMs) / 1000.0;
					Assert.True(wanted[i].ExactStart || item.EndsWith(GoToTimeHelper.FormatTime(plan.ActualStartMs), StringComparison.Ordinal), item);
					var pictures = ClipChecks.ReadPackets(paths[i], "V:0");
					var fault = wanted[i].ExactStart
						? ClipChecks.ExactVideo(original, pictures, start, plan.RequestedEndMs / 1000.0)
						: ClipChecks.CopiedVideo(original, pictures, start, plan.RequestedEndMs / 1000.0);
					Assert.True(fault is null, $"{item}: {fault}");
					Assert.InRange(ReadFirstPictureNumber(paths[i]), (start * 30.0) - 1.0, (start * 30.0) + 1.0);
				}
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task SaveClips_CanceledInTheThird_LeavesTwoWholeFilesAndNothingElse()
		{
			var dir = CreateTempDir("cancel");
			try
			{
				var source = Path.Combine(dir, "long.mp4");
				RunFfmpeg("-f", "lavfi", "-i", "testsrc=size=640x360:rate=30:duration=40", "-c:v", "libx264", "-preset", "ultrafast", "-g", "60", "-pix_fmt", "yuv420p", source);
				var clips = new List<ClipToSave>
				{
					await PlanAsync(source, 1_000, 3_000, exact: false),
					await PlanAsync(source, 4_000, 6_000, exact: false),
					await PlanAsync(source, 1_000, 39_000, exact: true),
					await PlanAsync(source, 10_000, 12_000, exact: false),
					await PlanAsync(source, 14_000, 16_000, exact: false)
				};
				var left = clips.Skip(2).ToList();
				var saved = Path.Combine(dir, "saved");
				Directory.CreateDirectory(saved);
				var paths = ClipExporter.BuildNumberedOutputPaths(source, saved, clips.Count, skipExisting: false);
				RunOnUiThread(() =>
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(dir, "data"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					var save = form.SaveClipsForTestsAsync(clips, paths, new Progress<ClipListProgress>());
					while (!save.IsCompleted && Directory.GetFiles(saved, "long_clip3.tmp.*").Length == 0)
					{
						Application.DoEvents();
						Thread.Sleep(5);
					}
					Assert.False(save.IsCompleted, "The third clip was finished before it could be canceled.");
					form.CancelClipListForTests();
					var result = StaTestHelper.WaitPumping(save, TimeSpan.FromMinutes(1));
					Assert.False(result.Succeeded);
					Assert.Equal(2, result.Saved);
					Assert.Equal(UiStrings.Format("Status_SaveClipListStopped", UiStrings.Get("Status_SaveClipCanceled"), 2, 5), result.Message);
				});
				Assert.Equal(paths.Take(2), Directory.GetFiles(saved).Order());
				Assert.Equal(left, clips);
				foreach (var path in paths.Take(2)) RunFfmpeg("-i", path, "-f", "null", "-");
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		[Fact]
		public void BuildNumberedOutputPaths_CanLeaveOutNumbersThatExist()
		{
			var dir = CreateTempDir("numbers");
			try
			{
				File.WriteAllText(Path.Combine(dir, "a film_clip2.mkv"), string.Empty);
				Directory.CreateDirectory(Path.Combine(dir, "a film_clip3.mkv"));
				string[] Names(bool skipExisting) => ClipExporter
					.BuildNumberedOutputPaths(@"C:\Videos\a film.avi", dir, 3, skipExisting)
					.Select(p => Path.GetRelativePath(dir, p))
					.ToArray();
				Assert.Equal(new[] { "a film_clip1.mkv", "a film_clip2.mkv", "a film_clip3.mkv" }, Names(skipExisting: false));
				Assert.Equal(new[] { "a film_clip1.mkv", "a film_clip4.mkv", "a film_clip5.mkv" }, Names(skipExisting: true));

				var (page, replace, keep) = MainForm.BuildExistingClipsDialogPage(2, 3);
				Assert.Contains("2", page.Heading, StringComparison.Ordinal);
				Assert.Contains("3", page.Heading, StringComparison.Ordinal);
				Assert.Same(keep, page.DefaultButton);
				Assert.Equal(new[] { keep, replace, TaskDialogButton.Cancel }, page.Buttons);
			}
			finally
			{
				DeleteDir(dir);
			}
		}

		private static ClipKeyframePlan SamplePlan(long startMs, long endMs) => new(
			SourceFilePath: @"C:\Videos\sample.avi",
			RequestedStartMs: startMs,
			RequestedEndMs: endMs,
			ActualStartMs: startMs - 500,
			ActualStartSeconds: (startMs - 500) / 1000.0,
			FrameDurationMs: 40.0,
			HasExactKeyframeInfo: true,
			OutputExtension: ".mkv",
			ContainerChanged: true,
			Probe: null);

		[Fact]
		public void SaveClipDialog_AddsRemovesAndKeepsWhatWasNotSaved()
		{
			RunOnUiThread(() =>
			{
				var theme = ThemeManager.GetThemeColors(UITheme.ModernDark);
				var clips = new List<ClipToSave>();
				using (var dialog = new SaveClipForm(SamplePlan(5_000, 9_000), clips, theme, (_, _) => Task.FromResult<ClipExportResult?>(null), (_, _) => Task.FromResult<ClipListResult?>(null), () => { }))
				{
					dialog.Show();
					Application.DoEvents();
					Assert.False(dialog.SaveAllButtonForTests.Enabled);
					Assert.False(dialog.RemoveButtonForTests.Enabled);
					Assert.Equal(UiStrings.Get("Common_Cancel"), dialog.CancelButtonForTests.AccessibleName);

					dialog.AddButtonForTests.PerformClick();
					Assert.Equal(UiStrings.Format("SaveClip_Added", 1), dialog.StatusLabelForTests.Text);
					dialog.AddButtonForTests.PerformClick();
					Assert.Single(clips);
					Assert.Equal(UiStrings.Get("SaveClip_AlreadyInList"), dialog.StatusLabelForTests.Text);
					dialog.ExactStartCheckBoxForTests.Checked = true;
					dialog.AddButtonForTests.PerformClick();
					Assert.Equal(new[] { false, true }, clips.Select(c => c.ExactStart));
					Assert.Equal(clips.Select(SaveClipForm.FormatListItem), dialog.ClipListForTests.Items.Cast<string>());
					Assert.Equal(1, dialog.ClipListForTests.SelectedIndex);
					Assert.Equal(UiStrings.Get("Common_Close"), dialog.CancelButtonForTests.AccessibleName);

					dialog.RemoveButtonForTests.PerformClick();
					Assert.False(Assert.Single(clips).ExactStart);
					Assert.Same(dialog.ClipListForTests, dialog.ActiveControl);
					dialog.RemoveButtonForTests.PerformClick();
					Assert.Empty(clips);
					Assert.Empty(dialog.ClipListForTests.Items);
					Assert.False(dialog.SaveAllButtonForTests.Enabled);
				}

				// Without a marked range only the list can be used. Two of its three clips are saved.
				clips.AddRange(new[] { 10_000L, 20_000L, 30_000L }.Select(start => new ClipToSave(SamplePlan(start, start + 5_000), false)));
				var last = clips[2];
				var done = new TaskCompletionSource<ClipListResult?>();
				IProgress<ClipListProgress>? progress = null;
				using (var dialog = new SaveClipForm(
					null,
					clips,
					theme,
					(_, _) => Task.FromResult<ClipExportResult?>(null),
					(_, p) => { progress = p; return done.Task; },
					() =>
					{
						clips.RemoveRange(0, 2);
						done.SetResult(new ClipListResult(false, 2, "two of three"));
					}))
				{
					dialog.Show();
					Application.DoEvents();
					Assert.False(dialog.SaveButtonForTests.Enabled);
					Assert.False(dialog.AddButtonForTests.Enabled);
					Assert.False(dialog.ExactStartCheckBoxForTests.Visible);
					Assert.Same(dialog.SaveAllButtonForTests, dialog.ActiveControl);
					Assert.Same(dialog.SaveAllButtonForTests, dialog.AcceptButton);

					var save = dialog.StartSaveAllAsync();
					progress!.Report(new ClipListProgress(2, 3, 50));
					Application.DoEvents();
					Assert.Equal(50, dialog.ProgressBarForTests.Value);
					Assert.Equal(UiStrings.Format("Status_SaveClipListProgress", 2, 3, 50), dialog.StatusLabelForTests.Text);
					Assert.False(dialog.ClipListForTests.Enabled);

					dialog.CancelButtonForTests.PerformClick();
					StaTestHelper.WaitPumping(save);
					Assert.Equal("two of three", dialog.StatusLabelForTests.Text);
					Assert.Equal(SaveClipForm.FormatListItem(last), Assert.Single(dialog.ClipListForTests.Items.Cast<string>()));
					Assert.True(dialog.SaveAllButtonForTests.Enabled);
				}
			});
		}

		[Fact]
		public void ClipList_StaysWithItsVideo_AndGoesWithTheNext()
		{
			var dir = CreateTempDir("lifetime");
			try
			{
				var files = new[] { "one.avi", "two.avi" }.Select(name => Path.Combine(dir, name)).ToArray();
				foreach (var file in files) File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4 });
				RunOnUiThread(() =>
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(dir, "data"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					form.SetPlaylistForTests(files.Select(file => new VideoFileInfo { FilePath = file, Filename = Path.GetFileName(file), Directory = dir, DurationMs = 60_000 }).ToArray());
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					form.InvokeMarkAbRepeatForTests(markA: true, timeMs: 5_000);
					form.InvokeMarkAbRepeatForTests(markA: false, timeMs: 12_000);
					form.ClipsToSaveForTests.Add(new ClipToSave(SamplePlan(5_000, 12_000), false));

					form.InvokeClearAbRepeatForTests();
					Assert.True(form.SaveClipMenuItemForTests.Enabled);
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.Single(form.ClipsToSaveForTests);

					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1, allowResume: false));
					Assert.Empty(form.ClipsToSaveForTests);
					Assert.False(form.SaveClipMenuItemForTests.Enabled);
				});
			}
			finally
			{
				DeleteDir(dir);
			}
		}
	}
}
