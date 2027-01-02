using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class SaveClip118Tests
	{
		private sealed record VideoPacketSignature(int Size, string DataHash, double PtsSeconds);

		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_clip118_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
		}

		private static string ComputeSha256Hex(string filePath)
		{
			using var stream = File.OpenRead(filePath);
			return Convert.ToHexString(SHA256.HashData(stream));
		}

		private static void RunFfmpeg(params string[] args)
		{
			var full = new List<string>(args.Length + 4) { "-y", "-hide_banner", "-loglevel", "error", "-nostdin" };
			full.AddRange(args);
			FfmpegProcessRunner.RunFfmpegAsync(full, TimeSpan.FromMinutes(2), CancellationToken.None).GetAwaiter().GetResult();
		}

		private static string RunFfprobe(params string[] args)
		{
			var ffprobe = FfmpegBinaryResolver.GetFfprobePath();
			Assert.False(string.IsNullOrWhiteSpace(ffprobe), "ffprobe.exe is required for clip tests.");
			var res = FfmpegProcessRunner.RunAsync(ffprobe!, args, TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();
			Assert.True(res.ExitCode == 0, $"ffprobe failed ({res.ExitCode}): {res.StandardError}");
			return res.StandardOutput;
		}

		private static List<VideoPacketSignature> ReadVideoPacketSignatures(string filePath)
		{
			var json = RunFfprobe(
				"-v", "error",
				"-select_streams", "v:0",
				"-show_packets",
				"-show_data_hash", "sha256",
				"-show_entries", "packet=pts_time,dts_time,size,data_hash",
				"-of", "json",
				filePath);
			using var doc = JsonDocument.Parse(json);
			var list = new List<VideoPacketSignature>();
			foreach (var pkt in doc.RootElement.GetProperty("packets").EnumerateArray())
			{
				int size = int.Parse(pkt.GetProperty("size").GetString()!, CultureInfo.InvariantCulture);
				string hash = pkt.GetProperty("data_hash").GetString()!;
				string ptsText = pkt.TryGetProperty("pts_time", out var p) ? p.GetString()! : pkt.GetProperty("dts_time").GetString()!;
				double pts = double.Parse(ptsText, CultureInfo.InvariantCulture);
				list.Add(new VideoPacketSignature(size, hash, pts));
			}
			return list;
		}

		[Fact]
		public void ContainerAndExtensionRules_KeepFourFormatsConvertOthersToMkvAndRefuseRawAndPictures()
		{
			Assert.Equal(".mp4", ClipExporter.ResolveOutputExtension(@"C:\v\a.mp4"));
			Assert.Equal(".m4v", ClipExporter.ResolveOutputExtension(@"C:\v\a.M4V"));
			Assert.Equal(".mov", ClipExporter.ResolveOutputExtension(@"C:\v\a.mov"));
			Assert.Equal(".mkv", ClipExporter.ResolveOutputExtension(@"C:\v\a.mkv"));
			Assert.Equal(".mkv", ClipExporter.ResolveOutputExtension(@"C:\v\a.avi"));
			Assert.Equal(".mkv", ClipExporter.ResolveOutputExtension(@"C:\v\a.webm"));
			Assert.Equal(".mkv", ClipExporter.ResolveOutputExtension(@"C:\v\a.ts"));
			Assert.Equal(".mkv", ClipExporter.ResolveOutputExtension(@"C:\v\a.wmv"));

			Assert.Equal(@"C:\v\sample_clip.mp4", ClipExporter.BuildDefaultOutputPath(@"C:\v\sample.mp4"));
			Assert.Equal(@"C:\v\sample_clip.mkv", ClipExporter.BuildDefaultOutputPath(@"C:\v\sample.avi"));

			foreach (var refused in new[] { "a.h264", "a.hevc", "a.264", "a.265", "a.yuv", "a.y4m", "a.av1", "a.gif", "a.webp", "a.apng", "a.png", "a.jpg", "a.avif" })
			{
				Assert.True(ClipExporter.IsUnsupportedExtension($@"C:\v\{refused}"), refused);
			}
			foreach (var allowed in new[] { "a.mp4", "a.m4v", "a.mov", "a.mkv", "a.avi", "a.webm", "a.ts", "a.wmv" })
			{
				Assert.False(ClipExporter.IsUnsupportedExtension($@"C:\v\{allowed}"), allowed);
			}

			Assert.True(ClipExporter.IsUnsupportedProbe(new MediaProbeResult { FormatName = "gif", VideoCodec = "gif" }));
			Assert.True(ClipExporter.IsUnsupportedProbe(new MediaProbeResult { FormatName = "h264", VideoCodec = "h264" }));
			Assert.False(ClipExporter.IsUnsupportedProbe(new MediaProbeResult { FormatName = "mov,mp4,m4a,3gp,3g2,mj2", VideoCodec = "h264" }));
		}

		[Fact]
		public void EncoderSelectionAndArgs_FollowEightBitTenBitAndFallbackRules()
		{
			var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "libx264", "libx265", "h264_mf" };
			var onlyMf = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264_mf" };
			var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			var sdr8 = new MediaProbeResult { PixelFormat = "yuv420p", VideoCodec = "h264" };
			var hdr10 = new MediaProbeResult
			{
				PixelFormat = "yuv420p10le",
				VideoCodec = "hevc",
				ColorPrimaries = "bt2020",
				ColorTransfer = "smpte2084",
				ColorSpace = "bt2020nc",
				ColorRange = "tv"
			};

			Assert.False(ClipExporter.IsTenBitVideo(sdr8));
			Assert.True(ClipExporter.IsTenBitVideo(hdr10));

			Assert.Equal(ClipVideoEncoderChoice.Libx264, ClipExporter.SelectVideoEncoder(sdr8, all));
			Assert.Equal(ClipVideoEncoderChoice.Libx265, ClipExporter.SelectVideoEncoder(hdr10, all));
			Assert.Equal(ClipVideoEncoderChoice.H264Mf, ClipExporter.SelectVideoEncoder(sdr8, onlyMf));
			Assert.Equal(ClipVideoEncoderChoice.H264Mf, ClipExporter.SelectVideoEncoder(hdr10, onlyMf));
			Assert.Equal(ClipVideoEncoderChoice.None, ClipExporter.SelectVideoEncoder(sdr8, none));
			Assert.Equal(ClipVideoEncoderChoice.None, ClipExporter.SelectVideoEncoder(hdr10, none));

			var parsed = ClipExporter.ParseAvailableVideoEncoders(@"
 V..... libx264              libx264 H.264 / AVC / MPEG-4 AVC
 V..... libx265              libx265 H.265 / HEVC
 V....D h264_mf              H264 via MediaFoundation
 A..... aac                  AAC
");
			Assert.Contains("libx264", parsed);
			Assert.Contains("libx265", parsed);
			Assert.Contains("h264_mf", parsed);
			Assert.DoesNotContain("aac", parsed);

			var plan10 = new ClipKeyframePlan(@"C:\in.mkv", 2_000, 6_000, 1_500, 1.5, 33.33, true, ".mkv", false, hdr10);
			var args10 = ClipExporter.BuildExactStartArguments(plan10, ClipVideoEncoderChoice.Libx265, @"C:\out.mkv", CopiedStreams.Unknown);
			Assert.Contains("libx265", args10);
			Assert.Contains("-color_primaries", args10);
			Assert.Contains("bt2020", args10);
			Assert.Contains("-color_trc", args10);
			Assert.Contains("smpte2084", args10);
			Assert.Contains("-colorspace", args10);
			Assert.Contains("bt2020nc", args10);
			Assert.Contains("-color_range", args10);
			Assert.Contains("-c:v", args10);
			Assert.Contains("copy", args10);
			Assert.Contains("0:V?", args10);

			var plan8 = new ClipKeyframePlan(@"C:\in.mp4", 2_000, 6_000, 1_500, 1.5, 33.33, true, ".mp4", false, sdr8);
			var args8 = ClipExporter.BuildExactStartArguments(plan8, ClipVideoEncoderChoice.Libx264, @"C:\out.mp4", CopiedStreams.Unknown);
			Assert.Contains("libx264", args8);
			Assert.Contains("-crf", args8);
			Assert.Contains("18", args8);
		}

		[Fact]
		public void ParsePrecedingKeyframeFromJson_SelectsGreatestKeyframeAtOrBeforeTarget()
		{
			const string json = """
			{
			  "packets": [
			    { "pts_time": "0.000000", "flags": "K_" },
			    { "pts_time": "1.000000", "flags": "__" },
			    { "pts_time": "2.002000", "flags": "K_" },
			    { "pts_time": "4.004000", "flags": "K_" },
			    { "pts_time": "6.006000", "flags": "K_" }
			  ]
			}
			""";
			Assert.Equal(4.004, ClipExporter.ParsePrecedingKeyframeFromJson(json, 5.200)!.Value, 3);
			Assert.Equal(4.004, ClipExporter.ParsePrecedingKeyframeFromJson(json, 4.004)!.Value, 3);
			Assert.Equal(2.002, ClipExporter.ParsePrecedingKeyframeFromJson(json, 3.999)!.Value, 3);
			Assert.Equal(0.0, ClipExporter.ParsePrecedingKeyframeFromJson(json, 0.500)!.Value, 3);

			// Non-zero format.start_time (e.g., MPEG-TS): packet PTS/DTS must normalize to playback timeline.
			const string tsJson = """
			{
			  "format": { "start_time": "10.000000" },
			  "packets": [
			    { "pts_time": "10.067000", "dts_time": "10.000000", "flags": "K_" },
			    { "pts_time": "12.067000", "dts_time": "12.000000", "flags": "K_" },
			    { "pts_time": "14.067000", "dts_time": "14.000000", "flags": "K_" }
			  ]
			}
			""";
			Assert.Equal(2.067, ClipExporter.ParsePrecedingKeyframeFromJson(tsJson, 3.200)!.Value, 3);
			Assert.Equal(4.067, ClipExporter.ParsePrecedingKeyframeFromJson(tsJson, 4.500)!.Value, 3);

			// Absolute end interval (never '%+dur') offset by format start time so an early seek never stops before A.
			Assert.Equal("35.000%66.000", ClipExporter.BuildKeyframeReadInterval(0.0, 35.0, 65.0));
			Assert.Equal("45.000%76.000", ClipExporter.BuildKeyframeReadInterval(10.0, 35.0, 65.0));

			// 240-fps verification window (650 ms) must allocate enough frames to span well past the promised start.
			Assert.True(ClipExporter.ComputeVerifyReferenceFrameCap(650, 1000.0 / 240.0) >= 180);
			Assert.Equal(60, ClipExporter.ComputeVerifyReferenceFrameCap(650, 1000.0 / 30.0));

			// When keyframe probing is unavailable, BuildStreamCopyArguments must use input -noaccurate_seek -ss
			// without output -ss so the preceding keyframe is preserved rather than discarded.
			var unknownKfPlan = new ClipKeyframePlan(@"C:\in.mp4", 5_200, 12_000, 5_200, 5.2, 33.33, false, ".mp4", false, null);
			var unknownArgs = ClipExporter.BuildStreamCopyArguments(unknownKfPlan, @"C:\out.mp4", CopiedStreams.Unknown);
			int inputIdx = unknownArgs.ToList().IndexOf("-i");
			Assert.True(inputIdx > 0);
			Assert.Contains("-noaccurate_seek", unknownArgs.Take(inputIdx));
			Assert.Contains("-ss", unknownArgs.Take(inputIdx));
			Assert.DoesNotContain("-ss", unknownArgs.Skip(inputIdx));

			// With exact keyframe info, BuildStreamCopyArguments uses a 2-second input lead + exact output -ss.
			var knownKfPlan = new ClipKeyframePlan(@"C:\in.mp4", 5_200, 12_000, 4_004, 4.004, 33.37, true, ".mp4", false, null, 3.937);
			var knownArgs = ClipExporter.BuildStreamCopyArguments(knownKfPlan, @"C:\out.mp4", CopiedStreams.Unknown);
			int knownInputIdx = knownArgs.ToList().IndexOf("-i");
			Assert.DoesNotContain("-noaccurate_seek", knownArgs);
			Assert.Contains("-ss", knownArgs.Take(knownInputIdx));
			Assert.Contains("-ss", knownArgs.Skip(knownInputIdx));
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportAsync_NonZeroStartTimeMpegTsAndCancelDuringEncoderDiscovery_WorkCleanly()
		{
			var dir = CreateTempDir("ts_and_cancel_enc");
			try
			{
				var tsSource = Path.Combine(dir, "recording.ts");
				const string bars = "geq=lum='if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16)':cb=128:cr=128";
				RunFfmpeg(
					"-f", "lavfi", "-i", "color=c=black:s=160x120:r=30:d=10",
					"-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=10",
					"-vf", bars,
					"-c:v", "libx264", "-preset", "veryfast", "-g", "60", "-bf", "2", "-sc_threshold", "0", "-pix_fmt", "yuv420p",
					"-c:a", "aac",
					"-f", "mpegts",
					tsSource);

				var (plan, planErr) = await ClipExporter.PlanClipAsync(tsSource, 3_200, 7_200, CancellationToken.None);
				Assert.Null(planErr);
				Assert.NotNull(plan);
				Assert.True(plan!.Probe!.StartTimeSeconds > 0.5, $"Expected nonzero MPEG-TS start_time, got {plan.Probe.StartTimeSeconds}.");
				Assert.Equal(".mkv", plan.OutputExtension);
				Assert.True(plan.ContainerChanged);
				Assert.InRange(plan.ActualStartMs, 1_900, 2_150);

				var outMkv = Path.Combine(dir, "recording_clip.mkv");
				var copyRes = await ClipExporter.ExportAsync(tsSource, outMkv, 3_200, 7_200, exactStart: false, CancellationToken.None, existingPlan: plan);
				Assert.True(copyRes.Succeeded, $"{copyRes.Message} ({ClipExporter.LastVerifyDetailsForTests})");
				Assert.True(File.Exists(outMkv));
				RunFfmpeg("-i", outMkv, "-f", "null", "-");

				// Canceling during encoder discovery must return Status_SaveClipCanceled rather than throwing.
				using var cts = new CancellationTokenSource();
				try
				{
					ClipExporter.EncoderProbeOverrideForTests = (_, ct) =>
					{
						cts.Cancel();
						ct.ThrowIfCancellationRequested();
						return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
					};
					var canceledRes = await ClipExporter.ExportAsync(tsSource, Path.Combine(dir, "canceled.mkv"), 3_200, 7_200, exactStart: true, cts.Token, existingPlan: plan);
					Assert.False(canceledRes.Succeeded);
					Assert.Equal(UiStrings.Get("Status_SaveClipCanceled"), canceledRes.Message);
					Assert.False(File.Exists(Path.Combine(dir, "canceled.mkv")));
				}
				finally
				{
					ClipExporter.EncoderProbeOverrideForTests = null;
				}
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportAsync_GuardsInvalidRangeSameFileUnsupportedMissingFfmpegAndNoEncoder()
		{
			var dir = CreateTempDir("guards");
			try
			{
				var mp4 = Path.Combine(dir, "sample.mp4");
				await File.WriteAllBytesAsync(mp4, new byte[] { 1, 2, 3, 4 });
				var gif = Path.Combine(dir, "anim.gif");
				await File.WriteAllBytesAsync(gif, new byte[] { 71, 73, 70, 56 });
				var raw = Path.Combine(dir, "raw.h264");
				await File.WriteAllBytesAsync(raw, new byte[] { 0, 0, 0, 1 });
				var mp4Hash = ComputeSha256Hex(mp4);

				var badRange = await ClipExporter.ExportAsync(mp4, Path.Combine(dir, "out.mp4"), 5_000, 5_000, false, CancellationToken.None);
				Assert.False(badRange.Succeeded);
				Assert.Equal(UiStrings.Get("Status_SaveClipRequiresAbRange"), badRange.Message);

				var gifRes = await ClipExporter.ExportAsync(gif, Path.Combine(dir, "out.mkv"), 1_000, 3_000, false, CancellationToken.None);
				Assert.False(gifRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_SaveClipUnsupportedFormat"), gifRes.Message);

				var rawRes = await ClipExporter.ExportAsync(raw, Path.Combine(dir, "out.mkv"), 1_000, 3_000, false, CancellationToken.None);
				Assert.False(rawRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_SaveClipUnsupportedFormat"), rawRes.Message);

				var sameRes = await ClipExporter.ExportAsync(mp4, mp4, 1_000, 3_000, false, CancellationToken.None);
				Assert.False(sameRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_SaveClipSameFile"), sameRes.Message);

				var uncRes = await ClipExporter.ExportAsync(mp4, @"\\server\share\out.mp4", 1_000, 3_000, false, CancellationToken.None);
				Assert.False(uncRes.Succeeded);
				Assert.Equal(UiStrings.Get("Status_SaveClipInvalidPath"), uncRes.Message);

				var origPath = Environment.GetEnvironmentVariable("PATH");
				try
				{
					Environment.SetEnvironmentVariable("PATH", dir);
					FfmpegBinaryResolver.ResetForTests();
					var noFfmpeg = await ClipExporter.ExportAsync(mp4, Path.Combine(dir, "out.mp4"), 1_000, 3_000, false, CancellationToken.None);
					Assert.False(noFfmpeg.Succeeded);
					Assert.Equal(UiStrings.Get("Status_SaveClipMissingFfmpeg"), noFfmpeg.Message);
				}
				finally
				{
					Environment.SetEnvironmentVariable("PATH", origPath);
					FfmpegBinaryResolver.ResetForTests();
				}

				// Verify missing encoders produce localized message in exact-start mode.
				var realClip = Path.Combine(dir, "real.mp4");
				RunFfmpeg("-f", "lavfi", "-i", "color=c=blue:s=160x120:r=10:d=4", "-c:v", "libx264", "-g", "10", "-pix_fmt", "yuv420p", realClip);
				try
				{
					ClipExporter.EncoderProbeOverrideForTests = (_, _) =>
						Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
					var noEnc = await ClipExporter.ExportAsync(realClip, Path.Combine(dir, "noenc.mp4"), 1_000, 3_000, exactStart: true, CancellationToken.None);
					Assert.False(noEnc.Succeeded);
					Assert.Equal(UiStrings.Get("Status_SaveClipNoEncoder"), noEnc.Message);
					Assert.False(File.Exists(Path.Combine(dir, "noenc.mp4")));
				}
				finally
				{
					ClipExporter.EncoderProbeOverrideForTests = null;
				}

				Assert.Equal(mp4Hash, ComputeSha256Hex(mp4));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportAsync_TwoAudioTracksAndSubtitles_CopiesStreamsAndPacketsAndPlays()
		{
			var dir = CreateTempDir("multitrack");
			try
			{
				var subEng = Path.Combine(dir, "eng.srt");
				var subSpa = Path.Combine(dir, "spa.srt");
				await File.WriteAllTextAsync(subEng, "1\n00:00:00,500 --> 00:00:09,500\nEnglish line\n\n");
				await File.WriteAllTextAsync(subSpa, "1\n00:00:00,500 --> 00:00:09,500\nLinea espanola\n\n");

				var source = Path.Combine(dir, "multi.mkv");
				const string bars = "geq=lum='if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16)':cb=128:cr=128";
				RunFfmpeg(
					"-f", "lavfi", "-i", "color=c=black:s=160x120:r=30:d=10",
					"-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=10",
					"-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=10",
					"-i", subEng, "-i", subSpa,
					"-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s",
					"-vf", bars,
					"-c:v", "libx264", "-preset", "veryfast", "-g", "60", "-bf", "2", "-sc_threshold", "0", "-pix_fmt", "yuv420p",
					"-c:a", "aac", "-c:s", "subrip",
					"-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=English",
					"-metadata:s:a:1", "language=fra", "-metadata:s:a:1", "title=French",
					"-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=English",
					"-metadata:s:s:1", "language=spa", "-metadata:s:s:1", "title=Spanish",
					source);

				var sourceHash = ComputeSha256Hex(source);
				var (plan, planErr) = await ClipExporter.PlanClipAsync(source, 3_200, 7_500, CancellationToken.None);
				Assert.Null(planErr);
				Assert.NotNull(plan);
				Assert.True(plan!.HasExactKeyframeInfo);
				Assert.InRange(plan.ActualStartMs, 1_950, 2_050); // keyframe at 2.000s (-g 60 at 30 fps)

				// 1. Stream copy clip
				var copyPath = Path.Combine(dir, "multi_copy.mkv");
				var copyRes = await ClipExporter.ExportAsync(source, copyPath, 3_200, 7_500, exactStart: false, CancellationToken.None, existingPlan: plan);
				Assert.True(copyRes.Succeeded, copyRes.Message);
				Assert.True(File.Exists(copyPath));
				Assert.Equal(sourceHash, ComputeSha256Hex(source));

				// Decode in FFmpeg with zero errors
				RunFfmpeg("-i", copyPath, "-f", "null", "-");

				// Verify 1 video, 2 audio (eng, fra), 2 subtitles (eng, spa)
				AssertStreamCountsAndLanguages(copyPath, expectedAudio: 2, expectedSubtitles: 2);

				// Verify exact video packet equality between ends
				var origPackets = ReadVideoPacketSignatures(source);
				var clipPackets = ReadVideoPacketSignatures(copyPath);
				Assert.True(clipPackets.Count > 100, $"Expected >100 video packets, got {clipPackets.Count}.");
				int startIdx = origPackets.FindIndex(p => p.Size == clipPackets[0].Size && p.DataHash == clipPackets[0].DataHash);
				Assert.True(startIdx >= 0, "First video packet of clip was not found in original.");
				Assert.InRange(Math.Abs(origPackets[startIdx].PtsSeconds - plan.ActualStartSeconds), 0.0, 0.04);
				for (int i = 0; i < clipPackets.Count; i++)
				{
					Assert.Equal(origPackets[startIdx + i].Size, clipPackets[i].Size);
					Assert.Equal(origPackets[startIdx + i].DataHash, clipPackets[i].DataHash);
				}

				// 2. Exact start clip
				var exactPath = Path.Combine(dir, "multi_exact.mkv");
				var exactRes = await ClipExporter.ExportAsync(source, exactPath, 3_200, 6_500, exactStart: true, CancellationToken.None, existingPlan: plan);
				Assert.True(exactRes.Succeeded, exactRes.Message);
				Assert.True(File.Exists(exactPath));
				RunFfmpeg("-i", exactPath, "-f", "null", "-");
				AssertStreamCountsAndLanguages(exactPath, expectedAudio: 2, expectedSubtitles: 2);

				// Verify both clips play cleanly in real LibVLC through MainForm
				AssertPlaysInMainForm(dir, copyPath);
				AssertPlaysInMainForm(dir, exactPath);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportAsync_TenBitHdrExactStart_UsesLibx265AndPreservesColorTags()
		{
			var dir = CreateTempDir("hdr10");
			try
			{
				var hdrSrc = Path.Combine(dir, "hdr10.mkv");
				RunFfmpeg(
					"-f", "lavfi", "-i", "color=c=black:s=160x120:r=30:d=6",
					"-vf", "geq=lum='if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),180,16)':cb=128:cr=128,format=yuv420p10le",
					"-c:v", "libx265", "-preset", "ultrafast",
					"-x265-params", "log-level=error:keyint=60:hdr10=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc",
					"-color_primaries", "bt2020", "-color_trc", "smpte2084", "-colorspace", "bt2020nc", "-color_range", "tv",
					hdrSrc);

				var outPath = Path.Combine(dir, "hdr10_exact.mkv");
				var res = await ClipExporter.ExportAsync(hdrSrc, outPath, 1_500, 4_000, exactStart: true, CancellationToken.None);
				Assert.True(res.Succeeded, res.Message);
				Assert.True(File.Exists(outPath));

				var probe = await FfmpegProcessRunner.AnalyseMediaAsync(outPath, CancellationToken.None);
				Assert.Equal("hevc", probe.VideoCodec);
				Assert.Contains("10", probe.PixelFormat, StringComparison.OrdinalIgnoreCase);
				Assert.Equal("bt2020", probe.ColorPrimaries);
				Assert.Equal("smpte2084", probe.ColorTransfer);
				Assert.Equal("bt2020nc", probe.ColorSpace);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ExportAsync_CanceledMidSave_DeletesPartialFileAndPreservesExistingTarget()
		{
			var dir = CreateTempDir("cancel");
			try
			{
				// Large uncompressed audio + video so stream copy takes enough time to cancel mid-write.
				var source = Path.Combine(dir, "large.mkv");
				RunFfmpeg(
					"-f", "lavfi", "-i", "color=c=black:s=64x64:r=10:d=400",
					"-f", "lavfi", "-i", "anullsrc=r=96000:cl=stereo:d=400",
					"-c:v", "libx264", "-preset", "ultrafast", "-g", "10", "-pix_fmt", "yuv420p",
					"-c:a", "pcm_s32le",
					source);

				var dest = Path.Combine(dir, "clip_out.mkv");
				await File.WriteAllTextAsync(dest, "existing-file");

				using var cts = new CancellationTokenSource();
				var task = ClipExporter.ExportAsync(source, dest, 10_000, 390_000, exactStart: false, cts.Token);
				var deadline = Stopwatch.StartNew();
				while (Directory.GetFiles(dir, "clip_out.tmp.*").Length == 0 && !task.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(30))
				{
					await Task.Delay(5);
				}
				Assert.False(task.IsCompleted, "Clip export completed before it could be canceled.");
				Assert.Single(Directory.GetFiles(dir, "clip_out.tmp.*"));

				cts.Cancel();
				var res = await task;
				Assert.False(res.Succeeded);
				Assert.Equal(UiStrings.Get("Status_SaveClipCanceled"), res.Message);
				Assert.Equal("existing-file", await File.ReadAllTextAsync(dest));
				Assert.Empty(Directory.GetFiles(dir, "clip_out.tmp.*"));
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainFormMenuState_AndSaveClipForm_MeetBehaviorAndAccessibilityRequirements()
		{
			var dir = CreateTempDir("ui");
			try
			{
				var fakeMedia = Path.Combine(dir, "video.avi");
				File.WriteAllBytes(fakeMedia, new byte[] { 1, 2, 3, 4 });

				StaTestHelper.Run(() =>
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(dir, "data"));
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					Application.DoEvents();

					Assert.False(form.SaveClipMenuItemForTests.Enabled);
					form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = fakeMedia, Filename = "video.avi", Directory = dir, DurationMs = 60_000 } });
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.False(form.SaveClipMenuItemForTests.Enabled);

					backend.Time = 5_000;
					form.AbRepeatLoopForTests.MarkA(5_000);
					// Mark B through shortcut handler updates status and menu enablement.
					form.InvokeMarkAbRepeatForTests(markA: true, timeMs: 5_000);
					Assert.False(form.SaveClipMenuItemForTests.Enabled);

					form.InvokeMarkAbRepeatForTests(markA: false, timeMs: 12_000);
					Assert.True(form.SaveClipMenuItemForTests.Enabled);

					form.InvokeClearAbRepeatForTests();
					Assert.False(form.SaveClipMenuItemForTests.Enabled);

					// Verify SaveClipForm across all themes + High Contrast.
					var plan = new ClipKeyframePlan(
						SourceFilePath: fakeMedia,
						RequestedStartMs: 5_200,
						RequestedEndMs: 12_400,
						ActualStartMs: 4_004,
						ActualStartSeconds: 4.004,
						FrameDurationMs: 33.37,
						HasExactKeyframeInfo: true,
						OutputExtension: ".mkv",
						ContainerChanged: true,
						Probe: null);

					foreach (var uiTheme in Enum.GetValues<UITheme>())
					{
						var colors = ThemeManager.GetThemeColors(uiTheme);
						using var dlg = new SaveClipForm(plan, new(), colors, (_, _) => Task.FromResult<ClipExportResult?>(null), (_, _) => Task.FromResult<ClipListResult?>(null), () => { });
						dlg.Show();
						Application.DoEvents();

						Assert.Contains("00:04.004", dlg.StartInfoLabelForTests.Text, StringComparison.Ordinal);
						Assert.Contains("00:05.200", dlg.StartInfoLabelForTests.Text, StringComparison.Ordinal);
						Assert.Equal(UiStrings.Get("SaveClip_ContainerMkvNotice"), dlg.SidecarNoticeLabelForTests.Text);
						Assert.False(string.IsNullOrWhiteSpace(dlg.ExactStartCheckBoxForTests.AccessibleName));
						Assert.False(string.IsNullOrWhiteSpace(dlg.SaveButtonForTests.AccessibleName));
						Assert.False(string.IsNullOrWhiteSpace(dlg.CancelButtonForTests.AccessibleName));
						Assert.True(ThemeManager.ContrastRatio(dlg.StartInfoLabelForTests.ForeColor, dlg.StartInfoLabelForTests.BackColor) >= 4.5);
						Assert.True(ThemeManager.ContrastRatio(dlg.SaveButtonForTests.ForeColor, dlg.SaveButtonForTests.BackColor) >= 4.5);

						dlg.ExactStartCheckBoxForTests.Checked = true;
						Application.DoEvents();
						Assert.Contains("00:05.200", dlg.StartInfoLabelForTests.Text, StringComparison.Ordinal);
						Assert.DoesNotContain("00:04.004", dlg.StartInfoLabelForTests.Text, StringComparison.Ordinal);
					}

					// Progress and cancel flow inside SaveClipForm.
					var tcs = new TaskCompletionSource<ClipExportResult?>();
					IProgress<int>? progress = null;
					var canceled = new ClipExportResult(false, null, 4_004, 12_400, false, UiStrings.Get("Status_SaveClipCanceled"));
					using (var dlg = new SaveClipForm(
						plan,
						new(),
						ThemeManager.GetThemeColors(UITheme.ModernDark),
						(_, p) => { progress = p; return tcs.Task; },
						(_, _) => Task.FromResult<ClipListResult?>(null),
						() => tcs.TrySetResult(canceled)))
					{
						dlg.Show();
						Application.DoEvents();
						var saveTask = dlg.StartSaveAsync();
						progress!.Report(55);
						Application.DoEvents();
						Assert.True(dlg.ProgressBarForTests.Visible);
						Assert.Equal(55, dlg.ProgressBarForTests.Value);
						Assert.False(dlg.SaveButtonForTests.Enabled);
						Assert.Same(dlg.CancelButtonForTests, dlg.ActiveControl);

						dlg.CancelButtonForTests.PerformClick();
						StaTestHelper.WaitPumping(saveTask);
						Assert.False(dlg.ProgressBarForTests.Visible);
						Assert.True(dlg.SaveButtonForTests.Enabled);
						Assert.Equal(canceled.Message, dlg.StatusLabelForTests.Text);
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		private static void AssertStreamCountsAndLanguages(string mediaPath, int expectedAudio, int expectedSubtitles)
		{
			var json = RunFfprobe("-v", "error", "-print_format", "json", "-show_streams", mediaPath);
			using var doc = JsonDocument.Parse(json);
			var streams = doc.RootElement.GetProperty("streams").EnumerateArray().ToList();
			var video = streams.Where(s => s.GetProperty("codec_type").GetString() == "video").ToList();
			var audio = streams.Where(s => s.GetProperty("codec_type").GetString() == "audio").ToList();
			var subs = streams.Where(s => s.GetProperty("codec_type").GetString() == "subtitle").ToList();

			Assert.Single(video);
			Assert.Equal(expectedAudio, audio.Count);
			Assert.Equal(expectedSubtitles, subs.Count);
			Assert.Equal("eng", audio[0].GetProperty("tags").GetProperty("language").GetString());
			Assert.Equal("fra", audio[1].GetProperty("tags").GetProperty("language").GetString());
		}

		private static void AssertPlaysInMainForm(string workDir, string clipPath)
		{
			var dataDir = Path.Combine(workDir, $"play_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dataDir);
			using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
			StaTestHelper.Run(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitUntil(() => form.IsReady, 60_000));
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = clipPath, Filename = Path.GetFileName(clipPath), Directory = workDir }
					});
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					var backend = form.PlaybackBackendForTests!;
					backend.Volume = 0;
					Assert.True(WaitUntil(() => backend.IsPlaying && backend.Length > 0 && backend.Time > 50, 15_000),
						$"Clip '{clipPath}' failed to play in LibVLC.");
					Assert.NotEqual(UiStrings.Get("Status_PlaybackError"), form.StatusLabelForTests.Text);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
		}

		private static bool WaitUntil(Func<bool> condition, int timeoutMs)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				if (condition()) return true;
				Thread.Sleep(10);
			}
			return condition();
		}
	}
}
