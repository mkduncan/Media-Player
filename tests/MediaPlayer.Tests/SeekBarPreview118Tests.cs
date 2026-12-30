using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class SeekBarPreview118Tests
	{
		[Theory]
		[InlineData(0, 1_000)]
		[InlineData(5_000, 1_000)]        // 1% is 50 ms -> clamped to 1 s
		[InlineData(30_000, 1_000)]       // 1% is 300 ms -> clamped to 1 s
		[InlineData(100_000, 1_000)]      // 1% is 1 s
		[InlineData(600_000, 6_000)]      // 10 min -> 6 s
		[InlineData(3_600_000, 36_000)]   // 1 hr -> 36 s
		[InlineData(7_200_000, 60_000)]   // 2 hr -> 72 s clamped to 60 s
		[InlineData(36_000_000, 60_000)]  // 10 hr -> clamped to 60 s
		public void SeekPreviewMath_ComputesOnePercentClampedBetweenOneSecondAndOneMinute(long durationMs, long expectedStepMs)
		{
			Assert.Equal(expectedStepMs, SeekPreviewMath.ComputeKeyboardStepMs(durationMs));
		}

		[Fact]
		public void SeekPreviewMath_StepsAndClampsToMediaBounds()
		{
			Assert.Equal(6_000, SeekPreviewMath.StepMarkerMs(0, 600_000, +1));
			Assert.Equal(0, SeekPreviewMath.StepMarkerMs(2_000, 600_000, -1));
			Assert.Equal(600_000, SeekPreviewMath.StepMarkerMs(598_000, 600_000, +1));
			Assert.Equal(0, SeekPreviewMath.StepMarkerMs(10_000, 0, +1));
		}

		[Fact]
		public void Mp4KeyframeIndex_FindNearestWithin_SelectsClosestOrReturnsNull()
		{
			var keyframes = new[] { 0.0, 2.0, 4.0, 6.0 };
			Assert.Equal(2.0, Mp4KeyframeIndex.FindNearestWithin(keyframes, 2.0, 0.485));
			Assert.Equal(2.0, Mp4KeyframeIndex.FindNearestWithin(keyframes, 2.40, 0.485));
			Assert.Equal(4.0, Mp4KeyframeIndex.FindNearestWithin(keyframes, 3.60, 0.485));
			Assert.Null(Mp4KeyframeIndex.FindNearestWithin(keyframes, 3.0, 0.485));
			Assert.Null(Mp4KeyframeIndex.FindNearestWithin(null, 2.0, 0.485));
			Assert.Null(Mp4KeyframeIndex.FindNearestWithin(Array.Empty<double>(), 2.0, 0.485));
		}

		[Fact]
		public void Mp4KeyframeIndex_ReturnsNullForUnsupportedOrCorruptFiles()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_kf_idx_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var mkvPath = Path.Combine(tempDir, "sample.mkv");
				File.WriteAllBytes(mkvPath, new byte[] { 0x1A, 0x45, 0xDF, 0xA3 });
				Assert.Null(Mp4KeyframeIndex.TryReadKeyframeSeconds(mkvPath));

				var badMp4 = Path.Combine(tempDir, "broken.mp4");
				File.WriteAllBytes(badMp4, new byte[] { 0x00, 0x00, 0x00, 0x08, (byte)'m', (byte)'o', (byte)'o', (byte)'v' });
				Assert.Null(Mp4KeyframeIndex.TryReadKeyframeSeconds(badMp4));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void SeekTrackBar_ChannelMapping_AgreesAcrossBookmarkTicksAndClientXConversions()
		{
			StaTestHelper.Run(() =>
			{
				using var host = new Form { Width = 520, Height = 120, StartPosition = FormStartPosition.Manual, Left = -2000, Top = -2000 };
				using var bar = new SeekTrackBar { Left = 10, Top = 10, Width = 460, Height = 32, Maximum = Constants.SeekBarMaxValue };
				host.Controls.Add(bar);
				host.Show();
				Application.DoEvents();

				bar.GetChannelBoundsForTests(out int trackLeft, out int trackWidth);
				Assert.True(trackWidth > 100);

				const long durationMs = 100_000;
				var marks = new[]
				{
					new VideoBookmark(1, @"C:\clip.mp4", "Start", 0, ""),
					new VideoBookmark(2, @"C:\clip.mp4", "Quarter", 25_000, ""),
					new VideoBookmark(3, @"C:\clip.mp4", "Middle", 50_000, ""),
					new VideoBookmark(4, @"C:\clip.mp4", "End", 100_000, "")
				};
				bar.SetBookmarkMarkers(marks, durationMs);

				// Every bookmark tick X must round-trip cleanly through ClientXToTimeMs using the exact same channel rule.
				foreach (var bm in marks)
				{
					int tickX = bar.GetMarkerClientX(bm.PositionMs)!.Value;
					Assert.Equal(tickX, bar.TimeMsToClientX(bm.PositionMs, durationMs));
					long roundTripMs = bar.ClientXToTimeMs(tickX, durationMs);
					Assert.InRange(Math.Abs(roundTripMs - bm.PositionMs), 0, 500);
				}

				// Endpoints clamp to [0, 1] at the channel edges, not the outer control edges.
				Assert.Equal(0.0, bar.ClientXToFraction(0), precision: 6);
				Assert.Equal(0.0, bar.ClientXToFraction(trackLeft), precision: 6);
				Assert.Equal(1.0, bar.ClientXToFraction(trackLeft + trackWidth), precision: 6);
				Assert.Equal(1.0, bar.ClientXToFraction(bar.Width), precision: 6);

				host.Close();
			});
		}

		[Fact]
		public async Task ThumbnailCache_SeekPreviews_UseSeekSubfolderHalfSecondKeysCapAndCleanCache()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_seek_cache_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				// Tiny 4 KB seek cap to exercise LRU pruning deterministically.
				using var cache = new ThumbnailCache(tempDir, (_, _) => Task.CompletedTask, maxDiskBytes: 1024 * 1024, maxSeekDiskBytes: 4096);
				Assert.Equal(Path.Combine(tempDir, "seek"), cache.SeekCacheDirectory);

				var t0 = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
				var t1 = t0.AddSeconds(5);

				// Same picture time produces the same path; another picture time or changed mtime produces a different path.
				string pA = cache.ComputeSeekPreviewCachePath(@"C:\v\clip.mp4", t0, SeekPreviewMath.ChoosePictureTimeMs(2_400, null, out _));
				string pB = cache.ComputeSeekPreviewCachePath(@"C:\v\clip.mp4", t0, SeekPreviewMath.ChoosePictureTimeMs(2_600, null, out _));
				string pC = cache.ComputeSeekPreviewCachePath(@"C:\v\clip.mp4", t0, SeekPreviewMath.ChoosePictureTimeMs(3_100, null, out _));
				string pD = cache.ComputeSeekPreviewCachePath(@"C:\v\clip.mp4", t1, SeekPreviewMath.ChoosePictureTimeMs(2_400, null, out _));
				Assert.Equal(pA, pB);
				Assert.NotEqual(pA, pC);
				Assert.NotEqual(pA, pD);
				Assert.StartsWith(cache.SeekCacheDirectory, pA, StringComparison.OrdinalIgnoreCase);

				// Store 3 valid PNG files totaling > 4 KB; LRU eviction trims back under cap.
				byte[] samplePng;
				using (var bmp = new Bitmap(64, 36))
				using (var ms = new MemoryStream())
				{
					using (var g = Graphics.FromImage(bmp)) g.Clear(Color.CornflowerBlue);
					bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
					samplePng = ms.ToArray();
				}

				// Pad payload beyond 2 KB each so 3 files exceed the 4 KB test cap.
				byte[] bigPayload = new byte[2400];
				Array.Fill(bigPayload, (byte)0x42);

				await cache.StoreSeekPreviewPngAsync(pA, samplePng);
				Assert.True(File.Exists(pA));
				using (var loaded = cache.TryLoadSeekPreviewBitmap(pA))
				{
					Assert.NotNull(loaded);
					Assert.Equal(64, loaded!.Width);
					Assert.Equal(36, loaded.Height);
				}

				string p1 = Path.Combine(cache.SeekCacheDirectory, "old1.png");
				string p2 = Path.Combine(cache.SeekCacheDirectory, "old2.png");
				string p3 = Path.Combine(cache.SeekCacheDirectory, "new3.png");
				await File.WriteAllBytesAsync(p1, bigPayload);
				File.SetLastAccessTimeUtc(p1, t0.AddMinutes(-10));
				await File.WriteAllBytesAsync(p2, bigPayload);
				File.SetLastAccessTimeUtc(p2, t0.AddMinutes(-5));
				await File.WriteAllBytesAsync(p3, bigPayload);
				File.SetLastAccessTimeUtc(p3, t0);

				var (countBefore, bytesBefore) = await cache.GetDiskUsageAsync();
				Assert.True(countBefore >= 3 && bytesBefore > 4096);

				int pruned = await cache.PruneDiskCacheAsync();
				Assert.True(pruned >= 2, $"Expected LRU pruning to remove older seek previews, pruned={pruned}.");
				var (_, bytesAfterPrune) = await cache.GetDiskUsageAsync();
				Assert.True(bytesAfterPrune <= 4096, $"Expected seek cache <= 4096 bytes after prune, got {bytesAfterPrune}.");

				// Clean Cache (DeleteAllAsync) removes everything in thumbnails\seek too.
				int failed = await cache.DeleteAllAsync();
				Assert.Equal(0, failed);
				var (countAfterDelete, bytesAfterDelete) = await cache.GetDiskUsageAsync();
				Assert.Equal(0, countAfterDelete);
				Assert.Equal(0, bytesAfterDelete);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void SeekPreviewForm_MeetsContrastAcrossAllThemes_DoesNotActivate_AndPassesClicksThrough()
		{
			StaTestHelper.Run(() =>
			{
				foreach (UITheme themeKind in Enum.GetValues<UITheme>())
				{
					var theme = ThemeManager.GetThemeColors(themeKind);
					double ratio = ThemeManager.ContrastRatio(
						SeekPreviewForm.ResolveTextColor(theme),
						SeekPreviewForm.ResolveBackgroundColor(theme));
					Assert.True(ratio >= 4.5, $"SeekPreviewForm text contrast below 4.5:1 for {themeKind}: {ratio:F2}:1.");
				}

				using var host = new Form { Width = 400, Height = 160, StartPosition = FormStartPosition.Manual, Left = 80, Top = 80 };
				using var bar = new SeekTrackBar { Left = 20, Top = 90, Width = 340, Height = 32 };
				host.Controls.Add(bar);
				host.Show();
				Application.DoEvents();

				using var preview = new SeekPreviewForm { Owner = host };
				preview.ApplyTheme(ThemeManager.GetThemeColors(UITheme.ModernDark));
				Assert.Equal(UiStrings.Get("SeekPreview_WindowTitle"), preview.Text);

				preview.ShowPreview(bar, 150, 42_000, picture: null, name: "Chorus", replacePicture: true);
				Application.DoEvents();

				Assert.True(preview.Visible);
				Assert.Equal("00:42", preview.CurrentTimeTextForTests);
				Assert.Equal("Chorus", preview.CurrentNameForTests);
				Assert.False(preview.HasPicture);
				Assert.True(preview.Bottom <= bar.PointToScreen(Point.Empty).Y + 2,
					$"Expected preview above seek bar (preview.Bottom={preview.Bottom}, bar.Top={bar.PointToScreen(Point.Empty).Y}).");

				// Verify WM_NCHITTEST returns HTTRANSPARENT (-1) so clicks pass through to the video/UI underneath.
				var msg = Message.Create(preview.Handle, 0x0084, IntPtr.Zero, IntPtr.Zero);
				var wndProc = typeof(Control).GetMethod("WndProc", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
				var args = new object[] { msg };
				wndProc.Invoke(preview, args);
				var resultMsg = (Message)args[0];
				Assert.Equal((IntPtr)(-1), resultMsg.Result);

				preview.HidePreview();
				Assert.False(preview.Visible);
				host.Close();
			});
		}

		[Fact]
		public void MainForm_SeekPreview_HoverTimeOnlyWithoutFfmpeg_BookmarkName_DragHides_AndKeyboardPreviewWorks()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_seek_ui_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				StaTestHelper.Run(() =>
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 100_000, Time = 10_000, HasMedia = true, IsPlaying = false, IsSeekable = true };
					using var form = new MainForm { SkipFileExistenceCheckForTests = true, ResolveFfmpegPathForTests = () => null };
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					Application.DoEvents();

					// Seed a bookmark at 25 s on the seek bar.
					var seekBar = form.SeekBarForTests;
					seekBar.SetBookmarkMarkers(
						new[] { new VideoBookmark(1, @"C:\demo.mp4", "Guitar Solo", 25_000, "") },
						100_000);

					// 1) Hover over the bookmark tick: same preview window shows bookmark name + time, time-only (no FFmpeg).
					int bmX = seekBar.TimeMsToClientX(25_000, 100_000);
					form.TriggerSeekHoverMoveForTests(bmX);
					Application.DoEvents();

					var preview = form.SeekPreviewFormForTests;
					Assert.NotNull(preview);
					Assert.True(preview!.Visible);
					Assert.Equal("00:25", preview.CurrentTimeTextForTests);
					Assert.Equal("Guitar Solo", preview.CurrentNameForTests);
					Assert.False(preview.HasPicture);

					// 2) Dragging hides the preview window (shows drag tooltip only).
					var onMouseDown = typeof(MainForm).GetMethod("SeekBar_MouseDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
					var onMouseUp = typeof(MainForm).GetMethod("SeekBar_MouseUp", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
					onMouseDown.Invoke(form, new object?[] { seekBar, new MouseEventArgs(MouseButtons.Left, 1, bmX, 8, 0) });
					Assert.False(form.IsSeekPreviewVisible);
					Assert.False(preview.Visible);
					onMouseUp.Invoke(form, new object?[] { seekBar, new MouseEventArgs(MouseButtons.Left, 1, bmX, 8, 0) });

					// 3) Keyboard ',' and '.' when Seek bar has focus: 1% of 100s = 1s steps + UIA announcement + Enter jumps + Esc closes without leaving fullscreen.
					seekBar.Focus();
					Application.DoEvents();
					Assert.True(seekBar.Focused);

					backend.Time = 24_000;

					var dotArgs = new KeyEventArgs(Keys.OemPeriod);
					form.InvokeKeyDownForTests(dotArgs);
					Assert.True(dotArgs.Handled);
					Assert.Equal(25_000, form.KeyboardSeekPreviewMsForTests);
					Assert.True(preview.Visible);
					Assert.Equal("00:25", preview.CurrentTimeTextForTests);
					Assert.Equal("Guitar Solo", preview.CurrentNameForTests);
					Assert.Contains("Guitar Solo", seekBar.LastAccessibilityAnnouncementForTests ?? string.Empty, StringComparison.Ordinal);

					// Pressing '.' again advances cleanly past the bookmark (never gets stuck on it!).
					var dotArgs2 = new KeyEventArgs(Keys.OemPeriod);
					form.InvokeKeyDownForTests(dotArgs2);
					Assert.True(dotArgs2.Handled);
					Assert.Equal(26_000, form.KeyboardSeekPreviewMsForTests);

					// Pressing ',' steps back by 1 s.
					var commaArgs = new KeyEventArgs(Keys.Oemcomma);
					form.InvokeKeyDownForTests(commaArgs);
					Assert.True(commaArgs.Handled);
					Assert.Equal(25_000, form.KeyboardSeekPreviewMsForTests);

					// Esc closes the preview WITHOUT leaving full screen.
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.F));
					Assert.True(form.IsFullscreenForTests);
					// Re-open keyboard preview while in fullscreen (simulate Esc order).
					seekBar.Focus();
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemPeriod));
					Assert.True(form.IsSeekPreviewVisible);

					var escArgs1 = new KeyEventArgs(Keys.Escape);
					form.InvokeKeyDownForTests(escArgs1);
					Assert.True(escArgs1.Handled);
					Assert.False(form.IsSeekPreviewVisible);
					Assert.True(form.IsFullscreenForTests, "First Esc while seek preview is open must NOT leave full screen.");

					var escArgs2 = new KeyEventArgs(Keys.Escape);
					form.InvokeKeyDownForTests(escArgs2);
					Assert.True(escArgs2.Handled);
					Assert.False(form.IsFullscreenForTests, "Second Esc after preview is closed leaves full screen.");

					// Step forward and press Enter -> jumps to marker time and closes preview.
					seekBar.Focus();
					backend.Time = 10_000;
					for (int i = 0; i < 5; i++)
					{
						form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemPeriod));
					}
					Assert.Equal(15_000, form.KeyboardSeekPreviewMsForTests);
					var enterArgs = new KeyEventArgs(Keys.Enter);
					form.InvokeKeyDownForTests(enterArgs);
					Assert.True(enterArgs.Handled);
					StaTestHelper.WaitPumping(Task.Delay(60));
					Assert.False(form.IsSeekPreviewVisible);
					Assert.Equal(15_000, backend.Time);

					form.Close();
				});
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void SeekPreviewService_BuildFfmpegArguments_UsesKeyframeFastSeekOrFastFlag()
		{
			var keyArgs = SeekPreviewService.BuildFfmpegArguments(@"C:\v\a.mp4", 10.2, snapKeyframeSeconds: 10.0);
			Assert.Contains("-noaccurate_seek", keyArgs);
			Assert.Contains("-frames:v", keyArgs);
			Assert.Contains("bmp", keyArgs);

			var accArgs = SeekPreviewService.BuildFfmpegArguments(@"C:\v\a.mp4", 11.0, snapKeyframeSeconds: null);
			Assert.DoesNotContain("-noaccurate_seek", accArgs);
			Assert.Contains("-flags2", accArgs);
			Assert.Contains("fast", accArgs);
			Assert.Contains("noref", accArgs);
			Assert.DoesNotContain("noref", keyArgs);
		}

		[Fact]
		public async Task Mp4KeyframeIndex_TruncatedCttsTable_ReturnsNullInsteadOfSpinning()
		{
			// Build a minimal valid MP4 moov with stts covering 10 samples, stss referencing sample 8,
			// and ctts covering only 3 samples (previously triggered an infinite loop).
			static byte[] Box(string type, params byte[][] payloads)
			{
				int total = 8 + payloads.Sum(p => p.Length);
				var buf = new byte[total];
				System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)total);
				System.Text.Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
				int pos = 8;
				foreach (var p in payloads)
				{
					p.CopyTo(buf, pos);
					pos += p.Length;
				}
				return buf;
			}

			static byte[] FullBox(string type, byte version, params uint[] words)
			{
				var payload = new byte[4 + (words.Length * 4)];
				payload[0] = version;
				for (int i = 0; i < words.Length; i++)
				{
					System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4 + (i * 4), 4), words[i]);
				}
				return Box(type, payload);
			}

			var mvhd = FullBox("mvhd", 0, 0, 0, 1000, 10000);
			var mdhd = FullBox("mdhd", 0, 0, 0, 1000, 10000);
			var hdlrPayload = new byte[12];
			System.Text.Encoding.ASCII.GetBytes("vide").CopyTo(hdlrPayload, 8);
			var hdlr = Box("hdlr", hdlrPayload);
			var stts = FullBox("stts", 0, 1, 10, 1000);      // 10 samples, delta 1000
			var stss = FullBox("stss", 0, 2, 1, 8);          // keyframes at sample 1 and sample 8

			byte[] BuildMoov(byte[] cttsBox) =>
				Box("moov", mvhd, Box("trak", Box("mdia", mdhd, hdlr, Box("minf", Box("stbl", stts, cttsBox, stss)))));

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_ctts_trunc_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				// Control: full ctts covering all 10 samples parses cleanly to [0.5s, 7.5s].
				var validMp4 = Path.Combine(tempDir, "valid_ctts.mp4");
				File.WriteAllBytes(validMp4, BuildMoov(FullBox("ctts", 0, 1, 10, 500)));
				var validKeys = Mp4KeyframeIndex.TryReadKeyframeSeconds(validMp4);
				Assert.NotNull(validKeys);
				Assert.Equal(2, validKeys!.Length);
				Assert.Equal(0.5, validKeys[0], precision: 3);
				Assert.Equal(7.5, validKeys[1], precision: 3);

				// Truncated ctts covering only 3 samples must return null promptly instead of looping forever.
				var truncMp4 = Path.Combine(tempDir, "truncated_ctts.mp4");
				File.WriteAllBytes(truncMp4, BuildMoov(FullBox("ctts", 0, 1, 3, 500)));
				var truncKeys = await Task.Run(() => Mp4KeyframeIndex.TryReadKeyframeSeconds(truncMp4)).WaitAsync(TimeSpan.FromSeconds(5));
				Assert.Null(truncKeys);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void MainForm_SeekPreview_KeyboardStepClearsStalePictureWhenMovingToNewBucket()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_seek_kb_clear_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				StaTestHelper.Run(() =>
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend { Length = 100_000, Time = 10_000, HasMedia = true, IsPlaying = false, IsSeekable = true };
					using var form = new MainForm
					{
						SkipFileExistenceCheckForTests = true,
						// Simulate FFmpeg available even though no real active media file exists (so extraction will return null).
						ResolveFfmpegPathForTests = () => @"C:\fake\ffmpeg.exe"
					};
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					Application.DoEvents();

					var seekBar = form.SeekBarForTests;
					seekBar.Focus();
					Application.DoEvents();

					// Open keyboard preview at 11 s and seed a picture onto it (simulating a previously loaded frame).
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemPeriod));
					var preview = form.SeekPreviewFormForTests;
					Assert.NotNull(preview);
					using var seeded = new Bitmap(64, 36);
					preview!.ShowPreview(seekBar, seekBar.TimeMsToClientX(11_000, 100_000), 11_000, new Bitmap(seeded), null, replacePicture: true);
					Assert.True(preview.HasPicture);

					// Step forward to 12 s (different 500 ms bucket): stale picture from 11 s must be cleared immediately.
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.OemPeriod));
					Application.DoEvents();
					Assert.Equal("00:12", preview.CurrentTimeTextForTests);
					Assert.False(preview.HasPicture, "Moving keyboard seek preview to a new position must clear the previous picture.");

					form.Close();
				});
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}
}
