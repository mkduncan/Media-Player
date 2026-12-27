using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Measurements
{
	[Collection("MeasurementMedia")]
	public sealed class SaveClipMeasurementsTests
	{
		private sealed record VideoPacketSignature(int Size, string DataHash, double PtsSeconds);

		private readonly MeasurementMediaFixture _media;

		public SaveClipMeasurementsTests(MeasurementMediaFixture media)
		{
			_media = media;
		}

		[Fact]
		public async Task SaveClip_AllFourFiles_StreamCopy_MatchesPacketsKeyframeStartRotationAndPlays()
		{
			var outDir = Path.Combine(Path.GetTempPath(), $"mp_clip_copy_{Guid.NewGuid():N}");
			Directory.CreateDirectory(outDir);
			try
			{
				// Mid-GOP timestamps: 5,200 ms -> 12,400 ms (and VFR sparse window 3,500 ms -> 10,500 ms).
				foreach (var (name, sourcePath) in _media.AllFourFiles)
				{
					long pointAMs = name == "vfr_1080p" ? 3_500L : 5_200L;
					long pointBMs = name == "vfr_1080p" ? 10_500L : 12_400L;
					var sourceHashBefore = ComputeSha256Hex(sourcePath);

					var (plan, planError) = await ClipExporter.PlanClipAsync(sourcePath, pointAMs, pointBMs, CancellationToken.None);
					Assert.Null(planError);
					Assert.NotNull(plan);
					Assert.True(plan!.HasExactKeyframeInfo, $"{name}: expected ffprobe keyframe info.");
					Assert.True(plan.ActualStartMs <= pointAMs, $"{name}: keyframe start {plan.ActualStartMs} ms > A {pointAMs} ms.");
					Assert.Equal(".mp4", plan.OutputExtension);

					var destPath = Path.Combine(outDir, $"{name}_copy.mp4");
					var res = await ClipExporter.ExportAsync(sourcePath, destPath, pointAMs, pointBMs, exactStart: false, CancellationToken.None, existingPlan: plan);
					Assert.True(res.Succeeded, $"{name} stream copy failed: {res.Message}");
					Assert.True(File.Exists(destPath));
					Assert.Equal(sourceHashBefore, ComputeSha256Hex(sourcePath));

					// 1. FFmpeg decodes the full clip without errors.
					MeasurementMediaFixture.RunFfmpeg("-i", destPath, "-f", "null", "-");

					// 2. First picture of the finished clip is within 1 frame of what the dialog promised.
					var frameTimesMs = ReadVideoFrameTimesMs(sourcePath);
					int expectedFrameIdx = ClosestFrameIndex(frameTimesMs, plan.ActualStartSeconds * 1000.0);
					int actualFirstFrameNumber = ReadFirstClipFrameNumber(outDir, name + "_copy", destPath, expectPortrait: name == "rotated90_1080p");
					int actualFrameIdx = ClosestFrameIndex(frameTimesMs, MeasurementMediaFixture.FrameNumberToTimeMs(actualFirstFrameNumber));
					Assert.True(
						Math.Abs(actualFrameIdx - expectedFrameIdx) <= 1,
						$"{name}: stream copy started at frame index {actualFrameIdx} (N={actualFirstFrameNumber}, {MeasurementMediaFixture.FrameNumberToTimeMs(actualFirstFrameNumber):F1} ms), expected index {expectedFrameIdx} ({plan.ActualStartSeconds * 1000.0:F1} ms).");

					// 3. Rotation preserved on rotated90_1080p.
					if (name == "rotated90_1080p")
					{
						var clipProbe = await FfmpegProcessRunner.AnalyseMediaAsync(destPath, CancellationToken.None);
						Assert.Equal(90, Math.Abs(clipProbe.RotationDegrees));
					}

					// 4. Exact video packet equality between start and end (same container preserved).
					var origPackets = ReadVideoPacketSignatures(sourcePath);
					var clipPackets = ReadVideoPacketSignatures(destPath);
					Assert.True(clipPackets.Count > 50, $"{name}: expected >50 packets in clip, got {clipPackets.Count}.");
					int matchStart = origPackets.FindIndex(p => p.Size == clipPackets[0].Size && p.DataHash == clipPackets[0].DataHash);
					Assert.True(matchStart >= 0, $"{name}: clip's first video packet hash not found in original.");
					for (int i = 0; i < clipPackets.Count; i++)
					{
						Assert.True(
							matchStart + i < origPackets.Count &&
							origPackets[matchStart + i].Size == clipPackets[i].Size &&
							origPackets[matchStart + i].DataHash == clipPackets[i].DataHash,
							$"{name}: packet {i} differed from original packet {matchStart + i}.");
					}

					// 5. Clip plays cleanly in the program (real LibVLC).
					AssertPlaysInProgram(outDir, destPath);
				}
			}
			finally
			{
				try { Directory.Delete(outDir, recursive: true); } catch (IOException) { }
			}
		}

		[Fact]
		public async Task SaveClip_AllFourFiles_ExactStart_StartsWithinOneFrameOfAAndPlays()
		{
			var outDir = Path.Combine(Path.GetTempPath(), $"mp_clip_exact_{Guid.NewGuid():N}");
			Directory.CreateDirectory(outDir);
			try
			{
				foreach (var (name, sourcePath) in _media.AllFourFiles)
				{
					long pointAMs = name == "vfr_1080p" ? 3_500L : 5_200L;
					long pointBMs = pointAMs + 3_000L;

					var destPath = Path.Combine(outDir, $"{name}_exact.mp4");
					var res = await ClipExporter.ExportAsync(sourcePath, destPath, pointAMs, pointBMs, exactStart: true, CancellationToken.None);
					Assert.True(res.Succeeded, $"{name} exact start failed: {res.Message}");
					Assert.True(File.Exists(destPath));

					// 1. FFmpeg decodes the full clip without errors.
					MeasurementMediaFixture.RunFfmpeg("-i", destPath, "-f", "null", "-");

					// 2. First picture of the clip is within 1 frame of A.
					var frameTimesMs = ReadVideoFrameTimesMs(sourcePath);
					int expectedFrameIdx = ClosestFrameIndex(frameTimesMs, pointAMs);
					int actualFirstFrameNumber = ReadFirstClipFrameNumber(outDir, name + "_exact", destPath, expectPortrait: name == "rotated90_1080p");
					int actualFrameIdx = ClosestFrameIndex(frameTimesMs, MeasurementMediaFixture.FrameNumberToTimeMs(actualFirstFrameNumber));
					Assert.True(
						Math.Abs(actualFrameIdx - expectedFrameIdx) <= 1,
						$"{name}: exact clip started at frame index {actualFrameIdx} (N={actualFirstFrameNumber}, {MeasurementMediaFixture.FrameNumberToTimeMs(actualFirstFrameNumber):F1} ms), expected index {expectedFrameIdx} (A={pointAMs} ms).");

					// 3. For rotated90_1080p, FFmpeg baked the rotation upright with no rotation mark.
					if (name == "rotated90_1080p")
					{
						var clipProbe = await FfmpegProcessRunner.AnalyseMediaAsync(destPath, CancellationToken.None);
						Assert.Equal(1080, clipProbe.Width);
						Assert.Equal(1920, clipProbe.Height);
						Assert.Equal(0, clipProbe.RotationDegrees);
					}

					// 4. Clip plays cleanly in the program (real LibVLC).
					AssertPlaysInProgram(outDir, destPath);
				}
			}
			finally
			{
				try { Directory.Delete(outDir, recursive: true); } catch (IOException) { }
			}
		}

		[Fact]
		public async Task SaveClip_FullDisk_FailsCleanlyAndLeavesNoFileBehind()
		{
			using var identity = WindowsIdentity.GetCurrent();
			var principal = new WindowsPrincipal(identity);
			Assert.True(principal.IsInRole(WindowsBuiltInRole.Administrator),
				"Full-disk VHDX measurement test requires Administrator privileges (standard on windows-2025 CI runners).");

			var workDir = Path.Combine(Path.GetTempPath(), $"mp_clip_fulldisk_{Guid.NewGuid():N}");
			Directory.CreateDirectory(workDir);
			var vhdxPath = Path.Combine(workDir, "tiny.vhdx");
			var scriptPath = Path.Combine(workDir, "diskpart.txt");
			char driveLetter = PickFreeDriveLetter();
			bool attached = false;

			try
			{
				// Create a large uncompressed source clip (~25 MB) so it reliably exceeds the tiny VHDX free space.
				var bigSource = Path.Combine(workDir, "big_source.mkv");
				MeasurementMediaFixture.RunFfmpeg(
					"-f", "lavfi", "-i", "color=c=black:s=160x90:r=10:d=35",
					"-f", "lavfi", "-i", "anullsrc=r=96000:cl=stereo:d=35",
					"-c:v", "libx264", "-preset", "ultrafast", "-g", "10", "-pix_fmt", "yuv420p",
					"-c:a", "pcm_s32le",
					bigSource);

				File.WriteAllLines(scriptPath, new[]
				{
					$"create vdisk file=\"{vhdxPath}\" maximum=16 type=expandable",
					"attach vdisk",
					"create partition primary",
					"format fs=ntfs quick label=clipfull",
					$"assign letter={driveLetter}"
				});
				RunDiskpart(scriptPath);
				attached = true;

				var driveRoot = $"{driveLetter}:\\";
				var fillerPath = Path.Combine(driveRoot, "filler.bin");
				var driveInfo = new DriveInfo(driveLetter.ToString(CultureInfo.InvariantCulture));
				long bytesToFill = Math.Max(0L, driveInfo.AvailableFreeSpace - 128 * 1024);
				using (var fs = new FileStream(fillerPath, FileMode.Create, FileAccess.Write, FileShare.None))
				{
					var chunk = new byte[64 * 1024];
					long remaining = bytesToFill;
					while (remaining > 0)
					{
						int toWrite = (int)Math.Min(chunk.Length, remaining);
						fs.Write(chunk, 0, toWrite);
						remaining -= toWrite;
					}
				}

				var clipTarget = Path.Combine(driveRoot, "should_fail.mkv");
				var res = await ClipExporter.ExportAsync(bigSource, clipTarget, 1_000, 30_000, exactStart: false, CancellationToken.None);
				Assert.False(res.Succeeded, "Expected clip export onto a full disk to fail.");
				Assert.False(File.Exists(clipTarget), "Destination file must not exist after full-disk failure.");

				var remainingFiles = Directory.GetFiles(driveRoot)
					.Select(Path.GetFileName)
					.Where(n => !string.Equals(n, "filler.bin", StringComparison.OrdinalIgnoreCase))
					.ToList();
				Assert.Empty(remainingFiles);
			}
			finally
			{
				if (attached)
				{
					try
					{
						File.WriteAllLines(scriptPath, new[]
						{
							$"select vdisk file=\"{vhdxPath}\"",
							"detach vdisk"
						});
						RunDiskpart(scriptPath);
					}
					catch
					{
						// Best-effort cleanup of virtual drive.
					}
				}
				try { Directory.Delete(workDir, recursive: true); } catch (IOException) { }
			}
		}

		private static char PickFreeDriveLetter()
		{
			var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
			foreach (char c in new[] { 'Z', 'Y', 'X', 'W', 'V', 'U', 'T', 'S', 'R', 'Q' })
			{
				if (!used.Contains(c)) return c;
			}
			throw new InvalidOperationException("No free drive letter available for full-disk test.");
		}

		private static void RunDiskpart(string scriptPath)
		{
			var psi = new ProcessStartInfo("diskpart.exe")
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			psi.ArgumentList.Add("/s");
			psi.ArgumentList.Add(scriptPath);
			using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start diskpart.");
			var stdout = proc.StandardOutput.ReadToEnd();
			var stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(60_000), "diskpart timed out.");
			Assert.True(proc.ExitCode == 0, $"diskpart failed ({proc.ExitCode}): {stdout} {stderr}");
		}

		private static int ReadFirstClipFrameNumber(string tempDir, string label, string clipPath, bool expectPortrait)
		{
			var png = Path.Combine(tempDir, $"{label}_first.png");
			MeasurementMediaFixture.RunFfmpeg("-i", clipPath, "-frames:v", "1", png);
			using var bmp = new Bitmap(png);
			if (expectPortrait)
			{
				Assert.True(bmp.Width < bmp.Height, $"{label}: expected portrait upright first frame, got {bmp.Size}.");
			}
			else
			{
				Assert.True(bmp.Width > bmp.Height, $"{label}: expected landscape upright first frame, got {bmp.Size}.");
			}
			return MeasurementMediaFixture.ReadFrameNumber(bmp);
		}

		private static double[] ReadVideoFrameTimesMs(string mediaPath)
		{
			var json = MeasurementMediaFixture.RunFfprobe(
				"-v", "error",
				"-select_streams", "v:0",
				"-show_entries", "packet=pts_time,dts_time",
				"-of", "json",
				mediaPath);
			using var doc = JsonDocument.Parse(json);
			var times = new List<double>();
			foreach (var pkt in doc.RootElement.GetProperty("packets").EnumerateArray())
			{
				string text = pkt.TryGetProperty("pts_time", out var p) ? p.GetString()! : pkt.GetProperty("dts_time").GetString()!;
				times.Add(double.Parse(text, CultureInfo.InvariantCulture) * 1000.0);
			}
			times.Sort();
			return times.ToArray();
		}

		private static int ClosestFrameIndex(double[] frameTimesMs, double targetMs)
		{
			int best = 0;
			double bestDelta = double.MaxValue;
			for (int i = 0; i < frameTimesMs.Length; i++)
			{
				double d = Math.Abs(frameTimesMs[i] - targetMs);
				if (d < bestDelta)
				{
					bestDelta = d;
					best = i;
				}
			}
			return best;
		}

		private static List<VideoPacketSignature> ReadVideoPacketSignatures(string mediaPath)
		{
			var json = MeasurementMediaFixture.RunFfprobe(
				"-v", "error",
				"-select_streams", "v:0",
				"-show_packets",
				"-show_data_hash", "sha256",
				"-show_entries", "packet=pts_time,dts_time,size,data_hash",
				"-of", "json",
				mediaPath);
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

		private static string ComputeSha256Hex(string filePath)
		{
			using var fs = File.OpenRead(filePath);
			return Convert.ToHexString(SHA256.HashData(fs));
		}

		private static void AssertPlaysInProgram(string workDir, string clipPath)
		{
			var dataDir = Path.Combine(workDir, $"play_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dataDir);
			using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
			MeasurementMediaFixture.RunOnSta(() =>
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
					MeasurementMediaFixture.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					var backend = form.PlaybackBackendForTests!;
					backend.Volume = 0;
					Assert.True(WaitUntil(() => backend.IsPlaying && backend.Length > 0 && backend.Time > 50, 15_000),
						$"Clip '{clipPath}' did not start playing in LibVLC.");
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
