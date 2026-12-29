using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using LibVLCSharp.Shared;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Measurements
{
	/// <summary>
	/// Guards the empirical LibVLC 3.0.24 MP4 display-matrix table for future LibVLC updates and verifies
	/// that all 8 ISO-BMFF orientations x all 4 user rotations match FFmpeg across on-screen playback,
	/// saved stills, exact-frame references, and thumbnails.
	/// </summary>
	public sealed class MirroredOrientationMeasurementsTests : IDisposable
	{
		private static readonly (string Name, string[] DisplayArgs, VideoTransform TrueOrientation)[] AllEightOrientations =
		{
			("rot0", Array.Empty<string>(), VideoTransform.None),
			("rot90", new[] { "-display_rotation", "90" }, VideoTransform.Rotate270),
			("rot180", new[] { "-display_rotation", "180" }, VideoTransform.Rotate180),
			("rot270", new[] { "-display_rotation", "270" }, VideoTransform.Rotate90),
			("rot0_hflip", new[] { "-display_hflip" }, VideoTransform.HFlip),
			("rot90_hflip", new[] { "-display_rotation", "90", "-display_hflip" }, VideoTransform.AntiTranspose),
			("rot180_hflip", new[] { "-display_rotation", "180", "-display_hflip" }, VideoTransform.VFlip),
			("rot270_hflip", new[] { "-display_rotation", "270", "-display_hflip" }, VideoTransform.Transpose)
		};

		private readonly ITestOutputHelper _output;
		private readonly string _dir;

		public MirroredOrientationMeasurementsTests(ITestOutputHelper output)
		{
			_output = output;
			_dir = Path.Combine(Path.GetTempPath(), $"mp_mirror_meas_{Guid.NewGuid():N}");
			Directory.CreateDirectory(_dir);
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
		}

		/// <summary>
		/// Guards <see cref="VideoOrientationTransform.GetVlcMp4DisplayOrientation"/> against future LibVLC
		/// updates: if a newer LibVLC begins honoring display-matrix mirrors natively, this test fails loudly
		/// so the transform table can be updated instead of double-flipping mirrored videos.
		/// </summary>
		[Fact]
		public void LibVlc_EightOrientations_MatchEmpiricalTable()
		{
			var files = GenerateAllEightOrientationMp4s();
			RunOnSta(() =>
			{
				Core.Initialize();
				using var libVlc = new LibVLC(VlcMediaOptions.BuildLibVlcStartupArguments(AudioNormalizationMode.None, VideoTransform.None));
				using var form = CreateHostForm(out var panel);
				using var backend = new LibVlcPlaybackBackend(libVlc);
				backend.NativePlayer!.Hwnd = panel.Handle;

				foreach (var entry in AllEightOrientations)
				{
					var path = files[entry.Name];
					var detected = VideoOrientationTransform.ReadContainerOrientationAsync(path).GetAwaiter().GetResult();
					Assert.Equal(entry.TrueOrientation, detected);

					var expectedVlc = VideoOrientationTransform.GetVlcMp4DisplayOrientation(entry.TrueOrientation);
					var expectedCorners = PermuteRgBw(expectedVlc);

					var capture = CaptureVlcPlayback(backend, panel, path, VideoTransform.None);
					Assert.Equal(expectedCorners, capture.ScreenCorners);
					Assert.Equal("RG/BW", capture.RawSnapshotCorners);
					Assert.Equal(expectedVlc, VideoOrientationTransform.Compose(
						ToTransform(capture.PictureTurn), VideoTransform.None));

					_output.WriteLine($"GUARD {entry.Name,-14} | true={entry.TrueOrientation,-13} | vlc={expectedVlc,-9} | screen={capture.ScreenCorners} | snap={capture.RawSnapshotCorners}");
				}
			});
		}

		/// <summary>
		/// Verifies all 8 orientations x all 4 user rotations (32 combinations): screen playback,
		/// saved still (with axis-swap reshot + PictureTurn), and ExactFrameReferences all match FFmpeg.
		/// Grouped by the 8 distinct LibVLC filter values so only 8 LibVLC instances are created.
		/// </summary>
		[Fact]
		public void AllEightOrientations_WithAllFourUserRotations_MatchFfmpegAcrossScreenStillAndExactFrame()
		{
			var files = GenerateAllEightOrientationMp4s();
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath()!;

			// Group the 32 (orientation, userRotation) pairs by the needed LibVLC filter value (8 distinct values).
			var byFilter = new Dictionary<VideoTransform, List<(string Name, VideoTransform TrueOrientation, VideoRotation UserRotation)>>();
			foreach (var entry in AllEightOrientations)
			{
				foreach (var userRot in Enum.GetValues<VideoRotation>())
				{
					var filter = VideoOrientationTransform.ComputeVlcFilter(entry.TrueOrientation, userRot);
					if (!byFilter.TryGetValue(filter, out var list))
					{
						list = new List<(string, VideoTransform, VideoRotation)>();
						byFilter[filter] = list;
					}
					list.Add((entry.Name, entry.TrueOrientation, userRot));
				}
			}

			int checkedCount = 0;
			RunOnSta(() =>
			{
				Core.Initialize();
				using var form = CreateHostForm(out var panel);

				foreach (var kv in byFilter)
				{
					var filter = kv.Key;
					using var libVlc = new LibVLC(VlcMediaOptions.BuildLibVlcStartupArguments(AudioNormalizationMode.None, filter));
					using var backend = new LibVlcPlaybackBackend(libVlc);
					backend.NativePlayer!.Hwnd = panel.Handle;

					foreach (var item in kv.Value)
					{
						var path = files[item.Name];
						var desired = VideoOrientationTransform.Compose(
							VideoOrientationTransform.FromUserRotation(item.UserRotation),
							item.TrueOrientation);

						// 1. FFmpeg reference (autorotate ON + user rotation filter).
						var userFilter = VideoOrientationTransform.ToFfmpegFilter(VideoOrientationTransform.FromUserRotation(item.UserRotation)) ?? "null";
						using var expectedBmp = RenderFfmpegFrame(ffmpeg, path, 1.5, userFilter);
						string expectedCorners = ReadCorners(expectedBmp, new Rectangle(0, 0, expectedBmp.Width, expectedBmp.Height));
						Assert.Equal(PermuteRgBw(desired), expectedCorners);

						// 2. Live LibVLC playback + saved still + exact-frame comparison.
						var capture = CaptureVlcPlayback(backend, panel, path, filter, pauseForExactCheck: true);

						// Screen corners and aspect orientation (portrait vs landscape) must match FFmpeg.
						Assert.True(
							capture.ScreenCorners == expectedCorners,
							$"{item.Name} + {item.UserRotation} (filter={filter}): screen={capture.ScreenCorners}, expected={expectedCorners}");
						Assert.True(
							(capture.ScreenBox.Width > capture.ScreenBox.Height) == (expectedBmp.Width > expectedBmp.Height),
							$"{item.Name} + {item.UserRotation} (filter={filter}): screenBox={capture.ScreenBox.Width}x{capture.ScreenBox.Height}, expected={expectedBmp.Width}x{expectedBmp.Height}");

						// Saved still (resizing when filter swaps axes, then applying backend.PictureTurn) must match exact size and corners.
						Assert.True(
							capture.StillSize == expectedBmp.Size,
							$"{item.Name} + {item.UserRotation} (filter={filter}): stillSize={capture.StillSize}, expected={expectedBmp.Size}");
						Assert.True(
							capture.StillCorners == expectedCorners,
							$"{item.Name} + {item.UserRotation} (filter={filter}): stillCorners={capture.StillCorners}, expected={expectedCorners}");

						// ExactFrameReferences loaded with the active filter must align with the paused raw snapshot.
						Assert.True(
							capture.ExactFrameMatched,
							$"{item.Name} + {item.UserRotation} (filter={filter}): ExactFrameReferences did not match paused snapshot.");

						checkedCount++;
					}
				}
			});

			Assert.Equal(32, checkedCount);
			_output.WriteLine($"MIRRORED_32_COMBOS_PASS=True checked={checkedCount}");
		}

		/// <summary>
		/// End-to-end MainForm check: verifies engine restarts happen only when the needed VLC transform
		/// changes, and that a mirrored front-camera video matches FFmpeg across Playback &gt; Rotation,
		/// exact jumps, saved stills, and on-screen display.
		/// </summary>
		[Fact]
		public void MainForm_MirroredFrontCamera_RestartsOnlyWhenNeededAndMatchesFfmpegAcrossRotations()
		{
			var files = GenerateAllEightOrientationMp4s();
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath()!;
			var dataDir = Path.Combine(_dir, "mainform_data");
			var stillsDir = Path.Combine(_dir, "mainform_stills");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(stillsDir);

			using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
			RunOnSta(() =>
			{
				using var form = new MainForm();
				form.SnapshotDirectoryForTests = stillsDir;
				form.Show();
				try
				{
					WaitPumping(() => form.IsReady, 60_000);
					Assert.True(form.IsReady, "MainForm did not reach ready state.");

					var rot0 = files["rot0"];
					var rot90Hflip = files["rot90_hflip"];
					var rot0Hflip = files["rot0_hflip"];
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = rot0, Filename = Path.GetFileName(rot0), Directory = _dir, DurationMs = 10_000, FrameRate = 30 },
						new VideoFileInfo { FilePath = rot90Hflip, Filename = Path.GetFileName(rot90Hflip), Directory = _dir, DurationMs = 10_000, FrameRate = 30 },
						new VideoFileInfo { FilePath = rot0Hflip, Filename = Path.GetFileName(rot0Hflip), Directory = _dir, DurationMs = 10_000, FrameRate = 30 }
					});

					// 1) Normal file: 0 restarts, running transform stays None.
					MeasurementMediaFixture.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.Equal(0, form.EngineReinitCountForTests);
					Assert.Equal(VideoTransform.None, form.RunningVlcTransformForTests);

					// 2) First mirrored file (rot90_hflip): exactly 1 restart (None -> VFlip).
					MeasurementMediaFixture.WaitPumping(form.PlayIndexForTestsAsync(1, allowResume: false));
					Assert.Equal(1, form.EngineReinitCountForTests);
					Assert.Equal(VideoTransform.VFlip, form.RunningVlcTransformForTests);

					// 3) Second mirrored file (rot0_hflip): still needs VFlip -> 0 additional restarts.
					MeasurementMediaFixture.WaitPumping(form.PlayIndexForTestsAsync(2, allowResume: false));
					Assert.Equal(1, form.EngineReinitCountForTests);
					Assert.Equal(VideoTransform.VFlip, form.RunningVlcTransformForTests);

					// 4) Back to rot90_hflip (still VFlip -> 0 additional restarts), pause, and check all 4 user rotations.
					MeasurementMediaFixture.WaitPumping(form.PlayIndexForTestsAsync(1, allowResume: false));
					Assert.Equal(1, form.EngineReinitCountForTests);
					var backend = form.PlaybackBackendForTests!;
					backend.Volume = 0;
					Assert.True(WaitPumping(() => backend.IsPlaying && backend.Length > 0 && backend.Time > 200, 15_000), "rot90_hflip did not start playing.");
					MeasurementMediaFixture.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(WaitPumping(() => !backend.IsPlaying, 5_000), "rot90_hflip did not pause.");
					PumpMs(250);

					var videoControl = FindDescendants(form).Single(c => c.AccessibleName == MediaPlayer.Resources.UiStrings.Get("Control_Video"));
					const long jumpMs = 3_500;

					foreach (var userRot in Enum.GetValues<VideoRotation>())
					{
						if (userRot != VideoRotation.Rotate0)
						{
							MeasurementMediaFixture.WaitPumping(form.ApplyRotationForTestsAsync(userRot));
							Assert.True(WaitPumping(() => form.PlaybackBackendForTests is { IsPlaying: false, HasMedia: true }, 10_000), $"rot90_hflip + {userRot}: backend did not pause after rotation restart.");
							PumpMs(200);
						}

						var expectedFilter = VideoOrientationTransform.ComputeVlcFilter(VideoTransform.AntiTranspose, userRot);
						Assert.Equal(expectedFilter, form.RunningVlcTransformForTests);

						Assert.True(MeasurementMediaFixture.WaitPumping(
							form.GoToTimeMsForTestsAsync(jumpMs, null, form.ActiveMediaGenerationForTests)));
						if (!form.IsPausedPictureAlignedForTests)
						{
							var logPath = Path.Combine(dataDir, "Logs", "app.log");
							var logTail = File.Exists(logPath)
								? string.Join(" | ", File.ReadAllLines(logPath).TakeLast(15))
								: "(no app.log)";
							var b = form.PlaybackBackendForTests;
							Assert.Fail($"rot90_hflip + {userRot}: exact frame alignment failed (running={form.RunningVlcTransformForTests}, active={form.ActiveVlcTransform}, isPlaying={b?.IsPlaying}, time={b?.Time}, len={b?.Length}, log=[{logTail}]).");
						}

						var userVf = VideoOrientationTransform.ToFfmpegFilter(VideoOrientationTransform.FromUserRotation(userRot)) ?? "null";
						using var expectedBmp = RenderFfmpegFrame(ffmpeg, rot90Hflip, jumpMs / 1000.0, userVf);
						var expectedCorners = ReadCorners(expectedBmp, new Rectangle(0, 0, expectedBmp.Width, expectedBmp.Height));

						var savedPath = MeasurementMediaFixture.WaitPumping(form.SaveStillFrameForTestsAsync());
						Assert.NotNull(savedPath);
						using (var still = new Bitmap(savedPath!))
						{
							Assert.Equal(expectedBmp.Size, still.Size);
							Assert.Equal(expectedCorners, ReadCorners(still, new Rectangle(0, 0, still.Width, still.Height)));
						}

						string screenCorners = WaitForScreenCorners(videoControl, expectedBmp.Size, expectedCorners);
						Assert.True(
							screenCorners == expectedCorners,
							$"rot90_hflip + {userRot}: screen={screenCorners}, expected={expectedCorners}, size={expectedBmp.Size}.");
					}

					// 5) Reset rotation to 0° and open normal rot0: engine restarts back to None cleanly.
					MeasurementMediaFixture.WaitPumping(form.ApplyRotationForTestsAsync(VideoRotation.Rotate0));
					int reinitsBeforeNormal = form.EngineReinitCountForTests;
					MeasurementMediaFixture.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					Assert.Equal(reinitsBeforeNormal + 1, form.EngineReinitCountForTests);
					Assert.Equal(VideoTransform.None, form.RunningVlcTransformForTests);
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});

			_output.WriteLine("MIRRORED_MAINFORM_E2E_PASS=True");
		}

		/// <summary>
		/// The program finds out from the file itself how a video has to be turned. Without FFmpeg and ffprobe on PATH all eight
		/// orientations are upright on the screen and in a saved still; with ffmpeg alone also after an exact jump and in the
		/// picture above the seek bar.
		/// </summary>
		[Theory]
		[InlineData(false)]
		[InlineData(true)]
		public void MainForm_AllEightOrientationsWithoutFfprobe_AreUpright(bool withFfmpeg)
		{
			var files = GenerateAllEightOrientationMp4s();
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath()!;
			var dataDir = Path.Combine(_dir, "data");
			var stillsDir = Path.Combine(_dir, "stills");
			var toolsDir = Path.Combine(_dir, "tools");
			foreach (var dir in new[] { dataDir, stillsDir, toolsDir }) Directory.CreateDirectory(dir);
			if (withFfmpeg) File.Copy(ffmpeg, Path.Combine(toolsDir, "ffmpeg.exe"));

			var oldPath = Environment.GetEnvironmentVariable("PATH");
			using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
			try
			{
				Environment.SetEnvironmentVariable("PATH", toolsDir + Path.PathSeparator + Environment.SystemDirectory);
				FfmpegBinaryResolver.ResetForTests();
				Assert.Null(FfmpegBinaryResolver.GetFfprobePath());
				Assert.Equal(withFfmpeg, FfmpegBinaryResolver.GetFfmpegPath() != null);
				RunOnSta(() =>
				{
					using var form = new MainForm();
					form.SnapshotDirectoryForTests = stillsDir;
					form.Show();
					try
					{
						Assert.True(WaitPumping(() => form.IsReady, 60_000), "MainForm did not reach ready state.");
						form.SetPlaylistForTests(AllEightOrientations
							.Select(o => new VideoFileInfo { FilePath = files[o.Name], Filename = Path.GetFileName(files[o.Name]), Directory = _dir, DurationMs = 10_000, FrameRate = 30 })
							.ToArray());
						var videoControl = FindDescendants(form).Single(c => c.AccessibleName == MediaPlayer.Resources.UiStrings.Get("Control_Video"));
						const long jumpMs = 3_500;
						for (int i = 0; i < AllEightOrientations.Length; i++)
						{
							var (name, _, trueOrientation) = AllEightOrientations[i];
							using var expected = RenderFfmpegFrame(ffmpeg, files[name], jumpMs / 1000.0, "null");
							var corners = ReadCorners(expected, new Rectangle(Point.Empty, expected.Size));
							Assert.Equal(PermuteRgBw(trueOrientation), corners);

							MeasurementMediaFixture.WaitPumping(form.PlayIndexForTestsAsync(i, allowResume: false));
							var backend = form.PlaybackBackendForTests!;
							backend.Volume = 0;
							Assert.True(WaitPumping(() => backend.IsPlaying && backend.Length > 0 && backend.Time > 200, 15_000), $"{name} did not start playing.");
							MeasurementMediaFixture.WaitPumping(form.TogglePlayPauseForTestsAsync());
							Assert.True(WaitPumping(() => !backend.IsPlaying, 5_000), $"{name} did not pause.");
							PumpMs(250);
							if (withFfmpeg)
							{
								Assert.True(MeasurementMediaFixture.WaitPumping(form.GoToTimeMsForTestsAsync(jumpMs, null, form.ActiveMediaGenerationForTests)));
								Assert.True(form.IsPausedPictureAlignedForTests, $"{name}: the exact frame was not reached.");
							}

							Assert.Equal(corners, WaitForScreenCorners(videoControl, expected.Size, corners));
							var saved = MeasurementMediaFixture.WaitPumping(form.SaveStillFrameForTestsAsync());
							Assert.NotNull(saved);
							using (var still = new Bitmap(saved!))
							{
								Assert.Equal(expected.Size, still.Size);
								Assert.Equal(corners, ReadCorners(still, new Rectangle(Point.Empty, still.Size)));
							}

							if (withFfmpeg)
							{
								MeasurementMediaFixture.WaitPumping(form.TriggerSeekHoverAndWaitPictureForTestsAsync(form.SeekBarForTests.Width / 2));
								var preview = form.SeekPreviewFormForTests!.DisplayBitmapForTests;
								Assert.True(preview != null, $"{name}: no picture above the seek bar.");
								Assert.Equal(expected.Width > expected.Height, preview!.Width > preview.Height);
								Assert.Equal(corners, ReadCorners(preview, new Rectangle(Point.Empty, preview.Size)));
							}
							_output.WriteLine($"NO_FFPROBE ffmpeg={withFfmpeg} {name,-14} {corners}");
						}
					}
					finally
					{
						form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				Environment.SetEnvironmentVariable("PATH", oldPath);
				FfmpegBinaryResolver.ResetForTests();
			}
		}

		/// <summary><b>Playback &gt; Rotation</b> turns the picture above the seek bar and the thumbnail as it turns the picture on the screen.</summary>
		[Fact]
		public void MainForm_FourRotationsOfEightOrientations_PreviewAndThumbnailAreAsOnTheScreen()
		{
			var files = GenerateAllEightOrientationMp4s();
			var dataDir = Path.Combine(_dir, "data");
			Directory.CreateDirectory(dataDir);
			using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
			RunOnSta(() =>
			{
				using var form = new MainForm();
				form.Show();
				try
				{
					Assert.True(WaitPumping(() => form.IsReady, 60_000), "MainForm did not reach ready state.");
					form.SetPlaylistForTests(AllEightOrientations
						.Select(o => new VideoFileInfo { FilePath = files[o.Name], Filename = Path.GetFileName(files[o.Name]), Directory = _dir, DurationMs = 10_000, FrameRate = 30 })
						.ToArray());
					form.SetPlaylistViewModeForTests(PlaylistViewMode.Thumbnails);
					var videoControl = FindDescendants(form).Single(c => c.AccessibleName == MediaPlayer.Resources.UiStrings.Get("Control_Video"));
					var upright = new Size(160, 128);
					var wrong = new List<string>();
					for (int i = 0; i < AllEightOrientations.Length; i++)
					{
						var (name, _, trueOrientation) = AllEightOrientations[i];
						MeasurementMediaFixture.WaitPumping(form.PlayIndexForTestsAsync(i, allowResume: false));
						form.PlaybackBackendForTests!.Volume = 0;
						Assert.True(WaitPumping(() => form.PlaybackBackendForTests is { IsPlaying: true, Length: > 0, Time: > 200 }, 15_000), $"{name} did not start playing.");
						MeasurementMediaFixture.WaitPumping(form.TogglePlayPauseForTestsAsync());
						Assert.True(WaitPumping(() => !form.PlaybackBackendForTests!.IsPlaying, 5_000), $"{name} did not pause.");
						foreach (var rotation in Enum.GetValues<VideoRotation>())
						{
							MeasurementMediaFixture.WaitPumping(form.ApplyRotationForTestsAsync(rotation));
							Assert.True(WaitPumping(() => form.PlaybackBackendForTests is { IsPlaying: false, HasMedia: true, Length: > 0 }, 10_000), $"{name} + {rotation} did not pause.");
							var shown = VideoOrientationTransform.Compose(VideoOrientationTransform.FromUserRotation(rotation), trueOrientation);
							var size = VideoOrientationTransform.SwapsAxes(shown) ? new Size(upright.Height, upright.Width) : upright;
							var screen = WaitForScreenCorners(videoControl, size, PermuteRgBw(shown));

							MeasurementMediaFixture.WaitPumping(form.TriggerSeekHoverAndWaitPictureForTestsAsync(form.SeekBarForTests.Width / 2));
							var preview = form.SeekPreviewFormForTests!.DisplayBitmapForTests;
							Assert.True(preview != null, $"{name} + {rotation}: no picture above the seek bar.");
							var previewCorners = ReadCorners(preview!, new Rectangle(Point.Empty, preview!.Size));

							Assert.True(WaitPumping(() => form.GetLoadedThumbnailForTests(files[name]) != null, 30_000), $"{name} + {rotation}: no thumbnail.");
							using var thumbnail = new Bitmap(form.GetLoadedThumbnailForTests(files[name])!);
							var thumbnailCorners = ReadCorners(thumbnail, Fit(size, thumbnail.Size));

							if (screen != PermuteRgBw(shown) || previewCorners != screen || thumbnailCorners != screen || preview.Width > preview.Height != size.Width > size.Height)
								wrong.Add($"{name} + {rotation}: screen={screen}, preview={previewCorners} {preview.Size}, thumbnail={thumbnailCorners}, expected={PermuteRgBw(shown)}");
						}
					}
					Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
				}
				finally
				{
					form.Close();
					Application.DoEvents();
				}
			});
			_output.WriteLine("ROTATED_PREVIEWS_32_PASS=True");
		}

		/// <summary>Reads the corners of the picture on the screen until they are the expected ones, for three seconds at most.</summary>
		private static string WaitForScreenCorners(Control videoControl, Size pictureSize, string expected)
		{
			string corners = "??/??";
			var deadline = Environment.TickCount64 + 3_000;
			while (corners != expected && Environment.TickCount64 < deadline)
			{
				using var shot = PrintControl(videoControl);
				var box = Fit(pictureSize, shot.Size);
				if (box.Width >= 40 && box.Height >= 40) corners = ReadCorners(shot, box);
				if (corners != expected) PumpMs(60);
			}
			return corners;
		}

		private static IEnumerable<Control> FindDescendants(Control parent) =>
			parent.Controls.Cast<Control>().SelectMany(c => FindDescendants(c).Prepend(c));

		private Dictionary<string, string> GenerateAllEightOrientationMp4s()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpeg), "ffmpeg.exe must be on PATH.");

			// 4-quadrant vivid outer corners (RG/BW) + wide middle binary frame-number strip (Y in [36..91]) so every frame is unique.
			const string filter =
				"format=rgb24," +
				"geq=" +
				"r='if(between(Y,36,91),if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16),if(lt(X,80),if(lt(Y,64),235,16),if(lt(Y,64),16,235)))':" +
				"g='if(between(Y,36,91),if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16),if(lt(X,80),16,235))':" +
				"b='if(between(Y,36,91),if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16),if(lt(Y,64),16,235))'," +
				"format=yuv420p";

			var baseMp4 = Path.Combine(_dir, "base.mp4");
			RunFfmpeg(ffmpeg!,
				"-f", "lavfi", "-i", "color=c=black:s=160x128:r=30000/1001:d=10",
				"-vf", filter,
				"-c:v", "libx264", "-g", "90", "-bf", "2", "-pix_fmt", "yuv420p", baseMp4);

			var map = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var entry in AllEightOrientations)
			{
				if (entry.DisplayArgs.Length == 0)
				{
					map[entry.Name] = baseMp4;
					continue;
				}
				var outPath = Path.Combine(_dir, $"{entry.Name}.mp4");
				var args = new List<string>(entry.DisplayArgs) { "-i", baseMp4, "-c", "copy", outPath };
				RunFfmpeg(ffmpeg!, args.ToArray());
				map[entry.Name] = outPath;
			}
			return map;
		}

		private sealed record CaptureResult(
			string ScreenCorners,
			Rectangle ScreenBox,
			string RawSnapshotCorners,
			string StillCorners,
			Size StillSize,
			RotateFlipType PictureTurn,
			bool ExactFrameMatched);

		private CaptureResult CaptureVlcPlayback(
			LibVlcPlaybackBackend backend,
			Panel panel,
			string path,
			VideoTransform activeFilter,
			bool pauseForExactCheck = false)
		{
			Assert.True(backend.OpenAndPlay(path, Array.Empty<string>(), 1.0f, 0));
			try
			{
				WaitPumping(() => backend.IsPlaying && backend.Time >= 400, 6_000);
				if (pauseForExactCheck)
				{
					backend.Time = 1500;
					WaitPumping(() => backend.Time >= 1400, 3_000);
					backend.Pause();
					WaitPumping(() => !backend.IsPlaying, 3_000);
					PumpMs(80);
					backend.NextFrame();
					PumpMs(120);
				}
				else
				{
					PumpMs(150);
				}

				// Capture screen via PrintWindow until valid 4 corners appear (ruling out black/grey startup frames).
				string screenCorners = "??/??";
				Rectangle screenBox = Rectangle.Empty;
				var screenDeadline = Environment.TickCount64 + 4_000;
				while (Environment.TickCount64 < screenDeadline)
				{
					using var screen = PrintControl(panel);
					screenBox = FindNonBlackBox(screen);
					if (screenBox.Width >= 40 && screenBox.Height >= 40)
					{
						var c = ReadCorners(screen, screenBox);
						if (!c.Contains('?'))
						{
							screenCorners = c;
							break;
						}
					}
					PumpMs(60);
				}

				// Capture raw snapshot (with retry loop as required for LibVLC 3 snapshot drops).
				var rawSnapPath = Path.Combine(_dir, $"raw_{Guid.NewGuid():N}.png");
				TakeSnapshotWithRetry(backend, rawSnapPath, 0, 0);
				string rawSnapCorners;
				Size rawSnapSize;
				using (var rawBmp = new Bitmap(rawSnapPath))
				{
					rawSnapSize = rawBmp.Size;
					rawSnapCorners = ReadCorners(rawBmp, new Rectangle(0, 0, rawBmp.Width, rawBmp.Height));
				}

				// Simulate SaveStillFrameAsync: reshot with swapped dimensions when activeFilter swaps axes, then apply PictureTurn.
				var stillPath = rawSnapPath;
				if (VideoOrientationTransform.SwapsAxes(activeFilter))
				{
					stillPath = Path.Combine(_dir, $"still_{Guid.NewGuid():N}.png");
					TakeSnapshotWithRetry(backend, stillPath, (uint)rawSnapSize.Height, (uint)rawSnapSize.Width);
				}

				var pictureTurn = backend.PictureTurn;
				string stillCorners;
				Size stillSize;
				using (var stillBmp = new Bitmap(stillPath))
				{
					if (pictureTurn != RotateFlipType.RotateNoneFlipNone)
					{
						stillBmp.RotateFlip(pictureTurn);
					}
					stillSize = stillBmp.Size;
					stillCorners = ReadCorners(stillBmp, new Rectangle(0, 0, stillBmp.Width, stillBmp.Height));
				}

				bool exactMatched = true;
				if (pauseForExactCheck)
				{
					var exactSnapPath = Path.Combine(_dir, $"exact_{Guid.NewGuid():N}.png");
					TakeSnapshotWithRetry(backend, exactSnapPath, 256, 0);
					FramePixels shown;
					using (var bmp = new Bitmap(exactSnapPath))
					{
						shown = FramePixels.FromBitmap(bmp);
					}
					long tMs = Math.Max(0L, backend.Time);
					var refs = ExactFrameReferences.LoadAsync(
						path, tMs, 30f, shown.Width, shown.Height, activeFilter, cropRatio: null, CancellationToken.None, leadMs: 1200, aheadMs: 1200)
						.GetAwaiter().GetResult();
					exactMatched = refs != null && refs.FindShown(shown, refs.IndexFor(tMs)) >= 0;
					try { File.Delete(exactSnapPath); } catch { }
				}

				try { File.Delete(rawSnapPath); } catch { }
				if (stillPath != rawSnapPath) { try { File.Delete(stillPath); } catch { } }

				return new CaptureResult(screenCorners, screenBox, rawSnapCorners, stillCorners, stillSize, pictureTurn, exactMatched);
			}
			finally
			{
				backend.Stop();
				backend.DetachAndDisposeMedia();
				PumpMs(60);
			}
		}

		private static void TakeSnapshotWithRetry(LibVlcPlaybackBackend backend, string path, uint width, uint height)
		{
			var deadline = Environment.TickCount64 + 3_000;
			while (Environment.TickCount64 < deadline)
			{
				if (backend.TakeSnapshot(path, width, height))
				{
					var fileDeadline = Environment.TickCount64 + 300;
					while (Environment.TickCount64 < fileDeadline)
					{
						if (File.Exists(path) && new FileInfo(path).Length > 0)
						{
							try
							{
								using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
								if (fs.Length > 0) return;
							}
							catch (IOException) { }
						}
						Thread.Sleep(20);
					}
				}
				PumpMs(40);
			}
			throw new TimeoutException($"LibVLC snapshot failed to write '{path}'.");
		}

		private static Form CreateHostForm(out Panel panel)
		{
			var form = new Form
			{
				Size = new Size(420, 420),
				StartPosition = FormStartPosition.Manual,
				Location = new Point(20, 20),
				FormBorderStyle = FormBorderStyle.None,
				ShowInTaskbar = false
			};
			panel = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
			form.Controls.Add(panel);
			form.Show();
			Application.DoEvents();
			return form;
		}

		private static Bitmap RenderFfmpegFrame(string ffmpeg, string path, double seconds, string vf)
		{
			var png = Path.Combine(Path.GetDirectoryName(path)!, $"ff_{Guid.NewGuid():N}.png");
			try
			{
				RunFfmpeg(ffmpeg,
					"-ss", seconds.ToString("F3", CultureInfo.InvariantCulture),
					"-i", path,
					"-frames:v", "1",
					"-vf", vf,
					png);
				using var tmp = new Bitmap(png);
				return new Bitmap(tmp);
			}
			finally
			{
				try { if (File.Exists(png)) File.Delete(png); } catch { }
			}
		}

		private static string PermuteRgBw(VideoTransform transform)
		{
			var map = new Dictionary<char, Color>
			{
				['R'] = Color.Red,
				['G'] = Color.Lime,
				['B'] = Color.Blue,
				['W'] = Color.White
			};
			var rev = map.ToDictionary(kv => kv.Value.ToArgb(), kv => kv.Key);
			using var bmp = new Bitmap(2, 2);
			bmp.SetPixel(0, 0, Color.Red);
			bmp.SetPixel(1, 0, Color.Lime);
			bmp.SetPixel(0, 1, Color.Blue);
			bmp.SetPixel(1, 1, Color.White);
			bmp.RotateFlip(VideoOrientationTransform.ToRotateFlipType(transform));
			return $"{rev[bmp.GetPixel(0, 0).ToArgb()]}{rev[bmp.GetPixel(1, 0).ToArgb()]}/{rev[bmp.GetPixel(0, 1).ToArgb()]}{rev[bmp.GetPixel(1, 1).ToArgb()]}";
		}

		private static VideoTransform ToTransform(RotateFlipType turn) => turn switch
		{
			RotateFlipType.Rotate90FlipNone => VideoTransform.Rotate90,
			RotateFlipType.Rotate180FlipNone => VideoTransform.Rotate180,
			RotateFlipType.Rotate270FlipNone => VideoTransform.Rotate270,
			RotateFlipType.RotateNoneFlipX => VideoTransform.HFlip,
			RotateFlipType.RotateNoneFlipY => VideoTransform.VFlip,
			RotateFlipType.Rotate90FlipX => VideoTransform.Transpose,
			RotateFlipType.Rotate270FlipX => VideoTransform.AntiTranspose,
			_ => VideoTransform.None
		};

		private static Rectangle Fit(Size picture, Size area)
		{
			double scale = Math.Min((double)area.Width / picture.Width, (double)area.Height / picture.Height);
			int width = (int)Math.Round(picture.Width * scale);
			int height = (int)Math.Round(picture.Height * scale);
			return new Rectangle((area.Width - width) / 2, (area.Height - height) / 2, width, height);
		}

		private static Bitmap PrintControl(Control control)
		{
			var bmp = new Bitmap(control.ClientSize.Width, control.ClientSize.Height);
			using var g = Graphics.FromImage(bmp);
			var hdc = g.GetHdc();
			try { PrintWindow(control.Handle, hdc, 2); }
			finally { g.ReleaseHdc(hdc); }
			return bmp;
		}

		private static Rectangle FindNonBlackBox(Bitmap bmp)
		{
			int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
			for (int y = 0; y < bmp.Height; y += 2)
			{
				for (int x = 0; x < bmp.Width; x += 2)
				{
					var c = bmp.GetPixel(x, y);
					if (c.R > 40 || c.G > 40 || c.B > 40)
					{
						if (x < minX) minX = x;
						if (y < minY) minY = y;
						if (x > maxX) maxX = x;
						if (y > maxY) maxY = y;
					}
				}
			}
			if (maxX <= minX || maxY <= minY) return Rectangle.Empty;
			return new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
		}

		private static string ReadCorners(Bitmap bmp, Rectangle box)
		{
			char At(double fx, double fy)
			{
				int px = Math.Clamp(box.X + (int)(box.Width * fx), 0, bmp.Width - 1);
				int py = Math.Clamp(box.Y + (int)(box.Height * fy), 0, bmp.Height - 1);
				var c = bmp.GetPixel(px, py);
				if (c.R > 150 && c.G > 150 && c.B > 150) return 'W';
				if (c.R > 150 && c.G < 100 && c.B < 100) return 'R';
				if (c.G > 150 && c.R < 100 && c.B < 100) return 'G';
				if (c.B > 150 && c.R < 100 && c.G < 100) return 'B';
				return '?';
			}

			// Sample at 14% / 86% so we always stay well inside the outer solid quadrants and clear of the center bar strip.
			return $"{At(0.14, 0.14)}{At(0.86, 0.14)}/{At(0.14, 0.86)}{At(0.86, 0.86)}";
		}

		private static void RunOnSta(Action action)
		{
			Exception? failure = null;
			var thread = new Thread(() =>
			{
				try { action(); }
				catch (Exception ex) { failure = ex; }
			});
			thread.SetApartmentState(ApartmentState.STA);
			thread.Start();
			thread.Join();
			if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
		}

		private static bool WaitPumping(Func<bool> predicate, int timeoutMs)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				if (predicate()) return true;
				Application.DoEvents();
				Thread.Sleep(25);
			}
			return predicate();
		}

		private static void PumpMs(int ms)
		{
			var deadline = Environment.TickCount64 + ms;
			while (Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				Thread.Sleep(15);
			}
		}

		private static void RunFfmpeg(string ffmpeg, params string[] args)
		{
			var psi = new ProcessStartInfo
			{
				FileName = ffmpeg,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardError = true
			};
			psi.ArgumentList.Add("-y");
			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel");
			psi.ArgumentList.Add("error");
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var p = Process.Start(psi)!;
			var stderr = p.StandardError.ReadToEnd();
			Assert.True(p.WaitForExit(30_000), "ffmpeg timed out.");
			Assert.True(p.ExitCode == 0, $"ffmpeg failed ({p.ExitCode}): {stderr}");
		}

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool PrintWindow(IntPtr window, IntPtr hdc, uint flags);
	}
}
