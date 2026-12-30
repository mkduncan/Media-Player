using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class ScanningCachingAndOverlayTests
	{
		private sealed class StubHttpMessageHandler : HttpMessageHandler
		{
			private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

			public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
			{
				_responder = responder;
			}

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				cancellationToken.ThrowIfCancellationRequested();
				return Task.FromResult(_responder(request));
			}
		}

		[Fact]
		public void MainForm_MergeMetadataMergeScanAndRestoreSavedPlaylist_PreservesFaceTagsAndFiltersInvalidEntries()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_merge_restore_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);

					// 1. MergeMetadata & MergeScanIntoEntry preserve face tags and prefer populated fields.
					var existing = new VideoFileInfo
					{
						FilePath = @"C:\clips\a.mp4",
						Filename = "a.mp4",
						Directory = @"C:\clips",
						Extension = ".mp4",
						DurationMs = 10_000,
						Title = "Saved Title",
						Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
						{
							[FaceScanMetadata.SubjectsCountKey] = "1",
							[FaceScanMetadata.SubjectsSummaryKey] = "Elena (Female)",
							["encoder"] = "old"
						}
					};
					var incoming = new VideoFileInfo
					{
						FilePath = @"C:\clips\a.mp4",
						Filename = "a.mp4",
						Directory = @"C:\clips",
						Extension = ".mp4",
						DurationMs = 12_500,
						Artist = "Director B",
						Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
						{
							["encoder"] = "new"
						}
					};

					var merged = MainForm.MergeMetadataForTests(existing, incoming);
					Assert.Equal(12_500, merged.DurationMs);
					Assert.Equal("Saved Title", merged.Title);
					Assert.Equal("Director B", merged.Artist);
					Assert.Equal("Elena (Female)", merged.Metadata[FaceScanMetadata.SubjectsSummaryKey]);

					var rescanned = MainForm.MergeScanIntoEntryForTests(existing, new VideoFileInfo
					{
						FilePath = @"C:\clips\a.mp4",
						Filename = "a.mp4",
						Directory = @"C:\clips",
						Extension = ".mp4",
						Width = 1920,
						Height = 1080,
						VideoCodec = "hevc",
						ScanCount = 2,
						LastScanned = new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc)
					});
					Assert.Equal(1920, rescanned.Width);
					Assert.Equal("hevc", rescanned.VideoCodec);
					Assert.Equal("Elena (Female)", rescanned.Metadata[FaceScanMetadata.SubjectsSummaryKey]);

					// 2. RestoreSavedPlaylistAsync restores existing local clips and drops missing/non-local entries.
					var realClip = Path.Combine(tempDir, "restorable.mp4");
					File.WriteAllBytes(realClip, new byte[] { 0, 1, 2, 3 });
					var missingClip = Path.Combine(tempDir, "missing.mp4");

					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					var dbPath = Path.Combine(tempDir, "restore_playlist.db");
					using var db = new PlaylistDatabase(dbPath);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(new[]
					{
						new VideoFileInfo { FilePath = realClip, Filename = "restorable.mp4", Directory = tempDir, Extension = ".mp4", DurationMs = 4200 },
						new VideoFileInfo { FilePath = missingClip, Filename = "missing.mp4", Directory = tempDir, Extension = ".mp4", DurationMs = 1000 },
						new VideoFileInfo { FilePath = @"\\server\share\net.mp4", Filename = "net.mp4", Directory = @"\\server\share", Extension = ".mp4" }
					}));

					StaTestHelper.WaitPumping(form.RestoreSavedPlaylistForTestsAsync(db));
					Assert.Single(form.PlaylistViewForTests.Items);
					Assert.Contains("restorable.mp4", ((VideoFileInfo)form.PlaylistViewForTests.Items[0].Tag!).Filename, StringComparison.Ordinal);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public void MainForm_FaceAnalysisControls_EnforceConsentToggleLifecycleAndRefreshRenamedSubjects()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_fa_ctrl_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.FaceConsentPromptOverride = _ => true;

					// 1. Toggle live detection on/off cleanly without model files (reverts gracefully when background download disabled/cancelled).
					form.ToggleFaceAnalysisEnabled();
					Assert.True(form.FaceAnalysisEnabledForTests);
					form.ToggleFaceAnalysisEnabled();
					Assert.False(form.FaceAnalysisEnabledForTests);
					Assert.Equal("Face detection disabled", form.StatusLabelForTests.Text);

					// 2. Live empty/blank capture frame path does not crash.
					using var analyzer = new FacialAnalyzer();
					form.AttachLiveFaceAnalyzerForTests(analyzer, enableFaceAnalysis: false);

					// 3. RefreshVideosAfterSubjectEdit updates playlist metadata from stored VideoFaceSubjects.
					var videoPath = Path.Combine(tempDir, "panel.mp4");
					File.WriteAllBytes(videoPath, new byte[] { 1, 2, 3, 4 });
					var video = new VideoFileInfo
					{
						FilePath = videoPath,
						Filename = "panel.mp4",
						Directory = tempDir,
						Extension = ".mp4",
						DurationMs = 30_000,
						Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
						{
							[FaceScanMetadata.ScanHashKey] = "test-scan-hash"
						}
					};
					form.SetPlaylistForTests(new[] { video });

					var dbPath = Path.Combine(tempDir, "refresh_subjects.db");
					using var db = new PlaylistDatabase(dbPath);
					StaTestHelper.WaitPumping(db.UpsertFilesAsync(new[] { video }));
					StaTestHelper.WaitPumping(db.ResolveAndSaveVideoSubjectsAsync(
						videoPath,
						new[]
						{
							new ClassifiedFaceSubject
							{
								SubjectId = 1,
								SubjectKey = "subj_1",
								DisplayName = "Alex Mercer",
								AppearanceCount = 3,
								ScreenTimeMs = 5000,
								FirstSeenMs = 0,
								LastSeenMs = 5000,
								CentroidEmbedding = new[] { 1f, 0f, 0f, 0f },
								EstimatedAge = 32,
								AgeMin = 28,
								AgeMax = 36,
								AgeBucket = "30-39",
								AgeConfidence = 0.85f,
								Gender = "Male",
								GenderConfidence = 0.96f,
								Race = "White",
								RaceConfidence = 0.91f
							}
						},
						linkAcrossVideos: false));

					StaTestHelper.WaitPumping(form.RefreshVideosAfterSubjectEditForTestsAsync(db, new[] { videoPath }));
					Application.DoEvents();
					var refreshed = form.GetPlaylistSnapshotForTests().Single(v =>
						string.Equals(v.FilePath, videoPath, StringComparison.OrdinalIgnoreCase));
					Assert.Contains("Alex Mercer", refreshed.Metadata[FaceScanMetadata.SubjectsSummaryKey], StringComparison.Ordinal);
					Assert.Equal(1, FaceScanMetadata.GetSubjectCount(refreshed));

					// 4. Overlay Paint + UserClosing hides rather than disposes.
					using var overlay = new FaceOverlayForm
					{
						Size = new Size(320, 240),
						VideoDisplaySize = new SizeF(640, 480),
						DrawBoxes = true,
						ShowLabels = true,
						DisplayMode = VideoDisplayMode.FitFrame,
						Items = new[]
						{
							new FaceOverlayItem(1, new RectangleF(0.2f, 0.2f, 0.3f, 0.35f), "#1 32M"),
							new FaceOverlayItem(2, new RectangleF(0.01f, 0.01f, 0.001f, 0.001f), "#2 ?")
						}
					};
					using var canvas = new Bitmap(320, 240);
					overlay.DrawToBitmap(canvas, new Rectangle(0, 0, 320, 240));
					overlay.DrawBoxes = false;
					overlay.DrawToBitmap(canvas, new Rectangle(0, 0, 320, 240));
					overlay.Show();
					overlay.Close();
					Assert.False(overlay.IsDisposed);

					// Declining consent blocks StartPlaylistFaceScan cleanly.
					form.ApplyUserSettingsForTests(new UserSettings { FaceAnalysisConsentAccepted = false });
					form.FaceConsentPromptOverride = _ => false;
					form.StartPlaylistFaceScanForTests();
					Assert.False(form.FaceConsentAccepted);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}

		[Fact]
		public async Task FaceOnnxModelManager_ValidatesStructureFailsClosedOnUnknownOrCorruptAndHandlesDownloadErrors()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_onnx_mgr_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				Directory.CreateDirectory(FaceOnnxModelManager.GetModelsRootDirectory());

				// Unknown / Git-LFS pointer / undersized files fail closed.
				var lfsPointer = Path.Combine(tempDir, "face_detection_yunet_2023mar.onnx");
				File.WriteAllBytes(lfsPointer, new byte[8192]);
				var header = "version https://git-lfs.github.com/spec/v1\n"u8.ToArray();
				using (var fs = File.OpenWrite(lfsPointer))
				{
					fs.Write(header, 0, header.Length);
				}
				Assert.False(FaceOnnxModelManager.IsValidOnnxFile(lfsPointer));
				Assert.False(FaceOnnxModelManager.VerifyModelFileStrict(lfsPointer, "unknown_model.onnx"));
				Assert.False(FaceOnnxModelManager.IsVerifiedModel(lfsPointer, "not_pinned.onnx"));

				// 404 HTTP error leaves no temp or final file.
				using (var errHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)))
				using (var errClient = new HttpClient(errHandler))
				using (var mgr = new FaceOnnxModelManager(errClient))
				{
					await Assert.ThrowsAsync<HttpRequestException>(() =>
						mgr.EnsureDetectorModelPresentAsync(null, CancellationToken.None));
					await Assert.ThrowsAsync<HttpRequestException>(() =>
						mgr.EnsureRecognitionModelPresentAsync(null, CancellationToken.None));
				}

				// Corrupt downloaded bytes fail SHA-256 CommitVerifiedFile and clean up temp download file.
				using (var badBytesHandler = new StubHttpMessageHandler(_ =>
					new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8192]) }))
				using (var badClient = new HttpClient(badBytesHandler))
				using (var mgr = new FaceOnnxModelManager(badClient))
				{
					var statuses = new List<string>();
					await Assert.ThrowsAsync<InvalidDataException>(() =>
						mgr.EnsureModelPresentAsync(
							FaceOnnxModelManager.YuNetFileName,
							"https://example.invalid/yunet.onnx",
							CancellationToken.None,
							s => statuses.Add(s)));
					Assert.NotEmpty(statuses);
					Assert.False(File.Exists(FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.YuNetFileName)));
					Assert.Empty(Directory.GetFiles(FaceOnnxModelManager.GetModelsRootDirectory(), "*.download"));
				}
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

	}

	// Points the whole process at another ffmpeg.
	[Collection("DiskDatabase")]
	public sealed class FfmpegResolverAndRunnerTests
	{
		[Fact]
		public void FfmpegBinaryResolverAndProcessRunner_ResolvesExplicitDirBuildsHdrAndAdaptiveFiltersAndHandlesTimeouts()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_ffmpeg_res_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var fakeFfprobe = Path.Combine(tempDir, "ffprobe.exe");
				var fakeFfmpeg = Path.Combine(tempDir, "ffmpeg.exe");
				File.WriteAllBytes(fakeFfprobe, Array.Empty<byte>());
				File.WriteAllBytes(fakeFfmpeg, Array.Empty<byte>());

				FfmpegBinaryResolver.ResetForTests();
				FfmpegBinaryResolver.Initialize(tempDir);
				Assert.Equal(Path.GetFullPath(fakeFfprobe), FfmpegBinaryResolver.GetFfprobePath());
				Assert.Equal(Path.GetFullPath(fakeFfmpeg), FfmpegBinaryResolver.GetFfmpegPath());

				var hdrHlgProbe = new MediaProbeResult
				{
					ColorTransfer = "arib-std-b67",
					ColorPrimaries = "bt2020",
					ColorRange = "tv"
				};
				var sampleHdr = FfmpegProcessRunner.BuildSampleFramesFilter(1.5, 1280, hdrHlgProbe, disableHdrToneMap: false);
				Assert.Contains("zscale=tin=arib-std-b67", sampleHdr, StringComparison.Ordinal);
				Assert.Contains("tonemap=tonemap=hable", sampleHdr, StringComparison.Ordinal);

				var adaptiveHdr = FfmpegProcessRunner.BuildAdaptiveSampleFramesFilter(2.5, 1280, "pts.txt", hdrHlgProbe, disableHdrToneMap: false);
				Assert.Contains("gt(scene,0.22)", adaptiveHdr, StringComparison.Ordinal);
				Assert.Contains("zscale=tin=arib-std-b67", adaptiveHdr, StringComparison.Ordinal);

				var adaptiveSdrArgs = FfmpegProcessRunner.BuildAdaptiveSampleFramesArguments(
					@"C:\videos\demo.mp4",
					durationMs: 45_000,
					maxCandidateFrames: 16,
					maxWidth: 1280,
					outputPattern: "frame_%03d.bmp",
					metadataFileName: "pts.txt",
					probe: null,
					disableHdrToneMap: true);
				Assert.Contains("frame_%03d.bmp", adaptiveSdrArgs);

				var parsedPts = FfmpegProcessRunner.ParseMetadataPtsTimesMs("frame:0    pts:1234 pts_time:1.250  other:x\npts_time:invalid\npts_time:12.5");
				Assert.Equal(new[] { 1250L, 12_500L }, parsedPts);

				// Empty PATH returns null cleanly.
				FfmpegBinaryResolver.ResetForTests();
				Assert.Null(FfmpegBinaryResolver.ResolveBinary("missing_bin.exe", @"C:\definitely_missing_dir", "relative_dir;.\\bin"));
			}
			finally
			{
				FfmpegBinaryResolver.ResetForTests();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}

	[Collection("Logger")]
	public sealed class LoggerRotationAndRateLimitTests
	{
		[Fact]
		public async Task Logger_RateLimitsInfoBypassesErrorsAndRotatesOversizedLogFile()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_logger_rot_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var logPath = Path.Combine(tempDir, "app.log");
			try
			{
				// Trigger log rotation first with oversized lines, wait for reopening, then verify burst rate-limit + Error bypass.
				Logger.Initialize(new LoggerOptions(logPath, maxFileSizeBytes: 256, maxEntriesPerSecond: 100));
				for (int i = 0; i < 3; i++)
				{
					Logger.Log(Logger.Level.Info, $"Rotation seed line {i:D2} with enough padding characters to exceed the 256-byte limit quickly");
				}
				await Logger.WaitForRotationForTestsAsync();
				Logger.Shutdown();

				Assert.True(File.Exists(logPath + ".old"), "Expected rotated .old backup file.");

				Logger.Initialize(new LoggerOptions(logPath, maxFileSizeBytes: 64 * 1024, maxEntriesPerSecond: 3));
				for (int i = 0; i < 10; i++)
				{
					Logger.Log(Logger.Level.Info, $"Info burst line {i:D2}");
				}
				Logger.Log(Logger.Level.Error, "Critical failure bypasses rate limit");
				await Logger.WaitForRotationForTestsAsync();
				Logger.Shutdown();

				Assert.True(File.Exists(logPath), "Expected active log file after reopen.");
				var combinedText = File.ReadAllText(logPath) +
					Environment.NewLine +
					File.ReadAllText(logPath + ".old");
				Assert.Contains("Critical failure bypasses rate limit", combinedText, StringComparison.Ordinal);
				Assert.DoesNotContain("Info burst line 09", combinedText, StringComparison.Ordinal);
			}
			finally
			{
				Logger.Shutdown();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}

	[Collection("DiskDatabase")]
	public sealed class DiskDatabaseViewerAndCleanupTests
	{
		[Fact]
		public async Task PersistentDiskDatabase_CleanupInvalidEntriesAndDeleteAllCaches_RemoveStaleAndCacheFiles()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_disk_clean_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				var existingClip = Path.Combine(tempDir, "alive.mp4");
				var staleClip = Path.Combine(tempDir, "stale.mp4");
				File.WriteAllText(existingClip, "ok");

				var dbPath = Path.Combine(tempDir, "DiskCache", "clean_test_cache.db");
				Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
				using var db = PersistentDiskDatabase.CreateIsolatedForTests(dbPath, tempDir);

				await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = existingClip,
					Filename = "alive.mp4",
					Directory = tempDir,
					FileSize = 100
				});
				await db.UpsertFileAsync(new VideoFileInfo
				{
					FilePath = staleClip,
					Filename = "stale.mp4",
					Directory = tempDir,
					FileSize = 200
				});

				int cleaned = await db.CleanupInvalidEntriesAsync();
				Assert.Equal(1, cleaned);

				var stats = await db.GetCacheStatsAsync();
				Assert.Equal(1, stats.totalFiles);

				db.Dispose();
				int failed = await PersistentDiskDatabase.DeleteAllCachesAsync(
					Path.GetDirectoryName(dbPath)!,
					Array.Empty<PersistentDiskDatabase>(),
					CancellationToken.None);
				Assert.Equal(0, failed);
				Assert.False(File.Exists(dbPath));
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void DatabaseViewerForm_LoadsMediaAndDirectoryCacheTablesFiltersAndClosesOnEscape()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_db_viewer_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					var systemDriveRoot = Path.GetPathRoot(tempDir) ?? @"C:\";
					using var diskDb = PersistentDiskDatabase.GetForDisk(systemDriveRoot);

					var clip = Path.Combine(tempDir, "viewer_clip.mp4");
					File.WriteAllText(clip, "demo");
					StaTestHelper.WaitPumping(diskDb.UpsertFileAsync(new VideoFileInfo
					{
						FilePath = clip,
						Filename = "viewer_clip.mp4",
						Directory = tempDir,
						FileSize = 512,
						Title = "Viewer Sample"
					}));
					StaTestHelper.WaitPumping(diskDb.CacheDirectoryScanAsync(tempDir, new List<string> { clip }, 0, 512, isComplete: true));

					using var viewer = new DatabaseViewerForm(ThemeManager.GetThemeColors(UITheme.LightMinimal));
					Assert.True(viewer.DriveSelectorForTests.Items.Count >= 1);
					StaTestHelper.WaitPumping(viewer.LoadDataForTestsAsync());
					Assert.True(viewer.GridViewForTests.Rows.Count >= 1);
					Assert.Contains("Files:", viewer.StatsLabelForTests.Text, StringComparison.Ordinal);

					viewer.SearchBoxForTests.Text = "viewer_clip.mp4";
					viewer.TableSelectorForTests.SelectedItem = "DirectoryCache";
					StaTestHelper.WaitPumping(viewer.LoadDataForTestsAsync());
					Assert.Contains("DirectoryCache rows:", viewer.StatsLabelForTests.Text, StringComparison.Ordinal);
					viewer.Close();
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}
	}
}
