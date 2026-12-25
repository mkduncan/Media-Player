using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class WeakCoverageHardeningTests
	{
		[Fact]
		public void PlaybackNavigation_RebuildShuffledIndices_CoversEmptyAndValidPermutations()
		{
			var target = new List<int> { 99 };
			PlaybackNavigation.RebuildShuffledIndices(0, -1, target, out int emptyPos);
			Assert.Empty(target);
			Assert.Equal(-1, emptyPos);

			PlaybackNavigation.RebuildShuffledIndices(8, 3, target, out int pos);
			Assert.Equal(8, target.Count);
			Assert.Equal(Enumerable.Range(0, 8), target.OrderBy(i => i));
			Assert.InRange(pos, 0, 7);
			Assert.Equal(3, target[pos]);
		}

		[Fact]
		public void PlaybackNavigation_GetNextIndex_CoversSequentialShuffleAllRandomAndLoopModes()
		{
			int shufPos = -1;
			var deck = new List<int> { 2, 0, 1 };

			// Empty playlist always returns -1.
			Assert.Equal(-1, PlaybackNavigation.GetNextIndex(ShuffleMode.None, LoopMode.All, 0, 0, deck, ref shufPos, forward: true));

			// Sequential forward & backward with LoopMode.None vs LoopMode.All.
			Assert.Equal(1, PlaybackNavigation.GetNextIndex(ShuffleMode.None, LoopMode.None, 0, 3, deck, ref shufPos, forward: true));
			Assert.Equal(-1, PlaybackNavigation.GetNextIndex(ShuffleMode.None, LoopMode.None, 2, 3, deck, ref shufPos, forward: true));
			Assert.Equal(0, PlaybackNavigation.GetNextIndex(ShuffleMode.None, LoopMode.All, 2, 3, deck, ref shufPos, forward: true));
			Assert.Equal(-1, PlaybackNavigation.GetNextIndex(ShuffleMode.None, LoopMode.None, 0, 3, deck, ref shufPos, forward: false));
			Assert.Equal(2, PlaybackNavigation.GetNextIndex(ShuffleMode.None, LoopMode.All, 0, 3, deck, ref shufPos, forward: false));

			// ShuffleMode.Random: single item returns 0; multi-item never repeats currentIndex.
			Assert.Equal(0, PlaybackNavigation.GetNextIndex(ShuffleMode.Random, LoopMode.None, 0, 1, deck, ref shufPos, forward: true));
			for (int trial = 0; trial < 20; trial++)
			{
				int next = PlaybackNavigation.GetNextIndex(ShuffleMode.Random, LoopMode.None, 1, 3, deck, ref shufPos, forward: true);
				Assert.InRange(next, 0, 2);
				Assert.NotEqual(1, next);
			}

			// ShuffleMode.All: uninitialized position picks start/end, walks deck, respects LoopMode.None and LoopMode.All.
			shufPos = -1;
			Assert.Equal(2, PlaybackNavigation.GetNextIndex(ShuffleMode.All, LoopMode.None, 0, 3, deck, ref shufPos, forward: true));
			Assert.Equal(0, shufPos);
			Assert.Equal(0, PlaybackNavigation.GetNextIndex(ShuffleMode.All, LoopMode.None, 2, 3, deck, ref shufPos, forward: true));
			Assert.Equal(1, PlaybackNavigation.GetNextIndex(ShuffleMode.All, LoopMode.None, 0, 3, deck, ref shufPos, forward: true));
			Assert.Equal(-1, PlaybackNavigation.GetNextIndex(ShuffleMode.All, LoopMode.None, 1, 3, deck, ref shufPos, forward: true));
			Assert.Equal(2, shufPos); // Clamped at end.
			Assert.Equal(2, PlaybackNavigation.GetNextIndex(ShuffleMode.All, LoopMode.All, 1, 3, deck, ref shufPos, forward: true));
			Assert.Equal(0, shufPos); // Wrapped to start.
			Assert.Equal(-1, PlaybackNavigation.GetNextIndex(ShuffleMode.All, LoopMode.None, 2, 3, deck, ref shufPos, forward: false));
			Assert.Equal(1, PlaybackNavigation.GetNextIndex(ShuffleMode.All, LoopMode.All, 2, 3, deck, ref shufPos, forward: false));
			Assert.Equal(2, shufPos); // Wrapped backwards to end.

			shufPos = -1;
			Assert.Equal(1, PlaybackNavigation.GetNextIndex(ShuffleMode.All, LoopMode.None, 0, 3, deck, ref shufPos, forward: false));
			Assert.Equal(2, shufPos);
		}

		[Fact]
		public void PlaybackNavigation_GetNextVisibleIndex_CoversFilteredOutCurrentRowShuffleAllAndRandom()
		{
			var deck = new List<int> { 4, 1, 3, 0, 2 };
			var visible = new[] { 1, 3, 4 };
			int shufPos = -1;

			// Empty visible list returns -1.
			Assert.Equal(-1, PlaybackNavigation.GetNextVisibleIndex(Array.Empty<int>(), ShuffleMode.None, LoopMode.All, 0, deck, ref shufPos, forward: true));

			// Currently playing item (index 2) is filtered out: sequential navigation moves to next/prev visible relative to 2.
			Assert.Equal(3, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, 2, deck, ref shufPos, forward: true));
			Assert.Equal(1, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, 2, deck, ref shufPos, forward: false));
			// Filtered out past last visible item (index 5): LoopMode.None stops, LoopMode.All wraps.
			Assert.Equal(-1, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, 5, deck, ref shufPos, forward: true));
			Assert.Equal(1, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.All, 5, deck, ref shufPos, forward: true));
			// Filtered out before first visible item (index 0): LoopMode.None stops, LoopMode.All wraps.
			Assert.Equal(-1, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, 0, deck, ref shufPos, forward: false));
			Assert.Equal(4, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.All, 0, deck, ref shufPos, forward: false));
			// No current selection (-1): starts at first/last visible.
			Assert.Equal(1, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, -1, deck, ref shufPos, forward: true));
			Assert.Equal(4, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.None, LoopMode.None, -1, deck, ref shufPos, forward: false));

			// ShuffleMode.Random stays strictly inside visible indices.
			Assert.Equal(3, PlaybackNavigation.GetNextVisibleIndex(new[] { 3 }, ShuffleMode.Random, LoopMode.None, 3, deck, ref shufPos, forward: true));
			for (int trial = 0; trial < 20; trial++)
			{
				int picked = PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.Random, LoopMode.None, 3, deck, ref shufPos, forward: true);
				Assert.Contains(picked, visible);
				Assert.NotEqual(3, picked);
			}

			// ShuffleMode.All skips hidden indices (0, 2) in shuffled deck [4, 1, 3, 0, 2].
			shufPos = -1;
			Assert.Equal(4, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.All, LoopMode.None, -1, deck, ref shufPos, forward: true));
			Assert.Equal(1, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.All, LoopMode.None, 4, deck, ref shufPos, forward: true));
			Assert.Equal(3, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.All, LoopMode.None, 1, deck, ref shufPos, forward: true));
			Assert.Equal(-1, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.All, LoopMode.None, 3, deck, ref shufPos, forward: true));
			Assert.Equal(4, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.All, LoopMode.All, 3, deck, ref shufPos, forward: true));
			Assert.Equal(3, PlaybackNavigation.GetNextVisibleIndex(visible, ShuffleMode.All, LoopMode.All, 4, deck, ref shufPos, forward: false));
		}

		[Theory]
		[InlineData(VideoRotation.Rotate0, "0°")]
		[InlineData(VideoRotation.Rotate90, "90°")]
		[InlineData(VideoRotation.Rotate180, "180°")]
		[InlineData(VideoRotation.Rotate270, "270°")]
		public void MainForm_DescribeRotation_CoversAllFourAngles(VideoRotation rotation, string expected)
		{
			Assert.Equal(expected, MainForm.DescribeRotation(rotation));
		}

		[Fact]
		public void MainForm_ColumnsAndSortMenus_SupportHideShowResetMultiLevelSortAndLastColumnGuard()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_cols_sort_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					// Exercise View > Columns hide, re-show, and reset.
					form.PopulateColumnsMenuForTests();
					var initialCount = form.PlaylistViewForTests.Columns.Count;
					Assert.True(initialCount > 2);

					var durationCol = form.ColumnsMenuForTests.DropDownItems
						.OfType<ToolStripMenuItem>()
						.Single(m => m.Text == "Duration");
					Assert.True(durationCol.Checked);
					durationCol.PerformClick();
					Assert.Equal(initialCount - 1, form.PlaylistViewForTests.Columns.Count);

					// Re-populate and re-show Duration.
					form.PopulateColumnsMenuForTests();
					durationCol = form.ColumnsMenuForTests.DropDownItems
						.OfType<ToolStripMenuItem>()
						.Single(m => m.Text == "Duration");
					Assert.False(durationCol.Checked);
					durationCol.PerformClick();
					Assert.Equal(initialCount, form.PlaylistViewForTests.Columns.Count);

					// Hide all but one column and confirm the last remaining visible column cannot be hidden.
					while (true)
					{
						form.PopulateColumnsMenuForTests();
						var hideable = form.ColumnsMenuForTests.DropDownItems
							.OfType<ToolStripMenuItem>()
							.FirstOrDefault(m => m.Checked && m.Enabled && m.Text != "Reset Columns to Default");
						if (hideable == null) break;
						hideable.PerformClick();
					}
					Assert.Single(form.PlaylistViewForTests.Columns);

					// Reset Columns to Default restores full default column set.
					form.PopulateColumnsMenuForTests();
					var resetItem = form.ColumnsMenuForTests.DropDownItems
						.OfType<ToolStripMenuItem>()
						.Single(m => m.Text == "Reset Columns to Default");
					resetItem.PerformClick();
					Assert.Equal(initialCount, form.PlaylistViewForTests.Columns.Count);

					// Exercise View > Sort By: Sort Descending, Set as Sort #2 (Ascending), Clear All Sort Levels.
					form.PopulateSortByMenuForTests();
					var durationSort = form.SortByMenuForTests.DropDownItems
						.OfType<ToolStripMenuItem>()
						.Single(m => m.Text == "Duration");
					durationSort.DropDownItems.OfType<ToolStripMenuItem>().Single(m => m.Text == "Sort Descending").PerformClick();
					Assert.Equal("duration", form.PrimarySortColumnKeyForTests);

					form.PopulateSortByMenuForTests();
					var fileSizeSort = form.SortByMenuForTests.DropDownItems
						.OfType<ToolStripMenuItem>()
						.Single(m => m.Text == "File Size");
					fileSizeSort.DropDownItems.OfType<ToolStripMenuItem>().Single(m => m.Text == "Set as Sort #2 (Ascending)").PerformClick();
					Assert.Equal("duration", form.PrimarySortColumnKeyForTests);

					form.PopulateSortByMenuForTests();
					form.SortByMenuForTests.DropDownItems.OfType<ToolStripMenuItem>().Single(m => m.Text == "Clear All Sort Levels").PerformClick();
					Assert.Null(form.PrimarySortColumnKeyForTests);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_FaceAnalysisOptInSwitches_RespectConsentDeclineAndToggleWhenAccepted()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_face_switches_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					var allMenuItems = EnumerateMenuItems(form.MainMenuStrip!).ToList();
					var ageGenderItem = allMenuItems.Single(m => m.Text == "Estimate Age and Gender");
					var raceItem = allMenuItems.Single(m => m.Text == "Estimate Race / Ethnicity");
					var autoScanItem = allMenuItems.Single(m => m.Text == "Auto-Scan Added Videos for Faces");
					var linkItem = allMenuItems.Single(m => m.Text == "Link Face Subjects Across Videos");

					// 1. Declining consent blocks every consent-gated face switch.
					int promptCalls = 0;
					form.FaceConsentPromptOverride = _ => { promptCalls++; return false; };
					ageGenderItem.PerformClick();
					raceItem.PerformClick();
					autoScanItem.PerformClick();
					Assert.Equal(3, promptCalls);
					Assert.False(ageGenderItem.Checked);
					Assert.False(raceItem.Checked);
					Assert.False(autoScanItem.Checked);

					// 2. Accepting consent once allows toggling switches on and back off cleanly without prompting again.
					form.FaceConsentPromptOverride = _ => { promptCalls++; return true; };
					ageGenderItem.PerformClick();
					Assert.Equal(4, promptCalls);
					Assert.True(ageGenderItem.Checked);
					raceItem.PerformClick();
					autoScanItem.PerformClick();
					linkItem.PerformClick();
					Assert.Equal(4, promptCalls); // Consent already persisted after first accept.
					Assert.True(raceItem.Checked);
					Assert.True(autoScanItem.Checked);
					Assert.True(linkItem.Checked);

					// Toggle all back off.
					ageGenderItem.PerformClick();
					raceItem.PerformClick();
					autoScanItem.PerformClick();
					linkItem.PerformClick();
					Assert.False(ageGenderItem.Checked);
					Assert.False(raceItem.Checked);
					Assert.False(autoScanItem.Checked);
					Assert.False(linkItem.Checked);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_RotationMenuItems_UpdateRotationAndStatusWithoutCrashing()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_media_opts_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 100_000 };
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);

					var allMenuItems = EnumerateMenuItems(form.MainMenuStrip!).ToList();
					var rot90 = allMenuItems.Single(m => m.Text == "90°");
					var rot180 = allMenuItems.Single(m => m.Text == "180°");
					var rot270 = allMenuItems.Single(m => m.Text == "270°");
					var rot0 = allMenuItems.Single(m => m.Text == "0°");

					void WaitUntil(Func<bool> predicate, string message)
					{
						var sw = System.Diagnostics.Stopwatch.StartNew();
						while (!predicate() && sw.ElapsedMilliseconds < 15_000)
						{
							Application.DoEvents();
							Thread.Sleep(5);
						}
						Assert.True(predicate(), $"{message} Status: '{form.StatusLabelForTests.Text}'.");
					}

					// 1. Idle rotation changes update menu check state and status text without reloading.
					rot90.PerformClick();
					WaitUntil(() => rot90.Checked && (form.StatusLabelForTests.Text ?? string.Empty).Contains("90°", StringComparison.Ordinal), "Expected 90° rotation menu checked and status updated.");
					Assert.Empty(backend.PlayedFiles);

					// Re-selecting same rotation is a no-op that preserves checked state.
					rot90.PerformClick();
					WaitUntil(() => rot90.Checked, "Expected 90° rotation to remain checked.");

					// 2. Rotating while paused reloads the current clip, restores its position, and keeps it paused.
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = @"C:\videos\rot.mp4", Filename = "rot.mp4", Directory = @"C:\videos", Extension = ".mp4", DurationMs = 100_000 }
					});
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(backend.IsPlaying);
					backend.Position = 0.42f;
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.False(backend.IsPlaying);
					int playedBeforePausedRotate = backend.PlayedFiles.Count;

					rot180.PerformClick();
					WaitUntil(() => rot180.Checked && !rot90.Checked && backend.PlayedFiles.Count == playedBeforePausedRotate + 1, "Expected 180° rotation to reload paused media.");
					Assert.False(backend.IsPlaying);
					Assert.Equal(0.42f, backend.Position, precision: 3);

					// 3. Rotating while playing reloads the current clip, restores position, and keeps playing.
					StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
					Assert.True(backend.IsPlaying);
					backend.Position = 0.65f;
					int playedBeforePlayingRotate = backend.PlayedFiles.Count;

					rot270.PerformClick();
					WaitUntil(() => rot270.Checked && !rot180.Checked && backend.PlayedFiles.Count == playedBeforePlayingRotate + 1, "Expected 270° rotation to reload playing media.");
					Assert.True(backend.IsPlaying);
					Assert.Equal(0.65f, backend.Position, precision: 3);

					rot0.PerformClick();
					WaitUntil(() => rot0.Checked && !rot270.Checked, "Expected 0° rotation checked.");
					Assert.Equal("0°", MainForm.DescribeRotation(VideoRotation.Rotate0));
					Assert.Equal("90°", MainForm.DescribeRotation(VideoRotation.Rotate90));
					Assert.Equal("180°", MainForm.DescribeRotation(VideoRotation.Rotate180));
					Assert.Equal("270°", MainForm.DescribeRotation(VideoRotation.Rotate270));
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void FaceOverlayForm_PaintAndBuildLabel_RendersBoxesAndHandlesAllLabelCombinations()
		{
			// BuildLabel combinations: detection-only, age+gender, age-only, gender-only, uncertain, dash placeholders.
			var face = new TrackedFace { Id = 4, AgeLabel = "25-35", GenderLabel = "Female" };
			Assert.Equal("#4", FaceOverlayForm.BuildLabel(face, includeAgeGender: false));
			Assert.Equal("#4 25-35F", FaceOverlayForm.BuildLabel(face, includeAgeGender: true));

			face.AgeLabel = "—";
			face.GenderLabel = "Male";
			Assert.Equal("#4 M", FaceOverlayForm.BuildLabel(face, includeAgeGender: true));

			face.AgeLabel = "30-40";
			face.GenderLabel = "—";
			Assert.Equal("#4 30-40", FaceOverlayForm.BuildLabel(face, includeAgeGender: true));

			face.AgeLabel = "uncertain";
			face.GenderLabel = "uncertain";
			Assert.Equal("#4 ??", FaceOverlayForm.BuildLabel(face, includeAgeGender: true));

			face.AgeLabel = "—";
			face.GenderLabel = "—";
			Assert.Equal("#4", FaceOverlayForm.BuildLabel(face, includeAgeGender: true));

			// Paint FaceOverlayForm onto a bitmap across display modes and verify pixels are drawn.
			StaTestHelper.Run(() =>
			{
				using var overlay = new FaceOverlayForm
				{
					Size = new Size(320, 240),
					VideoDisplaySize = new SizeF(160f, 120f),
					DrawBoxes = true,
					ShowLabels = true,
					Items = new[]
					{
						new FaceOverlayItem(1, new RectangleF(0.25f, 0.25f, 0.50f, 0.50f), "#1 30F"),
						new FaceOverlayItem(2, new RectangleF(0.01f, 0.01f, 0.001f, 0.001f), "#2") // Tiny box skipped (< 2 px)
					}
				};

				foreach (var mode in new[] { VideoDisplayMode.FitFrame, VideoDisplayMode.Stretch, VideoDisplayMode.Native })
				{
					overlay.DisplayMode = mode;
					using var bmp = new Bitmap(320, 240);
					overlay.DrawToBitmap(bmp, new Rectangle(0, 0, 320, 240));
					// Confirm gold/black overlay pixels were actually painted (not just the green TransparencyKey background).
					bool foundPaintedPixel = false;
					for (int y = 0; y < bmp.Height && !foundPaintedPixel; y += 2)
					{
						for (int x = 0; x < bmp.Width; x += 2)
						{
							var c = bmp.GetPixel(x, y);
							if (!(c.R == 0 && c.G == 255 && c.B == 0))
							{
								foundPaintedPixel = true;
								break;
							}
						}
					}
					Assert.True(foundPaintedPixel, $"Expected FaceOverlayForm to draw bounding box pixels in {mode} mode.");
				}
			});
		}

		[Fact]
		public void VideoFaceLayoutMapper_MapsPixelAndNormalizedRectsAcrossDisplayModes()
		{
			var client = new Rectangle(0, 0, 800, 600);

			// Invalid inputs return empty rectangle.
			Assert.Equal(RectangleF.Empty, VideoFaceLayoutMapper.ComputeVideoDisplayRectangle(0, 100, client, VideoDisplayMode.FitFrame, false));
			Assert.Equal(RectangleF.Empty, VideoFaceLayoutMapper.MapVideoRectToOverlay(new RectangleF(10, 10, 20, 20), 0, 100, client, VideoDisplayMode.FitFrame, false));
			Assert.Equal(RectangleF.Empty, VideoFaceLayoutMapper.MapNormalizedRectToOverlay(new RectangleF(0.1f, 0.1f, 0.2f, 0.2f), new SizeF(0, 0), client, VideoDisplayMode.FitFrame));

			// FitFrame letterboxing: 1600x800 (2:1) inside 800x600 -> 800x400 centered at y=100.
			var fit = VideoFaceLayoutMapper.ComputeVideoDisplayRectangle(1600, 800, client, VideoDisplayMode.FitFrame, false);
			Assert.Equal(new RectangleF(0, 100, 800, 400), fit);

			var mappedPx = VideoFaceLayoutMapper.MapVideoRectToOverlay(new RectangleF(800, 400, 200, 100), 1600, 800, client, VideoDisplayMode.FitFrame, false);
			Assert.Equal(new RectangleF(400, 300, 100, 50), mappedPx);

			// Stretch fills full client area.
			var stretch = VideoFaceLayoutMapper.ComputeVideoDisplayRectangle(1600, 800, client, VideoDisplayMode.Stretch, false);
			Assert.Equal(new RectangleF(0, 0, 800, 600), stretch);

			// Native centers unscaled video size.
			var native = VideoFaceLayoutMapper.ComputeVideoDisplayRectangle(400, 300, client, VideoDisplayMode.Native, false);
			Assert.Equal(new RectangleF(200, 150, 400, 300), native);
		}

		[Fact]
		public void FaceOnnxModelManager_ValidationAndPreferredCacheFallbacks_FailClosedOnInvalidInputs()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_model_mgr_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);

				// Empty isolated profile defaults to MIT YuNet and Apache-2.0 SFace.
				Assert.Equal(FaceOnnxModelManager.YuNetFileName, FaceOnnxModelManager.GetPreferredCachedDetectorFileName());
				Assert.Equal(FaceOnnxModelManager.SFaceRecognitionFileName, FaceOnnxModelManager.GetPreferredCachedRecognitionFileName());

				// Null / missing / undersized files fail IsValidOnnxFile.
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(null));
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(Path.Combine(tempDir, "missing.onnx")));

				var tiny = Path.Combine(tempDir, "tiny.onnx");
				File.WriteAllBytes(tiny, new byte[512]);
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(tiny));

				// Git-LFS pointer file padded above 4 KB is still rejected.
				var lfsPointer = Path.Combine(tempDir, "lfs.onnx");
				var lfsBytes = Encoding.ASCII.GetBytes("version https://git-lfs.github.com/spec/v1\n" + new string('0', 5000));
				File.WriteAllBytes(lfsPointer, lfsBytes);
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(lfsPointer));

				// Valid-sized file with unknown model filename or wrong hash fails closed.
				var dummy = Path.Combine(tempDir, "unpinned_model.onnx");
				File.WriteAllBytes(dummy, new byte[8192]);
				Assert.True(FaceOnnxModelManager.IsValidOnnxFile(dummy));
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(dummy));
				Assert.False(FaceOnnxModelManager.VerifyModelFileStrict(dummy));
				Assert.False(FaceOnnxModelManager.VerifyModelFileStrict(dummy, FaceOnnxModelManager.YuNetFileName));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void TrackedFace_AttributeHistoryRingBuffer_CapsAtMaxAttributeHistory()
		{
			var tracked = new TrackedFace { Id = 1 };
			for (int i = 0; i < TrackedFace.MaxAttributeHistory + 5; i++)
			{
				tracked.AddAttributeObservation(new FaceObservation { FrameIndex = i, TimestampMs = i * 100 });
			}
			var snap = tracked.GetAttributeHistorySnapshot();
			Assert.Equal(TrackedFace.MaxAttributeHistory, snap.Count);
			Assert.Equal(5, snap[0].FrameIndex);
			Assert.Equal(TrackedFace.MaxAttributeHistory + 4, snap[^1].FrameIndex);
		}

		private static IEnumerable<ToolStripMenuItem> EnumerateMenuItems(MenuStrip strip)
		{
			foreach (var item in strip.Items.OfType<ToolStripMenuItem>())
			{
				foreach (var nested in EnumerateMenuItem(item))
				{
					yield return nested;
				}
			}
		}

		private static IEnumerable<ToolStripMenuItem> EnumerateMenuItem(ToolStripMenuItem item)
		{
			yield return item;
			foreach (var child in item.DropDownItems.OfType<ToolStripMenuItem>())
			{
				foreach (var nested in EnumerateMenuItem(child))
				{
					yield return nested;
				}
			}
		}

		[Fact]
		public void MainForm_AddPathsAsync_ReportsMissingPathsAndHandlesM3uPlaylists()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_add_paths_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					// Missing-only paths report a clear status without throwing.
					StaTestHelper.WaitPumping(form.AddPathsAsync(new[] { Path.Combine(tempDir, "does-not-exist.mp4") }));
					Assert.Equal("Folder or file not found", form.StatusLabelForTests.Text);

					// M3U playlist + direct file paths expand cleanly (with scanner uninitialized in test backend mode).
					var clipPath = Path.Combine(tempDir, "sample.mp4");
					File.WriteAllText(clipPath, "stub");
					var m3uPath = Path.Combine(tempDir, "list.m3u");
					File.WriteAllText(m3uPath, $"#EXTM3U{Environment.NewLine}{clipPath}{Environment.NewLine}");

					StaTestHelper.WaitPumping(form.AddPathsAsync(new[] { m3uPath, clipPath }));
					Assert.Equal("Scanner unavailable", form.StatusLabelForTests.Text);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void PlaylistColumns_ExtendedSpecsAndTagAliases_BuildRowsCompareAndFilterAccurately()
		{
			var older = new VideoFileInfo
			{
				FilePath = @"C:\media\doc\earth.mkv",
				Filename = "earth.mkv",
				Directory = @"C:\media\doc",
				Extension = ".mkv",
				Title = "Planet Earth",
				Artist = "Narrator A",
				Album = "Nature Series",
				Genre = "Documentary",
				Comment = "4K master",
				DurationMs = 120_000,
				Width = 3840,
				Height = 2160,
				FrameRate = 29.97,
				AspectRatio = "16:9",
				PixelFormat = "yuv420p",
				FormatName = "matroska",
				VideoCodec = "hevc",
				VideoBitrate = 18_000_000,
				HasAudio = true,
				AudioCodec = "opus",
				AudioChannels = 6,
				AudioSampleRate = 48_000,
				AudioBitrate = 384_000,
				FileSize = 500_000_000,
				CreationDate = new DateTime(2025, 1, 10, 0, 0, 0, DateTimeKind.Utc),
				LastModified = new DateTime(2025, 1, 11, 0, 0, 0, DateTimeKind.Utc),
				LastAccessed = new DateTime(2025, 1, 12, 0, 0, 0, DateTimeKind.Utc),
				FileHash = "abc123",
				ThumbnailPath = @"C:\cache\thumb.jpg",
				LastScanned = new DateTime(2025, 1, 13, 0, 0, 0, DateTimeKind.Utc),
				ScanCount = 3,
				ProbingError = false,
				Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["studio"] = "WildFilm" }
			};

			var newer = new VideoFileInfo
			{
				FilePath = @"C:\media\clips\short.mp4",
				Filename = "short.mp4",
				Directory = @"C:\media\clips",
				Extension = ".mp4",
				DurationMs = 15_000,
				Width = 1280,
				Height = 720,
				FrameRate = 0,
				FormatName = "mp4",
				VideoCodec = "h264",
				HasAudio = false,
				AudioCodec = string.Empty,
				FileSize = 10_000_000,
				ScanCount = 1,
				ProbingError = true,
				ProbeErrorMessage = "Truncated moov atom"
			};
			older.Metadata[FaceScanMetadata.SubjectsCountKey] = "1";
			older.Metadata[FaceScanMetadata.SubjectsSummaryKey] = "Subject 1 (30-40, uncertain gender, White)";
			older.Metadata[FaceScanMetadata.UncertainKey] = "gender,race";

			var extendedSpecs = PlaylistColumns.GetSpecs(extended: true);
			var olderRow = PlaylistColumns.BuildRow(older, extended: true);
			var newerRow = PlaylistColumns.BuildRow(newer, extended: true);
			Assert.Equal(extendedSpecs.Count, olderRow.Count);
			Assert.Equal(extendedSpecs.Count, newerRow.Count);
			Assert.Equal("Planet Earth", olderRow[PlaylistColumns.IndexOfKey("displayName", extended: true)]);
			Assert.Equal("short.mp4", newerRow[PlaylistColumns.IndexOfKey("displayName", extended: true)]);
			Assert.Equal(-1, PlaylistColumns.IndexOfKey("nonexistentColumn", extended: true));

			// Every extended column compares consistently in ascending and descending order without throwing.
			for (int i = 0; i < extendedSpecs.Count; i++)
			{
				int asc = PlaylistColumns.Compare(older, newer, i, extended: true, SortOrder.Ascending);
				int desc = PlaylistColumns.Compare(older, newer, i, extended: true, SortOrder.Descending);
				Assert.Equal(-asc, desc);
			}
			Assert.Equal(0, PlaylistColumns.Compare(older, newer, -1, extended: true, SortOrder.Ascending));
			Assert.Equal(0, PlaylistColumns.Compare(older, newer, extendedSpecs.Count + 1, extended: true, SortOrder.Ascending));

			// Tag alias coverage across non-face fields, unknown-tag fallback, and standalone include:uncertain.
			Assert.True(PlaylistColumns.MatchesFilter(older, "name:Planet", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "title:Earth", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "artist:Narrator", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "album:Nature", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "genre:Doc", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "comment:4K", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "file:earth.mkv", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "folder:media\\doc", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "path:earth.mkv", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "ext:.mkv", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "container:matroska", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "vcodec:hevc", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "acodec:opus", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "res:3840x2160", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "meta:WildFilm", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(older, "unknownTag:nope", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(older, "include:uncertain", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(newer, "include:uncertain", PlaylistFilterField.All));
		}
	}

	[Collection("DiskDatabase")]
	public sealed class DiskDatabaseQueryAndExportTests
	{
		[Fact]
		public async Task PersistentDiskDatabase_QueryTableStatsAndCsvExport_EscapesSpecialCharactersAndFilters()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_db_export_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var dbPath = Path.Combine(tempDir, "test_cache.db");
				using var db = PersistentDiskDatabase.CreateIsolatedForTests(dbPath, tempDir);

				var mediaDir = Path.Combine(tempDir, "clips");
				Directory.CreateDirectory(mediaDir);
				var clipA = Path.Combine(mediaDir, "alpha, part1.mp4");
				var clipB = Path.Combine(mediaDir, "beta_plain.mp4");
				File.WriteAllText(clipA, "a");
				File.WriteAllText(clipB, "b");

				await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = clipA,
					Filename = Path.GetFileName(clipA),
					Directory = mediaDir,
					FileSize = 1024,
					DurationMs = 5000,
					LastModified = File.GetLastWriteTimeUtc(clipA),
					Title = "Intro, \"Part 1\""
				});
				await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = clipB,
					Filename = Path.GetFileName(clipB),
					Directory = mediaDir,
					FileSize = 2048,
					DurationMs = 8000,
					LastModified = File.GetLastWriteTimeUtc(clipB),
					Title = "Second Clip"
				});
				await db.CacheDirectoryScanAsync(mediaDir, new List<string> { clipA, clipB }, 0, 2, isComplete: true);

				var mediaStats = await db.GetTableStatsAsync("MediaCache");
				Assert.Equal(2, mediaStats.rows);
				var dirStats = await db.GetTableStatsAsync("DirectoryCache");
				Assert.Equal(1, dirStats.rows);

				var allMedia = await db.QueryTableAsync("MediaCache", "");
				Assert.Equal(2, allMedia.Rows.Count);

				var filtered = await db.QueryTableAsync("MediaCache", "alpha");
				Assert.Single(filtered.Rows);

				var dirRows = await db.QueryTableAsync("DirectoryCache", "clips");
				Assert.Single(dirRows.Rows);

				var csvPath = Path.Combine(tempDir, "export.csv");
				await db.ExportTableAsync("MediaCache", "alpha", csvPath, CancellationToken.None);
				Assert.True(File.Exists(csvPath));
				var csvText = await File.ReadAllTextAsync(csvPath);
				// Verify RFC-4180 style quote escaping around values with commas and double quotes.
				Assert.Contains("\"alpha, part1.mp4\"", csvText, StringComparison.Ordinal);
				Assert.Contains("\"Intro, \"\"Part 1\"\"\"", csvText, StringComparison.Ordinal);
				Assert.DoesNotContain("beta_plain.mp4", csvText, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
