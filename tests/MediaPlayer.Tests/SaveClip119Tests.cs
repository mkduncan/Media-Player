using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
	}
}
